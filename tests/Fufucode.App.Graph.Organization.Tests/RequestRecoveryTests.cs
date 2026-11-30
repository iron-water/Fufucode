using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class RequestRecoveryTests
{
    internal static async Task RunAsync(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "a2a-recovery")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(dir, "project")).FullName;
        var data = Path.Combine(dir, "data");
        var attempts = new List<(string Owner, string[] Batch)>();
        var answered = new HashSet<string>(StringComparer.Ordinal);
        GraphProjectService graph = null!;
        var executor = new Callback(async request =>
        {
            var identity = request.Identity!;
            if (identity.RequestBatch is { } batch)
            {
                attempts.Add((identity.ResponsibilityId, batch));
                if (attempts.Count == 2) return new("failed", "", "Fixture answer did not settle the request");
                var target = batch.First();
                var response = await new GraphToolHandler(graph, project, identity).ExecuteAsync(new PureToolCall(
                    "resolved:" + target, "graph_resolve_request", JsonSerializer.Serialize(new
                    { messageId = target, status = "Resolved", reason = "The fixture uses a temporary key." })));
                Check(response.Success && answered.Add(target), "one successful resolution per request");
                return new("completed", "Fixture reply recorded");
            }
            if (request.Prompt.Contains("The fixture uses a temporary key.", StringComparison.Ordinal))
                return new("completed", "The original Executor resumed");
            var draft = new GraphMessageDraft("", false, "question", "Which fixture key can this work use?",
                identity.TicketId, null, graph.ReadSnapshot().Revision)
            {
                Address = new(ModuleId: identity.ModuleIds.Single(), Role: GraphExecutionRole.ScopeLead),
                Communication = GraphCommunicationKind.Request, BlocksTicketId = identity.TicketId
            };
            graph.SendOrganizationMessage("ask:" + identity.TicketId, draft, identity);
            return new("completed", "At safe checkpoint") { DeliveryStatus = "EmptyCandidate", CleanRequestCheckpoint = true };
        });
        string[] work = [];
        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("request-recovery", project);
            graph.SetPurpose("Resolve the two blockers without restarting settled work");
            var module = graph.UpsertModule(null, null, "Fixtures", "Scoped fixtures", []);
            graph.DelegateResponsibility("scope-lead", graph.ReadGates().Version, "Delegate local answers", new("scope", GraphExecutionRole.ScopeLead, [module.Id]));
            var gates = graph.ReadOptions().Gates;
            await graph.SaveOptionsAsync(graph.ReadOptions() with
            {
                Gates = gates with { ProjectWakeEvents = GraphWakeEvent.None, ScopeWakeEvents = GraphWakeEvent.None,
                    Requests = new() { OnExhaustion = GraphRequestExhaustion.Escalate, RetryLimit = 1,
                        BatchWindowMilliseconds = 100, RetryDelayMilliseconds = 120 } }
            });
            work = new[] { "A", "B" }.Select(title => graph.CreateTicket(title, "Wait for fixture fact", [module.Id], ["Fixture rule"]).Id).ToArray();
            foreach (var ticket in work) await graph.RunTicketAsync(ticket);
            Check(graph.ReadOrganizationSnapshot().Messages.Count(message => message.IsOpenRequest) == 2, "two open checkpoints persist before autoplay");
        }

        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("request-recovery", project);
            await graph.SetAutonomyAsync(true);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (graph.ReadSnapshot().Tickets.Count(ticket => work.Contains(ticket.Id) && ticket.Status == "Review") != 2)
                await Task.Delay(25, limit.Token);
            var state = graph.ReadOrganizationSnapshot();
            var recovered = state.Messages.Single(message => message.AssignedRecipientId == "project-lead");
            Check(attempts.Count == 3 && attempts[0].Owner == "scope" && attempts[0].Batch.Length == 2 &&
                attempts[1].Owner == "scope" && attempts[1].Batch.SequenceEqual([recovered.Id]) &&
                attempts[2].Owner == "project-lead" && attempts[2].Batch.SequenceEqual([recovered.Id]),
                "the retry and escalation carry only the unfinished member of the persisted batch");
            Check(recovered.RequestStatus == GraphRequestStatus.Resolved && recovered.Content.Address?.Role == GraphExecutionRole.ScopeLead &&
                graph.ReadSnapshot().Entries.Count(entry => entry.Kind == "request-answer-recovery" && entry.Reference == recovered.Id) == 1,
                "escalation preserves the semantic address and records the one recovery decision");
            var metrics = await new GraphToolHandler(graph).ExecuteAsync(new("measure-recovery", "graph_metrics", "{}"));
            Check(metrics.Success, metrics.Content);
            using var payload = JsonDocument.Parse(metrics.Content);
            var phase = payload.RootElement.GetProperty("communication").GetProperty("phases").EnumerateArray()
                .Single(item => item.GetProperty("requestId").GetString() == recovered.Id);
            Check(phase.GetProperty("attempts").GetInt32() == 3 &&
                phase.GetProperty("answerElapsedMilliseconds").GetInt64() - phase.GetProperty("answerActiveMilliseconds").GetInt64() >= 100 &&
                phase.GetProperty("queueMilliseconds").GetInt64() >= 0 && phase.GetProperty("resumeMilliseconds").GetInt64() >= 0,
                "metrics separate queue, active answering, retry delay and resumption");
            await graph.SetAutonomyAsync(false);
        }
        await VerifyExhaustedRequestAsync(dir);
        Console.WriteLine("PASS partial batch recovery, failed read-only retry, scoped escalation, restart, replan and measured resumption");
    }

    private static async Task VerifyExhaustedRequestAsync(string dir)
    {
        var project = Directory.CreateDirectory(Path.Combine(dir, "replan-project")).FullName;
        GraphProjectService graph = null!;
        var executor = new Callback(request =>
        {
            var identity = request.Identity!;
            if (identity.RequestBatch is not null)
                return Task.FromResult(new GraphRunResult("completed", "The answer turn stopped without producing an answer."));
            graph.SendOrganizationMessage("replan-question",
                new("project-lead", false, "question", "Which boundary applies?", identity.TicketId, null, graph.ReadSnapshot().Revision)
                {
                    Communication = GraphCommunicationKind.Request,
                    BlocksTicketId = identity.TicketId
                }, identity);
            return Task.FromResult(new GraphRunResult("completed", "At safe checkpoint")
            { DeliveryStatus = "EmptyCandidate", CleanRequestCheckpoint = true });
        });
        using (graph = new GraphProjectService(Path.Combine(dir, "replan-data"), executor))
        {
            graph.SetProject("request-replan", project);
            graph.SetPurpose("Replan when the configured answer allowance is exhausted");
            var options = graph.ReadOptions();
            await graph.SaveOptionsAsync(options with
            {
                Gates = options.Gates with { ProjectWakeEvents = GraphWakeEvent.None,
                    Requests = new() { OnExhaustion = GraphRequestExhaustion.Replan } }
            });
            var work = graph.CreateTicket("Blocked work", "Wait for a scoped decision", [], ["Check"]);
            await graph.RunTicketAsync(work.Id);
            await graph.SetAutonomyAsync(true);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (graph.ReadSnapshot().Tickets.Single(ticket => ticket.Id == work.Id).Status != "ReplanRequired")
                await Task.Delay(25, limit.Token);
            var snapshot = graph.ReadSnapshot();
            Check(snapshot.Runs.Count == 2 && snapshot.Entries.Any(entry => entry.Kind == "request-answer-recovery" && entry.TicketId == work.Id) &&
                snapshot.Organization!.Messages.Single().RequestStatus == GraphRequestStatus.Cancelled,
                "exhaustion replans the work and cannot authorize a blind continuation");
            await graph.SetAutonomyAsync(false);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> execute) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) => execute(request);
    }
}
