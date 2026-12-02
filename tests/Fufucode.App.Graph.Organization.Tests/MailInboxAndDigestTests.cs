using System.Collections.Concurrent;
using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

/// <summary>Verifies run-start MailDigest injection, bounded cursor-paged graph_inbox, and RequestBatch cursor isolation.</summary>
internal static class MailInboxAndDigestTests
{
    public static async Task RunAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "mail-inbox-project")).FullName;
        var data = Path.Combine(root, "mail-inbox-data");
        var failures = new ConcurrentQueue<string>();
        void Check(bool ok, string name)
        {
            if (!ok) { failures.Enqueue(name); Console.WriteLine("FAIL " + name); }
            else Console.WriteLine("PASS " + name);
        }

        GraphProjectService? graph = null;
        string? ticketId = null;
        var stage = 0;
        var phase1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answerSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerResumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = new Callback(async request =>
        {
            try
            {
                var s = graph!;
                var identity = request.Identity!;
                var tools = new GraphToolHandler(s, request.ProjectPath, identity);
                async Task<JsonElement> Call(string id, string name, object args, bool expected = true)
                {
                    var result = await tools.ExecuteAsync(new(id, name, JsonSerializer.Serialize(args)));
                    Check(result.Success == expected, name + " " + id + " expected=" + expected + (result.Success ? "" : ": " + result.Content));
                    return result.Success && result.Content.TrimStart().StartsWith('{') ? JsonDocument.Parse(result.Content).RootElement.Clone() : default;
                }

                if (identity.RequestBatch is { } batch)
                {
                    // RequestBatch answer turns must only see the batch and never advance general read_through past earlier unread mail.
                    var batchPage = await Call("batch-inbox", "graph_inbox", new { });
                    Check(batchPage.GetProperty("messages").GetArrayLength() == 1
                        && batchPage.GetProperty("messages")[0].GetProperty("id").GetString() == batch[0],
                        "RequestBatch graph_inbox returns only the assigned blocking question");
                    await Call("batch-resolve", "graph_resolve_request", new { messageId = batch[0], status = "Resolved", reason = "ANSWER_BATCH_OK" });
                    answerSeen.TrySetResult();
                    return new("completed", "answered");
                }

                if (identity.Role == GraphExecutionRole.Executor && request.Prompt.Contains("ANSWER_BATCH_OK", StringComparison.Ordinal))
                {
                    workerResumed.TrySetResult();
                    return new("completed", "resumed after blocking answer");
                }

                if (identity.Role == GraphExecutionRole.Executor && stage == 1)
                {
                    Check(request.Prompt.Contains("2 unread, 1 open requests addressed to you, 0 of your requests still open", StringComparison.Ordinal),
                        "executor run prompt injects unread mail digest");
                    Check(request.Prompt.Contains("FIRST_NOTIFY_ITEM", StringComparison.Ordinal)
                        && request.Prompt.Contains("SECOND_OPEN_REQUEST", StringComparison.Ordinal),
                        "executor digest summarizes both unread Notify and Request");

                    // Default PrioritizeOpenRequests=true orders Request before Notify in the returned page,
                    // while cursor read_through advances strictly by sequence (so Notify is not skipped).
                    var first = await Call("inbox-default", "graph_inbox", new { });
                    var msgs = first.GetProperty("messages");
                    Check(msgs.GetArrayLength() == 2
                        && msgs[0].GetProperty("content").GetProperty("communication").GetString() == "Request"
                        && msgs[0].GetProperty("requestStatus").GetString() == "Open"
                        && msgs[0].GetProperty("content").GetProperty("text").GetString() == "SECOND_OPEN_REQUEST"
                        && msgs[1].GetProperty("content").GetProperty("text").GetString() == "FIRST_NOTIFY_ITEM"
                        && first.GetProperty("unread").GetInt32() == 0
                        && !first.GetProperty("hasMore").GetBoolean(),
                        "graph_inbox advances read_through while prioritizing open requests in returned page");

                    var second = await Call("inbox-empty", "graph_inbox", new { });
                    Check(second.GetProperty("messages").GetArrayLength() == 0,
                        "second graph_inbox read returns nothing new after cursor advanced");

                    var page1 = await Call("inbox-page-1", "graph_inbox", new { since = 0, limit = 1 });
                    Check(page1.GetProperty("messages").GetArrayLength() == 1
                        && page1.GetProperty("hasMore").GetBoolean()
                        && page1.GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString() == "FIRST_NOTIFY_ITEM",
                        "since:0 limit:1 returns earliest sequence first without skipping");
                    var nextSince = page1.GetProperty("nextSince").GetInt64();
                    var page2 = await Call("inbox-page-2", "graph_inbox", new { since = nextSince, limit = 1 });
                    Check(page2.GetProperty("messages").GetArrayLength() == 1
                        && !page2.GetProperty("hasMore").GetBoolean()
                        && page2.GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString() == "SECOND_OPEN_REQUEST",
                        "since:nextSince pages to remaining item");

                    await Call("inbox-bad-since", "graph_inbox", new { since = -1 }, expected: false);

                    // Send a blocking request while an unread Notify for project-lead is sitting earlier in sequence.
                    await Call("blocking-req", "graph_send", new
                    {
                        recipientId = "project-lead",
                        humanRecipient = false,
                        communication = "Request",
                        kind = "question",
                        text = "BLOCKING_QUESTION",
                        ticketId = identity.TicketId,
                        blocksTicketId = identity.TicketId,
                        revision = s.ReadSnapshot().Revision
                    });
                    phase1Done.TrySetResult();
                    return new("completed", "asked blocking question") { CleanRequestCheckpoint = true, DeliveryStatus = "EmptyCandidate" };
                }

                return new("completed", "ok");
            }
            catch (Exception e)
            {
                phase1Done.TrySetException(e);
                answerSeen.TrySetException(e);
                workerResumed.TrySetException(e);
                throw;
            }
        });

        using (var owned = new GraphProjectService(data, executor))
        {
            graph = owned;
            owned.SetProject("mail-inbox-test", project);
            owned.SetPurpose("Verify MailDigest and cursor-paged graph_inbox");
            ticketId = owned.CreateTicket("worker-mail", "Read mail and ask question", [], ["done"]).Id;
            var org = owned.ReadOrganizationSnapshot();
            owned.ApplyOrganization("delegate-worker", org.Version, "delegate worker",
                [..org.Responsibilities, new("worker", GraphExecutionRole.Executor, [], ticketId)], ["worker"]);

            owned.SendOrganizationMessage("m1", new("worker", false, "note", "FIRST_NOTIFY_ITEM", ticketId, null, owned.ReadSnapshot().Revision));
            owned.SendOrganizationMessage("m2", new("worker", false, "question", "SECOND_OPEN_REQUEST", ticketId, null, owned.ReadSnapshot().Revision)
                { Communication = GraphCommunicationKind.Request });
            owned.SendOrganizationMessage("lead-unread", new("project-lead", false, "note", "LEAD_UNREAD_BEFORE_BATCH", null, null, owned.ReadSnapshot().Revision));

            stage = 1;
            await owned.RunTicketAsync(ticketId);
            await phase1Done.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await owned.SetAutonomyAsync(true);
            await answerSeen.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await workerResumed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await owned.SetAutonomyAsync(false);
        }

        // Reopen DB and verify read_through persistence and RequestBatch isolation on project-lead's cursor.
        var leadUnreadChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyLead = new Callback(async request =>
        {
            try
            {
                var s = graph!;
                var tools = new GraphToolHandler(s, request.ProjectPath, request.Identity);
                if (request.Identity?.Role == GraphExecutionRole.ProjectLead)
                {
                    Check(request.Prompt.Contains("LEAD_UNREAD_BEFORE_BATCH", StringComparison.Ordinal),
                        "RequestBatch answer did not mark earlier unread lead Notify as read");
                    var res = await tools.ExecuteAsync(new("lead-inbox", "graph_inbox", "{}"));
                    using var doc = JsonDocument.Parse(res.Content);
                    var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
                    Check(messages.Any(m => m.GetProperty("content").GetProperty("text").GetString() == "LEAD_UNREAD_BEFORE_BATCH")
                        && messages.Single(m => m.GetProperty("content").GetProperty("text").GetString() == "BLOCKING_QUESTION")
                            .GetProperty("requestStatus").GetString() == "Resolved",
                        "lead unread cursor preserved across RequestBatch and restart");
                    leadUnreadChecked.TrySetResult();
                }
                return new("completed", "ok");
            }
            catch (Exception e) { leadUnreadChecked.TrySetException(e); throw; }
        });

        using (var reopened = new GraphProjectService(data, verifyLead))
        {
            graph = reopened;
            reopened.SetProject("mail-inbox-test", project);
            reopened.SubmitProjectInput("Check your inbox");
            await reopened.SetAutonomyAsync(true);
            await leadUnreadChecked.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await reopened.SetAutonomyAsync(false);
        }

        // Send one more message to project-lead, reopen a third time, and verify the prior read_through cursor persisted in SQLite.
        var thirdLeadChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifyPersistedCursor = new Callback(async request =>
        {
            try
            {
                var s = graph!;
                var tools = new GraphToolHandler(s, request.ProjectPath, request.Identity);
                if (request.Identity?.Role == GraphExecutionRole.ProjectLead)
                {
                    Check(request.Prompt.Contains("1 unread", StringComparison.Ordinal)
                        && request.Prompt.Contains("LEAD_AFTER_REOPEN", StringComparison.Ordinal)
                        && !request.Prompt.Contains("LEAD_UNREAD_BEFORE_BATCH", StringComparison.Ordinal),
                        "reopened project-lead digest shows only unread mail after persisted read_through");
                    var res = await tools.ExecuteAsync(new("lead-inbox-3", "graph_inbox", "{}"));
                    using var doc = JsonDocument.Parse(res.Content);
                    var items = doc.RootElement.GetProperty("messages").EnumerateArray()
                        .Select(m => m.GetProperty("content").GetProperty("text").GetString()).ToArray();
                    Check(items.SequenceEqual(["LEAD_AFTER_REOPEN"]),
                        "persisted SQLite read_through filters out previously read lead messages");
                    thirdLeadChecked.TrySetResult();
                }
                return new("completed", "ok");
            }
            catch (Exception e) { thirdLeadChecked.TrySetException(e); throw; }
        });

        using (var reopenedAgain = new GraphProjectService(data, verifyPersistedCursor))
        {
            graph = reopenedAgain;
            reopenedAgain.SetProject("mail-inbox-test", project);
            reopenedAgain.SendOrganizationMessage("lead-after-reopen", new("project-lead", false, "note", "LEAD_AFTER_REOPEN", null, null, reopenedAgain.ReadSnapshot().Revision));
            reopenedAgain.SubmitProjectInput("Check persisted cursor");
            await reopenedAgain.SetAutonomyAsync(true);
            await thirdLeadChecked.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await reopenedAgain.SetAutonomyAsync(false);
        }

        if (!failures.IsEmpty)
            throw new InvalidOperationException("MailInboxAndDigestTests failures: " + string.Join("; ", failures));
        Console.WriteLine("PASS mail digest, cursor-paged graph_inbox, and RequestBatch cursor isolation");
    }

    private sealed class Callback(Func<GraphRunRequest, Task<GraphRunResult>> execute) : IGraphRunExecutor
    {
        public Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress, CancellationToken cancellationToken) =>
            execute(request);
    }
}
