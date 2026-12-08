using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core.Backend;
using Fufucode.Core.Security;

namespace Fufucode.Core.Hosting;

/// <summary>
/// 把 <see cref="RemoteSession"/> 包装为冻结契约 <see cref="IChatSession"/> 与全部可选能力接口，
/// 让桌面端 6 个会话 ViewModel 零改动接入 <c>FumoHost</c>（fumohost-scope §4 H3 / H4）。
/// </summary>
public sealed class RemoteChatSession : IChatSession, IQueuedChatSession, IChatAttachments,
    IExecutionModeSession, IResumableChatSession, IBackendChatSession, IPresentationProfiled,
    IExtensionUiSession, IAsyncDisposable
{
    private readonly RemoteSession _remote;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly Guid _generation = Guid.NewGuid();
    private readonly Dictionary<string, (HostApproval Approval, ExtensionUiRequest Request)> _approvals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (HostDialog Dialog, ExtensionUiRequest Request)> _dialogs = new(StringComparer.Ordinal);
    private readonly Task _pump;
    private string? _lastExecutionMode;
    private string? _lastUserPrompt;
    private bool _disconnected;
    private int _disposed;

    public RemoteChatSession(RemoteSession remote)
    {
        _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        var backend = ParseBackend(remote.Info.Backend);
        Backend = backend;
        BackendId = BackendCapabilities.StorageId(backend);
        BackendName = BackendCapabilities.For(backend).Name;
        Presentation = ProfileFor(backend);
        var snapshot = remote.Snapshot;
        _lastExecutionMode = snapshot.State.ExecutionMode;
        _lastUserPrompt = ExtractLastUserPrompt(snapshot.History);
        lock (_gate) SeedInteractionsLocked(snapshot);
        _pump = Task.Run(PumpAsync);
    }

    public RemoteSession Remote => _remote;
    public BackendId Backend { get; }
    public string BackendId { get; }
    public string BackendName { get; }
    public BackendPresentationProfile Presentation { get; }

    public SessionConnection Connection => _disconnected ? SessionConnection.Starting : _remote.State.Connection;
    public SessionActivity Activity => _remote.State.Activity;
    public SessionOutcome? LastOutcome => _remote.State.LastOutcome;
    public string? CurrentModel => _remote.State.Model;
    public bool CanSend => !_disconnected && _remote.State.CanSend;
    public bool CanStop => !_disconnected && _remote.State.CanStop;
    public int QueuedCount => _remote.State.QueuedCount;

    public SessionEvent.QueueChanged PendingQueue
    {
        get
        {
            var queue = _remote.State.Queue;
            var texts = queue.Select(q => q.Text).ToArray();
            var steering = queue.Select(q => q.Steering).ToArray();
            return new SessionEvent.QueueChanged(texts.Length, texts) { Steering = steering };
        }
    }

    public bool CanSendImages => _remote.State.CanSendImages;
    public bool SupportsExecutionModes => Backend == Core.BackendId.NativeCSharp;
    public string ExecutionMode => _remote.State.ExecutionMode ?? "manual";
    public string? LastUserPrompt { get { lock (_gate) return _lastUserPrompt; } }

    public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests
    {
        get
        {
            lock (_gate)
            {
                var list = new List<ExtensionUiRequest>(_approvals.Count + _dialogs.Count);
                foreach (var entry in _approvals.Values) list.Add(entry.Request);
                foreach (var entry in _dialogs.Values) list.Add(entry.Request);
                return list;
            }
        }
    }

    public ApprovalAvailability ApprovalAvailability =>
        Backend == Core.BackendId.NativeCSharp ? ApprovalAvailability.Unavailable : ApprovalAvailability.Verified;

    public string? ApprovalDiagnostic => Backend == Core.BackendId.NativeCSharp
        ? "FUMO 不使用外部审批桥；工具权限由执行模式与 Plan 只读守卫控制。"
        : null;

    public event EventHandler<SessionEvent>? Event;
    public event Action<string>? ExecutionModeChanged;
    public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived;
    public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed;
    public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification;
    public event Action<PiExtensionErrorEvent>? ExtensionError;
    public event Action<HostSessionState>? StateChanged;
    public event Action<HostSnapshot>? Resynced;
    public event Action<HostSent>? SentObserved;
    public event Action<HostApprovalClosed>? ApprovalResolved;
    public event Action<HostToolCallRequest>? ToolCallRequested;
    public event Action<HostCheckpointNotice>? CheckpointObserved;

    public Task SendAsync(string text, CancellationToken cancellationToken = default) =>
        SendCoreAsync(text, images: null, imageHashes: null, cancellationToken);

    public Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images,
        CancellationToken cancellationToken = default) =>
        SendCoreAsync(text, images, imageHashes: null, cancellationToken);

    public Task SendStructuredAsync(ChatPromptPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var hashes = payload.Parts
            .Where(p => p.Kind == ChatInputPartKind.Image)
            .Select(p => p.ContentHash)
            .ToArray();
        var imageHashes = hashes.Length == payload.Images.Count ? hashes : null;
        return SendCoreAsync(payload.Text, payload.Images, imageHashes, cancellationToken);
    }

    private async Task SendCoreAsync(string text, IReadOnlyList<ChatImage>? images,
        IReadOnlyList<string?>? imageHashes, CancellationToken cancellationToken)
    {
        var delivery = _remote.State.Busy ? HostDelivery.FollowUp : HostDelivery.Immediate;
        try
        {
            await _remote.SendAsync(text, delivery, images, cancellationToken, imageHashes).ConfigureAwait(false);
        }
        catch (HostRequestException ex) when (delivery == HostDelivery.Immediate && ex.Error == "busy")
        {
            await _remote.SendAsync(text, HostDelivery.FollowUp, images, cancellationToken, imageHashes).ConfigureAwait(false);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        _remote.StopAsync(cancellationToken);

    public async Task SetExecutionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        var state = await _remote.SetModeAsync(mode, cancellationToken).ConfigureAwait(false);
        NotifyModeIfChanged(state.ExecutionMode);
    }

    public Task<string?> GenerateTitleAsync(string userPrompt, string assistantReply, string? preferredModel,
        CancellationToken cancellationToken = default) =>
        _remote.GenerateTitleAsync(userPrompt, assistantReply, preferredModel, cancellationToken);

    public async Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        string? approvalId = null;
        string? dialogId = null;
        lock (_gate)
        {
            if (_approvals.TryGetValue(request.Id, out var a)) approvalId = a.Approval.ApprovalId;
            else if (_dialogs.TryGetValue(request.Id, out var d)) dialogId = d.Dialog.DialogId;
        }

        if (approvalId is not null)
        {
            var decision = response.Kind == PiExtensionUiResponseKind.Value &&
                           string.Equals(response.Value, CommandDirectoryApproval.SessionResponse, StringComparison.Ordinal)
                ? "approve-session"
                : response.Kind == PiExtensionUiResponseKind.Confirmation && response.Confirmed == true
                    ? "approve"
                    : "deny";
            await _remote.ApproveAsync(approvalId, decision, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (dialogId is not null)
        {
            await _remote.RespondDialogAsync(dialogId, response, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var update in _remote.Updates.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                Dispatch(update);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RaiseEvent(new SessionEvent.SessionError(SessionErrorKind.ProtocolError, ex.GetBaseException().Message, null));
        }
    }

    private void Dispatch(RemoteUpdate update)
    {
        switch (update)
        {
            case RemoteUpdate.Event e:
                if (e.Value is SessionEvent.MessageFinished { FinalMessage: { Role: MessageRole.User } user })
                {
                    var text = string.Concat(user.Blocks.OfType<TextBlock>().Select(b => b.Text)).Trim();
                    if (text.Length > 0) lock (_gate) _lastUserPrompt = text;
                }
                RaiseEvent(e.Value);
                break;

            case RemoteUpdate.State s:
                NotifyModeIfChanged(s.Value.ExecutionMode);
                StateChanged?.Invoke(s.Value);
                break;

            case RemoteUpdate.Sent sent:
                SentObserved?.Invoke(sent.Value);
                break;

            case RemoteUpdate.Approval a:
                HandleApproval(a.Value);
                break;

            case RemoteUpdate.ApprovalClosed a:
                ApprovalResolved?.Invoke(a.Value);
                CloseApproval(a.Value.ApprovalId);
                break;

            case RemoteUpdate.Dialog d:
                HandleDialog(d.Value);
                break;

            case RemoteUpdate.DialogClosed d:
                CloseDialog(d.Value.DialogId);
                break;

            case RemoteUpdate.Notice n:
                if (n.Value.Kind == "error")
                {
                    var errRaw = JsonSerializer.SerializeToElement(new { error = n.Value.Text });
                    ExtensionError?.Invoke(new PiExtensionErrorEvent(_generation, "host", "notice", n.Value.Text, errRaw));
                }
                else
                {
                    var raw = JsonSerializer.SerializeToElement(new { method = "notify", message = n.Value.Text });
                    ExtensionUiNotification?.Invoke(new PiExtensionUiRequestEvent(_generation, Guid.NewGuid().ToString("N"), "notify", raw));
                }
                break;

            case RemoteUpdate.ToolCall tc:
                ToolCallRequested?.Invoke(tc.Value);
                break;

            case RemoteUpdate.Checkpoint cp:
                CheckpointObserved?.Invoke(cp.Value);
                break;

            case RemoteUpdate.Resynced r:
                ApplyResync(r.Snapshot);
                break;

            case RemoteUpdate.Connection c:
                _disconnected = !c.Connected;
                RaiseEvent(new SessionEvent.ConnectionChanged(
                    c.Connected ? SessionConnection.Connected : SessionConnection.Starting));
                StateChanged?.Invoke(_remote.State);
                break;
        }
    }

    private bool ForThisClient(string? target) =>
        target is null || string.Equals(target, _remote.ClientName, StringComparison.Ordinal);

    private void SeedInteractionsLocked(HostSnapshot snapshot)
    {
        _approvals.Clear();
        _dialogs.Clear();
        foreach (var approval in snapshot.Approvals)
        {
            if (!ForThisClient(approval.Target)) continue;
            var req = MapApproval(approval);
            _approvals[req.Id] = (approval, req);
        }
        foreach (var dialog in snapshot.Dialogs)
        {
            if (!ForThisClient(dialog.Target)) continue;
            var req = MapDialog(dialog);
            _dialogs[req.Id] = (dialog, req);
        }
    }

    private void ApplyResync(HostSnapshot snapshot)
    {
        List<ExtensionUiRequest> closed;
        List<ExtensionUiRequest> opened;
        lock (_gate)
        {
            closed = [.. _approvals.Values.Select(x => x.Request), .. _dialogs.Values.Select(x => x.Request)];
            _lastUserPrompt = ExtractLastUserPrompt(snapshot.History);
            SeedInteractionsLocked(snapshot);
            opened = [.. _approvals.Values.Select(x => x.Request), .. _dialogs.Values.Select(x => x.Request)];
        }
        foreach (var req in closed) ExtensionUiRequestClosed?.Invoke(req);
        NotifyModeIfChanged(snapshot.State.ExecutionMode);
        Resynced?.Invoke(snapshot);
        StateChanged?.Invoke(snapshot.State);
        foreach (var req in opened) ExtensionUiRequestReceived?.Invoke(req);
    }

    private void HandleApproval(HostApproval approval)
    {
        var key = ApprovalKey(approval.ApprovalId);
        if (!ForThisClient(approval.Target))
        {
            CloseApproval(approval.ApprovalId);
            return;
        }
        ExtensionUiRequest? added = null;
        lock (_gate)
        {
            if (_approvals.ContainsKey(key)) return;
            added = MapApproval(approval);
            _approvals[key] = (approval, added);
        }
        ExtensionUiRequestReceived?.Invoke(added);
    }

    private void CloseApproval(string approvalId)
    {
        var key = ApprovalKey(approvalId);
        ExtensionUiRequest? removed = null;
        lock (_gate)
        {
            if (_approvals.Remove(key, out var entry)) removed = entry.Request;
        }
        if (removed is not null) ExtensionUiRequestClosed?.Invoke(removed);
    }

    private void HandleDialog(HostDialog dialog)
    {
        var key = DialogKey(dialog.DialogId);
        if (!ForThisClient(dialog.Target))
        {
            CloseDialog(dialog.DialogId);
            return;
        }
        ExtensionUiRequest? added = null;
        lock (_gate)
        {
            if (_dialogs.ContainsKey(key)) return;
            added = MapDialog(dialog);
            _dialogs[key] = (dialog, added);
        }
        ExtensionUiRequestReceived?.Invoke(added);
    }

    private void CloseDialog(string dialogId)
    {
        var key = DialogKey(dialogId);
        ExtensionUiRequest? removed = null;
        lock (_gate)
        {
            if (_dialogs.Remove(key, out var entry)) removed = entry.Request;
        }
        if (removed is not null) ExtensionUiRequestClosed?.Invoke(removed);
    }

    private static string ApprovalKey(string approvalId) => "approval:" + approvalId;
    private static string DialogKey(string dialogId) => "dialog:" + dialogId;

    private ExtensionUiRequest MapApproval(HostApproval approval)
    {
        JsonElement payload;
        try
        {
            using var doc = JsonDocument.Parse(approval.ArgsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (approval.AllowSession && !doc.RootElement.TryGetProperty("allowSession", out _))
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(doc.RootElement.GetRawText()) as System.Text.Json.Nodes.JsonObject
                        ?? new System.Text.Json.Nodes.JsonObject();
                    node["allowSession"] = true;
                    payload = JsonSerializer.SerializeToElement(node);
                }
                else
                {
                    payload = doc.RootElement.Clone();
                }
            }
            else
            {
                payload = FallbackApprovalPayload(approval);
            }
        }
        catch (JsonException)
        {
            payload = FallbackApprovalPayload(approval);
        }
        return new ExtensionUiRequest(_generation, ApprovalKey(approval.ApprovalId), "confirm",
            payload, DateTimeOffset.UtcNow, Timeout.InfiniteTimeSpan);
    }

    private static JsonElement FallbackApprovalPayload(HostApproval approval) =>
        JsonSerializer.SerializeToElement(new
        {
            title = approval.Summary ?? approval.ToolName,
            message = $"{approval.ToolName}\n{approval.ArgsJson}",
            toolName = approval.ToolName,
            allowSession = approval.AllowSession,
        });

    private ExtensionUiRequest MapDialog(HostDialog dialog) =>
        new(_generation, DialogKey(dialog.DialogId), dialog.Method, dialog.Payload.Clone(),
            dialog.ReceivedAt, dialog.Timeout);

    private void NotifyModeIfChanged(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        string? changed = null;
        lock (_gate)
        {
            if (!string.Equals(_lastExecutionMode, mode, StringComparison.Ordinal))
            {
                _lastExecutionMode = mode;
                changed = mode;
            }
        }
        if (changed is not null) ExecutionModeChanged?.Invoke(changed);
    }

    private void RaiseEvent(SessionEvent e) => Event?.Invoke(this, e);

    private static string? ExtractLastUserPrompt(HostHistory history)
    {
        for (var i = history.Native.Count - 1; i >= 0; i--)
        {
            var m = history.Native[i];
            if (m.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(m.Content))
                return m.Content;
        }
        var tree = HostHistoryHelper.ToSessionHistory(history);
        var branch = tree.CurrentBranchMessages;
        for (var i = branch.Count - 1; i >= 0; i--)
        {
            if (branch[i].Role != "user") continue;
            var text = string.Concat(branch[i].Content.OfType<PiTextBlock>().Select(b => b.Text)).Trim();
            if (text.Length > 0) return text;
        }
        return null;
    }

    internal static BackendId ParseBackend(string storageId) =>
        string.IsNullOrWhiteSpace(storageId) ? Core.BackendId.NativeCSharp : BackendCapabilities.Parse(storageId);

    private static BackendPresentationProfile ProfileFor(BackendId backend) => backend switch
    {
        Core.BackendId.NativeCSharp => BackendPresentationProfile.Fumo,
        Core.BackendId.Pi => BackendPresentationProfile.Pi,
        Core.BackendId.Omp => BackendPresentationProfile.Omp,
        Core.BackendId.Claude => BackendPresentationProfile.Claude,
        Core.BackendId.Codex => BackendPresentationProfile.Codex,
        Core.BackendId.Dsh => BackendPresentationProfile.Dsh,
        _ => BackendPresentationProfile.Default,
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await _pump.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        await _remote.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}

/// <summary>把 <see cref="RemoteChatSession"/> 暴露为 <see cref="ISessionCoordinator"/>。</summary>
public sealed class RemoteSessionCoordinator : ISessionCoordinator
{
    private readonly RemoteChatSession _chat;
    private readonly RemoteSession _remote;
    private readonly Guid _generation = Guid.NewGuid();
    private readonly Lock _gate = new();
    private bool _idleMaintenance;
    private string? _lastError;

    public RemoteSessionCoordinator(RemoteChatSession chat)
    {
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _remote = chat.Remote;
        _chat.StateChanged += OnStateChanged;
        _chat.Event += OnEvent;
    }

    public BackendId Backend => _chat.Backend;
    public BackendCapabilities Capabilities => BackendCapabilities.For(Backend);
    public SessionSnapshot Snapshot { get { lock (_gate) return BuildSnapshotLocked(); } }
    public event Action<SessionSnapshot>? SnapshotChanged;

    public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived
    {
        add => _chat.ExtensionUiRequestReceived += value;
        remove => _chat.ExtensionUiRequestReceived -= value;
    }

    public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed
    {
        add => _chat.ExtensionUiRequestClosed += value;
        remove => _chat.ExtensionUiRequestClosed -= value;
    }

    public event Action<PiExtensionErrorEvent>? ExtensionError
    {
        add => _chat.ExtensionError += value;
        remove => _chat.ExtensionError -= value;
    }

    public ApprovalAvailability ApprovalAvailability => _chat.ApprovalAvailability;
    public string? ApprovalDiagnostic => _chat.ApprovalDiagnostic;
    public bool IsInIdleMaintenance { get { lock (_gate) return _idleMaintenance; } }
    public bool CanSendPrompt { get { lock (_gate) return !_idleMaintenance && _chat.CanSend; } }
    public RpcProcessExit? LastProcessExit => null;

    public SessionUsageReport GetUsage()
    {
        var totals = _remote.State.Usage ?? new UsageTotals(0,
            new UsageCounter(0, 0, 0, 0), new UsageCounter(0, 0, 0, 0),
            new UsageCounter(0, 0, 0, 0), new UsageCounter(0, 0, 0, 0),
            new UsageCounter(0, 0, 0, 0));
        return new SessionUsageReport(totals, [], 0);
    }

    public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task SendPromptAsync(string message, PromptDelivery delivery = PromptDelivery.Immediate,
        TimeSpan? acknowledgementTimeout = null, CancellationToken cancellationToken = default,
        IReadOnlyList<PiPromptImage>? images = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        lock (_gate)
            if (_idleMaintenance) throw new InvalidOperationException("会话正在安全维护，未发送新请求。");
        var chatImages = images is { Count: > 0 }
            ? images.Select(i => new ChatImage(i.Data, i.MimeType)).ToArray()
            : null;
        var mapped = delivery switch
        {
            PromptDelivery.Steer => HostDelivery.Steer,
            PromptDelivery.FollowUp => HostDelivery.FollowUp,
            _ => _remote.State.Busy ? HostDelivery.FollowUp : HostDelivery.Immediate,
        };
        await _remote.SendAsync(message, mapped, chatImages, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        _remote.StopAsync(cancellationToken);

    public Task CloseAsync() => DisposeAsync().AsTask();

    public Task<RpcResponse> QueryStateAsync(CancellationToken cancellationToken = default)
    {
        var state = _remote.State;
        return Task.FromResult(new RpcResponse("host", "get_state", true, JsonSerializer.SerializeToElement(new
        {
            sessionId = _remote.Id,
            sessionFile = _remote.Snapshot.History.FilePath ?? string.Empty,
            model = new { provider = Backend == BackendId.NativeCSharp ? "fumo" : _chat.BackendId, id = state.Model ?? string.Empty },
            idle = !state.Busy,
            thinkingLevel = state.ThinkingLevel,
        }), null));
    }

    public async Task<RpcResponse> QueryAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var models = await _remote.ModelsAsync(cancellationToken).ConfigureAwait(false);
            var payload = models.Select(m => new
            {
                id = m.Id,
                name = m.Name,
                contextLength = m.ContextLength,
                reasoningLevels = m.Reasoning,
                defaultReasoningLevel = m.DefaultReasoning,
            }).ToArray();
            return new RpcResponse("host", "get_available_models", true,
                JsonSerializer.SerializeToElement(new { models = payload }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "get_available_models", false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<RpcResponse> SetModelAsync(string provider, string modelId, CancellationToken cancellationToken = default)
    {
        try
        {
            var target = string.IsNullOrWhiteSpace(provider) || Backend == BackendId.NativeCSharp ||
                         modelId.StartsWith(provider + "/", StringComparison.Ordinal)
                ? modelId
                : $"{provider}/{modelId}";
            await _remote.SetModelAsync(target, null, cancellationToken).ConfigureAwait(false);
            return new RpcResponse("host", "set_model", true,
                JsonSerializer.SerializeToElement(new { model = new { provider, id = modelId } }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "set_model", false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<RpcResponse> SetThinkingLevelAsync(string level, CancellationToken cancellationToken = default)
    {
        try
        {
            var state = await _remote.SetThinkingAsync(level, cancellationToken).ConfigureAwait(false);
            return new RpcResponse("host", "set_thinking_level", true,
                JsonSerializer.SerializeToElement(new { thinkingLevel = state.ThinkingLevel ?? level }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "set_thinking_level", false, null, ex.GetBaseException().Message);
        }
    }

    public Task<ThinkingLevelAvailability> QueryThinkingLevelsAsync(CancellationToken cancellationToken = default) =>
        _remote.ThinkingLevelsAsync(cancellationToken);

    public async Task<RpcResponse> QueryCommandsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var facts = await _remote.RuntimeAsync(cancellationToken).ConfigureAwait(false);
            var commands = new List<object>();
            if (facts.DeclaredTools is { Count: > 0 } declared)
            {
                commands.AddRange(declared.Select(name => (object)new
                {
                    name,
                    description = string.Empty,
                    source = "primitive",
                    origin = "host"
                }));
            }
            commands.AddRange(facts.ExtensionTools.Select(t => (object)new
            {
                name = t.Name,
                description = t.Description,
                source = "extension",
                origin = t.ExtensionId
            }));
            commands.AddRange(facts.Subagents.Select(a => (object)new
            {
                name = "subagent:" + a.Name,
                description = "[" + a.Mode + "] " + a.Description,
                source = "subagent",
                origin = "gateway:subagent"
            }));
            commands.AddRange(facts.Skills.Select(s => (object)new
            {
                name = "skill:" + s.Name,
                description = s.Description,
                source = "skill",
                origin = "skill"
            }));
            return new RpcResponse("host", "get_commands", true,
                JsonSerializer.SerializeToElement(new { commands }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "get_commands", false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<RpcResponse> QueryEntriesAsync(string? since = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var history = await _remote.HistoryAsync(cancellationToken).ConfigureAwait(false);
            return new RpcResponse("host", "get_entries", true, history.Entries.Clone(), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "get_entries", false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<RpcResponse> SetSessionNameAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            var info = await _remote.RenameAsync(name, userSet: true, cancellationToken).ConfigureAwait(false);
            return new RpcResponse("host", "set_session_name", true,
                JsonSerializer.SerializeToElement(new { name = info.Name }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "set_session_name", false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<RpcResponse> ForkAsync(string entryId, CancellationToken cancellationToken = default)
    {
        try
        {
            var fork = await _remote.ForkAsync(entryId, cancellationToken).ConfigureAwait(false);
            return new RpcResponse("host", "fork", true,
                JsonSerializer.SerializeToElement(new { sessionId = fork.Session.Id, parentSessionId = fork.ParentSessionId, forkEntryId = fork.ForkEntryId }), null);
        }
        catch (Exception ex)
        {
            return new RpcResponse("host", "fork", false, null, ex.GetBaseException().Message);
        }
    }

    public Task SetExecutionModeAsync(string mode, CancellationToken cancellationToken = default) =>
        _chat.SetExecutionModeAsync(mode, cancellationToken);

    public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
        CancellationToken cancellationToken = default) =>
        _chat.RespondToExtensionUiAsync(request, response, cancellationToken);

    public void RestoreHistory(SessionHistory history, bool previousRunInterrupted) { }

    public IDisposable BeginIdleMaintenance()
    {
        lock (_gate)
        {
            if (_idleMaintenance || _remote.State.Busy || _remote.State.QueuedCount > 0)
                throw new InvalidOperationException("会话未完全空闲（运行中或仍有排队消息），不能安全重启。");
            _idleMaintenance = true;
        }
        Publish();
        return new MaintenanceLease(this);
    }

    private sealed class MaintenanceLease(RemoteSessionCoordinator owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._idleMaintenance = false;
            owner.Publish();
        }
    }

    private void OnStateChanged(HostSessionState state) => Publish();

    private void OnEvent(object? sender, SessionEvent e)
    {
        if (e is SessionEvent.TurnSettled settled)
        {
            lock (_gate) _lastError = settled.Summary;
            Publish();
        }
        else if (e is SessionEvent.SessionError err)
        {
            lock (_gate) _lastError = err.Message;
            Publish();
        }
    }

    private SessionSnapshot BuildSnapshotLocked()
    {
        var s = _remote.State;
        var conn = _chat.Connection switch
        {
            SessionConnection.Connected => ConnectionState.Connected,
            SessionConnection.Starting => ConnectionState.Starting,
            SessionConnection.Faulted => ConnectionState.Faulted,
            _ => ConnectionState.Stopped,
        };
        var act = s.Activity switch
        {
            SessionActivity.Running => ActivityState.Running,
            SessionActivity.Compacting => ActivityState.Compacting,
            SessionActivity.Retrying => ActivityState.Retrying,
            SessionActivity.Cancelling => ActivityState.Cancelling,
            _ => ActivityState.Idle,
        };
        var res = s.LastOutcome switch
        {
            SessionOutcome.Completed => TaskResult.Completed,
            SessionOutcome.Failed => TaskResult.Failed,
            SessionOutcome.Interrupted => TaskResult.Interrupted,
            _ => TaskResult.Unknown,
        };
        return new SessionSnapshot(
            _generation,
            conn,
            act,
            res,
            Array.Empty<PiMessage>(),
            Array.Empty<PiToolCard>(),
            null,
            s.Queue.Select(q => q.Text).ToArray(),
            s.RecoverableQueue.ToArray(),
            _chat.PendingExtensionUiRequests,
            _lastError,
            SessionFaultKind.None,
            ApprovalAvailability,
            ApprovalDiagnostic);
    }

    private void Publish()
    {
        var handlers = SnapshotChanged;
        if (handlers is null) return;
        SessionSnapshot snapshot;
        lock (_gate) snapshot = BuildSnapshotLocked();
        foreach (var h in handlers.GetInvocationList())
        {
            try { ((Action<SessionSnapshot>)h)(snapshot); }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine($"RemoteSessionCoordinator snapshot observer failed: {error}"); }
        }
    }

    public ValueTask DisposeAsync()
    {
        _chat.StateChanged -= OnStateChanged;
        _chat.Event -= OnEvent;
        return ValueTask.CompletedTask;
    }
}

/// <summary>客户端持有的远端会话句柄（镜像 <see cref="PersistentSession"/> 成员形态，不直接打开会话或持锁）。</summary>
public sealed class RemoteAppSession : IAsyncDisposable
{
    private readonly DesktopMetadataStore _metadata;
    private SessionHistory _history;
    private SessionRecord _session;
    private ProjectRecord _project;

    public RemoteAppSession(RemoteSession remote, DesktopMetadataStore metadata)
    {
        Remote = remote ?? throw new ArgumentNullException(nameof(remote));
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        Chat = new RemoteChatSession(remote);
        Coordinator = new RemoteSessionCoordinator(Chat);
        _history = HostHistoryHelper.ToSessionHistory(remote.Snapshot.History);
        (_project, _session) = LoadRecords(remote.Info);
        Chat.Resynced += OnResynced;
    }

    public RemoteSession Remote { get; }
    public RemoteChatSession Chat { get; }
    public RemoteSessionCoordinator Coordinator { get; }
    public SessionRecord Session => _session;
    public ProjectRecord Project => _project;
    public SessionHistory History => _history;
    public string DiagnosticFilePath =>
        Remote.Snapshot.History.FilePath is { Length: > 0 } file
            ? file
            : Path.Combine(HostEndpointFile.DirectoryOf(Remote.Layout), "host.log");

    public async Task RefreshHistoryAsync(CancellationToken cancellationToken = default)
    {
        var history = await Remote.HistoryAsync(cancellationToken).ConfigureAwait(false);
        _history = HostHistoryHelper.ToSessionHistory(history);
        (_project, _session) = LoadRecords(Remote.Info);
    }

    public async Task RenameAsync(string name, CancellationToken cancellationToken = default)
    {
        var info = await Remote.RenameAsync(name, userSet: true, cancellationToken).ConfigureAwait(false);
        (_project, _session) = LoadRecords(info);
    }

    private void OnResynced(HostSnapshot snapshot)
    {
        _history = HostHistoryHelper.ToSessionHistory(snapshot.History);
        (_project, _session) = LoadRecords(snapshot.Session);
    }

    private (ProjectRecord Project, SessionRecord Session) LoadRecords(HostSessionInfo info)
    {
        var backend = RemoteChatSession.ParseBackend(info.Backend);
        var project = _metadata.TryGetProject(info.ProjectPath) ??
                      new ProjectRecord(info.ProjectId, info.ProjectPath);
        var session = _metadata.TryGetSession(info.Id) ??
                      new SessionRecord(info.Id, project.Id, Remote.Snapshot.History.FilePath, info.Name,
                          WasActive: false, LastOpened: DateTimeOffset.UtcNow, ParentSessionId: info.ParentSessionId,
                          Backend: backend);
        if (!string.Equals(session.Name, info.Name, StringComparison.Ordinal))
            session = session with { Name = info.Name };
        return (project, session);
    }

    public async ValueTask DisposeAsync()
    {
        Chat.Resynced -= OnResynced;
        await Coordinator.DisposeAsync().ConfigureAwait(false);
        await Chat.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record RemoteForkResult(RemoteAppSession Session, string ParentSessionId, string ForkEntryId);

public static class HostHistoryHelper
{
    public static SessionHistory ToSessionHistory(HostHistory history)
    {
        var tree = new SessionHistory();
        tree.ApplyEntriesResponse(history.Entries, replace: true);
        return tree;
    }
}
