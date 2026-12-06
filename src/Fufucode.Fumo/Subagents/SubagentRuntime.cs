using System.Text;
using System.Text.Json;

namespace Fufucode.Core.Backend;

/// <summary>
/// FUMO 会话级内置 Subagent 元工具运行时：
/// - 支持单任务 / tasks[] 批量并发分派（共享顶层 context）、background=true 异步推式唤醒、
///   send 多轮追问（空闲复用完整历史续聊 / 运行中插队纠偏）、status/wait/stop 后台控制、read_result 分页与预设热重载；
/// - DisposeAsync 时先取消全部后台任务、撤销代次、等待在途调用退出并删除会话 .patch 临时目录。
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
    /// - IsReadOnlyCall 精确放行 Plan 模式与 Rules 审批中的 list/read_result/status/wait/stop 与只读 run/send，拦截写入型 run/send；
    /// - CustomClaim 仅对同步 shared_rw 或 worktree(apply=true) 返回 Barrier，其余同回合真并行。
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
            IsReadOnlyCall = call => NativeSubagentContract.IsReadOnlyCall(call, _runner.Registry, _runner.Threads.ResolveWorkspace),
            CustomClaim = (call, _) => NativeSubagentContract.MutatesParentWorkspace(call, _runner.Registry, _runner.Threads.ResolveWorkspace)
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

    public Action<NativeSubagentNotification>? OnBackgroundCompleted
    {
        get => _runner.OnBackgroundCompleted;
        set => _runner.OnBackgroundCompleted = value;
    }

    public Action<string, string, bool>? OnBackgroundStateChanged
    {
        get => _runner.OnBackgroundStateChanged;
        set => _runner.OnBackgroundStateChanged = value;
    }

    public bool RefreshIfChanged() => _generation.IsActive && _runner.RefreshIfChanged();

    public string BuildPromptSection() => IsActive ? _runner.BuildPromptSection() : string.Empty;

    public Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken) =>
        _runner.RunUtilityAsync(prompt, cancellationToken);

    public void UpdateModelClient(IPureModelClient? modelClient, string? defaultModelId) =>
        _runner.UpdateModelClient(modelClient, defaultModelId);

    public void UpdateDefaultModel(string? defaultModelId) =>
        _runner.UpdateDefaultModel(defaultModelId);

    public void CancelAllBackground() => _runner.Threads.CancelAll();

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
        _runner.Threads.CancelAll();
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
            return new(call.Id, false, "仅授权 read_result，不能派发、追问或管理子代理。");

        if (action is "list")
            return Listing(call, runner);
        if (action is "status")
            return HandleStatus(call, root, runner);
        if (action is "wait")
            return await HandleWaitAsync(call, root, runner, cancellationToken).ConfigureAwait(false);
        if (action is "stop")
            return await HandleStopAsync(call, root, runner, cancellationToken).ConfigureAwait(false);
        if (action is "send")
            return await HandleSendAsync(call, root, runner, cancellationToken).ConfigureAwait(false);
        if (action is not null and not "run")
            return new(call.Id, false, $"未知 action '{action}'；支持 run / send / status / wait / stop / list / read_result。");

        var (background, bgErr) = ReadOptionalBool(root, "background");
        if (bgErr is not null)
            return new(call.Id, false, bgErr);
        if (background == true && !runner.CurrentPolicy.AllowBackground)
            return new(call.Id, false, "当前策略禁止后台异步子代理（background=true）。");

        var sharedContext = ReadString(root, "context");

        // OMP 风格批量并发派发：共享顶层 context；background=true 时立即返回全部 jobId，否则保序汇总返回。
        if (root.TryGetProperty("tasks", out var tasksElem) && tasksElem.ValueKind != JsonValueKind.Null)
        {
            if (tasksElem.ValueKind != JsonValueKind.Array)
                return new(call.Id, false, "tasks 必须是对象数组。");
            var items = tasksElem.EnumerateArray().ToArray();
            if (items.Length == 0)
                return new(call.Id, false, "tasks 不能为空数组。");
            if (runner.CurrentPolicy.MaxBatchSize is { } maxBatch && items.Length > maxBatch)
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

            if (background == true)
            {
                var launched = new List<SubagentThread>(parsed.Length);
                foreach (var entry in parsed)
                    launched.Add(LaunchBackgroundInitial(runner, entry.Spec, entry.Grant));

                var bgSb = new StringBuilder();
                bgSb.AppendLine($"[已后台异步启动 {launched.Count} 个子代理]");
                foreach (var thread in launched)
                {
                    bgSb.Append("- jobId: ").Append(thread.JobId)
                        .Append(" · ").Append(thread.DisplayName)
                        .Append(" [").Append(thread.Workspace.ToWireName()).Append(']');
                    if (!string.IsNullOrWhiteSpace(thread.Description))
                        bgSb.Append(" · ").Append(thread.Description);
                    bgSb.AppendLine();
                }
                bgSb.Append(runner.ParentJobId is null
                    ? "完成后将自动推送 <subagent_notification> 通知（无需轮询或 sleep）；也可继续其他工作，或用 status/wait/stop/send 管理。"
                    : "用 action=\"wait\" 等待子任务结果，或用 status/stop/send 管理。");
                return new(call.Id, true, bgSb.ToString());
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
                runner.Threads.GetOrCreateSync(result, card.Content);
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

        if (background == true)
        {
            var thread = LaunchBackgroundInitial(runner, singleSpec!, singleGrant);
            var hint = runner.ParentJobId is null
                ? "完成后将自动推送 <subagent_notification> 通知（无需轮询或 sleep）；可继续其他工作，或用 status/wait/stop/send 管理。"
                : "用 action=\"wait\" 等待结果，或用 status/stop/send 管理。";
            var summary = new StringBuilder()
                .Append("[子代理已转入后台 · ").Append(thread.DisplayName)
                .Append(" · ").Append(thread.Workspace.ToWireName());
            if (!string.IsNullOrWhiteSpace(thread.Description))
                summary.Append(" · ").Append(thread.Description);
            summary.AppendLine("]")
                .Append("jobId: ").AppendLine(thread.JobId)
                .AppendLine("status: running")
                .Append(hint);
            return new(call.Id, true, summary.ToString());
        }

        try
        {
            var result = await runner.RunWithGrantAsync(singleSpec!, singleGrant, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (runner.Lifetime is { IsActive: false }) return Closed(call);
            var record = new SubagentRecord(result, runner.Security);
            var card = record.Card(call.Id, result);
            runner.Results.Publish(record);
            runner.Threads.GetOrCreateSync(result, card.Content);
            return card;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            return new(call.Id, false, "子代理调用失败：" + error.Message);
        }
    }

    private static SubagentThread LaunchBackgroundInitial(
        SubagentRunner runner,
        SubagentTaskSpec spec,
        SubagentGrant? grant)
    {
        var jobId = Guid.NewGuid().ToString("N")[..16];
        var label = !string.IsNullOrWhiteSpace(spec.Name)
            ? spec.Name.Trim()
            : !string.IsNullOrWhiteSpace(spec.Agent)
                ? spec.Agent.Trim()
                : "adhoc";
        var ws = spec.Workspace
                 ?? (!string.IsNullOrWhiteSpace(spec.Agent) && runner.Registry.TryGet(spec.Agent.Trim(), out var preset)
                     ? preset.Workspace
                     : SubagentWorkspace.SharedRo);

        var thread = new SubagentThread(jobId, label, ws, spec.Description, runner.ParentJobId, startsRunning: true);
        runner.Threads.Register(thread);

        var cts = new CancellationTokenSource();
        var turnCtx = new SubagentTurnContext(FixedJobId: jobId, Turn: 1, Thread: thread);
        var bgLabel = FormatBackgroundLabel(label, spec.Description, spec.Prompt);
        var completion = new TaskCompletionSource<SubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 先绑定 Running 状态与 cts/task，再投递线程池，彻底消除快完成任务与 TryAttachRunningTurn 的竞态。
        thread.TryAttachRunningTurn(1, cts, completion.Task);

        _ = Task.Run(async () =>
        {
            if (runner.ParentJobId is null)
                runner.OnBackgroundStateChanged?.Invoke(jobId, bgLabel, true);
            try
            {
                var finalResult = await ExecuteBackgroundLoopAsync(
                    runner,
                    thread,
                    initialRun: token => runner.RunWithGrantAsync(spec, grant, token, turnCtx),
                    maxTurnsOverride: null,
                    timeoutOverride: null,
                    applyOverride: spec.Apply,
                    cts).ConfigureAwait(false);
                completion.TrySetResult(finalResult);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                cts.Dispose();
                if (runner.ParentJobId is null)
                    runner.OnBackgroundStateChanged?.Invoke(jobId, bgLabel, false);
            }
        }, CancellationToken.None);

        return thread;
    }

    private static async Task<PureToolResult> HandleSendAsync(
        PureToolCall call,
        JsonElement root,
        SubagentRunner runner,
        CancellationToken cancellationToken)
    {
        var jobId = SubagentResultStore.Id(root)?.Trim();
        if (string.IsNullOrWhiteSpace(jobId))
            return new(call.Id, false, "action='send' 需要非空字符串参数 'jobId'。");
        var prompt = ReadString(root, "prompt");
        if (string.IsNullOrWhiteSpace(prompt))
            return new(call.Id, false, "action='send' 需要非空字符串参数 'prompt'。");

        var (background, bgErr) = ReadOptionalBool(root, "background");
        if (bgErr is not null) return new(call.Id, false, bgErr);
        if (background == true && !runner.CurrentPolicy.AllowBackground)
            return new(call.Id, false, "当前策略禁止后台异步子代理（background=true）。");

        var (maxTurns, turnsErr) = ReadOptionalInt(root, "maxTurns");
        if (turnsErr is not null) return new(call.Id, false, turnsErr);
        var (timeoutSeconds, timeErr) = ReadOptionalInt(root, "timeoutSeconds");
        if (timeErr is not null) return new(call.Id, false, timeErr);
        var (apply, applyErr) = ReadOptionalBool(root, "apply");
        if (applyErr is not null) return new(call.Id, false, applyErr);
        var extraContext = ReadString(root, "context");

        // 严格按 ParentJobId 校验所有权，防止嵌套只读子代理向父级写入型兄弟线程 send 提权。
        var thread = runner.Threads.FindAccessible(jobId, runner.ParentJobId, exactOwnerOnly: true);
        if (thread is null)
            return new(call.Id, false, $"未找到可追问的子代理线程 '{jobId}'（可能已淘汰或不属于当前代理作用域）。");

        var steerPayload = string.IsNullOrWhiteSpace(extraContext)
            ? prompt.Trim()
            : $"{prompt.Trim()}\n\n## 补充线索（不是运行时验证）\n{extraContext.Trim()}";

        var mode = thread.TryBeginFollowUpOrSteer(
            steerPayload,
            out var nextTurn,
            out var config,
            out var history,
            out var worktreeState);

        if (mode == SendDispatchMode.Steered)
        {
            return new(call.Id, true,
                $"已向运行中的子代理 '{jobId}'（{thread.DisplayName}，第 {nextTurn} 轮）投递纠偏消息，将在其下一轮模型请求前注入。");
        }
        if (mode == SendDispatchMode.NotResumable || config is null)
        {
            return new(call.Id, false,
                $"子代理 '{jobId}' 没有可恢复的对话历史（可能在首次模型请求前即校验失败或被取消）。");
        }

        if (background == true)
        {
            var cts = new CancellationTokenSource();
            var bgLabel = FormatBackgroundLabel(config.DisplayName, thread.Description, prompt);
            var completion = new TaskCompletionSource<SubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            thread.TryAttachRunningTurn(nextTurn, cts, completion.Task);

            _ = Task.Run(async () =>
            {
                if (runner.ParentJobId is null)
                    runner.OnBackgroundStateChanged?.Invoke(jobId, bgLabel, true);
                try
                {
                    var finalResult = await ExecuteBackgroundLoopAsync(
                        runner,
                        thread,
                        initialRun: token => runner.RunFollowUpAsync(
                            thread, config, history, worktreeState, nextTurn, prompt, extraContext,
                            maxTurns, timeoutSeconds, apply == true, token),
                        maxTurnsOverride: maxTurns,
                        timeoutOverride: timeoutSeconds,
                        applyOverride: apply == true,
                        cts).ConfigureAwait(false);
                    completion.TrySetResult(finalResult);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    cts.Dispose();
                    if (runner.ParentJobId is null)
                        runner.OnBackgroundStateChanged?.Invoke(jobId, bgLabel, false);
                }
            }, CancellationToken.None);

            return new(call.Id, true,
                $"[子代理第 {nextTurn} 轮追问已转入后台 · {config.DisplayName} · {config.Workspace.ToWireName()}]\n" +
                $"jobId: {jobId}\nstatus: running\n" +
                (runner.ParentJobId is null
                    ? "完成后将自动推送 <subagent_notification> 通知；也可继续其他工作或用 status/wait/stop/send 管理。"
                    : "用 action=\"wait\" 等待结果，或用 status/stop/send 管理。"));
        }

        // 同步多轮追问（先绑定 cts/completion 再启动，支持执行期间被 stop 取消并保存部分历史）。
        using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var syncCompletion = new TaskCompletionSource<SubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        thread.TryAttachRunningTurn(nextTurn, syncCts, syncCompletion.Task);

        try
        {
            var result = await ExecuteSyncFollowUpAsync(
                runner, thread, config, history, worktreeState, nextTurn,
                prompt, extraContext, maxTurns, timeoutSeconds, apply == true, syncCts.Token).ConfigureAwait(false);
            syncCompletion.TrySetResult(result);
            cancellationToken.ThrowIfCancellationRequested();
            if (runner.Lifetime is { IsActive: false }) return Closed(call);
            var record = new SubagentRecord(result, runner.Security);
            var card = record.Card(call.Id, result);
            runner.Results.Publish(record);
            runner.Threads.Touch(jobId);
            return card;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            syncCompletion.TrySetCanceled();
            return new(call.Id, false, $"子代理 '{jobId}' 第 {nextTurn} 轮追问已被停止。");
        }
        catch (OperationCanceledException)
        {
            syncCompletion.TrySetCanceled();
            throw;
        }
        catch (Exception ex)
        {
            syncCompletion.TrySetException(ex);
            throw;
        }
    }

    private static async Task<SubagentResult> ExecuteSyncFollowUpAsync(
        SubagentRunner runner,
        SubagentThread thread,
        SubagentThreadConfig config,
        IReadOnlyList<PureAgentMessage> history,
        (string? BaseHead, string? PatchPath, string? PatchSha256) worktreeState,
        int turn,
        string prompt,
        string? extraContext,
        int? maxTurns,
        int? timeoutSeconds,
        bool apply,
        CancellationToken ct)
    {
        try
        {
            var result = await runner.RunFollowUpAsync(
                thread, config, history, worktreeState, turn, prompt, extraContext,
                maxTurns, timeoutSeconds, apply, ct).ConfigureAwait(false);
            var record = new SubagentRecord(result, runner.Security);
            var card = record.Card(thread.JobId, result);
            thread.RecordSyncResult(result, card.Content);
            return result;
        }
        catch (OperationCanceledException)
        {
            var stopped = new SubagentResult(false, config.BaseAgentName, config.Workspace,
                string.Empty, 0, "子代理已被停止。", thread.JobId, ParentJobId: runner.ParentJobId)
            {
                DisplayName = config.DisplayName,
                Description = thread.Description,
                Turn = turn,
                Stopped = true,
            };
            var rec = new SubagentRecord(stopped, runner.Security);
            var card = rec.Card(thread.JobId, stopped);
            runner.Results.Publish(rec);
            thread.RecordSyncResult(stopped, card.Content);
            throw;
        }
        catch (Exception ex)
        {
            var failed = new SubagentResult(false, config.BaseAgentName, config.Workspace,
                string.Empty, 0, "子代理追问失败：" + ex.Message, thread.JobId, ParentJobId: runner.ParentJobId)
            {
                DisplayName = config.DisplayName,
                Description = thread.Description,
                Turn = turn,
            };
            var rec = new SubagentRecord(failed, runner.Security);
            var card = rec.Card(thread.JobId, failed);
            runner.Results.Publish(rec);
            thread.RecordSyncResult(failed, card.Content);
            return failed;
        }
    }

    private static async Task<SubagentResult> ExecuteBackgroundLoopAsync(
        SubagentRunner runner,
        SubagentThread thread,
        Func<CancellationToken, Task<SubagentResult>> initialRun,
        int? maxTurnsOverride,
        int? timeoutOverride,
        bool applyOverride,
        CancellationTokenSource cts)
    {
        Func<CancellationToken, Task<SubagentResult>> currentRun = initialRun;
        while (true)
        {
            SubagentResult result;
            var cancelled = false;
            try
            {
                result = await currentRun(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                var snap = thread.Snapshot();
                result = new SubagentResult(false, snap.DisplayName, snap.Workspace,
                    string.Empty, 0, "后台子代理已被停止。", thread.JobId, ParentJobId: runner.ParentJobId)
                {
                    DisplayName = snap.DisplayName,
                    Description = thread.Description,
                    Turn = snap.TurnCount,
                    Stopped = true,
                };
            }
            catch (Exception ex)
            {
                var snap = thread.Snapshot();
                result = new SubagentResult(false, snap.DisplayName, snap.Workspace,
                    string.Empty, 0, "后台子代理异常：" + ex.Message, thread.JobId, ParentJobId: runner.ParentJobId)
                {
                    DisplayName = snap.DisplayName,
                    Description = thread.Description,
                    Turn = snap.TurnCount,
                };
            }

            var record = new SubagentRecord(result, runner.Security);
            var card = record.Card(thread.JobId, result);
            runner.Results.Publish(record);

            var done = thread.TryCompleteTurn(result, card.Content, out var pendingSteer, out var shouldNotify, out var wasStopped);
            if (!done && pendingSteer is not null && !cancelled && !cts.IsCancellationRequested)
            {
                var (cfg, hist, baseHead, patchPath, patchSha) = thread.ReadResumeState();
                if (cfg is not null && hist.Count > 0)
                {
                    var nextTurn = thread.TurnCount;
                    var steerText = pendingSteer;
                    currentRun = token => runner.RunFollowUpAsync(
                        thread, cfg, hist, (baseHead, patchPath, patchSha), nextTurn,
                        steerText, context: null, maxTurnsOverride, timeoutOverride, applyOverride, token);
                    continue;
                }
            }

            runner.Threads.Touch(thread.JobId);
            if (shouldNotify && runner.ParentJobId is null && runner.Lifetime is not { IsActive: false })
            {
                var agentName = string.IsNullOrWhiteSpace(result.DisplayName) ? result.AgentName : result.DisplayName;
                try
                {
                    runner.OnBackgroundCompleted?.Invoke(new NativeSubagentNotification(
                        thread.JobId,
                        agentName,
                        result.Workspace.ToWireName(),
                        result.Success,
                        wasStopped,
                        result.Turn,
                        card.Content,
                        thread.Description));
                }
                catch { /* 通知订阅者异常不应击穿后台任务收束。 */ }
            }
            return result;
        }
    }

    private static PureToolResult HandleStatus(PureToolCall call, JsonElement root, SubagentRunner runner)
    {
        var (ids, err) = ReadTargetJobIds(root);
        if (err is not null) return new(call.Id, false, err);

        IReadOnlyList<SubagentThread> targets;
        if (ids is { Count: > 0 })
        {
            var found = new List<SubagentThread>(ids.Count);
            var missing = new List<string>();
            foreach (var id in ids)
            {
                var t = runner.Threads.FindAccessible(id, runner.ParentJobId);
                if (t is null) missing.Add(id);
                else found.Add(t);
            }
            if (found.Count == 0)
                return new(call.Id, false, $"未找到子代理任务：{string.Join(", ", missing)}。");
            targets = found;
        }
        else
        {
            targets = runner.Threads.ListAccessible(runner.ParentJobId);
        }

        if (targets.Count == 0)
            return new(call.Id, true, "当前会话尚无子代理任务记录。");

        var runningCount = targets.Count(t => t.IsRunning);
        var sb = new StringBuilder();
        sb.AppendLine($"[子代理状态：共 {targets.Count} 项，{runningCount} 运行中]");
        foreach (var thread in targets)
        {
            var s = thread.Snapshot();
            sb.Append("- ").Append(s.JobId)
              .Append(" | ").Append(s.DisplayName)
              .Append(" [").Append(s.Workspace.ToWireName()).Append("] | ")
              .Append(s.WireState)
              .Append(" | turns=").Append(s.TurnCount)
              .Append(" | ").Append(s.ElapsedMs).Append(" ms");
            if (s.PendingSteers > 0) sb.Append($" | queuedSteer={s.PendingSteers}");
            if (!string.IsNullOrWhiteSpace(s.ParentJobId)) sb.Append(" | parent=").Append(s.ParentJobId);
            if (!string.IsNullOrWhiteSpace(s.Description)) sb.Append(" | ").Append(s.Description);
            sb.AppendLine();
        }
        return new(call.Id, true, sb.ToString().TrimEnd());
    }

    private static async Task<PureToolResult> HandleWaitAsync(
        PureToolCall call,
        JsonElement root,
        SubagentRunner runner,
        CancellationToken cancellationToken)
    {
        var (ids, err) = ReadTargetJobIds(root);
        if (err is not null) return new(call.Id, false, err);
        var (waitAny, anyErr) = ReadOptionalBool(root, "waitAny");
        if (anyErr is not null) return new(call.Id, false, anyErr);
        var (timeoutSeconds, timeErr) = ReadOptionalInt(root, "timeoutSeconds");
        if (timeErr is not null) return new(call.Id, false, timeErr);
        if (timeoutSeconds is <= 0)
            return new(call.Id, false, "timeoutSeconds 必须是大于 0 的整数。");

        List<SubagentThread> targets;
        if (ids is { Count: > 0 })
        {
            targets = new List<SubagentThread>(ids.Count);
            foreach (var id in ids)
            {
                var t = runner.Threads.FindAccessible(id, runner.ParentJobId);
                if (t is null) return new(call.Id, false, $"未找到子代理任务 '{id}'。");
                targets.Add(t);
            }
        }
        else
        {
            targets = runner.Threads.ListAccessible(runner.ParentJobId, runningOnly: true).ToList();
            if (targets.Count == 0)
                return new(call.Id, true, "当前没有运行中的后台子代理。");
        }

        var entered = new List<(SubagentThread Thread, Task<SubagentResult> Task)>();
        var timedOut = false;
        try
        {
            foreach (var thread in targets)
            {
                if (thread.EnterWaiter() is { } runningTask)
                    entered.Add((thread, runningTask));
            }

            if (entered.Count > 0 && !(waitAny == true && entered.Count < targets.Count))
            {
                var composite = waitAny == true
                    ? (Task)Task.WhenAny(entered.Select(e => e.Task))
                    : Task.WhenAll(entered.Select(e => e.Task));

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (timeoutSeconds is { } sec) waitCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(sec, 1, 3600)));
                try
                {
                    await composite.WaitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSeconds is not null)
                {
                    // 等待超时只返回当前状态，绝不取消正在运行的后台子代理。
                    timedOut = true;
                }
            }
        }
        finally
        {
            foreach (var entry in entered) entry.Thread.ExitWaiter();
        }

        var sb = new StringBuilder();
        var doneCount = targets.Count(t => !t.IsRunning);
        sb.AppendLine(timedOut
            ? $"[等待超时（{timeoutSeconds}s，后台任务仍在继续运行）：{doneCount}/{targets.Count} 已完成]"
            : $"[子代理等待完成：{doneCount}/{targets.Count} 已完成]");
        foreach (var thread in targets)
        {
            var s = thread.Snapshot();
            sb.AppendLine();
            if (!thread.IsRunning && !string.IsNullOrWhiteSpace(s.LastCardContent))
            {
                sb.AppendLine(s.LastCardContent);
            }
            else
            {
                sb.Append($"- {s.JobId} | {s.DisplayName} [{s.Workspace.ToWireName()}] | {s.WireState} | turns={s.TurnCount} | {s.ElapsedMs} ms");
                if (!string.IsNullOrWhiteSpace(s.Description)) sb.Append(" | ").Append(s.Description);
                sb.AppendLine();
            }
        }
        return new(call.Id, true, sb.ToString().TrimEnd());
    }

    private static async Task<PureToolResult> HandleStopAsync(
        PureToolCall call,
        JsonElement root,
        SubagentRunner runner,
        CancellationToken cancellationToken)
    {
        var (ids, err) = ReadTargetJobIds(root);
        if (err is not null) return new(call.Id, false, err);

        List<SubagentThread> targets;
        if (ids is { Count: > 0 })
        {
            targets = new List<SubagentThread>(ids.Count);
            foreach (var id in ids)
            {
                var t = runner.Threads.FindAccessible(id, runner.ParentJobId);
                if (t is null) return new(call.Id, false, $"未找到子代理任务 '{id}'。");
                targets.Add(t);
            }
        }
        else
        {
            targets = runner.Threads.ListAccessible(runner.ParentJobId, runningOnly: true).ToList();
            if (targets.Count == 0)
                return new(call.Id, true, "当前没有运行中的子代理需要停止。");
        }

        var activeTasks = new List<Task>();
        var stoppedIds = new List<string>();
        var alreadyIdle = new List<string>();
        foreach (var thread in targets)
        {
            var active = thread.ActiveTask;
            if (thread.RequestStop())
            {
                stoppedIds.Add(thread.JobId);
                if (active is not null) activeTasks.Add(active);
            }
            else
            {
                alreadyIdle.Add(thread.JobId);
            }
        }

        if (activeTasks.Count > 0)
        {
            try
            {
                using var settle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                settle.CancelAfter(TimeSpan.FromSeconds(5));
                await Task.WhenAll(activeTasks).WaitAsync(settle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch { }
        }

        var parts = new List<string>();
        if (stoppedIds.Count > 0)
            parts.Add($"已停止 {stoppedIds.Count} 个子代理：{string.Join(", ", stoppedIds)}（已完成历史已保留，可用 send 续聊）。");
        if (alreadyIdle.Count > 0)
            parts.Add($"以下任务已处于非运行状态：{string.Join(", ", alreadyIdle)}。");
        return new(call.Id, true, string.Join("\n", parts));
    }

    private static string FormatBackgroundLabel(string name, string? description, string prompt)
    {
        var detail = !string.IsNullOrWhiteSpace(description) ? description.Trim() : prompt.Trim();
        if (detail.Length > 48) detail = detail[..48] + "…";
        return $"subagent:{name} · {detail}";
    }

    private static (IReadOnlyList<string>? Ids, string? Error) ReadTargetJobIds(JsonElement root)
    {
        var single = SubagentResultStore.Id(root)?.Trim();
        var (many, err) = ReadStringArray(root, "jobIds");
        if (err is not null) return (null, err);
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(single)) list.Add(single);
        if (many is not null) list.AddRange(many);
        return list.Count == 0 ? (null, null) : (list.Distinct(StringComparer.Ordinal).ToArray(), null);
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

        var (fork, forkErr) = ReadOptionalBool(elem, "fork");
        if (forkErr is not null) return (null, null, forkErr);
        var (apply, applyErr) = ReadOptionalBool(elem, "apply");
        if (applyErr is not null) return (null, null, applyErr);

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
            Apply: apply == true);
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

    private static (bool? Value, string? Error) ReadOptionalBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return (null, null);
        if (elem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return (null, $"{name} 必须是布尔值。");
        return (elem.GetBoolean(), null);
    }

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
