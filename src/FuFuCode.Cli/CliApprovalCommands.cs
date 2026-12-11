using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Cli;

public static class CliApprovalCommands
{
    public static async Task ExecuteAsync(IExtensionUiSession session, IReadOnlyList<string> args,
        bool json, TextWriter output, CancellationToken cancellationToken = default,
        Action<ExtensionUiRequest, PiExtensionUiResponse>? beforeRespond = null)
    {
        if (args.SequenceEqual(["list"]))
        {
            var requests = session.PendingExtensionUiRequests;
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(requests.Select(r => new
            { id = r.Id, method = r.Method, payload = r.Payload, receivedAt = r.ReceivedAt, timeoutMs = r.Timeout.TotalMilliseconds })));
            else foreach (var request in requests)
                await output.WriteLineAsync($"{request.Id}  {request.Method}  {request.Payload.GetRawText()}");
            await output.FlushAsync(cancellationToken);
            return;
        }
        if (args.Count < 2 || args[0] is not ("accept" or "reject") ||
            (args[0] == "reject" && args.Count != 2) || args.Count > 3)
            throw new ArgumentException("Usage: approve list | accept <id> [value] | reject <id>.");
        // Preserve the exact Core-issued token including generation, method and payload.
        var token = session.PendingExtensionUiRequests.FirstOrDefault(r =>
            r.Id == args[1] || r.Id == "approval:" + args[1] || r.Id == "dialog:" + args[1]) ??
            throw new InvalidOperationException("Approval request is absent or expired.");
        var accept = args[0] == "accept";
        var response = !accept ? token.Method == "confirm" ? PiExtensionUiResponse.Confirm(false) : PiExtensionUiResponse.Cancel()
            : Accept(token, args.Count == 3 ? args[2] : null);
        beforeRespond?.Invoke(token, response);
        await session.RespondToExtensionUiAsync(token, response, cancellationToken);
        await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { id = token.Id, accepted = accept })
            : $"{token.Id}: {(accept ? "accepted" : "rejected")}");
        await output.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// 跨进程审批：经 <c>FumoHost</c> 查询并批复任意活动会话（FUI / App / Cron / 其他 CLI）挂起的审批或交互请求。
    /// </summary>
    public static async Task ExecuteRemoteAsync(AppDataLayout layout, string? sessionId, IReadOnlyList<string> args,
        bool json, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);

        var isList = args.SequenceEqual(["list"]);
        var isDecide = !isList && args.Count is 2 or 3 &&
                       (args[0] == "accept" || (args[0] == "reject" && args.Count == 2));
        if (!isList && !isDecide)
            throw new ArgumentException("Usage: approve [--session <id>] list | accept <id> [value] | reject <id>.");

        var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-approve") { StartHost = false });
        HostPendingApprovalsSnapshot pending;
        try
        {
            pending = await client.ListApprovalsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (HostUnavailableException)
        {
            if (isList)
            {
                await output.WriteLineAsync(json ? "[]" : "No active FumoHost (no pending approvals).");
                await output.FlushAsync(cancellationToken);
                return;
            }
            throw new InvalidOperationException("FumoHost is not running; no pending approval found.");
        }

        if (isList)
        {
            if (json)
            {
                var items = pending.Approvals.Select(a => (object)new
                {
                    sessionId = a.SessionId,
                    project = a.ProjectPath,
                    sessionName = a.SessionName,
                    id = a.Approval.ApprovalId,
                    kind = "approval",
                    method = "confirm",
                    toolName = a.Approval.ToolName,
                    summary = a.Approval.Summary,
                    argsJson = a.Approval.ArgsJson,
                    allowSession = a.Approval.AllowSession,
                    target = a.Approval.Target,
                }).Concat(pending.Dialogs.Select(d => (object)new
                {
                    sessionId = d.SessionId,
                    project = d.ProjectPath,
                    sessionName = d.SessionName,
                    id = d.Dialog.DialogId,
                    kind = "dialog",
                    method = d.Dialog.Method,
                    payload = d.Dialog.Payload,
                    receivedAt = d.Dialog.ReceivedAt,
                    target = d.Dialog.Target,
                })).ToArray();
                await output.WriteLineAsync(JsonSerializer.Serialize(items));
            }
            else if (pending.Approvals.Count == 0 && pending.Dialogs.Count == 0)
            {
                await output.WriteLineAsync("No pending approvals.");
            }
            else
            {
                foreach (var a in pending.Approvals)
                    await output.WriteLineAsync($"{a.SessionId}  {a.Approval.ApprovalId}  confirm  {a.Approval.ToolName}  {a.Approval.Summary ?? a.Approval.ArgsJson}");
                foreach (var d in pending.Dialogs)
                    await output.WriteLineAsync($"{d.SessionId}  {d.Dialog.DialogId}  {d.Dialog.Method}  {d.Dialog.Payload.GetRawText()}");
            }
            await output.FlushAsync(cancellationToken);
            return;
        }

        var accept = args[0] == "accept";
        var targetId = args[1];
        var value = args.Count == 3 ? args[2] : null;

        var matchedApprovals = pending.Approvals.Where(a =>
            string.Equals(a.Approval.ApprovalId, targetId, StringComparison.Ordinal) ||
            string.Equals("approval:" + a.Approval.ApprovalId, targetId, StringComparison.Ordinal)).ToArray();
        var matchedDialogs = pending.Dialogs.Where(d =>
            string.Equals(d.Dialog.DialogId, targetId, StringComparison.Ordinal) ||
            string.Equals("dialog:" + d.Dialog.DialogId, targetId, StringComparison.Ordinal) ||
            d.Dialog.DialogId.EndsWith(":" + targetId, StringComparison.Ordinal)).ToArray();

        if (matchedApprovals.Length + matchedDialogs.Length == 0)
            throw new InvalidOperationException("Approval request is absent or expired.");
        if (matchedApprovals.Length + matchedDialogs.Length > 1)
            throw new ArgumentException($"Approval ID '{targetId}' matches multiple live sessions; pass --session <id> to disambiguate.");

        if (matchedApprovals.Length == 1)
        {
            var entry = matchedApprovals[0];
            string decision;
            if (!accept)
            {
                decision = "deny";
            }
            else if (value is null)
            {
                decision = "approve";
            }
            else if (!entry.Approval.AllowSession)
            {
                throw new ArgumentException("confirm does not take a value.");
            }
            else if (string.Equals(value, CommandDirectoryApproval.SessionResponse, StringComparison.Ordinal))
            {
                decision = "approve-session";
            }
            else
            {
                throw new ArgumentException($"confirm only takes the value \"{CommandDirectoryApproval.SessionResponse}\".");
            }

            var closed = await client.ApproveAsync(entry.SessionId, entry.Approval.ApprovalId, decision, cancellationToken)
                .ConfigureAwait(false);
            await output.WriteLineAsync(json
                ? JsonSerializer.Serialize(new { sessionId = entry.SessionId, id = entry.Approval.ApprovalId, accepted = closed.Approved, decision })
                : $"{entry.SessionId}  {entry.Approval.ApprovalId}: {(accept ? "accepted" : "rejected")}");
            await output.FlushAsync(cancellationToken);
            return;
        }

        var dialogEntry = matchedDialogs[0];
        var synthetic = new ExtensionUiRequest(Guid.Empty, dialogEntry.Dialog.DialogId, dialogEntry.Dialog.Method,
            dialogEntry.Dialog.Payload, dialogEntry.Dialog.ReceivedAt, dialogEntry.Dialog.Timeout);
        var response = !accept ? PiExtensionUiResponse.Cancel() : Accept(synthetic, value);
        var dialogArgs = new HostDialogArgs(dialogEntry.SessionId, dialogEntry.Dialog.DialogId, response.Kind,
            response.Value, response.Confirmed);
        await client.RespondDialogAsync(dialogArgs, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(json
            ? JsonSerializer.Serialize(new { sessionId = dialogEntry.SessionId, id = dialogEntry.Dialog.DialogId, accepted = accept })
            : $"{dialogEntry.SessionId}  {dialogEntry.Dialog.DialogId}: {(accept ? "accepted" : "rejected")}");
        await output.FlushAsync(cancellationToken);
    }

    internal static PiExtensionUiResponse Accept(ExtensionUiRequest token, string? value)
    {
        switch (token.Method)
        {
            case "confirm":
                if (value is null) return PiExtensionUiResponse.Confirm(true);
                // FUMO start directory outside the workspace: "session" also allows later commands under it.
                if (!SharedApprovalGate.AllowsSession(token)) throw new ArgumentException("confirm does not take a value.");
                if (value != CommandDirectoryApproval.SessionResponse)
                    throw new ArgumentException($"confirm only takes the value \"{CommandDirectoryApproval.SessionResponse}\".");
                return PiExtensionUiResponse.WithValue(value);
            case "select":
                if (value is null || !Options(token).Contains(value, StringComparer.Ordinal))
                    throw new ArgumentException("select requires an exact option value.");
                return PiExtensionUiResponse.WithValue(value);
            case "input" or "editor":
                if (value is null) throw new ArgumentException("input/editor requires a value (use \"\" for empty).");
                return PiExtensionUiResponse.WithValue(value);
            default: throw new ArgumentException("Unsupported approval method.");
        }
    }

    internal static string[] Options(ExtensionUiRequest token) => token.Payload.ValueKind == JsonValueKind.Object &&
        token.Payload.TryGetProperty("options", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray() : [];
}

/// <summary>REPL tokenization: quotes group values; backslashes remain literal for Windows paths.</summary>
public static class CliCommandLine
{
    public static string[] Split(string line)
    {
        var result = new List<string>();
        var word = new StringBuilder();
        char quote = '\0'; var started = false;
        foreach (var c in line)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0'; else word.Append(c);
            }
            else if (c is '\'' or '"') { quote = c; started = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (started) { result.Add(word.ToString()); word.Clear(); started = false; }
            }
            else { word.Append(c); started = true; }
        }
        if (quote != '\0') throw new ArgumentException("Unclosed quote.");
        if (started) result.Add(word.ToString());
        return result.ToArray();
    }
}
