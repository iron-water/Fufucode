using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class GatePolicyTests
{
    internal static async Task RunAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "live-gates")).FullName;
        var data = Path.Combine(root, "live-gates-data");
        GraphProjectService graph = null!;
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (graph = new GraphProjectService(data, new Callback(async request =>
        {
            if (request.Identity!.OwnsPurposeWork)
            {
                try
                {
                    var tools = new GraphToolHandler(graph, project, request.Identity);
                    var args = JsonSerializer.Serialize(new
                    {
                        expectedVersion = graph.ReadGates().Version,
                        reason = "Only human input should wake project coordination",
                        policy = new { projectWakeEvents = "HumanInput", projectWakeThreshold = 2 }
                    });
                    var result = await tools.ExecuteAsync(new("live-gates", "graph_configure_gates", args));
                    Check(result.Success, result.Content);
                    configured.TrySetResult();
                }
                catch (Exception e) { configured.TrySetException(e); throw; }
            }
            return new("completed", "Settled");
        })))
        {
            graph.SetProject("live-gates", project);
            graph.SetPurpose("Validate live gate changes");
            await graph.SaveOptionsAsync(graph.ReadOptions() with { AllowLeadGateChanges = true });
            await graph.SetAutonomyAsync(true);
            await configured.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await WaitForCompletedRuns(graph, 1);

            void Patch(object policy) => graph.ConfigureGates(graph.ReadGates().Version,
                JsonSerializer.SerializeToElement(policy), "Change operator gate requirements");
            var version = graph.ReadGates().Version;
            Patch(new { wakeByResponsibility = new Dictionary<string, object> { ["project-lead"] = new { limit = 0, windowMinutes = 15 } } });
            Reject(() => graph.ConfigureGates(version, JsonSerializer.SerializeToElement(new { wakeLimit = 5 }), "Stale update"), "version conflict");
            graph.RecordSessionMessage(null, null, "fixture", "first", "user", "First input");
            var first = graph.ReconcileLeadCycle(project);
            Check(first.State == "wake-threshold", first.State);
            graph.RecordSessionMessage(null, null, "fixture", "second", "user", "Second input");
            Check(graph.ReconcileLeadCycle(project).State == "wake-budget-exhausted", "per-responsibility budget blocks a qualifying wake");
            Patch(new { wakeByResponsibility = new Dictionary<string, object> { ["project-lead"] = new { limit = 1, windowMinutes = 15 } } });
            await WaitForCompletedRuns(graph, 2);
            Check(graph.ReadGates().CoordinationRunsUsed == 1, "one planned coordination run used the available wake");
            graph.RecordSessionMessage(null, null, "fixture", "third", "user", "Third input");
            graph.RecordSessionMessage(null, null, "fixture", "fourth", "user", "Fourth input");
            Check(graph.ReconcileLeadCycle(project).State == "wake-budget-exhausted", "consumed rolling allowance blocks the next batch");

            await graph.SetAutonomyAsync(false);
            var ticket = graph.CreateTicket("Review", "Test acceptance requirements", [], ["criterion"]);
            await graph.RunTicketAsync(ticket.Id);
            const string reference = "https://example.com/evidence";
            graph.AddEntry(ticket.Id, null, "evidence", "criterion", reference);
            Patch(new { verification = "HostVerified" });
            Reject(() => graph.AcceptTicket(ticket.Id, reference), "host-verified");
            Patch(new { verification = "Evidence" });
            graph.AcceptTicket(ticket.Id, reference);
            Check(graph.ReadSnapshot().Tickets.Single(t => t.Id == ticket.Id).Status == "Done", "changing verification applies to existing work");
        }

        using (graph = new GraphProjectService(data, new Callback(_ => throw new InvalidOperationException("Unexpected replay"))))
        {
            graph.SetProject("live-gates", project);
            var gates = graph.ReadGates();
            Check(gates.Policy.ProjectWakeEvents == GraphWakeEvent.HumanInput && gates.Policy.ProjectWakeThreshold == 2 &&
                gates.Policy.WakeByResponsibility["project-lead"].WindowMinutes == 15, "Lead and operator policies survive restart");
        }
        Console.WriteLine("PASS live Lead gate change, CAS, wake signals and rolling budget, and configurable verification");
    }

    private static void Reject(Action action, string error)
    {
        try { action(); }
        catch (InvalidOperationException exception) when (exception.Message.Contains(error, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException("Expected rejection: " + error);
    }

    private static async Task WaitForCompletedRuns(GraphProjectService graph, int count)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe()
        {
            if (graph.ReadSnapshot().Runs.Count(r => r.Status == "Completed") >= count) completed.TrySetResult();
        }
        graph.Changed += Observe;
        try { Observe(); await completed.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { graph.Changed -= Observe; }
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
