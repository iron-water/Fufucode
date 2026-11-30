using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class ReorganizationTests
{
    internal static async Task RunAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "handoff-project")).FullName;
        var data = Path.Combine(root, "handoff-data");
        GraphProjectService graph = null!;
        var received = new List<string>();
        using (graph = new GraphProjectService(data, new Callback(async request =>
        {
            var identity = request.Identity!;
            var handoff = graph.ReadOrganizationSnapshot().Handoffs.Single(h => h.ResponsibilityId == identity.ResponsibilityId &&
                h.AcceptedRunId is null);
            Check(request.HandoffRequired && request.Prompt.Contains(handoff.Id, StringComparison.Ordinal), "handoff reaches the actual dispatch");
            var tools = new GraphToolHandler(graph, project, identity);
            Task<PureToolResult> Call(string name, object args) =>
                tools.ExecuteAsync(new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args)));
            Check(!(await Call("graph_add_entry", new { ticketId = identity.TicketId, kind = "note", text = "before receiving handoff" })).Success,
                "a pending handoff blocks effects");
            Check(!(await Call("graph_ack_handoff", new { handoffId = handoff.Id, commitments = Array.Empty<string>() })).Success,
                "an incomplete handoff acknowledgement is rejected");
            var accepted = await Call("graph_ack_handoff", new { handoffId = handoff.Id, commitments = handoff.Commitments });
            Check(accepted.Success, accepted.Content);
            Check((await Call("graph_add_entry", new { ticketId = identity.TicketId, kind = "note", text = "after receiving handoff" })).Success,
                "the same run can work after it acknowledges the whole package");
            received.Add(identity.ResponsibilityId);
            return new("completed", "Fixture finished");
        })))
        {
            graph.SetProject("handoff", project);
            graph.SetPurpose("Transfer ongoing work between responsibilities");
            var module = graph.UpsertModule(null, null, "Main", "Fixture scope", []).Id;
            var child = graph.UpsertModule(null, module, "Child", "Fixture narrower scope", []).Id;
            var a = graph.CreateTicket("A", "First work item", [child], ["criterion"]);
            var b = graph.CreateTicket("B", "Second work item", [child], ["criterion"]);
            var one = new GraphResponsibility("one", GraphExecutionRole.Executor, [child], a.Id);
            var two = new GraphResponsibility("two", GraphExecutionRole.Executor, [child], b.Id);
            graph.DelegateResponsibility("one", graph.ReadOrganizationSnapshot().Version, "Initial assignment", one);
            graph.DelegateResponsibility("two", graph.ReadOrganizationSnapshot().Version, "Initial assignment", two);
            graph.SetWorkDependency("ordered", b.Id, a.Id, false, "B consumes A");
            var request = graph.SendOrganizationMessage("open", new("two", false, "question", "Keep this open",
                b.Id, null, graph.ReadSnapshot().Revision) { Communication = GraphCommunicationKind.Request }).Messages.Single();
            await graph.SaveOptionsAsync(graph.ReadOptions() with
            {
                Model = "fixture/default",
                Adaptation = new() { AllowedRebindModels = ["fixture/alternate"] },
                Reorganization = new() { TopologyChangesPerWindow = 2, TopologyWindowMinutes = 30 }
            });

            var estimate = new GraphReorganizationEstimate("minutes", 7, 1, 1, 1, "A model rebind cannot carry B's ownership and request.");
            var combined = new GraphResponsibility("combined", GraphExecutionRole.Executor, [child], a.Id)
                { AdditionalTicketIds = [b.Id] };
            var merge = new GraphReorganizationPlan(GraphReorganizationKind.Merge, ["one", "two"], [combined],
                [new(request.Id, RecipientId: "combined")], estimate);
            GraphOrganizationSnapshot Apply(GraphReorganizationPlan plan) =>
                graph.Reorganize(graph.ReadOrganizationSnapshot().Version, plan, "Validate migration at a safe point");
            Reject(() => Apply(merge with { Requests = [] }), "preserve the open request");
            Reject(() => Apply(merge with { Estimate = estimate with { ExpectedBenefit = 2 } }), "cost threshold");
            Reject(() => Apply(merge with { Estimate = estimate with { ModelCapacityConcern = true } }), "alternate model");
            var merged = Apply(merge);
            Check(merged.Responsibilities.Single(member => member.Id == "combined").OwnedTickets.SequenceEqual([a.Id, b.Id]),
                "merge retains the original ticket IDs");
            Check(merged.Messages.Single().Id == request.Id && merged.Messages.Single().AssignedRecipientId == "combined" &&
                merged.Messages.Single().Content.RecipientId == request.Content.RecipientId, "open request moves without rewriting its original address");
            Check(merged.Dependencies.Contains(new(b.Id, a.Id)), "merge preserves dependencies");

            await graph.RunTicketAsync(a.Id);
            Check(received.SequenceEqual(["combined"]), "the merged Executor ran and confirmed the commitments");
            var proof = Path.Combine(project, "evidence.txt");
            File.WriteAllText(proof, "passing evidence");
            graph.AddEntry(a.Id, null, "evidence", "criterion", proof);
            var split = new GraphReorganizationPlan(GraphReorganizationKind.Split, ["combined"],
                [one with { Id = "left" }, two with { Id = "right" }], [new(request.Id, RecipientId: "right")], estimate);
            var divided = Apply(split);
            Check(divided.Handoffs.Single(h => h.ResponsibilityId == "left").Commitments.Any(item => item == $"ticket:{a.Id}:Review"),
                "split carries a still-reviewing result");
            Check(divided.Handoffs.Single(h => h.ResponsibilityId == "right").Commitments.Contains("request:" + request.Id), "split carries the open request");
            graph.AcceptTicket(a.Id, proof);
            await graph.RunTicketAsync(b.Id);
            Check(received.SequenceEqual(["combined", "right"]), "the new executor actually takes B after the preserved prerequisite is done");
            var rescope = new GraphReorganizationPlan(GraphReorganizationKind.Rescope, ["right"],
                [two with { Id = "right", ModuleIds = [module] }], [], estimate);
            var rescoped = Apply(rescope);
            Check(rescoped.Responsibilities.Single(member => member.Id == "right").ModuleIds.SequenceEqual([module]), "rescope updates a stable responsibility");
            var c = graph.CreateTicket("C", "Check promotion", [child], ["criterion"]);
            var d = graph.CreateTicket("D", "Check demotion", [child], ["criterion"]);
            var promoted = new GraphResponsibility("stable", GraphExecutionRole.ScopeLead, [module], c.Id);
            graph.DelegateResponsibility("stable", graph.ReadOrganizationSnapshot().Version, "Initial assignment",
                promoted with { Role = GraphExecutionRole.Executor });
            Apply(new(GraphReorganizationKind.Promote, ["stable"], [promoted], [], estimate));
            await graph.RunTicketAsync(c.Id);
            var demoted = promoted with { Role = GraphExecutionRole.Executor, AdditionalTicketIds = [d.Id] };
            Apply(new(GraphReorganizationKind.Demote, ["stable"], [demoted], [], estimate));
            await graph.RunTicketAsync(d.Id);
            Check(graph.ReadOrganizationSnapshot().Responsibilities.Single(member => member.Id == "stable").Role == GraphExecutionRole.Executor &&
                received.SequenceEqual(["combined", "right", "stable", "stable"]), "promotion and demotion use the same runtime identity and preserve work");
            Reject(() => Apply(new(GraphReorganizationKind.Spawn, [],
                [new("extra", GraphExecutionRole.ScopeLead, [module])], [], estimate)), "topology change budget");
            Check(graph.ReadSnapshot().Entries.Count(entry => entry.Kind == "handoff-accepted") == 4, "host records the actual acknowledgements");
        }

        using (graph = new GraphProjectService(data, new Callback(_ => throw new InvalidOperationException("Unexpected dispatch on reload"))))
        {
            graph.SetProject("handoff", project);
            Check(graph.ReadOrganizationSnapshot().Handoffs.Count(h => h.AcceptedRunId is not null) == 4, "accepted handoffs survive restart");
        }
        Console.WriteLine("PASS atomic Merge, Split, Rescope, refusal, request and verification preservation, and restart");
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException("Expected rejection: " + message);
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
