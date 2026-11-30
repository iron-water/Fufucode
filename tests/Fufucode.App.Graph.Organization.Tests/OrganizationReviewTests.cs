using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class OrganizationReviewTests
{
    internal static async Task RunAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "review-project")).FullName;
        var data = Path.Combine(root, "review-data");
        var evidence = Path.Combine(project, "proof.txt");
        File.WriteAllText(evidence, "fixture proof");
        var actualLeadPrompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        GraphProjectService graph = null!;
        var executor = new Callback(async request =>
        {
            var identity = request.Identity!;
            var tools = new GraphToolHandler(graph, project, identity);
            if (identity.Role == GraphExecutionRole.ProjectLead)
            {
                var result = await tools.ExecuteAsync(new("reviews-from-lead", "graph_reviews", "{}"));
                if (result.Success)
                    actualLeadPrompt.TrySetResult(request.Prompt + "\n" + result.Content);
                else
                    actualLeadPrompt.TrySetException(new InvalidOperationException(result.Content));
            }
            else if (request.HandoffRequired)
            {
                var handoff = graph.ReadOrganizationSnapshot().Handoffs.Single(item =>
                    item.ResponsibilityId == identity.ResponsibilityId && item.AcceptedRunId is null);
                var result = await tools.ExecuteAsync(new("accept:" + handoff.Id, "graph_ack_handoff", JsonSerializer.Serialize(new
                { handoffId = handoff.Id, commitments = handoff.Commitments })));
                Check(result.Success, result.Content);
            }
            var title = graph.ReadSnapshot().Tickets.Single(ticket => ticket.Id == identity.TicketId).Title;
            return new("completed", "fixture")
            {
                ModelUsage = title == "missing usage" ? null : new("fixture/model", title == "baseline" ? 900 : 100, 100)
            };
        });

        string parent, module, outside, changeId;
        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("review", project);
            graph.SetPurpose("Review topology against completed work");
            parent = graph.UpsertModule(null, null, "Parent", "Fixture parent", []).Id;
            module = graph.UpsertModule(null, parent, "Child", "Fixture child", []).Id;
            outside = graph.UpsertModule(null, null, "Unrelated", "Excluded from review", []).Id;
            await Finish("baseline", module);
            var crossing = graph.CreateTicket("crossing", "Will finish after the change", [module], ["criterion"]);
            await graph.RunTicketAsync(crossing.Id);
            var worker = new GraphResponsibility("review-scope", GraphExecutionRole.ScopeLead, [module]);
            graph.DelegateResponsibility("create-scope", graph.ReadOrganizationSnapshot().Version, "Set the prior scope", worker);
            var plan = new GraphReorganizationPlan(GraphReorganizationKind.Rescope, [worker.Id],
                [worker with { ModuleIds = [parent] }], [], new("minutes", 4, 1, 0, 0, "The monitored scope requires a new boundary."));
            await graph.SaveOptionsAsync(graph.ReadOptions() with { Reorganization = new() { RequireReview = true } });
            try
            {
                Apply(plan);
                throw new Exception("The policy accepted a change without a review.");
            }
            catch (InvalidOperationException e) when (e.Message.Contains("review plan", StringComparison.Ordinal)) { }
            Apply(plan with { Review = new(GraphReviewMetric.TokensPerTicket, GraphReviewTarget.DecreaseBy, 500, 2, 1) });
            var pending = graph.ReadOrganizationReviews().Single();
            changeId = pending.ChangeId;
            Check(pending.Result is null && pending.Baseline.Value == 1000 && pending.Baseline.Tickets.Length == 1,
                "baseline comes from completed scoped work, with the configured sample size");
            Complete(crossing.Id);
            await Finish("unrelated", outside);
            await Finish("after first", module);
            Check(graph.ReadOrganizationReviews(changeId).Single().Result is null,
                "unrelated and crossing completions do not move the review point");
        }

        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("review", project);
            await Finish("after second", module);
            var result = graph.ReadOrganizationReviews(changeId).Single().Result;
            Check(result is { Status: "TargetMet", ObservedChange: -800, Observed.Value: 200 },
                "persisted review settles from both post-change runs after restart");
            var plan = new GraphReorganizationPlan(GraphReorganizationKind.Spawn, [],
                [new("second-scope", GraphExecutionRole.ScopeLead, [module])], [], new("minutes", 4, 1, 0, 0, "Add a lead for a narrower scope."))
            { Review = new(GraphReviewMetric.TokensPerTicket, GraphReviewTarget.AtMost, 100, 1) };
            Apply(plan);
            await Finish("missing usage", module);
            var latest = graph.ReadOrganizationReviews().First();
            Check(latest.Result is { Status: "MissingMeasurement", Observed.RunsWithoutTokenUsage: 1 },
                "missing tokens do not count as zero or meet a target");
            await graph.SetAutonomyAsync(true);
            graph.SubmitProjectInput("Summarize the measured organization change.");
            var nextLead = await actualLeadPrompt.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(nextLead.Contains("Latest organization review", StringComparison.Ordinal) &&
                nextLead.Contains(latest.ChangeId, StringComparison.Ordinal) &&
                nextLead.Contains("MissingMeasurement", StringComparison.Ordinal), "latest result reaches the next actual lead prompt");
            await graph.SetAutonomyAsync(false);
            Check(graph.ReadSnapshot().Entries.Count(entry => entry.Kind == "organization-review-result") == 2,
                "one receipt per review despite repeated capture");
        }
        Console.WriteLine("PASS measured reorganization baseline, scoped review point, restart, missing usage and next Lead feedback");

        void Apply(GraphReorganizationPlan plan) =>
            graph.Reorganize(graph.ReadOrganizationSnapshot().Version, plan, "Review actual completed work");
        async Task Finish(string title, string moduleId)
        {
            var ticket = graph.CreateTicket(title, "Fixture work", [moduleId], ["criterion"]);
            await graph.RunTicketAsync(ticket.Id);
            Complete(ticket.Id);
        }
        void Complete(string ticketId)
        {
            graph.AddEntry(ticketId, null, "evidence", "criterion", evidence);
            graph.AcceptTicket(ticketId, evidence);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> execute) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) =>
            execute(request);
    }
}
