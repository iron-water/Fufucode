using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 审批与交互路由（§8 第 7 条）：待批项与待答交互指向发起当前回合的客户端；它不在线时改为发给全部订阅者，
/// 先答者生效；没有任何订阅者时一直挂着，等有客户端订阅再从快照里看到。
/// </summary>
internal sealed partial class HubSession
{
    internal const string BrowserExtensionClient = "browser-extension";

    private sealed record PendingDialog(ExtensionUiRequest Request, HostDialog Dialog);

    private sealed record Origin(string Client, string Text, HostDelivery Delivery);

    private readonly Dictionary<string, HostApproval> _approvals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _relayApprovals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingDialog> _dialogs = new(StringComparer.Ordinal);
    private readonly List<Origin> _origins = [];
    private SharedApprovalGate? _approvalGate;
    private IExtensionUiSession? _ui;
    private string? _turnOwner;
    private int _externalSubscribers;

    private void AttachInteraction()
    {
        if (Session.Chat is not IExtensionUiSession ui) return;
        _ui = ui;
        _approvalGate = SharedApprovalRegistry.For(ui);
        _approvalGate.Requested += OnApprovalRequested;
        _approvalGate.Decided += OnApprovalDecided;
        ui.ExtensionUiRequestReceived += OnUiRequested;
        ui.ExtensionUiRequestClosed += OnUiClosed;
        lock (_gate)
        {
            foreach (var pending in _approvalGate.Pending) _approvals[pending.ApprovalId] = Map(pending, null);
            foreach (var request in ui.PendingExtensionUiRequests.Where(r => r.Method != "confirm"))
                _dialogs[DialogId(request)] = new(request, Map(request, null));
        }
    }

    private void DetachInteraction()
    {
        if (_approvalGate is not null)
        {
            _approvalGate.Requested -= OnApprovalRequested;
            _approvalGate.Decided -= OnApprovalDecided;
        }
        if (_ui is not null)
        {
            _ui.ExtensionUiRequestReceived -= OnUiRequested;
            _ui.ExtensionUiRequestClosed -= OnUiClosed;
        }
        TaskCompletionSource<bool>[] pendingRelays;
        lock (_gate)
        {
            pendingRelays = [.. _relayApprovals.Values];
            _relayApprovals.Clear();
        }
        foreach (var tcs in pendingRelays)
            tcs.TrySetResult(false);
    }

    public string? TurnOwner { get { lock (_gate) return _turnOwner; } }

    public string? OnlineTurnOwner { get { lock (_gate) return TargetLocked(); } }

    public void SetExternalTurnOwner()
    {
        lock (_gate)
        {
            if (_closed) return;
            _turnOwner = BrowserExtensionClient;
            RetargetLocked();
        }
    }

    public void SetExternalSubscribers(int count)
    {
        lock (_gate)
        {
            if (_closed) return;
            _externalSubscribers = Math.Max(0, count);
            RetargetLocked();
        }
    }

