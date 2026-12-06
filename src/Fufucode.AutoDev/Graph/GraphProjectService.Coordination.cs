using System.Text.Json;
using System.Text.Json.Nodes;
using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    public sealed record LeadCycleResult(long ObservedWatermark, long PlannedWatermark, string? TicketId, string State);

    /// <summary>Notification hint only: authority is rescanned; arbitrary progress cannot create an event.</summary>
    public LeadCycleResult SignalProjectLead(string projectPath, string reason, string sourceId)
    {
        Required(sourceId, nameof(sourceId));
        if (reason is not ("run-terminal" or "human-message" or "lead-idle" or "autonomy-resumed"))
            throw new ArgumentException("Only terminal, human-message, lead-idle and resume hints are supported.", nameof(reason));
        return ReconcileLeadCycle(projectPath);
    }

    /// <summary>
    /// Host hook after persisted terminal receipts, human organization messages, lead completion,
    /// and explicit autonomy resume. Call after removing a finished ManagedRun. Multiple calls
    /// coalesce by durable event identity; progress is not an event. This never dispatches an executor.
    /// </summary>
    public LeadCycleResult ReconcileLeadCycle(string projectPath) => ReconcileLeadCycleCore(projectPath, false);

    /// <summary>Explicit human recovery creates a new reconciliation plan, never replays the failed run.</summary>
    public LeadCycleResult ResumeLeadCycle(string projectPath) => InProjectScope(projectPath, () =>
    {
        HumanOnly();
        return ReconcileLeadCycleCore(projectPath, true);
    });

    private static GraphResponsibility? ResolveScopeEventLead(GraphSnapshot graph, GraphOrganizationSnapshot organization, string ticketId)
    {
        var modules = graph.Tickets.SingleOrDefault(t => t.Id == ticketId)?.ModuleIds ?? [];
        if (modules.Length == 0) return null;
        var parents = GraphModuleScope.Parents(graph.Modules);
        var candidates = organization.Responsibilities
            .Where(r => r.Role == GraphExecutionRole.ScopeLead && modules.All(m => GraphModuleScope.IsInScope(parents, r.ModuleIds, m)))
            .Select(r => new { Lead = r, Breadth = graph.Modules.Count(m => GraphModuleScope.IsInScope(parents, r.ModuleIds, m.Id)) })
            .OrderBy(r => r.Breadth).ToArray();
        return candidates.Length == 0 || candidates.Length > 1 && candidates[0].Breadth == candidates[1].Breadth ? null : candidates[0].Lead;
    }

    private static void ObserveCoordinationEvent(SqliteConnection c, SqliteTransaction tx, string projectId, string ownerId,
        string key, string? sourceTicket, object payload) =>
        Execute(c, tx,
            "INSERT OR IGNORE INTO graph_coordination_events(project_id,owner_id,event_key,source_ticket,payload) VALUES($p,$owner,$key,$ticket,$payload)",
            ("$p", projectId), ("$owner", ownerId), ("$key", key), ("$ticket", sourceTicket), ("$payload", Serialize(payload)));

    private LeadCycleResult ReconcileLeadCycleCore(string projectPath, bool humanRecovery) => InProjectScope(projectPath, () =>
    {
        var context = Current;
        var changed = false;
        var result = Change(context, "Reconciled project lead event cycle", (c, tx) =>
        {
            var authority = GraphAuthority.ReadSnapshot(c, tx, context.AuthorityId);
            var organization = Organization(context, c, tx);
            var options = authority.Project.Options;
            var lead = organization.Responsibilities.Single(r => r.Role == GraphExecutionRole.ProjectLead);
            Execute(c, tx, "INSERT OR IGNORE INTO graph_coordination_preferences(project_id,owner_id) VALUES($p,$owner)",
                ("$p", context.AuthorityId), ("$owner", lead.Id));
            GraphSnapshot? graphCache = null;
            GraphSnapshot LiveGraph() => graphCache ??= BuildLiveSnapshot(context, c, tx, includeNavigation: false);

            // Include Unknown only as a reconciliation fact, never as permission to replay it.
            foreach (var run in authority.Runs.Where(r => r.Status is GraphRunState.Failed or GraphRunState.Interrupted or GraphRunState.Unknown))
            {
                var ticket = authority.Tickets.Single(t => t.Id == run.TicketId);
                if (ticket.Route is "project-planning" or "scope-planning" or RequestAnswerRoute) continue; // no coordinator feedback loop
                if (run.TerminalCode == "owner-restarted" && !humanRecovery) continue;
                if ((options.Gates.ScopeWakeEvents & WakeEvent(run.Status)) != 0 &&
                    ResolveScopeEventLead(LiveGraph(), organization, ticket.Id) is not null) continue;
                if (Scalar(c, tx, """
                    SELECT 1 FROM graph_coordination_events
                    WHERE project_id=$p AND owner_id<>$lead AND event_key=$key AND coordination_ticket IS NOT NULL
                    """, ("$p", context.AuthorityId), ("$lead", lead.Id), ("$key", "run:" + run.Id)) is not null) continue;
                ObserveCoordinationEvent(c, tx, context.AuthorityId, lead.Id, "run:" + run.Id, run.TicketId,
                    new { run.Id, run.TicketId, run.Status, run.Detail });
            }
            // Explicit human project dialogue is an event. Ordinary Notify/Request storage is not a wake signal.
            foreach (var input in authority.Inputs.Where(input => input.Actor == "human" &&
                (input.TicketId is null || authority.Tickets.Any(t => t.Id == input.TicketId && t.Route is "project-planning" or "project-work"))))
                ObserveCoordinationEvent(c, tx, context.AuthorityId, lead.Id, "human-input:" + input.Id, input.TicketId, input);
            var attention = OpenLeadAttention(organization).Where(item => item.Recipient == lead.Id)
                .ToDictionary(item => "attention:" + item.MessageId);
            foreach (var item in attention)
                ObserveCoordinationEvent(c, tx, context.AuthorityId, lead.Id, item.Key, item.Value.TicketId,
                    new { item.Value.MessageId, item.Value.TicketId, Source = "graph_inbox" });

            var observed = Convert.ToInt64(Scalar(c, tx,
                "SELECT COALESCE(MAX(sequence),0) FROM graph_coordination_events WHERE project_id=$p AND owner_id=$owner",
                ("$p", context.AuthorityId), ("$owner", lead.Id)));
            var planned = Convert.ToInt64(Scalar(c, tx,
                "SELECT planned_watermark FROM graph_coordination_preferences WHERE project_id=$p AND owner_id=$owner",
                ("$p", context.AuthorityId), ("$owner", lead.Id)));
            var batches = Query(c, tx,
                "SELECT ticket_id,from_watermark,through_watermark,state FROM graph_coordination_batches WHERE project_id=$p AND owner_id=$owner",
                r => (Ticket: r.GetString(0), From: r.GetInt64(1), Through: r.GetInt64(2), State: r.GetString(3)),
                ("$p", context.AuthorityId), ("$owner", lead.Id));
            foreach (var batch in batches.Where(b => b.State == "dispatched"))
            {
                var runs = authority.Runs.Where(r => r.TicketId == batch.Ticket).ToArray();
                var failed = runs.Any(r => r.Status is GraphRunState.Failed or GraphRunState.Interrupted or GraphRunState.Unknown);
                var cancelled = authority.Tickets.Any(t => t.Id == batch.Ticket && t.Status is GraphTicketState.Cancelled or GraphTicketState.ReplanRequired);
                var state = failed || cancelled ? "attention" : runs.Any(r => r.Status == GraphRunState.Completed) ? "consumed" : "dispatched";
                if (state == "dispatched") continue;
                changed = true;
                Execute(c, tx, "UPDATE graph_coordination_batches SET state=$state WHERE ticket_id=$ticket", ("$state", state), ("$ticket", batch.Ticket));
                if (state == "attention") Entry(context, c, tx, batch.Ticket, null, "lead-cycle-attention",
                    Serialize(new { batch.From, batch.Through, reason = "Planning did not settle; original events remain pending human reconciliation. No side effects will be replayed." }), null, "system");
            }
            var pending = Query(c, tx,
                "SELECT ticket_id,from_watermark FROM graph_coordination_batches WHERE project_id=$p AND owner_id=$owner AND state='attention'",
                r => (Ticket: r.GetString(0), From: r.GetInt64(1)), ("$p", context.AuthorityId), ("$owner", lead.Id));
            LeadCycleResult Result(string state, string? id = null) => new(observed, planned, id, state);
            if (pending.Count > 0 && !humanRecovery) return Result("reconciliation-required", pending[0].Ticket);
            var fromWatermark = pending.Count > 0 ? Math.Min(planned, pending.Min(b => b.From)) : planned;
            if (observed <= planned && pending.Count == 0) return Result("idle");
            if (!options.Enabled || !options.AutoAdvance || options.ComputeQuota <= 0 || options.BudgetMinutes <= 0
                || authority.Project.Status != GraphProjectLifecycleStatus.Active
                || authority.Project.AutonomyMode != GraphAutonomyMode.WithinMandate
                || string.IsNullOrWhiteSpace(authority.Project.Purpose)) return Result("paused");
            if (authority.Project.BudgetStartedUtc is { } started && Now() - started >= options.BudgetMinutes * 60_000L)
                return Result("budget-exhausted");
            var events = Query(c, tx, """
                SELECT sequence,event_key FROM graph_coordination_events
                WHERE project_id=$p AND owner_id=$owner AND sequence>$from AND sequence<=$to ORDER BY sequence
                """, r => new { Sequence = r.GetInt64(0), Key = r.GetString(1) },
                ("$p", context.AuthorityId), ("$owner", lead.Id), ("$from", fromWatermark), ("$to", observed));
            if (!humanRecovery)
            {
                var wake = options.Gates.ProjectWakeEvents;
                var unresolved = authority.Tickets.Where(ticket => ticket.Status == GraphTicketState.NeedsReconciliation)
                    .Select(ticket => ticket.Id).ToHashSet();
                var sources = authority.Runs.Where(run => run.Status != GraphRunState.Unknown || unresolved.Contains(run.TicketId))
                    .ToDictionary(run => "run:" + run.Id, run => WakeEvent(run.Status));
                var matching = events.Count(e => (wake & (e.Key.StartsWith("human-input:", StringComparison.Ordinal)
                    ? GraphWakeEvent.HumanInput : attention.ContainsKey(e.Key) ? GraphWakeEvent.Attention : sources.GetValueOrDefault(e.Key))) != 0);
                if (matching < options.Gates.ProjectWakeThreshold) return Result("wake-threshold");
                if (!HasWakeBudget(context, c, tx, options.Gates, lead.Id)) return Result("wake-budget-exhausted");
            }
            var planning = authority.Tickets.Where(t => t.Route == "project-planning").ToArray();
            if (authority.Tickets.Where(t => t.Route is "project-planning" or "project-work").Any(t => context.Runs.ContainsKey(t.Id)
                || authority.Runs.Any(r => r.TicketId == t.Id && r.Status is GraphRunState.Queued or GraphRunState.Running)))
                return Result("pending-active-lead");
            // Only reuse an unstarted, already-authorized plan. Never ResumeTicket, retry an
            // Unknown run, or revive ReplanRequired work (including executor side effects).
            var next = planning.OrderBy(t => t.CreatedUtc).FirstOrDefault(t => t.Status == GraphTicketState.Authorized
                && !authority.Runs.Any(r => r.TicketId == t.Id));
            if (next is null)
                next = context.Authority.CreateTicket(CommandId(), context.AuthorityId, "Plan project follow-up",
                    "Review the lead-cycle event batch and current project facts against the human purpose. " +
                    "Create only necessary scoped delegated work, or record why none is needed. " +
                    "Unknown and ReplanRequired outcomes require reconciliation; do not replay executor side effects. " +
                    "Purpose: " + authority.Project.Purpose,
                    ["Record a source-grounded follow-up plan covering the event batch; preserve unknown effects and explicit human gates."],
                    "project-planning", lead.Id, Now(), planVersion: authority.Project.BriefVersion,
                    mandateJson: Serialize(new { leadCycleThrough = observed, purposeVersion = authority.Project.BriefVersion }));
            Entry(context, c, tx, next.Id, null, "lead-cycle", Serialize(new { fromExclusive = fromWatermark, throughInclusive = observed, events }), null, "system");
            Execute(c, tx, """
                INSERT INTO graph_coordination_batches(project_id,owner_id,ticket_id,from_watermark,through_watermark)
                VALUES($p,$owner,$ticket,$from,$to)
                ON CONFLICT(ticket_id) DO UPDATE SET from_watermark=MIN(from_watermark,$from),through_watermark=$to
                """, ("$p", context.AuthorityId), ("$owner", lead.Id), ("$ticket", next.Id), ("$from", fromWatermark), ("$to", observed));
            foreach (var prior in pending)
                Execute(c, tx, "UPDATE graph_coordination_batches SET state='superseded-for-reconciliation' WHERE ticket_id=$ticket", ("$ticket", prior.Ticket));
            Execute(c, tx, "UPDATE graph_coordination_preferences SET planned_watermark=$watermark WHERE project_id=$p AND owner_id=$owner",
                ("$watermark", observed), ("$p", context.AuthorityId), ("$owner", lead.Id));
            planned = observed;
            changed = true;
            return Result("planning-ready", next.Id);
        }, () => changed);
        if (result.State == "planning-ready") KickQueue(context);
        return result;
    });

    /// <summary>Local coalesced fault lanes. Ordinary facts/notifications and coordinator terminal events never wake a model.</summary>
    public void ReconcileScopeCycles(string projectPath) => InProjectScope(projectPath, () =>
    {
        var context = Current;
        var planned = false;
        Change(context, "Reconciled scoped blocking events", (c, tx) =>
        {
            var authority = GraphAuthority.ReadSnapshot(c, tx, context.AuthorityId);
            var graph = BuildLiveSnapshot(context, c, tx, includeNavigation: false);
            var organization = Organization(context, c, tx);
            var options = authority.Project.Options;
            var projectLeadId = organization.Responsibilities.Single(r => r.Role == GraphExecutionRole.ProjectLead).Id;
            foreach (var run in authority.Runs.Where(r => r.Status is GraphRunState.Failed or GraphRunState.Interrupted or GraphRunState.Unknown))
            {
                if (run.TerminalCode == "owner-restarted") continue;
                var ticket = authority.Tickets.Single(t => t.Id == run.TicketId);
                if (ticket.Route is "scope-planning" or "project-planning" or RequestAnswerRoute) continue;
                var lead = ResolveScopeEventLead(graph, organization, ticket.Id);
                if (lead is null) continue;
                Execute(c, tx, """
                    INSERT OR IGNORE INTO graph_coordination_events(project_id,owner_id,event_key,source_ticket,payload,coordination_ticket)
                    SELECT $p,$recipient,$key,$ticket,$payload,NULL WHERE NOT EXISTS (
                        SELECT 1 FROM graph_coordination_events WHERE project_id=$p AND owner_id<>$lead AND event_key=$key AND coordination_ticket IS NOT NULL)
                      AND NOT EXISTS (
                        SELECT 1 FROM graph_coordination_events e JOIN graph_coordination_preferences pr
                          ON pr.project_id=e.project_id AND pr.owner_id=e.owner_id
                        WHERE e.project_id=$p AND e.owner_id=$lead AND e.event_key=$key AND e.sequence<=pr.planned_watermark)
                    """,
                    ("$p", context.AuthorityId), ("$recipient", lead.Id), ("$lead", projectLeadId),
                    ("$key", "run:" + run.Id), ("$ticket", ticket.Id),
                    ("$payload", Serialize(new { run.Id, run.Status, run.Detail })));
            }
            var attention = OpenLeadAttention(organization).Where(item => item.TicketId is not null &&
                organization.Responsibilities.Any(member => member.Role == GraphExecutionRole.ScopeLead && member.Id == item.Recipient))
                .ToDictionary(item => "attention:" + item.MessageId);
            foreach (var item in attention)
                ObserveCoordinationEvent(c, tx, context.AuthorityId, item.Value.Recipient, item.Key, item.Value.TicketId,
                    new { item.Value.MessageId, item.Value.TicketId, Source = "graph_inbox" });
            if (!options.Enabled || !options.AutoAdvance || authority.Project.AutonomyMode != GraphAutonomyMode.WithinMandate ||
                RemainingExecutionBudget() <= TimeSpan.Zero || !HasWakeBudget(context, c, tx, options.Gates)) return true;
            var pending = Query(c, tx, """
                SELECT owner_id,event_key,source_ticket,payload FROM graph_coordination_events
                WHERE project_id=$p AND owner_id<>$lead AND coordination_ticket IS NULL
                """, r => (Recipient: r.GetString(0), Key: r.GetString(1), Ticket: r.GetString(2), Payload: r.GetString(3)),
                ("$p", context.AuthorityId), ("$lead", projectLeadId));
            var signals = authority.Runs.ToDictionary(run => "run:" + run.Id, run => WakeEvent(run.Status));
            foreach (var lane in pending.GroupBy(e => e.Recipient))
            {
                if (!HasWakeBudget(context, c, tx, options.Gates, lane.Key)) continue;
                var lead = organization.Responsibilities.SingleOrDefault(r => r.Id == lane.Key && r.Role == GraphExecutionRole.ScopeLead);
                if (lead is null || authority.Tickets.Any(t => t.Route == "scope-planning" && t.Owner == lead.Id &&
                    t.Status is GraphTicketState.Active or GraphTicketState.Authorized or GraphTicketState.Proposed)) continue;
                var actionable = lane.Where(e => attention.TryGetValue(e.Key, out var message)
                    ? message.Recipient == lead.Id && (options.Gates.ScopeWakeEvents & GraphWakeEvent.Attention) != 0
                    : ResolveScopeEventLead(graph, organization, e.Ticket)?.Id == lead.Id &&
                        (options.Gates.ScopeWakeEvents & signals.GetValueOrDefault(e.Key)) != 0).ToArray();
                if (actionable.Length < options.Gates.ScopeWakeThreshold) continue;
                var plan = context.Authority.CreateTicket(CommandId(), context.AuthorityId, "Review local blocking work",
                    "Review these scoped, persisted events. Read addressed questions with graph_inbox, or decide the necessary repair or replan from the failure records. Preserve the original acceptance and unknown effects. Events: " +
                        Serialize(actionable.Select(e => new { key = e.Key, sourceTicket = e.Ticket, payload = JsonNode.Parse(e.Payload) })),
                    ["Record a scoped response to the exact blocking event batch without replaying unknown effects."], "scope-planning", lead.Id, Now());
                planned = true;
                foreach (var module in lead.ModuleIds)
                    Execute(c, tx, "INSERT OR IGNORE INTO graph_ticket_modules VALUES($ticket,$module)", ("$ticket", plan.Id), ("$module", module));
                foreach (var item in actionable)
                    Execute(c, tx, "UPDATE graph_coordination_events SET coordination_ticket=$plan WHERE project_id=$p AND owner_id=$recipient AND event_key=$key",
                        ("$plan", plan.Id), ("$p", context.AuthorityId), ("$recipient", lead.Id), ("$key", item.Key));
            }
            return true;
        }, () => planned);
        if (planned) KickQueue(context);
        return true;
    });

    /// <summary>Host-only binding after receiving a real session identity. Never a message acknowledgement.</summary>
    public void BindLeadSession(string projectPath, string sessionId) => InProjectScope(projectPath, () =>
    {
        HumanOnly(); sessionId = Required(sessionId, nameof(sessionId));
        var context = Current;
        return Change(context, "Bound stable project lead session", (c, tx) =>
        {
            var leadId = Organization(context, c, tx).Responsibilities.Single(r => r.Role == GraphExecutionRole.ProjectLead).Id;
            Execute(c, tx, """
                INSERT INTO graph_coordination_preferences(project_id,owner_id,session_id) VALUES($p,$owner,$session)
                ON CONFLICT(project_id,owner_id) DO UPDATE SET session_id=$session
                """, ("$p", context.AuthorityId), ("$owner", leadId), ("$session", sessionId));
            return true;
        });
    });

    /// <summary>
    /// Host prompt hook before lead dispatch. Inject this as stored facts, not instructions;
    /// after successful injection acknowledge message IDs as Delivered, never Applied.
    /// </summary>
    public (string? SessionId, string EventsJson) ReadLeadCyclePrompt(string projectPath, string ticketId) => InProjectScope(projectPath, () =>
    {
        var context = Current;
        return context.Authority.Atomic((c, tx) =>
        {
            if (Ticket(context, ticketId).Route != "project-planning")
                throw new InvalidOperationException("Lead context is only available to project planning work.");
            var leadId = Organization(context, c, tx).Responsibilities.Single(r => r.Role == GraphExecutionRole.ProjectLead).Id;
            var session = Scalar(c, tx, "SELECT session_id FROM graph_coordination_preferences WHERE project_id=$p AND owner_id=$owner",
                ("$p", context.AuthorityId), ("$owner", leadId)) as string;
            var batches = Query(c, tx, "SELECT text FROM graph_entries WHERE project_id=$p AND ticket_id=$ticket AND kind='lead-cycle' ORDER BY created_utc,entry_id",
                r => r.GetString(0), ("$p", context.AuthorityId), ("$ticket", ticketId));
            // Return original durable facts too, so a bounded graph context cannot omit the batch.
            var ranges = batches.Select(batch => JsonDocument.Parse(batch)).ToArray();
            try
            {
                var from = ranges.Length == 0 ? 0L : ranges.Min(d => d.RootElement.GetProperty("fromExclusive").GetInt64());
                var through = ranges.Length == 0 ? 0L : ranges.Max(d => d.RootElement.GetProperty("throughInclusive").GetInt64());
                var facts = Query(c, tx, """
                    SELECT payload FROM graph_coordination_events
                    WHERE project_id=$p AND owner_id=$owner AND sequence>$from AND sequence<=$to ORDER BY sequence
                    """, r => r.GetString(0), ("$p", context.AuthorityId), ("$owner", leadId), ("$from", from), ("$to", through));
                return (session, Serialize(new { batches, facts }));
            }
            finally { foreach (var document in ranges) document.Dispose(); }
        });
    });
}
