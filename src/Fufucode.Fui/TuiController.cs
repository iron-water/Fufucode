using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core.Hosting;
using Fufucode.Core.Reading;

namespace Fufucode.Fui;

// Only the terminal loop mutates view state. Backend callbacks and commands never write to the screen.
internal sealed partial class TuiController
{
    internal static string KeyHelp => KeyHelpFor(FuiSettings.Default);

    internal static string KeyHelpFor(FuiSettings settings) =>
        FuiEnterProfiles.Help(settings.EnterScheme) + " · Alt+Enter / Ctrl+J 换行 · ↑↓ 历史 · PgUp/PgDn 滚动\n" +
        "Esc 清选择 / 关闭候选 / 停止 · Ctrl+C 复制选区 / 停止 / 清空 / 退出 · Ctrl+D 退出\n" +
        "Ctrl+A 全选 · Shift+方向/Home/End/PgUp/PgDn 扩选 · Ctrl+X 剪切 · Ctrl+V/Shift+Insert 粘贴\n" +
        "Ctrl+Space 本地词补全 · :smile: Emoji 短码 · /settings vim 切换 Insert/Normal\n" +
        "Vim Normal：h/j/k/l · 0/$ · w/b · x · dd · yy/p · u · i/a/o · Esc\n" +
        "Ctrl+P 命令 · Tab 补全 /命令 或 @文件 · Alt+V 粘贴图片 · Ctrl+R 输入历史 · Ctrl+F 搜索\n" +
        "Shift+Tab 切换权限：请求编辑 → 自动批准 → 完全访问\n" +
        "Ctrl+Z 撤销 · Ctrl+Shift+Z / Alt+Z 重做 · Ctrl+Y / Alt+Y 粘贴 / 轮换删除\n" +
        "Ctrl+U / Ctrl+K / Ctrl+W 删除至行首 / 行尾 / 前一词\n审批：F2 允许 · F3 / Esc 拒绝 · F4 本会话允许在此启动命令";

    private readonly CancellationToken token;
    private readonly (FuiInputHistoryStore? History, Composer Composer) _editor;
    private FuiInputHistoryStore? _inputHistory => _editor.History;
    private Composer _composer => _editor.Composer;
    private readonly FuiSettingsStore _settingsStore;
    private FuiSettings _settings;
    private string? _previewBorderColor;
    private readonly FuiTerminalDetection _terminal;
    private readonly FuiTerminalRuntimeState? _terminalState;
    private readonly Action<FuiSettings, string, string>? _notification;
    private readonly Action<string, bool>? _soundPlayer;
    private readonly Dictionary<FuiNotificationEventKind, long> _lastSoundTickByKind = [];
    private readonly Action<string>? _osc52Copy;
    private readonly Action? _wake;
    private readonly Func<double> _clock;
    private List<TuiLine> _lines;
    private List<string?> _lineSources;
    private readonly IFuiClipboard _clipboard;
    private Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private Dictionary<int, StringBuilder> _deltas = [];
    private List<TuiEvent.Approval> _approvals = [];
    private string? _paintedApproval, _answeredApproval;
    private bool _canApprove, _approvalFocusChanged, _stopping;
    private string _status = "就绪";
    private bool _busy;
    private long? _busySince;
    private TimeSpan? _lastTurnDuration;
    private FuiTokenSpeedTracker _tokenSpeed = new();
    private int _scroll;
    private readonly TranscriptWheel _transcriptWheel = new();
    private readonly TranscriptWheel _leftSidebarWheel = new();
    private readonly TranscriptWheel _rightSidebarWheel = new();
    private bool _scrollAnchorRequested;
    private int? _scrollAnchorRow;
    private bool _userScrollChanged;
    private FuiTranscriptSelection? _transcriptSelection;
    private bool _selectingTranscript;
    private bool _composerMarkdownPreview;
    private int _composerPreviewScroll;
    private PickerControlHit? _draggingPickerSlider;
    private bool _draggingPickerScrollbar;
    private bool _draggingTranscriptScrollbar;
    private bool _draggingComposerResize;
    private int _composerResizeStartRow;
    private int _composerResizeStartMaxRows;
    private long _lastClickTicks;
    private int _lastClickRow = -1;
    private int _lastClickCol = -1;
    private int _clickStreak;
    private string? _liveThinkingLine;
    private string? _liveWorkingLabel;
    private string _planDockMode;
    private List<FuiQueueEntry> _queuedEntries = [];
    private List<FuiBackgroundCommand> _backgroundCommands = [];
    private readonly object _shellDockGate = new();
    private string? _shellDockCommand;
    private DateTimeOffset _shellDockStartedAt;
    private bool _shellDockIncludeInContext;
    private readonly List<string> _shellDockLines = [];
    private volatile bool _shellDockDirty;
    private sealed record Submission(Task Acknowledged, long DraftRevision, FileAttachment[] Files,
        string? HistoryText = null);
    private sealed class BusyPromptProgress
    {
        public int SentCount;
        public string[] RemainingSegments = [];
    }
    private Submission? _send;
    private ComposerDraftState? _pendingSendDraft;
    private ComposerDraftState? _busyPromptDraft;
    private readonly PasteCacheStore _pasteCache;
    private string? _lastFoldedPasteToken;
    private long _lastClipboardHintMs;
    private Task? _stop, _reply, _busyPrompt;
    private BusyPromptProgress? _busyPromptProgress;
    private CancellationTokenSource? _busyPromptCts;
    private FuiEnterAction _busyPromptAction;
    private long _busyPromptRevision;
    private FileAttachment[] _busyPromptFiles = [];
    private string? _busyPromptHistoryText;
    private ITuiSession _active;
    private readonly string? _checkpointsMode;

    internal TuiController(ITuiSession session, CancellationToken token, string? dataRoot = null,
        FuiSettingsStore? settings = null, IFuiClipboard? clipboard = null, FuiTerminalDetection? terminal = null,
        FuiTerminalRuntimeState? terminalState = null,
        Action<FuiSettings, string, string>? notification = null,
        Action<string>? osc52Copy = null,
        Action? wake = null,
        Func<double>? clock = null,
        Action<string, bool>? soundPlayer = null,
        string? checkpointsMode = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.token = token;
        _dataRoot = dataRoot;
        _checkpointsMode = checkpointsMode;
        _pasteCache = new PasteCacheStore(dataRoot);
        _settingsStore = settings ?? FuiSettingsStore.CreateEphemeral();
        _settings = _settingsStore.Current;
        _editor = CreateEditor(_settings, dataRoot, _pasteCache, session);
        _terminal = terminal ?? FuiTerminalDetector.DetectCurrent();
        _terminalState = terminalState;
        _notification = notification;
        _soundPlayer = soundPlayer;
        _osc52Copy = osc52Copy;
        _wake = wake;
        _clock = clock ?? TranscriptWheel.NowMs;
        _lines = InitialLines(session, settings);
        _lineSources = InitialSources(session, settings);
        _clipboard = clipboard ?? WindowsTextClipboard.Instance;
        _planDockMode = _settings.PlanDockMode;
        _expandTools = _settings.ExpandTools;
        _detailedTools = string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _showThinking = _settings.ShowThinking;
        InitNavigationSettings(_settings);
        _active = session;
        SeedAgentActivityFromSession(session);
        AttachExtensionInteraction(session);
        InitTabs();
        CheckHostElevationMismatch();
    }

    public bool Dirty { get; private set; } = true;
    public bool Exiting { get; private set; }
    internal FuiRelaunchRequest? PendingRelaunch { get; private set; }
    public bool NeedsAnimation =>
        _busy || _shellDockCommand is not null || _backgroundCommands.Count > 0 ||
        _approvals.Count > 0 || _dialog is { IsExtensionDialog: true };
    internal ChannelReader<TuiEvent> ActiveEvents => _active.Events;
    internal bool HasPendingBackgroundWork =>
        _job is not null || _send is not null || _stop is not null || _reply is not null ||
        _busyPrompt is not null || _subagentControlTask is not null || _sidebarChangesTask is not null ||
        _sidebarContextTask is not null || _autoTitleTask is not null || _remoteImageDirty || _shellDockDirty || HasBackgroundTabWork;
    internal FuiTranscriptSelection? TranscriptSelection => _transcriptSelection;
    internal string PlanDockMode => _planDockMode;

