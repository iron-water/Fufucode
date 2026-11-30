using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class AdaptationTests
{
    internal static async Task RunAsync(string root)
    {
        await CheckResponsibilitySettings(root);
        await CheckSupervisionThreshold(root);
        Console.WriteLine("PASS operator limits, scoped Lead adjustments, model dispatch, revocation and supervision threshold");
    }

    private static async Task CheckResponsibilitySettings(string root)
    {
        const string chosenModel = "fixture/approved";
        const string baselineModel = "fixture/default";
        var project = Directory.CreateDirectory(Path.Combine(root, "adaptation-project")).FullName;
        var data = Path.Combine(root, "adaptation-data");
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GraphProjectService graph = null!;
        string moduleId = "", workerId = "";
        var executor = new Callback(async request =>
        {
            try
            {
                var identity = request.Identity!;
                var tools = new GraphToolHandler(graph, project, identity);
                Task<PureToolResult> Call(string name, object data) =>
                    tools.ExecuteAsync(new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(data)));
                long Version() => graph.ReadOrganizationSnapshot().Version;
                async Task Rebind(string model, long expectedVersion, bool permitted) =>
                    Check((await Call("graph_rebind_model", new
                    {
                        responsibilityId = workerId, model, expectedVersion, reason = "Scoped model choice"
                    })).Success == permitted, "model selection authority");

                if (identity.OwnsPurposeWork)
                {
                    var delegated = await Call("graph_delegate_work", new
                    {
                        title = "Fixture worker", goal = "Ask the lead about the fixture", moduleIds = new[] { moduleId },
                        acceptance = new[] { "fixture criterion" }, dependsOnTicketIds = Array.Empty<string>(),
                        expectedVersion = Version(), reason = "Fixture"
                    });
                    Check(delegated.Success, delegated.Content);
                    using var result = JsonDocument.Parse(delegated.Content);
                    workerId = result.RootElement.GetProperty("responsibilityId").GetString()!;
                    var version = Version();
                    await Rebind("fixture/disallowed", version, false);
                    await Rebind(chosenModel, version - 1, false);
                    await Rebind(chosenModel, version, true);
                    Check(request.Options.Model == baselineModel, "an already started run retains its model");
                    Task<PureToolResult> Tune(int batch) => Call("graph_tune_communication", new
                    {
                        responsibilityId = identity.ResponsibilityId, answerBatchSize = batch, answerIterations = 3,
                        expectedVersion = Version(), reason = "One question in this test"
                    });
                    Check(!(await Tune(3)).Success && (await Tune(1)).Success, "answer settings respect the operator ceiling");
                    return new("completed", "Lead changed two independent settings.");
                }
                if (identity.RequestBatch is { } batch)
                {
                    Check(request.ResponsibilitySettings is { AnswerBatchSize: 1, AnswerIterations: 3 }, "next answer uses the tuned budget");
                    Check(request.Options.Model == baselineModel, "unrelated responsibility keeps its project model");
                    var answer = await Call("graph_resolve_request", new { messageId = batch.Single(), status = "Resolved", reason = "fixture answer" });
                    Check(answer.Success, answer.Content);
                    return new("completed", "answered");
                }

                Check(request.Options.Model == chosenModel && request.ResponsibilitySettings?.Model == chosenModel,
                    "the run actually receives the approved model rather than the project default");
                await Rebind(chosenModel, Version(), false);
                if (request.Prompt.Contains("fixture answer", StringComparison.Ordinal))
                {
                    resumed.TrySetResult();
                    return new("completed", "resumed on its bound model");
                }
                var draft = new GraphMessageDraft("project-lead", false, "question", "fixture question",
                    identity.TicketId, null, graph.ReadSnapshot().Revision)
                    { Communication = GraphCommunicationKind.Request, BlocksTicketId = identity.TicketId };
                try
                {
                    graph.SendOrganizationMessage("oversize", draft with { Text = new string('x', 49) }, identity);
                    throw new InvalidOperationException("Message exceeded the project cap.");
                }
                catch (ArgumentException) { }
                graph.SendOrganizationMessage("question", draft, identity);
                return new("completed", "clean checkpoint") { CleanRequestCheckpoint = true, DeliveryStatus = "EmptyCandidate" };
            }
            catch (Exception error) { resumed.TrySetException(error); throw; }
        });

        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("adaptation", project);
            graph.SetPurpose("Exercise scoped adaptation");
            moduleId = graph.UpsertModule(null, null, "Fixture", "Fixture", []).Id;
            var policy = new GraphAdaptationPolicy
            {
                AnswerBatchSize = 2, AnswerIterations = 5, MessageCharacters = 48,
                BlockingRequestsPerTicket = 1, AllowedRebindModels = [chosenModel]
            };
            await graph.SaveOptionsAsync(graph.ReadOptions() with { Model = baselineModel, Adaptation = policy });
            await graph.SetAutonomyAsync(true);
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var snapshot = graph.ReadSnapshot();
            Check(snapshot.Entries.Count(e => e.Kind == "actuator-change") == 2, "only approved changes are audited");
            Check(graph.ReadOrganizationSnapshot().Settings.Single(item => item.ResponsibilityId == workerId).Model == chosenModel,
                "binding is in durable organization state");
        }

        using (graph = new GraphProjectService(data, executor))
        {
            graph.SetProject("adaptation", project);
            var previous = graph.ReadOptions();
            Check(graph.ReadOrganizationSnapshot().Settings.Length == 2, "settings survive reopening");
            await graph.SaveOptionsAsync(previous with { Adaptation = previous.Adaptation with { AllowedRebindModels = [] } });
            await graph.SaveOptionsAsync(previous);
            Check(graph.ReadOrganizationSnapshot().Settings.All(item => item.Model is null),
                "reapproving a model does not revive a revoked binding");
        }
    }

    private static async Task CheckSupervisionThreshold(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "adaptation-supervision")).FullName;
        using var graph = new GraphProjectService(Path.Combine(root, "adaptation-supervision-data"),
            new Callback(_ => Task.FromResult(new GraphRunResult("failed", "", "same error"))));
        graph.SetProject("supervision-adaptation", project);
        graph.SetPurpose("Check the operator's repeat limit");
        var options = graph.ReadOptions();
        await graph.SaveOptionsAsync(options with
        {
            Supervision = GraphSupervisionLevel.Strict,
            Adaptation = options.Adaptation with { StrictPauseAfter = 5, StandardPauseAfter = 7 }
        });
        var ticket = graph.CreateTicket("Repeated failure", "Check configured supervision", [], ["fixture"]);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await graph.RunTicketAsync(ticket.Id);
            var observations = graph.ReadSnapshot().Entries.Where(e => e.Kind == "supervision").ToArray();
            Check(observations.Any(e => e.Text.Contains("pause-and-replan", StringComparison.Ordinal)) == (attempt == 5),
                "repeated-failure threshold comes from policy");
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
