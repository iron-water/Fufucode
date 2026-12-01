using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.App.Streaming;
using Fufucode.Core;
using Fufucode.Core.Approvals;
using Fufucode.Core.Security;

namespace Fufucode.Web;

internal sealed class WebSession : IAsyncDisposable
{
    private readonly PersistentSession live;
    private readonly MessageRebuilder timeline = new();
    private readonly object sync = new();
    private readonly IExtensionUiSession? ui;
    private event Action? Changed;
    public string Id => live.Session.Id;
    public IChatSession Chat => live.Chat;

    public WebSession(PersistentSession live)
    {
        this.live = live;
        Restore();
        Chat.Event += OnEvent;
        ui = Chat as IExtensionUiSession;
        if (ui != null)
        {
            ui.ExtensionUiRequestReceived += ApprovalChanged;
            ui.ExtensionUiRequestClosed += ApprovalChanged;
        }
    }

    private void Restore()
    {
        timeline.Reset();
        foreach (var message in MessageBlockMapper.MapTranscript(live.History.CurrentBranchMessages, Chat.CurrentModel))
            timeline.RestoreMessage(message);
    }

    public void Refresh()
    {
        lock (sync)
        {
            if (!live.TryRefreshFromExternalDisk(out var history, out _)) return;
            if (history) Restore();
            Changed?.Invoke();
        }
    }

    private void OnEvent(object? sender, SessionEvent e)
    {
        lock (sync) timeline.Apply(e);
        Changed?.Invoke();
    }

    private void ApprovalChanged(ExtensionUiRequest _) => Changed?.Invoke();
    private static string Key(ExtensionUiRequest r) => $"{r.Generation:N}:{r.Id}";
    /// <summary>应答一条确认；返回 null 表示已应答，否则是未应答的原因。</summary>
    public async Task<string?> DecideAsync(string approvalId, bool approved, bool forSession, CancellationToken ct)
    {
        var request = ui?.PendingExtensionUiRequests.FirstOrDefault(r => r.Method == "confirm" && Key(r) == approvalId);
        if (request is null) return "审批已失效。";
        if (forSession && !SharedApprovalGate.AllowsSession(request)) return "该审批不能授权到本会话。";
        await ui!.RespondToExtensionUiAsync(request, forSession
            ? PiExtensionUiResponse.WithValue(CommandDirectoryApproval.SessionResponse)
            : PiExtensionUiResponse.Confirm(approved), ct);
        return null;
    }

    private static object ProjectBlock(MessageBlock block) => block switch
    {
        TextBlock text => new { kind = "text", text = text.Text },
        ThinkingBlock thought => new { kind = "thinking", text = thought.Text },
        ToolCallBlock t => new { kind = "tool", tool = new { toolCallId = t.ToolCallId, toolName = t.ToolName,
            argsJson = t.InputJson, status = t.Status.ToString(), statusText = t.StatusText, output = t.Output } },
        _ => throw new ArgumentOutOfRangeException(nameof(block))
    };

    private byte[] Snapshot()
    {
        lock (sync)
        {
            timeline.Flush();
            var entries = timeline.Timeline.Select(e => new { id = e.Id, role = e.Message?.Role.ToString() ?? "Assistant",
                model = e.Message?.Model, isStreaming = e.Message?.IsComplete == false,
                blocks = e.Message?.Blocks.Select(ProjectBlock) ?? [new { kind = "error", message = e.Error?.Message }] });
            var approvals = ui?.PendingExtensionUiRequests.Where(r => r.Method == "confirm").Select(r => new
            { approvalId = Key(r), toolName = r.Payload.TryGetProperty("title", out var t) ? t.GetString() : "会话确认",
                summary = r.Payload.TryGetProperty("message", out var m) ? m.GetString() : r.Payload.GetRawText(),
                allowSession = SharedApprovalGate.AllowsSession(r) });
            return JsonSerializer.SerializeToUtf8Bytes(new { type = "snapshot", session = new
            {
                sessionId = Id, title = live.Session.Name ?? "新会话", activity = Chat.Activity.ToString(),
                model = Chat.CurrentModel, canSend = Chat.CanSend, canStop = Chat.CanStop,
                queuedCount = Chat.QueuedCount, entries, pendingApprovals = approvals
            } });
        }
    }

    public async Task StreamAsync(WebSocket socket, CancellationToken ct)
    {
        var changes = Channel.CreateBounded<bool>(1);
        void Signal() => changes.Writer.TryWrite(true);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var closed = WatchCloseAsync(socket, lifetime);
        Changed += Signal;
        Signal();
        try
        {
            await foreach (var _ in changes.Reader.ReadAllAsync(lifetime.Token))
            {
                await socket.SendAsync(Snapshot(), WebSocketMessageType.Text, true, lifetime.Token);
                await Task.Delay(60, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (WebSocketException) { }
        finally
        {
            Changed -= Signal;
            lifetime.Cancel();
            await closed;
        }
    }

    private static async Task WatchCloseAsync(WebSocket socket, CancellationTokenSource lifetime)
    {
        try
        {
            await socket.ReceiveAsync(new byte[32], lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally { lifetime.Cancel(); }
    }

    public async ValueTask DisposeAsync()
    {
        Chat.Event -= OnEvent;
        if (ui != null)
        {
            ui.ExtensionUiRequestReceived -= ApprovalChanged;
            ui.ExtensionUiRequestClosed -= ApprovalChanged;
        }
        await live.DisposeAsync();
    }
}
