using System.Text;
using System.Text.Json;

namespace Fufucode.Core.Backend;

/// <summary>
/// FUMO 会话级内置 Subagent 元工具运行时：
/// - 负责 JSON 参数解析、单任务 / tasks[] 批量并发分派（共享顶层 context）、read_result 分页与预设热重载；
/// - DisposeAsync 时撤销代次、等待在途调用退出并删除会话 .patch 临时目录。
/// </summary>
public sealed class SubagentRuntime : INativeSubagentRuntime
{
    private readonly SubagentGeneration _generation = new();
    private readonly SubagentRunner _runner;
    private readonly Lock _schemaGate = new();
    private string? _cachedStamp;
    private PureToolDefinition? _cachedDefinition;
    private Action<NativeSubagentProgress>? _progress;

    public SubagentRuntime(
        IPureModelClient? modelClient,
        IPureToolDispatcher capabilities,
        string? defaultModelId,
        string? workspaceRoot = null,
        string? projectRoot = null,
        WorkspaceService? workspaces = null,
        Func<SubagentPolicy>? policyProvider = null,
        SubagentHostHooks? hooks = null,
        string? artifactDirectory = null,
        string? userHome = null)
    {
        var effectiveProject = projectRoot ?? workspaceRoot;
        var initialAgents = AgentRegistry.Discover(effectiveProject, userHome);
        _runner = new SubagentRunner(
            initialAgents,
            modelClient,
            capabilities,
            defaultModelId,
            workspaceRoot,
            policyProvider,
            hooks,
            effectiveProject,
            userHome,
            artifactDirectory)
        {
            Lifetime = _generation,
            Workspaces = workspaces,
        };
        _runner.Progress = p => _progress?.Invoke(new NativeSubagentProgress(
            p.JobId, p.Agent, p.Kind, p.Detail, p.ParentJobId, p.Description));
    }

    internal SubagentRunner Runner => _runner;

    public bool IsActive => _generation.IsActive && _runner.CurrentPolicy.Enabled;

    public PureToolDefinition ToolDefinition
    {
        get
        {
            var policy = _runner.CurrentPolicy;
            var stamp = policy.SchemaStamp();
            lock (_schemaGate)
            {
                if (_cachedDefinition is not null && string.Equals(_cachedStamp, stamp, StringComparison.Ordinal))
                    return _cachedDefinition;
                _cachedStamp = stamp;
                _cachedDefinition = NativeSubagentContract.BuildDefinition(policy);
                return _cachedDefinition;
            }
        }
    }

    /// <summary>
    /// 以内核元工具注册（Source=Meta, Origin="kernel", Trust=Kernel）：
    /// - 声明 TracksOwnCheckpoints=true（shared_rw 逐写入拍照、worktree+apply 拍照），不与外层 WorkspaceTimeline.Track 死锁或误锁并行 worktree；
    /// - IsReadOnlyCall 精确放行 Plan 模式与 Rules 审批中的 list/read_result/none/shared_ro，拦截 shared_rw/worktree；
    /// - CustomClaim 仅对 shared_rw 或 worktree(apply=true) 返回 Barrier，其余同回合真并行。
    /// </summary>
    public CapabilityDescriptor BuildDescriptor()
    {
        var policy = _runner.CurrentPolicy;
        var canWrite = policy.AllowedWorkspaces.HasFlag(SubagentWorkspaceFlags.SharedRw) ||
                       policy.AllowedWorkspaces.HasFlag(SubagentWorkspaceFlags.Worktree);
        var effects = canWrite ? ToolEffect.Read | ToolEffect.Write : ToolEffect.Read;
        return CapabilityDescriptor.Meta(ToolDefinition, effects, TrustTier.Kernel, "kernel") with
        {
            Detachable = true,
            TracksOwnCheckpoints = true,
            MaxResultChars = 48 * 1024,
            IsReadOnlyCall = call => NativeSubagentContract.IsReadOnlyCall(call, _runner.Registry),
            CustomClaim = (call, _) => NativeSubagentContract.MutatesParentWorkspace(call, _runner.Registry)
                ? new ResourceClaim("*", ResourceAccess.Barrier)
                : new ResourceClaim(NativeSubagentContract.ToolName, ResourceAccess.Read),
        };
    }

    public IReadOnlyList<NativeSubagentDescriptor> Agents =>
        _runner.Agents.Select(a => new NativeSubagentDescriptor(a.Name, a.Description, a.Workspace.ToWireName())).ToArray();

