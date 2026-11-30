using Fufucode.App.Abstractions.Graph;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private GraphMessageDraft RouteHumanAttention(GraphOrganizationSnapshot state, GraphMessageDraft message, GraphExecutionIdentity? identity)
    {
        if (message.HumanDecision is { } category && !Enum.IsDefined(category))
            throw new ArgumentException("Unknown human decision category.");
        if (identity is null || !message.HumanRecipient ||
            Options(Current, _connection!, _transaction!).Gates.HumanAttention != GraphHumanAttentionPolicy.LeadTriage)
            return message;
        if (!IsRunAuthorized(Current.Path, identity.TicketId, identity.RunId))
            throw new InvalidOperationException("The sending run is no longer authorized.");
        ResolveMessageRecipients(state, message, validate: true);
        if (message.Communication != GraphCommunicationKind.Request || message.HumanDecision is null || message.BlocksTicketId is not null)
            throw new InvalidOperationException("Human attention requires a categorized Request: Goal, Direction, HighRiskAuthorization or FinalAcceptance.");
        if (identity.Role == GraphExecutionRole.ProjectLead) return message;
        var lead = state.Responsibilities.Single(member => member.Role == GraphExecutionRole.ProjectLead);
        var localLead = identity.Role is GraphExecutionRole.Executor or GraphExecutionRole.Verifier
            ? ResolveScopeEventLead(ReadSnapshot(), state, identity.TicketId) : null;
        return message with { HumanRecipient = false, RecipientId = (localLead ?? lead).Id, TicketId = message.TicketId ?? identity.TicketId };
    }

    private static bool AllowsRequestWake(GraphOrganizationSnapshot state, string leadId) =>
        state.Settings.SingleOrDefault(item => item.ResponsibilityId == leadId)?.WakeOnBlockingRequest != false;

    private static GraphOrganizationSnapshot AddRequestFallbacks(GraphOrganizationSnapshot state)
    {
        var lead = state.Responsibilities.Single(member => member.Role == GraphExecutionRole.ProjectLead);
        return state with { Messages = state.Messages.Select(message => message.IsOpenRequest && message.FallbackRecipientId is null &&
            message.Content is { Address: not null, HumanRecipient: false, BlocksTicketId: null }
            ? message with { FallbackRecipientId = lead.Id } : message).ToArray() };
    }

    private IEnumerable<(string MessageId, string Recipient, string? TicketId)> OpenLeadAttention(GraphOrganizationSnapshot state)
    {
        foreach (var message in state.Messages.Where(item => item.IsOpenRequest && !item.Content.HumanRecipient &&
                     (item.RoutedForLeadTriage || item.FallbackRecipientId is not null)))
        {
            var fallback = message.FallbackRecipientId;
            var recipients = ResolveMessageRecipients(state, message.Content);
            if (message.RoutedForLeadTriage && recipients.Length == 1)
                yield return (message.Id, recipients[0], message.Content.TicketId);
            else if (fallback is not null && recipients.Length == 0)
                yield return (message.Id, fallback, message.Content.TicketId);
        }
    }

    private void RequireCommunicationRoute(GraphOrganizationSnapshot state, GraphExecutionIdentity identity, string[] recipients)
    {
        if (state.Settings.All(setting => setting.CommunicationTopology is null or GraphCommunicationTopology.Open)) return;
        var graph = ReadSnapshot();
        var people = state.Responsibilities.ToDictionary(member => member.Id);
        var lead = state.Responsibilities.Single(member => member.Role == GraphExecutionRole.ProjectLead);
        string? Parent(GraphResponsibility member, string? currentTicket = null)
        {
            if (member == lead) return null;
            if (member.Role != GraphExecutionRole.ScopeLead)
            {
                var parentsForWork = (currentTicket is null ? member.OwnedTickets : [currentTicket])
                    .Select(ticketId => ResolveScopeEventLead(graph, state, ticketId)?.Id ?? lead.Id).Distinct().ToArray();
                return parentsForWork.Length == 1 ? parentsForWork[0] : lead.Id;
            }
            var parents = state.Responsibilities.Where(other => other.Role == GraphExecutionRole.ScopeLead && other.Id != member.Id &&
                member.ModuleIds.Length > 0 && member.ModuleIds.All(module => IsModuleInScope(other.ModuleIds, module)) &&
                other.ModuleIds.Any(module => !IsModuleInScope(member.ModuleIds, module)))
                .Select(other => (Member: other, Modules: graph.Modules.Count(module => IsModuleInScope(other.ModuleIds, module.Id))))
                .OrderBy(other => other.Modules).ToArray();
            return parents.Length == 0 || parents.Length > 1 && parents[0].Modules == parents[1].Modules
                ? lead.Id : parents[0].Member.Id;
        }
        GraphCommunicationTopology Policy(GraphResponsibility member, string? parent)
        {
            var owner = member.Role is GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead ? member.Id : parent;
            return state.Settings.SingleOrDefault(item => item.ResponsibilityId == owner)?.CommunicationTopology ?? GraphCommunicationTopology.Open;
        }

        var sender = people[identity.ResponsibilityId];
        var senderParent = Parent(sender, sender.OwnsTicket(identity.TicketId) ? identity.TicketId : null);
        var senderPolicy = Policy(sender, senderParent);
        if (recipients.Length == 0 && senderPolicy != GraphCommunicationTopology.Open)
            throw new InvalidOperationException("The current communication policy requires a resolvable recipient.");
        foreach (var id in recipients)
        {
            var receiver = people[id];
            var receiverParent = Parent(receiver);
            if (sender.Id == receiver.Id || sender.Id == receiverParent || receiver.Id == senderParent ||
                sender.Id == lead.Id || receiver.Id == lead.Id) continue;
            var sameLead = senderParent is not null && senderParent == receiverParent;
            var linked = sender.OwnsTicket(identity.TicketId) && state.Dependencies.Any(edge =>
                edge.TicketId == identity.TicketId && receiver.OwnsTicket(edge.DependsOnTicketId) ||
                edge.DependsOnTicketId == identity.TicketId && receiver.OwnsTicket(edge.TicketId));
            bool Permits(GraphCommunicationTopology mode) => mode switch
            {
                GraphCommunicationTopology.Open => true,
                GraphCommunicationTopology.SharedLead => sameLead,
                GraphCommunicationTopology.WorkDependency => linked,
                _ => false
            };
            if (!Permits(senderPolicy) || !Permits(Policy(receiver, receiverParent)))
                throw new InvalidOperationException("The current communication topology does not permit this direct route.");
        }
    }
}