    private bool HasScrollLockSelection =>
        _selectingTranscript ||
        (_transcriptSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel));

    private bool ShouldPreserveTranscriptViewport => _scroll > 0 || HasScrollLockSelection;

    private int? ActiveSelectionAnchorRow =>
        _transcriptSelection is { } sel
            ? Math.Min(sel.AnchorRow, sel.HeadRow)
            : null;

    private void MarkUserScrollChanged()
    {
        _userScrollChanged = true;
        _scrollAnchorRequested = false;
        _scrollAnchorRow = null;
    }

    internal void RequestScrollAnchor(int? screenRow = null)
    {
        if (!ShouldPreserveTranscriptViewport && screenRow is null) return;
        _userScrollChanged = false;
        _scrollAnchorRequested = true;
        if (screenRow is not null) _scrollAnchorRow = screenRow;
    }

    internal bool TakeScrollAnchorRequest(out int? screenRow)
    {
        if (_scrollAnchorRequested)
        {
            _scrollAnchorRequested = false;
            _userScrollChanged = false;
            screenRow = _scrollAnchorRow;
            _scrollAnchorRow = null;
            return true;
        }
        if (_userScrollChanged)
        {
            _userScrollChanged = false;
            screenRow = null;
            return false;
        }
        if (ShouldPreserveTranscriptViewport)
        {
            screenRow = HasScrollLockSelection ? ActiveSelectionAnchorRow : null;
            return true;
        }
        screenRow = null;
        return false;
    }

    private void ResetWheelGestures()
    {
        _transcriptWheel.Reset();
        _leftSidebarWheel.Reset();
        _rightSidebarWheel.Reset();
    }

    private static string?[] HistorySources(ITuiSession session)
    {
        var stored = session.HistorySources;
        return Enumerable.Range(0, session.History.Count)
            .Select(i => i < stored.Count ? stored[i] : null)
            .ToArray();
    }

    public TuiView View()
    {
        var statusProvider = _active as IFuiStatusProvider;
        var planSnapshot = CurrentPlan;
        FuiShellDock? shellDock = null;
        lock (_shellDockGate)
        {
            if (_shellDockCommand is not null)
                shellDock = new(_shellDockCommand, _shellDockStartedAt, [.. _shellDockLines], _shellDockIncludeInContext);
        }
        return new(_active.Project, _active.Id, _active.Model ?? "未配置模型", StatusText, _lines,
        _composer.Text, _composer.Cursor, _scroll, _approvals.FirstOrDefault()?.Text,
        _busy, Overlay(), _expandTools, _showThinking,
        _attachments.Count == 0 ? null : [.. _attachments], _settings.CompactCards, _settings.MouseWheel,
        _settings.Theme, FuiTerminalDetector.HyperlinksEnabled(_settings, _terminal), StatusSegments(), CommandKeyHint,
        ResolveProjectImage, _composer.SelectionStart, _composer.SelectionEnd, _composer.ModeLabel,
        _settings.ComposerShape, _settings.ShowWelcome, statusProvider?.ThinkingLevel,
        statusProvider?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode,
        statusProvider?.ContextWindow ?? _sidebarContextInfo?.ContextWindow ?? _sidebarContextInfo?.Round?.Request?.CapacityTokens,
        statusProvider?.ContextTokens ?? _sidebarContextInfo?.Round?.PromptTokens, _busySince, _lastTurnDuration,
        _detailedTools, _settings.EnterScheme, _unseenLines, BuildSidePanelView(), CurrentSessionTitle,
        Volatile.Read(ref _imageGeneration),
        _toolOverrides.Count == 0 ? null : new Dictionary<int, string>(_toolOverrides),
        BuildRightPanelView(), _transcriptSelection, _liveThinkingLine, _liveWorkingLabel,
        planSnapshot.HasItems ? planSnapshot : null, _planDockMode, shellDock,
        _backgroundCommands.Count == 0 ? null : [.. _backgroundCommands],
        _queuedEntries.Count == 0 ? null : [.. _queuedEntries],
        _draggingTranscriptScrollbar ? 3 : _draggingDivider,
        _settings.MaxDraftRows, _inlineEdit?.Hint, _approvals.FirstOrDefault()?.AllowSession == true, _dialog?.Snapshot(),
        MarkdownOptions: new MarkdownRenderOptions(
            Typographer: _settings.MarkdownTypographer,
            NumberedHeadings: _settings.MarkdownNumberedHeadings),
        MathOptions: new FormulaRenderOptions(
            Scale: (float)_settings.MathScale,
            Brightness: (float)_settings.MathBrightness,
            ColorMode: _settings.MathColorMode,
            InlineMode: _settings.InlineMathMode,
            MathSyntax: _settings.MathSyntax,
            TikzMode: _settings.TikzRenderer),
        ComposerAtoms: _composer.HasAtoms ? _composer.ExportDraft().Atoms : null,
        BorderColor: _previewBorderColor ?? _settings.BorderColor,
        GraphicsMode: _settings.GraphicsMode,
        Tabs: BuildTabInfos(),
        ComposerMarkdownPreview: _composerMarkdownPreview,
        ComposerPreviewScroll: _composerPreviewScroll,
        MarkdownPreviewKey: MarkdownPreviewKeyHint,
        LiveTokensPerSecond: _tokenSpeed.LiveTokensPerSecond,
        LastTurnTokensPerSecond: _tokenSpeed.LastTurnTokensPerSecond,
        ClientIsElevated: HostElevation.IsCurrentProcessElevated(),
        HostIsElevated: statusProvider?.HostIsElevated);
    }

    private double NowSeconds() => _clock() / 1000.0;

    private long? CurrentAuthoritativeOutputTokens() =>
        (_active as IFuiStatusProvider)?.LiveUsage?.Output ?? _sidebarContextInfo?.Usage?.Output;

    private string MarkdownPreviewKeyHint =>
        FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleMarkdownPreview);

    private void ExitComposerMarkdownPreview()
    {
        _composerMarkdownPreview = false;
        _composerPreviewScroll = 0;
    }

    private void ToggleComposerMarkdownPreview()
    {
        _composerMarkdownPreview = !_composerMarkdownPreview;
        _composerPreviewScroll = 0;
        if (_composerMarkdownPreview)
        {
            CloseCompletion();
            _composer.ClearSelection();
            _status = $"输入框 Markdown 预览 · 再按 {MarkdownPreviewKeyHint} 返回编辑";
        }
        else
        {
            _status = "已返回原始输入格式";
        }
        Dirty = true;
    }

    private static (FuiInputHistoryStore? History, Composer Composer) CreateEditor(FuiSettings settings, string? dataRoot,
        PasteCacheStore pasteCache, ITuiSession session)
    {
        var history = FuiInputHistoryStore.OpenOrNull(dataRoot);
        var composer = new Composer();
        composer.SetVimEnabled(settings.VimMode);
        if (history is not null)
            composer.LoadInitialStructuredHistory(history.RecentStructured(pasteCache));
        composer.SyncSessionRefFloor(Composer.ScanMaxSessionRefId(session.History));
        if (session is IFuiSessionSyncSession sync && sync.LoadPersistedDraft() is { Length: > 0 } draft)
            composer.Replace(draft, draft.Length);
        return (history, composer);
    }

    /// <summary>
    /// Debounced focus-regain hook (Claude Code <c>clipboard-image-hint</c> pattern): surfaces a subtle
    /// status hint when returning to the terminal with an image sitting in the clipboard.
    /// </summary>
    internal void NotifyTerminalFocusGained()
    {
        if (_busy || _picker is not null || _dialog is not null || _approvals.Count != 0) return;
        var now = Environment.TickCount64;
        if (now - _lastClipboardHintMs < 30_000) return;
        if (!_clipboard.HasImage()) return;
        _lastClipboardHintMs = now;
        _status = _terminal.Profile.Id == "windows-terminal"
            ? "剪贴板有图片 · Alt+V 或 /paste 粘贴"
            : "剪贴板有图片 · Alt+V / Ctrl+V 粘贴";
        Dirty = true;
    }

    private static List<TuiLine> InitialLines(ITuiSession session, FuiSettingsStore? store)
    {
        var lines = new List<TuiLine>(session.History);
        if (store?.LoadIssue is { Length: > 0 } issue) lines.Add(new("error", issue));
        return lines;
    }

    private static List<string?> InitialSources(ITuiSession session, FuiSettingsStore? store)
    {
        var sources = HistorySources(session).ToList();
        if (store?.LoadIssue is { Length: > 0 }) sources.Add(null);
        return sources;
    }

    public void Painted(int maxScroll, bool canApprove)
    {
        _paintedApproval = _approvals.FirstOrDefault()?.Id;
        _canApprove = canApprove;
        _approvalFocusChanged = false;
        _scroll = Math.Clamp(_scroll, 0, maxScroll);
        if (_scroll == 0) _unseenLines = 0;
        _userScrollChanged = false;
        Dirty = false;
    }

    public void InvalidateApprovalFrame() => _canApprove = false;

    public void Update()
    {
        if (_remoteImageDirty)
        {
            _remoteImageDirty = false;
            Dirty = true;
        }
        if (_shellDockDirty)
        {
            _shellDockDirty = false;
            Dirty = true;
        }
        DrainActiveSessionEvents();
        ObserveSend();
        ObserveBusyPrompt();
        ObserveSubagentControl();
        Observe(ref _stop, () => { _stopping = false; _status = "停止失败"; });
        Observe(ref _reply, () => _answeredApproval = null);
        DrainBackgroundTabs();
        DrainExtensionUiEvents();
        // There may still be an approval behind a large batch of streaming events.
        if (!_active.Events.TryPeek(out _)) UpdateWorkbench();
        ObserveSidebarTasks();
        ObserveAutoTitle();
        RefreshOpenTranscriptPanels();
        RefreshPendingCompletion();
    }

    private void DrainActiveSessionEvents()
    {
        // Bound each batch so an always-ready token producer cannot starve keys or resize.
        for (var n = 0; n < 2048 && _active.Events.TryRead(out var ev); n++)
        {
            Dirty = true;
            switch (ev)
            {
                case TuiEvent.Message m:
                    var priorCount = _lines.Count;
                    Message(m);
                    if (_drainingBackgroundTab && (_lines.Count > priorCount || m.Append))
                        _unseenLines++;
                    break;
                case TuiEvent.Status s:
                    if (!_drainingBackgroundTab) CheckHostElevationMismatch();
                    if (s.Busy)
                    {
                        _busySince ??= Stopwatch.GetTimestamp();
                        _tokenSpeed.BeginTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                    }
                    else
                    {
                        if (_busy)
                        {
                            if (_busySince is { } started)
                                _lastTurnDuration = Stopwatch.GetElapsedTime(started);
                            _tokenSpeed.CompleteTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                            if (!_drainingBackgroundTab) MarkSidebarContextDirty();
                        }
                        _busySince = null;
                    }
                    (_status, _busy) = (s.Text, s.Busy);
                    if (!s.Busy)
                    {
                        _stopping = false;
                        _liveThinkingLine = null;
                        _liveWorkingLabel = null;
                        CancelPendingBusyPrompt();
                    }
                    else
                    {
                        if (s.Text.Contains("压缩", StringComparison.Ordinal)) _liveWorkingLabel = "压缩上下文";
                        else if (s.Text.Contains("重试", StringComparison.Ordinal)) _liveWorkingLabel = "重试请求";
                        if (!_drainingBackgroundTab && _job?.Id == "send-files") _job.Lifetime.Cancel();
                    }
                    break;
                case TuiEvent.QueueUpdated q:
                    _queuedEntries.Clear();
                    _queuedEntries.AddRange(q.Entries);
                    break;
                case TuiEvent.BackgroundCommandsUpdated bg:
                    _backgroundCommands.Clear();
                    _backgroundCommands.AddRange(bg.Commands);
                    if (!_drainingBackgroundTab && _pickerAction == "jobs")
                        _picker?.ReplaceChoices(FuiJobsWorkbench.Choices(_agentActivity, _backgroundCommands));
                    if (!string.IsNullOrWhiteSpace(bg.Notice))
                    {
                        AppendLine("info", bg.Notice);
                        NotifyEvent(FuiNotificationEventKind.Background,
                            $"{ProjectShortName()} · {TerminalText.SingleLine(bg.Notice)}");
                    }
                    break;
                case TuiEvent.Approval a when !_approvals.Exists(x => x.Id == a.Id):
                    if (!_drainingBackgroundTab) PreemptWorkbench();
                    if (_approvals.Count == 0) _approvalFocusChanged = true;
                    _approvals.Add(a);
                    AppendLine("approval", a.Text, "approval:" + a.Id); // Full arguments stay available via scrollback.
                    if (!ShouldPreserveTranscriptViewport)
                    {
                        _scroll = 0;
                        MarkUserScrollChanged();
                    }
                    if (_drainingBackgroundTab) _unseenLines++;
                    NotifyEvent(FuiNotificationEventKind.Attention,
                        $"{ProjectShortName()} · 需要人工审批确认");
                    break;
                case TuiEvent.ApprovalClosed a:
                    if (_approvals.FirstOrDefault()?.Id == a.Id) _approvalFocusChanged = true;
                    _approvals.RemoveAll(x => x.Id == a.Id);
                    if (_answeredApproval == a.Id) _answeredApproval = null;
                    if (!_drainingBackgroundTab) TryPumpPendingExtensionDialog();
                    break;
                case TuiEvent.DialogRequest d:
                    if (_drainingBackgroundTab) _pendingExtensionDialogs.Enqueue(d);
                    else EnqueueExtensionDialog(d);
                    NotifyEvent(FuiNotificationEventKind.Attention,
                        $"{ProjectShortName()} · {(d.Method == "ask_user" ? "模型提问等待回答" : d.Title)}");
                    break;
                case TuiEvent.DialogClosed dc:
                    DismissExtensionDialog(dc.Id);
                    break;
                case TuiEvent.AgentsChanged a:
                    var prevRunning = _agentActivity.RunningCount;
                    if (_drainingBackgroundTab) _agentActivity = a.Snapshot;
                    else UpdateAgentActivity(a.Snapshot);
                    if (prevRunning > 0 && a.Snapshot.RunningCount < prevRunning)
                    {
                        var finished = a.Snapshot.Jobs.FirstOrDefault(j =>
                            j.State is FuiAgentState.Completed or FuiAgentState.Failed);
                        var kind = finished?.State == FuiAgentState.Failed
                            ? FuiNotificationEventKind.Error
                            : FuiNotificationEventKind.Background;
                        var label = finished is not null ? $"子代理 {finished.Agent} 已结束" : "子代理任务已结束";
                        NotifyEvent(kind, $"{ProjectShortName()} · {label}");
                    }
                    break;
                case TuiEvent.TurnFinished turn:
                    FlushPendingDeltas();
                    _tokenSpeed.CompleteTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                    if (!_drainingBackgroundTab) MarkSidebarContextDirty();
                    NotifyTurn(turn);
                    MaybeStartAutoTitle(turn);
                    break;
                case TuiEvent.TitleChanged:
                    break;
                case TuiEvent.HistorySynced synced:
                    ApplySyncedHistory(synced);
                    if (!_drainingBackgroundTab) CheckHostElevationMismatch();
                    break;
            }
        }
        FlushPendingDeltas();
    }

    private void FlushPendingDeltas()
    {
        if (_deltas.Count == 0) return;
        foreach (var (i, delta) in _deltas) _lines[i] = _lines[i] with { Text = _lines[i].Text + delta };
        if (!_drainingBackgroundTab)
        {
            _transcriptGeneration++;
            if (ShouldPreserveTranscriptViewport && _unseenLines == 0)
                _unseenLines = 1;
        }
        _deltas.Clear();
    }

    private void ApplySyncedHistory(TuiEvent.HistorySynced synced)
    {
        if (!_drainingBackgroundTab && ShouldPreserveTranscriptViewport) RequestScrollAnchor();
        _lines.Clear();
        _lineSources.Clear();
        _indices.Clear();
        _deltas.Clear();
        _lines.AddRange(synced.Lines);
        _lineSources.AddRange(synced.Sources);
        if (!_drainingBackgroundTab)
        {
            _transcriptGeneration++;
            MarkSidebarContextDirty();
        }
        _status = "已同步跨端更新";
        Dirty = true;
    }

    private void Message(TuiEvent.Message m)
    {
        if (!_indices.TryGetValue(m.Id, out var i))
        {
            _indices.Add(m.Id, _lines.Count);
            AppendLine(m.Kind, m.Text, m.Id, tool: m.Tool, images: m.Images);
            if (_busy && m.Append && m.Kind is "assistant" or "thinking" or "tool" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordDelta(m.Text, NowSeconds());
            if (m.Kind == "error" && _busy)
                PlayNotificationSound(FuiNotificationEventKind.Error);
        }
        else if (m.Append)
        {
            if (!_deltas.TryGetValue(i, out var buffer)) _deltas.Add(i, buffer = new());
            buffer.Append(m.Text);
            if (_busy && m.Kind is "assistant" or "thinking" or "tool" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordDelta(m.Text, NowSeconds());
            if (m.Tool is not null) _lines[i] = _lines[i] with { Tool = m.Tool };
        }
        else
        {
            _deltas.Remove(i);
            if (_busy && m.Kind == "assistant" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordFinalFallback(m.Text, NowSeconds());
            _lines[i] = _lines[i] with
            {
                Kind = m.Kind,
                Text = m.Text,
                Tool = m.Tool,
                Images = m.Images ?? _lines[i].Images
            }; // A final snapshot supersedes all preceding deltas.
            if (!_drainingBackgroundTab)
            {
                _transcriptGeneration++;
                if (ShouldPreserveTranscriptViewport && _unseenLines == 0 && m.Kind is not "info")
                    _unseenLines = 1;
            }
        }

        // Update live 1-line thinking preview and OMP Working activity label.
        if (_busy)
        {
            if (m.Kind == "thinking")
            {
                var line = ExtractLatestNonEmptyLine(m.Text);
                if (line is not null) _liveThinkingLine = line;
                _liveWorkingLabel = "思考中";
            }
            else if (m.Kind == "tool")
            {
                if (m.Tool is { } tool)
                {
                    if (tool.Status is ToolCallStatus.Pending or ToolCallStatus.Running)
                    {
                        var card = ToolCallProjection.Project(tool);
                        var rawLabel = string.IsNullOrWhiteSpace(card.Target)
                            ? $"{card.Verb} {tool.Name}"
                            : $"{card.Verb} {TerminalLayout.ShortenPathsInText(card.Target, _active.Project)}";
                        _liveWorkingLabel = TerminalText.Clip(TerminalText.SingleLine(rawLabel), 38);
                    }
                    else
                    {
                        _liveWorkingLabel = string.Equals(tool.Name, SubagentNotificationParser.SubagentToolName, StringComparison.Ordinal)
                            ? "处理子代理结果"
                            : "整理工具结果";
                    }
                }
            }
            else if (m.Kind == "assistant" && !string.IsNullOrWhiteSpace(m.Text))
            {
                _liveThinkingLine = null;
                _liveWorkingLabel = "生成回复";
            }
        }
    }

    private static string? ExtractLatestNonEmptyLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var span = text.AsSpan().TrimEnd();
        var nl = span.LastIndexOf('\n');
        var tail = (nl >= 0 ? span[(nl + 1)..] : span).Trim();
        if (tail.Length > 0) return tail.ToString();
        var lines = text.Split('\n');
        for (var idx = lines.Length - 1; idx >= 0; idx--)
        {
            var trimmed = lines[idx].Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return null;
    }

    public void Key(ConsoleKeyInfo key, int viewportRows, int maxScroll, int pickerRows = 5)
    {
        // MouseInput is the only producer of this key. The pending event carries
        // a layout hit; a bare F24 is ignored rather than becoming a shortcut.
        if (MouseInput.IsRoutedKey(key.Key))
        {
            if (MouseInput.TryTake(out var mouse, out var hit))
                Mouse(mouse, viewportRows, maxScroll, pickerRows, hit);
            return;
        }
        Dirty = true;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key != 0) _pendingCompletionRefresh = 0;
        if (ctrl && key.Key == ConsoleKey.D) { RequestExit(); return; }
        if (_dialog?.Id == ExitDialogId && HandleDialogKey(key)) return;
        if (TryHandleTabShortcutKey(key)) return;
        var previewScrolling = _composerMarkdownPreview && _picker is null && _completion is null &&
            !_sidePanelFocused && !_rightPanelFocused && (_lastFrame?.Mouse?.ComposerPreviewMaxScroll ?? 0) > 0;
        if ((_approvals.Count != 0 || (_picker is null && _completion is null && !shift && !_sidePanelFocused && !previewScrolling)) &&
            key.Key is (ConsoleKey.PageUp or ConsoleKey.PageDown))
        {
            var step = Math.Max(1, viewportRows - 1);
            _scroll = key.Key == ConsoleKey.PageUp ? (int)Math.Min((long)_scroll + step, maxScroll) : Math.Max(0, _scroll - step);
            if (_scroll == 0) _unseenLines = 0;
            _transcriptSelection = null;
            _selectingTranscript = false;
            MarkUserScrollChanged();
            return;
        }
        if (_approvals.Count == 0 && _picker is null && _completion is null && !_sidePanelFocused && !previewScrolling &&
            _scroll > 0 && key.Key == ConsoleKey.End &&
            ((ctrl && !alt && !shift) || (!ctrl && !alt && !shift && _composer.Text.Length == 0)))
        {
            JumpToLatest();
            return;
        }
        if (_approvals.FirstOrDefault() is { } approval)
        {
            if (ctrl && key.Key == ConsoleKey.C) { Stop(); return; }
            // A buffered key must not approve a newly arrived or newly revealed request before it was painted.
            // F4 grants an outside command start directory for the session; it exists only on such requests.
            if (key.Modifiers == 0 && key.Key is (ConsoleKey.F2 or ConsoleKey.F3 or ConsoleKey.F4 or ConsoleKey.Escape) &&
                (key.Key != ConsoleKey.F4 || approval.AllowSession) &&
                !_approvalFocusChanged && !_stopping && (key.Key is not (ConsoleKey.F2 or ConsoleKey.F4) || _canApprove) &&
                _paintedApproval == approval.Id && _answeredApproval != approval.Id && _reply is null)
            {
                _answeredApproval = approval.Id;
                _reply = key.Key == ConsoleKey.F4
                    ? Invoke(() => _active.RespondForSessionAsync(approval.Id, token))
                    : Invoke(() => _active.RespondAsync(approval.Id, key.Key == ConsoleKey.F2, token));
            }
            return;
        }
        // The terminal still shows the old approval until the next frame. Its Enter/Esc cannot operate the draft.
        if (_approvalFocusChanged) return;
        if (key.Key == ConsoleKey.Escape && _picker is null && _providerSetup is not null)
        {
            CancelProviderSetup();
            return;
        }
        if (_keyCaptureAction is not null)
        {
            CaptureKey(key);
            return;
        }
        if (HandleDialogKey(key)) return;
        if (HandleInlineEditKey(key, viewportRows)) return;
        if (HandleHelpModalKey(key, pickerRows)) return;
        if (_picker is null && _providerSetup is null &&
            FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleMarkdownPreview))
        {
            ToggleComposerMarkdownPreview();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleLeftPanel))
        {
            HandleAltL();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleRightPanel))
        {
            HandleAltR();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleTimelinePreview))
        {
            ToggleActivePanelTimelinePreview();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CopySelection))
        {
            if (_composer.HasSelection) { CopyComposerSelection(); return; }
            if (_transcriptSelection is { } selCopy && !TranscriptSelectionHelper.IsEmpty(selCopy))
            {
                CopyTranscriptSelection(selCopy);
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
            _status = "当前没有选中的文字";
            Dirty = true;
            return;
        }
        if (ctrl && !alt && !shift && key.Key == ConsoleKey.L && _picker is null)
        {
            HandleCtrlL();
            return;
        }
        if (!ctrl && alt && !shift && key.Key == ConsoleKey.L && _picker is null && !IsKeyBoundToAnyAction(key))
        {
            HandleAltL();
            return;
        }
        if (!ctrl && alt && !shift && key.Key == ConsoleKey.R && _picker is null && !IsKeyBoundToAnyAction(key))
        {
            HandleAltR();
            return;
        }
        if (HandleSidePanelKey(key, viewportRows)) return;
        if (!ctrl && !alt && _picker is null && _providerSetup is null && _composer.Text.Length == 0 &&
            key.KeyChar is '?' or '？')
        {
            OpenHelpModal();
            return;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Escape && _picker is null && _transcriptSelection is not null)
        {
            _transcriptSelection = null;
            _selectingTranscript = false;
            return;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Escape && _picker is null && _composer.HasSelection)
        {
            _composer.ClearSelection();
            return;
        }
        if (CompletionKey(key)) return;
        if (ctrl && key.Key == ConsoleKey.Spacebar)
        {
            OpenWordCompletion(announceIfEmpty: true);
            return;
        }
        if (key.Key == ConsoleKey.Escape && _composer.VimEnabled && _picker is null)
        {
            CloseCompletion();
            _composer.HandleVimKey(key, Math.Max(1, viewportRows - 1));
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C && _picker is null && _composer.HasSelection)
        {
            CopyComposerSelection();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C && _picker is null &&
            _transcriptSelection is { } activeTranscriptSel && !TranscriptSelectionHelper.IsEmpty(activeTranscriptSel))
        {
            CopyTranscriptSelection(activeTranscriptSel);
            _transcriptSelection = null;
            _selectingTranscript = false;
            return;
        }
        if (((ctrl && key.Key == ConsoleKey.V) || (shift && key.Key == ConsoleKey.Insert)) && _picker is null)
        {
            HandleSmartClipboardPaste();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.X && _composer.HasSelection && _picker is null)
        {
            CutComposerSelection();
            return;
        }
        if (!ctrl && !alt && _picker is null && _composer is { VimEnabled: true, VimMode: VimEditorMode.Normal } &&
            HandleVimNormal(key, viewportRows))
        {
            CloseCompletion();
            return;
        }
        if (key is { Key: ConsoleKey.Enter, Modifiers: 0 } && _pickerAction == "commands" &&
            _picker?.Current is { Value: "paste" } command &&
            CanRun(FuiCommands.Get(command.Value)!))
        {
            ClosePicker();
            PasteClipboardImage();
            return;
        }
        if (WorkbenchKey(key, pickerRows)) return;
        if (_composerMarkdownPreview && _picker is null)
        {
            if (HandleComposerMarkdownPreviewKey(key, ctrl, shift, alt)) return;
        }
        if (ctrl && key.Key == ConsoleKey.C)
        {
            if (_busy) Stop();
            else if (_composer.Text.Length != 0)
            {
                ExitComposerMarkdownPreview();
                _composer.Clear();
                SyncComposerAtomsWithAttachments();
            }
            else RequestExit();
            return;
        }
        if (key.Key == ConsoleKey.Escape) { Stop(); return; }
        if (key.Key == ConsoleKey.F1) { OpenHelpModal(); return; }
        if (HandleEnterKey(key)) return;
        var revision = _composer.Revision;
        var cursor = _composer.Cursor;
        _composer.Edit(key, Math.Max(1, viewportRows - 1));
        if (_composer.Revision == revision && _composer.Cursor == cursor) return;
        SyncComposerAtomsWithAttachments();
        _pendingCompletionRefresh = 0;
        if (key.Key != 0 || _completion is not null || _composer.Text.StartsWith('/'))
            RefreshCompletionAfterEdit();
        else ScheduleCompletionRefresh();
    }

    private bool HandleComposerMarkdownPreviewKey(ConsoleKeyInfo key, bool ctrl, bool shift, bool alt)
    {
        if (key.Key == ConsoleKey.Escape && !ctrl && !alt)
        {
            ToggleComposerMarkdownPreview();
            return true;
        }
        if (key.Key == ConsoleKey.F1 || (ctrl && key.Key == ConsoleKey.C))
            return false;
        var maxPreviewScroll = Math.Max(0, _lastFrame?.Mouse?.ComposerPreviewMaxScroll ?? 0);
        if (!ctrl && !alt && key.Key == ConsoleKey.UpArrow)
        {
            _composerPreviewScroll = Math.Max(0, _composerPreviewScroll - 1);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.DownArrow)
        {
            _composerPreviewScroll = Math.Min(maxPreviewScroll, _composerPreviewScroll + 1);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.PageUp)
        {
            _composerPreviewScroll = Math.Max(0, _composerPreviewScroll - 5);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.PageDown)
        {
            _composerPreviewScroll = Math.Min(maxPreviewScroll, _composerPreviewScroll + 5);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Home)
        {
            _composerPreviewScroll = 0;
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.End)
        {
            _composerPreviewScroll = maxPreviewScroll;
            return true;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            var action = FuiEnterProfiles.Resolve(_settings, _busy, ctrl, shift, alt);
            if (action is FuiEnterAction.Send or FuiEnterAction.Steer or FuiEnterAction.Queue)
            {
                ExitComposerMarkdownPreview();
                return false;
            }
            _status = $"Markdown 预览中 · 按 {MarkdownPreviewKeyHint} 返回编辑，或按发送键提交";
            return true;
        }
        _status = $"Markdown 预览中 · 按 {MarkdownPreviewKeyHint} 返回编辑";
        return true;
    }

    private void CopyComposerSelection()
    {
        var selected = _composer.SelectedText;
        var result = _clipboard.CopyText(selected);
        if (result.Success) _status = $"已复制 {selected.EnumerateRunes().Count()} 字符";
        else Error("复制选区失败：" + (result.Error ?? "未知原因"));
        Dirty = true;
    }

    private void CutComposerSelection()
    {
        var selected = _composer.SelectedText;
        var copied = _clipboard.CopyText(selected);
        if (!copied.Success)
        {
            Error("剪切选区失败：" + (copied.Error ?? "未知原因"));
            return;
        }
        PrepareComposerMutation();
        _composer.CutSelection();
        SyncComposerAtomsWithAttachments();
        CloseCompletion();
        _status = $"已剪切 {selected.EnumerateRunes().Count()} 字符";
        Dirty = true;
    }

    private bool PasteClipboardText()
    {
        if (!_clipboard.TryReadText(out var text, out _)) return false;
        return PasteText(text);
    }

    internal bool HandleEmptyBracketedPaste()
    {
        if (_approvals.Count != 0 || _keyCaptureAction is not null || _picker is not null ||
            _dialog is not null || _providerSetup is not null || _inlineEdit is not null)
            return false;
        if (_clipboard.ReadDropEntries(1) is { Length: > 0 } || _clipboard.HasImage())
        {
            HandleSmartClipboardPaste();
            return true;
        }
        return false;
    }

    private void HandleSmartClipboardPaste()
    {
        // Priority 1: Explorer/Finder CF_HDROP entries (supports BOTH files and folders!).
        if (_job is null && _providerSetup is null && _inlineEdit is null && _dialog is null &&
            _clipboard.ReadDropEntries(Math.Max(1, ProjectFiles.MaxAttachments - _attachments.Count)) is { Length: > 0 } dropEntries)
        {
            AttachPastedFilePaths(dropEntries);
            return;
        }

        // Priority 2: Rich HTML clipboard (CF_HTML) with inline data:image/* or semantic tables/headings/lists/links.
        // Plain IDE syntax-highlighted code snippets have ShouldPreferOverPlainText == false so CF_UNICODETEXT wins.
        if (_dialog is null && _providerSetup is null && _inlineEdit is null &&
            _clipboard.TryReadHtml(out var clipHtml))
        {
            var converted = SmartPasteRouter.ConvertHtmlClipboard(clipHtml);
            if (converted.ShouldPreferOverPlainText && PasteText(converted.Markdown))
            {
                if (converted.InlineImageCount > 0)
                    _status = $"已从富文本剪贴板转换 Markdown（含 {converted.InlineImageCount} 张内嵌图片）";
                return;
            }
        }

        var hasText = _clipboard.TryReadText(out var clipText, out _);

        // Priority 3: Native clipboard bitmap (PNG / DIBV5 / DIB) when there is no text or only a trivial
        // image URL/filename companion (so copying an image from a browser/chat app isn't shadowed by text).
        if (_dialog is null && _providerSetup is null && _inlineEdit is null &&
            _clipboard.HasImage() && (!hasText || SmartPasteRouter.IsTrivialImageTextCompanion(clipText)))
        {
            PasteClipboardImage(insertChip: true);
            return;
        }

        // Priority 4: Plain text routed through SmartPasteRouter (in-place path/dir/slice/data-URI extraction).
        if (hasText && PasteText(clipText)) return;

        // Fallback: check clipboard image directly (covers ClipboardImage.OverrideForTests in unit tests).
        PasteClipboardImage(insertChip: true);
    }

    internal bool PasteText(string rawText)
    {
        var clean = TerminalText.Clean(rawText, 0, out _, expandTabs: false);
        if (clean.Length == 0) return false;
        if (_approvals.Count != 0 || _keyCaptureAction is not null) return false;
        if (_dialog is { } activeDialog)
        {
            var sanitizedDialog = SmartPasteRouter.StripInvisibleSpoofing(clean, out _);
            var pasted = activeDialog.PasteText(sanitizedDialog);
            if (pasted) Dirty = true;
            return pasted;
        }
        if (_picker is { } picker)
        {
            var sanitizedPicker = SmartPasteRouter.StripInvisibleSpoofing(clean, out _);
            foreach (var ch in sanitizedPicker) picker.Edit(new(ch, (ConsoleKey)0, false, false, false), 5);
            Dirty = true;
            return true;
        }

        var remainingSlots = Math.Max(0, ProjectFiles.MaxAttachments - _attachments.Count);
        var analysis = SmartPasteRouter.AnalyzePaste(clean, _active.Project,
            remainingSlots > 0 ? remainingSlots : ProjectFiles.MaxAttachments);
        if (_job is null && _providerSetup is null && _inlineEdit is null && analysis.HasEntities)
        {
            _lastFoldedPasteToken = null;
            AttachSmartPasteSegments(analysis);
            return true;
        }

        var sanitized = analysis.SanitizedText;
        if (sanitized.Length == 0) return false;

        // Repeat-paste toggle (Claude Code pattern): pasting the exact same folded block again
        // expands the chip in place for direct editing instead of duplicating or popping up a modal.
        if (_lastFoldedPasteToken is { Length: > 0 } lastToken &&
            _composer.Atoms.TryGetValue(lastToken, out var prevAtom) &&
            prevAtom.Kind == ComposerAtomKind.Paste &&
            string.Equals(prevAtom.Expansion, sanitized, StringComparison.Ordinal))
        {
            PrepareComposerMutation();
            _composer.ExpandAtomInDraft(lastToken);
            _lastFoldedPasteToken = null;
            _pendingLargePasteToken = null;
            SyncComposerAtomsWithAttachments();
            CloseCompletion();
            _status = $"已展开粘贴 ({prevAtom.LineCount} 行) · Ctrl+Z 可重新折叠";
            Dirty = true;
            return true;
        }

        PrepareComposerMutation();
        _composer.InsertPastedText(sanitized, out var foldedAtom, _pasteCache, analysis.FormatBadge);
        SyncComposerAtomsWithAttachments();
        CloseCompletion();
        var stripNotice = analysis.StrippedInvisibleCount > 0 ? $" · 已清洗 {analysis.StrippedInvisibleCount} 个隐形字符" : "";
        if (foldedAtom is not null)
        {
            _lastFoldedPasteToken = foldedAtom.Token;
            _pendingLargePasteToken = foldedAtom.Token;
            var fmt = foldedAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
            _status = $"已折叠粘贴 ({foldedAtom.LineCount} 行{fmt}) · 再次 Ctrl+V 展开{stripNotice}";
        }
        else
        {
            _lastFoldedPasteToken = null;
            if (analysis.StrippedInvisibleCount > 0)
                _status = $"已清洗 {analysis.StrippedInvisibleCount} 个隐形字符";
            RefreshCompletionAfterEdit();
        }
        Dirty = true;
        return true;
    }

    private bool HandleVimNormal(ConsoleKeyInfo key, int viewportRows)
    {
        if (key.KeyChar is 'x' or 'p' or 'u' or 'i' or 'a' or 'o' or 'd' or 'y')
            PrepareComposerMutation();
        return _composer.HandleVimKey(key, Math.Max(1, viewportRows - 1));
    }

    private void CopyTranscriptSelection(FuiTranscriptSelection selection)
    {
        var text = TranscriptSelectionHelper.ExtractText(_lastFrame, selection);
        if (string.IsNullOrEmpty(text)) return;
        var result = _clipboard.CopyText(text);
        _osc52Copy?.Invoke(text);
        if (result.Success)
            _status = $"已复制 {text.EnumerateRunes().Count()} 字符";
        else if (_osc52Copy is not null)
            _status = $"已通过终端复制 {text.EnumerateRunes().Count()} 字符";
        else
            Error("复制失败：" + (result.Error ?? "未知原因"));
        Dirty = true;
    }

    internal void Mouse(MouseEvent mouse, int viewportRows, int maxScroll, int pickerRows, MouseHit hit)
    {
        Dirty = true;
        if (mouse.Wheel != MouseWheel.None)
        {
            _transcriptSelection = null;
            _selectingTranscript = false;
            if (_settings.MouseWheel)
            {
                var nowMs = mouse.TimestampMs ?? _clock();
                var altMultiplier = mouse.Alt ? TranscriptWheel.AltMultiplier : 1;
                if (_approvals.Count == 0 && _sidePanelOpen && _lastSidebarWidth > 0 &&
                    mouse.Column >= 0 && mouse.Column < _lastSidebarWidth)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var lines = _leftSidebarWheel.Lines(dir, nowMs, _settings.WheelLines) * altMultiplier;
                    if (_sidePanelTimelinePreview)
                        _sidePanelPreviewScroll = Math.Clamp(_sidePanelPreviewScroll + dir * lines, 0, Math.Max(0, _lastSidebarMaxScroll));
                    else
                        _sidePanelScroll = Math.Clamp(_sidePanelScroll + dir * lines, 0, Math.Max(0, _lastSidebarMaxScroll));
                    return;
                }
                if (_approvals.Count == 0 && _rightPanelOpen && _lastRightSidebarWidth > 0 &&
                    _lastFrame?.Mouse is { RightSidebarStart: >= 0 } rm &&
                    mouse.Column >= rm.RightSidebarStart && mouse.Column < rm.RightSidebarStart + rm.RightSidebarWidth)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var lines = _rightSidebarWheel.Lines(dir, nowMs, _settings.WheelLines) * altMultiplier;
                    if (_rightPanelTimelinePreview)
                        _rightPanelPreviewScroll = Math.Clamp(_rightPanelPreviewScroll + dir * lines, 0, Math.Max(0, _lastRightSidebarMaxScroll));
                    else
                        _rightPanelScroll = Math.Clamp(_rightPanelScroll + dir * lines, 0, Math.Max(0, _lastRightSidebarMaxScroll));
                    return;
                }
                if (_approvals.Count == 0 && _dialog is { } wheelDialog)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var maxDialogScroll = _lastFrame?.Mouse?.DialogMaxScroll ?? 0;
                    wheelDialog.Scroll = Math.Clamp(wheelDialog.Scroll + dir * 2, 0, Math.Max(0, maxDialogScroll));
                    return;
                }
                if (_approvals.Count == 0 && _picker is not null)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    if (_pickerAction == "help")
                    {
                        var maxHelp = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 0);
                        _helpScroll = Math.Clamp(_helpScroll + dir * 2, 0, maxHelp);
                        return;
                    }
                    if (_lastFrame?.Mouse is { PickerTop: >= 0, PickerDetailMaxScroll: > 0 } pm &&
                        mouse.Row >= pm.PickerTop && mouse.Row <= (pm.PickerBottom >= pm.PickerTop ? pm.PickerBottom : pm.PickerTop + pm.PickerVisible + 1))
                    {
                        var chatCol = mouse.Column - pm.ChatOffsetX;
                        if (chatCol >= pm.PickerDetailStartCol && chatCol <= pm.PickerDetailEndCol)
                        {
                            _pickerDetailScroll = Math.Clamp(_pickerDetailScroll + dir * 2, 0, pm.PickerDetailMaxScroll);
                            return;
                        }
                    }
                    var arrow = mouse.Wheel == MouseWheel.Up ? ConsoleKey.UpArrow : ConsoleKey.DownArrow;
                    var prevSel = _picker.View.Selected;
                    _picker.Edit(new('\0', arrow, false, false, false), 1);
                    if (_picker.View.Selected != prevSel) _pickerDetailScroll = 0;
                    return;
                }
                if (_approvals.Count == 0 && _completion is not null &&
                    _lastFrame?.Mouse is { PickerTop: >= 0 } cm &&
                    mouse.Row >= cm.PickerTop && mouse.Row <= (cm.PickerBottom >= cm.PickerTop ? cm.PickerBottom : cm.PickerTop + cm.PickerVisible + 1))
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var chatCol = mouse.Column - cm.ChatOffsetX;
                    if (cm.PickerDetailMaxScroll > 0 && chatCol >= cm.PickerDetailStartCol && chatCol <= cm.PickerDetailEndCol)
                    {
                        _completion.ScrollDetail(dir * 2, cm.PickerDetailMaxScroll);
                        return;
                    }
                    _completion.Move(dir);
                    return;
                }
                if (_approvals.Count == 0 && _composerMarkdownPreview &&
                    _lastFrame?.Mouse is { ComposerTop: >= 0, ComposerPreviewMaxScroll: > 0 } prevRegions &&
                    mouse.Row >= prevRegions.ComposerTop && mouse.Row < prevRegions.ComposerTop + prevRegions.ComposerRows)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    _composerPreviewScroll = Math.Clamp(_composerPreviewScroll + dir * 2, 0, prevRegions.ComposerPreviewMaxScroll);
                    return;
                }
                var direction = mouse.Wheel == MouseWheel.Up ? 1 : -1;
                var step = _transcriptWheel.Lines(direction, nowMs, _settings.WheelLines) * altMultiplier;
                _scroll = Math.Clamp(_scroll + direction * step, 0, Math.Max(0, maxScroll));
                if (_scroll == 0) _unseenLines = 0;
                MarkUserScrollChanged();
            }
            return;
        }
        if (mouse.LeftClick) ResetWheelGestures();

        // Handle active dragging: sliders, scrollbars, sidebar dividers, composer resize, and transcript selection.
        if (mouse.IsLeftDrag)
        {
            var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
            var chatCol = mouse.Column - chatOffsetX;
            if (_draggingDialogSlider is { } dlgSlider && _dialog is not null)
            {
                _dialog.DragSlider(dlgSlider, chatCol);
                return;
            }
            if (_draggingDialogScrollbar)
            {
                HandleDialogScrollbarClickOrDrag(mouse.Row);
                return;
            }
            if (_draggingPickerSlider is { } pickerSlider && _picker is not null)
            {
                HandlePickerSliderDrag(pickerSlider, chatCol);
                return;
            }
            if (_draggingPickerScrollbar)
            {
                ScrubPickerScrollbar(mouse.Row);
                return;
            }
            if (_draggingTranscriptScrollbar)
            {
                ScrubTranscriptScrollbar(mouse.Row, maxScroll);
                return;
            }
            if (_draggingComposerResize)
            {
                var delta = _composerResizeStartRow - mouse.Row;
                var nextRows = Math.Clamp(_composerResizeStartMaxRows + delta, 2, 16);
                if (nextRows != _settings.MaxDraftRows)
                {
                    _settings = _settings with { MaxDraftRows = nextRows };
                    _status = $"拖动调整输入框最大行数：{nextRows} 行";
                }
                return;
            }
            if (_draggingDivider != 0)
            {
                UpdateDraggedDivider(mouse.Column);
                return;
            }
            if (_selectingTranscript && _transcriptSelection is { } sel)
            {
                var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
                var topRow = _lastFrame?.Mouse?.TranscriptTopRow ?? 0;
                var bottomRow = _lastFrame?.Mouse?.TranscriptBottomRow ?? Math.Max(0, (_lastFrame?.Rows.Length ?? 24) - 1);
                var headRow = Math.Clamp(mouse.Row, topRow, Math.Max(topRow, bottomRow));
                var headCol = Math.Clamp(chatCol, 0, chatWidth);
                _transcriptSelection = sel with { HeadRow = headRow, HeadCol = headCol };
                return;
            }
            return;
        }

        if (mouse.IsLeftRelease)
        {
            if (_draggingDialogSlider is not null || _draggingDialogScrollbar)
            {
                _draggingDialogSlider = null;
                _draggingDialogScrollbar = false;
                return;
            }
            if (_draggingPickerSlider is not null || _draggingPickerScrollbar)
            {
                _draggingPickerSlider = null;
                _draggingPickerScrollbar = false;
                return;
            }
            if (_draggingTranscriptScrollbar)
            {
                _draggingTranscriptScrollbar = false;
                return;
            }
            if (_draggingComposerResize)
            {
                _draggingComposerResize = false;
                var targetMax = _settings.MaxDraftRows;
                ApplySettings(_settings, null);
                _status = $"输入框最大行数：{targetMax} 行（已保存）";
                return;
            }
            if (_draggingDivider != 0)
            {
                FinishDividerDrag();
                return;
            }
            if (_selectingTranscript)
            {
                _selectingTranscript = false;
                if (_transcriptSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel))
                {
                    if (_settings.CopyOnSelect)
                    {
                        CopyTranscriptSelection(sel);
                    }
                    else
                    {
                        var selectedText = TranscriptSelectionHelper.ExtractText(_lastFrame, sel);
                        var count = string.IsNullOrEmpty(selectedText) ? 0 : selectedText.EnumerateRunes().Count();
                        _status = count > 0
                            ? $"已选中 {count} 字符 · Ctrl+C / 右键复制 · Esc 取消"
                            : "就绪";
                    }
                }
                else
                    _transcriptSelection = null;
                return;
            }
            return;
        }

        // Right-click copies active transcript selection (or composer selection) without mutating clipboard on mere highlight.
        if (mouse.IsRightClick)
        {
            if (_transcriptSelection is { } rightSel && !TranscriptSelectionHelper.IsEmpty(rightSel))
            {
                CopyTranscriptSelection(rightSel);
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
            if (_composer.HasSelection)
            {
                CopyComposerSelection();
                return;
            }
            return;
        }

        if (!mouse.LeftClick || mouse.Release || mouse.Motion || hit.Kind == MouseHitKind.None) return;

        // Track click streak for double-click word select & triple-click line select.
        var nowTicks = Stopwatch.GetTimestamp();
        if (_lastClickTicks != 0 &&
            Stopwatch.GetElapsedTime(_lastClickTicks, nowTicks).TotalMilliseconds <= 450 &&
            mouse.Row == _lastClickRow && Math.Abs(mouse.Column - _lastClickCol) <= 1)
        {
            _clickStreak = Math.Min(3, _clickStreak + 1);
        }
        else
        {
            _clickStreak = 1;
        }
        _lastClickTicks = nowTicks;
        _lastClickRow = mouse.Row;
        _lastClickCol = mouse.Column;

        if (hit.Kind == MouseHitKind.HeaderAction && HandleTabBarAction(hit.Action))
            return;
        if (hit.Kind == MouseHitKind.DialogControl && _dialog?.Id == ExitDialogId &&
            _lastFrame?.Mouse?.DialogHits is { Length: > 0 } exitDlgHits &&
            hit.Index >= 0 && hit.Index < exitDlgHits.Length)
        {
            HandleDialogMouseClick(mouse, exitDlgHits[hit.Index]);
            return;
        }
        if (_approvals.FirstOrDefault() is { } approval)
        {
            // A click is not a keyboard shortcut. It may only use the exact
            // painted action hit and the same painted-approval gate as F2/F3.
            if (!hit.IsApproval || _approvalFocusChanged || _stopping ||
                _paintedApproval != approval.Id || _answeredApproval == approval.Id || _reply is not null)
                return;
            var allow = hit.Kind == MouseHitKind.ApprovalAllow;
            var forSession = hit.Kind == MouseHitKind.ApprovalSession;
            if (((allow || forSession) && !_canApprove) || (forSession && !approval.AllowSession)) return;
            _answeredApproval = approval.Id;
            _reply = forSession
                ? Invoke(() => _active.RespondForSessionAsync(approval.Id, token))
                : Invoke(() => _active.RespondAsync(approval.Id, allow, token));
            return;
        }

        if (hit.Kind == MouseHitKind.SidebarCloseLeft && _sidePanelOpen)
        {
            _transcriptSelection = null;
            CloseSidePanel(FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarCloseRight && _rightPanelOpen)
        {
            _transcriptSelection = null;
            CloseSidePanel(FuiSidePanelSide.Right);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarDividerLeft && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _draggingDivider = 1;
            _status = "拖动调整左侧栏宽度";
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarDividerRight && _rightPanelOpen)
        {
            _transcriptSelection = null;
            _draggingDivider = 2;
            _status = "拖动调整右侧栏宽度";
            return;
        }
        if (hit.Kind == MouseHitKind.TimelineToggle)
        {
            _transcriptSelection = null;
            TogglePanelTimeline(hit.Action == "timeline-r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind is MouseHitKind.TimelineTick or MouseHitKind.TimelinePreviewItem)
        {
            _transcriptSelection = null;
            var side = hit.Action == "r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left;
            HandleTimelineClick(side, hit.Index, hit.Extra, maxScroll);
            return;
        }
        if (hit.Kind is MouseHitKind.TimelinePagePrev or MouseHitKind.TimelinePageNext)
        {
            _transcriptSelection = null;
            var side = hit.Action == "r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left;
            ChangeTimelinePage(side, hit.Kind == MouseHitKind.TimelinePagePrev ? -1 : 1);
            return;
        }

        if (hit.Kind == MouseHitKind.SidebarTab && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            if (hit.Action == "prev") CycleSidePanel(-1, FuiSidePanelSide.Left);
            else if (hit.Action == "next") CycleSidePanel(1, FuiSidePanelSide.Left);
            else if (!string.IsNullOrWhiteSpace(hit.Action)) SelectSidePanelTab(hit.Action, FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarBody && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            if (!string.IsNullOrWhiteSpace(hit.Action))
                ActivateSidebarBodyAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.RightSidebarTab && _rightPanelOpen)
        {
            _transcriptSelection = null;
            _rightPanelFocused = true;
            _sidePanelFocused = false;
            if (hit.Action == "prev") CycleSidePanel(-1, FuiSidePanelSide.Right);
            else if (hit.Action == "next") CycleSidePanel(1, FuiSidePanelSide.Right);
            else if (!string.IsNullOrWhiteSpace(hit.Action)) SelectSidePanelTab(hit.Action, FuiSidePanelSide.Right);
            return;
        }
        if (hit.Kind == MouseHitKind.RightSidebarBody && _rightPanelOpen)
        {
            _transcriptSelection = null;
            _rightPanelFocused = true;
            _sidePanelFocused = false;
            if (!string.IsNullOrWhiteSpace(hit.Action))
                ActivateSidebarBodyAction(hit.Action);
            return;
        }

        _sidePanelFocused = false;
        _rightPanelFocused = false;

        if (hit.Kind == MouseHitKind.ChatArea)
        {
            var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
            var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
            var chatCol = Math.Clamp(mouse.Column - chatOffsetX, 0, chatWidth);
            if (_clickStreak >= 3)
            {
                _transcriptSelection = new(mouse.Row, 0, mouse.Row, chatWidth);
                _selectingTranscript = true;
            }
            else if (_clickStreak == 2 && _lastFrame is not null && mouse.Row >= 0 && mouse.Row < _lastFrame.Rows.Length)
            {
                var chatSlice = TranscriptSelectionHelper.SliceByDisplayColumns(
                    _lastFrame.Rows[mouse.Row].Text, chatOffsetX, chatOffsetX + chatWidth);
                var (wordStart, wordEnd) = TranscriptSelectionHelper.WordBoundsAt(chatSlice, chatCol);
                _transcriptSelection = new(mouse.Row, wordStart, mouse.Row, wordEnd);
                _selectingTranscript = true;
            }
            else
            {
                _transcriptSelection = new(mouse.Row, chatCol, mouse.Row, chatCol);
                _selectingTranscript = true;
            }
            return;
        }

        var priorTranscriptSelection = _transcriptSelection;
        _transcriptSelection = null;
        _selectingTranscript = false;

        if (hit.Kind == MouseHitKind.DialogControl && _dialog is not null &&
            _lastFrame?.Mouse?.DialogHits is { Length: > 0 } dlgHits &&
            hit.Index >= 0 && hit.Index < dlgHits.Length)
        {
            HandleDialogMouseClick(mouse, dlgHits[hit.Index]);
            return;
        }
        if (hit.Kind == MouseHitKind.DialogScrollbar && _dialog is not null)
        {
            _draggingDialogScrollbar = true;
            HandleDialogScrollbarClickOrDrag(mouse.Row);
            return;
        }
        if (hit.Kind == MouseHitKind.PickerControl && _picker is not null &&
            _lastFrame?.Mouse?.PickerControlHits is { Length: > 0 } ctrlHits &&
            hit.Index >= 0 && hit.Index < ctrlHits.Length)
        {
            var ctrlHit = ctrlHits[hit.Index];
            var chatCol = mouse.Column - (_lastFrame?.Mouse?.ChatOffsetX ?? 0);
            if (HandlePickerControlClick(ctrlHit, chatCol, out var startDrag, mouse.TimestampMs) && startDrag)
                _draggingPickerSlider = ctrlHit;
            return;
        }
        if (hit.Kind == MouseHitKind.PickerScrollbar && _picker is not null)
        {
            _draggingPickerScrollbar = true;
            ScrubPickerScrollbar(mouse.Row);
            return;
        }
        if (hit.Kind == MouseHitKind.TranscriptScrollbar)
        {
            _draggingTranscriptScrollbar = true;
            ScrubTranscriptScrollbar(mouse.Row, maxScroll);
            return;
        }
        if (hit.Kind == MouseHitKind.ComposerResizeHandle)
        {
            _draggingComposerResize = true;
            _composerResizeStartRow = mouse.Row;
            _composerResizeStartMaxRows = _settings.MaxDraftRows;
            _status = $"上下拖动调整输入框高度（当前 {_settings.MaxDraftRows} 行）";
            return;
        }
        if (hit.Kind == MouseHitKind.PickerOutside)
        {
            if (_picker is not null) ClosePicker();
            else if (_completion is not null) CloseCompletion();
            return;
        }
        if (hit.Kind == MouseHitKind.HeaderAction)
        {
            ActivateHeaderAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.ComposerHintAction)
        {
            ActivateComposerHintAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.DockAction)
        {
            ActivateDockAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.AttachmentHeader)
        {
            HandleAttachmentMouseAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.WelcomeAction)
        {
            ActivateWelcomeAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.PinnedPrompt)
        {
            _scroll = Math.Clamp(hit.Index, 0, Math.Max(0, maxScroll));
            if (_scroll == 0) _unseenLines = 0;
            MarkUserScrollChanged();
            return;
        }
        if (hit.Kind == MouseHitKind.JumpLatest)
        {
            JumpToLatest();
            return;
        }

        if (hit.Kind == MouseHitKind.PickerItem && _picker is not null)
        {
            if (_pickerAction == "help")
                return;
            if (hit.Index == _picker.View.Selected) AcceptPickerCurrent();
            else
            {
                SelectPicker(hit.Index);
                _pickerDetailScroll = 0;
                MaybePreviewSelectedSound();
            }
        }
        else if (hit.Kind == MouseHitKind.PickerItem && _completion is not null)
        {
            if (hit.Index == _completion.SelectedIndex) AcceptCompletion(executeSlash: false);
            else _completion.SelectIndex(hit.Index);
        }
        else if (hit.Kind == MouseHitKind.StatusAction)
            ActivateStatusAction(hit.Action, priorTranscriptSelection);
        else if (hit.Kind == MouseHitKind.Tool)
        {
            if (_job is null)
            {
                if (hit.Index >= 0 && hit.Index < _lines.Count && _lines[hit.Index].Kind == "tool")
                    ToggleSingleToolCard(hit.Index, mouse.Row);
                else
                    ToggleSetting("expand-tools", preserveScroll: true, anchorRow: mouse.Row);
            }
        }
        else if (hit.Kind == MouseHitKind.ThinkingBlock)
        {
            if (_job is null)
                ToggleSetting("show-thinking", preserveScroll: true, anchorRow: mouse.Row);
        }
        else if (hit.Kind == MouseHitKind.TranscriptLink && !string.IsNullOrWhiteSpace(hit.Action))
        {
            var result = _clipboard.CopyText(hit.Action);
            _osc52Copy?.Invoke(hit.Action);
            _status = result.Success || _osc52Copy is not null
                ? $"已复制链接：{TerminalText.Clip(hit.Action, 48)}"
                : "复制链接失败：" + (result.Error ?? "未知原因");
        }
        else if (hit.Kind == MouseHitKind.Composer)
        {
            _composer.SetCursor(hit.Index);
            CloseCompletion();
            Dirty = true;
        }
    }

    private void ScrubTranscriptScrollbar(int mouseRow, int maxScroll)
    {
        if (_lastFrame?.Mouse is not { TranscriptScrollbarTop: >= 0 } regions) return;
        var effectiveMax = Math.Max(maxScroll, regions.TranscriptMaxScroll);
        if (effectiveMax <= 0) return;
        var span = Math.Max(1, regions.TranscriptScrollbarBottom - regions.TranscriptScrollbarTop);
        var ratio = Math.Clamp((mouseRow - regions.TranscriptScrollbarTop) / (double)span, 0.0, 1.0);
        // Top of scrollbar == maxScroll (oldest); bottom == 0 (latest).
        _scroll = (int)Math.Round((1.0 - ratio) * effectiveMax);
        if (_scroll == 0) _unseenLines = 0;
        MarkUserScrollChanged();
        Dirty = true;
    }

    private void ScrubPickerScrollbar(int mouseRow)
    {
        if (_picker is null || _lastFrame?.Mouse is not { PickerScrollbarTop: >= 0, PickerTotalItems: > 1 } regions) return;
        var span = Math.Max(1, regions.PickerScrollbarBottom - regions.PickerScrollbarTop);
        var ratio = Math.Clamp((mouseRow - regions.PickerScrollbarTop) / (double)span, 0.0, 1.0);
        var targetIndex = (int)Math.Round(ratio * (regions.PickerTotalItems - 1));
        _picker.SelectIndex(targetIndex);
        Dirty = true;
    }

    private void ActivateStatusAction(string? action, FuiTranscriptSelection? priorSelection = null)
    {
        if (action == "copy-selection")
        {
            if (priorSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel))
                CopyTranscriptSelection(sel);
            return;
        }
        if (action == "clear-selection")
        {
            _status = "已取消选区";
            return;
        }
        if (action == "jump-latest")
        {
            JumpToLatest();
            return;
        }
        if (action == "status-pill")
        {
            if (_busy) Stop();
            else TriggerUiAction("stats");
            return;
        }
        if (_dialog is { IsExtensionDialog: true }) return;
        if (_job is not null)
        {
            if (_job.Cancellable && string.Equals(_job.Id, action, StringComparison.Ordinal))
                _job.Lifetime.Cancel();
            return;
        }
        if (action is "model" or "mode" or "tools-hub" or "settings")
        {
            var sameToolbarViewOpen = IsToolbarViewOpen(action);
            if (_picker is not null) ClosePicker();
            if (_dialog is { IsExtensionDialog: false }) CloseDialog(invokeCancel: true);
            if (_keyCaptureAction is not null) _keyCaptureAction = null;
            if (_inlineEdit is { Kind: "setting" }) CancelInlineEdit(reopenSettings: false);
            if (sameToolbarViewOpen)
            {
                Dirty = true;
                return;
            }
        }
        if (action == "tools-hub")
        {
            OpenToolsHub();
            return;
        }
        if (action == "settings")
        {
            OpenSettings();
            return;
        }
        if (action is not ("model" or "thinking" or "mode" or "agents" or "usage" or "context" or "queue" or "doctor"))
            return;
        TriggerUiAction(action);
    }

    private bool IsToolbarViewOpen(string action) => action switch
    {
        "model" => _picker is not null && _pickerAction is "model" or "model-effort",
        "mode" => _picker is not null && _pickerAction == "mode",
        "tools-hub" => _picker is not null && _pickerAction == "tools-hub",
        "settings" =>
            (_picker is not null && _pickerAction is "settings" or "theme" or "border-color" or
                "status-segments" or "math-syntax" or "math-size" or "keys" or "title-model") ||
            (_dialog is { IsExtensionDialog: false } dlg &&
                dlg.Id is "dialog:border-color" or "studio:layout" or "confirm:config-reset") ||
            _keyCaptureAction is not null ||
            _inlineEdit is { Kind: "setting" },
        _ => false
    };

    private void ActivateHeaderAction(string? action)
    {
        switch (action)
        {
            case "panel-left":
                HandleAltL();
                return;
            case "panel-right":
                HandleAltR();
                return;
            case "commands":
                if (_job is null) Commands();
                return;
            case "rename":
                if (_job is null) HandleBareRename(fromMouse: true);
                return;
            case "host-elevation":
                if (_job is null) OpenHostElevationDialog();
                return;
            case "move" or "resume" or "model":
                if (_job is null && FuiCommands.Get(action) is { } cmd && CanRun(cmd)) Run(cmd, "");
                return;
        }
    }

    private void ActivateComposerHintAction(string? action)
    {
        switch (action)
        {
            case "inline-submit":
                SubmitInlineEdit();
                return;
            case "inline-cancel":
                CancelInlineEdit();
                return;
            case "picker-accept":
                if (_picker is not null) AcceptPickerCurrent();
                return;
            case "picker-close":
                if (_picker is not null) ClosePicker();
                return;
            case "stop":
                Stop();
                return;
            case "toggle-enter":
                if (_job is null) ToggleSetting("enter-scheme");
                return;
            case "submit":
                Submit();
                return;
            case "busy-steer":
                SubmitBusyPrompt(FuiEnterAction.Steer);
                return;
            case "busy-queue":
                SubmitBusyPrompt(FuiEnterAction.Queue);
                return;
            case "cycle-mode":
                CyclePermissionMode();
                return;
            case "attach":
                if (_job is null && FuiCommands.Get("attach") is { } attachCmd && CanRun(attachCmd)) Run(attachCmd, "");
                return;
            case "settings":
                if (_job is null) OpenSettings();
                return;
            case "toggle-markdown-preview":
                if (_composerMarkdownPreview) ToggleComposerMarkdownPreview();
                return;
        }
    }

    private void ActivateDockAction(string? action)
    {
        switch (action)
        {
            case "plan-dock-toggle":
                var nextMode = string.Equals(_planDockMode, "expanded", StringComparison.OrdinalIgnoreCase)
                    ? "compact"
                    : "expanded";
                SetSetting("plan-dock", nextMode, announce: false);
                _status = nextMode == "expanded" ? "计划栏：已展开全部步骤" : "计划栏：已切换为紧凑模式";
                return;
            case "plan":
                if (_job is null && FuiCommands.Get("plan") is { } planCmd && CanRun(planCmd)) Run(planCmd, "");
                return;
            case "shell-cancel":
                if (_job is { Id: "shell", Cancellable: true } shellJob) shellJob.Lifetime.Cancel();
                return;
            case "bg":
                TriggerUiAction("bg");
                return;
            case "dequeue":
                if (_job is null && _busyPrompt is null) TryDequeueLastBusyPrompt();
                return;
            case "thoughts":
                if (_job is null) ToggleSetting("show-thinking");
                return;
            case "working":
                if (_job is not null) return;
                var target = CurrentPlan.HasItems ? "plan" : _agentActivity.Jobs.Count > 0 ? "agents" : "stats";
                TriggerUiAction(target);
                return;
        }
    }

    private void ActivateWelcomeAction(string? action)
    {
        if (_job is not null) return;
        switch (action)
        {
            case "commands": Commands(); return;
            case "attach":
                TriggerUiAction("attach");
                return;
            case "help": OpenHelpModal(); return;
        }
    }

    private void ActivateSidebarBodyAction(string action)
    {
        if (action == "rename") { _sidePanelFocused = false; _rightPanelFocused = false; HandleBareRename(fromMouse: true); return; }
        if (action == "stop") { Stop(); return; }
        if (action == "changes-refresh") { RefreshSidebarChanges(force: true); _status = "正在刷新 Git 变更…"; return; }
        if (action == "context-refresh") { RefreshSidebarContext(force: true); _status = "正在刷新上下文采样…"; return; }
        if (_job is not null) return;
        if (action.StartsWith("diff:", StringComparison.Ordinal))
        {
            var path = action[5..];
            if (FuiCommands.Get("diff") is { } diffCmd && CanRun(diffCmd, path))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(diffCmd, path);
            }
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        TriggerUiAction(action);
    }

    private void SelectPicker(int index)
    {
        if (_picker is not { } picker) return;
        var view = picker.View;
        if (index < 0 || index >= view.Items.Count ||
            FuiChoiceGroups.IsGroup(view.Items[index])) return;
        var current = view.Selected;
        if (current == index) return;
        var key = index > current ? ConsoleKey.DownArrow : ConsoleKey.UpArrow;
        for (var guard = 0; guard <= view.Items.Count; guard++)
        {
            picker.Edit(new('\0', key, false, false, false), 1);
            var next = picker.View.Selected;
            if (next == index) return;
            if (next == current) return;
            current = next;
        }
    }

    private bool HandleEnterKey(ConsoleKeyInfo key)
    {
        if (key.Key != ConsoleKey.Enter) return false;
        if (_providerSetup is not null && key.Modifiers == 0)
        {
            Submit();
            return true;
        }
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var action = FuiEnterProfiles.Resolve(_settings, _busy, ctrl, shift, alt);
        switch (action)
        {
            case FuiEnterAction.Newline:
                _composer.InsertNewline();
                break;
            case FuiEnterAction.Send:
                Submit();
                break;
            case FuiEnterAction.Steer:
            case FuiEnterAction.Queue:
                SubmitBusyPrompt(action);
                break;
        }
        return true;
    }

    private void CancelPendingBusyPrompt()
    {
        try { _busyPromptCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SubmitBusyPrompt(FuiEnterAction action)
    {
        ExitComposerMarkdownPreview();
        if (action is not (FuiEnterAction.Steer or FuiEnterAction.Queue)) return;
        ObserveBusyPrompt();
        if (_busyPrompt is not null)
        {
            _status = action == FuiEnterAction.Steer ? "插话仍在确认" : "排队仍在确认";
            Dirty = true;
            return;
        }
        var rawDraft = _composer.Text;
        var rawExpanded = _composer.HasAtoms ? _composer.ExpandText() : rawDraft;
        // Command/shell/queue prefixes must come from user-typed raw draft text, never from an expanded paste atom.
        if (IsLocalCommand(rawDraft))
        {
            Submit();
            return;
        }
        if (ComposerInputExtractor.TryParseShellCommand(rawDraft, out var includeInContext, out _))
        {
            var shellCommand = rawDraft.StartsWith("!!", StringComparison.Ordinal)
                ? rawExpanded[2..].Trim()
                : rawExpanded[1..].Trim();
            if (shellCommand.Length > 0)
            {
                RunComposerShellCommand(rawExpanded, shellCommand, includeInContext);
                return;
            }
        }
        var effectiveAction = action;
        var text = rawExpanded;
        if (ComposerInputExtractor.TryParseQueueShorthand(rawDraft, out _))
        {
            var queueBody = rawExpanded[2..].Trim();
            if (queueBody.Length > 0)
            {
                effectiveAction = FuiEnterAction.Queue;
                text = queueBody;
            }
        }
        if (string.IsNullOrWhiteSpace(text) &&
            !_attachments.Any(file => file.MimeType is not null || file.Source == FileAttachmentSource.External))
        {
            _status = "草稿为空";
            Dirty = true;
            return;
        }
        if (_active is not IFuiBusyPromptSession input)
        {
            Error("当前会话未提供运行中插话/排队入口；草稿已保留。");
            return;
        }

        if (_settings.EmojiAutocomplete == "auto") text = EmojiShortcodes.ExpandCompletedShortcodes(text);
        var revision = _composer.Revision;
        var segments = ComposerInputExtractor.SplitQueuedMessages(text);
        var needsExtraction = _attachments.Count != 0 || ComposerInputExtractor.HasPotentialReference(text);
        var attached = _attachments.ToArray();
        var activeSession = _active;
        var progress = new BusyPromptProgress { RemainingSegments = [.. segments] };
        _busyPromptCts?.Dispose();
        var promptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var promptToken = promptCts.Token;
        _busyPromptCts = promptCts;
        _busyPromptProgress = progress;
        _busyPromptAction = effectiveAction;
        _busyPromptRevision = revision;
        _busyPromptFiles = attached;
        _busyPromptHistoryText = rawExpanded;
        _busyPromptDraft = _composer.HasAtoms ? _composer.ExportDraft() : null;
        _status = effectiveAction == FuiEnterAction.Steer ? "正在提交插话" : "正在排队";
        if (!needsExtraction && segments.Count == 1)
        {
            var single = segments[0];
            _busyPrompt = Invoke(() => effectiveAction == FuiEnterAction.Steer
                ? input.SteerAsync(single, promptToken)
                : input.QueueAsync(single, promptToken));
        }
        else
        {
            var files = Files();
            var project = activeSession.Project;
            _busyPrompt = Task.Run(async () =>
            {
                for (var i = 0; i < segments.Count; i++)
                {
                    promptToken.ThrowIfCancellationRequested();
                    var stepAction = i == 0 ? effectiveAction : FuiEnterAction.Queue;
                    var stepFiles = i == 0 ? attached : Array.Empty<FileAttachment>();
                    var extracted = await ComposerInputExtractor.ExtractAsync(
                        segments[i], stepFiles, files, project, promptToken);
                    promptToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(extracted.Text) &&
                        !extracted.Attachments.Any(f => f.MimeType is not null || f.Source == FileAttachmentSource.External))
                    {
                        progress.SentCount = i + 1;
                        progress.RemainingSegments = segments.Skip(i + 1).ToArray();
                        continue;
                    }
                    var prepared = extracted.Attachments.Length == 0
                        ? new FuiPrompt(extracted.Text, [])
                        : await files.PrepareAsync(extracted.Text, extracted.Attachments, promptToken);
                    promptToken.ThrowIfCancellationRequested();
                    if (prepared.Images.Count > 0)
                    {
                        if (activeSession is not IFuiBusyAttachmentSession mediaInput)
                            throw new InvalidOperationException("当前会话未提供带图插话/排队入口；草稿已保留。");
                        if (stepAction == FuiEnterAction.Steer)
                            await mediaInput.SteerWithImagesAsync(prepared.Text, prepared.Images, promptToken);
                        else
                            await mediaInput.QueueWithImagesAsync(prepared.Text, prepared.Images, promptToken);
                    }
                    else
                    {
                        if (stepAction == FuiEnterAction.Steer)
                            await input.SteerAsync(prepared.Text, promptToken);
                        else
                            await input.QueueAsync(prepared.Text, promptToken);
                    }
                    progress.SentCount = i + 1;
                    progress.RemainingSegments = segments.Skip(i + 1).ToArray();
                }
            }, promptToken);
        }
        Dirty = true;
        ObserveBusyPrompt();
    }

    private static bool IsLocalCommand(string text) =>
        text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal) &&
        !text.StartsWith("/skill:", StringComparison.Ordinal);

    private void ObserveBusyPrompt()
    {
        if (_busyPrompt is not { IsCompleted: true } submitted) return;
        _busyPrompt = null;
        var cts = _busyPromptCts;
        _busyPromptCts = null;
        var progress = _busyPromptProgress;
        _busyPromptProgress = null;
        var canceledByHost = cts?.IsCancellationRequested == true && !token.IsCancellationRequested;
        cts?.Dispose();
        var files = _busyPromptFiles;
        var historyText = _busyPromptHistoryText;
        var historyDraft = _busyPromptDraft;
        _busyPromptFiles = [];
        _busyPromptHistoryText = null;
        _busyPromptDraft = null;
        Dirty = true;
        try
        {
            submitted.GetAwaiter().GetResult();
            if (_composer.Revision == _busyPromptRevision)
            {
                var taken = _composer.Take();
                RecordInputHistory(historyText ?? taken, historyDraft);
            }
            foreach (var file in files) _attachments.Remove(file);
            _status = _busyPromptAction == FuiEnterAction.Steer ? "插话已提交" : "已排队";
        }
        catch (OperationCanceledException) when (canceledByHost)
        {
            var sentCount = progress?.SentCount ?? 0;
            if (sentCount > 0)
            {
                foreach (var file in files) _attachments.Remove(file);
                if (_composer.Revision == _busyPromptRevision)
                {
                    var remainingText = FormatRemainingQueueDraft(progress?.RemainingSegments ?? []);
                    _composer.Replace(remainingText, remainingText.Length);
                }
            }
            _status = sentCount > 0
                ? $"已提交前 {sentCount} 条，剩余已保留"
                : "运行状态变化，草稿已保留";
        }
        catch (Exception error)
        {
            var sentCount = progress?.SentCount ?? 0;
            if (sentCount > 0)
            {
                foreach (var file in files) _attachments.Remove(file);
                if (_composer.Revision == _busyPromptRevision)
                {
                    var remainingText = FormatRemainingQueueDraft(progress?.RemainingSegments ?? []);
                    _composer.Replace(remainingText, remainingText.Length);
                }
            }
            _status = _busyPromptAction == FuiEnterAction.Steer ? "插话失败" : "排队失败";
            var msg = error.GetBaseException().Message;
            Error(sentCount > 0 ? $"已提交前 {sentCount} 条，剩余已保留在草稿：{msg}" : msg);
        }
    }

    private static string FormatRemainingQueueDraft(string[] remaining)
    {
        if (remaining.Length <= 1) return remaining.Length == 1 ? remaining[0] : "";
        return string.Join("\n", remaining.Select((segment, index) => $"{index + 1}. {segment}"));
    }

    private void Submit()
    {
        ExitComposerMarkdownPreview();
        var rawDraft = _composer.Text;
        var draftSnapshot = _composer.HasAtoms ? _composer.ExportDraft() : null;
        var document = _composer.HasAtoms
            ? _composer.BuildPromptDocument(_settings.LargePasteLines)
            : PromptDocument.FromDraft(rawDraft, null, _settings.LargePasteLines);
        var text = document.ToVerbatimText();
        if (_providerSetup is not null)
        {
            SubmitProviderSetup(text);
            return;
        }
        if (string.IsNullOrWhiteSpace(text) && !HasStandaloneAttachment(_attachments))
            return;
        // Only treat leading '/' or '!' as local command/shell syntax when typed directly in raw draft text,
        // never when produced by expanding a folded paste atom.
        if (rawDraft.StartsWith('/'))
        {
            if (rawDraft.StartsWith("//", StringComparison.Ordinal)) text = text[1..];
            else if (!rawDraft.StartsWith("/skill:", StringComparison.Ordinal))
            {
                var command = text.TrimEnd();
                if (command.Equals("/paste", StringComparison.OrdinalIgnoreCase))
                {
                    if (CanRun(FuiCommands.Get("paste")!))
                    {
                        TakeComposerText();
                        PasteClipboardImage();
                    }
                }
                else SubmitCommand(text);
                return;
            }
        }
        if (ComposerInputExtractor.TryParseShellCommand(rawDraft, out var includeInContext, out _))
        {
            var shellCommand = rawDraft.StartsWith("!!", StringComparison.Ordinal)
                ? text[2..].Trim()
                : text[1..].Trim();
            if (shellCommand.Length > 0)
            {
                RunComposerShellCommand(text, shellCommand, includeInContext);
                return;
            }
        }
        if (_busy || _send is not null || _stop is not null || _job is not null) return; // Keep the next draft editable.
        var modelText = document.ToModelText();
        if (rawDraft.StartsWith("//", StringComparison.Ordinal) && modelText.StartsWith("//", StringComparison.Ordinal))
            modelText = modelText[1..];
        if (_settings.EmojiAutocomplete == "auto") modelText = EmojiShortcodes.ExpandCompletedShortcodes(modelText);
        var inputParts = document.ToInputParts();
        var displayText = _composer.HasAtoms ? rawDraft : null;
        if (_attachments.Count != 0 || ComposerInputExtractor.HasPotentialReference(modelText))
        {
            SendWithContext(modelText, text, inputParts, displayText, draftSnapshot);
            return;
        }
        Send(new FuiPrompt(modelText, [], inputParts, displayText), historyText: text, draftSnapshot: draftSnapshot);
    }

    private static bool HasStandaloneAttachment(IReadOnlyList<FileAttachment> files) =>
        files.Any(file => file.MimeType is not null ||
                          file.Source == FileAttachmentSource.External ||
                          file.Kind is FileAttachmentKind.Document or FileAttachmentKind.Directory
                              or FileAttachmentKind.Archive or FileAttachmentKind.Binary);

    private void PasteClipboardImage(bool insertChip = false)
    {
        if (_attachments.Count >= ProjectFiles.MaxAttachments)
        {
            Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。");
            return;
        }
        Begin("paste-image", async ct =>
        {
            var clip = await Files().ReadClipboardImageAsync(ct);
            return insertChip ? new Result(Files: [clip]) : new Result(File: clip);
        }, cancellable: true);
    }

    private void Send(FuiPrompt prompt, string? historyText = null, IReadOnlyList<string>? autoAttachedPaths = null,
        ComposerDraftState? draftSnapshot = null)
    {
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        MarkUserScrollChanged();
        ResetWheelGestures();
        _busy = true;
        _busySince ??= Stopwatch.GetTimestamp();
        _tokenSpeed.BeginTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
        _status = autoAttachedPaths is { Count: > 0 }
            ? $"发送中 · 自动附加 {autoAttachedPaths.Count} 项"
            : "发送中";
        var hasStructuredParts = prompt.Parts is { Count: > 0 } p &&
                                 (p.Count > 1 || p.Any(x => x.Kind != ChatInputPartKind.Text));
        var acknowledged = Invoke(() =>
        {
            if (_active is IFuiStructuredPromptSession structured && (prompt.Images.Count > 0 || hasStructuredParts))
                return structured.SendStructuredAsync(prompt.ToChatPayload(), token);
            return prompt.Images.Count == 0
                ? _active.SendAsync(prompt.Text, token)
                : _active is IChatAttachments images ? images.SendWithImagesAsync(prompt.Text, prompt.Images, token)
                : throw new InvalidOperationException("当前会话没有图片发送入口。");
        });
        _pendingSendDraft = draftSnapshot;
        _send = new(acknowledged, _composer.Revision, [.. _attachments], historyText);
        ObserveSend();
    }

    private void ObserveSend()
    {
        if (_send is not { Acknowledged.IsCompleted: true } sent) return;
        _send = null;
        var draftSnapshot = _pendingSendDraft;
        _pendingSendDraft = null;
        Dirty = true;
        try
        {
            sent.Acknowledged.GetAwaiter().GetResult();
            if (_drainingBackgroundTab)
            {
                var tab = _tabs[_activeTabIndex];
                if (tab.SavedDraftRevision == sent.DraftRevision)
                {
                    tab.Draft = null;
                    _lastFoldedPasteToken = null;
                    RecordInputHistory(sent.HistoryText ?? draftSnapshot?.Text, draftSnapshot);
                }
            }
            else if (_composer.Revision == sent.DraftRevision)
            {
                var taken = _composer.Take();
                _lastFoldedPasteToken = null;
                RecordInputHistory(sent.HistoryText ?? taken, draftSnapshot);
            }
            foreach (var file in sent.Files) _attachments.Remove(file);
        }
        catch (Exception error)
        {
            _busy = false;
            _status = "发送失败";
            Error(error.GetBaseException().Message);
            NotifyEvent(FuiNotificationEventKind.Error,
                $"{ProjectShortName()} · 发送失败 · {TerminalText.SingleLine(error.GetBaseException().Message)}");
        }
    }

    private void Stop()
    {
        if ((!_busy && _approvals.Count == 0) || _stopping || _stop is not null) return;
        _stopping = true;
        _status = "正在停止";
        _stop = Invoke(() => _active.StopAsync(token));
    }

    private void Info(string text, IReadOnlyList<TuiImage>? images = null)
    {
        AppendLine("info", text, images: images);
        _scroll = 0;
        MarkUserScrollChanged();
    }

    private static Task Invoke(Func<Task> command)
    {
        try { return command(); }
        catch (Exception e) { return Task.FromException(e); }
    }

    private void Observe(ref Task? task, Action onError)
    {
        if (task is not { IsCompleted: true } finished) return;
        task = null;
        try { finished.GetAwaiter().GetResult(); }
        catch (Exception e)
        {
            AppendLine("error", e.GetBaseException().Message);
            Dirty = true;
            onError();
        }
    }

    public async Task FinishAsync()
    {
        try
        {
            CancelPendingBusyPrompt();
            CancelAutoTitle();
            var finishJob = _job is { } job ? FinishJobAsync(job) : Task.CompletedTask;
            await Task.WhenAll(new[] { finishJob, _reply, _send?.Acknowledged, _busyPrompt, _stop, _release, (Task?)_subagentControlTask }.OfType<Task>());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            DetachExtensionInteraction(_active);
            FailClosedPendingInteractionDialogs(markDisposed: true);
            (_active as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
            _busyPromptCts?.Dispose();
            _busyPromptCts = null;
            _job?.Lifetime.Dispose();
            await DisposeAllTabsAsync();
        }
    }

    private async Task FinishJobAsync(Job job)
    {
        if (job.Cancellable) job.Lifetime.Cancel();
        try
        {
            var result = await job.Task;
            if (result.Action?.Replacement is { } next && !ReferenceEquals(next, _active)) await next.DisposeAsync();
            if (result.NewTab is { } newTab && !ReferenceEquals(newTab, _active)) await newTab.DisposeAsync();
        }
        catch (OperationCanceledException) when (job.Lifetime.IsCancellationRequested) { }
    }
}