    public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate
    {
        get => _runner.ApprovalGate;
        set => _runner.ApprovalGate = value;
    }

    public Func<IReadOnlyList<PureAgentMessage>>? HistoryProvider
    {
        get => _runner.HistoryProvider;
        set => _runner.HistoryProvider = value;
    }

    public Func<GenerationFrame?>? ParentFrameProvider
    {
        get => _runner.ParentFrameProvider;
        set => _runner.ParentFrameProvider = value;
    }

    public Func<PermissionMode>? ParentMode
    {
        get => _runner.ParentMode;
        set => _runner.ParentMode = value;
    }

    public Func<ApprovalLevel>? ParentApprovalLevel
    {
        get => _runner.ParentApprovalLevel;
        set => _runner.ParentApprovalLevel = value;
    }

    public Func<string?, CancellationToken, Task<long?>>? ContextLengthResolver
    {
        get => _runner.ContextLengthResolver;
        set => _runner.ContextLengthResolver = value;
    }

    public Func<string?, bool?>? ImageInput
    {
        get => _runner.ImageInput;
        set => _runner.ImageInput = value;
    }

    public Action<NativeSubagentProgress>? Progress
    {
        get => _progress;
        set => _progress = value;
    }

    public Action<PureUsage>? OnUsage
    {
        get => _runner.OnUsage;
        set => _runner.OnUsage = value;
    }

    public bool RefreshIfChanged() => _generation.IsActive && _runner.RefreshIfChanged();

    public string BuildPromptSection() => IsActive ? _runner.BuildPromptSection() : string.Empty;

