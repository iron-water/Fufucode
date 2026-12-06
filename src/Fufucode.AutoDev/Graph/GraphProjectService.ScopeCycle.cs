using Fufucode.App.Abstractions.Graph;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private static GraphResponsibility? ResolveScopeEventLead(GraphSnapshot graph, GraphOrganizationSnapshot organization, string ticketId)
    {
        var modules = graph.Tickets.SingleOrDefault(t => t.Id == ticketId)?.ModuleIds ?? [];
        if (modules.Length == 0) return null;
        bool Covers(GraphResponsibility lead, string moduleId)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (string? current = moduleId; current is not null && seen.Add(current); current = graph.Modules.FirstOrDefault(m => m.Id == current)?.ParentId)
                if (lead.ModuleIds.Contains(current)) return true;
            return false;
        }
        var candidates = organization.Responsibilities.Where(r => r.Role == GraphExecutionRole.ScopeLead && modules.All(m => Covers(r, m)))
            .Select(r => new { Lead = r, Breadth = graph.Modules.Count(m => Covers(r, m.Id)) }).OrderBy(r => r.Breadth).ToArray();
        return candidates.Length == 0 || candidates.Length > 1 && candidates[0].Breadth == candidates[1].Breadth ? null : candidates[0].Lead;
    }

    /// <summary>Local coalesced fault lanes. Ordinary facts/notifications and coordinator terminal events never wake a model.</summary>
    public void ReconcileScopeCycles(string projectPath) => InProjectScope(projectPath, () =>
    {
        var context = Current;
        bool planned = false;
        Change(context, "Reconciled scoped blocking events", (c, tx) =>
        {
            var authority = GraphAuthority.ReadSnapshot(c, tx, context.AuthorityId);
            var graph = BuildLiveSnapshot(context, c, tx, includeNavigation: false);
            var organization = Organization(context, c, tx);
            var options = authority.Project.Options;
            foreach (var run in authority.Runs.Where(r => r.Status is GraphRunState.Failed or GraphRunState.Interrupted or GraphRunState.Unknown))
            {
                if (run.TerminalCode == "owner-restarted") continue;
                var ticket = authority.Tickets.Single(t => t.Id == run.TicketId);
                if (ticket.Route is "scope-planning" or "project-planning" or RequestAnswerRoute) continue;
                var lead = ResolveScopeEventLead(graph, organization, ticket.Id);
                if (lead is null) continue;
                Execute(c, tx, """
                    INSERT OR IGNORE INTO graph_scope_cycle_events
                    SELECT $p,$recipient,$key,$ticket,$payload,NULL WHERE NOT EXISTS (
                        SELECT 1 FROM graph_scope_cycle_events WHERE project_id=$p AND event_key=$key AND coordination_ticket IS NOT NULL)
                      AND NOT EXISTS (
                        SELECT 1 FROM graph_lead_cycle_events e JOIN graph_lead_cycle_preferences p ON p.project_id=e.project_id
                        WHERE e.project_id=$p AND e.event_key=$key AND e.sequence<=p.planned_watermark)
                    """,
                    ("$p", context.AuthorityId), ("$recipient", lead.Id), ("$key", "run:" + run.Id), ("$ticket", ticket.Id),
                    ("$payload", Serialize(new { run.Id, run.Status, run.Detail })));
            }
            var attention = OpenLeadAttention(organization).Where(item => item.TicketId is not null &&
                organization.Responsibilities.Any(member => member.Role == GraphExecutionRole.ScopeLead && member.Id == item.Recipient))
                .ToDictionary(item => "attention:" + item.MessageId);
            foreach (var item in attention)
                Execute(c, tx, "INSERT OR IGNORE INTO graph_scope_cycle_events VALUES($p,$recipient,$key,$ticket,$payload,NULL)",
                    ("$p", context.AuthorityId), ("$recipient", item.Value.Recipient), ("$key", item.Key), ("$ticket", item.Value.TicketId),
                    ("$payload", Serialize(new { item.Value.MessageId, item.Value.TicketId, Source = "graph_inbox" })));
            if (!options.Enabled || !options.AutoAdvance || authority.Project.AutonomyMode != GraphAutonomyMode.WithinMandate ||
                RemainingExecutionBudget() <= TimeSpan.Zero || !HasWakeBudget(context, c, tx, options.Gates)) return true;
            var pending = Query(c, tx, "SELECT recipient_id,event_key,source_ticket,payload FROM graph_scope_cycle_events WHERE project_id=$p AND coordination_ticket IS NULL",
                r => (Recipient: r.GetString(0), Key: r.GetString(1), Ticket: r.GetString(2), Payload: r.GetString(3)), ("$p", context.AuthorityId));
            var signals = authority.Runs.ToDictionary(run => "run:" + run.Id, run => WakeEvent(run.Status));
            foreach (var lane in pending.GroupBy(e => e.Recipient))
            {
                if (!HasWakeBudget(context, c, tx, options.Gates, lane.Key)) continue;
                var lead = organization.Responsibilities.SingleOrDefault(r => r.Id == lane.Key && r.Role == GraphExecutionRole.ScopeLead);
                if (lead is null || authority.Tickets.Any(t => t.Route == "scope-planning" && t.Owner == lead.Id && t.Status is GraphTicketState.Active or GraphTicketState.Authorized or GraphTicketState.Proposed)) continue;
                var actionable = lane.Where(e => attention.TryGetValue(e.Key, out var message)
                    ? message.Recipient == lead.Id && (options.Gates.ScopeWakeEvents & GraphWakeEvent.Attention) != 0
                    : ResolveScopeEventLead(graph, organization, e.Ticket)?.Id == lead.Id &&
                        (options.Gates.ScopeWakeEvents & signals.GetValueOrDefault(e.Key)) != 0).ToArray();
                if (actionable.Length < options.Gates.ScopeWakeThreshold) continue;
                var plan = context.Authority.CreateTicket(CommandId(), context.AuthorityId, "Review local blocking work",
                    "Review these scoped, persisted events. Read addressed questions with graph_inbox, or decide the necessary repair or replan from the failure records. Preserve the original acceptance and unknown effects. Events: " +
                        Serialize(actionable.Select(e => new { key = e.Key, sourceTicket = e.Ticket, payload = System.Text.Json.Nodes.JsonNode.Parse(e.Payload) })),
                    ["Record a scoped response to the exact blocking event batch without replaying unknown effects."], "scope-planning", lead.Id, Now());
                planned = true;
                foreach (var module in lead.ModuleIds)
                    Execute(c, tx, "INSERT OR IGNORE INTO graph_ticket_modules VALUES($ticket,$module)", ("$ticket", plan.Id), ("$module", module));
                foreach (var item in actionable)
                    Execute(c, tx, "UPDATE graph_scope_cycle_events SET coordination_ticket=$plan WHERE project_id=$p AND recipient_id=$recipient AND event_key=$key",
                        ("$plan", plan.Id), ("$p", context.AuthorityId), ("$recipient", lead.Id), ("$key", item.Key));
            }
            return true;
        }, () => planned);
        if (planned) KickQueue(context);
        return true;
    });
}
