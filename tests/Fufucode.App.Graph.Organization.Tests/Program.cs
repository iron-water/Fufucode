using Fufucode.App.Abstractions.Graph;
using Fufucode.Plugins.AutoDev.Graph;

var root = Path.Combine((Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } testRoot ? testRoot : OperatingSystem.IsWindows() ? "C:/tmp/work/2026-11-08-autodev-core" : Path.GetTempPath()), "communication-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "project"));
var data = Path.Combine(root, "data"); var project = Path.Combine(root, "project");
void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS " + name); }
void Reject(Action action, string name) { try { action(); } catch (Exception e) when (e is InvalidOperationException or ArgumentException) { Console.WriteLine("PASS reject " + name); return; } throw new Exception("Expected rejection: " + name); }
string ticket, other;
using (var s = new GraphProjectService(data, new NeverExecutor()))
{
    s.SetProject("organization-test", project);
    var initial = s.ReadOrganizationSnapshot();
    Check(initial.Responsibilities.Single().Id == "project-lead", "stable default lead");
    ticket = s.CreateTicket("one", "goal", [], ["criterion"]).Id;
    other = s.CreateTicket("two", "goal", [], ["criterion"]).Id;
    var members = new[] { initial.Responsibilities.Single(), new GraphResponsibility("worker", GraphExecutionRole.Executor, [], ticket) };
    var updated = s.ApplyOrganization("org", 0, "delegation", members, ["worker"]);
    Check(updated.Version == 1, "organization version");
    var orgRevision = s.ReadSnapshot().Revision;
    Check(s.ApplyOrganization("org", 0, "delegation", members, ["worker"]).Version == 1 && s.ReadSnapshot().Revision == orgRevision, "idempotent replay is not a graph change");
    Reject(() => s.ApplyOrganization("org", 0, "different", members, ["worker"]), "command conflict");
    Check(s.ReadSnapshot().Entries.Count(e => e.Kind == "conflict") == 1, "rejected command has one durable conflict record");
    Reject(() => s.ApplyOrganization("stale", 0, "stale", members, []), "CAS");
    s.SetWorkDependency("edge", ticket, other, false, "work order");
    Reject(() => s.SetWorkDependency("cycle", other, ticket, false, "cycle"), "dependency cycle");
    Reject(() => s.SetWorkDependency("missing", ticket, "absent", false, "missing"), "unknown dependency");
    GraphOrganizationMessage[] HumanInbox(GraphProjectService service) =>
        service.ReadOrganizationSnapshot().Messages.Where(m => m.Content.HumanRecipient).ToArray();
    string[] ResolveAddress(GraphProjectService service, GraphMessageAddress address) =>
        service.ResolveMessageRecipients(service.ReadOrganizationSnapshot(), new GraphOrganizationMessage(0, "probe", "human",
            new("", false, "resolve", "resolve", null, null, 0) { Address = address }, GraphMessageStatus.Received, null));
    var message = new GraphMessageDraft("human", true, "interface", "sender claim, not host evidence", ticket, null, s.ReadSnapshot().Revision);
    s.SendOrganizationMessage("send", message);
    var received = HumanInbox(s).Single();
    Check(received.Content.Communication == GraphCommunicationKind.Notify, "default communication is sourced Notify");
    Reject(() => s.ResolveOrganizationRequest("resolve-notify", received.Id, GraphRequestStatus.Resolved, "read"), "Notify has no request lifecycle");
    foreach (var kind in new[] { "interface", "invalidated", "ownership", "veto", "stop", "permission" })
        s.SendOrganizationMessage("late-" + kind, message with { Kind = kind });
    s.SendOrganizationMessage("request", message with { Communication = GraphCommunicationKind.Request, Kind = "question" });
    var request = HumanInbox(s).Last();
    Check(request.RequestStatus == GraphRequestStatus.Open, "Request begins Open");
    var openRevision = s.ReadSnapshot().Revision;
    s.ResolveOrganizationRequest("resolve", request.Id, GraphRequestStatus.Resolved, "answer");
    Check(s.ReadSnapshot(openRevision).Organization!.Messages.Single(m => m.Id == request.Id).IsOpenRequest, "historical request is still open after resolution");
    Check(HumanInbox(s).Last().RequestStatus == GraphRequestStatus.Resolved, "Request resolves without delivery/read handshake");
    Reject(() => s.ResolveOrganizationRequest("reopen", request.Id, GraphRequestStatus.Open, "reopen"), "terminal request cannot reopen");
    s.SendOrganizationMessage("cancel-request", message with { Communication = GraphCommunicationKind.Request });
    s.ResolveOrganizationRequest("cancel", HumanInbox(s).Last().Id, GraphRequestStatus.Cancelled, "no longer needed");
    s.SendOrganizationMessage("decline-request", message with { Communication = GraphCommunicationKind.Request });
    s.ResolveOrganizationRequest("decline", HumanInbox(s).Last().Id, GraphRequestStatus.Declined, "cannot answer");
    var semantic = message with { RecipientId = "", HumanRecipient = false, Address = new(other, Role: GraphExecutionRole.Executor), Communication = GraphCommunicationKind.Request };
    s.SendOrganizationMessage("unassigned", semantic);
    Reject(() => s.ResolveOrganizationRequest("nonrecipient-resolution", s.ReadOrganizationSnapshot().Messages.Last().Id,
        GraphRequestStatus.Resolved, "not mine"), "sender cannot resolve another responsibility's Request");
    Check(ResolveAddress(s, semantic.Address!).Length == 0, "no active recipient stays unassigned, not Lead fallback");
    s.DelegateResponsibility("assign-later", s.ReadOrganizationSnapshot().Version, "later assignment", new("worker-two", GraphExecutionRole.Executor, [], other));
    Check(ResolveAddress(s, semantic.Address!).SequenceEqual(["worker-two"]), "semantic ticket-role follows persistent responsibility");
    Check(ResolveAddress(s, new(Role: GraphExecutionRole.Executor)).Length == 2, "role addressing deterministically resolves multiple recipients");
    var module = s.UpsertModule(null, null, "Subsystem", "fixture", []);
    s.DelegateResponsibility("module-owner", s.ReadOrganizationSnapshot().Version, "module role", new("scope", GraphExecutionRole.ScopeLead, [module.Id]));
    Check(ResolveAddress(s, new(ModuleId: module.Id, Role: GraphExecutionRole.ScopeLead)).SequenceEqual(["scope"]), "module-role semantic addressing");
    var childModule = s.UpsertModule(null, module.Id, "Nested subsystem", "recursive scope fixture", []);
    Check(ResolveAddress(s, new(ModuleId: childModule.Id, Role: GraphExecutionRole.ScopeLead)).SequenceEqual(["scope"]),
        "module semantic addressing respects recursive delegated subtree ownership");
    Reject(() => s.SendOrganizationMessage("unknown-address", semantic with { Address = new("missing") }), "cross-project or unknown ticket rejected");
    Reject(() => s.SendOrganizationMessage("mixed-address", semantic with { RecipientId = "project-lead" }), "mixed physical/semantic address rejected");
}
using (var reopened = new GraphProjectService(data, new NeverExecutor()))
{
    reopened.SetProject("organization-test", project);
    var state = reopened.ReadOrganizationSnapshot();
    Check(state.Messages.Length == 11, "durable typed communication restart");
    Check(state.Responsibilities.Single(r => r.OwnsTicket(ticket) && r.Role == GraphExecutionRole.Executor).Id == "worker", "delegation lookup");
    var memberA = new GraphResponsibility("patch-A", GraphExecutionRole.ScopeLead, [], ticket);
    var memberB = new GraphResponsibility("patch-B", GraphExecutionRole.ScopeLead, [], other);
    var patchA = reopened.DelegateResponsibility("patch-A", state.Version, "delegate A", memberA);
    var patchB = reopened.DelegateResponsibility("patch-B", patchA.Version, "delegate B", memberB);
    Check(reopened.DelegateResponsibility("patch-A", state.Version, "delegate A", memberA).Version == patchA.Version, "patch replay original version");
    Check(reopened.ReadOrganizationSnapshot().Version == patchB.Version, "patch replay preserves later organization");
}
await ToolBoundaryTests.Run(root);
await MailInboxAndDigestTests.RunAsync(root);
Console.WriteLine("PASS organization communication; zero model calls; sandbox " + root);
sealed class NeverExecutor : IGraphRunExecutor
{
    public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) => throw new Exception("No execution expected");
}
