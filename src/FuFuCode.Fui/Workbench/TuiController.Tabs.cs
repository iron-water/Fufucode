using System.Globalization;
using System.Text;
using System.Threading.Channels;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal const string ExitDialogId = "exit-while-running";

    private sealed class SessionTab
    {
        public required string TabId { get; init; }
        public required ITuiSession Session { get; set; }
        public required List<TuiLine> Lines { get; set; }
        public required List<string?> LineSources { get; set; }
        public required Dictionary<string, int> Indices { get; set; }
        public required Dictionary<int, StringBuilder> Deltas { get; set; }
        public required Dictionary<int, string> ToolOverrides { get; set; }
        public required List<TuiEvent.Approval> Approvals { get; set; }
        public required Queue<TuiEvent.DialogRequest> PendingExtensionDialogs { get; set; }
        public string? PaintedApproval { get; set; }
        public string? AnsweredApproval { get; set; }
        public bool CanApprove { get; set; }
        public bool ApprovalFocusChanged { get; set; }
        public bool Stopping { get; set; }
        public string Status { get; set; } = "就绪";
        public bool Busy { get; set; }
        public long? BusySince { get; set; }
        public TimeSpan? LastTurnDuration { get; set; }
        public FuiTokenSpeedTracker TokenSpeed { get; set; } = new();
        public int Scroll { get; set; }
        public int UnseenLines { get; set; }
        public int? ScrollTarget { get; set; }
        public string? LiveThinkingLine { get; set; }
        public string? LiveWorkingLabel { get; set; }
        public required List<FuiQueueEntry> QueuedEntries { get; set; }
        public required List<FuiBackgroundCommand> BackgroundCommands { get; set; }
        public required List<FileAttachment> Attachments { get; set; }
        public required Dictionary<string, FileAttachment> DetachedAtomFiles { get; set; }
        public ComposerDraftState? Draft { get; set; }
        public long SavedDraftRevision { get; set; }
        public FuiAgentActivitySnapshot AgentActivity { get; set; } = FuiAgentActivitySnapshot.Empty;
        public Submission? Send { get; set; }
        public ComposerDraftState? PendingSendDraft { get; set; }
        public Task? Stop { get; set; }
        public Task? Reply { get; set; }
        public Task? BusyPrompt { get; set; }
        public BusyPromptProgress? BusyPromptProgress { get; set; }
        public CancellationTokenSource? BusyPromptCts { get; set; }
        public FuiEnterAction BusyPromptAction { get; set; }
        public long BusyPromptRevision { get; set; }
        public FileAttachment[] BusyPromptFiles { get; set; } = [];
        public string? BusyPromptHistoryText { get; set; }
        public Task<(bool ClosePickerOnSuccess, NativeSubagentControlResult Result)>? SubagentControlTask { get; set; }
        public string? LastFoldedPasteToken { get; set; }
        public bool PendingAutoTitle { get; set; }

        public bool IsRunning => Busy || Approvals.Count > 0 || Send is not null || QueuedEntries.Count > 0;
    }

    private readonly List<SessionTab> _tabs = [];
    private readonly List<Task> _closingTabs = [];
    private int _activeTabIndex;
    private int _tabSequence = 1;
    private bool _drainingBackgroundTab;
    private bool _stopOnExit;

    internal int TabCount => _tabs.Count;
    internal int ActiveTabIndex => _activeTabIndex;
    internal bool StopOnExit => _stopOnExit;

    internal IReadOnlyList<ChannelReader<TuiEvent>> AllSessionEvents
    {
        get
        {
            if (_tabs.Count <= 1) return [_active.Events];
            var readers = new ChannelReader<TuiEvent>[_tabs.Count];
            for (var i = 0; i < _tabs.Count; i++)
                readers[i] = i == _activeTabIndex ? _active.Events : _tabs[i].Session.Events;
            return readers;
        }
    }

    internal bool HasPendingSessionEvents
    {
        get
        {
            if (_active.Events.TryPeek(out _)) return true;
            for (var i = 0; i < _tabs.Count; i++)
                if (i != _activeTabIndex && _tabs[i].Session.Events.TryPeek(out _))
                    return true;
            return false;
        }
    }

    private bool HasBackgroundTabWork
    {
        get
        {
            if (_closingTabs.Count > 0) return true;
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (i == _activeTabIndex) continue;
                var tab = _tabs[i];
                if (tab.Send is not null || tab.Stop is not null || tab.Reply is not null ||
                    tab.BusyPrompt is not null || tab.SubagentControlTask is not null)
                    return true;
            }
            return false;
        }
    }

    private void InitTabs()
    {
        _tabs.Clear();
        _tabs.Add(new SessionTab
        {
            TabId = "t1",
            Session = _active,
            Lines = _lines,
            LineSources = _lineSources,
            Indices = _indices,
            Deltas = _deltas,
            ToolOverrides = _toolOverrides,
            Approvals = _approvals,
            PendingExtensionDialogs = _pendingExtensionDialogs,
            Status = _status,
            QueuedEntries = _queuedEntries,
            BackgroundCommands = _backgroundCommands,
            Attachments = _attachments,
            DetachedAtomFiles = _detachedAtomFiles,
            AgentActivity = _agentActivity,
            TokenSpeed = _tokenSpeed
        });
        _activeTabIndex = 0;
    }

    private void SaveActiveTab(bool saveDraft)
    {
        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count) return;
        var tab = _tabs[_activeTabIndex];
        tab.Session = _active;
        tab.Lines = _lines;
        tab.LineSources = _lineSources;
        tab.Indices = _indices;
        tab.Deltas = _deltas;
        tab.ToolOverrides = _toolOverrides;
        tab.Approvals = _approvals;
        tab.PendingExtensionDialogs = _pendingExtensionDialogs;
        tab.PaintedApproval = _paintedApproval;
        tab.AnsweredApproval = _answeredApproval;
        tab.CanApprove = _canApprove;
        tab.ApprovalFocusChanged = _approvalFocusChanged;
        tab.Stopping = _stopping;
        tab.Status = _status;
        tab.Busy = _busy;
        tab.BusySince = _busySince;
        tab.LastTurnDuration = _lastTurnDuration;
        tab.TokenSpeed = _tokenSpeed;
        tab.Scroll = _scroll;
        tab.UnseenLines = _unseenLines;
        tab.ScrollTarget = _scrollTarget;
        tab.LiveThinkingLine = _liveThinkingLine;
        tab.LiveWorkingLabel = _liveWorkingLabel;
        tab.QueuedEntries = _queuedEntries;
        tab.BackgroundCommands = _backgroundCommands;
        tab.Attachments = _attachments;
        tab.DetachedAtomFiles = _detachedAtomFiles;
        tab.AgentActivity = _agentActivity;
        tab.Send = _send;
        tab.PendingSendDraft = _pendingSendDraft;
        tab.Stop = _stop;
        tab.Reply = _reply;
        tab.BusyPrompt = _busyPrompt;
        tab.BusyPromptProgress = _busyPromptProgress;
        tab.BusyPromptCts = _busyPromptCts;
        tab.BusyPromptAction = _busyPromptAction;
        tab.BusyPromptRevision = _busyPromptRevision;
        tab.BusyPromptFiles = _busyPromptFiles;
        tab.BusyPromptHistoryText = _busyPromptHistoryText;
        tab.SubagentControlTask = _subagentControlTask;
        tab.LastFoldedPasteToken = _lastFoldedPasteToken;
        tab.PendingAutoTitle = _pendingAutoTitle;
        if (saveDraft)
        {
            tab.Draft = _composer.Text.Length == 0 && !_composer.HasAtoms ? null : _composer.ExportDraft();
            tab.SavedDraftRevision = _composer.Revision;
        }
    }

    private void LoadTab(SessionTab tab, bool loadDraft)
    {
        _active = tab.Session;
        _lines = tab.Lines;
        _lineSources = tab.LineSources;
        _indices = tab.Indices;
        _deltas = tab.Deltas;
        _toolOverrides = tab.ToolOverrides;
        _approvals = tab.Approvals;
        _pendingExtensionDialogs = tab.PendingExtensionDialogs;
        _paintedApproval = tab.PaintedApproval;
        _answeredApproval = tab.AnsweredApproval;
        _canApprove = tab.CanApprove;
        _approvalFocusChanged = tab.ApprovalFocusChanged;
        _stopping = tab.Stopping;
        _status = tab.Status;
        _busy = tab.Busy;
        _busySince = tab.BusySince;
        _lastTurnDuration = tab.LastTurnDuration;
        _tokenSpeed = tab.TokenSpeed;
        _scroll = tab.Scroll;
        _unseenLines = tab.UnseenLines;
        _scrollTarget = tab.ScrollTarget;
        _liveThinkingLine = tab.LiveThinkingLine;
        _liveWorkingLabel = tab.LiveWorkingLabel;
        _queuedEntries = tab.QueuedEntries;
        _backgroundCommands = tab.BackgroundCommands;
        _attachments = tab.Attachments;
        _detachedAtomFiles = tab.DetachedAtomFiles;
        _agentActivity = tab.AgentActivity;
        _send = tab.Send;
        _pendingSendDraft = tab.PendingSendDraft;
        _stop = tab.Stop;
        _reply = tab.Reply;
        _busyPrompt = tab.BusyPrompt;
        _busyPromptProgress = tab.BusyPromptProgress;
        _busyPromptCts = tab.BusyPromptCts;
        _busyPromptAction = tab.BusyPromptAction;
        _busyPromptRevision = tab.BusyPromptRevision;
        _busyPromptFiles = tab.BusyPromptFiles;
        _busyPromptHistoryText = tab.BusyPromptHistoryText;
        _subagentControlTask = tab.SubagentControlTask;
        _lastFoldedPasteToken = tab.LastFoldedPasteToken;
        _pendingAutoTitle = tab.PendingAutoTitle;
        if (loadDraft)
        {
            _composer.Clear();
            if (tab.Draft is { } saved)
                _composer.ImportDraft(saved);
            _composer.SyncSessionRefFloor(Composer.ScanMaxSessionRefId(_lines));
        }
    }

    private void DrainBackgroundTabs()
    {
        PruneClosingTabs();
        if (_tabs.Count <= 1) return;
        var foregroundIndex = _activeTabIndex;
        var needsAny = false;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i == foregroundIndex) continue;
            var candidate = _tabs[i];
            if (candidate.Session.Events.TryPeek(out _) ||
                candidate.Send is { Acknowledged.IsCompleted: true } ||
                candidate.BusyPrompt is { IsCompleted: true } ||
                candidate.SubagentControlTask is { IsCompleted: true } ||
                candidate.Stop is { IsCompleted: true } ||
                candidate.Reply is { IsCompleted: true })
            {
                needsAny = true;
                break;
            }
        }
        if (!needsAny) return;

        SaveActiveTab(saveDraft: false);
        _drainingBackgroundTab = true;
        try
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (i == foregroundIndex) continue;
                var tab = _tabs[i];
                if (!tab.Session.Events.TryPeek(out _) &&
                    tab.Send is not { Acknowledged.IsCompleted: true } &&
                    tab.BusyPrompt is not { IsCompleted: true } &&
                    tab.SubagentControlTask is not { IsCompleted: true } &&
                    tab.Stop is not { IsCompleted: true } &&
                    tab.Reply is not { IsCompleted: true })
                    continue;
                _activeTabIndex = i;
                LoadTab(tab, loadDraft: false);
                DrainActiveSessionEvents();
                ObserveSend();
                ObserveBusyPrompt();
                ObserveSubagentControl();
                Observe(ref _stop, () => { _stopping = false; _status = "停止失败"; });
                Observe(ref _reply, () => _answeredApproval = null);
                SaveActiveTab(saveDraft: false);
            }
        }
        finally
        {
            _drainingBackgroundTab = false;
            _activeTabIndex = foregroundIndex;
            LoadTab(_tabs[foregroundIndex], loadDraft: false);
        }
    }

    private void PruneClosingTabs()
    {
        for (var i = _closingTabs.Count - 1; i >= 0; i--)
        {
            var closing = _closingTabs[i];
            if (!closing.IsCompleted) continue;
            _closingTabs.RemoveAt(i);
            _ = closing.Exception;
        }
    }

    private bool SwitchToTab(int index)
    {
        if (index < 0 || index >= _tabs.Count) return false;
        if (index == _activeTabIndex) return true;
        var prior = _active;
        SaveActiveTab(saveDraft: true);
        (prior as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
        if (_dialog is { IsExtensionDialog: true })
        {
            // Keep extension dialogs attached to their owning tab by leaving them closed on switch;
            // pending ones remain in the tab's queue.
            _dialog = null;
        }
        else if (_dialog is not null)
        {
            CloseDialog(invokeCancel: true);
        }
        ClosePicker();
        CloseCompletion();
        _inlineEdit = null;
        _transcriptSelection = null;
        _selectingTranscript = false;
        ResetWheelGestures();
        DetachExtensionInteraction(prior);

        _activeTabIndex = index;
        LoadTab(_tabs[index], loadDraft: true);
        _files = null;
        _paintedApproval = null;
        _canApprove = false;
        if (_approvals.Count > 0) _approvalFocusChanged = true;
        if (_scroll == 0) _unseenLines = 0;
        MarkUserScrollChanged();
        _transcriptGeneration++;
        _sidePanelScroll = 0;
        _rightPanelScroll = 0;
        _sidebarChangesReport = null;
        ResetSidebarContextState();
        AttachExtensionInteraction(_active);
        if (_active is IFuiTabSession focusedTab) focusedTab.NotifyFocused();
        TryPumpPendingExtensionDialog();
        Dirty = true;
        return true;
    }

    private SessionTab CreateTabState(ITuiSession session, string tabId)
    {
        var lines = new List<TuiLine>(session.History);
        var sources = HistorySources(session).ToList();
        var activity = FuiAgentActivitySnapshot.Empty;
        if (session is IFuiSubagentControlSession control)
        {
            try
            {
                var jobs = control.ListSubagentJobs();
                if (jobs.Count > 0) activity = new FuiAgentActivityTracker().Seed(jobs);
            }
            catch { }
        }
        return new SessionTab
        {
            TabId = tabId,
            Session = session,
            Lines = lines,
            LineSources = sources,
            Indices = new(StringComparer.Ordinal),
            Deltas = [],
            ToolOverrides = [],
            Approvals = [],
            PendingExtensionDialogs = new(),
            QueuedEntries = [],
            BackgroundCommands = [],
            Attachments = [],
            DetachedAtomFiles = new(StringComparer.Ordinal),
            AgentActivity = activity
        };
    }

    private void AddAndActivateTab(ITuiSession session, string tabId)
    {
        var tab = CreateTabState(session, tabId);
        _tabs.Add(tab);
        SwitchToTab(_tabs.Count - 1);
    }

    internal string NextControllerTabId() => "t" + (++_tabSequence).ToString(CultureInfo.InvariantCulture);

    internal void OpenTabSession(ITuiSession session, string? tabId = null) =>
        AddAndActivateTab(session, string.IsNullOrWhiteSpace(tabId) ? NextControllerTabId() : tabId);

    private void RunTabCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenTabPicker();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";
        switch (verb)
        {
            case "clone" or "dup" or "same" or "+":
                StartCloneTab();
                return;
            case "new" or "open":
                StartOpenTab(rest.Length == 0 ? null : rest);
                return;
            case "close" or "x":
                CloseActiveTab();
                return;
            case "next" or "n":
                if (_tabs.Count > 1) SwitchToTab((_activeTabIndex + 1) % _tabs.Count);
                return;
            case "prev" or "p":
                if (_tabs.Count > 1) SwitchToTab((_activeTabIndex - 1 + _tabs.Count) % _tabs.Count);
                return;
        }
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var oneBased))
        {
            if (oneBased >= 1 && oneBased <= _tabs.Count) SwitchToTab(oneBased - 1);
            else Error($"标签 {oneBased} 不存在（共 {_tabs.Count} 个）。");
            return;
        }
        StartOpenTab(trimmed);
    }

    private void OpenTabPicker()
    {
        var choices = new List<FuiChoice>(_tabs.Count + 3);
        var infos = BuildTabInfosCore();
        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            var badges = new List<string>(4);
            if (info.Active) badges.Add("当前");
            if (info.HasApproval) badges.Add("待审批");
            else if (info.Busy) badges.Add("运行中");
            if (info.UnseenCount > 0) badges.Add($"+{info.UnseenCount}");
            var shortId = ShortSessionId(info.SessionId);
            if (shortId.Length > 0) badges.Add("#" + shortId);
            choices.Add(new($"tab:{i}", $"{info.Number}  {info.Label}", string.Join(" · ", badges)));
        }
        if (_active is IFuiTabSession)
        {
            choices.Add(new("action:clone", "+ 同会话新建标签"));
            choices.Add(new("action:new", "+ 新建空白标签"));
        }
        if (_tabs.Count > 1)
            choices.Add(new("action:close", "× 关闭当前标签"));
        OpenPicker("tab", "标签页", choices, options: new(PreserveOrder: true), selectedValue: $"tab:{_activeTabIndex}");
    }

    private void ApplyTabPickerChoice(string value)
    {
        if (value == "action:clone") { StartCloneTab(); return; }
        if (value == "action:new") { StartOpenTab(null); return; }
        if (value == "action:close") { CloseActiveTab(); return; }
        if (value.StartsWith("tab:", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            SwitchToTab(idx);
        }
    }

    private bool HandleTabBarAction(string? action)
    {
        if (string.IsNullOrEmpty(action) || !action.StartsWith("tab:", StringComparison.Ordinal))
            return false;
        var key = action["tab:".Length..];
        if (key == "clone") { StartCloneTab(); return true; }
        if (key == "new") { StartOpenTab(null); return true; }
        if (key == "close") { CloseActiveTab(); return true; }
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            SwitchToTab(idx);
            return true;
        }
        return false;
    }

    private bool TryHandleTabShortcutKey(ConsoleKeyInfo key)
    {
        if (_tabs.Count <= 1 || _picker is not null || _dialog is not null) return false;
        if (!key.Modifiers.HasFlag(ConsoleModifiers.Alt) ||
            key.Modifiers.HasFlag(ConsoleModifiers.Control) ||
            key.Modifiers.HasFlag(ConsoleModifiers.Shift))
            return false;
        if (key.Key is >= ConsoleKey.D1 and <= ConsoleKey.D9)
        {
            var idx = key.Key - ConsoleKey.D1;
            if (idx < _tabs.Count)
            {
                SwitchToTab(idx);
                return true;
            }
        }
        return false;
    }

    private void StartCloneTab()
    {
        if (_active is not IFuiTabSession tabs)
        {
            Error("当前会话不支持多标签。");
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var tabId = NextControllerTabId();
        Begin("tab", async ct => new Result(NewTab: await tabs.CloneTabAsync(tabId, ct), NewTabId: tabId), cancellable: true);
    }

    private void StartOpenTab(string? sessionId)
    {
        if (_active is not IFuiTabSession tabs)
        {
            Error("当前会话不支持多标签。");
            return;
        }
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        var tabId = NextControllerTabId();
        Begin("tab", async ct => new Result(NewTab: await tabs.OpenTabAsync(tabId, sessionId, ct), NewTabId: tabId), cancellable: true);
    }

    internal void CloseActiveTab()
    {
        if (_tabs.Count <= 1)
        {
            RequestExit();
            return;
        }
        CancelPendingBusyPrompt();
        var closingSession = _active;
        (_active as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
        if (_dialog is not null) CloseDialog(invokeCancel: false);
        ClosePicker();
        CloseCompletion();
        _inlineEdit = null;
        _transcriptSelection = null;
        _selectingTranscript = false;
        DetachExtensionInteraction(closingSession);

        var removedIndex = _activeTabIndex;
        _tabs.RemoveAt(removedIndex);
        var nextIndex = Math.Min(removedIndex, _tabs.Count - 1);
        _activeTabIndex = nextIndex;
        LoadTab(_tabs[nextIndex], loadDraft: true);
        _files = null;
        _paintedApproval = null;
        _canApprove = false;
        if (_approvals.Count > 0) _approvalFocusChanged = true;
        if (_scroll == 0) _unseenLines = 0;
        MarkUserScrollChanged();
        _transcriptGeneration++;
        _sidePanelScroll = 0;
        _rightPanelScroll = 0;
        _sidebarChangesReport = null;
        ResetSidebarContextState();
        AttachExtensionInteraction(_active);
        if (_active is IFuiTabSession focusedTab) focusedTab.NotifyFocused();
        TryPumpPendingExtensionDialog();
        _closingTabs.Add(Invoke(() => closingSession.DisposeAsync().AsTask()));
        Dirty = true;
    }

    private IReadOnlyList<FuiTabInfo>? BuildTabInfos() =>
        _tabs.Count <= 1 ? null : BuildTabInfosCore();

    private List<FuiTabInfo> BuildTabInfosCore()
    {
        var list = new List<FuiTabInfo>(_tabs.Count);
        for (var i = 0; i < _tabs.Count; i++)
        {
            var isActive = i == _activeTabIndex;
            var session = isActive ? _active : _tabs[i].Session;
            var busy = isActive ? _busy : _tabs[i].Busy;
            var hasApproval = isActive ? _approvals.Count > 0 : _tabs[i].Approvals.Count > 0;
            var unseen = isActive ? 0 : _tabs[i].UnseenLines;
            var rawTitle = (session as IFuiStatusProvider)?.SessionTitle ??
                           (session as IFuiSessionTitleSession)?.SessionTitle;
            var label = !string.IsNullOrWhiteSpace(rawTitle)
                ? TerminalText.SingleLine(rawTitle).Trim()
                : ShortSessionId(session.Id);
            if (label.Length == 0) label = "会话";
            list.Add(new(i + 1, session.Id, label, isActive, busy, hasApproval, unseen));
        }
        return list;
    }

    private static string ShortSessionId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var clean = TerminalText.Clean(id).Trim();
        return clean.Length <= 8 ? clean : clean[..8];
    }

    private bool AnyTabRunning()
    {
        if (_busy || _approvals.Count > 0 || _send is not null || _queuedEntries.Count > 0)
            return true;
        for (var i = 0; i < _tabs.Count; i++)
            if (i != _activeTabIndex && _tabs[i].IsRunning)
                return true;
        return false;
    }

    private void RequestExit()
    {
        if (!AnyTabRunning())
        {
            _stopOnExit = false;
            Exiting = true;
            return;
        }
        switch (_settings.ExitWhileRunning)
        {
            case "background":
                _stopOnExit = false;
                Exiting = true;
                return;
            case "stop":
                _stopOnExit = true;
                Exiting = true;
                return;
            default:
                if (_dialog?.Id == ExitDialogId) return;
                OpenDialog(new FuiDialog(
                    ExitDialogId,
                    "运行中任务",
                    [
                        FuiDialogField.Radio("policy", "退出时",
                        [
                            new("background", "后台继续"),
                            new("stop", "停止任务")
                        ], 0)
                    ],
                    [
                        new("ok", "确定", Primary: true),
                        new("cancel", "取消")
                    ],
                    onSubmit: (buttonId, dlg) =>
                    {
                        if (buttonId != "ok") return;
                        var choice = dlg.FindField("policy")?.SelectedOptionValue == "stop" ? "stop" : "background";
                        ApplySettings(_settings with { ExitWhileRunning = choice }, null);
                        _stopOnExit = choice == "stop";
                        Exiting = true;
                    }));
                return;
        }
    }

    private IEnumerable<ITuiSession> RunningSessionsForExitStop()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if ((_busy || _approvals.Count > 0 || _send is not null || _queuedEntries.Count > 0) && seen.Add(_active.Id))
            yield return _active;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i == _activeTabIndex) continue;
            var tab = _tabs[i];
            if (tab.IsRunning && seen.Add(tab.Session.Id))
                yield return tab.Session;
        }
    }

    private async Task DisposeAllTabsAsync()
    {
        if (_stopOnExit)
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var stopTasks = RunningSessionsForExitStop()
                .Select(s => Invoke(() => s.StopAsync(stopCts.Token)))
                .ToArray();
            if (stopTasks.Length > 0)
            {
                try { await Task.WhenAll(stopTasks).ConfigureAwait(false); }
                catch { }
            }
        }
        var disposed = new HashSet<ITuiSession>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.BusyPromptCts is { } cts && !ReferenceEquals(cts, _busyPromptCts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
                tab.BusyPromptCts = null;
            }
            if (i != _activeTabIndex && tab.Draft is { Text.Length: > 0 } draft)
                (tab.Session as IFuiSessionSyncSession)?.SavePersistedDraft(draft.Text);
            if (disposed.Add(tab.Session))
                await tab.Session.DisposeAsync().ConfigureAwait(false);
        }
        if (disposed.Add(_active))
            await _active.DisposeAsync().ConfigureAwait(false);
        if (_closingTabs.Count > 0)
        {
            try { await Task.WhenAll(_closingTabs).ConfigureAwait(false); }
            catch { }
            _closingTabs.Clear();
        }
    }
}
