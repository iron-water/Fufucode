using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    internal sealed record GoalChildEvidence(string ParentId, string TicketId, string TicketStatus, string DelegatingRun,
        string? DeliveryRun, string? VerifiedCommit, string? VerificationContractHash, string? EvidenceReference,
        string[] CoveredCriteria, string State);
    internal sealed record GoalEvidence(string TicketId, string? RunId, string? IntegratedCommit, string[] Acceptance,
        GoalChildEvidence[] Children, string[] Pending, string[] CriteriaWithoutCurrentChildCheck, string? Basis);
    private sealed record Delegation(string RunId, string TicketId);
    private sealed record HostCheck(string RunId, string AcceptanceDigest, string Reference, string Producer);
    private sealed record IntegrationVersion(string RunId, string IntegrationCommit, string JournalPath, string VerificationHash);
    private sealed record GoalCheck(string RunId, string Basis, string IntegratedCommit, string Reference, string ContractHash,
        string? IndependentReviewId = null);

    private void RecordVerifiedTestEvidence(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        string ticketId, string runId, IEnumerable<string> criteria, string reference, string producer)
    {
        foreach (var criterion in criteria)
        {
            var evidence = context.Authority.AddEvidence(CommandId(), ticketId, runId, GraphEvidenceKind.Test,
                criterion, reference, true, producer, Now());
            FingerprintEvidence(context, c, tx, evidence, "host-verifier");
        }
    }

    /// <summary>Application composition-root bridge only. Never exposed as an agent tool or a historical JSON receipt.</summary>
    internal void CompleteHostVerifiedWork(string ticketId, string runId, string acceptanceDigest,
        string reference, string producer, string[] coveredCriteria, Func<bool> verifyLiveReceipt, bool internalCompletion,
        string continuation, string continuationReason, string? independentReviewId)
    {
        lock (_gate)
        {
            HumanOnly();
            RequireDeliveryAuthorization(ticketId);
            RequireVersionedDelivery(ticketId);
            var context = Current;
            Required(reference, nameof(reference)); Required(producer, nameof(producer));
            if (continuation is not ("active_goal" or "successor" or "no_followup"))
                throw new ArgumentException("Explicit continuation is required.");
            Required(continuationReason, nameof(continuationReason));
            if (!verifyLiveReceipt()) throw new InvalidOperationException("Host verification is stale or not live.");
            Change(context, "Recorded live host verification", (c, tx) =>
            {
                var ticket = GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, ticketId);
                if (ticket.Status != GraphTicketState.Review || ticket.AcceptanceDigest != acceptanceDigest)
                    throw new InvalidOperationException("Verification does not match the current reviewing work contract.");
                var run = GraphAuthority.GetRun(c, tx, runId);
                if (run.TicketId != ticketId || run.Status != GraphRunState.Completed)
                    throw new InvalidOperationException("Execution is not settled successfully.");
                if (!verifyLiveReceipt()) throw new InvalidOperationException("Verification changed before durable completion.");
                if (coveredCriteria.Length == 0 || coveredCriteria.Any(criterion => !ticket.Acceptance.Contains(criterion, StringComparer.Ordinal)))
                    throw new InvalidOperationException("Verification must explicitly identify current acceptance criteria.");
                RecordVerifiedTestEvidence(context, c, tx, ticketId, runId, coveredCriteria, reference, producer);
                Entry(context, c, tx, ticketId, null, "host-verification", Serialize(new
                { runId, acceptanceDigest, reference, producer, internalCompletion, continuation, continuationReason, independentReviewId }), reference, "host-verifier");
                if (internalCompletion)
                    context.Authority.CompleteTicket(CommandId(), ticketId, Now());
                return true;
            });
            SignalProjectLead(context.Path, "run-terminal", runId);
            if (internalCompletion) KickQueue(context);
        }
    }

    internal GoalEvidence ReadGoalEvidence(string ticketId)
    {
        lock (_gate)
        {
            HumanOnly();
            var context = Current;
            return context.Authority.Atomic((c, tx) => BuildGoalEvidence(context, c, tx, ticketId));
        }
    }

    private static bool IsDelegatedGoal(GraphSnapshot graph, string ticketId) =>
        graph.Entries.Any(e => e.TicketId == ticketId && e.Kind == "work-delegated") &&
        graph.Entries.Any(e => e.TicketId == ticketId && e.Kind == "run-result" && e.Actor == "executor" &&
            IsDelegatedResult(e));

    private static bool IsDelegatedResult(GraphEntry entry)
    {
        using var data = JsonDocument.Parse(entry.Text);
        return data.RootElement.TryGetProperty("deliveryStatus", out var status) && status.GetString() == "DelegatedWork";
    }

    private GoalEvidence BuildGoalEvidence(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string ticketId)
    {
        var graph = BuildLiveSnapshot(context, c, tx, includeNavigation: false);
        var authority = GraphAuthority.ReadSnapshot(c, tx, context.AuthorityId);
        var target = GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, ticketId);
        var tickets = authority.Tickets.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var runs = authority.Runs.GroupBy(r => r.TicketId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.StartedUtc).ThenByDescending(r => r.EndedUtc).ToArray());
        var delegations = graph.Entries.Where(e => e.Kind == "work-delegated").ToLookup(e => e.TicketId);
        var entries = graph.Entries.ToLookup(e => e.TicketId);
        var children = new List<GoalChildEvidence>();
        var pending = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { ticketId };
        var changedPurpose = Scalar(c, tx, """
            SELECT MAX(version) FROM graph_entries WHERE project_id=$p AND kind='purpose'
                AND json_extract(text,'$.before') <> json_extract(text,'$.after')
            """, ("$p", context.AuthorityId));
        var purposeVersion = changedPurpose is null or DBNull ? 0L : Convert.ToInt64(changedPurpose);
        bool Stale(string id) => IsMandateInvalidated(context, c, tx, id) ||
            (Scalar(c, tx, """
                SELECT version FROM graph_entries WHERE project_id=$p AND ticket_id=$id AND kind='ticket-created'
                """, ("$p", context.AuthorityId), ("$id", id)) is long created && created < purposeVersion);
        bool Revoked(GraphTicketRecord t) => GraphAuthority.IsVetoed(c, tx, context.AuthorityId, t.Id, t.Route);
        GraphRunRecord? LastRun(string id) => runs.GetValueOrDefault(id)?.FirstOrDefault();
        bool DelegatedRun(string id, GraphRunRecord? run) => run?.Status == GraphRunState.Completed &&
            entries[id].Any(e => e.Kind == "run-result" && e.Actor == "executor" && e.Reference == run.Id && IsDelegatedResult(e));

        var integrated = Task.Run(() => ManagedGitIntegration.GetIntegratedCommitAsync(context.Path)).GetAwaiter().GetResult();
        var contained = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Contains(string commit)
        {
            if (integrated is null || commit.Length is not (40 or 64) || !commit.All(Uri.IsHexDigit)) return false;
            if (!contained.TryGetValue(commit, out var found))
            {
                found = commit == integrated || Task.Run(async () => (await ManagedDevelopmentWorkspace.Git(context.Path,
                    ["merge-base", "--is-ancestor", commit, integrated], CancellationToken.None, allowFailure: true)).Code == 0)
                    .GetAwaiter().GetResult();
                contained.Add(commit, found);
            }
            return found;
        }
        void Visit(string parentId)
        {
            foreach (var edge in delegations[parentId])
            {
                var work = Deserialize<Delegation>(edge.Text);
                if (!visited.Add(work.TicketId) || !tickets.TryGetValue(work.TicketId, out var child))
                {
                    pending.Add(work.TicketId + ": invalid or repeated delegation");
                    continue;
                }
                var run = LastRun(child.Id);
                var version = entries[child.Id].Where(e => e.Kind == "integration-version" && e.Actor == "host")
                    .Select(e => Deserialize<IntegrationVersion>(e.Text)).LastOrDefault(v => v.RunId == run?.Id);
                var verification = entries[child.Id].Where(e => e.Kind == "host-verification" && e.Actor == "host-verifier")
                    .Select(e => Deserialize<HostCheck>(e.Text)).LastOrDefault(v => v.RunId == run?.Id && v.AcceptanceDigest == child.AcceptanceDigest);
                var basis = authority.Evidence.Where(e => e.TicketId == child.Id && e.RunId == run?.Id && e.Valid && e.Passed &&
                    e.Kind == GraphEvidenceKind.Test && e.AcceptanceDigest == child.AcceptanceDigest &&
                    verification is not null && e.Reference == verification.Reference && e.Verifier == verification.Producer).ToArray();
                var criteria = child.Acceptance.Where(criterion => basis.Any(e => e.Criterion == criterion)).ToArray();
                var branch = DelegatedRun(child.Id, run) && delegations[child.Id].Any() &&
                    child.Status is GraphTicketState.Review or GraphTicketState.Done;
                var state = Stale(child.Id) || Revoked(child) ? "StaleMandate" :
                    !runs.GetValueOrDefault(parentId, []).Any(r => r.Id == work.RunId && r.Status == GraphRunState.Completed) ? "UnsettledDelegation" :
                    branch ? "Delegated" :
                    child.Status != GraphTicketState.Done || run?.Status != GraphRunState.Completed ? "Unfinished" :
                    version is null || verification is null || criteria.Length != child.Acceptance.Length ||
                        !File.Exists(version.JournalPath) || !File.Exists(verification.Reference) ||
                        basis.Any(e => !EvidenceSourceMatches(c, tx, e.Id)) ? "MissingHostEvidence" :
                    !Contains(version.IntegrationCommit) ? "OutsideIntegratedHistory" : "Integrated";
                children.Add(new(parentId, child.Id, child.Status.ToString(), work.RunId, run?.Id, version?.IntegrationCommit,
                    version?.VerificationHash, verification?.Reference, criteria, state));
                if (state is not ("Integrated" or "Delegated")) pending.Add(child.Id + ": " + state);
                Visit(child.Id);
            }
        }

        var rootRun = LastRun(ticketId);
        if (!DelegatedRun(ticketId, rootRun) || target.Status is not (GraphTicketState.Review or GraphTicketState.Done) || Stale(ticketId) || Revoked(target))
            pending.Add("The parent has no current delegated delivery in Review or Done.");
        if (integrated is null) pending.Add("The repository has no managed integrated version.");
        Visit(ticketId);
        if (!children.Any(child => child.State == "Integrated")) pending.Add("No delegated child has valid versioned delivery.");
        var uncovered = target.Acceptance.Where(criterion => !children.Any(child => child.State == "Integrated" &&
            child.VerifiedCommit == integrated && child.CoveredCriteria.Contains(criterion, StringComparer.Ordinal))).ToArray();
        var childBindings = children.OrderBy(child => child.TicketId, StringComparer.Ordinal).Select(child => new
        {
            child.ParentId, child.TicketId, child.DelegatingRun, child.DeliveryRun, child.VerifiedCommit,
            child.VerificationContractHash, child.EvidenceReference, child.CoveredCriteria
        });
        return new(ticketId, rootRun?.Id, integrated, target.Acceptance, children.ToArray(), pending.ToArray(), uncovered,
            pending.Count == 0 ? Hash(Serialize(new { ticketId, rootRun!.Id, target.AcceptanceDigest, integrated, childBindings })) : null);
    }

    private static bool EvidenceSourceMatches(SqliteConnection c, SqliteTransaction tx, string evidenceId)
    {
        var source = Query(c, tx, "SELECT file_path,content_hash,content_size FROM graph_evidence WHERE evidence_id=$id AND file_path IS NOT NULL",
            r => (Path: r.GetString(0), Hash: r.GetString(1), Size: r.GetInt64(2)), ("$id", evidenceId)).SingleOrDefault();
        return source.Path is not null && ManagedFileGuard.FileMatches(source.Path, source.Hash, source.Size);
    }

    internal void RecordGoalVerification(GoalEvidence reviewed, ManagedValidation runner, ManagedValidationReceipt receipt,
        GraphIndependentReviewReceipt? independentReview)
    {
        lock (_gate)
        {
            HumanOnly();
            RequireDeliveryAuthorization(reviewed.TicketId);
            var context = Current;
            Change(context, "Recorded parent goal verification", (c, tx) =>
            {
                var current = BuildGoalEvidence(context, c, tx, reviewed.TicketId);
                var ticket = GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, current.TicketId);
                var output = receipt.StandardOutput?.Path;
                if (ticket.Status != GraphTicketState.Review || current.Basis is null || current.Basis != reviewed.Basis ||
                    receipt.Status != ManagedValidationStatus.Passed || receipt.TicketId != ticket.Id || receipt.RunId != current.RunId ||
                    output is null || !runner.VerifyCurrent(receipt))
                    throw new InvalidOperationException("Goal or child verification changed before the host could record the check.");
                EnsureIndependentReview(ticket.Id, current.RunId!, current.IntegratedCommit!, receipt.ContractHash, independentReview);
                RecordVerifiedTestEvidence(context, c, tx, ticket.Id, current.RunId!, ticket.Acceptance, output, receipt.Producer);
                Entry(context, c, tx, ticket.Id, null, "goal-verification",
                    Serialize(new GoalCheck(current.RunId!, current.Basis, current.IntegratedCommit!, output, receipt.ContractHash, independentReview?.Id)),
                    output, "host-verifier");
                return true;
            });
        }
    }

    private void RequireCurrentGoalVerification(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string ticketId, string reference)
    {
        var evidence = BuildGoalEvidence(context, c, tx, ticketId);
        var check = BuildLiveSnapshot(context, c, tx, includeNavigation: false).Entries
            .Where(e => e.TicketId == ticketId && e.Actor == "host-verifier" && e.Kind == "goal-verification")
            .Select(e => Deserialize<GoalCheck>(e.Text)).LastOrDefault(e => e.Reference == reference);
        if (evidence.Basis is null || check is null || check.Basis != evidence.Basis || check.RunId != evidence.RunId)
            throw new InvalidOperationException("Acceptance requires a current host goal verification of all delegated work.");
    }
}
