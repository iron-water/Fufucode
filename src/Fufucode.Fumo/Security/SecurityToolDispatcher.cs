using System.Text.Json;
using Fufucode.Core.Backend;

namespace Fufucode.Core.Security;

/// <summary>Enforces native policy at the capability boundary, including child agent dispatch.</summary>
public sealed class SecurityToolDispatcher : IPureToolDispatcher
{
    private static readonly AsyncLocal<Authorization?> AuthorizationSlot = new();
    private static readonly AsyncLocal<bool> RequiredSlot = new();
    private static readonly AsyncLocal<CommandDirectoryApproval?> DirectorySlot = new();
    private sealed record Authorization(string Name, string Arguments, string Policy);
    public static bool SecurityApprovalRequired => RequiredSlot.Value;
    /// <summary>当前审批还要授权的工作区外命令起始目录；审批入口据此展示目录、shell 与命令。</summary>
    public static CommandDirectoryApproval? PendingDirectoryApproval => DirectorySlot.Value;
    public IPureToolDispatcher Inner { get; }
    public SecurityPolicyEvaluator Evaluator { get; }
    private readonly SecurityAuditStore _audit;
    public SecurityToolDispatcher(IPureToolDispatcher inner, SecurityPolicyEvaluator evaluator, SecurityAuditStore audit)
    { Inner = inner; Evaluator = evaluator; _audit = audit; }

    public SecurityToolDispatcher Wrap(IPureToolDispatcher dispatcher, string? workspaceRoot = null) =>
        new(dispatcher, workspaceRoot is null ? Evaluator : new SecurityPolicyEvaluator(Evaluator.Store, workspaceRoot)
            { ManagedWorkspaceRoot = Evaluator.ManagedWorkspaceRoot }, _audit);

    public async Task<PureToolResult> ExecuteCheckedAsync(PureToolCall call,
        Func<PureToolCall, CancellationToken, Task<bool>>? approvalGate, bool ordinaryApproval,
        Func<PureToolResult?> recheckMode, CancellationToken ct)
    {
        var decision = Evaluator.Evaluate(call);
        if (decision.Action == SecurityAction.Deny) return Reject(call, decision);
        string snapshot;
        try { snapshot = Snapshot(); }
        catch (SecurityPolicyException) { return Reject(call, new(SecurityAction.Deny, "policy", "安全策略无效。")); }
        if (decision.Action == SecurityAction.Ask || ordinaryApproval)
        {
            if (decision.Action == SecurityAction.Ask && approvalGate is null)
                return Reject(call, new(SecurityAction.Deny, "approval", "安全规则要求人工确认，但没有审批监听者。"));
            if (approvalGate is not null)
            {
                var priorRequired = RequiredSlot.Value;
                var priorDirectory = DirectorySlot.Value;
                RequiredSlot.Value = decision.Action == SecurityAction.Ask;
                DirectorySlot.Value = decision.DirectoryApproval;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    bool approved;
                    try { approved = await approvalGate(call, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { approved = false; }
                    if (!approved)
                        return Reject(call, new(SecurityAction.Deny, "approval", "人工确认被拒绝、超时或取消。"));
                }
                finally { RequiredSlot.Value = priorRequired; DirectorySlot.Value = priorDirectory; }
            }
        }
        ct.ThrowIfCancellationRequested();
        if (recheckMode() is { } denied) return denied;
        // Approval is tied to the complete policy and exact arguments, not just a tool name.
        try
        {
            if (snapshot != Snapshot()) return Reject(call, new(SecurityAction.Deny, "policy", "审批期间安全策略已变更，请重试。"));
        }
        catch (SecurityPolicyException) { return Reject(call, new(SecurityAction.Deny, "policy", "安全策略不可读。")); }
        using var directory = decision.DirectoryApproval is { } approval ? ApproveDirectory(call, approval) : null;
        var previous = AuthorizationSlot.Value;
        AuthorizationSlot.Value = new(call.Name, call.ArgumentsJson, snapshot);
        try { return await DispatchAsync(call, ct).ConfigureAwait(false); }
        finally { AuthorizationSlot.Value = previous; }
    }

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decision = Evaluator.Evaluate(call);
        if (decision.Action == SecurityAction.Deny) return Reject(call, decision);
        if (decision.Action == SecurityAction.Ask)
        {
            var authorization = AuthorizationSlot.Value;
            if (authorization is null || authorization.Name != call.Name || authorization.Arguments != call.ArgumentsJson || authorization.Policy != Snapshot())
                return Reject(call, new(SecurityAction.Deny, "approval", "安全规则要求通过原生审批后执行。"));
        }
        // Do not allow an outer agent's approval lease to authorize arbitrary nested calls.
        var prior = AuthorizationSlot.Value;
        try
        {
            var result = await Inner.DispatchAsync(call, cancellationToken).ConfigureAwait(false);
            return FilterOutput(result, decision);
        }
        catch (SecurityPolicyException) { return new(call.Id, false, "安全策略读取失败，工具结果已隐藏。"); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        { return new(call.Id, false, "安全执行失败（" + ex.GetType().Name + "），工具结果已隐藏。"); }
        finally { AuthorizationSlot.Value = prior; }
    }

    /// <summary>筛整份结果再取预览/分页，避免从规则命中区间中途切片绕过保护。使用当前策略。</summary>
    public PureToolResult FilterOutput(PureToolResult result) => FilterOutput(result, null);

    private PureToolResult FilterOutput(PureToolResult result, SecurityDecision? decision)
    {
        var settings = Evaluator.Store.Current;
        if (!settings.Enabled) return result;
        var content = settings.SensitiveDataProtectionEnabled ? SecurityContentScanner.Redact(result.Content, settings) : result.Content;
        if (settings.InjectionProtectionEnabled && SecurityContentScanner.ContainsInjection(content))
        {
            _audit.Record("injection", SecurityAction.Deny, "工具结果命中本地提示注入规则，已阻止回填。", settings);
            return new(result.Id, false, "[安全中心：工具结果命中本地提示注入规则，内容已隐藏。规则检测有局限，不是 AI 判定。]");
        }
        if (decision is not null) _audit.Record(decision.Category, decision.Action, decision.Summary, settings);
        return result with { Content = content };
    }
    /// <summary>
    /// Binds a directory approval to this call and the target the user saw; the dispatcher rechecks it before launch.
    /// A session grant is recorded only after every recheck passed, and covers later calls in that directory tree.
    /// </summary>
    private IDisposable ApproveDirectory(PureToolCall call, CommandDirectoryApproval approval)
    {
        // The evaluator only asks for a directory when it has a grant table.
        var grants = Evaluator.CommandDirectories!;
        if (approval.SessionGrantRequested) grants.Grant(approval.Directory);
        return grants.ApproveOnce(call, approval.Directory);
    }
    private string Snapshot() => JsonSerializer.Serialize(Evaluator.Store.Current, SecurityPolicyStore.Json);
    private PureToolResult Reject(PureToolCall call, SecurityDecision decision)
    {
        try { _audit.Record(decision.Category, SecurityAction.Deny, decision.Summary, Evaluator.Store.Current); }
        catch (SecurityPolicyException) { }
        return new(call.Id, false, "<tool_use_error>安全中心：" + decision.Summary + "</tool_use_error>");
    }
}
