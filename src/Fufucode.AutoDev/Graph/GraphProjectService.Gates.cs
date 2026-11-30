using System.Text.Json;
using System.Text.Json.Nodes;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private const GraphWakeEvent ScopeWakeSignals = GraphWakeEvent.Failed | GraphWakeEvent.Interrupted | GraphWakeEvent.Attention;
    private const GraphWakeEvent ProjectWakeSignals = ScopeWakeSignals | GraphWakeEvent.Unknown | GraphWakeEvent.HumanInput;
    private const GraphVerificationRisk VerificationRisks = GraphVerificationRisk.MultipleModules |
        GraphVerificationRisk.PriorFailedRun | GraphVerificationRisk.PriorUnknownRun;

    public sealed record GateStatus(long Version, GraphGatePolicy Policy, GraphSupervisionLevel EffectiveSupervision,
        GraphFailureAction EffectiveFailureAction, int EffectiveFailureThreshold, bool AllowLeadChanges, long CoordinationRunsUsed);

    public GateStatus ReadGates()
    {
        lock (_gate)
        {
            var context = Current;
            return context.Kernel.Atomic((c, tx) =>
            {
                var options = Options(context, c, tx);
                var failure = EffectiveFailureGate(options);
                return new GateStatus(Organization(context, c, tx).Version, options.Gates, failure.Level, failure.Action,
                    failure.Threshold, options.AllowLeadGateChanges, CoordinationRunsUsed(context, c, tx));
            });
        }
    }

    public GateStatus ConfigureGates(long expectedVersion, JsonElement policy, string reason) =>
        ConfigureGates(CommandId(), expectedVersion, policy, reason, null, null);

    internal GateStatus ConfigureGates(string commandId, long expectedVersion, JsonElement policy, string reason,
        string? evidenceRunId, GraphExecutionIdentity? identity)
    {
        lock (_gate)
        {
            var context = Current;
            var applied = false;
            OrganizationChange(commandId, new { operation = "configure-gates", expectedVersion, policy, reason, evidenceRunId },
                identity, (state, actor) =>
                {
                    if (state.Version != expectedVersion) throw new InvalidOperationException("Organization version conflict.");
                    var c = _connection!;
                    var tx = _transaction!;
                    var options = Options(context, c, tx);
                    if (identity is not null)
                    {
                        if (!options.AllowLeadGateChanges || identity.Role is not (GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead) ||
                            identity.RequestBatch is not null)
                            throw new InvalidOperationException("Lead gate changes require operator authorization.");
                        if (!IsRunAuthorized(context.Path, identity.TicketId, identity.RunId))
                            throw new InvalidOperationException("The lead run is no longer authorized.");
                    }
                    if (evidenceRunId is not null && !context.Kernel.ReadSnapshot(context.AuthorityId).Runs.Any(run =>
                            run.Id == evidenceRunId && run.Status is not (RebirthRunStatus.Queued or RebirthRunStatus.Running)))
                        throw new ArgumentException("A decision basis must reference a settled project run.");
                    reason = Required(reason, nameof(reason));
                    var gates = identity?.Role == GraphExecutionRole.ScopeLead
                        ? MergeScopedWakeAllowance(options.Gates, policy, identity.ResponsibilityId) : MergeGatePolicy(options.Gates, policy);
                    if (identity is not null && gates.IndependentReview.Model is { } reviewer &&
                        reviewer != options.Gates.IndependentReview.Model &&
                        !options.Adaptation.AllowedRebindModels.Contains(reviewer, StringComparer.Ordinal))
                        throw new InvalidOperationException("The independent review model must be approved by the operator.");
                    var after = options with { Gates = gates };
                    applied = Serialize(gates) != Serialize(options.Gates);
                    if (!applied) throw new InvalidOperationException("These gate requirements are already effective.");
                    ReturnUnstartedWakeBatches(context, options.Gates, gates);
                    Execute(c, tx, "UPDATE graph_state SET options_json=$json WHERE project_id=$p",
                        ("$json", Serialize(after)), ("$p", context.AuthorityId));
                    RecordGateChange(context, c, tx, options, after, reason, commandId, actor, identity, evidenceRunId);
                    return gates.RouteUnassignedRequests && !options.Gates.RouteUnassignedRequests ? AddRequestFallbacks(state) : state;
                });
            if (applied) ReconcileConfiguredWakes(context);
            return ReadGates();
        }
    }

    private static GraphGatePolicy MergeGatePolicy(GraphGatePolicy before, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new ArgumentException("Gate policy must be a JSON object.");
        var merged = JsonNode.Parse(Serialize(before))!.AsObject();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in patch.EnumerateObject())
        {
            if (!merged.ContainsKey(property.Name) || !names.Add(property.Name))
                throw new ArgumentException("Unknown or duplicate gate requirement: " + property.Name);
            if (property.Name is "independentReview" or "requests" && property.Value.ValueKind == JsonValueKind.Object)
            {
                var review = merged[property.Name]!.AsObject();
                var reviewNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in property.Value.EnumerateObject())
                {
                    if (!review.ContainsKey(item.Name) || !reviewNames.Add(item.Name))
                        throw new ArgumentException("Unknown or duplicate " + property.Name + " requirement: " + item.Name);
                    review[item.Name] = JsonNode.Parse(item.Value.GetRawText());
                }
            }
            else
                merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        var after = Deserialize<GraphGatePolicy>(merged.ToJsonString());
        ValidateGatePolicy(after);
        return after;
    }

    private static GraphGatePolicy MergeScopedWakeAllowance(GraphGatePolicy before, JsonElement patch, string responsibilityId)
    {
        if (patch.ValueKind != JsonValueKind.Object ||
            patch.EnumerateObject().ToArray() is not [{ Name: "wakeByResponsibility", Value: var allowance }] ||
            allowance.ValueKind != JsonValueKind.Object ||
            allowance.EnumerateObject().ToArray() is not [{ Name: var target, Value: var value }] ||
            target != responsibilityId)
            throw new InvalidOperationException("ScopeLead can adjust only its own rolling wake allowance.");
        var updated = new Dictionary<string, GraphWakeAllowance>(before.WakeByResponsibility, StringComparer.Ordinal);
        if (value.ValueKind == JsonValueKind.Null)
            updated.Remove(target);
        else
            updated[target] = Deserialize<GraphWakeAllowance>(value.GetRawText());
        var gates = before with { WakeByResponsibility = updated };
        ValidateGatePolicy(gates);
        return gates;
    }

    private static void ValidateGatePolicy(GraphGatePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Supervision is { } level && !Enum.IsDefined(level) ||
            policy.FailureAction is { } action && !Enum.IsDefined(action) ||
            !Enum.IsDefined(policy.FailureMatch) || !Enum.IsDefined(policy.Verification) || !Enum.IsDefined(policy.HumanAttention) ||
            !Enum.IsDefined(policy.RequestCompletion) || policy.IndependentReview is null || policy.Requests is null ||
            !Enum.IsDefined(policy.Requests.OnExhaustion) ||
            new[] { policy.Requests.Fact, policy.Requests.Decision, policy.Requests.Action }.Any(mode => mode is { } value && !Enum.IsDefined(value)) ||
            policy.Requests.BatchWindowMilliseconds < 0 || policy.Requests.RetryLimit < 0 || policy.Requests.RetryDelayMilliseconds < 0 ||
            (policy.IndependentReview.OnRisk & ~VerificationRisks) != 0 || policy.IndependentReview.PatchCharacters < 1 ||
            ((policy.IndependentReview.Required || policy.IndependentReview.OnRisk != GraphVerificationRisk.None) &&
                string.IsNullOrWhiteSpace(policy.IndependentReview.Model)) ||
            policy.IndependentReview.Model is { } model && (model.Length == 0 || model != model.Trim()) ||
            (policy.HostVerificationOn & ~VerificationRisks) != 0 ||
            (policy.ProjectWakeEvents & ~ProjectWakeSignals) != 0 || (policy.ScopeWakeEvents & ~ScopeWakeSignals) != 0 ||
            policy.FailureThreshold is < 1 || policy.ProjectWakeThreshold < 1 || policy.ScopeWakeThreshold < 1 || policy.WakeLimit is < 0 ||
            policy.WakeByResponsibility is null || policy.WakeByResponsibility.Any(item =>
                string.IsNullOrWhiteSpace(item.Key) || item.Value is null || item.Value.Limit < 0 || item.Value.WindowMinutes < 1))
            throw new ArgumentException("Invalid Graph gate requirements.");
    }

    private void RecordGateChange(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        GraphOptions before, GraphOptions after, string reason, string reference, string actor,
        GraphExecutionIdentity? identity = null, string? evidenceRunId = null) =>
        Entry(context, c, tx, identity?.TicketId, null, "actuator-change", Serialize(new
        {
            level = "L0", reason, runId = identity?.RunId, evidenceRunId,
            before = new { policy = before.Gates, profile = before.Supervision, before.AllowLeadGateChanges },
            after = new { policy = after.Gates, profile = after.Supervision, after.AllowLeadGateChanges }
        }), reference, actor);

    private void ReconcileConfiguredWakes(ProjectContext context)
    {
        InProjectScope(context.Path, () => { ReconcileBlockingRequests(context); return true; });
        ReconcileScopeCycles(context.Path);
        ReconcileLeadCycle(context.Path);
        KickQueue(context);
    }

    private void ReturnUnstartedWakeBatches(ProjectContext context, GraphGatePolicy before, GraphGatePolicy after)
    {
        var project = before.ProjectWakeEvents != after.ProjectWakeEvents || before.ProjectWakeThreshold != after.ProjectWakeThreshold;
        var scope = before.ScopeWakeEvents != after.ScopeWakeEvents || before.ScopeWakeThreshold != after.ScopeWakeThreshold;
        var requests = before.Requests != after.Requests;
        if (!project && !scope && !requests) return;
        var c = _connection!;
        var tx = _transaction!;
        var authority = context.Kernel.ReadSnapshot(context.AuthorityId);
        foreach (var ticket in authority.Tickets.Where(ticket => (ticket.Route == "project-planning" && project ||
                     ticket.Route == "scope-planning" && scope || ticket.Route == RequestAnswerRoute && requests) &&
                     ticket.Status is RebirthTicketStatus.Proposed or RebirthTicketStatus.Authorized &&
                     authority.Runs.All(run => run.TicketId != ticket.Id)))
        {
            context.Kernel.StopTicket(CommandId(), ticket.Id, "The wake requirements changed before dispatch.", "host", Now());
            if (ticket.Route == "project-planning")
                Execute(c, tx, """
                    UPDATE graph_lead_cycle_preferences
                    SET planned_watermark=MIN(planned_watermark,COALESCE(
                        (SELECT from_watermark FROM graph_lead_cycle_batches WHERE ticket_id=$t),planned_watermark))
                    WHERE project_id=$p;
                    UPDATE graph_lead_cycle_batches SET state='policy-returned' WHERE ticket_id=$t;
                    """, ("$p", context.AuthorityId), ("$t", ticket.Id));
            else if (ticket.Route == "scope-planning")
                Execute(c, tx, "UPDATE graph_scope_cycle_events SET coordination_ticket=NULL WHERE project_id=$p AND coordination_ticket=$t",
                    ("$p", context.AuthorityId), ("$t", ticket.Id));
            else
                Entry(context, c, tx, ticket.Id, null, "request-answer-superseded", "Answer gate changed before dispatch.", null, "host");
        }
    }

    private static (GraphSupervisionLevel Level, GraphFailureAction Action, int Threshold) EffectiveFailureGate(GraphOptions options)
    {
        var level = options.Gates.Supervision ?? options.Supervision;
        var threshold = options.Gates.FailureThreshold ?? (level == GraphSupervisionLevel.Standard
            ? options.Adaptation.StandardPauseAfter : options.Adaptation.StrictPauseAfter);
        var action = options.Gates.FailureAction ?? (level == GraphSupervisionLevel.Lenient
            ? GraphFailureAction.Observe : GraphFailureAction.Pause);
        return (level, action, threshold);
    }

    private static GraphWakeEvent WakeEvent(RebirthRunStatus status) => status switch
    {
        RebirthRunStatus.Failed => GraphWakeEvent.Failed,
        RebirthRunStatus.Interrupted => GraphWakeEvent.Interrupted,
        RebirthRunStatus.Unknown => GraphWakeEvent.Unknown,
        _ => GraphWakeEvent.None
    };

    private static long CoordinationRunsUsed(ProjectContext context, SqliteConnection c, SqliteTransaction tx) =>
        Convert.ToInt64(Scalar(c, tx, """
            SELECT COUNT(*) FROM rb_runs r JOIN rb_tickets t ON t.ticket_id=r.ticket_id
            JOIN graph_state s ON s.project_id=t.project_id
            WHERE t.project_id=$p AND t.route IN ('project-planning','scope-planning',$answer)
              AND r.started_utc>=s.budget_started_utc
            """, ("$p", context.AuthorityId), ("$answer", RequestAnswerRoute)));

    private static bool HasWakeBudget(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        GraphGatePolicy policy, string? responsibilityId = null)
    {
        if (policy.WakeLimit is { } limit && CoordinationRunsUsed(context, c, tx) >= limit) return false;
        if (responsibilityId is null || !policy.WakeByResponsibility.TryGetValue(responsibilityId, out var allowance)) return true;
        return Convert.ToInt64(Scalar(c, tx, """
            SELECT COUNT(*) FROM rb_runs r JOIN rb_tickets t ON t.ticket_id=r.ticket_id
            WHERE t.project_id=$p AND t.owner=$owner AND t.route IN ('project-planning','scope-planning',$answer)
              AND r.started_utc>$since
            """, ("$p", context.AuthorityId), ("$owner", responsibilityId), ("$answer", RequestAnswerRoute),
            ("$since", Now() - allowance.WindowMinutes * 60_000L))) < allowance.Limit;
    }

    private static bool IsWakeRoute(string route) => route is "project-planning" or "scope-planning" or RequestAnswerRoute;

    private static bool WakeRouteEnabled(GraphGatePolicy policy, string route) => route switch
    {
        "project-planning" => policy.ProjectWakeEvents != GraphWakeEvent.None,
        "scope-planning" => policy.ScopeWakeEvents != GraphWakeEvent.None,
        RequestAnswerRoute => policy.WakeForBlockingRequests,
        _ => true
    };

    private static GraphVerificationRisk VerificationRisk(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string ticketId)
    {
        var risks = GraphVerificationRisk.None;
        if (Convert.ToInt64(Scalar(c, tx, "SELECT COUNT(*) FROM graph_ticket_modules WHERE ticket_id=$t", ("$t", ticketId))) > 1)
            risks |= GraphVerificationRisk.MultipleModules;
        var runs = context.Kernel.ReadSnapshot(context.AuthorityId).Runs.Where(run => run.TicketId == ticketId);
        if (runs.Any(run => run.Status == RebirthRunStatus.Failed)) risks |= GraphVerificationRisk.PriorFailedRun;
        if (runs.Any(run => run.Status == RebirthRunStatus.Unknown)) risks |= GraphVerificationRisk.PriorUnknownRun;
        return risks;
    }

    private static void RequireConfiguredVerification(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        RebirthTicket ticket, string reference, GraphGatePolicy policy)
    {
        var requirement = policy.Verification;
        if (policy.HostVerificationOn != GraphVerificationRisk.None &&
            (VerificationRisk(context, c, tx, ticket.Id) & policy.HostVerificationOn) != 0)
            requirement = GraphVerificationRequirement.HostVerified;
        if (requirement == GraphVerificationRequirement.Evidence) return;
        var run = context.Kernel.ReadSnapshot(context.AuthorityId).Runs.Where(r => r.TicketId == ticket.Id)
            .OrderByDescending(r => r.StartedUtc).FirstOrDefault();
        if (run?.Status != RebirthRunStatus.Completed)
            throw new InvalidOperationException("Current gate policy requires evidence from the latest completed run.");
        var verified = requirement == GraphVerificationRequirement.HostVerified;
        if (verified && Scalar(c, tx, """
            SELECT 1 FROM graph_entries
            WHERE project_id=$p AND ticket_id=$t AND actor='host-verifier'
              AND kind IN ('host-verification','goal-verification') AND reference=$ref
              AND json_extract(text,'$.runId')=$run
            """, ("$p", context.AuthorityId), ("$t", ticket.Id), ("$ref", reference), ("$run", run.Id)) is null)
            throw new InvalidOperationException("Current gate policy requires a host-verified reference from the latest run.");
        var sources = Query(c, tx, """
            SELECT e.criterion,e.reference FROM rb_evidence e JOIN graph_evidence_sources s ON s.evidence_id=e.evidence_id
            WHERE e.ticket_id=$t AND e.run_id=$run AND e.acceptance_digest=$digest AND e.valid=1 AND e.passed=1 AND e.kind<>'Note'
              AND ($verified=0 OR (e.kind='Test' AND e.reference=$ref))
            """, row => (Criterion: row.GetString(0), Reference: row.GetString(1)),
            ("$t", ticket.Id), ("$run", run.Id), ("$digest", ticket.AcceptanceDigest),
            ("$verified", verified ? 1 : 0), ("$ref", reference));
        if (!sources.Any(s => s.Reference == reference) ||
            !ticket.Acceptance.All(criterion => sources.Any(s => s.Criterion == criterion)))
            throw new InvalidOperationException("Current gate policy requires fingerprinted passing evidence for every criterion.");
    }
}
