using System.Collections.Concurrent;
using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Plugins.AutoDev.Graph;

/// <summary>Requests wake addressed leads through the existing coalesced lanes; Notify never does; nothing self-excites.</summary>
internal static class MailWakeTests
{
    public static async Task Run(string root)
    {
        GraphProjectService? service = null;
        var failures = new ConcurrentQueue<string>();
        var prompts = new ConcurrentQueue<(GraphExecutionRole Role, string Route, string Prompt)>();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shallowSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? questionId = null;
        void Check(bool value, string description) { if (!value) { failures.Enqueue(description); Console.WriteLine("FAIL " + description); } else Console.WriteLine("PASS " + description); }
        var executor = new Callback(async request =>
        {
            try
            {
                var s = service!;
                var tools = new GraphToolHandler(s, request.ProjectPath, request.Identity);
                async Task<JsonElement> Call(string id, string name, object args, bool expected = true)
                {
                    var result = await tools.ExecuteAsync(new(id, name, JsonSerializer.Serialize(args)));
                    Check(result.Success == expected, name + " " + id + " expected=" + expected + (result.Success ? "" : ": " + result.Content));
                    return result.Success && result.Content.TrimStart().StartsWith('{') ? JsonDocument.Parse(result.Content).RootElement.Clone() : default;
                }
                var route = s.ReadSnapshot().Tickets.Single(t => t.Id == request.TicketId).Title;
                prompts.Enqueue((request.Identity!.Role, route, request.Prompt));
                if (request.Identity.Role == GraphExecutionRole.ProjectLead && !request.Prompt.Contains("SCOPE_ANSWER"))
                {
                    if (s.ReadOrganizationSnapshot().Responsibilities.Any(r => r.Id == "scope")) return Done();
                    var module = await Call("module", "graph_upsert_module", new { name = "Mail subsystem", summary = "fixture", sourcePaths = Array.Empty<string>(), expectedRevision = s.ReadSnapshot().Revision });
                    await Call("delegate-scope", "graph_delegate", new { responsibilityId = "scope", role = "ScopeLead", moduleIds = new[] { module.GetProperty("id").GetString() }, expectedVersion = s.ReadOrganizationSnapshot().Version, reason = "scoped owner" });
                    await Call("ask-scope", "graph_send", new { recipientId = "scope", communication = "Request", humanRecipient = false, kind = "question", text = "SCOPE_QUESTION which interface?", revision = s.ReadSnapshot().Revision });
                    questionId = s.ReadOrganizationSnapshot().Messages.Single(m => m.Content.Text.StartsWith("SCOPE_QUESTION")).Id;
                    await Call("notify-scope", "graph_send", new { recipientId = "scope", humanRecipient = false, kind = "message", text = "FYI only", revision = s.ReadSnapshot().Revision });
                }
                else if (request.Identity.Role == GraphExecutionRole.ScopeLead && request.Prompt.Contains("SHALLOW_REQUEST"))
                {
                    var plan = s.ReadSnapshot().Tickets.Single(t => t.Id == request.TicketId);
                    Check(plan.Goal.Contains("SHALLOW_REQUEST") && !plan.Goal.Contains("deep chain request"), "capped chain Request is delivered as mail but is not a wake event");
                    Check(request.Prompt.Contains("deep chain request"), "capped chain Request still reaches the recipient's digest");
                    shallowSeen.TrySetResult();
                }
                else if (request.Identity.Role == GraphExecutionRole.ScopeLead)
                {
                    Check(request.Prompt.Contains("SCOPE_QUESTION"), "woken ScopeLead receives the Request as a stored event");
                    Check(request.Prompt.Contains("2 unread, 1 open requests addressed to you"), "run prompt carries the unread mail digest");
                    var first = await Call("inbox-1", "graph_inbox", new { });
                    Check(first.GetProperty("messages").GetArrayLength() == 2 && first.GetProperty("unread").GetInt32() == 0, "graph_inbox returns unread mail and advances the read cursor");
                    var second = await Call("inbox-2", "graph_inbox", new { });
                    Check(second.GetProperty("messages").GetArrayLength() == 0, "second read returns nothing new");
                    var history = await Call("inbox-history", "graph_inbox", new { since = 0, limit = 1 });
                    Check(history.GetProperty("messages").GetArrayLength() == 1 && history.GetProperty("hasMore").GetBoolean(), "since:0 pages through bounded history");
                    await Call("answer", "graph_resolve_request", new { messageId = questionId, status = "Resolved", reason = "SCOPE_ANSWER use the v2 interface" });
                }
                else if (request.Identity.Role == GraphExecutionRole.ProjectLead)
                {
                    Check(request.Prompt.Contains("SCOPE_ANSWER"), "lead is woken by the reply that settles its own Request");
                    settled.TrySetResult();
                }
                return Done();
            }
            catch (Exception e) { settled.TrySetException(e); shallowSeen.TrySetException(e); throw; }
        });
        var project = Path.Combine(root, "mail-wake-project"); Directory.CreateDirectory(project);
        using var owned = new GraphProjectService(Path.Combine(root, "mail-wake-data"), executor); service = owned;
        owned.SetProject("organization-mail-wake-test", project);
        owned.SetPurpose("Verify request-driven lead wakeups");
        await owned.SetAutonomyAsync(true);
        try
        {
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await WaitUntil(() => owned.ReadSnapshot().Runs.All(r => r.Status is not ("Running" or "Queued")));
            var runs = owned.ReadSnapshot().Runs.Count;
            var scopePlans = owned.ReadSnapshot().Tickets.Count(t => t.Title == "Review local blocking work");
            Check(scopePlans == 1, "one Request plus one Notify coalesce into exactly one ScopeLead wake");
            Check(prompts.Count(p => p.Role == GraphExecutionRole.ScopeLead) == 1, "ScopeLead model ran once");

            owned.ReconcileScopeCycles(project); owned.ReconcileLeadCycle(project);
            owned.SendOrganizationMessage("human-notify-scope", new("scope", false, "message", "notification only", null, null, owned.ReadSnapshot().Revision));
            await Task.Delay(500);
            Check(owned.ReadSnapshot().Runs.Count == runs, "settled mail and Notify never re-wake a lead");

            // A long reply chain stops waking anyone, even when it ends in a Request.
            string? parent = null;
            for (var i = 0; i < GraphProjectService.MaxMailWakeChainDepth + 1; i++)
            {
                owned.SendOrganizationMessage("chain-" + i, new("scope", false, "message", "chain " + i, null, null, owned.ReadSnapshot().Revision) { InReplyTo = parent });
                parent = owned.ReadOrganizationSnapshot().Messages.Last().Id;
            }
            owned.SendOrganizationMessage("chain-request", new("scope", false, "question", "deep chain request", null, null, owned.ReadSnapshot().Revision)
                { Communication = GraphCommunicationKind.Request, InReplyTo = parent });
            await Task.Delay(500);
            Check(owned.ReadSnapshot().Tickets.Count(t => t.Title == "Review local blocking work") == scopePlans, "reply chains deeper than the cap do not wake a lead");

            owned.SendOrganizationMessage("shallow-request", new("scope", false, "question", "SHALLOW_REQUEST", null, null, owned.ReadSnapshot().Revision)
                { Communication = GraphCommunicationKind.Request });
            await shallowSeen.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Check(owned.ReadSnapshot().Tickets.Count(t => t.Title == "Review local blocking work") == scopePlans + 1, "a fresh human Request to a ScopeLead wakes it");
            await WaitUntil(() => owned.ReadSnapshot().Runs.All(r => r.Status is not ("Running" or "Queued")));
        }
        finally { await owned.SetAutonomyAsync(false); }
        if (!failures.IsEmpty) throw new Exception("Mail wake failures: " + string.Join("; ", failures));
    }

    private static GraphRunResult Done() => new("completed", "TEST-ONLY mail wake");

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(100);
        if (!condition()) throw new TimeoutException("Condition not reached");
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> callback) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) => callback(request);
    }
}
