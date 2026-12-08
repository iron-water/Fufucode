using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.AutoDev.Graph;
using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.App.Integration;

public sealed class GraphNativeExecutor(
    AppDataLayout layout,
    Func<GraphRunRequest, GraphToolHandler?> tools,
    Func<IChatSession, Task<IDisposable?>>? attachApproval = null,
    Func<string, bool>? sessionInUse = null,
    Func<GraphRunRequest, bool>? authorize = null,
    Func<GraphRunRequest, Task<GraphIntegrationRepairBinding?>>? resolveRepair = null,
    Func<string, bool>? toolAllowed = null,
    string? thinkingLevel = null,
    int? maxIterations = null,
    IReadOnlyList<string>? allowedToolNames = null,
    string? defaultBackend = null) : IGraphRunExecutor, IGraphIndependentReviewer, IGraphWorkspaceReconciler
{
    /// <summary>离线单测接缝：仅当测试注入内存假模型客户端（<see cref="IPureModelClient"/>）时走进程内内核。</summary>
    internal Func<NativeCSharpChatSession, Task>? ConfigureSession { get; init; }

    /// <summary>测试接缝：进程内 <c>HostRuntime</c> 测试时设为 false，避免再拉起外部 <c>FumoHost</c> 进程。</summary>
    internal bool StartHostForTesting { get; init; } = true;

    public void Reconcile(GraphSnapshot snapshot)
    {
        var ws = new WorkspaceService(layout.Root);
        if (!Directory.Exists(ws.Pool.Views)) return;
        ws.ReconcileGraphAsync(snapshot.ProjectId,
            snapshot.Tickets.Where(t => t.Status is not ("Done" or "Cancelled")).Select(t => t.Id).ToHashSet(),
            default).GetAwaiter().GetResult();
    }

    public async Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken token)
    {
        var identity = request.Identity ?? throw new UnauthorizedAccessException("Graph 没有签发任务身份。");
        bool Authorized() => !token.IsCancellationRequested && identity.RunId == request.RunId &&
            identity.TicketId == request.TicketId && (authorize?.Invoke(request) ?? true);
        if (!Authorized()) throw new UnauthorizedAccessException("Graph 执行授权无效。");

        var metadata = new DesktopMetadataStore(layout);
        var source = metadata.GetProject(request.ProjectId);
        if (!string.Equals(source.Path, Path.GetFullPath(request.ProjectPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new UnauthorizedAccessException("项目身份不匹配。");

        bool Trusted() => new PersistentSessionManager("", "", layout).GetProjectTrustStatus(source.Path).Decision == ProjectTrustDecision.Trust;
        var ws = new WorkspaceService(layout.Root);
        var repair = resolveRepair is null ? null : await resolveRepair(request).ConfigureAwait(false);
        var view = ws.FindGraph(source.Id, request.TicketId) ?? await ws.ForkAsync(
            new(source.Path, source.Path, source.Id, request.TicketId, "graph", Trusted: Trusted, Concurrency: request.Options.Concurrency),
            repair is not null
                ? await GraphWorkspaceRepair.Basis(layout, repair, token).ConfigureAwait(false)
                : request.BaseCommit ?? await ManagedGitIntegration.GetIntegratedCommitAsync(source.Path, token).ConfigureAwait(false) ?? "HEAD",
            token).ConfigureAwait(false);
        if (request.BaseCommit is not null && view.BaseCommit != request.BaseCommit)
            throw new InvalidOperationException("已有任务视图使用不同基线。");

        var cwd = view.Root;
        var wi = view.Record.Identity;
        request.ObserveWorkspace?.Invoke("opened", cwd, wi.BaseCommit!);

        var handler = tools(request);
        bool Writer() => identity.CanWrite && identity.RequestBatch is not { Length: > 0 } &&
            (!request.HandoffRequired || handler?.AllowsHandoffEffects() == true);

        var requestedModel = request.ResponsibilitySettings?.Model ?? request.Options.Model;
        var requestedBackend = request.ResponsibilitySettings?.Backend ?? request.Options.Backend ?? defaultBackend;
        var (backendId, model) = ResolveBackendAndModel(requestedBackend, requestedModel);
        var instructions = view.Record.Provider == "git"
            ? "这是 detached git worktree；不要修改来源分支或远端。"
            : "这是独立仓库；仅基线及其祖先可达，不提供用户分支或远端。";
        var prompt = request.Prompt + "\n" + instructions + " 视图内的提交和未提交改动均计入候选补丁。";

        GraphRunResult result = ConfigureSession is not null
            ? await ExecuteInProcessForTestingAsync(source, request, identity, cwd, wi, handler, Authorized, Writer, prompt, model, progress, token).ConfigureAwait(false)
            : await ExecuteViaHostAsync(source, request, identity, cwd, wi, view.Record.Provider, handler, Authorized, Writer, prompt, backendId, model, progress, token).ConfigureAwait(false);

        if (result.Status != "Completed" || !Authorized())
            return result with { Status = result.Status == "Completed" ? "Interrupted" : result.Status };
        if (repair is not null)
        {
            await GraphWorkspaceRepair.Finish(layout, repair, view, () => Authorized() && Writer(), token).ConfigureAwait(false);
            return result with { DeliveryStatus = "IntegrationRepair" };
        }
        if (!identity.CanWrite || identity.RequestBatch is { Length: > 0 })
            return result with { DeliveryStatus = "NoCodeCandidateExpected" };

        var patch = await view.PublishAsync(token).ConfigureAwait(false);
        if (patch.Patch.Length == 0)
            return result with { DeliveryStatus = "EmptyCandidate", CleanRequestCheckpoint = result.NoSideEffectsDispatched };
        if (!Writer()) throw new UnauthorizedAccessException("任务尚无交付授权。");
        var manifest = await GraphWorkspaceCandidate.Save(layout, view, patch, request.RunId, token).ConfigureAwait(false);
        return result with { CandidateManifestPath = manifest, DeliveryStatus = "CandidateReady" };
    }

    async Task<GraphRunResult> IGraphIndependentReviewer.ReviewAsync(GraphIndependentReviewRun review, CancellationToken token)
    {
        var path = review.Repository ?? throw new InvalidDataException("审查缺少来源项目。");
        var (backendId, model) = ResolveBackendAndModel(review.Backend ?? defaultBackend, review.Model);
        if (ConfigureSession is not null && backendId == BackendId.NativeCSharp)
        {
            var manager = new PersistentSessionManager("", "", layout);
            manager.BindKernel = (_, _) => new(new("graph-review", path, ToolEffect.None)
            {
                GrantCeiling = ModelGrant.None,
                Budget = new(1, TimeSpan.FromMinutes(review.BudgetMinutes)),
                Authorize = _ => false
            });
            await using var session = await manager.CreateAsync(path, "Graph review · " + review.ReviewId, token, BackendId.NativeCSharp).ConfigureAwait(false);
            var native = (NativeCSharpChatSession)session.Chat;
            await ConfigureSession(native).ConfigureAwait(false);
            return await RunInProcessNativeAsync(session, review.Prompt, model, null, token).ConfigureAwait(false);
        }

        var remoteOptions = new RemoteSessionOptions(layout, "graph-review")
        {
            ClientId = review.ReviewId,
            StartHost = StartHostForTesting,
        };
        var exec = new HostExecutionSpec(
            Identity: "graph-review",
            AllowedEffects: ToolEffect.None,
            GrantCeiling: ModelGrant.None,
            BudgetMinutes: review.BudgetMinutes,
            BlockAllTools: true);
        var createArgs = new HostCreateArgs(
            ProjectPath: path,
            Name: "Graph review · " + review.ReviewId,
            Backend: BackendCapabilities.StorageId(backendId),
            Trust: false,
            ExecutionMode: backendId == BackendId.NativeCSharp ? "plan" : null,
            Model: string.IsNullOrWhiteSpace(model) ? null : model,
            ThinkingLevel: string.IsNullOrWhiteSpace(thinkingLevel) ? null : thinkingLevel,
            MaxIterations: 1,
            Execution: exec);

        await using var remote = await RemoteSession.CreateAsync(remoteOptions, createArgs, token).ConfigureAwait(false);
        await using var chat = new RemoteChatSession(remote);
        return await RunRemoteAsync(remote, chat, review.Prompt, null, token).ConfigureAwait(false);
    }

    private async Task<GraphRunResult> ExecuteViaHostAsync(
        ProjectRecord source,
        GraphRunRequest request,
        GraphExecutionIdentity identity,
        string cwd,
        WorkspaceIdentity wi,
        string? workspaceProvider,
        GraphToolHandler? handler,
        Func<bool> authorized,
        Func<bool> writer,
        string prompt,
        BackendId backendId,
        string? model,
        Action<string>? progress,
        CancellationToken token)
    {
        var delegated = handler?.Capabilities
            .Where(c => toolAllowed?.Invoke(c.Descriptor.Name) ?? true)
            .Select(c => new HostToolSpec(
                c.Descriptor.Definition.Name,
                c.Descriptor.Definition.Description,
                c.Descriptor.Definition.ParametersJsonSchema,
                c.Descriptor.Effects,
                c.Descriptor.TracksOwnCheckpoints))
            .ToArray();

        IReadOnlyList<string>? resolvedAllowedNames = BuildAllowedToolNames(delegated);
        var canWriteNow = identity.CanWrite && writer();
        var allowedEffects = identity.CanWrite ? ToolEffect.All : ToolEffect.Read | ToolEffect.Session;
        var exec = new HostExecutionSpec(
            Identity: "graph",
            Workspace: new HostWorkspaceSpec(
                WorkingDirectory: cwd,
                TaskId: wi.TaskId,
                BaseCommit: wi.BaseCommit,
                Provider: workspaceProvider,
                ManagedWorkspace: true,
                CheckpointPerRound: true,
                RestoreCheckpointId: request.RetryCheckpoint),
            AllowedEffects: allowedEffects,
            GrantCeiling: identity.CanWrite ? ModelGrant.All : ModelGrant.None,
            BudgetMinutes: request.Options.BudgetMinutes,
            AllowedToolNames: resolvedAllowedNames,
            PlanSafeOnly: !canWriteNow,
            DelegatedTools: delegated);

        var remoteOptions = new RemoteSessionOptions(layout, "graph")
        {
            ClientId = request.RunId,
            StartHost = StartHostForTesting,
        };
        var createArgs = new HostCreateArgs(
            ProjectPath: source.Path,
            Name: "Graph · " + request.TicketId,
            Backend: BackendCapabilities.StorageId(backendId),
            Trust: false,
            ExecutionMode: backendId == BackendId.NativeCSharp ? (canWriteNow ? null : "plan") : null,
            Model: string.IsNullOrWhiteSpace(model) ? null : model,
            ThinkingLevel: string.IsNullOrWhiteSpace(thinkingLevel) ? null : thinkingLevel,
            MaxIterations: maxIterations,
            Execution: exec);

        // 绝不借用已打开的讨论会话；每次执行在 FumoHost 中新建独立会话，
        // 统一进入 H6 全局并发/Token 池，并允许 FUI/App 实时旁观与审批介入。
        await using var remote = await RemoteSession.CreateAsync(remoteOptions, createArgs, token).ConfigureAwait(false);
        if (sessionInUse?.Invoke(remote.Id) == true)
            throw new IOException("执行会话已被另一个宿主打开。");

        await using var chat = new RemoteChatSession(remote);
        void OnCheckpoint(HostCheckpointNotice cp) =>
            request.ObserveWorkspace?.Invoke("checkpoint", cp.WorkingDirectory, cp.CheckpointId);
        void OnToolCall(HostToolCallRequest call) => _ = Task.Run(async () =>
        {
            PureToolResult toolResult;
            try
            {
                if (!authorized())
                    toolResult = new PureToolResult(call.CallId, false, "Graph 执行授权已失效。");
                else if (handler is null)
                    toolResult = new PureToolResult(call.CallId, false, "当前任务未挂载 Graph 工具处理器。");
                else if (toolAllowed is not null && !toolAllowed(call.ToolName))
                    toolResult = new PureToolResult(call.CallId, false, $"工具 '{call.ToolName}' 未被当前运行允许。");
                else
                    toolResult = await handler.ExecuteAsync(new PureToolCall(call.CallId, call.ToolName, call.ArgumentsJson), token)
                        .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                toolResult = new PureToolResult(call.CallId, false, ex.GetBaseException().Message);
            }
            try
            {
                await remote.RespondToolCallAsync(call.CallId, toolResult.Success, toolResult.Content, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch { }
        });

        chat.CheckpointObserved += OnCheckpoint;
        chat.ToolCallRequested += OnToolCall;
        try
        {
            using var approvals = attachApproval is null ? null : await attachApproval(chat).ConfigureAwait(false);
            return await RunRemoteAsync(remote, chat, prompt, progress, token).ConfigureAwait(false);
        }
        finally
        {
            chat.CheckpointObserved -= OnCheckpoint;
            chat.ToolCallRequested -= OnToolCall;
        }
    }

    private static async Task<GraphRunResult> RunRemoteAsync(
        RemoteSession remote,
        RemoteChatSession chat,
        string prompt,
        Action<string>? progress,
        CancellationToken ct)
    {
        var end = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamed = new System.Text.StringBuilder();
        void Observe(object? _, SessionEvent e)
        {
            if (e is SessionEvent.TurnSettled settled) end.TrySetResult(settled);
            else if (e is SessionEvent.TextAppended text)
            {
                streamed.Append(text.Delta);
                progress?.Invoke(text.Delta);
            }
        }
        chat.Event += Observe;
        try
        {
            await chat.SendAsync(prompt, ct).ConfigureAwait(false);
            var done = await end.Task.WaitAsync(ct).ConfigureAwait(false);
            var summary = await remote.RunSummaryAsync(ct).ConfigureAwait(false);
            var output = !string.IsNullOrEmpty(summary.LastAssistantText)
                ? summary.LastAssistantText
                : streamed.ToString();
            return new(done.Outcome.ToString(), output, done.Outcome == SessionOutcome.Completed ? null : done.Summary, remote.Id)
            {
                NoSideEffectsDispatched = summary.NoSideEffectsDispatched,
                ModelUsage = new(summary.Model ?? chat.CurrentModel, summary.InputTokens, summary.OutputTokens),
            };
        }
        catch (OperationCanceledException)
        {
            try { await chat.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw;
        }
        finally
        {
            chat.Event -= Observe;
        }
    }

    private async Task<GraphRunResult> ExecuteInProcessForTestingAsync(
        ProjectRecord source,
        GraphRunRequest request,
        GraphExecutionIdentity identity,
        string cwd,
        WorkspaceIdentity wi,
        GraphToolHandler? handler,
        Func<bool> authorized,
        Func<bool> writer,
        string prompt,
        string? model,
        Action<string>? progress,
        CancellationToken token)
    {
        var manager = new PersistentSessionManager("", "", layout);
        Func<IEnumerable<ICapabilityProvider>>? hostCapabilities = handler is null ? null : () => [handler];
        var allowed = identity.CanWrite ? ToolEffect.All : ToolEffect.Read | ToolEffect.Session;
        manager.BindKernel = (_, _) => new(new("graph", cwd, allowed)
        {
            WorkspaceIdentity = wi,
            ManagedWorkspace = true,
            CheckpointPerRound = true,
            GrantCeiling = identity.CanWrite ? ModelGrant.All : ModelGrant.None,
            Budget = new(maxIterations, TimeSpan.FromMinutes(request.Options.BudgetMinutes)),
            RoundCheckpoint = id => request.ObserveWorkspace?.Invoke("checkpoint", cwd, id),
            CapabilityProviders = hostCapabilities,
            Authorize = d => authorized() && (toolAllowed?.Invoke(d.Name) ?? true) && (d.PlanSafe || (identity.CanWrite && writer()))
        });
        await using var session = await manager.CreateAsync(source.Path, "Graph · " + request.TicketId, token, BackendId.NativeCSharp).ConfigureAwait(false);
        if (sessionInUse?.Invoke(session.Session.Id) == true) throw new IOException("执行会话已被另一个宿主打开。");
        var chat = (NativeCSharpChatSession)session.Chat;
        await ConfigureSession!(chat).ConfigureAwait(false);
        if (request.RetryCheckpoint is { } id) await chat.WorkspaceTimeline!.History.RestoreAsync(id, token).ConfigureAwait(false);
        using var approvals = attachApproval is null ? null : await attachApproval(session.Chat).ConfigureAwait(false);
        return await RunInProcessNativeAsync(session, prompt, model, progress, token).ConfigureAwait(false);
    }

    private async Task<GraphRunResult> RunInProcessNativeAsync(PersistentSession session, string prompt, string? model,
        Action<string>? progress, CancellationToken ct)
    {
        var chat = (NativeCSharpChatSession)session.Chat;
        if (!string.IsNullOrWhiteSpace(model)) chat.SetModel(model);
        if (!string.IsNullOrWhiteSpace(thinkingLevel)) chat.SetThinkingLevel(thinkingLevel);
        var end = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? _, SessionEvent e)
        {
            if (e is SessionEvent.TurnSettled s) end.TrySetResult(s);
            else if (e is SessionEvent.TextAppended text) progress?.Invoke(text.Delta);
        }
        chat.Event += Observe;
        try
        {
            await chat.SendAsync(prompt, ct).ConfigureAwait(false);
            var done = await end.Task.WaitAsync(ct).ConfigureAwait(false);
            var events = chat.KernelEvents.Read();
            var output = events.LastOrDefault(e => e.Message?.Role == PureAgentRole.Assistant)?.Message?.Content ?? "";
            return new(done.Outcome.ToString(), output, done.Outcome == SessionOutcome.Completed ? null : done.Summary, session.Session.Id)
            {
                NoSideEffectsDispatched = !events.Any(e => e.Kind == "dispatched" &&
                    (e.ExternalEffects || ((e.Effects ?? ToolEffect.Unknown) & ~(ToolEffect.Read | ToolEffect.Session)) != 0)),
                ModelUsage = new(events.LastOrDefault(e => e.Frame is not null)?.Frame?.Model,
                    events.Sum(e => e.Usage?.InputTokens ?? 0), events.Sum(e => e.Usage?.OutputTokens ?? 0))
            };
        }
        catch (OperationCanceledException) { await chat.StopAsync().ConfigureAwait(false); throw; }
        finally { chat.Event -= Observe; }
    }

    private IReadOnlyList<string>? BuildAllowedToolNames(IReadOnlyList<HostToolSpec>? delegated)
    {
        if (allowedToolNames is { Count: > 0 })
        {
            var set = new HashSet<string>(allowedToolNames, StringComparer.Ordinal);
            if (delegated is not null)
                foreach (var tool in delegated) set.Add(tool.Name);
            return set.ToArray();
        }
        if (toolAllowed is null) return null;
        var candidates = new HashSet<string>(StringComparer.Ordinal)
        {
            "read_file", "list_dir", "glob_files", "grep_search", "write_file", "edit_file",
            "apply_patch", "delete_file", "run_command", "search_web", "fetch_url",
            "update_plan", "recall", "ask_user", "subagent", "load_skill",
        };
        if (delegated is not null)
            foreach (var tool in delegated) candidates.Add(tool.Name);
        return candidates.Where(toolAllowed).ToArray();
    }

    internal static (BackendId Backend, string? Model) ResolveBackendAndModel(string? explicitBackend, string? rawModel)
    {
        var model = string.IsNullOrWhiteSpace(rawModel) ? null : rawModel.Trim();
        if (!string.IsNullOrWhiteSpace(explicitBackend))
            return (BackendCapabilities.Parse(explicitBackend.Trim()), model);

        if (model is not null)
        {
            var colon = model.IndexOf(':');
            if (colon > 0)
            {
                var prefix = model[..colon].Trim();
                if (TryParseKnownBackendPrefix(prefix, out var parsed))
                {
                    var rest = model[(colon + 1)..].Trim();
                    return (parsed, rest.Length == 0 ? null : rest);
                }
            }
        }
        return (BackendId.NativeCSharp, model);
    }

    private static bool TryParseKnownBackendPrefix(string prefix, out BackendId backend)
    {
        switch (prefix.ToLowerInvariant())
        {
            case "fumo" or "native": backend = BackendId.NativeCSharp; return true;
            case "pi": backend = BackendId.Pi; return true;
            case "omp": backend = BackendId.Omp; return true;
            case "claude": backend = BackendId.Claude; return true;
            case "codex": backend = BackendId.Codex; return true;
            case "dsh": backend = BackendId.Dsh; return true;
            default: backend = BackendId.NativeCSharp; return false;
        }
    }
}
