using Fufucode.App.Abstractions.Graph;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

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
            var recipients = ResolveRequestCandidates(state, message);
            if (message.RoutedForLeadTriage && recipients.Length == 1)
                yield return (message.Id, recipients[0], message.Content.TicketId);
            else if (fallback is not null && recipients.Length != 1 && ReadOptions().Gates.RouteUnassignedRequests)
                yield return (message.Id, fallback, message.Content.TicketId);
        }
    }

    internal GraphOrganizationSnapshot AssignOrganizationRequest(string commandId, string messageId, string recipientId,
        long expectedVersion, string reason, GraphExecutionIdentity? identity = null) =>
        OrganizationChange(commandId, new { operation = "assign-request", messageId, recipientId, expectedVersion, reason }, identity,
            (state, actor) =>
            {
                if (state.Version != expectedVersion) throw new InvalidOperationException("Organization version conflict.");
                var message = state.Messages.SingleOrDefault(item => item.Id == messageId);
                if (message is not { IsOpenRequest: true, BlockingRunId: null } || message.Content.HumanRecipient)
                    throw new InvalidOperationException("Assign an open, nonblocking agent request.");
                var recipient = state.Responsibilities.SingleOrDefault(member => member.Id == recipientId)
                    ?? throw new ArgumentException("Unknown request recipient.");
                if (identity?.Role == GraphExecutionRole.ScopeLead)
                {
                    OrganizationScope(identity, message.Content.TicketId ?? message.Content.Address?.TicketId,
                        message.Content.ModuleId ?? message.Content.Address?.ModuleId);
                    if (recipient.Role == GraphExecutionRole.ProjectLead || recipient.ModuleIds.Length == 0 ||
                        recipient.ModuleIds.Any(module => !IsModuleInScope(identity.ModuleIds, module)))
                        throw new InvalidOperationException("The new recipient exceeds the ScopeLead's authority.");
                }
                var assigned = message with { AssignedRecipientId = recipient.Id };
                if (ResolveRequestCandidates(state, assigned).Length != 1)
                    throw new InvalidOperationException("The current communication policy does not permit the assignment.");
                Entry(Current, _connection!, _transaction!, message.Content.TicketId, message.Content.ModuleId, "request-assigned",
                    Serialize(new { messageId, previous = ResolveMessageRecipients(state, message), recipientId,
                        address = message.Content.Address, reason = Required(reason, nameof(reason)) }), messageId, actor);
                return state with { Messages = state.Messages.Select(item => item.Id == messageId ? assigned : item).ToArray() };
            }, lead: true);

    private string[] ResolveRequestCandidates(GraphOrganizationSnapshot state, GraphOrganizationMessage message)
    {
        var recipients = message.AssignedRecipientId is { } assigned
            ? state.Responsibilities.Any(member => member.Id == assigned) ? new[] { assigned } : []
            : ResolveMessageRecipients(state, message.Content);
        if (message.Content.HumanRecipient || !message.IsOpenRequest || message.SenderTicketId is null) return recipients;
        return AllowedCommunicationRecipients(state, message.EffectiveSenderId, message.SenderTicketId, message.Content.Purpose, recipients);
    }

    private GraphCommunicationTopology? RequestTopology(GraphRequestPurpose? purpose)
    {
        if (purpose is null) return null;
        var policy = ReadOptions().Gates.Requests;
        return purpose switch
        {
            GraphRequestPurpose.Fact => policy.Fact,
            GraphRequestPurpose.Decision => policy.Decision,
            GraphRequestPurpose.Action => policy.Action,
            _ => null
        };
    }

    private string[] AllowedCommunicationRecipients(GraphOrganizationSnapshot state, string senderId, string ticketId,
        GraphRequestPurpose? purpose, string[] recipients, bool requireResolvable = false)
    {
        var requestPolicy = RequestTopology(purpose) ?? GraphCommunicationTopology.Open;
        if (requestPolicy == GraphCommunicationTopology.Open &&
            state.Settings.All(setting => setting.CommunicationTopology is null or GraphCommunicationTopology.Open)) return recipients;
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

        if (!people.TryGetValue(senderId, out var sender)) return [];
        var senderParent = Parent(sender, sender.OwnsTicket(ticketId) ? ticketId : null);
        var senderPolicy = Policy(sender, senderParent);
        if (requireResolvable && recipients.Length == 0 && senderPolicy != GraphCommunicationTopology.Open)
            throw new InvalidOperationException("The current communication policy requires a resolvable recipient.");
        return recipients.Where(id =>
        {
            var receiver = people[id];
            var receiverParent = Parent(receiver);
            if (sender.Id == receiver.Id || sender.Id == receiverParent || receiver.Id == senderParent ||
                sender.Id == lead.Id || receiver.Id == lead.Id) return true;
            var sameLead = senderParent is not null && senderParent == receiverParent;
            var linked = sender.OwnsTicket(ticketId) && state.Dependencies.Any(edge =>
                edge.TicketId == ticketId && receiver.OwnsTicket(edge.DependsOnTicketId) ||
                edge.DependsOnTicketId == ticketId && receiver.OwnsTicket(edge.TicketId));
            bool Permits(GraphCommunicationTopology mode) => mode switch
            {
                GraphCommunicationTopology.Open => true,
                GraphCommunicationTopology.SharedLead => sameLead,
                GraphCommunicationTopology.WorkDependency => linked,
                GraphCommunicationTopology.SharedLeadOrDependency => sameLead || linked,
                _ => false
            };
            return Permits(requestPolicy) && Permits(senderPolicy) && Permits(Policy(receiver, receiverParent));
        }).ToArray();
    }
}
