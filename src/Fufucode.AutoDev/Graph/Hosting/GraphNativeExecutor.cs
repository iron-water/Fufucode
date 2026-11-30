using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.App.Integration;

/// <summary>Runs a project ticket through the same persistent FUMO sessions as Chat.</summary>
public sealed class GraphNativeExecutor : IGraphRunExecutor, IGraphIndependentReviewer
{
    private readonly AppDataLayout _layout;
    private readonly Func<GraphRunRequest, IPluginToolHandler?> _tools;
    private readonly Func<PersistentSession, Task<IDisposable?>>? _attachApproval;
    private readonly Func<string, bool>? _sessionInUse;
    private readonly Func<GraphRunRequest, bool>? _authorize;
    private readonly Func<GraphRunRequest, Task<GraphIntegrationRepairBinding?>>? _resolveRepair;
    private readonly Func<string, bool>? _toolAllowed;
    private readonly string? _thinkingLevel;
    private readonly int? _maxIterations;

    public GraphNativeExecutor(AppDataLayout layout, Func<GraphRunRequest, IPluginToolHandler?> tools,
        Func<PersistentSession, Task<IDisposable?>>? attachApproval = null,
        Func<string, bool>? sessionInUse = null, Func<GraphRunRequest, bool>? authorize = null,
        Func<GraphRunRequest, Task<GraphIntegrationRepairBinding?>>? resolveRepair = null,
        Func<string, bool>? toolAllowed = null, string? thinkingLevel = null, int? maxIterations = null)
    {
        _layout = layout;
        _tools = tools;
        _attachApproval = attachApproval;
        _sessionInUse = sessionInUse;
        _authorize = authorize;
        _resolveRepair = resolveRepair;
        _toolAllowed = toolAllowed;
        _thinkingLevel = thinkingLevel;
        _maxIterations = maxIterations;
    }

