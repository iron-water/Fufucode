using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class AttentionRoutingTests
{
    internal static async Task RunAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "attention-project")).FullName;
        GraphProjectService graph = null!;
        string module = "", unassigned = "";
        var routed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (graph = new GraphProjectService(Path.Combine(root, "attention-data"), new Callback(async request =>
        {
            try
            {
                var identity = request.Identity!;
                var tools = new GraphToolHandler(graph, project, identity);
                Task<PureToolResult> Call(string name, object arguments) =>
                    tools.ExecuteAsync(new(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(arguments)));
                Task<PureToolResult> Human(string? category, string communication = "Request") => Call("graph_send", new
                {
                    recipientId = "human", humanRecipient = true, communication, humanDecision = category, kind = "question",
                    text = "Choose the direction", revision = graph.ReadSnapshot().Revision
                });
                if (identity.OwnsPurposeWork)
                {
                    var untyped = await Call("graph_send", new { recipientId = "human", humanRecipient = true, kind = "progress",
                        text = "Routine progress", revision = graph.ReadSnapshot().Revision });
                    Check(!untyped.Success && untyped.Content.Contains("communication"), "graph_send requires an explicit delivery mode");
                    var routine = await Call("graph_send", new { recipientId = "human", humanRecipient = true, communication = "Notify",
                        kind = "progress", text = "Routine progress", revision = graph.ReadSnapshot().Revision });
                    Check(!routine.Success && routine.Content.Contains("categorized Request"), "routine mail cannot reach the human");
                    var directed = await Human("Direction");
                    Check(directed.Success, directed.Content);
                    var target = await Call("graph_create_ticket", new { title = "No owner", goal = "May be assigned later",
                        moduleIds = new[] { module }, acceptance = new[] { "criterion" } });
                    Check(target.Success, target.Content);
                    unassigned = graph.ReadSnapshot().Tickets.Single(ticket => ticket.Title == "No owner").Id;
                    var orphan = await Call("graph_send", new { targetTicketId = unassigned, targetRole = "Executor", humanRecipient = false,
                        communication = "Request", kind = "question", text = "Find this request an owner", revision = graph.ReadSnapshot().Revision });
                    Check(orphan.Success && graph.ReadOrganizationSnapshot().Messages.Last().FallbackRecipientId is null,
                        "a previously unassigned request has its original address");
                    var enable = await Call("graph_configure_gates", new { expectedVersion = graph.ReadGates().Version,
                        reason = "Route earlier requests as well as future ones", policy = new { routeUnassignedRequests = true } });
                    Check(enable.Success, enable.Content);
                    var delegated = await Call("graph_delegate_work", new { title = "Worker", goal = "Check routed attention",
                        moduleIds = new[] { module }, acceptance = new[] { "criterion" }, dependsOnTicketIds = Array.Empty<string>(),
                        expectedVersion = graph.ReadOrganizationSnapshot().Version, reason = "Fixture" });
                    Check(delegated.Success, delegated.Content);
                }
                else if (identity.Role == GraphExecutionRole.Executor)
                {
                    var escalation = await Human("HighRiskAuthorization");
                    Check(escalation.Success, escalation.Content);
                }
                else
                {
                    var inbox = graph.ReadOrganizationInbox(identity.ResponsibilityId, false, identity);
                    var escalated = inbox.Single(message => message.RoutedForLeadTriage);
                    var unowned = inbox.Single(message => message.FallbackRecipientId == identity.ResponsibilityId);
                    Check(escalated.Content.HumanDecision == GraphHumanDecision.HighRiskAuthorization && !escalated.Content.HumanRecipient,
                        "worker escalation reaches the Lead inbox");
                    Check(unowned.Content.Address?.TicketId == unassigned, "fallback retains the intended semantic address");
                    var assigned = await Call("graph_delegate", new { responsibilityId = "late-owner", ticketId = unassigned,
                        moduleIds = new[] { module }, expectedVersion = graph.ReadOrganizationSnapshot().Version, reason = "Assign the intended recipient" });
                    Check(assigned.Success, assigned.Content);
                    Check(graph.ReadOrganizationInbox(identity.ResponsibilityId, false, identity).All(message => message.Id != unowned.Id),
                        "fallback relinquishes the request when the semantic recipient appears");
                    var ambiguous = await Call("graph_send", new { targetRole = "Executor", humanRecipient = false,
                        communication = "Request", kind = "question", text = "One executor should confirm.", revision = graph.ReadSnapshot().Revision });
                    Check(ambiguous.Success, ambiguous.Content);
                    var pendingAssignment = graph.ReadOrganizationSnapshot().Messages.Last();
                    Check(graph.ReadOrganizationInbox(identity.ResponsibilityId, false, identity).Any(message => message.Id == pendingAssignment.Id),
                        "an ambiguous request appears in the Lead's inbox for assignment");
                    var transfer = await Call("graph_assign_request", new { messageId = pendingAssignment.Id, recipientId = "late-owner",
                        expectedVersion = graph.ReadOrganizationSnapshot().Version, reason = "Assign one matching executor." });
                    Check(transfer.Success && graph.ReadOrganizationInbox(identity.ResponsibilityId, false, identity).All(message => message.Id != pendingAssignment.Id),
                        "assignment removes the fallback from the Lead's inbox");
                    var take = graph.ReadOrganizationSnapshot().Messages.Single(message => message.Id == pendingAssignment.Id);
                    Check(take.AssignedRecipientId == "late-owner" && take.Content.Address?.Role == GraphExecutionRole.Executor,
                        "assignment leaves the original semantic address available for audit");
                    var answered = await Call("graph_resolve_request", new { messageId = escalated.Id, status = "Resolved", reason = "Lead response" });
                    Check(answered.Success, answered.Content);
                    var measured = await Call("graph_metrics", new { });
                    Check(measured.Success, measured.Content);
                    using var metrics = JsonDocument.Parse(measured.Content);
                    var pair = metrics.RootElement.GetProperty("communication").GetProperty("byResponsibilityPair").EnumerateArray().Single();
                    Check(pair.GetProperty("requester").GetString() == escalated.SenderId &&
                        pair.GetProperty("responder").GetString() == identity.ResponsibilityId &&
                        pair.GetProperty("roundTrips").GetInt32() == 1 &&
                        pair.GetProperty("wait").GetProperty("measuredRequests").GetInt32() == 1,
                        "mail metrics attribute the round trip and measured wait to the actual participants");
                    routed.TrySetResult();
                }
                return new("completed", "fixture");
            }
            catch (Exception e) { routed.TrySetException(e); throw; }
        })))
        {
            graph.SetProject("attention", project);
            graph.SetPurpose("Exercise classified mail with a bounded Lead wake");
            module = graph.UpsertModule(null, null, "Module", "Fixture", []).Id;
            var options = graph.ReadOptions();
            await graph.SaveOptionsAsync(options with { AllowLeadGateChanges = true, Gates = options.Gates with {
                HumanAttention = GraphHumanAttentionPolicy.LeadTriage,
                ProjectWakeEvents = GraphWakeEvent.Attention, ProjectWakeThreshold = 2, WakeLimit = 1
            } });
            await graph.SetAutonomyAsync(true);
            await routed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var mail = graph.ReadOrganizationInbox("human", true);
            Check(mail is [{ Content.HumanDecision: GraphHumanDecision.Direction }] &&
                graph.ReadGates().CoordinationRunsUsed == 1, "one human direction request and one budgeted Lead turn");
            Check(graph.ReadOrganizationSnapshot().Controls.Length == 0, "mail carries no host control authority");
            await graph.SetAutonomyAsync(false);
        }
        Console.WriteLine("PASS live human attention triage, semantic fallback, and budgeted Lead wake");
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