    public Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken) =>
        _runner.RunUtilityAsync(prompt, cancellationToken);

    public void UpdateModelClient(IPureModelClient? modelClient, string? defaultModelId) =>
        _runner.UpdateModelClient(modelClient, defaultModelId);

    public void UpdateDefaultModel(string? defaultModelId) =>
        _runner.UpdateDefaultModel(defaultModelId);

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        if (!_generation.IsActive)
            return Task.FromResult(Closed(call));
        if (!_runner.CurrentPolicy.Enabled)
            return Task.FromResult(new PureToolResult(call.Id, false, "子代理能力已被当前策略禁用。"));
        return HandleCallAsync(call, _runner, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _generation.Revoke();
        await _generation.DrainAsync(CancellationToken.None).ConfigureAwait(false);
        _runner.Dispose();
    }

    private static PureToolResult Closed(PureToolCall call) =>
        new(call.Id, false, "子代理运行时已关闭，调用被拒绝。");

    internal static async Task<PureToolResult> HandleCallAsync(
        PureToolCall call,
        SubagentRunner? runner,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, SubagentRecord>? inherited = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (runner?.Lifetime is { IsActive: false })
            return Closed(call);

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            return new(call.Id, false, "subagent 参数 JSON 无效：" + error.Message);
        }

        if (root.ValueKind != JsonValueKind.Object)
            return new(call.Id, false, "subagent 参数必须是对象。");

        var action = ReadString(root, "action");
        if (action is "read_result")
        {
            var id = SubagentResultStore.Id(root);
            var item = id is null ? null : inherited?.GetValueOrDefault(id) ?? runner?.Results.Find(id);
            return item?.Page(call.Id, root) ?? new(call.Id, false, SubagentResultStore.Unavailable);
        }

        if (runner is null)
            return new(call.Id, false, "仅授权 read_result，不能派发或列出子代理。");

        if (action is "list")
            return Listing(call, runner);
        if (action is not null and not "run")
            return new(call.Id, false, $"未知 action '{action}'；只支持 run / list / read_result。");

        var sharedContext = ReadString(root, "context");

        // OMP 风格批量并发派发：共享顶层 context，保序汇总返回。
        if (root.TryGetProperty("tasks", out var tasksElem) && tasksElem.ValueKind != JsonValueKind.Null)
        {
            if (tasksElem.ValueKind != JsonValueKind.Array)
                return new(call.Id, false, "tasks 必须是对象数组。");
            var items = tasksElem.EnumerateArray().ToArray();
            if (items.Length == 0)
                return new(call.Id, false, "tasks 不能为空数组。");
            var maxBatch = runner.CurrentPolicy.MaxBatchSize;
            if (items.Length > maxBatch)
                return new(call.Id, false, $"tasks 数量 ({items.Length}) 超过当前策略上限 ({maxBatch})。");

            var parsed = new (SubagentTaskSpec Spec, SubagentGrant? Grant)[items.Length];
            for (var i = 0; i < items.Length; i++)
            {
                if (items[i].ValueKind != JsonValueKind.Object)
                    return new(call.Id, false, $"tasks[{i}] 必须是对象。");
                var (spec, grant, err) = ParseTask(items[i], sharedContext, runner, inherited);
                if (err is not null)
                    return new(call.Id, false, $"tasks[{i}] {err}");
                parsed[i] = (spec!, grant);
            }

            var perTaskReportBudget = Math.Max(4_096, 40_000 / items.Length);
            var perTaskPatchBudget = Math.Max(4_096, 24_000 / items.Length);
            var runTasks = parsed.Select(async entry =>
            {
                var result = await runner.RunWithGrantAsync(entry.Spec, entry.Grant, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (runner.Lifetime is { IsActive: false }) return Closed(call);
                var record = new SubagentRecord(result, runner.Security);
                var card = record.Card(call.Id, result, perTaskReportBudget, perTaskPatchBudget);
                runner.Results.Publish(record);
                return card;
            }).ToArray();

            var cards = await Task.WhenAll(runTasks).ConfigureAwait(false);
            var okCount = cards.Count(c => c.Success);
            var sb = new StringBuilder();
            sb.AppendLine($"[批量子代理完成：{okCount}/{cards.Length} 成功]");
            for (var i = 0; i < cards.Length; i++)
            {
                sb.AppendLine().Append($"--- task {i + 1}/{cards.Length} ---").AppendLine()
                  .AppendLine(cards[i].Content);
            }
            return new(call.Id, okCount > 0, sb.ToString().TrimEnd());
        }

        // 单任务模式；省略 prompt 时列出可用预设。
        var prompt = ReadString(root, "prompt");
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return root.TryGetProperty("contextRefs", out _) || root.TryGetProperty("baseRef", out _)
                ? new(call.Id, false, "转交结果引用时需要任务 prompt。")
                : Listing(call, runner);
        }

        var (singleSpec, singleGrant, singleErr) = ParseTask(root, sharedContext: null, runner, inherited);
        if (singleErr is not null)
            return new(call.Id, false, singleErr);

        try
        {
            var result = await runner.RunWithGrantAsync(singleSpec!, singleGrant, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (runner.Lifetime is { IsActive: false }) return Closed(call);
            var record = new SubagentRecord(result, runner.Security);
            var card = record.Card(call.Id, result);
            runner.Results.Publish(record);
            return card;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return new(call.Id, false, "子代理调用失败：" + error.Message);
        }
    }

    private static (SubagentTaskSpec? Spec, SubagentGrant? Grant, string? Error) ParseTask(
        JsonElement elem,
        string? sharedContext,
        SubagentRunner runner,
        IReadOnlyDictionary<string, SubagentRecord>? inherited)
    {
        var prompt = ReadString(elem, "prompt");
        if (string.IsNullOrWhiteSpace(prompt))
            return (null, null, "缺少非空字符串参数 'prompt'。");

        SubagentWorkspace? workspace = null;
        if (elem.TryGetProperty("workspace", out var wsElem) && wsElem.ValueKind != JsonValueKind.Null)
        {
            if (wsElem.ValueKind != JsonValueKind.String ||
                SubagentWorkspaceExtensions.TryParse(wsElem.GetString()) is not { } parsedWs)
                return (null, null, "workspace 必须是 none / shared_ro / shared_rw / worktree。");
            workspace = parsedWs;
        }

        bool? fork = null;
        if (elem.TryGetProperty("fork", out var forkElem) && forkElem.ValueKind != JsonValueKind.Null)
        {
            if (forkElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, null, "fork 必须是布尔值。");
            fork = forkElem.GetBoolean();
        }

        var apply = false;
        if (elem.TryGetProperty("apply", out var applyElem) && applyElem.ValueKind != JsonValueKind.Null)
        {
            if (applyElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, null, "apply 必须是布尔值。");
            apply = applyElem.GetBoolean();
        }

        var (tools, toolsErr) = ReadStringArray(elem, "tools");
        if (toolsErr is not null) return (null, null, toolsErr);
        var (excludeTools, excludeErr) = ReadStringArray(elem, "excludeTools");
        if (excludeErr is not null) return (null, null, excludeErr);

        var (maxTurns, turnsErr) = ReadOptionalInt(elem, "maxTurns");
        if (turnsErr is not null) return (null, null, turnsErr);
        var (timeoutSeconds, timeErr) = ReadOptionalInt(elem, "timeoutSeconds");
        if (timeErr is not null) return (null, null, timeErr);
        var (maxDepth, depthErr) = ReadOptionalInt(elem, "maxDepth");
        if (depthErr is not null) return (null, null, depthErr);

        ApprovalLevel? approvalLevel = null;
        if (elem.TryGetProperty("approvalLevel", out var apElem) && apElem.ValueKind != JsonValueKind.Null)
        {
            if (apElem.ValueKind != JsonValueKind.String ||
                !Enum.TryParse<ApprovalLevel>(apElem.GetString(), ignoreCase: true, out var parsedLevel) ||
                !Enum.IsDefined(parsedLevel) ||
                parsedLevel == ApprovalLevel.Full)
                return (null, null, "approvalLevel 必须是 Automatic / Rules / Human。");
            approvalLevel = parsedLevel;
        }

        string? outputSchema = null;
        if (elem.TryGetProperty("outputSchema", out var schemaElem) && schemaElem.ValueKind != JsonValueKind.Null)
        {
            outputSchema = schemaElem.ValueKind switch
            {
                JsonValueKind.String => schemaElem.GetString(),
                JsonValueKind.Object => schemaElem.GetRawText(),
                _ => null,
            };
            if (outputSchema is null)
                return (null, null, "outputSchema 必须是 JSON 对象或 JSON 字符串。");
        }

        SubagentSchemaMode? schemaMode = null;
        if (elem.TryGetProperty("schemaMode", out var smElem) && smElem.ValueKind != JsonValueKind.Null)
        {
            if (smElem.ValueKind != JsonValueKind.String)
                return (null, null, "schemaMode 必须是 permissive 或 strict。");
            schemaMode = smElem.GetString()?.Trim().ToLowerInvariant() switch
            {
                "permissive" => SubagentSchemaMode.Permissive,
                "strict" => SubagentSchemaMode.Strict,
                _ => null,
            };
            if (schemaMode is null)
                return (null, null, "schemaMode 必须是 permissive 或 strict。");
        }

        var localContext = ReadString(elem, "context");
        var mergedContext = (string.IsNullOrWhiteSpace(sharedContext), string.IsNullOrWhiteSpace(localContext)) switch
        {
            (true, true) => null,
            (false, true) => sharedContext,
            (true, false) => localContext,
            (false, false) => $"{sharedContext!.TrimEnd()}\n\n{localContext!.TrimStart()}",
        };

        SubagentGrant? grant;
        try
        {
            grant = runner.Results.Bind(elem, inherited);
        }
        catch (ArgumentException ex)
        {
            return (null, null, ex.Message);
        }

        var spec = new SubagentTaskSpec(
            Prompt: prompt,
            Agent: ReadString(elem, "agent"),
            Name: ReadString(elem, "name"),
            Description: ReadString(elem, "description"),
            Context: mergedContext,
            Workspace: workspace,
            Fork: fork,
            SystemPrompt: ReadString(elem, "systemPrompt"),
            Tools: tools,
            ExcludeTools: excludeTools,
            Model: ReadString(elem, "model"),
            Effort: ReadString(elem, "effort"),
            MaxTurns: maxTurns,
            TimeoutSeconds: timeoutSeconds,
            MaxDepth: maxDepth,
            ApprovalLevel: approvalLevel,
            OutputSchema: outputSchema,
            SchemaMode: schemaMode,
            Apply: apply);
        return (spec, grant, null);
    }

    private static PureToolResult Listing(PureToolCall call, SubagentRunner runner) =>
        new(call.Id, true, "可用子代理预设（也可省略 agent 按策略参数临时定制）：\n" +
            string.Join("\n", runner.Agents.Select(a =>
                $"- {a.Name} [{a.Workspace.ToWireName()}]{(a.Locked ? " (locked)" : "")}: {a.Description}")));

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static (IReadOnlyList<string>? Values, string? Error) ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return (null, null);
        if (elem.ValueKind != JsonValueKind.Array)
            return (null, $"{name} 必须是字符串数组。");
        var list = new List<string>();
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return (null, $"{name} 的每一项都必须是字符串。");
            var text = item.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)) list.Add(text);
        }
        return (list.Distinct(StringComparer.Ordinal).ToArray(), null);
    }

    private static (int? Value, string? Error) ReadOptionalInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return (null, null);
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetInt32(out var value))
            return (null, $"{name} 必须是整数。");
        return (value, null);
    }
}