    public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress,
        CancellationToken cancellationToken) => ExecuteCoreAsync(request, progress, cancellationToken, independentReview: false);

    Task<GraphRunResult> IGraphIndependentReviewer.ReviewAsync(GraphIndependentReviewRun review, CancellationToken token)
    {
        var path = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_layout.Root, "auto-dev", "independent-review", review.ReviewId)).FullName;
        return ExecuteCoreAsync(new(review.ReviewId, review.TicketId, "", path, review.Prompt,
            new() { Model = review.Model, BudgetMinutes = review.BudgetMinutes })
        {
            Identity = new("independent-verifier", GraphExecutionRole.Verifier, [], review.TicketId, review.ReviewId)
        }, null, token, independentReview: true);
    }

    private async Task<GraphRunResult> ExecuteCoreAsync(GraphRunRequest request, Action<string>? progress,
        CancellationToken cancellationToken, bool independentReview)
    {
        var answerOnly = request.Identity?.RequestBatch is not null;
        // A settled, read-only answer can exhaust its iteration budget after host tools returned.
        // A work turn can have external effects and retains the existing truncation semantics.
        string Status(SessionOutcome outcome) =>
            answerOnly && outcome == SessionOutcome.Truncated ? "Failed" : outcome.ToString();
        var answerIterations = request.ResponsibilitySettings?.AnswerIterations ?? request.Options.Adaptation.AnswerIterations;
        var manager = new PersistentSessionManager(string.Empty, string.Empty, _layout)
        { NativeMaxIterations = answerOnly ? Math.Min(_maxIterations ?? answerIterations, answerIterations) : _maxIterations };
        if (independentReview) manager.SetProjectTrustDecision(request.ProjectPath, ProjectTrustDecision.DoNotTrust);
        Fufucode.Core.Automation.ManagedDevelopmentWorkspace? workspace = null;
        var repair = independentReview || _resolveRepair is null ? null : await _resolveRepair(request).ConfigureAwait(false);
        using var repairLease = repair is null ? null : new System.IO.FileStream(
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(repair.JournalPath)!, "repair-execution.lock"),
            System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None);
        // Neither the purpose owner nor a delegated writer may fall back to the main worktree.
        if (request.Identity is null) throw new InvalidOperationException("A managed run requires a host-issued identity.");
        if (request.Identity.CanWrite && repair is null)
        {
            var trust = manager.GetProjectTrustStatus(request.ProjectPath);
            if (trust.RequiresDecision) throw new ProjectTrustDecisionRequiredException(trust);
            var created = await Fufucode.Core.Automation.ManagedDevelopmentWorkspace.CreateForExecutionAsync(request.ProjectPath,
                System.IO.Path.Combine(_layout.Root, "auto-dev", "workspaces"), cancellationToken).ConfigureAwait(false);
            if (created.Status != Fufucode.Core.Automation.ManagedWorkspaceStatus.Ready || created.Workspace is null)
                return new("Failed", "", created.Status + ": " + (created.Error ?? "Workspace creation did not succeed.")) { NoSideEffectsDispatched = true };
            workspace = created.Workspace;
            // A generated path must not bypass the original project's trust boundary.
            manager.SetProjectTrustDecision(workspace.Manifest.WorktreePath,
                trust.Decision ?? ProjectTrustDecision.DoNotTrust);
        }
        var executionPath = repair?.WorktreePath ?? workspace?.Manifest.WorktreePath ?? request.ProjectPath;
        if (workspace is not null || repair is not null) manager.NativeManagedWorkspaceRoot = executionPath;
        if (repair is not null)
        {
            var trust = manager.GetProjectTrustStatus(request.ProjectPath);
            if (trust.RequiresDecision) throw new ProjectTrustDecisionRequiredException(trust);
            manager.SetProjectTrustDecision(executionPath, trust.Decision ?? ProjectTrustDecision.DoNotTrust);
        }
        var executionAudit = new Fufucode.Core.Automation.ManagedExecutionJournal(
            System.IO.Path.Combine(_layout.Root, "auto-dev", "execution-audit", request.RunId),
            request.TicketId, request.RunId, executionPath);
        var unknownExternalEffects = 0;
        var possibleExternalEffects = 0;
        manager.NativeHostExecutionAudit = (call, state, pid) =>
        {
            if (state == "host-dispatching")
            {
                if (!call.Name.StartsWith("graph_", StringComparison.Ordinal) &&
                    call.Name is not ("read_file" or "list_dir" or "glob_files" or "grep_search" or "update_plan"))
                {
                    Interlocked.Exchange(ref possibleExternalEffects, 1);
                    executionAudit.Record(call, state, pid);
                }
                return;
            }
            executionAudit.Record(call, state, pid);
            if (call.Name == "run_command" && state == "effects-unknown") Interlocked.Exchange(ref unknownExternalEffects, 1);
        };
        var handler = independentReview ? null : _tools(request);
        bool VisibleTool(string name) => !independentReview && !cancellationToken.IsCancellationRequested &&
            (_authorize?.Invoke(request) ?? true) &&
            (_toolAllowed?.Invoke(name) ?? true) &&
            (!answerOnly || GraphToolHandler.IsAnswerTool(name) || name is "read_file" or "list_dir" or "glob_files" or "grep_search") &&
            (request.Identity.CanWrite && (workspace is not null || repair is not null) ||
                name.StartsWith("graph_", StringComparison.Ordinal) ||
                name is "read_file" or "list_dir" or "glob_files" or "grep_search" or "update_plan");
        manager.NativeHostToolVisible = VisibleTool;
        manager.NativeHostToolAllowed = name => VisibleTool(name) &&
            (!request.HandoffRequired || name.StartsWith("graph_", StringComparison.Ordinal) ||
                name is "read_file" or "list_dir" or "glob_files" or "grep_search" or "update_plan" ||
                handler is GraphToolHandler graphHandler && graphHandler.AllowsHandoffEffects());
        manager.NativePluginToolProviders = () => handler is null ? [] : [new GraphApplicationToolDispatcher(handler)];
        PersistentSession? session = null;
        IDisposable? approval = null;
        var settled = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new StringBuilder();
        var outputGate = new object();
        string? error = null;
        var assistant = false;
        var dispatched = false;
        bool captured = false;
        void OnEvent(object? sender, SessionEvent item)
        {
            switch (item)
            {
                case SessionEvent.MessageStarted started:
                    assistant = started.Role == MessageRole.Assistant;
                    break;
                case SessionEvent.TextAppended text when assistant:
                    lock (outputGate) output.Append(text.Delta);
                    break;
                case SessionEvent.ToolCallStatusChanged tool:
                    progress?.Invoke(tool.StatusText ?? tool.Status.ToString());
                    break;
                case SessionEvent.SessionError failed:
                    error = failed.Message;
                    break;
                case SessionEvent.TurnSettled terminal:
                    settled.TrySetResult(terminal);
                    break;
            }
        }
        string Collected() { lock (outputGate) return output.ToString(); }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A discussion currently displayed in Chat owns its session lease. Background work gets
            // its own run session; the ticket context keeps the discussion's identity and correspondence.
            var resume = workspace is null && repair is null && !string.IsNullOrWhiteSpace(request.SessionId)
                && _sessionInUse?.Invoke(request.SessionId) != true;
            session = resume
                ? await manager.ResumeAsync(request.SessionId!, cancellationToken).ConfigureAwait(false)
                : await manager.CreateAsync(executionPath, "工作 / " + request.TicketId,
                    cancellationToken, BackendId.NativeCSharp).ConfigureAwait(false);
            if (!independentReview && workspace is null && repair is null && session.Project.Id != request.ProjectId)
                throw new InvalidOperationException("工单会话与项目身份不一致。");
            session.Chat.Event += OnEvent;
            if (_attachApproval is not null && !answerOnly && !independentReview) approval = await _attachApproval(session).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(request.Options.Model))
            {
                var response = await session.Coordinator.SetModelAsync(request.Options.Provider,
                    request.Options.Model, cancellationToken).ConfigureAwait(false);
                if (!response.Success) throw new InvalidOperationException(response.Error);
            }
            if (_thinkingLevel is not null)
            {
                var response = await session.Coordinator.SetThinkingLevelAsync(_thinkingLevel, cancellationToken).ConfigureAwait(false);
                if (!response.Success) throw new InvalidOperationException(response.Error);
            }
            await session.Coordinator.SetExecutionModeAsync("auto", cancellationToken).ConfigureAwait(false);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromMinutes(request.Options.BudgetMinutes));
            dispatched = true;
            var executionPrompt = workspace is null && repair is null ? request.Prompt :
                $"Host execution workspace: {executionPath}\nOriginal project identity (not a writable path): {request.ProjectPath}\nAll file tools and command cwd must use relative paths under the execution workspace. Never write to the original project absolute path. Candidate changes are collected by the host.\n" +
                (repair is null ? "" : "This is an existing integration repair tree. Resolve the retained Git conflicts/build failures, preserve both candidates and established acceptance tests, and commit the repaired integration in this tree. The host will require fresh validation; do not claim delivery from your own tests.\n") + request.Prompt;
            var before = session.Coordinator.GetUsage().Session;
            await session.Coordinator.SendPromptAsync(executionPrompt, cancellationToken: budget.Token).ConfigureAwait(false);
            var result = await settled.Task.WaitAsync(budget.Token).ConfigureAwait(false);
            var usage = session.Coordinator.GetUsage().Session;
            if (repair is not null && result.Outcome == SessionOutcome.Completed)
            {
                if (cancellationToken.IsCancellationRequested || _authorize?.Invoke(request) == false)
                    throw new OperationCanceledException(cancellationToken);
                var transaction = await Fufucode.Core.Automation.ManagedGitIntegration.LoadAsync(repair.JournalPath, cancellationToken).ConfigureAwait(false);
                await Fufucode.Core.Automation.ManagedGitIntegration.RefreshPreparedAsync(transaction, cancellationToken).ConfigureAwait(false);
            }
            var delivery = repair is not null ? "IntegrationRepairReady" : workspace is null ? "NoCodeCandidateExpected" :
                (await workspace.CaptureCandidateAsync(CancellationToken.None).ConfigureAwait(false)).PatchSize > 0
                    ? "CandidateReady" : "EmptyCandidate";
            captured = true;
            return new GraphRunResult(Volatile.Read(ref unknownExternalEffects) != 0 || error?.Contains("MANAGED_PROCESS_TERMINATION_UNKNOWN", StringComparison.Ordinal) == true ? "Unknown" : Status(result.Outcome), Collected(), error ??
                (result.Outcome == SessionOutcome.Completed ? null : result.Summary), session.Session.Id)
            {
                CandidateManifestPath = workspace?.ManifestPath, DeliveryStatus = delivery,
                CleanRequestCheckpoint = delivery == "EmptyCandidate" && error is null && Volatile.Read(ref possibleExternalEffects) == 0,
                ModelUsage = usage.AssistantMessageCount > before.AssistantMessageCount
                    ? new(session.Chat.CurrentModel, (usage.Input.Value ?? 0) - (before.Input.Value ?? 0),
                        (usage.Output.Value ?? 0) - (before.Output.Value ?? 0)) : null
            };
        }
        catch (OperationCanceledException)
        {
            if (session is null) return new GraphRunResult("Interrupted", Collected(), "派发前已取消。") { NoSideEffectsDispatched = !dispatched };
            try
            {
                // A cancellation request is not a terminal state until the actual session converges.
                await session.Coordinator.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                if (Volatile.Read(ref unknownExternalEffects) != 0)
                    return new GraphRunResult("Unknown", Collected(), "受管进程已请求停止，但外部副作用尚未核实。", session.Session.Id) { CandidateManifestPath = workspace?.ManifestPath };
                if (settled.Task.IsCompletedSuccessfully)
                {
                    var result = await settled.Task.ConfigureAwait(false);
                    return new GraphRunResult(Status(result.Outcome), Collected(), result.Summary, session.Session.Id)
                    { CandidateManifestPath = workspace?.ManifestPath };
                }
                if (session.Chat.Activity == SessionActivity.Idle)
                    return new GraphRunResult("Interrupted", Collected(), "原执行会话已确认停止。", session.Session.Id) { CandidateManifestPath = workspace?.ManifestPath };
                return new GraphRunResult("Unknown", Collected(), "停止请求已发出，尚无执行终态确认。", session.Session.Id) { CandidateManifestPath = workspace?.ManifestPath };
            }
            catch (Exception stopError)
            {
                return new GraphRunResult("Unknown", Collected(), "停止未确认：" + stopError.Message, session.Session.Id) { CandidateManifestPath = workspace?.ManifestPath };
            }
        }
        catch (Exception failed)
        {
            return new GraphRunResult(dispatched ? "Unknown" : "Failed", Collected(), failed.Message, session?.Session.Id) { CandidateManifestPath = workspace?.ManifestPath, NoSideEffectsDispatched = !dispatched };
        }
        finally
        {
            try
            {
                if (!captured && workspace is not null)
                {
                    // Preserve interrupted candidates without allowing capture failure to leak a session lease.
                    await workspace.CaptureCandidateAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                approval?.Dispose();
                if (session is not null)
                {
                    session.Chat.Event -= OnEvent;
                    await session.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

}
