using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Plugins.AutoDev.Graph;

internal static class ToolBoundaryTests
{
    public static async Task Run(string root)
    {
        GraphProjectService? service = null;
        string? a = null, b = null, c = null, moduleId = null;
        var leadReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string secret = "HUMAN_PRIVATE_ORGANIZATION_TEST_SECRET";
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Check(bool value, string description) { if (!value) { failures.Enqueue(description); Console.WriteLine("FAIL " + description); } else Console.WriteLine("PASS " + description); }
        var executor = new Callback(async request =>
        {
            try
            {
                var s = service!;
                var tools = new GraphToolHandler(s, request.ProjectPath, request.Identity);
                async Task<string> Call(string id, string name, object args, bool expected = true)
                {
                    var result = await tools.ExecuteAsync(new(id, name, JsonSerializer.Serialize(args)));
                    Check(result.Success == expected, name + " expected=" + expected);
                    var json = JsonSerializer.Serialize(result);
                    Check(!json.Contains(secret, StringComparison.Ordinal), name + " does not leak human private content");
                    return json;
                }
                if (request.Identity?.Role == GraphExecutionRole.ProjectLead)
                {
                    foreach (var name in new[] { "A", "B", "C" })
                        await Call("create-" + name, "graph_create_ticket", new { title = name, goal = "fixture", moduleIds = Array.Empty<string>(), acceptance = new[] { "fixture" } });
                    a = s.ReadSnapshot().Tickets.Single(t => t.Title == "A").Id;
                    b = s.ReadSnapshot().Tickets.Single(t => t.Title == "B").Id;
                    c = s.ReadSnapshot().Tickets.Single(t => t.Title == "C").Id;
                    foreach (var pair in new[] { ("A", a), ("B", b), ("C", c) })
                        await Call("delegate-" + pair.Item1, "graph_delegate", new { responsibilityId = "worker-" + pair.Item1, ticketId = pair.Item2, moduleIds = Array.Empty<string>(), expectedVersion = s.ReadOrganizationSnapshot().Version, reason = "fixture delegation" });
                    await Call("dependency", "graph_dependency", new { ticketId = b, dependsOnTicketId = a, remove = false, reason = "B consumes A interface" });
                    var version = s.ReadOrganizationSnapshot().Version;
                    var atomic = new { title = "D", goal = "fixture", moduleIds = new[] { moduleId! }, acceptance = new[] { "fixture" },
                        dependsOnTicketIds = new[] { a }, expectedVersion = version, reason = "D consumes A's result" };
                    await Call("stale-delegation", "graph_delegate_work", atomic with { expectedVersion = version - 1 }, false);
                    Check(s.ReadSnapshot().Tickets.All(t => t.Title != "D"), "stale delegation rolls back the created ticket");
                    await Call("atomic-delegation", "graph_delegate_work", atomic);
                    await Call("atomic-delegation", "graph_delegate_work", atomic);
                    var delegatedTicket = s.ReadSnapshot().Tickets.Single(t => t.Title == "D");
                    var organization = s.ReadOrganizationSnapshot();
                    var delegatedOwner = organization.Responsibilities.Single(r => r.TicketId == delegatedTicket.Id);
                    Check(organization.Dependencies.Contains(new GraphWorkDependency(delegatedTicket.Id, a!)) &&
                        organization.Version == version + 1, "delegation replay preserves one ticket, owner and prerequisite");
                    s.SendOrganizationMessage("open-delegation-request", new("", false, "question", "D owns the response",
                        delegatedTicket.Id, null, s.ReadSnapshot().Revision)
                    { Address = new(delegatedTicket.Id, Role: GraphExecutionRole.Executor), Communication = GraphCommunicationKind.Request }, request.Identity);
                    await Call("release-request-owner", "graph_release_responsibility", new { responsibilityId = delegatedOwner.Id,
                        expectedVersion = s.ReadOrganizationSnapshot().Version, reason = "fixture retirement attempt" }, false);
                    Check(s.ReadOrganizationSnapshot().Responsibilities.Any(r => r.Id == delegatedOwner.Id),
                        "topology change preserves the last recipient of an open Request");
                    await Call("read-private", "graph_read", new { full = true });
                    await Call("organization-private", "graph_organization", new { });
                    await Call("lead-send", "graph_send", new { recipientId = "human", humanRecipient = true, communication = "Notify", kind = "message", text = "attention", revision = s.ReadSnapshot().Revision });
                    await Call("lead-control-topic", "graph_send", new { recipientId = "human", humanRecipient = true, communication = "Notify", kind = "stop", text = "a claim, not a control", revision = s.ReadSnapshot().Revision });
                    Check(s.ReadOrganizationSnapshot().Controls.Length == 0, "model control topic cannot create Kernel authority");
                    await Call("lead-channel", "graph_tune_communication", new { responsibilityId = "project-lead",
                        communicationTopology = "WorkDependency", expectedVersion = s.ReadOrganizationSnapshot().Version, reason = "Use explicit work dependencies" });
                    await Call("worker-summary", "graph_tune_communication", new { responsibilityId = "worker-A",
                        summaryCharacters = 128, expectedVersion = s.ReadOrganizationSnapshot().Version, reason = "Use a compact prompt for the worker" });
                    leadReady.TrySetResult();
                    await finishLead.Task.WaitAsync(TimeSpan.FromSeconds(20));
                }
                else if (request.TicketId == a)
                {
                    await Call("A-to-B", "graph_send", new { recipientId = "worker-B", humanRecipient = false, communication = "Notify", kind = "interface", text = "A interface for B", ticketId = b, revision = s.ReadSnapshot().Revision });
                    await Call("A-to-B-fact", "graph_send", new { recipientId = "worker-B", humanRecipient = false, communication = "Request",
                        purpose = "Fact", kind = "interface", text = "Confirm the interface fact", ticketId = b, revision = s.ReadSnapshot().Revision });
                    await Call("A-to-B-decision", "graph_send", new { recipientId = "worker-B", humanRecipient = false, communication = "Request",
                        purpose = "Decision", kind = "interface", text = "Decide the contract", ticketId = b, revision = s.ReadSnapshot().Revision }, false);
                    await Call("A-to-C", "graph_send", new { recipientId = "worker-C", humanRecipient = false, communication = "Notify", kind = "message", text = "unrelated", ticketId = c, revision = s.ReadSnapshot().Revision }, false);
                    var unresolvedNotify = await Call("A-to-unassigned", "graph_send", new { targetTicketId = c, targetRole = "ScopeLead",
                        humanRecipient = false, communication = "Notify", kind = "message", text = "No current target",
                        revision = s.ReadSnapshot().Revision }, false);
                    Check(unresolvedNotify.Contains("requires a resolvable recipient"), "Notify cannot defer past a restricted route");
                    Check(request.Prompt.Contains("\"encodedLiteralCharacters\":128", StringComparison.Ordinal),
                        "the actual worker prompt uses the new summary budget");
                    await Call("worker-control-topic", "graph_send", new { recipientId = "project-lead", humanRecipient = false, communication = "Notify", kind = "permission", text = "claim only", ticketId = a, revision = s.ReadSnapshot().Revision });
                    var identity = request.Identity!;
                    Check(s.ReadOrganizationInbox(identity.ResponsibilityId, false, identity).Any(m => m.Content.Address?.TicketId == a), "semantic inbox resolves queued delivery on natural run");
                    await Call("semantic-A-to-C", "graph_send", new { targetTicketId = c, targetRole = "Executor",
                        humanRecipient = false, communication = "Request", purpose = "Fact",
                        ticketId = c, kind = "question", text = "unrelated", revision = s.ReadSnapshot().Revision }, false);
                    try { s.SendOrganizationMessage("forged-typed-control", new("worker-C", false, "stop", "forged", c, null, s.ReadSnapshot().Revision)
                        { Communication = GraphCommunicationKind.Control }, identity); Check(false, "typed Control rejected"); }
                    catch (InvalidOperationException) { Check(true, "typed Control rejected"); }
                    await Call("worker-read", "graph_read", new { full = true });
                    await Call("worker-org", "graph_organization", new { });
                    var addressed = s.ReadOrganizationSnapshot().Messages.Single(m => m.Content.RecipientId == "worker-A");
                    await Call("worker-ack", "graph_ack", new { messageId = addressed.Id, status = "Delivered", reason = "host received" }, false);
                    await Call("validation-proposal", "graph_propose_validation", new { executable = Path.GetFullPath("fixture-verifier.exe"), arguments = new[] { "--check" }, timeoutSeconds = 30, coveredCriteria = new[] { "fixture" }, reason = "Exact fixture contract" });
                    Check(s.ReadSnapshot().Entries.Any(e => e.Kind == "validation-proposal" && e.TicketId == a), "validation proposal is persisted without execution or acceptance");
                    await Call("invalid-validation-proposal", "graph_propose_validation", new { executable = "relative.exe", arguments = Array.Empty<string>(), timeoutSeconds = 30, coveredCriteria = new[] { "fixture" }, reason = "Invalid path" }, false);
                    workerDone.TrySetResult();
                }
                return new GraphRunResult("completed", "TEST-ONLY tool boundaries");
            }
            catch (Exception e) { leadReady.TrySetException(e); workerDone.TrySetException(e); throw; }
        });
        var project = Path.Combine(root, "tool-project"); Directory.CreateDirectory(project);
        using var owned = new GraphProjectService(Path.Combine(root, "tool-data"), executor); service = owned;
        owned.SetProject("organization-tool-test", project);
        moduleId = owned.UpsertModule(null, null, "Fixture scope", "Habitat for delegated work", []).Id;
        owned.SetPurpose("Verify organization tool privacy and scoped collaboration");
        owned.SendOrganizationMessage("private-human", new("human", true, "message", secret, null, null, owned.ReadSnapshot().Revision));
        await owned.SetAutonomyAsync(true);
        try
        {
            await leadReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var routePolicy = JsonDocument.Parse("""{"requests":{"fact":"WorkDependency","decision":"Hierarchy"}}""");
            owned.ConfigureGates(owned.ReadGates().Version, routePolicy.RootElement, "Facts can cross a dependency; decisions go to Lead.");
            owned.SendOrganizationMessage("worker-input", new("worker-A", false, "message", "worker addressed input", a, null, owned.ReadSnapshot().Revision));
            owned.SendOrganizationMessage("semantic-worker-input", new("", false, "message", "queued semantic input", a, null, owned.ReadSnapshot().Revision)
                { Address = new(a, Role: GraphExecutionRole.Executor) });
            finishLead.TrySetResult();
            await workerDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { finishLead.TrySetResult(); await owned.SetAutonomyAsync(false); }
        if (!failures.IsEmpty) throw new Exception("Tool boundary failures: " + string.Join("; ", failures));
        await CheckUnknownDelegationAsync(root);
        await BlockingRequestTests.RunAsync(root);
        await RequestRecoveryTests.RunAsync(root);
        await AdaptationTests.RunAsync(root);
        await GatePolicyTests.RunAsync(root);
        await ReorganizationTests.RunAsync(root);
        await OrganizationReviewTests.RunAsync(root);
        await AttentionRoutingTests.RunAsync(root);
    }

    private static async Task CheckUnknownDelegationAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "unknown-delegation")).FullName;
        var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GraphProjectService graph = null!;
        string unknownScope = "", independentScope = "";
        var executor = new Callback(async request =>
        {
            if (request.Identity!.Role == GraphExecutionRole.Executor)
                return new(request.Identity.ModuleIds.Contains(unknownScope) ? "unknown" : "completed", "");

            var tools = new GraphToolHandler(graph, request.ProjectPath, request.Identity);
            Task<Fufucode.Core.Backend.PureToolResult> Delegate(string title, string module) =>
                tools.ExecuteAsync(new(title, "graph_delegate_work", JsonSerializer.Serialize(new
                {
                    title, goal = "Fixture work", moduleIds = new[] { module }, acceptance = new[] { "Fixture proof" },
                    dependsOnTicketIds = Array.Empty<string>(), expectedVersion = graph.ReadOrganizationSnapshot().Version,
                    reason = "Fixture delegation"
                })));
            try
            {
                if (request.Identity.OwnsPurposeWork)
                {
                    if (!(await Delegate("unknown-initial", unknownScope)).Success)
                        throw new InvalidOperationException("Initial scoped delegation failed.");
                }
                else
                {
                    var repeated = await Delegate("unknown-replacement", unknownScope);
                    if (repeated.Success || !repeated.Content.Contains("Reconcile unknown effects", StringComparison.Ordinal) ||
                        graph.ReadSnapshot().Tickets.Any(t => t.Title == "unknown-replacement"))
                        throw new InvalidOperationException("Overlapping replacement bypassed reconciliation.");
                    if (!(await Delegate("independent-work", independentScope)).Success)
                        throw new InvalidOperationException("Unknown effects blocked unrelated work.");
                    decision.TrySetResult();
                }
                return new("completed", "");
            }
            catch (Exception error)
            {
                decision.TrySetException(error);
                throw;
            }
        });
        using var service = graph = new GraphProjectService(Path.Combine(root, "unknown-data"), executor);
        graph.SetProject("unknown-delegation", project);
        graph.SetPurpose("Exercise replacement gating after an unresolved run");
        unknownScope = graph.UpsertModule(null, null, "Unknown scope", "Fixture", []).Id;
        independentScope = graph.UpsertModule(null, null, "Independent scope", "Fixture", []).Id;
        await graph.SetAutonomyAsync(true);
        await decision.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await graph.SetAutonomyAsync(false);
        Console.WriteLine("PASS unresolved effects block overlapping automatic redelegation, and independent scope remains available");
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> callback) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) => callback(request);
    }
}
