using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private GraphOrganizationSnapshot CarryOpenRequests(GraphOrganizationSnapshot before, GraphOrganizationSnapshot after,
        GraphRequestTransfer[] transfers, HashSet<string> affected, ProjectContext context, RebirthSnapshot authority)
    {
        var open = before.Messages.Where(message => message.IsOpenRequest).ToArray();
        if (transfers.Select(item => item.MessageId).Distinct().Count() != transfers.Length ||
            transfers.Any(item => !open.Any(message => message.Id == item.MessageId)))
            throw new ArgumentException("Each transfer must identify one distinct open request.");

        var superseded = new HashSet<string>(StringComparer.Ordinal);
        var updated = new Dictionary<string, GraphOrganizationMessage>(StringComparer.Ordinal);
        foreach (var message in open)
        {
            var priorRecipients = ResolveMessageRecipients(before, message.Content);
            var transfer = transfers.SingleOrDefault(item => item.MessageId == message.Id);
            var mapped = message;
            if (transfer is not null)
            {
                if (!affected.Contains(message.EffectiveSenderId) && !priorRecipients.Any(affected.Contains))
                    throw new InvalidOperationException("Cannot transfer an unrelated request: " + message.Id);
                if (transfer.RecipientId is { } recipient)
                {
                    if (message.Content.HumanRecipient || !after.Responsibilities.Any(member => member.Id == recipient && affected.Contains(member.Id)))
                        throw new InvalidOperationException("A request transfer requires an affected agent recipient.");
                    mapped = mapped with { Content = mapped.Content with { RecipientId = recipient, Address = null } };
                }
                if (transfer.ResponsibleSenderId is { } sender)
                {
                    if (!affected.Contains(message.EffectiveSenderId) || !after.Responsibilities.Any(member => member.Id == sender && affected.Contains(member.Id)))
                        throw new InvalidOperationException("A request transfer requires an affected responsible sender.");
                    mapped = mapped with { ResponsibleSenderId = sender };
                }
            }

            var recipients = ResolveMessageRecipients(after, mapped.Content);
            if (priorRecipients.Any(id => before.Responsibilities.Any(member => member.Id == id)) &&
                    !recipients.Any(id => after.Responsibilities.Any(member => member.Id == id)) ||
                before.Responsibilities.Any(member => member.Id == message.EffectiveSenderId) &&
                    !after.Responsibilities.Any(member => member.Id == mapped.EffectiveSenderId))
                throw new InvalidOperationException("Preserve the open request sender and recipient: " + message.Id);

            if (mapped.Content.BlocksTicketId is { } blocked)
            {
                var lead = BlockingRecipient(after, mapped.Content, blocked);
                if (lead is null || !after.Responsibilities.Any(member => member.Id == mapped.EffectiveSenderId &&
                        member.Role == GraphExecutionRole.Executor && member.OwnsTicket(blocked)))
                    throw new InvalidOperationException("Keep a blocking request with its Executor and an in-scope Lead: " + message.Id);
                if (!recipients.SequenceEqual(priorRecipients))
                {
                    foreach (var answer in authority.Tickets.Where(ticket => ticket.Route == RequestAnswerRoute &&
                        AnswerBatch(ticket).Contains(message.Id)))
                    {
                        if (authority.Runs.Any(run => run.TicketId == answer.Id && run.Status != RebirthRunStatus.Completed))
                            throw new InvalidOperationException("Reconcile the previous answer run before moving request " + message.Id + ".");
                        if (answer.Status is RebirthTicketStatus.Authorized or RebirthTicketStatus.Proposed)
                            superseded.Add(answer.Id);
                        if (answer.Status == RebirthTicketStatus.Review && authority.Runs.All(run => run.TicketId != answer.Id || run.Status == RebirthRunStatus.Completed))
                            superseded.Add(answer.Id);
                    }
                }
            }
            if (mapped != message) updated[message.Id] = mapped;
        }

        foreach (var id in superseded)
        {
            if (authority.Tickets.Single(ticket => ticket.Id == id).Status is RebirthTicketStatus.Authorized or RebirthTicketStatus.Proposed)
                context.Kernel.StopTicket(CommandId(), id, "A pending answer moved to another responsibility.", "host", Now());
            Entry(context, _connection!, _transaction!, id, null, "request-answer-superseded",
                "Open requests will be routed under the current organization.", null, "host");
        }
        return after with { Messages = after.Messages.Select(message => updated.GetValueOrDefault(message.Id, message)).ToArray() };
    }

    private void ReleaseObsoleteCoordination(ProjectContext context, RebirthSnapshot authority,
        GraphResponsibility[] sources, GraphResponsibility[] replacements)
    {
        var changedLeads = sources.Where(member => member.Role == GraphExecutionRole.ScopeLead && !replacements.Any(next =>
            next.Id == member.Id && next.Role == member.Role && next.ModuleIds.Order().SequenceEqual(member.ModuleIds.Order())))
            .Select(member => member.Id).ToHashSet();
        foreach (var ticket in authority.Tickets.Where(ticket => ticket.Route == "scope-planning" && changedLeads.Contains(ticket.Owner) &&
                     ticket.Status is RebirthTicketStatus.Active or RebirthTicketStatus.Proposed or RebirthTicketStatus.Authorized))
        {
            if (authority.Runs.Any(run => run.TicketId == ticket.Id))
                throw new InvalidOperationException("Settle scope coordination before moving responsibility " + ticket.Owner + ".");
            context.Kernel.StopTicket(CommandId(), ticket.Id, "Unstarted scope coordination returned to the host after reorganization.", "host", Now());
            Execute(_connection!, _transaction!, "UPDATE graph_scope_cycle_events SET coordination_ticket=NULL WHERE project_id=$p AND coordination_ticket=$t",
                ("$p", context.AuthorityId), ("$t", ticket.Id));
        }
    }

    private GraphHandoff BuildHandoff(GraphReorganizationKind operation, GraphResponsibility[] sources,
        GraphResponsibility target, GraphOrganizationSnapshot state, GraphSnapshot graph)
    {
        var scopedLead = target.Role == GraphExecutionRole.ScopeLead;
        var tickets = graph.Tickets.Where(ticket => target.OwnsTicket(ticket.Id) || scopedLead && ticket.ModuleIds.Length > 0 &&
            ticket.ModuleIds.All(module => IsModuleInScope(target.ModuleIds, module)))
            .Where(ticket => ticket.Status is not ("Done" or "Cancelled")).ToArray();
        var ids = tickets.Select(ticket => ticket.Id).ToHashSet(StringComparer.Ordinal);
        var requests = state.Messages.Where(message => message.IsOpenRequest &&
            (message.EffectiveSenderId == target.Id || !message.Content.HumanRecipient && ResolveMessageRecipients(state, message.Content).Contains(target.Id)));
        var dependencies = state.Dependencies.Where(edge => ids.Contains(edge.TicketId) || ids.Contains(edge.DependsOnTicketId));
        var evidence = graph.Entries.Where(entry => entry.TicketId is { } ticket && ids.Contains(ticket) &&
            entry.Kind is "run-result" or "integration-version" or "host-verification" or "goal-verification" or "evidence");
        var decisions = graph.Entries.Where(entry => entry.ModuleId is { } module && IsModuleInScope(target.ModuleIds, module) &&
            entry.Kind is "module" or "relation" or "decision");
        return new(Id("handoff"), operation, target.Id, sources.Select(member => member.Id).ToArray(),
            tickets.Select(ticket => $"ticket:{ticket.Id}:{ticket.Status}")
                .Concat(dependencies.Select(edge => $"dependency:{edge.TicketId}:{edge.DependsOnTicketId}"))
                .Concat(requests.Select(request => "request:" + request.Id))
                .Concat(evidence.Concat(decisions).Select(entry => "entry:" + entry.Id)).Distinct().ToArray());
    }

    private static GraphHandoff[] PendingHandoffs(GraphOrganizationSnapshot state, string responsibilityId) =>
        state.Handoffs.Where(item => item.ResponsibilityId == responsibilityId && item.AcceptedRunId is null).ToArray();

    private static bool MergedResponsibilityBusy(ProjectContext context, GraphOrganizationSnapshot state, string ticketId) =>
        state.Responsibilities.Any(item => item.AdditionalTicketIds is { Length: > 0 } && item.OwnsTicket(ticketId) &&
            context.Runs.Keys.Any(item.OwnsTicket));

    internal bool IsHandoffAcknowledged(GraphExecutionIdentity identity) =>
        PendingHandoffs(ReadOrganizationSnapshot(), identity.ResponsibilityId).Length == 0;

    internal GraphHandoff AcknowledgeHandoff(string commandId, string handoffId, string[] commitments, GraphExecutionIdentity identity)
    {
        var updated = OrganizationChange(commandId, new { handoffId, commitments }, identity, (state, actor) =>
        {
            var handoff = PendingHandoffs(state, identity.ResponsibilityId).SingleOrDefault(item => item.Id == handoffId)
                ?? throw new InvalidOperationException("No such pending handoff for this responsibility.");
            if (!IsRunAuthorized(Current.Path, identity.TicketId, identity.RunId) ||
                !handoff.Commitments.ToHashSet(StringComparer.Ordinal).SetEquals(commitments))
                throw new InvalidOperationException("A live run must acknowledge every host-listed commitment.");
            Entry(Current, _connection!, _transaction!, identity.TicketId, null, "handoff-accepted",
                Serialize(new { handoff.Id, identity.RunId, identity.ResponsibilityId, commitments }), handoff.Id, actor);
            return state with { Handoffs = state.Handoffs.Select(item => item.Id == handoffId ? item with { AcceptedRunId = identity.RunId } : item).ToArray() };
        });
        return updated.Handoffs.Single(item => item.Id == handoffId);
    }
}
