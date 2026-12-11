using FuFuCode.Core;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private int _unseenLines;
    // Left panel state (backwards-compatible with SidePanel* properties)
    private bool _sidePanelOpen;
    private bool _sidePanelFocused;
    private bool _sidePanelZoomed;
    private string _sidePanelId = FuiSidePanelCatalog.NormalizeId(null);
    private double _sidePanelRatio = FuiSidePanelCatalog.DefaultRatio;
    private bool _sidePanelTimeline = true;
    private int _sidePanelScroll;
    private bool _sidePanelTimelinePreview;
    private int _sidePanelPreviewTurn = -1;
    private int _sidePanelPreviewScroll;
    private int _sidePanelTimelinePage = -1;

    // Right panel state (panel r — dual sidebar support matching FuFuCode Desktop)
    private bool _rightPanelOpen;
    private bool _rightPanelFocused;
    private bool _rightPanelZoomed;
    private string _rightPanelId = FuiSidePanelCatalog.NormalizeId("plan");
    private double _rightPanelRatio = FuiSidePanelCatalog.DefaultRightRatio;
    private bool _rightPanelTimeline = true;

    private void InitNavigationSettings(FuiSettings settings)
    {
        _sidePanelOpen = settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(settings.SidePanelId);
        _sidePanelRatio = settings.SidePanelRatio;
        _sidePanelTimeline = settings.SidePanelTimeline;
        _rightPanelOpen = settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(settings.RightPanelId);
        _rightPanelRatio = settings.RightPanelRatio;
        _rightPanelTimeline = settings.RightPanelTimeline;
    }
    private int _rightPanelScroll;
    private bool _rightPanelTimelinePreview;
    private int _rightPanelPreviewTurn = -1;
    private int _rightPanelPreviewScroll;
    private int _rightPanelTimelinePage = -1;
    private string? _cachedWorkspaceKey;
    private FuiWorkspaceStatus _cachedWorkspace = new("未知", "未知", false);
    private string? _cachedShellLabel;
    private string? _cachedBuildLabel;

    private void InvalidateWorkspaceStatusCache()
    {
        _cachedWorkspaceKey = null;
        _cachedShellLabel = null;
        _cachedBuildLabel = null;
    }

    private string CurrentShellLabel() => _cachedShellLabel ??= FuiDoctor.ShortShellLabel();

    private string CurrentBuildLabel() => _cachedBuildLabel ??= FuiDoctor.ShortBuildLabel();

    private FuiWorkspaceStatus CurrentWorkspaceStatus()
    {
        var dataRoot = _dataRoot ?? _terminalState?.DataRoot;
        var project = _active.Project;
        var key = $"{dataRoot}\0{project}";
        if (!string.Equals(_cachedWorkspaceKey, key, StringComparison.Ordinal))
        {
            _cachedWorkspace = FuiDoctor.ResolveWorkspace(dataRoot, project);
            _cachedWorkspaceKey = key;
        }
        return _cachedWorkspace;
    }

    // Divider drag state: 0 = none, 1 = left divider, 2 = right divider
    private int _draggingDivider;

    private int _lastTerminalWidth;
    private int _lastSidebarWidth;
    private int _lastSidebarMaxScroll;
    private int _lastRightSidebarWidth;
    private int _lastRightSidebarMaxScroll;
    private TerminalFrame? _lastFrame;
    private Task<ChangeRangeReport>? _sidebarChangesTask;
    private ChangeRangeReport? _sidebarChangesReport;
    private string? _sidebarChangesProject;
    private Task<FuiSessionInfo?>? _sidebarContextTask;
    private FuiSessionInfo? _sidebarContextInfo;
    private string? _sidebarContextSessionId;
    private bool _sidebarContextDirty = true;

    private string? CurrentSessionTitle =>
        (_active as IFuiSessionTitleSession)?.SessionTitle ?? (_active as IFuiStatusProvider)?.SessionTitle;

    internal bool SidePanelOpen => _sidePanelOpen;
    internal bool SidePanelFocused => _sidePanelFocused;
    internal string SidePanelId => _sidePanelId;
    internal bool SidePanelTimeline => _sidePanelTimeline;
    internal bool SidePanelTimelinePreview => _sidePanelTimelinePreview;
    internal int SidePanelPreviewTurn => _sidePanelPreviewTurn;
    internal int SidePanelTimelinePage => _sidePanelTimelinePage;
    internal bool RightPanelOpen => _rightPanelOpen;
    internal bool RightPanelFocused => _rightPanelFocused;
    internal string RightPanelId => _rightPanelId;
    internal bool RightPanelTimeline => _rightPanelTimeline;
    internal bool RightPanelTimelinePreview => _rightPanelTimelinePreview;
    internal int RightPanelPreviewTurn => _rightPanelPreviewTurn;
    internal int RightPanelTimelinePage => _rightPanelTimelinePage;
    internal double SidePanelRatio => _sidePanelRatio;
    internal double RightPanelRatio => _rightPanelRatio;

    internal void UpdateLayoutMetrics(int terminalWidth, int sidebarWidth, int sidebarMaxScroll,
        int rightSidebarWidth = 0, int rightSidebarMaxScroll = 0, TerminalFrame? lastFrame = null)
    {
        _lastTerminalWidth = terminalWidth;
        _lastSidebarWidth = sidebarWidth;
        _lastSidebarMaxScroll = sidebarMaxScroll;
        _lastRightSidebarWidth = rightSidebarWidth;
        _lastRightSidebarMaxScroll = rightSidebarMaxScroll;
        if (lastFrame is not null) _lastFrame = lastFrame;
        if (_sidePanelTimelinePreview)
        {
            if (_sidePanelPreviewScroll > sidebarMaxScroll) _sidePanelPreviewScroll = Math.Max(0, sidebarMaxScroll);
        }
        else if (_sidePanelScroll > sidebarMaxScroll) _sidePanelScroll = Math.Max(0, sidebarMaxScroll);
        if (_rightPanelTimelinePreview)
        {
            if (_rightPanelPreviewScroll > rightSidebarMaxScroll) _rightPanelPreviewScroll = Math.Max(0, rightSidebarMaxScroll);
        }
        else if (_rightPanelScroll > rightSidebarMaxScroll) _rightPanelScroll = Math.Max(0, rightSidebarMaxScroll);
        if (sidebarWidth == 0 && _sidePanelFocused) _sidePanelFocused = false;
        if (rightSidebarWidth == 0 && _rightPanelFocused) _rightPanelFocused = false;
    }

    private void NoteTranscriptAppended(string kind)
    {
        if (ShouldPreserveTranscriptViewport && kind is not "info")
            _unseenLines++;
    }

    private void JumpToLatest()
    {
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        MarkUserScrollChanged();
        Dirty = true;
    }

    private int _helpScroll;

    private void OpenHelpModal()
    {
        _helpScroll = 0;
        OpenPicker("help", FuiHelpOverlay.ModalTitle, [],
            options: new(PreserveOrder: true, Kind: FuiOverlayKind.Help,
                Footer: "输入 / 查看全部斜杠命令与详尽说明 · Esc / ? 关闭 · 任意打字退出"));
    }

    private bool HandleHelpModalKey(ConsoleKeyInfo key, int pageSize)
    {
        if (_picker is null || _pickerAction != "help") return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.F1 || key.Key == ConsoleKey.Enter ||
            (ctrl && key.Key == ConsoleKey.C) ||
            (!ctrl && !alt && key.KeyChar is '?' or '？'))
        {
            ClosePicker();
            return true;
        }
        var maxScroll = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 40);
        if (key.Key == ConsoleKey.UpArrow)
        {
            _helpScroll = Math.Max(0, _helpScroll - 1);
            return true;
        }
        if (key.Key == ConsoleKey.DownArrow)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + 1);
            return true;
        }
        if (key.Key == ConsoleKey.PageUp)
        {
            _helpScroll = Math.Max(0, _helpScroll - Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.PageDown)
        {
            _helpScroll = Math.Min(maxScroll, _helpScroll + Math.Max(1, pageSize));
            return true;
        }
        if (key.Key == ConsoleKey.Home)
        {
            _helpScroll = 0;
            return true;
        }
        if (key.Key == ConsoleKey.End)
        {
            _helpScroll = maxScroll;
            return true;
        }
        // Any printable character (including '/') closes Help and flows straight into the composer.
        if (!ctrl && !alt && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            ClosePicker();
            return false;
        }
        return true;
    }

    private void HandleCtrlL()
    {
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < FuiSidePanelCatalog.MinTotalColumns)
        {
            _status = $"窗口宽度不足（需 ≥ {FuiSidePanelCatalog.MinTotalColumns} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        if (!_sidePanelOpen)
        {
            _sidePanelOpen = true;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            _sidePanelScroll = 0;
            PersistSidePanelSettings();
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {FuiSidePanelCatalog.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else if (!_sidePanelFocused)
        {
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            EnsureSidebarPanelData();
            _status = $"左侧栏 · {FuiSidePanelCatalog.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else
        {
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            PersistSidePanelSettings();
            _status = "已关闭左侧栏";
        }
        Dirty = true;
    }

    private void CloseSidePanel(FuiSidePanelSide side)
    {
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            if (!_sidePanelOpen) return;
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            _status = "已关闭左侧栏";
        }
        else
        {
            if (!_rightPanelOpen) return;
            _rightPanelOpen = false;
            _rightPanelFocused = false;
            _status = "已关闭右侧栏";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void HandleAltL()
    {
        if (_sidePanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Left);
            return;
        }
        var minCols = _rightPanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（需 ≥ {minCols} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        _sidePanelOpen = true;
        _sidePanelFocused = true;
        _rightPanelFocused = false;
        _sidePanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"左侧栏 · {FuiSidePanelCatalog.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        Dirty = true;
    }

    private void HandleAltR()
    {
        if (_rightPanelOpen)
        {
            CloseSidePanel(FuiSidePanelSide.Right);
            return;
        }
        var minCols = _sidePanelOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            _status = $"窗口宽度不足（双侧栏需 ≥ {minCols} 列）";
            Dirty = true;
            return;
        }
        _rightPanelOpen = true;
        _rightPanelFocused = true;
        _sidePanelFocused = false;
        _rightPanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"右侧栏 · {FuiSidePanelCatalog.Find(_rightPanelId)?.Title ?? _rightPanelId}";
        Dirty = true;
    }

    private void RunPanelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            var tabs = BuildSidePanelTabs();
            var choices = new List<FuiChoice>();
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"l:{tab.Id}", $"[左栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _sidePanelId && _sidePanelOpen ? "左侧当前打开" : "打开并聚焦左侧栏 (/panel l)"));
            }
            foreach (var tab in tabs)
            {
                var badge = tab.Badge is { Length: > 0 } b ? $" ({b})" : "";
                choices.Add(new($"r:{tab.Id}", $"[右栏] {tab.Icon} {tab.Title}{badge}",
                    tab.Id == _rightPanelId && _rightPanelOpen ? "右侧当前打开" : "打开并聚焦右侧栏 (/panel r)"));
            }
            choices.Add(new("l:timeline", $"[左栏] 会话刻度：{(_sidePanelTimeline ? "已展开" : "已收起")}", "切换左侧栏内会话刻度"));
            choices.Add(new("r:timeline", $"[右栏] 会话刻度：{(_rightPanelTimeline ? "已展开" : "已收起")}", "切换右侧栏内会话刻度"));
            choices.Add(new("layout", "⚙ 界面与双侧栏交互调优（滑条 / 开关 / 实时预览）", "打开 GUI 调优弹窗 (/panel layout)"));
            OpenPicker("panel", "左右侧栏面板 (panel l / r)", choices, options: new(PreserveOrder: true));
            return;
        }

        if (arg.Equals("layout", StringComparison.OrdinalIgnoreCase))
        {
            OpenLayoutStudioDialog();
            return;
        }

        var parts = arg.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var side = FuiSidePanelSide.Left;
        var verbIndex = 0;
        if (parts[0].Equals("l", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("left", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Left;
            verbIndex = 1;
        }
        else if (parts[0].Equals("r", StringComparison.OrdinalIgnoreCase) ||
                 parts[0].Equals("right", StringComparison.OrdinalIgnoreCase))
        {
            side = FuiSidePanelSide.Right;
            verbIndex = 1;
        }

        var lower = verbIndex < parts.Length ? parts[verbIndex].ToLowerInvariant() : "toggle";
        ExecuteSidePanelAction(side, lower);
    }

    private void ApplyPanelPickerChoice(string value)
    {
        if (value == "layout")
            OpenLayoutStudioDialog();
        else if (value.StartsWith("r:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Right, value[2..]);
        else if (value.StartsWith("l:", StringComparison.Ordinal))
            ExecuteSidePanelAction(FuiSidePanelSide.Left, value[2..]);
        else
            OpenSidePanel(value, focus: true, FuiSidePanelSide.Left);
    }

    private void ExecuteSidePanelAction(FuiSidePanelSide side, string lower)
    {
        var label = side == FuiSidePanelSide.Left ? "左侧栏" : "右侧栏";
        if (lower == "toggle")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (_sidePanelOpen)
                {
                    _sidePanelOpen = false;
                    _sidePanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭左侧栏";
                }
                else OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
            }
            else
            {
                if (_rightPanelOpen)
                {
                    _rightPanelOpen = false;
                    _rightPanelFocused = false;
                    PersistSidePanelSettings();
                    _status = "已关闭右侧栏";
                }
                else OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
            }
            Dirty = true;
            return;
        }
        if (lower == "focus")
        {
            OpenSidePanel(side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId, focus: true, side);
            return;
        }
        if (lower == "zoom")
        {
            if (side == FuiSidePanelSide.Left)
            {
                if (!_sidePanelOpen) OpenSidePanel(_sidePanelId, focus: true, FuiSidePanelSide.Left);
                _sidePanelZoomed = !_sidePanelZoomed;
                _status = _sidePanelZoomed ? "左侧栏已放大" : "左侧栏已恢复默认宽度";
            }
            else
            {
                if (!_rightPanelOpen) OpenSidePanel(_rightPanelId, focus: true, FuiSidePanelSide.Right);
                _rightPanelZoomed = !_rightPanelZoomed;
                _status = _rightPanelZoomed ? "右侧栏已放大" : "右侧栏已恢复默认宽度";
            }
            Dirty = true;
            return;
        }
        if (lower is "timeline" or "ticks" or "刻度")
        {
            TogglePanelTimeline(side);
            return;
        }
        if (FuiSidePanelCatalog.Find(lower) is { } target)
        {
            OpenSidePanel(target.Id, focus: true, side);
            return;
        }
        Error($"未知{label}操作：{lower}。可选：info、plan、agents、jobs、context、changes、toggle、focus、zoom、timeline。");
    }

    internal void TogglePanelTimeline(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimeline = !_sidePanelTimeline;
            if (!_sidePanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = _sidePanelTimeline ? "左侧栏：已展开会话刻度" : "左侧栏：已收起会话刻度";
        }
        else
        {
            _rightPanelTimeline = !_rightPanelTimeline;
            if (!_rightPanelTimeline) ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = _rightPanelTimeline ? "右侧栏：已展开会话刻度" : "右侧栏：已收起会话刻度";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void ExitTimelinePreview(FuiSidePanelSide side)
    {
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelTimelinePreview = false;
            _sidePanelPreviewTurn = -1;
            _sidePanelPreviewScroll = 0;
            _sidePanelTimelinePage = -1;
        }
        else
        {
            _rightPanelTimelinePreview = false;
            _rightPanelPreviewTurn = -1;
            _rightPanelPreviewScroll = 0;
            _rightPanelTimelinePage = -1;
        }
    }

    private void HandleTimelineClick(FuiSidePanelSide side, int turnIndex, int scrollOffset, int maxScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? 0) : (regions?.RightTimelinePage ?? 0);
        var targets = isLeft ? regions?.LeftTimelineTicks : regions?.RightTimelineTicks;
        string? snippet = null;
        if (turnIndex >= 0 && targets is not null)
        {
            foreach (var target in targets.Values)
            {
                if (target.TurnIndex == turnIndex)
                {
                    snippet = target.Preview;
                    if (scrollOffset < 0) scrollOffset = target.ScrollOffset;
                    break;
                }
            }
        }
        var shortSnippet = string.IsNullOrWhiteSpace(snippet)
            ? ""
            : "：" + TerminalText.Clip(snippet, 28);

        ref var previewOpen = ref (isLeft ? ref _sidePanelTimelinePreview : ref _rightPanelTimelinePreview);
        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        ref var previewScroll = ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll);
        ref var timelinePage = ref (isLeft ? ref _sidePanelTimelinePage : ref _rightPanelTimelinePage);

        if (!previewOpen)
        {
            previewOpen = true;
            timelinePage = currentPage;
            var offsetInPage = turnIndex >= 0 ? Math.Max(0, turnIndex - currentPage * FuiSidePanelCatalog.MaxTicksPerPage) : 0;
            previewScroll = Math.Max(0, offsetInPage - 2);
            previewTurn = turnIndex;
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            _status = turnIndex >= 0
                ? $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转"
                : "会话预览 · 点击条目预览，再次点击跳转";
            Dirty = true;
            return;
        }

        if (turnIndex < 0)
        {
            _sidePanelFocused = isLeft;
            _rightPanelFocused = !isLeft;
            Dirty = true;
            return;
        }

        if (turnIndex == previewTurn)
        {
            if (scrollOffset >= 0)
            {
                _scroll = Math.Clamp(scrollOffset, 0, Math.Max(0, maxScroll));
                if (_scroll == 0) _unseenLines = 0;
                MarkUserScrollChanged();
            }
            ExitTimelinePreview(side);
            _sidePanelFocused = false;
            _rightPanelFocused = false;
            _status = $"已跳转至 #{turnIndex + 1}{shortSnippet}";
            Dirty = true;
            return;
        }

        previewTurn = turnIndex;
        _sidePanelFocused = isLeft;
        _rightPanelFocused = !isLeft;
        _status = $"预览 #{turnIndex + 1}{shortSnippet} · 再次点击跳转";
        Dirty = true;
    }

    private void ToggleActivePanelTimelinePreview()
    {
        if (_sidePanelOpen && _sidePanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Left);
            _status = "已退出左侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        if (_rightPanelOpen && _rightPanelTimelinePreview)
        {
            ExitTimelinePreview(FuiSidePanelSide.Right);
            _status = "已退出右侧栏会话刻度预览";
            Dirty = true;
            return;
        }
        var targetSide = _rightPanelOpen && (!_sidePanelOpen || _rightPanelFocused)
            ? FuiSidePanelSide.Right
            : FuiSidePanelSide.Left;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelOpen)
            HandleAltL();
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen)
            HandleAltR();
        if ((targetSide == FuiSidePanelSide.Left && !_sidePanelOpen) ||
            (targetSide == FuiSidePanelSide.Right && !_rightPanelOpen))
            return;
        if (targetSide == FuiSidePanelSide.Left && !_sidePanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Left);
        else if (targetSide == FuiSidePanelSide.Right && !_rightPanelTimeline)
            TogglePanelTimeline(FuiSidePanelSide.Right);
        HandleTimelineClick(targetSide, -1, -1, 0);
    }

    private void ChangeTimelinePage(FuiSidePanelSide side, int delta)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var regions = _lastFrame?.Mouse;
        var currentPage = isLeft ? (regions?.LeftTimelinePage ?? Math.Max(0, _sidePanelTimelinePage))
            : (regions?.RightTimelinePage ?? Math.Max(0, _rightPanelTimelinePage));
        var pageCount = Math.Max(1, isLeft ? (regions?.LeftTimelinePageCount ?? 1) : (regions?.RightTimelinePageCount ?? 1));
        var nextPage = Math.Clamp(currentPage + delta, 0, pageCount - 1);
        if (isLeft)
        {
            _sidePanelTimelinePage = nextPage;
            _sidePanelPreviewScroll = 0;
            _sidePanelPreviewTurn = -1;
            if (_sidePanelTimelinePreview) { _sidePanelFocused = true; _rightPanelFocused = false; }
        }
        else
        {
            _rightPanelTimelinePage = nextPage;
            _rightPanelPreviewScroll = 0;
            _rightPanelPreviewTurn = -1;
            if (_rightPanelTimelinePreview) { _rightPanelFocused = true; _sidePanelFocused = false; }
        }
        _status = $"会话刻度：第 {nextPage + 1}/{pageCount} 页";
        Dirty = true;
    }

    private void OpenSidePanel(string id, bool focus, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = FuiSidePanelCatalog.Find(id) ?? FuiSidePanelCatalog.All[0];
        var otherOpen = side == FuiSidePanelSide.Left ? _rightPanelOpen : _sidePanelOpen;
        var minCols = otherOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            if (!TriggerUiAction(desc.FullscreenCommand))
                Error($"窗口宽度不足（需 ≥ {minCols} 列）以显示侧栏。");
            return;
        }
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelOpen = true;
            _sidePanelId = desc.Id;
            _sidePanelFocused = focus;
            if (focus) _rightPanelFocused = false;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelOpen = true;
            _rightPanelId = desc.Id;
            _rightPanelFocused = focus;
            if (focus) _sidePanelFocused = false;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void UpdateDraggedDivider(int mouseColumn)
    {
        if (_draggingDivider == 0) return;
        var totalCols = Math.Max(1, (_lastTerminalWidth > 0 ? _lastTerminalWidth : 120) - 1);
        if (_draggingDivider == 1)
        {
            _sidePanelZoomed = false;
            var desiredWidth = Math.Clamp(mouseColumn, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            _sidePanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
            _status = $"左侧栏宽度：{(int)Math.Round(_sidePanelRatio * 100)}%";
            Dirty = true;
        }
        else if (_draggingDivider == 2)
        {
            _rightPanelZoomed = false;
            var desiredWidth = Math.Clamp(totalCols - mouseColumn - 1, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            _rightPanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
            _status = $"右侧栏宽度：{(int)Math.Round(_rightPanelRatio * 100)}%";
            Dirty = true;
        }
    }

    private void FinishDividerDrag()
    {
        if (_draggingDivider == 0) return;
        _draggingDivider = 0;
        PersistSidePanelSettings();
        Dirty = true;
    }

    private bool HandleSidePanelKey(ConsoleKeyInfo key, int viewportRows)
    {
        var activeSide = _sidePanelOpen && _sidePanelFocused ? FuiSidePanelSide.Left
            : _rightPanelOpen && _rightPanelFocused ? FuiSidePanelSide.Right
            : (FuiSidePanelSide?)null;
        if (activeSide is null || _picker is not null || _approvals.Count != 0)
            return false;

        var side = activeSide.Value;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (ctrl && key.Key == ConsoleKey.L)
        {
            HandleCtrlL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.L)
        {
            HandleAltL();
            return true;
        }
        if (alt && !ctrl && key.Key == ConsoleKey.R)
        {
            HandleAltR();
            return true;
        }
        if (ctrl || alt) return false;

        var isLeft = side == FuiSidePanelSide.Left;
        var inPreview = isLeft ? _sidePanelTimelinePreview : _rightPanelTimelinePreview;
        var maxPanelScroll = isLeft ? _lastSidebarMaxScroll : _lastRightSidebarMaxScroll;
        ref var panelScroll = ref (inPreview
            ? ref (isLeft ? ref _sidePanelPreviewScroll : ref _rightPanelPreviewScroll)
            : ref (isLeft ? ref _sidePanelScroll : ref _rightPanelScroll));

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                if (inPreview)
                {
                    ExitTimelinePreview(side);
                    _status = "已退出会话预览，恢复原面板";
                    Dirty = true;
                    return true;
                }
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                _status = "焦点已返回聊天";
                Dirty = true;
                return true;
            case ConsoleKey.LeftArrow:
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ConsoleKey.RightArrow:
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case ConsoleKey.UpArrow:
                if (inPreview && StepTimelinePreviewSelection(side, -1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Max(0, panelScroll - 1);
                Dirty = true;
                return true;
            case ConsoleKey.DownArrow:
                if (inPreview && StepTimelinePreviewSelection(side, 1, ref panelScroll, maxPanelScroll))
                    return true;
                panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                Dirty = true;
                return true;
            case ConsoleKey.PageUp:
                panelScroll = Math.Max(0, panelScroll - Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.PageDown:
                panelScroll = Math.Min(maxPanelScroll, panelScroll + Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.Home:
                panelScroll = 0;
                if (inPreview) StepTimelinePreviewSelection(side, int.MinValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.End:
                panelScroll = maxPanelScroll;
                if (inPreview) StepTimelinePreviewSelection(side, int.MaxValue, ref panelScroll, maxPanelScroll);
                Dirty = true;
                return true;
            case ConsoleKey.Enter:
                if (inPreview)
                {
                    var selectedTurn = isLeft ? _sidePanelPreviewTurn : _rightPanelPreviewTurn;
                    var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
                    if (selectedTurn >= 0 && tickMap is not null)
                    {
                        foreach (var target in tickMap.Values)
                        {
                            if (target.TurnIndex == selectedTurn)
                            {
                                HandleTimelineClick(side, target.TurnIndex, target.ScrollOffset,
                                    _lastFrame?.MaxScroll ?? 0);
                                return true;
                            }
                        }
                    }
                    if (selectedTurn >= 0)
                        HandleTimelineClick(side, selectedTurn, -1, _lastFrame?.MaxScroll ?? 0);
                    return true;
                }
                var activeId = isLeft ? _sidePanelId : _rightPanelId;
                if (FuiSidePanelCatalog.Find(activeId) is { } current)
                {
                    _sidePanelFocused = false;
                    _rightPanelFocused = false;
                    TriggerUiAction(current.FullscreenCommand);
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case '[':
                if (inPreview) ChangeTimelinePage(side, -1);
                else CycleSidePanel(-1, side);
                return true;
            case ']':
                if (inPreview) ChangeTimelinePage(side, 1);
                else CycleSidePanel(1, side);
                return true;
            case '+' or '=':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case '-' or '_':
                if (isLeft)
                {
                    _sidePanelZoomed = false;
                    _sidePanelRatio = Math.Clamp(_sidePanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                else
                {
                    _rightPanelZoomed = false;
                    _rightPanelRatio = Math.Clamp(_rightPanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                }
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case 'z' or 'Z':
                ExecuteSidePanelAction(side, "zoom");
                return true;
            case 't' or 'T':
                TogglePanelTimeline(side);
                return true;
            case 'x' or 'X' or 'q' or 'Q':
                CloseSidePanel(side);
                return true;
            case 'r' or 'R':
                var refreshTabId = isLeft ? _sidePanelId : _rightPanelId;
                if (refreshTabId == "context")
                {
                    RefreshSidebarContext(force: true);
                    _status = "正在刷新上下文采样…";
                }
                else
                {
                    RefreshSidebarChanges(force: true);
                    _status = "正在刷新 Git 变更…";
                }
                Dirty = true;
                return true;
            case >= '1' and <= '9':
                var idx = key.KeyChar - '1';
                if (idx < FuiSidePanelCatalog.All.Length)
                    SelectSidePanelTab(FuiSidePanelCatalog.All[idx].Id, side);
                return true;
        }
        return true;
    }

    private bool StepTimelinePreviewSelection(FuiSidePanelSide side, int delta, ref int panelScroll, int maxPanelScroll)
    {
        var isLeft = side == FuiSidePanelSide.Left;
        var tickMap = isLeft ? _lastFrame?.Mouse?.LeftTimelineTicks : _lastFrame?.Mouse?.RightTimelineTicks;
        if (tickMap is null || tickMap.Count == 0) return false;
        var ordered = tickMap.Values
            .GroupBy(t => t.TurnIndex)
            .Select(g => g.First())
            .OrderBy(t => t.TurnIndex)
            .ToArray();
        if (ordered.Length == 0) return false;

        ref var previewTurn = ref (isLeft ? ref _sidePanelPreviewTurn : ref _rightPanelPreviewTurn);
        int nextIdx;
        if (delta == int.MinValue)
        {
            nextIdx = 0;
        }
        else if (delta == int.MaxValue)
        {
            nextIdx = ordered.Length - 1;
        }
        else
        {
            var currentTurn = previewTurn;
            var curIdx = Array.FindIndex(ordered, t => t.TurnIndex == currentTurn);
            if (curIdx < 0)
            {
                nextIdx = delta > 0 ? 0 : ordered.Length - 1;
            }
            else if (curIdx + delta < 0)
            {
                if (panelScroll > 0)
                {
                    panelScroll = Math.Max(0, panelScroll - 1);
                    Dirty = true;
                }
                return true;
            }
            else if (curIdx + delta >= ordered.Length)
            {
                if (panelScroll < maxPanelScroll)
                {
                    panelScroll = Math.Min(maxPanelScroll, panelScroll + 1);
                    Dirty = true;
                }
                return true;
            }
            else
            {
                nextIdx = curIdx + delta;
            }
        }

        var chosen = ordered[nextIdx];
        previewTurn = chosen.TurnIndex;
        var snippet = string.IsNullOrWhiteSpace(chosen.Preview) ? "" : " · " + TerminalText.Clip(chosen.Preview, 36);
        _status = $"预览 #{chosen.TurnIndex + 1}{snippet} · Enter 跳转";
        Dirty = true;
        return true;
    }

    private void CycleSidePanel(int delta, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var all = FuiSidePanelCatalog.All;
        var currentId = side == FuiSidePanelSide.Left ? _sidePanelId : _rightPanelId;
        var current = Array.FindIndex(all, d => d.Id.Equals(currentId, StringComparison.OrdinalIgnoreCase));
        if (current < 0) current = 0;
        var next = (current + delta + all.Length) % all.Length;
        SelectSidePanelTab(all[next].Id, side);
    }

    private void SelectSidePanelTab(string id, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = FuiSidePanelCatalog.Find(id);
        if (desc is null) return;
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelId = desc.Id;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelId = desc.Id;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void PersistSidePanelSettings()
    {
        var updated = _settingsStore.Update(s => s with
        {
            SidePanelOpen = _sidePanelOpen,
            SidePanelId = _sidePanelId,
            SidePanelRatio = _sidePanelRatio,
            SidePanelTimeline = _sidePanelTimeline,
            RightPanelOpen = _rightPanelOpen,
            RightPanelId = _rightPanelId,
            RightPanelRatio = _rightPanelRatio,
            RightPanelTimeline = _rightPanelTimeline
        });
        if (updated.Ok) _settings = _settingsStore.Current;
    }

    private void EnsureSidebarPanelData()
    {
        if ((_sidePanelOpen && _sidePanelId == "changes") || (_rightPanelOpen && _rightPanelId == "changes"))
            RefreshSidebarChanges(force: false);
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: false);
    }

    private void ResetSidebarContextState()
    {
        _sidebarContextTask = null;
        _sidebarContextInfo = null;
        _sidebarContextSessionId = null;
        _sidebarContextDirty = true;
    }

    private void MarkSidebarContextDirty()
    {
        _sidebarContextDirty = true;
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: true);
    }

    private void RefreshSidebarContext(bool force)
    {
        if (_active is not IFuiSessionInspector inspector) return;
        if (_sidebarContextTask is { IsCompleted: false }) return;
        if (!force && !_sidebarContextDirty && _sidebarContextInfo is not null &&
            string.Equals(_sidebarContextSessionId, _active.Id, StringComparison.Ordinal))
            return;
        var sessionId = _active.Id;
        _sidebarContextSessionId = sessionId;
        _sidebarContextDirty = false;
        _sidebarContextTask = Task.Run(async () =>
        {
            try { return (FuiSessionInfo?)await inspector.InspectAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
    }

    private void RefreshSidebarChanges(bool force)
    {
        if (_sidebarChangesTask is { IsCompleted: false }) return;
        if (!force && _sidebarChangesReport is not null &&
            string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal))
            return;
        var project = _active.Project;
        _sidebarChangesProject = project;
        _sidebarChangesTask = Task.Run(() => ChangeRangeQuery.WorkspaceAsync(project, token), token);
    }

    private void ObserveSidebarTasks()
    {
        if (_sidebarChangesTask is { IsCompleted: true } changesTask)
        {
            _sidebarChangesTask = null;
            try
            {
                _sidebarChangesReport = changesTask.GetAwaiter().GetResult();
                Dirty = true;
            }
            catch
            {
                // Keep sidebar resilient if git is unavailable in a temp/non-repo folder.
            }
        }
        if (_sidebarContextTask is { IsCompleted: true } contextTask)
        {
            _sidebarContextTask = null;
            try
            {
                var info = contextTask.GetAwaiter().GetResult();
                if (info is not null && string.Equals(info.Id, _active.Id, StringComparison.Ordinal))
                {
                    _sidebarContextInfo = info;
                    Dirty = true;
                }
            }
            catch
            {
                // Keep sidebar resilient if background context inspection fails.
            }
        }
    }

    private FuiSidePanelView? BuildSidePanelView()
    {
        if (!_sidePanelOpen) return null;
        var tabs = BuildSidePanelTabs();
        var (lines, actions) = _sidePanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null)
            : BuildSidePanelLines(_sidePanelId);
        var leftKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleLeftPanel);
        var hint = _sidePanelFocused
            ? "←→切页 · Esc返回 · t刻度 · +/-宽"
            : $"{leftKey} 开关 · 拖边调宽";
        var scroll = _sidePanelTimelinePreview ? _sidePanelPreviewScroll : _sidePanelScroll;
        return new(_sidePanelId, _sidePanelFocused, _sidePanelZoomed, _sidePanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Left, _sidePanelTimeline,
            TimelinePreviewOpen: _sidePanelTimelinePreview,
            TimelinePreviewTurn: _sidePanelPreviewTurn,
            TimelinePage: _sidePanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions);
    }

    private FuiSidePanelView? BuildRightPanelView()
    {
        if (!_rightPanelOpen) return null;
        var tabs = BuildSidePanelTabs();
        var (lines, actions) = _rightPanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null)
            : BuildSidePanelLines(_rightPanelId);
        var rightKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleRightPanel);
        var hint = _rightPanelFocused
            ? "←→切页 · Esc返回 · t刻度 · +/-宽"
            : $"{rightKey} 开关 · 拖边调宽";
        var scroll = _rightPanelTimelinePreview ? _rightPanelPreviewScroll : _rightPanelScroll;
        return new(_rightPanelId, _rightPanelFocused, _rightPanelZoomed, _rightPanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Right, _rightPanelTimeline,
            TimelinePreviewOpen: _rightPanelTimelinePreview,
            TimelinePreviewTurn: _rightPanelPreviewTurn,
            TimelinePage: _rightPanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions);
    }

    private IReadOnlyList<FuiSidePanelTab> BuildSidePanelTabs()
    {
        var plan = CurrentPlan;
        var runningAgents = _agentActivity.RunningCount;
        var changeCount = _sidebarChangesReport is { Available: true } r ? r.Files.Count : 0;
        var planBadge = plan.HasItems ? $"{plan.Completed}/{plan.Items.Count}" : null;
        var agentBadge = runningAgents > 0 ? runningAgents.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var jobBadge = _agentActivity.Jobs.Count > 0 ? _agentActivity.Jobs.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var ctxBadge = _attachments.Count > 0 ? _attachments.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var chgBadge = changeCount > 0 ? changeCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        return
        [
            new("info", "ⓘ", "信息", "信"),
            new("plan", "≡", "计划", "计", planBadge),
            new("agents", "◆", "代理", "代", agentBadge),
            new("jobs", "▸", "作业", "作", jobBadge),
            new("context", "◈", "上下文", "上", ctxBadge),
            new("changes", "⌗", "变更", "变", chgBadge)
        ];
    }

    private (IReadOnlyList<ScreenRow> Lines, IReadOnlyList<string?> Actions) BuildSidePanelLines(string id) => id switch
    {
        "plan" => BuildPlanSidebarLines(),
        "agents" => BuildAgentsSidebarLines(),
        "jobs" => BuildJobsSidebarLines(),
        "context" => BuildContextSidebarLines(),
        "changes" => BuildChangesSidebarLines(),
        _ => BuildInfoSidebarLines()
    };

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildInfoSidebarLines()
    {
        var status = _active as IFuiStatusProvider;
        var mode = status?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode ?? "未知";
        var shortId = _active.Id.Length <= 12 ? _active.Id : _active.Id[..12];
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        Add(new("会话", Ink.Header));
        Add(new($"标题：{(string.IsNullOrWhiteSpace(CurrentSessionTitle) ? "(未命名)" : CurrentSessionTitle)}", Ink.Plain), "rename");
        Add(new($"ID：{shortId}", Ink.Quiet), "resume");
        Add(new($"目录：{Path.GetFileName(_active.Project.TrimEnd('\\', '/'))}", Ink.Info), "move");
        var modelLabel = string.IsNullOrWhiteSpace(_active.Model) ? "未配置" : _active.Model;
        var effortLabel = string.IsNullOrWhiteSpace(status?.ThinkingLevel)
            ? ""
            : " · " + FuiThinkingLevels.ChineseLabel(status.ThinkingLevel);
        Add(new($"模型：{modelLabel}{effortLabel}", Ink.Assistant), "model");
        Add(new($"权限：{FuiPermissionModes.Label(mode)}", Ink.User), "mode");
        Add(new($"运行：{(_busy ? "运行中" : _status)}", _busy ? Ink.User : Ink.Status), _busy ? "stop" : "stats");
        if (status?.UsageSummary is { Length: > 0 } usage)
            Add(new($"用量：{usage}", Ink.Quiet), "usage");
        if (_backgroundCommands.Count > 0)
            Add(new($"后台命令：{_backgroundCommands.Count} 个运行中", Ink.ToolRunning), "bg");

        Add(new(""));
        Add(new("环境与健康", Ink.Header), "doctor");
        Add(new($"终端：{FuiDoctor.ShortTerminalLabel(_terminal, TerminalState())}", Ink.Plain), "doctor");
        Add(new($"Shell：{CurrentShellLabel()}", Ink.Plain), "doctor");
        var workspace = CurrentWorkspaceStatus();
        Add(new($"工作区：{workspace.SidebarLabel}", workspace.IsReFS ? Ink.ToolSuccess : Ink.Quiet), "doctor");
        if (_active is IFuiExtensionSession extSession)
        {
            var extList = extSession.Extensions.List();
            var activeExt = extList.Count(e => e.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Active);
            var failedExt = extList.Count(e => e.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Failed) +
                extSession.Extensions.Catalog.Errors.Count;
            var extText = failedExt > 0
                ? $"扩展：{activeExt}/{extList.Count} · {failedExt} 异常"
                : $"扩展：{activeExt}/{extList.Count} 已启用";
            Add(new(extText, failedExt > 0 ? Ink.Error : Ink.ToolSuccess), "doctor");
        }
        Add(new($"版本：{CurrentBuildLabel()}", Ink.Quiet), "doctor");
        if (_settingsStore.LoadIssue is { Length: > 0 })
            Add(new("配置告警：设置文件异常", Ink.Error), "doctor");
        Add(new("✚ 完整实时诊断 (/doctor)", Ink.Info), "doctor");
        return (lines, actions);
    }

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildPlanSidebarLines()
    {
        var plan = CurrentPlan;
        if (!plan.HasItems)
            return ([new("当前会话尚无计划", Ink.Quiet), new(""), new("在 /mode plan 或任务触发 update_plan 后显示。", Ink.Quiet)],
                [null, null, "mode"]);
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        foreach (var item in plan.Items)
        {
            var ink = item.State switch
            {
                FuiPlanItemState.Completed => Ink.ToolSuccess,
                FuiPlanItemState.InProgress => Ink.ToolRunning,
                _ => Ink.Plain
            };
            Add(new($"{item.Glyph} {item.Number}. {item.Title}", ink), "plan");
        }
        if (!string.IsNullOrWhiteSpace(plan.Notes))
        {
            Add(new(""));
            Add(new("备注：" + plan.Notes, Ink.Quiet), "plan");
        }
        return (lines, actions);
    }

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildAgentsSidebarLines()
    {
        if (_agentActivity.Jobs.Count == 0)
            return ([new("尚无子代理活动", Ink.Quiet), new(""), new("主代理派生子任务后将在此实时更新。", Ink.Quiet)],
                ["agents", null, null]);
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        Add(new($"运行 {_agentActivity.RunningCount} · 共 {_agentActivity.Jobs.Count}", Ink.Header), "agents");
        Add(new(""));
        foreach (var job in _agentActivity.Jobs.Take(20))
        {
            var statusLabel = job.State switch
            {
                FuiAgentState.Running => "运行中",
                FuiAgentState.Completed => "完成",
                FuiAgentState.Failed => "失败",
                FuiAgentState.Cancelled => "取消",
                FuiAgentState.Truncated => "截断",
                _ => "未知"
            };
            var ink = job.State == FuiAgentState.Running ? Ink.ToolRunning
                : job.State == FuiAgentState.Failed ? Ink.Error : Ink.Plain;
            var jobAction = "job:" + job.JobId;
            Add(new($"◆ {job.Agent} [{statusLabel}]", ink), jobAction);
            if (!string.IsNullOrWhiteSpace(job.LastDetail))
                Add(new("  " + TerminalText.SingleLine(job.LastDetail), Ink.Quiet), jobAction);
        }
        return (lines, actions);
    }

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildJobsSidebarLines()
    {
        var jobs = _agentActivity.Jobs;
        if (jobs.Count == 0 && _backgroundCommands.Count == 0)
            return ([new("尚无后台作业记录", Ink.Quiet)], ["jobs"]);
        var running = jobs.Count(j => j.State == FuiAgentState.Running) + _backgroundCommands.Count;
        var failed = jobs.Count(j => j.State == FuiAgentState.Failed);
        var done = jobs.Count(j => j.State == FuiAgentState.Completed);
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        Add(new($"运行 {running} · 完成 {done} · 失败 {failed}", Ink.Header), "jobs");
        Add(new(""));
        foreach (var bg in _backgroundCommands)
            Add(new($"▸ 后台 $ {bg.Command}", Ink.ToolRunning), "bg");
        foreach (var job in jobs.Take(20))
        {
            var ink = job.State == FuiAgentState.Running ? Ink.ToolRunning
                : job.State == FuiAgentState.Failed ? Ink.Error : Ink.ToolSuccess;
            var jobAction = "job:" + job.JobId;
            Add(new($"▸ {job.JobId} ({job.Agent})", ink), jobAction);
            Add(new($"  工具 {job.ToolCompleted}/{job.ToolStarted} · 事件 {job.EventCount}", Ink.Quiet), jobAction);
        }
        return (lines, actions);
    }

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildContextSidebarLines()
    {
        var status = _active as IFuiStatusProvider;
        var stats = FuiStats.From(_lines, _attachments, _agentActivity, CurrentExecutionMode);
        if (_sidebarContextInfo is null || _sidebarContextDirty ||
            !string.Equals(_sidebarContextSessionId, _active.Id, StringComparison.Ordinal))
        {
            RefreshSidebarContext(force: false);
        }
        var info = _sidebarContextInfo is not null &&
            string.Equals(_sidebarContextInfo.Id, _active.Id, StringComparison.Ordinal)
            ? _sidebarContextInfo
            : null;
        var round = info?.Round;

        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }
        static string FmtTok(long value) => FormatCompactTokens(value);
        static string FmtOptTok(long? value) => value is { } v ? FmtTok(v) : "未知";
        static string RenderBar(double ratio, int slots = 10)
        {
            var filled = Math.Clamp((int)Math.Round(ratio * slots), 0, slots);
            return "[" + new string('█', filled) + new string('░', slots - filled) + "]";
        }

        // 1. 上下文窗口与占用进度
        Add(new("上下文窗口", Ink.Header), "context");
        var window = status?.ContextWindow ?? info?.ContextWindow ?? round?.Request?.CapacityTokens;
        var usedTokens = round?.PromptTokens ?? status?.ContextTokens;
        if (window is > 0 && usedTokens is >= 0)
        {
            var ratio = Math.Clamp(usedTokens.Value / (double)window.Value, 0.0, 1.0);
            var barInk = ratio >= 0.88 ? Ink.Error : ratio >= 0.70 ? Ink.ToolWarn : Ink.ToolSuccess;
            Add(new($"{RenderBar(ratio)} {ratio:P1}", barInk), "context");
            Add(new($"已用 {FmtTok(usedTokens.Value)} / {FmtTok(window.Value)}", Ink.Plain), "context");
            var remain = Math.Max(0, window.Value - usedTokens.Value);
            var src = string.IsNullOrWhiteSpace(info?.ContextWindowSource) ? "" : " · " + info.ContextWindowSource;
            Add(new($"剩余 {FmtTok(remain)}{src}", Ink.Quiet), "context");
            if (ratio >= 0.75)
                Add(new("⚡ 占用偏高 · 压缩 (/compact)", Ink.ToolWarn), "compact");
        }
        else if (window is > 0)
        {
            var src = string.IsNullOrWhiteSpace(info?.ContextWindowSource) ? "" : " · " + info.ContextWindowSource;
            Add(new($"容量：{FmtTok(window.Value)}{src}", Ink.Plain), "context");
            Add(new(_sidebarContextTask is { IsCompleted: false } ? "本轮占用：采集中…" : "本轮占用：待回合采样", Ink.Quiet), "context");
        }
        else if (usedTokens is >= 0)
        {
            Add(new($"本轮输入：{FmtTok(usedTokens.Value)}（容量未知）", Ink.Plain), "context");
            if (!string.IsNullOrWhiteSpace(info?.ContextWindowUnknownReason))
                Add(new(info.ContextWindowUnknownReason, Ink.Quiet), "context");
        }
        else
        {
            Add(new("窗口：未知", Ink.Quiet), "context");
            if (!string.IsNullOrWhiteSpace(info?.ContextWindowUnknownReason))
                Add(new(info.ContextWindowUnknownReason, Ink.Quiet), "context");
            else if (_sidebarContextTask is { IsCompleted: false })
                Add(new("正在采集上下文快照…", Ink.Quiet), "context");
        }

        // 2. 本轮请求、缓存与构成估算
        if (round is not null)
        {
            var hasRoundMetrics = round.HitRate.HasValue || round.Usage?.OutputTokens is > 0 ||
                round.Request is { Parts.Count: > 0 } || round.Generation is > 0;
            if (hasRoundMetrics)
            {
                Add(new(""));
                Add(new("本轮采样与缓存", Ink.Header), "context");
                if (round.HitRate is { } hitRate)
                {
                    var hitInk = hitRate >= 0.50 ? Ink.ToolSuccess : Ink.Info;
                    Add(new($"缓存命中：{hitRate:P1} ({FmtOptTok(round.CachedTokens)}/{FmtOptTok(round.PromptTokens)})", hitInk), "context");
                }
                else if (round.State == FuFuCode.Core.Backend.ContextUsageState.Measured && !string.IsNullOrWhiteSpace(round.CacheUnknownReason))
                {
                    Add(new($"缓存：{round.CacheUnknownReason}", Ink.Quiet), "context");
                }
                if (round.Usage?.OutputTokens is { } roundOut && roundOut > 0)
                    Add(new($"本轮输出：{FmtTok(roundOut)} tokens", Ink.Plain), "context");
                if (round.Generation is > 0 || !string.IsNullOrWhiteSpace(round.Request?.Prefix))
                {
                    var genPart = round.Generation is > 0 ? $"第 {round.Generation} 代" : "";
                    var prefixPart = !string.IsNullOrWhiteSpace(round.Request?.Prefix)
                        ? $"前缀 {TerminalText.Clip(round.Request.Prefix, 8)}"
                        : "";
                    var meta = string.Join(" · ", new[] { genPart, prefixPart }.Where(s => s.Length > 0));
                    if (meta.Length > 0) Add(new(meta, Ink.Quiet), "context");
                }
                if (round.Request is { Parts.Count: > 0 } req)
                {
                    var estTotal = req.Parts.Sum(p => Math.Max(0L, p.Tokens));
                    Add(new($"构成估算（共 {FmtTok(estTotal)}）", Ink.Info), "context");
                    foreach (var part in req.Parts)
                    {
                        var share = estTotal > 0 ? $" ({part.Tokens * 100.0 / estTotal:0}%)" : "";
                        Add(new($"· {part.Name}：{FmtTok(part.Tokens)}{share}", Ink.Plain), "context");
                    }
                }
            }
        }

        // 3. 会话累计用量与实时生成速率
        Add(new(""));
        Add(new("会话用量与速率", Ink.Header), "usage");
        var usage = info?.Usage ?? status?.LiveUsage;
        if (usage is not null && (usage.Input is > 0 || usage.Output is > 0 || usage.Total is > 0))
        {
            Add(new($"输入 {FmtOptTok(usage.Input)} · 输出 {FmtOptTok(usage.Output)}", Ink.Plain), "usage");
            if (usage.Total is > 0)
                Add(new($"累计总计：{FmtTok(usage.Total.Value)}", Ink.Quiet), "usage");
            if (usage.CacheRead is > 0 || usage.CacheWrite is > 0)
            {
                var cumHit = usage.Input is > 0 && usage.CacheRead is >= 0 && usage.CacheRead <= usage.Input
                    ? $" · 命中 {usage.CacheRead.Value * 100.0 / usage.Input.Value:0.0}%"
                    : "";
                Add(new($"缓存读 {FmtOptTok(usage.CacheRead)} · 写 {FmtOptTok(usage.CacheWrite)}{cumHit}", Ink.Quiet), "usage");
            }
        }
        else if (status?.UsageSummary is { Length: > 0 } summary)
        {
            Add(new($"输入/输出：{summary}", Ink.Plain), "usage");
        }
        else
        {
            Add(new("尚无模型用量", Ink.Quiet), "usage");
        }
        if (_busy && FuiTokenSpeedTracker.FormatSpeed(_tokenSpeed.LiveTokensPerSecond) is { } liveSpd)
        {
            var peakSuffix = _tokenSpeed.PeakTokensPerSecond is { } pk &&
                _tokenSpeed.LiveTokensPerSecond is { } cur && pk > cur + 1.0 &&
                FuiTokenSpeedTracker.FormatSpeed(pk) is { } pkText
                ? $"（峰值 {pkText}）"
                : "";
            Add(new($"实时速率：{liveSpd}{peakSuffix}", Ink.Info), "stats");
        }
        else if (FuiTokenSpeedTracker.FormatSpeed(_tokenSpeed.LastTurnTokensPerSecond) is { } lastSpd)
        {
            Add(new($"上轮速率：{lastSpd}", Ink.Quiet), "stats");
        }

        // 4. 对话结构与高频工具分布
        Add(new(""));
        Add(new("对话分布", Ink.Header), "stats");
        var realUserTurns = 0;
        var historyImageCount = 0;
        Dictionary<string, int>? toolCounts = null;
        foreach (var line in _lines)
        {
            if (TerminalLayout.IsTimelineUserPrompt(line.Kind, line.Text, line.Images is { Count: > 0 }))
                realUserTurns++;
            if (line.Images is { Count: > 0 } imgs)
                historyImageCount += imgs.Count;
            if (line.Kind == "tool" && line.Tool is { Name.Length: > 0 } toolSnap)
            {
                toolCounts ??= new(StringComparer.OrdinalIgnoreCase);
                toolCounts[toolSnap.Name] = toolCounts.GetValueOrDefault(toolSnap.Name) + 1;
            }
        }
        Add(new($"轮次 {realUserTurns} · 消息 {stats.User + stats.Assistant} (用{stats.User}/助{stats.Assistant})", Ink.Plain), "stats");
        Add(new($"思考 {stats.Thinking} · 工具 {stats.Tools} · 错误 {stats.Errors}", stats.Errors > 0 ? Ink.Error : Ink.Plain), "stats");
        if (toolCounts is { Count: > 0 })
        {
            var topTools = toolCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Select(kv => $"{kv.Key}×{kv.Value}");
            Add(new("常用：" + string.Join(" · ", topTools), Ink.Quiet), "transcript");
        }
        var totalImages = Math.Max(historyImageCount, info?.Attachments ?? 0);
        if (totalImages > 0)
            Add(new($"历史图片：{totalImages} 张", Ink.Quiet), "context");
        if (info?.HistoryPartial == true)
            Add(new("提示：历史仅读取可读部分", Ink.ToolWarn), "context");

        // 5. 待发队列（插队 / 排队 / 可恢复）
        var recoverableCount = info?.RecoverableQueue?.Count ?? 0;
        var queuedCount = Math.Max(_queuedEntries.Count, status?.QueuedCount ?? 0);
        if (queuedCount > 0 || recoverableCount > 0)
        {
            Add(new(""));
            Add(new($"待发队列 ({queuedCount + recoverableCount})", Ink.Header), "queue");
            foreach (var entry in _queuedEntries.Take(4))
            {
                var tag = entry.Steering ? "↳ 插队：" : "⇥ 排队：";
                Add(new(tag + TerminalText.Clip(TerminalText.SingleLine(entry.Text), 24), entry.Steering ? Ink.Header : Ink.Info), "queue");
            }
            if (_queuedEntries.Count == 0 && queuedCount > 0)
                Add(new($"排队中：{queuedCount} 条", Ink.Info), "queue");
            if (recoverableCount > 0)
                Add(new($"可恢复取消项：{recoverableCount} 条", Ink.Quiet), "queue");
        }

        // 6. 待发附件
        Add(new(""));
        Add(new($"待发附件 ({_attachments.Count})", Ink.Header), _attachments.Count > 0 ? "detach" : "attach");
        if (_attachments.Count == 0)
        {
            Add(new("暂无（点击添加）", Ink.Quiet), "attach");
        }
        else
        {
            foreach (var file in _attachments)
            {
                var kind = file.MimeType is not null ? "📷" : "📄";
                var name = Path.GetFileName(file.Path);
                if (string.IsNullOrEmpty(name)) name = file.Path;
                var size = file.ByteCount is > 0 ? $" ({FormatCompactBytes(file.ByteCount.Value)})" : "";
                Add(new($"{kind} {name}{size}", Ink.Info), "detach");
            }
        }

        // 7. 快捷入口
        Add(new(""));
        Add(new("⊞ 完整上下文 (/context)", Ink.Info), "context");
        Add(new("⚡ 压缩上下文 (/compact)", Ink.Plain), "compact");
        if (_active is IFuiSessionInspector)
            Add(new("↻ 刷新采样 (按 r)", Ink.Quiet), "context-refresh");
        return (lines, actions);
    }

    private static string FormatCompactTokens(long value)
    {
        if (value >= 1_000_000)
        {
            var m = value / 1_000_000.0;
            return m >= 100 || value % 1_000_000 == 0
                ? m.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "M"
                : m.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "M";
        }
        if (value >= 1_000)
        {
            return value % 1_000 == 0
                ? (value / 1_000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k"
                : (value / 1_000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "k";
        }
        return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FormatCompactBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.1} MB",
        >= 1024 => $"{bytes / 1024.0:0.1} KB",
        _ => $"{bytes} B"
    };

    private (IReadOnlyList<ScreenRow>, IReadOnlyList<string?>) BuildChangesSidebarLines()
    {
        if (_sidebarChangesTask is { IsCompleted: false })
            return ([new("正在检查 Git 变更…", Ink.Quiet)], [null]);
        if (_sidebarChangesReport is null)
        {
            RefreshSidebarChanges(force: false);
            return ([new("正在检查 Git 变更…", Ink.Quiet)], [null]);
        }
        if (!_sidebarChangesReport.Available)
            return ([new("工作区不可用", Ink.Quiet), new(FuiChangeProjection.Overview(_sidebarChangesReport), Ink.Quiet)],
                ["changes-refresh", null]);
        if (_sidebarChangesReport.Files.Count == 0)
            return ([new("工作区干净（点击刷新）", Ink.ToolSuccess), new(""), new("按 r 刷新，Enter 打开 /diff。", Ink.Quiet)],
                ["changes-refresh", null, "changes"]);
        var entries = FuiChangeProjection.Entries(_sidebarChangesReport);
        var lines = new List<ScreenRow>();
        var actions = new List<string?>();
        void Add(ScreenRow row, string? action = null) { lines.Add(row); actions.Add(action); }

        foreach (var entry in entries.Take(30))
            Add(new($"{entry.Glyph} {entry.File.Path}", Ink.Plain), "diff:" + entry.File.Path);
        return (lines, actions);
    }
}