    public async Task<bool> RequestRelayConfirmAsync(string title, string message, CancellationToken cancellationToken)
    {
        var id = "relay:" + Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var argsJson = JsonSerializer.Serialize(new
        {
            title,
            message,
            toolName = "external_browser_action",
            allowSession = false,
        });
        lock (_gate)
        {
            if (_closed || _activity == SessionActivity.Cancelling || _subscribers.Count == 0)
                return false;
            var approval = new HostApproval(id, id, "external_browser_action", argsJson, title, AllowSession: false, TargetLocked());
            _approvals[id] = approval;
            _relayApprovals[id] = tcs;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            using var reg = linked.Token.Register(() => tcs.TrySetResult(false));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _relayApprovals.Remove(id);
                if (_approvals.Remove(id))
                    Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(new HostApprovalClosed(id, false, false, "timeout", "审批已取消或超时。")));
            }
            _maybeIdle(this);
        }
    }

    private bool IsOwnerOnlineLocked(string owner) =>
        (string.Equals(owner, BrowserExtensionClient, StringComparison.Ordinal) && _externalSubscribers > 0) ||
        _subscribers.Any(s => s.Client == owner);

    /// <summary>持锁调用：记下一条被接受的发送，等它作为用户消息出现时确定回合归属。</summary>
    private void RecordOriginLocked(string client, string text, HostDelivery delivery) =>
        _origins.Add(new(client, text.Trim(), delivery));

    /// <summary>持锁调用：用户消息落定时按文本对上最早的那条发送；插话不改变回合归属。</summary>
    private void TrackTurnOwnerLocked(ChatMessage message)
    {
        var text = string.Concat(message.Blocks.OfType<TextBlock>().Select(b => b.Text)).Trim();
        var index = _origins.FindIndex(o => o.Text == text);
        if (index < 0) return;
        var origin = _origins[index];
        _origins.RemoveRange(0, index + 1);
        if (origin.Delivery != HostDelivery.Steer) _turnOwner = origin.Client;
    }

    /// <summary>持锁调用：发起回合的客户端在线就指向它，否则不指定。</summary>
    private string? TargetLocked() =>
        _turnOwner is { } owner && IsOwnerOnlineLocked(owner) ? owner : null;

    /// <summary>持锁调用：订阅者变化后，指向已离线客户端的待批项与交互改为发给全部订阅者。</summary>
    private void RetargetLocked()
    {
        foreach (var approval in _approvals.Values.ToArray())
        {
            if (approval.Target is not { } target || IsOwnerOnlineLocked(target)) continue;
            var open = approval with { Target = null };
            _approvals[open.ApprovalId] = open;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(open));
        }
        foreach (var (id, pending) in _dialogs.ToArray())
        {
            if (pending.Dialog.Target is not { } target || IsOwnerOnlineLocked(target)) continue;
            var open = pending with { Dialog = pending.Dialog with { Target = null } };
            _dialogs[id] = open;
            Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(open.Dialog));
        }
    }

    private void OnApprovalRequested(SharedApprovalRequest request)
    {
        lock (_gate)
        {
            if (_closed || _activity == SessionActivity.Cancelling) return;
            var approval = Map(request, TargetLocked());
            _approvals[approval.ApprovalId] = approval;
            Emit(HostProtocol.Frames.Approval, HostProtocol.ToElement(approval));
        }
    }

    private void OnApprovalDecided(SharedApprovalResolution resolution)
    {
        lock (_gate)
        {
            if (_closed || !_approvals.Remove(resolution.ApprovalId)) return;
            Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(Map(resolution)));
        }
        _maybeIdle(this);
    }

    private void OnUiRequested(ExtensionUiRequest request)
    {
        // confirm 走审批通道；其余未知方法如实取消，不替用户编造答案。
        if (request.Method == "confirm") return;
        if (request.Method is not ("ask_user" or "select" or "input" or "editor"))
        {
            _ = DeclineAsync(request);
            return;
        }
        lock (_gate)
        {
            if (_closed) return;
            var pending = new PendingDialog(request, Map(request, TargetLocked()));
            _dialogs[pending.Dialog.DialogId] = pending;
            Emit(HostProtocol.Frames.Dialog, HostProtocol.ToElement(pending.Dialog));
        }
    }

    private void OnUiClosed(ExtensionUiRequest request)
    {
        lock (_gate)
        {
            if (_closed || !_dialogs.Remove(DialogId(request))) return;
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(DialogId(request))));
        }
        _maybeIdle(this);
    }

    private async Task DeclineAsync(ExtensionUiRequest request)
    {
        string message;
        try
        {
            await _ui!.RespondToExtensionUiAsync(request, PiExtensionUiResponse.Cancel()).ConfigureAwait(false);
            message = $"不支持的交互请求已取消：{request.Method}";
        }
        catch (Exception error) { message = $"无法应答交互请求 {request.Method}：{error.Message}"; }
        Publish(HostProtocol.Frames.Notice, HostProtocol.ToElement(new HostNotice("error", message)));
    }

    internal (IReadOnlyList<HostApproval> Approvals, IReadOnlyList<HostDialog> Dialogs) PendingInteractionSnapshot()
    {
        lock (_gate)
            return (_approvals.Values.ToArray(), _dialogs.Values.Select(d => d.Dialog).ToArray());
    }

    public async Task<HostApprovalClosed> ApproveAsync(string client, string approvalId, string decision,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool>? relayTcs = null;
        lock (_gate)
        {
            if (_relayApprovals.TryGetValue(approvalId, out var pendingRelay))
            {
                relayTcs = pendingRelay;
                _relayApprovals.Remove(approvalId);
                _approvals.Remove(approvalId);
            }
        }
        if (relayTcs is not null)
        {
            var approved = decision is "approve" or "approve-session";
            relayTcs.TrySetResult(approved);
            var closed = new HostApprovalClosed(approvalId, approved, Accepted: true, Source: client, Message: null);
            lock (_gate)
            {
                if (!_closed) Emit(HostProtocol.Frames.ApprovalClosed, HostProtocol.ToElement(closed));
            }
            _maybeIdle(this);
            return closed;
        }

        var gate = _approvalGate ?? throw new InvalidOperationException("该会话没有审批入口。");
        lock (_gate)
            if (!_approvals.ContainsKey(approvalId)) throw new InvalidOperationException("审批不存在或已失效。");
        var resolution = decision switch
        {
            "approve" => await gate.DecideAsync(approvalId, true, client, cancellationToken).ConfigureAwait(false),
            "deny" => await gate.DecideAsync(approvalId, false, client, cancellationToken).ConfigureAwait(false),
            "approve-session" => await gate.DecideForSessionAsync(approvalId, client, cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentException("决定必须是 approve / approve-session / deny。"),
        };
        if (!resolution.Accepted) throw new InvalidOperationException(resolution.Message ?? "审批已失效。");
        return Map(resolution);
    }

    public async Task RespondDialogAsync(HostDialogArgs args, CancellationToken cancellationToken)
    {
        ExtensionUiRequest request;
        lock (_gate)
        {
            if (!_dialogs.Remove(args.DialogId, out var pending)) throw new InvalidOperationException("交互请求不存在或已失效。");
            request = pending.Request;
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(args.DialogId)));
        }
        await _ui!.RespondToExtensionUiAsync(request, args.ToResponse(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>持锁调用：停止或回合落定时，剩下的待答交互一律失效（审批由审批通道自己关闭）。</summary>
    private void CloseDialogsLocked()
    {
        foreach (var id in _dialogs.Keys.ToArray())
        {
            _dialogs.Remove(id);
            Emit(HostProtocol.Frames.DialogClosed, HostProtocol.ToElement(new HostDialogClosed(id)));
        }
    }

    private static string DialogId(ExtensionUiRequest request) => $"{request.Generation:N}:{request.Id}";

    private static HostDialog Map(ExtensionUiRequest request, string? target) =>
        new(DialogId(request), request.Method, request.Payload.Clone(), request.ReceivedAt, request.Timeout, target);

    private static HostApproval Map(SharedApprovalRequest request, string? target) =>
        new(request.ApprovalId, request.ToolCallId, request.ToolName, request.ArgsJson, request.Summary, request.AllowSession,
            target);

    private static HostApprovalClosed Map(SharedApprovalResolution resolution) =>
        new(resolution.ApprovalId, resolution.Approved, resolution.Accepted, resolution.Source, resolution.Message);
}
