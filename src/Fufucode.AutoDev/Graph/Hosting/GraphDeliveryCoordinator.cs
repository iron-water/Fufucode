using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.App.Integration;

/// <summary>Mechanical delivery at natural checkpoints. No model role, no inbox-driven wakeups.
/// A model proposes validation; the host independently authorizes, executes and binds it to Git.</summary>
internal sealed class GraphDeliveryCoordinator : IDisposable
{
    private readonly GraphProjectService graph;
    private readonly GraphDevelopmentHost host;
    private readonly CancellationTokenSource lifetime;
    private readonly bool allowPublication;
    private readonly HashSet<string> attempted = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private bool pending, running, disposed;
    private Task drain = Task.CompletedTask;

    internal GraphDeliveryCoordinator(GraphProjectService graph, GraphDevelopmentHost host,
        CancellationToken cancellationToken = default, bool allowPublication = true)
    {
        this.graph = graph; this.host = host;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        this.allowPublication = allowPublication;
        graph.Changed += Changed;
        Changed();
    }
    private void Changed()
    {
        lock (gate)
        {
            if (disposed) return;
            pending = true;
            if (running) return;
            running = true;
            drain = Task.Run(DrainAsync);
        }
    }

    internal async Task WaitForIdleAsync(CancellationToken token)
    {
        while (true)
        {
            Task work;
            lock (gate)
            {
                if (!running) return;
                work = drain;
            }
            await work.WaitAsync(token).ConfigureAwait(false);
        }
    }
    private async Task DrainAsync()
    {
        try
        {
            while (true)
            {
                lock (gate) { if (!pending || disposed) return; pending = false; }
                var snapshot = graph.ReadSnapshot();
                if (allowPublication && graph.ReadOptions().AutoPublish)
                {
                    foreach (var version in snapshot.Entries.Where(e => e.Kind == "integration-version" && e.Actor == "host" &&
                        snapshot.Tickets.Any(t => t.Id == e.TicketId && t.Status == "Done")))
                    {
                        using var versionData = JsonDocument.Parse(version.Text);
                        var journal = versionData.RootElement.GetProperty("journalPath").GetString()!;
                        var target = await host.ReadTargetHeadAsync(lifetime.Token).ConfigureAwait(false);
                        lock (gate) { if (!attempted.Add("publish:" + journal + ":" + target)) continue; }
                        try { await host.PublishIntegratedAsync(journal, target, lifetime.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
                        { graph.RecordHostInspection(version.TicketId!, JsonSerializer.Serialize(new { phase = "pending-publication", error = error.Message })); }
                    }
                }
                foreach (var ticket in snapshot.Tickets.Where(t => t.Status == "Review"))
                {
                    var run = snapshot.Runs.Where(r => r.TicketId == ticket.Id && r.Status == "Completed")
                        .OrderByDescending(r => r.StartedUtc).FirstOrDefault();
                    if (run is null) continue;
                    var receipt = snapshot.Entries.FirstOrDefault(e => e.Kind == "run-result" && e.Reference == run.Id && e.Actor == "executor");
                    if (receipt is null) continue;
                    if (GraphRunEntry.TryGetDeliveryStatus(receipt) is "DelegatedWork" or "EmptyCandidate") continue;
                    if (GraphRunEntry.TryGetCandidateManifestPath(receipt) is not { } manifestPath) continue;
                    GraphValidationProposal? proposal = null;
                    var proposalEntry = snapshot.Entries.Where(e => e.TicketId == ticket.Id && e.Kind == "validation-proposal" && e.Actor == "agent")
                        .OrderByDescending(e => e.CreatedUtc).FirstOrDefault(e =>
                        {
                            var parsed = GraphRunEntry.TryParseValidationProposal(e);
                            if (parsed?.RunId != run.Id) return false;
                            proposal = parsed;
                            return true;
                        });
                    if (proposalEntry is null || proposal is null) continue;
                    var repairTicketIds = snapshot.Entries.Where(e => e.Kind == "integration-repair" && e.TicketId is not null &&
                        JsonSerializer.Deserialize<GraphIntegrationRepairBinding>(e.Text, GraphStorage.Json)?.OriginalTicketId == ticket.Id)
                        .Select(e => e.TicketId!).ToHashSet(StringComparer.Ordinal);
                    var repairRuns = snapshot.Runs.Where(r => repairTicketIds.Contains(r.TicketId) && r.Status == "Completed")
                        .OrderByDescending(r => r.StartedUtc).ToArray();
                    var authorizationVersion = JsonSerializer.Serialize(graph.ReadOptions()) + ":" + string.Join(",",
                        snapshot.Entries.Where(e => e.Kind is "Veto" or "Stop" or "veto-lifted" or "purpose" or "options").Select(e => e.Id + e.Text));
                    var key = run.Id + ":" + proposalEntry.Id + ":" + string.Join(",", repairRuns.Select(r => r.Id)) + ":" + authorizationVersion;
                    lock (gate)
                    {
                        if (!attempted.Add(key) || disposed) continue;
                    }
                    using var authorization = new GraphValidationAuthorization(graph, ticket.Id, lifetime.Token);
                    GraphCandidateValidation? candidate = null;
                    try
                    {
                        graph.RequireDeliveryAuthorization(ticket.Id);
                        if (!ticket.Acceptance.All(a => proposal.CoveredCriteria.Contains(a, StringComparer.Ordinal)))
                            throw new InvalidOperationException("Validation proposal does not cover the complete current acceptance contract.");
                        var token = authorization.Token;
                        candidate = await host.ValidateCandidateAsync(ticket.Id, manifestPath,
                            new(proposal.Executable, proposal.Arguments, TimeSpan.FromSeconds(proposal.TimeoutSeconds)), token).ConfigureAwait(false);
                        if (!host.VerifyCurrent(candidate)) throw new InvalidOperationException("Candidate verification did not pass: " + candidate.Receipt.Status + " " + candidate.Receipt.Error);
                        var repairedJournal = await host.FindPendingIntegrationJournalAsync(ticket.Id, run.Id, token).ConfigureAwait(false);
                        foreach (var repairRun in repairRuns)
                        {
                            var binding = await host.GetIntegrationRepairBindingAsync(repairRun.TicketId, token).ConfigureAwait(false);
                            if (binding?.OriginalTicketId == ticket.Id) { repairedJournal = binding.JournalPath; break; }
                        }
                        if (repairedJournal is null) await host.IntegrateCandidateAsync(candidate, token).ConfigureAwait(false);
                        else await host.ResumeIntegrationAsync(candidate, repairedJournal, token).ConfigureAwait(false);
                        var verified = await host.ValidateIntegratedAsync(candidate,
                            new(proposal.Executable, proposal.Arguments, TimeSpan.FromSeconds(proposal.TimeoutSeconds)), token).ConfigureAwait(false);
                        if (!host.VerifyIntegratedCurrent(verified)) throw new InvalidOperationException("Integrated validation did not pass: " + verified.Receipt.Status + " " + verified.Receipt.Error);
                        await host.CompleteInternalWorkAsync(verified, proposal.CoveredCriteria, "active_goal",
                            "Internal versioned work completed; the project goal and product acceptance remain separate.", token).ConfigureAwait(false);
                        if (allowPublication && graph.ReadOptions().AutoPublish)
                            await host.PublishIntegratedAsync(host.GetIntegrationJournalPath(verified), token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // A diagnostic does not complete work, change its acceptance, or turn a claim into a fact.
                        graph.RecordHostInspection(ticket.Id, JsonSerializer.Serialize(new { phase = "automatic-delivery", runId = run.Id, error = error.Message }));
                        if (candidate is not null && error is not (UnauthorizedAccessException or OperationCanceledException or GraphIndependentReviewException))
                        {
                            try
                            {
                                var journal = host.GetIntegrationJournalPath(candidate);
                                await host.CreateIntegrationRepairAsync(journal, error.Message, lifetime.Token).ConfigureAwait(false);
                            }
                            catch (Exception repairError) when (repairError is InvalidOperationException or IOException or UnauthorizedAccessException)
                            { graph.RecordHostInspection(ticket.Id, JsonSerializer.Serialize(new { phase = "repair-not-started", error = repairError.Message })); }
                        }
                    }
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { System.Diagnostics.Trace.TraceWarning("AutoDev delivery coordinator: " + error.Message); }
        finally
        {
            lock (gate)
            {
                running = false;
                if (pending && !disposed) { running = true; drain = Task.Run(DrainAsync); }
            }
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        graph.Changed -= Changed;
        lifetime.Cancel();
    }
}
