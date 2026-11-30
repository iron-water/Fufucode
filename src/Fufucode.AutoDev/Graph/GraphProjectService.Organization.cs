using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private string? _organizationHostActor;
    private GraphOrganizationSnapshot SendHostOrganizationMessage(string commandId, GraphMessageDraft message)
    {
        lock (_gate)
        {
            var previous = _organizationHostActor;
            _organizationHostActor = "host";
            try { return SendOrganizationMessage(commandId, message); }
            finally { _organizationHostActor = previous; }
        }
    }

    private GraphOrganizationSnapshot Organization(ProjectContext context, SqliteConnection c, SqliteTransaction tx)
    {
        var state = ReadStoredOrganization(context, c, tx);
        var decisions = context.Kernel.ReadSnapshot(context.AuthorityId).Decisions;
        return state with { Controls = state.Controls.Select(control => control with
        {
            Status = decisions.Any(d => d.Id == control.DecisionId && d.Status == "Active")
                ? GraphControlStatus.Effective : GraphControlStatus.Revoked
        }).ToArray() };
    }

    public GraphOrganizationSnapshot ReadOrganizationSnapshot()
    {
        lock (_gate) { var context = Current; return context.Kernel.Atomic((c, tx) => Organization(context, c, tx)); }
    }

    public GraphResponsibility? ResolveOrganizationResponsibility(string ticketId, GraphExecutionRole role)
    {
        lock (_gate)
        {
            OrganizationScope(null, ticketId, null);
            var state = ReadOrganizationSnapshot();
            if (role == GraphExecutionRole.ProjectLead) return state.Responsibilities.Single(r => r.Role == role);
            var matches = state.Responsibilities.Where(r => r.OwnsTicket(ticketId) && r.Role == role).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException("Ambiguous ticket responsibility; explicit delegation required.");
            return matches.SingleOrDefault();
        }
    }

    private string OrganizationActor(GraphOrganizationSnapshot state, GraphExecutionIdentity? identity, bool lead = false)
    {
        if (identity is null) { HumanOnly(); return _organizationHostActor ?? "human"; }
        var member = state.Responsibilities.SingleOrDefault(r => r.Id == identity.ResponsibilityId)
            ?? throw new InvalidOperationException("Unregistered execution responsibility.");
        if (member.Role != identity.Role || (member.Role is GraphExecutionRole.Executor or GraphExecutionRole.Verifier && !member.OwnsTicket(identity.TicketId)) ||
            !member.ModuleIds.Order().SequenceEqual(identity.ModuleIds.Order()))
            throw new InvalidOperationException("Execution identity no longer matches organization.");
        if (lead && member.Role is not (GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead))
            throw new InvalidOperationException("Lead responsibility required.");
        if (string.IsNullOrWhiteSpace(identity.RunId)) throw new InvalidOperationException("Host run identity required.");
        var run = Current.Kernel.ReadSnapshot(Current.AuthorityId).Runs.SingleOrDefault(r => r.Id == identity.RunId);
        if (run is null || run.TicketId != identity.TicketId || run.Status.ToString() != "Running")
            throw new InvalidOperationException("Host identity must belong to a live project run.");
        if (member.Role == GraphExecutionRole.ScopeLead)
        {
            var ticket = ReadSnapshot().Tickets.Single(t => t.Id == run.TicketId);
            if (ticket.ModuleIds.Length == 0 || ticket.ModuleIds.Any(m => !IsModuleInScope(member.ModuleIds, m)))
                throw new InvalidOperationException("ScopeLead run work is outside its module scope.");
        }
        return member.Id;
    }

    private GraphOrganizationSnapshot OrganizationChange(string commandId, object payload, GraphExecutionIdentity? identity,
        Func<GraphOrganizationSnapshot, string, GraphOrganizationSnapshot> mutate, bool lead = false, Func<bool>? wakeQueue = null)
    {
        lock (_gate)
        {
            var context = Current;
            bool changed = false, conflict = false;
            var result = Change(context, "Organization command", (c, tx) =>
            {
                if (identity is not null) EnsureAgentMandate(context, c, tx);
                var before = Organization(context, c, tx);
                var actor = OrganizationActor(before, identity, lead);
                var hash = Hash(Serialize(new { payload, identity }));
                var receipt = Query(c, tx, "SELECT payload_hash,result_json FROM graph_organization_commands WHERE project_id=$p AND command_id=$id",
                    r => (Hash: r.GetString(0), Json: r.GetString(1)), ("$p", context.AuthorityId), ("$id", Required(commandId, nameof(commandId)))).SingleOrDefault();
                if (receipt.Json is not null)
                {
                    var legacyHash = payload is GraphMessageDraft { Communication: GraphCommunicationKind.Notify, Address: null, InReplyTo: null,
                        BlocksTicketId: null, HumanDecision: null, References: null, CompletionTicketId: null, Purpose: null } draft
                        ? Hash(Serialize(new { payload = new { draft.RecipientId, draft.HumanRecipient, draft.Kind, draft.Text,
                            draft.TicketId, draft.ModuleId, draft.Revision }, identity })) : null;
                    if (receipt.Hash != hash && receipt.Hash != legacyHash)
                    {
                        conflict = true;
                        var reference = commandId + ":" + hash;
                        if (Scalar(c, tx, "SELECT 1 FROM graph_entries WHERE project_id=$p AND kind='conflict' AND reference=$ref", ("$p",context.AuthorityId),("$ref",reference)) is null)
                        {
                            Entry(context, c, tx, null, null, "conflict", Serialize(new { commandId, originalHash = receipt.Hash, rejectedHash = hash }), reference, actor);
                            changed = true;
                        }
                        return before;
                    }
                    return GraphOrganizationStorage.ReadStored(c, tx, receipt.Json);
                }
                var after = mutate(before, actor) with { Version = checked(before.Version + 1) };
                changed = true;
                GraphOrganizationStorage.StoreMail(c, tx, after, after.Messages.Except(before.Messages));
                var metadata = GraphOrganizationStorage.Metadata(after);
                Execute(c, tx, "INSERT INTO graph_organization VALUES($p,$v,$s) ON CONFLICT(project_id) DO UPDATE SET version=$v,state_json=$s",
                    ("$p", context.AuthorityId), ("$v", after.Version), ("$s", metadata));
                Execute(c, tx, "INSERT INTO graph_organization_commands VALUES($p,$id,$hash,$result)",
                    ("$p", context.AuthorityId), ("$id", commandId), ("$hash", hash), ("$result", metadata));
                Entry(context, c, tx, null, null, "organization", Serialize(new { commandId, payload, beforeVersion = before.Version, afterVersion = after.Version }), null, actor);
                return after;
            }, () => changed);
            if (conflict) throw new InvalidOperationException("Command content conflict.");
            if (changed && _mutationContext is null && (lead || wakeQueue?.Invoke() == true)) KickQueue(context);
            return result;
        }
    }

    internal bool IsModuleInScope(IEnumerable<string> scope, string moduleId)
    {
        var allowed = scope.ToHashSet(StringComparer.Ordinal);
        var modules = ReadSnapshot().Modules.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (string? id = moduleId; id is not null && seen.Add(id); id = modules.TryGetValue(id, out var module) ? module.ParentId : null)
            if (allowed.Contains(id)) return true;
        return false;
    }

    private void OrganizationScope(GraphExecutionIdentity? identity, string? ticketId, string? moduleId)
    {
        var authority = Current.Kernel.ReadSnapshot(Current.AuthorityId);
        if (ticketId is not null && !authority.Tickets.Any(t => t.Id == ticketId)) throw new InvalidOperationException("Unknown project ticket.");
        if (moduleId is not null && !ReadSnapshot().Modules.Any(m => m.Id == moduleId)) throw new InvalidOperationException("Unknown project module.");
        if (identity is null || identity.Role == GraphExecutionRole.ProjectLead) return;
        if (ticketId is not null)
        {
            if (identity.Role == GraphExecutionRole.ScopeLead)
            {
                var modules = ReadSnapshot().Tickets.Single(t => t.Id == ticketId).ModuleIds;
                if (modules.Length == 0 || modules.Any(m => !IsModuleInScope(identity.ModuleIds, m))) throw new InvalidOperationException("Ticket outside delegated module scope.");
            }
            else if (ticketId != identity.TicketId) throw new InvalidOperationException("Ticket outside execution scope.");
        }
        if (moduleId is not null && !IsModuleInScope(identity.ModuleIds, moduleId)) throw new InvalidOperationException("Module outside execution scope.");
        if (ticketId is null && moduleId is null) throw new InvalidOperationException("Scoped execution requires an affected object.");
    }

    public GraphOrganizationSnapshot ApplyOrganization(string commandId, long expectedVersion, string reason,
        GraphResponsibility[] responsibilities, string[] affectedIds, GraphExecutionIdentity? hostIdentity = null) =>
        OrganizationChange(commandId, new { expectedVersion, reason, responsibilities, affectedIds }, hostIdentity,
            (state, actor) => ValidateOrganizationChange(state, expectedVersion, reason, responsibilities, affectedIds, hostIdentity), true);

    public GraphOrganizationSnapshot DelegateResponsibility(string commandId, long expectedVersion, string reason,
        GraphResponsibility member, GraphExecutionIdentity? hostIdentity = null) =>
        OrganizationChange(commandId, new { operation = "delegate-responsibility", expectedVersion, reason, member }, hostIdentity,
            (state, actor) =>
            {
                if (hostIdentity is not null && state.Responsibilities.Any(current => current.Id == member.Id))
                    throw new InvalidOperationException("Use graph_reorganize to change an existing responsibility.");
                return ValidateOrganizationChange(state, expectedVersion, reason,
                    state.Responsibilities.Where(r => r.Id != member.Id).Append(member).ToArray(), [member.Id], hostIdentity);
            }, true);

    internal object DelegateNewWork(string commandId, long expectedVersion, string reason, string title,
        string goal, string[] modules, string[] acceptance, string[] prerequisites, GraphExecutionIdentity identity)
    {
        GraphTicket? ticket = null;
        var updated = OrganizationChange(commandId + ":delegation", new { expectedVersion, reason, title, goal, modules, acceptance, prerequisites },
            identity, (state, actor) =>
            {
                var dependencies = Clean(prerequisites);
                foreach (var prerequisite in dependencies)
                {
                    OrganizationScope(null, prerequisite, null);
                    if (prerequisite == identity.TicketId)
                        throw new InvalidOperationException("Delegated work cannot depend on the current planning ticket.");
                }
                var scope = Clean(modules);
                if (scope.Length == 0)
                    throw new ArgumentException("Delegated work requires at least one module.");
                var context = Current;
                if (FindUnreconciledScope(ReadSnapshot(), context.Kernel.ReadSnapshot(context.AuthorityId).Tickets, scope) is { } blocked)
                    throw new InvalidOperationException("Reconcile unknown effects before delegating overlapping work: " + blocked);
                ticket = CreateTicket(title, goal, scope, acceptance);
                var member = new GraphResponsibility("executor:" + ticket.Id, GraphExecutionRole.Executor, ticket.ModuleIds, ticket.Id);
                var next = ValidateOrganizationChange(state, expectedVersion, reason,
                    [..state.Responsibilities, member], [member.Id], identity);
                Entry(Current, _connection!, _transaction!, identity.TicketId, null, "work-delegated",
                    Serialize(new { identity.RunId, ticketId = ticket.Id, responsibilityId = member.Id, prerequisites = dependencies }),
                    ticket.Id, actor);
                return next with { Dependencies = [..next.Dependencies, ..dependencies.Select(id => new GraphWorkDependency(ticket.Id, id))] };
            }, true);
        return new { updated.Version, ticketId = ticket!.Id, responsibilityId = "executor:" + ticket.Id };
    }

    private GraphOrganizationSnapshot ValidateOrganizationChange(GraphOrganizationSnapshot state, long expectedVersion,
        string reason, GraphResponsibility[] responsibilities, string[] affectedIds, GraphExecutionIdentity? hostIdentity,
        bool validateRequests = true)
        {
            Required(reason, nameof(reason));
            if (state.Version != expectedVersion) throw new InvalidOperationException("Organization version conflict.");
            if (responsibilities.Select(r => r.Id).Distinct().Count() != responsibilities.Length || responsibilities.Any(r => string.IsNullOrWhiteSpace(r.Id) || !Enum.IsDefined(r.Role)))
                throw new InvalidOperationException("Invalid responsibilities.");
        if (responsibilities.Any(member => member.OwnedTickets.Any(string.IsNullOrWhiteSpace) ||
                member.OwnedTickets.Distinct(StringComparer.Ordinal).Count() != member.OwnedTickets.Count()))
            throw new InvalidOperationException("A responsibility must list distinct, nonempty ticket IDs.");
        if (Options(Current, _connection!, _transaction!).Reorganization.MaximumResponsibilities is { } maximum &&
            responsibilities.Length > Math.Max(maximum, state.Responsibilities.Length))
            throw new InvalidOperationException("The project responsibility limit is reached.");
            if (responsibilities.Count(r => r.Role == GraphExecutionRole.ProjectLead) != 1) throw new InvalidOperationException("Exactly one stable ProjectLead is required.");
            var oldLead = state.Responsibilities.SingleOrDefault(r => r.Role == GraphExecutionRole.ProjectLead);
            if (oldLead is not null && !responsibilities.Any(r => r.Id == oldLead.Id && r.Role == oldLead.Role)) throw new InvalidOperationException("ProjectLead identity is stable.");
            var changed = state.Responsibilities.Select(r => r.Id).Union(responsibilities.Select(r => r.Id)).Where(id =>
                Serialize(state.Responsibilities.SingleOrDefault(r => r.Id == id)) != Serialize(responsibilities.SingleOrDefault(r => r.Id == id))).ToArray();
            if (!changed.Order().SequenceEqual(affectedIds.Distinct().Order())) throw new InvalidOperationException("Affected responsibilities must exactly describe the change.");
        if (validateRequests && state.Handoffs.Any(handoff => handoff.AcceptedRunId is null && changed.Contains(handoff.ResponsibilityId)))
            throw new InvalidOperationException("A pending handoff prevents changing its responsibility.");
            var graph = ReadSnapshot();
            var active = graph.Runs.Where(r => r.Status is "Running" or "Queued" or "StopRequested").Select(r => r.TicketId).ToHashSet();
            foreach (var id in changed)
            {
                var replacement = responsibilities.SingleOrDefault(r => r.Id == id);
                var prior = state.Responsibilities.SingleOrDefault(r => r.Id == id);
                foreach (var member in new[] { prior, replacement }.OfType<GraphResponsibility>())
                {
                    if (hostIdentity?.Role == GraphExecutionRole.ScopeLead && (member.Role == GraphExecutionRole.ProjectLead || member.ModuleIds.Length == 0))
                        throw new InvalidOperationException("ScopeLead cannot change unscoped responsibility.");
                    foreach (var module in member.ModuleIds) OrganizationScope(hostIdentity, null, module);
                    foreach (var bound in member.OwnedTickets) OrganizationScope(hostIdentity, bound, null);
                    if (member.OwnedTickets.Any(active.Contains) || member.Role == GraphExecutionRole.ProjectLead && active.Count != 0 ||
                        graph.Tickets.Any(t => active.Contains(t.Id) && (t.Id != hostIdentity?.TicketId || member.Role == GraphExecutionRole.ScopeLead) &&
                            t.ModuleIds.Any(m => IsModuleInScope(member.ModuleIds, m))))
                        throw new InvalidOperationException("Active run prevents reassignment; stop and reconcile first.");
                }
            }
            var after = state with
            {
                Responsibilities = responsibilities,
                Settings = state.Settings.Where(item => !changed.Contains(item.ResponsibilityId)).ToArray()
            };
            if (!validateRequests) return after;
            foreach (var request in state.Messages.Where(message => message.IsOpenRequest))
            {
                var previous = ResolveMessageRecipients(state, request);
                var current = ResolveMessageRecipients(after, request);
                if (request.Content.BlocksTicketId is not null &&
                    (!previous.SequenceEqual(current) || BlockingRecipient(after, request) is null ||
                        changed.Contains(request.EffectiveSenderId)))
                    throw new InvalidOperationException("Settle the blocking request before changing its sender or recipient: " + request.Id);
                if (previous.Any(id => state.Responsibilities.Any(r => r.Id == id)) &&
                        !current.Any(id => responsibilities.Any(r => r.Id == id)) ||
                    state.Responsibilities.Any(r => r.Id == request.EffectiveSenderId) &&
                        !responsibilities.Any(r => r.Id == request.EffectiveSenderId))
                    throw new InvalidOperationException("Resolve or cancel the open request before removing its owner: " + request.Id);
            }
            return after;
        }

    public GraphOrganizationSnapshot SetWorkDependency(string commandId, string ticketId, string dependsOnTicketId, bool remove, string reason, GraphExecutionIdentity? hostIdentity = null) =>
        OrganizationChange(commandId, new { ticketId, dependsOnTicketId, remove, reason }, hostIdentity, (state, actor) =>
        {
            Required(reason, nameof(reason)); OrganizationScope(hostIdentity, ticketId, null); OrganizationScope(null, dependsOnTicketId, null);
            var edges = state.Dependencies.Where(d => d.TicketId != ticketId || d.DependsOnTicketId != dependsOnTicketId).ToList();
            if (!remove) edges.Add(new(ticketId, dependsOnTicketId));
            bool Reaches(string from, string target, HashSet<string> seen) => from == target || seen.Add(from) && edges.Where(e => e.TicketId == from).Any(e => Reaches(e.DependsOnTicketId, target, seen));
            if (!remove && Reaches(dependsOnTicketId, ticketId, [])) throw new InvalidOperationException("Work dependency cycle.");
            return state with { Dependencies = edges.ToArray() };
        }, true);

    public GraphOrganizationSnapshot SendOrganizationMessage(string commandId, GraphMessageDraft message, GraphExecutionIdentity? hostIdentity = null) =>
        OrganizationChange(commandId, message, hostIdentity, (state, actor) =>
        {
            Required(message.Kind, nameof(message.Kind)); Required(message.Text, nameof(message.Text));
            if (message.Kind != message.Kind.Trim()) throw new InvalidOperationException("Message kind must be canonical.");
            if (!Enum.IsDefined(message.Communication) || message.Communication == GraphCommunicationKind.Control)
                throw new InvalidOperationException("Control is a Kernel decision, not a message. Use IssueOrganizationControl.");
            if (message.Purpose is { } purpose && (!Enum.IsDefined(purpose) || message.Communication != GraphCommunicationKind.Request))
                throw new ArgumentException("Only a Request has a fact, decision or action purpose.");
            OrganizationScope(null, message.TicketId, message.ModuleId);
            if (message.CompletionTicketId is { } completion)
            {
                if (message.Communication != GraphCommunicationKind.Request || completion == message.BlocksTicketId)
                    throw new InvalidOperationException("Completion must be requested for work that can finish independently of this request.");
                OrganizationScope(null, Required(completion, nameof(message.CompletionTicketId)), null);
            }
            ValidateMessageReferences(message.References);
            var addressed = RouteHumanAttention(state, message, hostIdentity);
            if (addressed.Communication == GraphCommunicationKind.Request)
            {
                var expectedPurpose = addressed.HumanDecision is not null ? GraphRequestPurpose.Decision :
                    addressed.CompletionTicketId is not null ? GraphRequestPurpose.Action : (GraphRequestPurpose?)null;
                if (expectedPurpose is not null && addressed.Purpose is not null && expectedPurpose != addressed.Purpose)
                    throw new ArgumentException("The request purpose must match its decision or completion contract.");
                addressed = addressed with { Purpose = expectedPurpose ?? addressed.Purpose ?? GraphRequestPurpose.Fact };
            }
            var recipients = ResolveMessageRecipients(state, addressed, validate: true);
            var fallback = addressed is { Communication: GraphCommunicationKind.Request, Address: not null, BlocksTicketId: null } &&
                Options(Current, _connection!, _transaction!).Gates.RouteUnassignedRequests
                ? state.Responsibilities.Single(member => member.Role == GraphExecutionRole.ProjectLead).Id : null;
            if (hostIdentity is not null && !addressed.HumanRecipient &&
                AllowedCommunicationRecipients(state, actor, hostIdentity.TicketId, addressed.Purpose, recipients,
                    requireResolvable: addressed.Communication == GraphCommunicationKind.Notify).Length != recipients.Length)
                throw new InvalidOperationException("The current communication topology does not permit this direct route.");
            if (message.Revision < 0 || message.Revision > ReadSnapshot().Revision) throw new InvalidOperationException("Invalid message revision.");
            if (addressed.BlocksTicketId is not null) ValidateBlockingRequest(state, addressed, hostIdentity);
            var sequence = checked(state.Messages.Select(m => m.Sequence).DefaultIfEmpty().Max() + 1);
            var item = new GraphOrganizationMessage(sequence, Id("message"), actor, addressed, GraphMessageStatus.Received, null)
            {
                RequestStatus = addressed.Communication == GraphCommunicationKind.Request ? GraphRequestStatus.Open : null,
                BlockingRunId = addressed.BlocksTicketId is null ? null : hostIdentity!.RunId,
                RoutedForLeadTriage = !addressed.HumanRecipient && message.HumanRecipient,
                FallbackRecipientId = fallback,
                SenderTicketId = hostIdentity?.TicketId,
                SentUtc = Now()
            };
            return state with { Messages = [..state.Messages, item] };
        });

    internal string[] ResolveMessageRecipients(GraphOrganizationSnapshot state, GraphOrganizationMessage message)
    {
        if (message.Content.Communication != GraphCommunicationKind.Request)
            return ResolveMessageRecipients(state, message.Content);
        var assigned = ResolveRequestCandidates(state, message);
        if (!message.IsOpenRequest || assigned.Length == 1) return assigned;
        return message.FallbackRecipientId is { } fallback && ReadOptions().Gates.RouteUnassignedRequests ? [fallback] : [];
    }

    private string[] ResolveMessageRecipients(GraphOrganizationSnapshot state, GraphMessageDraft message, bool validate = false)
    {
        if (message.Address is null)
        {
            Required(message.RecipientId, nameof(message.RecipientId));
            if (validate && (message.HumanRecipient ? message.RecipientId != "human" : !state.Responsibilities.Any(r => r.Id == message.RecipientId)))
                throw new InvalidOperationException("Unknown recipient.");
            return [message.RecipientId];
        }
        var address = message.Address;
        if (message.HumanRecipient || !string.IsNullOrEmpty(message.RecipientId))
            throw new InvalidOperationException("Use either an explicit recipient or a semantic address.");
        if (address.TicketId is null && address.ModuleId is null && address.Role is null)
            throw new InvalidOperationException("Semantic address requires ticket, module or role.");
        if (address.Role.HasValue && !Enum.IsDefined(address.Role.Value)) throw new InvalidOperationException("Unknown role.");
        if (validate) OrganizationScope(null, address.TicketId, address.ModuleId);
        return state.Responsibilities.Where(r =>
            (address.TicketId is null || r.OwnsTicket(address.TicketId)) &&
            (address.ModuleId is null || IsModuleInScope(r.ModuleIds, address.ModuleId)) &&
            (address.Role is null || r.Role == address.Role)).Select(r => r.Id).Order(StringComparer.Ordinal).ToArray();
    }

    public string[] ResolveOrganizationRecipients(GraphMessageAddress address)
    {
        lock (_gate)
        {
            return ResolveMessageRecipients(ReadOrganizationSnapshot(), new("", false, "resolve", "resolve", null, null, 0) { Address = address }, validate: true);
        }
    }

    public GraphOrganizationMessage[] ReadOrganizationInbox(string recipientId, bool human, GraphExecutionIdentity? hostIdentity = null)
    {
        lock (_gate)
        {
            var state = ReadOrganizationSnapshot(); var actor = OrganizationActor(state, hostIdentity);
            if (actor != recipientId || human != (actor == "human")) throw new InvalidOperationException("Inbox identity mismatch.");
            return state.Messages.Where(m => m.Content.HumanRecipient == human && ResolveMessageRecipients(state, m).Contains(recipientId)
                && (hostIdentity?.RequestBatch is not { } batch || batch.Contains(m.Id))).ToArray();
        }
    }

    public GraphOrganizationSnapshot ResolveOrganizationRequest(string commandId, string messageId, GraphRequestStatus status,
        string reason, GraphExecutionIdentity? hostIdentity = null) =>
        ResolveOrganizationRequestWithReferences(commandId, messageId, status, reason, null, hostIdentity);

    internal GraphOrganizationSnapshot ResolveOrganizationRequestWithReferences(string commandId, string messageId, GraphRequestStatus status,
        string reason, GraphReference[]? references, GraphExecutionIdentity? hostIdentity = null)
    {
        var blocking = false;
        object payload = references is null ? new { messageId, status, reason } : new { messageId, status, reason, references };
        return OrganizationChange(commandId, payload, hostIdentity, (state, actor) =>
        {
            var message = state.Messages.Single(m => m.Id == messageId);
            blocking = message.BlockingRunId is not null;
            return ResolveOrganizationRequestCore(state, message, actor, hostIdentity, status, reason, references);
        }, wakeQueue: () => blocking);
    }

    private GraphOrganizationSnapshot ResolveOrganizationRequestCore(GraphOrganizationSnapshot state, GraphOrganizationMessage message,
        string actor, GraphExecutionIdentity? identity, GraphRequestStatus status, string reason, GraphReference[]? references = null)
    {
        if (message.Content.Communication != GraphCommunicationKind.Request ||
            message.RequestStatus is not (null or GraphRequestStatus.Open) ||
            status is not (GraphRequestStatus.Resolved or GraphRequestStatus.Declined or GraphRequestStatus.Cancelled))
            throw new InvalidOperationException("Invalid request lifecycle transition.");
        var authorized = status == GraphRequestStatus.Cancelled ? actor == message.EffectiveSenderId :
            message.Content.HumanRecipient == (identity is null && actor == "human") && ResolveMessageRecipients(state, message).Contains(actor);
        if (identity?.RequestBatch is { } batch && !batch.Contains(message.Id))
            throw new InvalidOperationException("This request is outside the host-assigned answer batch.");
        if (message.BlockingRunId is not null && actor is ("human" or "host") && status == GraphRequestStatus.Cancelled)
            authorized = true;
        if (!authorized) throw new InvalidOperationException("Only the recipient resolves/declines; only the sender cancels.");
        Required(reason, nameof(reason));
        ValidateMessageReferences(references, status == GraphRequestStatus.Resolved ? message.Content.CompletionTicketId : null);
        if (message.BlockingRunId is { } runId)
        {
            var context = Current;
            var limit = Options(context, _connection!, _transaction!).Adaptation.MessageCharacters;
            if (identity is not null && status != GraphRequestStatus.Cancelled && reason.Length > limit)
                throw new ArgumentException($"A blocking request answer is limited to {limit} characters.");
            var ticket = Ticket(context, message.Content.BlocksTicketId!);
            if (status != GraphRequestStatus.Cancelled &&
                    (ticket.Status != RebirthTicketStatus.WaitingDependency || BlockingRecipient(state, message)?.Id != actor ||
                    IsMandateInvalidated(context, _connection!, _transaction!, ticket.Id) ||
                    identity is null || !IsRunAuthorized(context.Path, identity.TicketId, identity.RunId)))
                throw new InvalidOperationException("The blocking request has no authorized answer at this checkpoint.");
            if (ticket.Status == RebirthTicketStatus.WaitingDependency)
                context.Kernel.ReleaseRequestDependency(CommandId(), runId, status == GraphRequestStatus.Resolved, Now());
            else if (status == GraphRequestStatus.Cancelled && ticket.Status == RebirthTicketStatus.Active && actor == "human")
                throw new InvalidOperationException("Stop the live requesting run before cancelling its dependency.");
        }
        var closed = Now();
        var messages = state.Messages.Select(m => m.Id == message.Id ? m with
        {
            RequestStatus = status, Resolution = reason, ResolutionReferences = references, ClosedUtc = closed,
            AssignedRecipientId = status == GraphRequestStatus.Cancelled || message.Content.HumanRecipient ? message.AssignedRecipientId : actor,
            AnswerRunId = status == GraphRequestStatus.Cancelled ? null : identity?.RunId,
            Status = status == GraphRequestStatus.Resolved ? GraphMessageStatus.Applied : GraphMessageStatus.Rejected
        } : m).ToArray();
        if (actor != message.EffectiveSenderId && status != GraphRequestStatus.Cancelled)
        {
            var recipient = message.EffectiveSenderId == "host" ? "project-lead" : message.EffectiveSenderId;
            var reply = new GraphMessageDraft(recipient, recipient == "human", "reply", reason, message.Content.TicketId, message.Content.ModuleId,
                Revision(Current, _connection!, _transaction!)) { InReplyTo = message.Id, References = references };
            messages = [..messages, new GraphOrganizationMessage(checked(messages.Max(m => m.Sequence) + 1), Id("message"), actor, reply, GraphMessageStatus.Received, null)
                { SentUtc = closed }];
        }
        return state with { Messages = messages };
    }

    public GraphOrganizationSnapshot IssueOrganizationControl(string commandId, string ticketId, GraphControlKind kind, string reason)
    {
        lock (_gate)
        {
            HumanOnly();
            var result = OrganizationChange(commandId, new { operation = "control", ticketId, kind, reason }, null, (state, actor) =>
            {
                OrganizationScope(null, ticketId, null); Required(reason, nameof(reason));
                if (!Enum.IsDefined(kind)) throw new InvalidOperationException("Unknown control kind.");
                var decision = Current.Kernel.RecordVeto(commandId + ":kernel", Current.AuthorityId, ticketId,
                    "ticket:" + ticketId, "ticket", reason, "human", Now()).Decision;
                if (kind == GraphControlKind.Stop)
                    Current.Kernel.RequestStop(commandId + ":stop-request", ticketId, reason, Now(), "human");
                if (Current.Runs.TryGetValue(ticketId, out var run))
                {
                    run.StopRequested = true;
                    Execute(_connection!, _transaction, "UPDATE graph_run_links SET stop_requested=1 WHERE run_id=$id", ("$id", run.Id));
                }
                foreach (var request in state.Messages.Where(m => m.IsOpenRequest && m.Content.BlocksTicketId == ticketId))
                    state = ResolveOrganizationRequestCore(state, request, "host", null, GraphRequestStatus.Cancelled, "Human withdrew execution authority.");
                return state with { Controls = [..state.Controls, new GraphOrganizationControl(Id("control"), decision.Id,
                    ticketId, kind, reason, GraphControlStatus.Effective)] };
            });
            var issued = result.Controls.Last();
            CancelLinkedRepairs(Current, ticketId);
            if (Current.Kernel.ReadSnapshot(Current.AuthorityId).Decisions.Any(d => d.Id == issued.DecisionId && d.Status == "Active") &&
                Current.Runs.TryGetValue(ticketId, out var managed)) managed.Cancellation.Cancel();
            return result;
        }
    }

    public GraphOrganizationSnapshot RevokeOrganizationControl(string commandId, string controlId, string reason) =>
        OrganizationChange(commandId, new { operation = "revoke-control", controlId, reason }, null, (state, actor) =>
        {
            Required(reason, nameof(reason));
            var control = state.Controls.Single(c => c.Id == controlId);
            if (control.Status != GraphControlStatus.Effective) throw new InvalidOperationException("Control is not effective.");
            Current.Kernel.LiftVeto(commandId + ":kernel", Current.AuthorityId, control.DecisionId, "human", Now());
            return state with { Controls = state.Controls.Select(c => c.Id == controlId ? c with { Status = GraphControlStatus.Revoked } : c).ToArray() };
        });

}
