using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.App.Integration;

public sealed class GraphNativeExecutor(AppDataLayout layout, Func<GraphRunRequest, IPluginToolHandler?> tools,
    Func<PersistentSession, Task<IDisposable?>>? attachApproval = null, Func<string, bool>? sessionInUse = null,
    Func<GraphRunRequest, bool>? authorize = null, Func<GraphRunRequest, Task<GraphIntegrationRepairBinding?>>? resolveRepair = null,
    Func<string, bool>? toolAllowed = null, string? thinkingLevel = null, int? maxIterations = null) : IGraphRunExecutor, IGraphIndependentReviewer, IGraphWorkspaceReconciler
{
    internal Func<NativeCSharpChatSession, Task>? ConfigureSession { get; init; }
    public void Reconcile(GraphSnapshot snapshot)
    {
        var ws = new WorkspaceService(layout.Root); if (!Directory.Exists(ws.Pool.Views)) return;
        ws.ReconcileGraphAsync(snapshot.ProjectId, snapshot.Tickets.Where(t => t.Status is not ("Done" or "Cancelled")).Select(t => t.Id).ToHashSet(), default).GetAwaiter().GetResult();
    }
    public async Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken token)
    {
        var identity = request.Identity ?? throw new UnauthorizedAccessException("Graph 没有签发任务身份。");
        bool Authorized() => !token.IsCancellationRequested && identity.RunId == request.RunId && identity.TicketId == request.TicketId && (authorize?.Invoke(request) ?? true);
        if (!Authorized()) throw new UnauthorizedAccessException("Graph 执行授权无效。");
        var manager = new PersistentSessionManager("", "", layout); var source = manager.Metadata.GetProject(request.ProjectId);
        if (!string.Equals(source.Path, Path.GetFullPath(request.ProjectPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new UnauthorizedAccessException("项目身份不匹配。");
        bool Trusted() => manager.GetProjectTrustStatus(source.Path).Decision == ProjectTrustDecision.Trust;
        var ws = new WorkspaceService(layout.Root); var repair = resolveRepair is null ? null : await resolveRepair(request);
        var view = ws.FindGraph(source.Id, request.TicketId) ?? await ws.ForkAsync(new(source.Path, source.Path, source.Id, request.TicketId, "graph", Trusted: Trusted, Concurrency: request.Options.Concurrency),
            repair is not null ? await GraphWorkspaceRepair.Basis(layout, repair, token) : request.BaseCommit ?? await ManagedGitIntegration.GetIntegratedCommitAsync(source.Path, token) ?? "HEAD", token);
        if (request.BaseCommit is not null && view.BaseCommit != request.BaseCommit) throw new InvalidOperationException("已有任务视图使用不同基线。");
        var cwd = view.Root; var wi = view.Record.Identity;
        request.ObserveWorkspace?.Invoke("opened", cwd, wi.BaseCommit!);
        var handler = tools(request); bool Writer() => identity.CanWrite && identity.RequestBatch is not { Length: > 0 } && (!request.HandoffRequired || handler is GraphToolHandler g && g.AllowsHandoffEffects());
        var graphNames = handler?.Registrations.Select(t => t.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        Func<IReadOnlyList<IPureToolDispatcher>>? graphPlugins = handler is null
            ? null
            : () => [new PluginToolHandlerDispatcher(handler)];
        var allowed = identity.CanWrite || graphNames.Count > 0 ? ToolEffect.All : ToolEffect.Read | ToolEffect.Session;
        manager.BindKernel = (_, _) => new(new("graph", cwd, allowed)
        {
            WorkspaceIdentity = wi,
            CheckpointPerRound = true,
            GrantCeiling = identity.CanWrite ? ModelGrant.All : ModelGrant.None,
            Budget = new(maxIterations, TimeSpan.FromMinutes(request.Options.BudgetMinutes)),
            RoundCheckpoint = id => request.ObserveWorkspace?.Invoke("checkpoint", cwd, id),
            Authorize = d => Authorized() && (toolAllowed?.Invoke(d.Name) ?? true) && (graphNames.Contains(d.Name) || d.PlanSafe || (identity.CanWrite && Writer()))
        }, Plugins: graphPlugins);
        // Never borrow a linked discussion (or the author's generation) for an execution session.
        await using var session = await manager.CreateAsync(source.Path, "Graph · " + request.TicketId, token, BackendId.NativeCSharp);
        if (sessionInUse?.Invoke(session.Session.Id) == true) throw new IOException("执行会话已被另一个宿主打开。");
        var chat = (NativeCSharpChatSession)session.Chat;
        if (ConfigureSession is not null) await ConfigureSession(chat);
        if (request.RetryCheckpoint is { } id) await chat.WorkspaceTimeline!.History.RestoreAsync(id, token);
        using var approvals = attachApproval is null ? null : await attachApproval(session);
        var model = request.ResponsibilitySettings?.Model ?? request.Options.Model;
        var instructions = view.Record.Provider == "git" ? "这是 detached git worktree；不要修改来源分支或远端。" : "这是独立仓库；仅基线及其祖先可达，不提供用户分支或远端。";
        var result = await Run(session, request.Prompt + "\n" + instructions + " 视图内的提交和未提交改动均计入候选补丁。", model, progress, token, graphNames);
        if (result.Status != "Completed" || !Authorized()) return result with { Status = result.Status == "Completed" ? "Interrupted" : result.Status };
        if (repair is not null) { await GraphWorkspaceRepair.Finish(layout, repair, view, () => Authorized() && Writer(), token); return result with { DeliveryStatus = "IntegrationRepair" }; }
        if (!identity.CanWrite || identity.RequestBatch is { Length: > 0 }) return result with { DeliveryStatus = "NoCodeCandidateExpected" };
        var patch = await view!.PublishAsync(token);
        if (patch.Patch.Length == 0) return result with { DeliveryStatus = "EmptyCandidate", CleanRequestCheckpoint = result.NoSideEffectsDispatched };
        if (!Writer()) throw new UnauthorizedAccessException("任务尚无交付授权。");
        var manifest = await GraphWorkspaceCandidate.Save(layout, view, patch, request.RunId, token);
        return result with { CandidateManifestPath = manifest, DeliveryStatus = "CandidateReady" };
    }
    private async Task<GraphRunResult> Run(PersistentSession session, string prompt, string? model, Action<string>? progress, CancellationToken ct, IReadOnlySet<string>? graphNames = null)
    {
        var chat = (NativeCSharpChatSession)session.Chat;
        if (!string.IsNullOrWhiteSpace(model)) chat.SetModel(model); if (!string.IsNullOrWhiteSpace(thinkingLevel)) chat.SetThinkingLevel(thinkingLevel);
        var end = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? _, SessionEvent e) { if (e is SessionEvent.TurnSettled s) end.TrySetResult(s); else if (e is SessionEvent.TextAppended text) progress?.Invoke(text.Delta); }
        chat.Event += Observe;
        try
        {
            await chat.SendAsync(prompt, ct); var done = await end.Task.WaitAsync(ct); var events = chat.KernelEvents.Read();
            var output = events.LastOrDefault(e => e.Message?.Role == PureAgentRole.Assistant)?.Message?.Content ?? "";
            return new(done.Outcome.ToString(), output, done.Outcome == SessionOutcome.Completed ? null : done.Summary, session.Session.Id)
            {
                NoSideEffectsDispatched = !events.Any(e => e.Kind == "dispatched" &&
                    !(graphNames is not null && e.Call is { } call && graphNames.Contains(call.Name)) &&
                    (e.ExternalEffects || ((e.Effects ?? ToolEffect.Unknown) & ~(ToolEffect.Read | ToolEffect.Session)) != 0)),
                ModelUsage = new(events.LastOrDefault(e => e.Frame is not null)?.Frame?.Model, events.Sum(e => e.Usage?.InputTokens ?? 0), events.Sum(e => e.Usage?.OutputTokens ?? 0))
            };
        }
        catch (OperationCanceledException) { await chat.StopAsync(); throw; }
        finally { chat.Event -= Observe; }
    }
    async Task<GraphRunResult> IGraphIndependentReviewer.ReviewAsync(GraphIndependentReviewRun review, CancellationToken token)
    {
        var path = review.Repository ?? throw new InvalidDataException("审查缺少来源项目。"); var manager = new PersistentSessionManager("", "", layout);
        manager.BindKernel = (_, _) => new(new("graph-review", path, ToolEffect.None) { GrantCeiling = ModelGrant.None, Budget = new(1, TimeSpan.FromMinutes(review.BudgetMinutes)), Authorize = _ => false });
        await using var session = await manager.CreateAsync(path, "Graph review · " + review.ReviewId, token, BackendId.NativeCSharp);
        return await Run(session, review.Prompt, review.Model, null, token);
    }
}
