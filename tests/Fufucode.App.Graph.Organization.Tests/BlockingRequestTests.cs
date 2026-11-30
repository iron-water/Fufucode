using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class BlockingRequestTests
{
    public static async Task RunAsync(string root)
    {
        foreach (var scenario in new[] { "resume", "decline", "candidate", "unknown" })
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "request-" + scenario)).FullName;
            var data = Path.Combine(root, "request-data-" + scenario);
            string ticketId;
            var recipient = scenario == "resume" ? "local-lead" : "project-lead";
            var answerRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            GraphProjectService graph = null!;
            const string answer = "Use the persisted fixture boundary.";
            var worker = new Callback(async request =>
            {
                var identity = request.Identity!;
                var tools = new GraphToolHandler(graph, request.ProjectPath, identity);
                Task<PureToolResult> Call(string name, object payload) =>
                    tools.ExecuteAsync(new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(payload)));
                if (identity.RequestBatch is { } pending)
                {
                    try
                    {
                        Check(!identity.CanWrite && pending.Length == 1, "answer uses a single read-only batch");
                        Check(!request.Prompt.Contains("Focused project context", StringComparison.Ordinal), "answer omits planning context");
                        Check(!(await Call("graph_create_ticket", new { title = "side work", goal = "unrelated",
                            moduleIds = Array.Empty<string>(), acceptance = new[] { "unrelated" } })).Success,
                            "answer turn cannot delegate or create work");
                        Check(!(await Call("graph_resolve_request", new { messageId = "another", status = "Resolved", reason = answer })).Success,
                            "answer turn cannot close another request");
                        Check((await Call("graph_resolve_request", new { messageId = pending.Single(),
                            status = scenario == "decline" ? "Declined" : "Resolved", reason = answer })).Success, "direct answer succeeds");
                        answerRun.TrySetResult();
                    }
                    catch (Exception error) { answerRun.TrySetException(error); throw; }
                    return new("completed", "answer recorded");
                }
                if (request.Prompt.Contains(answer, StringComparison.Ordinal))
                {
                    resumed.TrySetResult();
                    return new("completed", "new run on the same ticket");
                }
                var draft = new GraphMessageDraft(recipient, false, "question", "What is the fixture boundary?",
                    identity.TicketId, null, graph.ReadSnapshot().Revision)
                    { Communication = GraphCommunicationKind.Request, BlocksTicketId = identity.TicketId };
                var sent = graph.SendOrganizationMessage("blocking", draft, identity).Messages.Single();
                Check(graph.SendOrganizationMessage("blocking", draft, identity).Messages.Single().Id == sent.Id, "same command is idempotent");
                Check(!(await Call("graph_send", new { recipientId = recipient, humanRecipient = false, kind = "question", text = "duplicate",
                    ticketId = identity.TicketId, blocksTicketId = identity.TicketId, communication = "Request", revision = graph.ReadSnapshot().Revision })).Success,
                    "a different command cannot create a second blocking question in the same run");
                return scenario switch
                {
                    "candidate" => new("completed", "modified candidate retained") { DeliveryStatus = "CandidateReady", CandidateManifestPath = "fixture-manifest" },
                    "unknown" => new("unknown", "", "lost terminal certainty"),
                    _ => new("completed", "safe checkpoint") { DeliveryStatus = "EmptyCandidate", CleanRequestCheckpoint = true }
                };
            });
            using (graph = new GraphProjectService(data, worker))
            {
                graph.SetProject(scenario, project);
                graph.SetPurpose("Verify the blocking request lifecycle");
                var module = graph.UpsertModule(null, null, "Fixture", "Fixture scope", []);
                if (recipient == "local-lead")
                    graph.DelegateResponsibility("scope-responder", graph.ReadOrganizationSnapshot().Version, "local question owner",
                        new(recipient, GraphExecutionRole.ScopeLead, [module.Id]));
                var ticket = graph.CreateTicket("Work", "Do the test", [module.Id], ["Check"]);
                ticketId = ticket.Id;
                await graph.RunTicketAsync(ticketId);
                var settled = graph.ReadSnapshot().Tickets.Single(t => t.Id == ticketId).Status;
                var message = graph.ReadOrganizationSnapshot().Messages.Single();
                var expected = scenario switch { "candidate" => "ReplanRequired", "unknown" => "NeedsReconciliation", _ => "WaitingDependency" };
                Check(settled == expected, scenario + " settles as " + expected);
                Check(message.IsOpenRequest == (expected == "WaitingDependency"), "only safe checkpoints remain open");
                if (scenario == "candidate")
                    Check(graph.ReadSnapshot().Entries.Any(e => e.Kind == "run-result" && e.Text.Contains("fixture-manifest", StringComparison.Ordinal)),
                        "an unsafe checkpoint retains the candidate reference");
            }
            if (scenario is "candidate" or "unknown") continue;

            using (graph = new GraphProjectService(data, worker))
            {
                graph.SetProject(scenario, project);
                Check(graph.ReadSnapshot().Tickets.Single(t => t.Id == ticketId).Status == "WaitingDependency", "wait survives reopening");
                try { await graph.RunTicketAsync(ticketId); throw new Exception("Manual execution bypassed the request."); }
                catch (InvalidOperationException) { }
                await graph.SetAutonomyAsync(true);
                await answerRun.Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (scenario == "resume") await resumed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var expected = scenario == "resume" ? "Review" : "ReplanRequired";
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (graph.ReadSnapshot().Tickets.Single(t => t.Id == ticketId).Status != expected)
                    await Task.Delay(50, deadline.Token);
                while (!graph.ReadSnapshot().Tickets.Any(t => t.Title == "Answer blocking requests" && t.Status == "Done"))
                    await Task.Delay(50, deadline.Token);
                var snapshot = graph.ReadSnapshot();
                Check(snapshot.Runs.Count(r => r.TicketId == ticketId) == (scenario == "resume" ? 2 : 1), "same ticket runs exactly as authorized");
                Check(snapshot.Entries.Count(e => e.Kind == "request-answer-batch") == 1, "one durable wake per question");
                await graph.SetAutonomyAsync(false);
            }
        }
        Console.WriteLine("PASS blocking request restart, scoped answer, decline, idempotency, retained changes, and unknown effects");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> execute) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) => execute(request);
    }
}
