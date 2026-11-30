using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    internal object ReadRequestStatus(string? requestId)
    {
        lock (_gate)
        {
            var context = Current;
            return context.Kernel.Atomic((c, tx) =>
            {
                var state = Organization(context, c, tx);
                var settings = Options(context, c, tx);
                var authority = context.Kernel.ReadSnapshot(context.AuthorityId);
                var runs = authority.Runs.ToLookup(run => run.TicketId);
                var admitted = ReadAnswerAdmissions(context, c, tx);
                var projectLead = state.Responsibilities.Single(member => member.Role == GraphExecutionRole.ProjectLead).Id;
                var batches = authority.Tickets.Where(ticket => ticket.Route == RequestAnswerRoute)
                    .SelectMany(ticket => AnswerBatch(ticket).Select(id => (Id: id, Ticket: ticket))).ToLookup(item => item.Id);
                var requests = state.Messages.Where(message => message.Content.Communication == GraphCommunicationKind.Request &&
                    (requestId is null || requestId == message.Id)).ToArray();
                if (requestId is not null && requests.Length == 0) throw new ArgumentException("Unknown project request.");
                var attention = OpenLeadAttention(state).Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
                return requests.Select(message =>
                {
                    var recipients = ResolveMessageRecipients(state, message);
                    var owner = recipients.Length == 1 ? recipients[0] : null;
                    var attempts = batches[message.Id].SelectMany(item => runs[item.Ticket.Id]
                        .Where(run => !admitted.TryGetValue(run.Id, out var batch) || batch.Contains(message.Id)).Select(run => new
                    {
                        recipientId = item.Ticket.Owner, answerTicketId = item.Ticket.Id, runId = run.Id,
                        status = run.Status, run.StartedUtc, run.EndedUtc, run.Settled
                    })).ToArray();
                    var canRun = settings.Enabled && settings.AutoAdvance && settings.ComputeQuota > 0 &&
                        authority.Project.Status == RebirthProjectStatus.Active &&
                        authority.Brief.Brief.Autonomy == RebirthAutonomy.WithinMandate && RemainingExecutionBudget() > TimeSpan.Zero;
                    var policy = settings.Gates.Requests;
                    var held = policy.OnExhaustion == GraphRequestExhaustion.Hold ||
                        policy.OnExhaustion == GraphRequestExhaustion.Escalate && owner == projectLead && !policy.ReplanAtProjectLead;
                    var exhausted = attempts.Count(run => run.recipientId == owner && run.Settled && run.EndedUtc is not null) > policy.RetryLimit;
                    var sourceStatus = authority.Tickets.SingleOrDefault(ticket => ticket.Id == message.Content.BlocksTicketId)?.Status;
                    var pendingReason = !message.IsOpenRequest ? null : owner is null ? "NeedsOwner" :
                        message.BlockingRunId is null ? attention.Contains(message.Id) ? "LeadAttentionPolicy" : "NaturalTurn" :
                        sourceStatus != RebirthTicketStatus.WaitingDependency ? "SourceCheckpointPending" :
                        attempts.Any(run => run.status == RebirthRunStatus.Unknown) ? "AnswerEffectsUnknown" :
                        attempts.Any(run => run.status is RebirthRunStatus.Queued or RebirthRunStatus.Running) ? "AnswerRunning" :
                        exhausted ? held ? "HeldByExhaustionPolicy" : "RecoveryPending" :
                        !canRun ? "AutonomyOrExecutionBudget" :
                        !settings.Gates.WakeForBlockingRequests || !AllowsRequestWake(state, owner) ? "WakeDisabled" :
                        !HasWakeBudget(context, c, tx, settings.Gates, owner) ? "WakeBudget" :
                        batches[message.Id].Any(item => item.Ticket.Owner == owner && item.Ticket.Status is
                            RebirthTicketStatus.Proposed or RebirthTicketStatus.Authorized) ? "AnswerQueued" : "SchedulerOrBatchWindow";
                    return new { message.Id, message.RequestStatus, message.Content.Purpose, message.Content.Address, owner, pendingReason,
                        message.Content.BlocksTicketId, sourceStatus, message.SentUtc, message.ClosedUtc, message.AnswerRunId, attempts };
                }).ToArray();
            });
        }
    }
}
