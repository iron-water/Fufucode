using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;
using static Fufucode.AutoDev.Graph.GraphStorage;

namespace Fufucode.AutoDev.Graph;

internal sealed class GraphIndependentReviewException(string message) : InvalidOperationException(message);

internal sealed record GraphIndependentReviewRun(string TicketId, string ReviewId, string Model, string Prompt, int BudgetMinutes, string? Repository = null, string? Backend = null);
internal interface IGraphIndependentReviewer
{
    Task<GraphRunResult> ReviewAsync(GraphIndependentReviewRun request, CancellationToken token);
}

internal sealed record GraphReviewCriterion(string Criterion, string Verdict, string Reason);
internal sealed record GraphIndependentReviewReceipt(string Id, string TicketId, string RunId, string AcceptanceDigest,
    string BaselineCommit, string Commit, string? PatchHash, string ValidationContract, string? AuthorModel, string? AuthorSession, string RequestedModel,
    string? Model, string? SessionId, string Status, string? Error, GraphReviewCriterion[] Criteria,
    GraphModelUsage? Usage, GraphIndependentReviewPolicy Policy);

public sealed partial class GraphProjectService
{
    internal sealed record ReviewBinding(GraphIndependentReviewPolicy Policy, string AcceptanceDigest, string[] Acceptance,
        string Goal, GraphRun Run, string? AuthorModel);

    internal ReviewBinding? ReadIndependentReviewBinding(string ticketId, string runId)
    {
        lock (_gate)
        {
            var context = Current;
            return context.Authority.Atomic((c, tx) =>
            {
                var policy = RequiredIndependentReview(context, c, tx, ticketId);
                if (policy is null) return null;
                var ticket = GraphAuthority.GetProjectTicket(c, tx, context.AuthorityId, ticketId);
                var run = GraphAuthority.GetLatestTicketRun(c, tx, ticket.Id);
                if (run?.Id != runId || run.Status != GraphRunState.Completed)
                    throw new InvalidOperationException("Independent review requires the latest completed author run.");
                var sourceText = Scalar(c, tx, """
                    SELECT text FROM graph_entries WHERE project_id=$p AND kind='run-result' AND reference=$run AND actor='executor'
                    ORDER BY created_utc DESC,entry_id DESC LIMIT 1
                    """, ("$p", context.AuthorityId), ("$run", run.Id)) as string;
                string? author = null;
                if (sourceText is not null)
                {
                    using var json = System.Text.Json.JsonDocument.Parse(sourceText);
                    if (json.RootElement.TryGetProperty("modelUsage", out var usage) && usage.ValueKind == System.Text.Json.JsonValueKind.Object)
                        author = Deserialize<GraphModelUsage>(usage.GetRawText()).Model;
                }
                return new ReviewBinding(policy, ticket.AcceptanceDigest, ticket.Acceptance, ticket.Goal, ToGraphRun(run), author);
            });
        }
    }

    private static GraphIndependentReviewPolicy? RequiredIndependentReview(ProjectContext context, SqliteConnection c,
        SqliteTransaction tx, string ticketId)
    {
        var policy = Options(context, c, tx).Gates.IndependentReview;
        return policy.Required || policy.OnRisk != GraphVerificationRisk.None &&
            (VerificationRisk(context, c, tx, ticketId) & policy.OnRisk) != 0 ? policy : null;
    }

    internal Task<GraphRunResult> ExecuteIndependentReviewAsync(GraphIndependentReviewRun request, CancellationToken token) =>
        _executor is IGraphIndependentReviewer reviewer ? reviewer.ReviewAsync(request, token) :
            Task.FromResult(new GraphRunResult("Failed", "", "The configured execution backend does not support independent reviews."));

    internal void RecordIndependentReview(GraphIndependentReviewReceipt receipt)
    {
        lock (_gate)
        {
            HumanOnly();
            var context = Current;
            Change(context, "Recorded independent model review", (c, tx) =>
            {
                Ticket(context, receipt.TicketId);
                Entry(context, c, tx, receipt.TicketId, null, "independent-review", Serialize(receipt), receipt.RunId, "host-verifier");
                return true;
            });
        }
    }

    internal GraphIndependentReviewReceipt[] ReadIndependentReviews(string? ticketId)
    {
        var snapshot = ReadSnapshot();
        if (ticketId is not null && !snapshot.Tickets.Any(ticket => ticket.Id == ticketId))
            throw new ArgumentException("Unknown project ticket.");
        return snapshot.Entries.Where(entry => entry is { Kind: "independent-review", Actor: "host-verifier" } &&
            (ticketId is null || entry.TicketId == ticketId)).Select(entry => Deserialize<GraphIndependentReviewReceipt>(entry.Text)).ToArray();
    }

    internal void EnsureIndependentReview(string ticketId, string runId, string commit, string validationContract,
        GraphIndependentReviewReceipt? receipt)
    {
        var binding = ReadIndependentReviewBinding(ticketId, runId);
        if (binding is null) return;
        if (receipt is not { Status: "Passed" } || receipt.TicketId != ticketId || receipt.RunId != runId ||
            receipt.Commit != commit || receipt.ValidationContract != validationContract || receipt.Policy != binding.Policy ||
            receipt.AcceptanceDigest != binding.AcceptanceDigest || receipt.AuthorSession != binding.Run.SessionId ||
            receipt.AuthorModel != binding.AuthorModel)
            throw new GraphIndependentReviewException(
                "Current gate requires a passing independent review for this version and verification. Review policy or work changed.");
    }

    private static void RequireIndependentAcceptance(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        GraphTicketRecord ticket, string evidenceReference)
    {
        var policy = RequiredIndependentReview(context, c, tx, ticket.Id);
        if (policy is null) return;
        var run = GraphAuthority.GetLatestTicketRun(c, tx, ticket.Id);
        var basis = Query(c, tx, """
            SELECT text FROM graph_entries WHERE project_id=$p AND ticket_id=$t AND actor='host-verifier'
              AND kind IN ('host-verification','goal-verification') AND reference=$ref AND json_extract(text,'$.runId')=$run
            """, row => row.GetString(0), ("$p", context.AuthorityId), ("$t", ticket.Id), ("$ref", evidenceReference), ("$run", run?.Id))
            .Select(text =>
            {
                using var json = System.Text.Json.JsonDocument.Parse(text);
                return json.RootElement.TryGetProperty("independentReviewId", out var id) ? id.GetString() : null;
            }).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        var reviews = Query(c, tx, """
            SELECT text FROM graph_entries WHERE project_id=$p AND ticket_id=$t AND actor='host-verifier'
              AND kind='independent-review' AND reference=$run
            """, row => Deserialize<GraphIndependentReviewReceipt>(row.GetString(0)),
            ("$p", context.AuthorityId), ("$t", ticket.Id), ("$run", run?.Id));
        if (run?.Status != GraphRunState.Completed || !reviews.Any(r => basis.Contains(r.Id) && r.Status == "Passed" &&
            r.Policy == policy && r.AcceptanceDigest == ticket.AcceptanceDigest))
            throw new InvalidOperationException("Current gate requires the host verification to include an independent model review.");
    }
}
