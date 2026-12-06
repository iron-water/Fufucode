using Fufucode.App.Abstractions.Graph;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private void CancelLinkedRepairs(ProjectContext context, string originalTicketId)
    {
        foreach (var entry in ReadSnapshot().Entries.Where(e => e.Kind == "integration-repair" && e.TicketId is not null))
        {
            using var data = System.Text.Json.JsonDocument.Parse(entry.Text);
            var original = data.RootElement.TryGetProperty("OriginalTicketId", out var property) ? property.GetString() :
                data.RootElement.GetProperty("originalTicketId").GetString();
            if (original == originalTicketId && context.Runs.TryGetValue(entry.TicketId!, out var run))
                RequestManagedStop(context, run, "Parent integration delivery authority was stopped or revoked");
        }
    }

    public void AssignHostRepairExecutor(string ticketId)
    {
        lock (_gate)
        {
            HumanOnly();
            var state = ReadOrganizationSnapshot();
            if (state.Responsibilities.Any(r => r.OwnsTicket(ticketId) && r.Role == GraphExecutionRole.Executor))
            { KickQueue(Current); return; }
            var ticket = ReadSnapshot().Tickets.Single(t => t.Id == ticketId);
            var previous = _organizationHostActor; _organizationHostActor = "host";
            try
            {
                DelegateResponsibility(CommandId(), state.Version, "Host delegated ordinary integration repair to an Executor",
                    new GraphResponsibility("repair-executor:" + ticketId, GraphExecutionRole.Executor, ticket.ModuleIds, ticketId));
            }
            finally { _organizationHostActor = previous; }
        }
    }

    public void SupersedeInternalRepair(string ticketId, string reason)
    {
        lock (_gate)
        {
            HumanOnly(); var context = Current;
            var ticket = context.Authority.Atomic((c, tx) =>
            {
                RejectInFlight(context, c, tx, ticketId);
                return GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, ticketId);
            });
            if (ticket.Status is GraphTicketState.Done or GraphTicketState.Cancelled) return;
            if (ticket.Status == GraphTicketState.NeedsReconciliation)
                throw new InvalidOperationException("Unknown repair effects must be reconciled before supersession.");
            Change(context, "Superseded internal integration repair", (c, tx) =>
            {
                context.Authority.StopTicket(CommandId(), ticketId, reason, "host", Now());
                Entry(context, c, tx, ticketId, null, "repair-superseded", reason, null, "host");
                return true;
            });
        }
    }

    public Action<string>? RecoveryProbe { get; set; }

    public void RecordHostInspection(string ticketId, string details)
    {
        lock (_gate)
        {
            HumanOnly();
            Change(Current, "Recorded deterministic host recovery inspection", (c, tx) =>
            {
                Entry(Current, c, tx, ticketId, null, "recovery-inspection", details, null, "host");
                return true;
            });
        }
    }

    private void RequireVersionedDelivery(string ticketId)
    {
        var snapshot = ReadSnapshot();
        var results = snapshot.Entries.Where(e => e.TicketId == ticketId && e.Kind == "run-result" && e.Actor == "executor");
        var requiresCommit = results.Any(e =>
        {
            using var data = System.Text.Json.JsonDocument.Parse(e.Text);
            return data.RootElement.TryGetProperty("candidateManifestPath", out var path) && path.ValueKind == System.Text.Json.JsonValueKind.String ||
                data.RootElement.TryGetProperty("deliveryStatus", out var status) && status.GetString() is "CandidateReady" or "EmptyCandidate";
        });
        if (requiresCommit && !snapshot.Entries.Any(e => e.TicketId == ticketId && e.Kind == "integration-version" && e.Actor == "host"))
            throw new InvalidOperationException("Repository work requires a host-verified integration commit before Done; candidate completion is not integration.");
    }

    public TimeSpan RemainingExecutionBudget()
    {
        lock (_gate)
        {
            var context = Current;
            return context.Authority.Atomic((c, tx) =>
            {
                var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
                return TimeSpan.FromMilliseconds(Math.Max(0, project.Options.BudgetMinutes * 60_000L -
                    (project.BudgetStartedUtc is null ? 0 : Now() - project.BudgetStartedUtc.Value)));
            });
        }
    }

    public void RequireDeliveryAuthorization(string ticketId)
    {
        lock (_gate)
        {
            var context = Current;
            context.Authority.Atomic((c, tx) =>
            {
                var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
                var ticket = GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, ticketId);
                if (IsMandateInvalidated(context, c, tx, ticketId))
                    throw new UnauthorizedAccessException("The human project purpose changed; this work needs a new current mandate.");
                var lastRun = GraphAuthority.GetLatestTicketRun(c, tx, ticketId);
                if (GraphAuthority.HasActiveStopRequest(c, tx, ticketId, lastRun?.StartedUtc))
                    throw new UnauthorizedAccessException("Delivery blocked by a persisted stop request.");
                var options = project.Options;
                var remaining = options.BudgetMinutes * 60_000L - (project.BudgetStartedUtc is null ? 0 : Now() - project.BudgetStartedUtc.Value);
                if (!options.Enabled || options.BudgetMinutes <= 0 || options.ComputeQuota <= 0 || remaining <= 0)
                    throw new UnauthorizedAccessException("Graph execution/delivery authorization is paused or disabled.");
                if (ticket.Status is not (GraphTicketState.Review or GraphTicketState.Done) ||
                    project.Status != GraphProjectLifecycleStatus.Active ||
                    GraphAuthority.IsVetoed(c, tx, context.AuthorityId, ticketId, ticket.Route))
                    throw new UnauthorizedAccessException("Delivery blocked by current ticket or project control.");
                return true;
            });
        }
    }

    internal void CompleteLinkedRepairs(string originalTicketId, string integrationCommit, string verificationReference)
    {
        lock (_gate)
        {
            HumanOnly(); var context = Current;
            foreach (var entry in ReadSnapshot().Entries.Where(e => e.Kind == "integration-repair" && e.TicketId is not null))
            {
                using var data = System.Text.Json.JsonDocument.Parse(entry.Text);
                var parent = data.RootElement.TryGetProperty("OriginalTicketId", out var property) ? property.GetString() : data.RootElement.GetProperty("originalTicketId").GetString();
                if (parent != originalTicketId) continue;
                var ticket = Ticket(context, entry.TicketId!);
                if (ticket.Status != GraphTicketState.Review) continue;
                var run = context.Authority.Atomic((c, tx) => GraphAuthority.GetLatestTicketRun(c, tx, ticket.Id));
                if (run?.Status != GraphRunState.Completed) continue;
                Change(context, "Closed integration repair against verified integration", (c, tx) =>
                {
                    foreach (var criterion in ticket.Acceptance)
                        context.Authority.AddEvidence(CommandId(), ticket.Id, run.Id, GraphEvidenceKind.Test, criterion,
                            verificationReference, true, "host-verifier", Now());
                    Entry(context, c, tx, ticket.Id, null, "repair-integration-verification", Serialize(new { originalTicketId, integrationCommit, verificationReference }), integrationCommit, "host");
                    context.Authority.CompleteTicket(CommandId(), ticket.Id, Now());
                    return true;
                });
            }
        }
    }

    public void RecordIntegratedVersion(string ticketId, string runId, string baseCommit,
        string candidateCommit, string integrationCommit, string journalPath, string verificationHash, string[]? changedFiles = null)
    {
        lock (_gate)
        {
            HumanOnly(); RequireDeliveryAuthorization(ticketId);
            Change(Current, "Recorded host integration version", (c, tx) =>
            {
                Entry(Current, c, tx, ticketId, null, "integration-version", Serialize(new
                { ticketId, runId, baseCommit, candidateCommit, integrationCommit, journalPath, verificationHash, changedFiles }), integrationCommit, "host");
                return true;
            });
        }
    }

    /// <summary>Live host gate, not a prompt or an inbox acknowledgement. Rechecked at tool/integration boundaries.</summary>
    public bool IsRunAuthorized(string projectPath, string ticketId, string runId)
    {
        lock (_gate)
        {
            if (_disposed || _disposing) return false;
            return InProjectScope(projectPath, () =>
            {
                var context = Current;
                return context.Authority.Atomic((c, tx) =>
                {
                    var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
                    var options = project.Options;
                    if (!options.Enabled || options.BudgetMinutes <= 0 || options.ComputeQuota <= 0 || project.Status != GraphProjectLifecycleStatus.Active) return false;
                    var ticket = GraphAuthority.TryGetProjectTicket(c, tx, context.AuthorityId, ticketId);
                    if (ticket?.Status != GraphTicketState.Active || IsMandateInvalidated(context, c, tx, ticketId)) return false;
                    var repairText = Scalar(c, tx, """
                        SELECT text FROM graph_entries WHERE project_id=$p AND ticket_id=$t AND kind='integration-repair'
                        ORDER BY created_utc DESC,entry_id DESC LIMIT 1
                        """, ("$p", context.AuthorityId), ("$t", ticketId)) as string;
                    if (repairText is not null)
                    {
                        using var repair = System.Text.Json.JsonDocument.Parse(repairText);
                        var original = repair.RootElement.TryGetProperty("OriginalTicketId", out var property) ? property.GetString() :
                            repair.RootElement.GetProperty("originalTicketId").GetString();
                        try { RequireDeliveryAuthorization(original!); } catch (UnauthorizedAccessException) { return false; }
                    }
                    var run = GraphAuthority.TryGetProjectRun(c, tx, context.AuthorityId, runId);
                    if (run is null || run.TicketId != ticketId || run.Status != GraphRunState.Running) return false;
                    if (GraphAuthority.HasActiveStopRequest(c, tx, ticketId, run.StartedUtc)) return false;
                    if (GraphAuthority.IsVetoed(c, tx, context.AuthorityId, ticketId, ticket.Route)) return false;
                    return project.BudgetStartedUtc is { } start && Now() - start < options.BudgetMinutes * 60_000L;
                });
            });
        }
    }
}
