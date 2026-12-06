using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private const string ReviewPlanKind = "organization-review-plan";
    private const string ReviewResultKind = "organization-review-result";

    public sealed record ReviewSample(string[] Tickets, string[] Runs, string[] ObservedModels, int RunsWithoutTokenUsage,
        double? Value);
    public sealed record OrganizationReviewResult(string Status, ReviewSample? Observed, double? ObservedChange, string? SupersededBy = null);
    public sealed record OrganizationReview(string ChangeId, GraphReorganizationKind Operation, string? DecisionRunId,
        string? DecisionModel, string[] Modules, string[] TicketIds, string[] ResponsibilityIds, long StartCursor,
        GraphReorganizationReview Expectation, ReviewSample Baseline, OrganizationReviewResult? Result = null);

    private void RecordOrganizationReview(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string changeId,
        GraphReorganizationPlan plan, GraphOptions options, GraphSnapshot graph, string[] modules, HashSet<string> affected,
        IEnumerable<string> tickets, GraphExecutionIdentity? identity)
    {
        var pending = LoadOrganizationReviews(context, c, tx, pendingOnly: true);
        if (plan.Review is null && !options.Reorganization.RequireReview && pending.Count == 0) return;
        var byParent = graph.Modules.Where(module => module.ParentId is not null).ToLookup(module => module.ParentId!, module => module.Id);
        var scopeIds = modules.ToHashSet(StringComparer.Ordinal);
        var descendants = new Queue<string>(modules);
        while (descendants.TryDequeue(out var id))
            foreach (var child in byParent[id])
                if (scopeIds.Add(child)) descendants.Enqueue(child);
        var scope = scopeIds.Order(StringComparer.Ordinal).ToArray();
        var ticketIds = tickets.Distinct(StringComparer.Ordinal).ToArray();
        if (plan.Review is { } review)
        {
            if (!Enum.IsDefined(review.Metric) || !Enum.IsDefined(review.Target) ||
                !double.IsFinite(review.Value) || review.Value < 0 || review.AfterCompletedTickets < 1 || review.BaselineTickets is < 1)
                throw new ArgumentException("Specify a valid observation metric, target and positive ticket counts.");
            if (scope.Length == 0 && ticketIds.Length == 0)
                throw new ArgumentException("A review requires affected modules or tickets.");
            var cursor = Convert.ToInt64(Scalar(c, tx, "SELECT COALESCE(MAX(cursor),0) FROM graph_events WHERE project_id=$p",
                ("$p", context.AuthorityId)));
            var model = identity is null ? null : Scalar(c, tx, "SELECT model FROM graph_runs WHERE run_id=$run", ("$run", identity.RunId)) as string;
            var baseline = SampleOrganizationWork(context, c, tx, scope, ticketIds, review.Metric,
                review.BaselineTickets ?? review.AfterCompletedTickets, 0, cursor, latest: true);
            var observation = new OrganizationReview(changeId, plan.Operation, identity?.RunId, model, scope, ticketIds,
                affected.Order(StringComparer.Ordinal).ToArray(), cursor, review, baseline);
            StoreEntry(context, c, tx, identity?.TicketId, null, ReviewPlanKind, Serialize(observation), changeId, "host");
        }
        else if (options.Reorganization.RequireReview)
            throw new InvalidOperationException("The current reorganization policy requires a measurable review plan.");

        foreach (var prior in pending)
        {
            if (!(prior.ResponsibilityIds.Any(affected.Contains) ||
                prior.Modules.Intersect(scope, StringComparer.Ordinal).Any() || prior.TicketIds.Intersect(ticketIds, StringComparer.Ordinal).Any()))
                continue;
            StoreEntry(context, c, tx, null, null, ReviewResultKind,
                Serialize(new OrganizationReviewResult("Superseded", null, null, changeId)), prior.ChangeId, "host");
        }
    }

    private static ReviewSample SampleOrganizationWork(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        string[] modules, string[] ticketIds, GraphReviewMetric metric, int count, long after, long? through, bool latest)
    {
        // Cursor order separates the two samples even when several events share a timestamp.
        var work = Query(c, tx, """
            WITH starts AS (
                SELECT e.ticket_id, MIN(e.cursor) AS first_start
                FROM graph_events e JOIN graph_runs r ON r.run_id=json_extract(e.payload_json,'$.runId') AND r.executor='graph'
                WHERE e.project_id=$p AND e.type='run.started' GROUP BY e.ticket_id
            ), completions AS (
                SELECT e.ticket_id, MIN(e.cursor) AS completed
                FROM graph_events e JOIN graph_tickets t ON t.ticket_id=e.ticket_id
                JOIN starts s ON s.ticket_id=e.ticket_id
                WHERE e.project_id=$p AND e.type='ticket.completed' AND s.first_start>$after
                  AND ($through IS NULL OR e.cursor<=$through) AND t.route='graph'
                  AND (EXISTS(SELECT 1 FROM json_each($tickets) id WHERE id.value=e.ticket_id)
                    OR EXISTS(SELECT 1 FROM graph_ticket_modules m JOIN json_each($modules) id ON id.value=m.module_id
                              WHERE m.ticket_id=e.ticket_id))
                GROUP BY e.ticket_id
                ORDER BY CASE WHEN $latest=1 THEN -MIN(e.cursor) ELSE MIN(e.cursor) END
                LIMIT $count
            )
            SELECT c.ticket_id,r.run_id,r.started_utc,r.ended_utc,
                (SELECT json_extract(g.text,'$.modelUsage') FROM graph_entries g WHERE g.project_id=$p AND g.kind='run-result'
                    AND g.actor='executor' AND g.reference=r.run_id AND json_valid(g.text) LIMIT 1)
            FROM completions c JOIN graph_events e ON e.ticket_id=c.ticket_id AND e.type='run.started' AND e.cursor<c.completed
            JOIN graph_runs r ON r.run_id=json_extract(e.payload_json,'$.runId') AND r.executor='graph'
            WHERE r.ended_utc IS NOT NULL
            ORDER BY c.completed,e.cursor
            """, row => (Ticket: row.GetString(0), Run: row.GetString(1), Milliseconds: Math.Max(0, row.GetInt64(3) - row.GetInt64(2)),
                Usage: row.IsDBNull(4) ? null : Deserialize<GraphModelUsage>(row.GetString(4))),
            ("$p", context.AuthorityId), ("$tickets", Serialize(ticketIds)), ("$modules", Serialize(modules)),
            ("$after", after), ("$through", through), ("$latest", latest ? 1 : 0), ("$count", count));
        var completed = work.Select(item => item.Ticket).Distinct(StringComparer.Ordinal).ToArray();
        var missing = work.Count(item => item.Usage is null);
        var value = completed.Length == 0 ? null : metric switch
        {
            GraphReviewMetric.RunsPerTicket => (double)work.Count / completed.Length,
            GraphReviewMetric.RunMillisecondsPerTicket => work.Sum(item => (double)item.Milliseconds) / completed.Length,
            GraphReviewMetric.TokensPerTicket when missing == 0 => work.Sum(item =>
                (double)item.Usage!.InputTokens + item.Usage.OutputTokens) / completed.Length,
            _ => (double?)null
        };
        return new(completed, work.Select(item => item.Run).ToArray(),
            work.Select(item => item.Usage?.Model).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(), missing, value);
    }

    private static void SettleOrganizationReviews(ProjectContext context, SqliteConnection c, SqliteTransaction tx)
    {
        foreach (var item in LoadOrganizationReviews(context, c, tx, pendingOnly: true))
        {
            var expectation = item.Expectation;
            var sample = SampleOrganizationWork(context, c, tx, item.Modules, item.TicketIds, expectation.Metric,
                expectation.AfterCompletedTickets, item.StartCursor, null, latest: false);
            if (sample.Tickets.Length < expectation.AfterCompletedTickets) continue;
            var hasBaseline = item.Baseline.Tickets.Length >= (expectation.BaselineTickets ?? expectation.AfterCompletedTickets);
            var change = hasBaseline ? sample.Value - item.Baseline.Value : null;
            var met = expectation.Target switch
            {
                GraphReviewTarget.AtMost => sample.Value <= expectation.Value,
                GraphReviewTarget.AtLeast => sample.Value >= expectation.Value,
                GraphReviewTarget.DecreaseBy => change <= -expectation.Value,
                GraphReviewTarget.IncreaseBy => change >= expectation.Value,
                _ => false
            };
            var relative = expectation.Target is GraphReviewTarget.DecreaseBy or GraphReviewTarget.IncreaseBy;
            var status = relative && !hasBaseline ? "InsufficientBaseline" :
                !sample.Value.HasValue || relative && !change.HasValue ? "MissingMeasurement" : met ? "TargetMet" : "TargetMissed";
            StoreEntry(context, c, tx, null, null, ReviewResultKind,
                Serialize(new OrganizationReviewResult(status, sample, change)), item.ChangeId, "host");
        }
    }

    public IReadOnlyList<OrganizationReview> ReadOrganizationReviews(string? changeId = null) =>
        ReadOrganizationReviews(changeId, null);

    internal IReadOnlyList<OrganizationReview> ReadOrganizationReviews(string? changeId, GraphExecutionIdentity? identity)
    {
        lock (_gate)
        {
            var context = Current;
            return context.Authority.Atomic((c, tx) => LoadOrganizationReviews(context, c, tx, changeId: changeId)
                .Where(item => identity?.Role != GraphExecutionRole.ScopeLead ||
                    item.Modules.Length > 0 && item.Modules.All(module => IsModuleInScope(identity.ModuleIds, module)))
                .ToArray());
        }
    }

    private static List<OrganizationReview> LoadOrganizationReviews(ProjectContext context, SqliteConnection c, SqliteTransaction tx,
        bool pendingOnly = false, string? changeId = null) => Query(c, tx, """
        SELECT p.text,r.text FROM graph_entries p LEFT JOIN graph_entries r ON r.project_id=p.project_id AND r.reference=p.reference
            AND r.kind='organization-review-result' AND r.actor='host'
        WHERE p.project_id=$p AND p.kind='organization-review-plan' AND p.actor='host' AND ($id IS NULL OR p.reference=$id)
          AND ($pending=0 OR r.entry_id IS NULL)
        ORDER BY p.version DESC,p.entry_id DESC
        """, row => Deserialize<OrganizationReview>(row.GetString(0)) with
            { Result = row.IsDBNull(1) ? null : Deserialize<OrganizationReviewResult>(row.GetString(1)) },
        ("$p", context.AuthorityId), ("$id", changeId), ("$pending", pendingOnly ? 1 : 0));
}
