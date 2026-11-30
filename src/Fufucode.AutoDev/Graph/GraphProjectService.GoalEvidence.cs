using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation;
using Fufucode.Core.Automation.Rebirth;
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

    internal GoalEvidence ReadGoalEvidence(string ticketId)
    {
        lock (_gate)
        {
            HumanOnly();
            var context = Current;
            return context.Kernel.Atomic((c, tx) => BuildGoalEvidence(context, c, tx, ticketId));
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
        var graph = ReadSnapshot();
        var authority = context.Kernel.ReadSnapshot(context.AuthorityId);
        var target = Ticket(context, ticketId);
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
        bool Revoked(RebirthTicket t) => authority.Decisions.Any(d => d.Kind == RebirthDecisionKind.Veto && d.Status == "Active" &&
            (d.TicketId == t.Id || d.Target == "ticket:" + t.Id || d.Target == "route:" + t.Route || d.Target == "project:" + context.AuthorityId));
        RebirthRun? LastRun(string id) => runs.GetValueOrDefault(id)?.FirstOrDefault();
        bool DelegatedRun(string id, RebirthRun? run) => run?.Status == RebirthRunStatus.Completed &&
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
                    e.Kind == RebirthEvidenceKind.Test && e.AcceptanceDigest == child.AcceptanceDigest &&
                    verification is not null && e.Reference == verification.Reference && e.Verifier == verification.Producer).ToArray();
                var criteria = child.Acceptance.Where(criterion => basis.Any(e => e.Criterion == criterion)).ToArray();
                var branch = DelegatedRun(child.Id, run) && delegations[child.Id].Any() &&
                    child.Status is RebirthTicketStatus.Review or RebirthTicketStatus.Done;
                var state = Stale(child.Id) || Revoked(child) ? "StaleMandate" :
                    !runs.GetValueOrDefault(parentId, []).Any(r => r.Id == work.RunId && r.Status == RebirthRunStatus.Completed) ? "UnsettledDelegation" :
                    branch ? "Delegated" :
                    child.Status != RebirthTicketStatus.Done || run?.Status != RebirthRunStatus.Completed ? "Unfinished" :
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
        if (!DelegatedRun(ticketId, rootRun) || target.Status is not (RebirthTicketStatus.Review or RebirthTicketStatus.Done) || Stale(ticketId) || Revoked(target))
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

    // Legacy child receipts predate file fingerprints. They remain usable as historical receipts
    // while the current parent contract is independently executed on the integrated commit.
    private static bool EvidenceSourceMatches(SqliteConnection c, SqliteTransaction tx, string evidenceId)
    {
        var source = Query(c, tx, "SELECT file_path,content_hash,content_size FROM graph_evidence_sources WHERE evidence_id=$id",
            r => (Path: r.GetString(0), Hash: r.GetString(1), Size: r.GetInt64(2)), ("$id", evidenceId)).SingleOrDefault();
        if (source.Path is null) return true;
        try
        {
            using var stream = File.OpenRead(source.Path);
            return stream.Length == source.Size && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))
                .Equals(source.Hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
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
                var ticket = Ticket(context, current.TicketId);
                var output = receipt.StandardOutput?.Path;
                if (ticket.Status != RebirthTicketStatus.Review || current.Basis is null || current.Basis != reviewed.Basis ||
                    receipt.Status != ManagedValidationStatus.Passed || receipt.TicketId != ticket.Id || receipt.RunId != current.RunId ||
                    output is null || !runner.VerifyCurrent(receipt))
                    throw new InvalidOperationException("Goal or child verification changed before the host could record the check.");
                EnsureIndependentReview(ticket.Id, current.RunId!, current.IntegratedCommit!, receipt.ContractHash, independentReview);
                foreach (var criterion in ticket.Acceptance)
                {
                    var evidence = context.Kernel.AddEvidence(CommandId(), ticket.Id, current.RunId, RebirthEvidenceKind.Test,
                        criterion, output, true, receipt.Producer, Now());
                    FingerprintEvidence(context, c, tx, evidence, "host-verifier");
                }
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
        var check = ReadSnapshot().Entries.Where(e => e.TicketId == ticketId && e.Actor == "host-verifier" && e.Kind == "goal-verification")
            .Select(e => Deserialize<GoalCheck>(e.Text)).LastOrDefault(e => e.Reference == reference);
        if (evidence.Basis is null || check is null || check.Basis != evidence.Basis || check.RunId != evidence.RunId)
            throw new InvalidOperationException("Acceptance requires a current host goal verification of all delegated work.");
    }
}
