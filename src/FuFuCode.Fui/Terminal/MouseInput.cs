namespace FuFuCode.Fui;

internal enum MouseWheel
{
    None,
    Up,
    Down
}

// Column/row are zero-based frame coordinates, matching a rendered TerminalFrame.
internal readonly record struct MouseEvent(
    int Button, int Column, int Row, bool Release, MouseWheel Wheel, bool Motion, bool LeftClick,
    double? TimestampMs = null)
{
    internal bool IsLeftDrag => !Release && Motion && Wheel == MouseWheel.None && (Button & 3) == 0;
    internal bool IsLeftRelease => Release && Wheel == MouseWheel.None && (Button & 3) == 0;
    internal bool IsRightClick => !Release && Wheel == MouseWheel.None && !Motion && (Button & 3) == 2;
    internal bool Shift => (Button & 4) != 0;
    internal bool Alt => (Button & 8) != 0;
    internal bool Ctrl => (Button & 16) != 0;
}

internal enum PickerControlHitKind
{
    Toggle,
    SliderMinus,
    SliderTrack,
    SliderPlus,
    ChoicePrev,
    ChoiceNext,
    Checkbox,
    DetailOption
}

internal readonly record struct PickerControlHit(
    PickerControlHitKind Kind,
    int Row,
    int StartCol,
    int EndCol,
    int ItemIndex,
    string SettingKey);

internal enum MouseHitKind
{
    None,
    DialogControl,
    DialogScrollbar,
    PickerItem,
    PickerControl,
    PickerScrollbar,
    PickerOutside,
    ApprovalAllow,
    ApprovalReject,
    ApprovalSession,
    Composer,
    ComposerResizeHandle,
    ComposerHintAction,
    HeaderAction,
    StatusAction,
    DockAction,
    AttachmentHeader,
    WelcomeAction,
    Tool,
    ThinkingBlock,
    TranscriptLink,
    TranscriptScrollbar,
    PinnedPrompt,
    JumpLatest,
    SidebarTab,
    SidebarBody,
    ChatArea,
    SidebarDividerLeft,
    SidebarDividerRight,
    RightSidebarTab,
    RightSidebarBody,
    TimelineToggle,
    TimelineTick,
    TimelinePreviewItem,
    TimelinePagePrev,
    TimelinePageNext,
    SidebarCloseLeft,
    SidebarCloseRight
}

internal readonly record struct MouseHit(MouseHitKind Kind, int Index = -1, string? Action = null, int Extra = -1)
{
    internal static readonly MouseHit None = new(MouseHitKind.None);
    internal bool IsApproval => Kind is MouseHitKind.ApprovalAllow or MouseHitKind.ApprovalReject or MouseHitKind.ApprovalSession;
}

// The layout publishes only the regions that were actually painted. A stale or
// out-of-window coordinate therefore cannot become an approval or selection.
internal sealed record MouseRegions(
    int PickerTop = -1,
    int PickerStart = 0,
    int PickerVisible = 0,
    int PickerColumns = 0,
    int ApprovalRow = -1,
    int ApprovalAllowStart = -1,
    int ApprovalAllowEnd = -1,
    int ApprovalRejectStart = -1,
    int ApprovalRejectEnd = -1,
    int ComposerTop = -1,
    int ComposerRows = 0,
    int ComposerPromptWidth = 0,
    string[]? ComposerLines = null,
    int[]? ComposerStarts = null,
    int StatusRow = -1,
    MouseZone[]? StatusZones = null,
    int[]? ToolRows = null,
    int PinnedPromptRow = -1,
    int PinnedPromptScroll = 0,
    int JumpLatestRow = -1,
    int JumpLatestStart = -1,
    int JumpLatestEnd = -1,
    int PickerLeftColumn = 0,
    int SidebarWidth = 0,
    int SidebarTabRow = -1,
    MouseZone[]? SidebarTabZones = null,
    int SidebarMaxScroll = 0,
    int ChatOffsetX = 0,
    IReadOnlyDictionary<int, int>? ToolRowBlocks = null,
    int LeftDividerColumn = -1,
    int RightDividerColumn = -1,
    int RightSidebarStart = -1,
    int RightSidebarWidth = 0,
    MouseZone[]? RightSidebarTabZones = null,
    int RightSidebarMaxScroll = 0,
    MouseZone? LeftTimelineToggle = null,
    int LeftTimelineStartCol = -1,
    int LeftTimelineEndCol = -1,
    IReadOnlyDictionary<int, TimelineRowTarget>? LeftTimelineTicks = null,
    MouseZone? RightTimelineToggle = null,
    int RightTimelineStartCol = -1,
    int RightTimelineEndCol = -1,
    IReadOnlyDictionary<int, TimelineRowTarget>? RightTimelineTicks = null,
    int TranscriptTopRow = -1,
    int TranscriptBottomRow = -1,
    int ChatWidth = 0,
    MouseZone? LeftCloseZone = null,
    MouseZone? RightCloseZone = null,
    bool LeftTimelinePreviewOpen = false,
    int LeftTimelinePage = 0,
    int LeftTimelinePageCount = 1,
    MouseZone? LeftTimelinePrevPage = null,
    MouseZone? LeftTimelineNextPage = null,
    int LeftTimelinePageButtonRow = -1,
    int LeftTimelineStripPrevRow = -1,
    int LeftTimelineStripNextRow = -1,
    bool RightTimelinePreviewOpen = false,
    int RightTimelinePage = 0,
    int RightTimelinePageCount = 1,
    MouseZone? RightTimelinePrevPage = null,
    MouseZone? RightTimelineNextPage = null,
    int RightTimelinePageButtonRow = -1,
    int RightTimelineStripPrevRow = -1,
    int RightTimelineStripNextRow = -1,
    int HeaderRow = -1,
    MouseZone[]? HeaderZones = null,
    int ComposerBottomRow = -1,
    MouseZone[]? ComposerBottomZones = null,
    IReadOnlyDictionary<int, string>? DockRowActions = null,
    int AttachmentHeaderRow = -1,
    IReadOnlyDictionary<int, MouseZone[]>? WelcomeRowZones = null,
    int[]? ThinkingRows = null,
    IReadOnlyDictionary<int, MouseZone[]>? TranscriptLinks = null,
    int PickerBottom = -1,
    IReadOnlyDictionary<int, string>? LeftSidebarBodyActions = null,
    IReadOnlyDictionary<int, string>? RightSidebarBodyActions = null,
    int ApprovalSessionStart = -1,
    int ApprovalSessionEnd = -1,
    int DialogTop = -1,
    int DialogBottom = -1,
    FuiDialogHit[]? DialogHits = null,
    int DialogScrollbarCol = -1,
    int DialogScrollbarTop = -1,
    int DialogScrollbarBottom = -1,
    int DialogMaxScroll = 0,
    PickerControlHit[]? PickerControlHits = null,
    int PickerScrollbarCol = -1,
    int PickerScrollbarTop = -1,
    int PickerScrollbarBottom = -1,
    int PickerTotalItems = 0,
    int TranscriptScrollbarCol = -1,
    int TranscriptScrollbarTop = -1,
    int TranscriptScrollbarBottom = -1,
    int TranscriptMaxScroll = 0,
    AttachmentCardHit[]? AttachmentCards = null,
    int ComposerToolbarRow = -1,
    MouseZone[]? ComposerToolbarZones = null,
    int TabBarRow = -1,
    MouseZone[]? TabBarZones = null,
    int PickerDetailMaxScroll = 0,
    int PickerDetailStartCol = -1,
    int PickerDetailEndCol = -1,
    int PickerDetailScrollbarCol = -1,
    int PickerDetailScrollbarTop = -1,
    int PickerDetailScrollbarBottom = -1,
    int ComposerPreviewMaxScroll = 0);

internal readonly record struct MouseZone(int Start, int End, string Action);

internal readonly record struct AttachmentCardHit(
    int RowStart,
    int RowEnd,
    int ColStart,
    int ColEnd,
    int CloseStart,
    int CloseEnd,
    int CloseRow,
    int Index,
    string? PasteToken = null);

internal static class MouseInput
{
    internal const ConsoleKey RoutedKey = ConsoleKey.F24;
    private static readonly object PendingGate = new();
    private static readonly Queue<(MouseEvent Event, MouseHit Hit)> PendingQueue = new();

    internal static bool TryParse(string sequence, out MouseEvent mouse)
    {
        mouse = default;
        if (sequence.Length < 7 || !sequence.StartsWith("\x1b[<", StringComparison.Ordinal) ||
            sequence[^1] is not ('M' or 'm')) return false;

        var parts = sequence[3..^1].Split(';');
        if (parts.Length != 3 || !TryDigit(parts[0], out var button) ||
            !TryDigit(parts[1], out var column) || !TryDigit(parts[2], out var row) ||
            column == 0 || row == 0) return false;

        var wheel = button & 64;
        var direction = wheel == 0 || (button & 2) != 0
            ? MouseWheel.None
            : (button & 1) == 0 ? MouseWheel.Up : MouseWheel.Down;
        var motion = wheel == 0 && (button & 32) != 0;
        var release = sequence[^1] == 'm';
        mouse = new(button, column - 1, row - 1, release, direction, motion,
            !release && wheel == 0 && !motion && (button & 3) == 0);
        return true;
    }

    internal static ConsoleKeyInfo? WheelKey(MouseEvent mouse) => mouse.Wheel switch
    {
        MouseWheel.Up => new('\0', ConsoleKey.PageUp, false, false, false),
        MouseWheel.Down => new('\0', ConsoleKey.PageDown, false, false, false),
        _ => null
    };

    internal static MouseHit HitTest(MouseRegions? regions, MouseEvent mouse)
    {
        if (regions is null || !mouse.LeftClick || mouse.Release || mouse.Motion ||
            mouse.Column < 0 || mouse.Row < 0) return MouseHit.None;

        // 1. Draggable dividers take priority.
        if (regions.LeftDividerColumn >= 0 && mouse.Column == regions.LeftDividerColumn)
            return new(MouseHitKind.SidebarDividerLeft);
        if (regions.RightDividerColumn >= 0 && mouse.Column == regions.RightDividerColumn)
            return new(MouseHitKind.SidebarDividerRight);

        // 2. Left sidebar + its inner timeline tick column + close button + preview/paging controls.
        if (regions.SidebarWidth > 0 && mouse.Column < regions.SidebarWidth)
        {
            if (mouse.Row == regions.SidebarTabRow + 1 && regions.LeftCloseZone is { } leftClose &&
                mouse.Column >= leftClose.Start && mouse.Column < leftClose.End)
                return new(MouseHitKind.SidebarCloseLeft, Action: leftClose.Action);
            if (mouse.Row == regions.SidebarTabRow && regions.LeftTimelineToggle is { } leftToggle &&
                mouse.Column >= leftToggle.Start && mouse.Column < leftToggle.End)
                return new(MouseHitKind.TimelineToggle, Action: leftToggle.Action);
            if (regions.LeftTimelineStartCol >= 0 && mouse.Column >= regions.LeftTimelineStartCol &&
                mouse.Column < regions.LeftTimelineEndCol && mouse.Row >= 2)
            {
                if (mouse.Row == regions.LeftTimelineStripPrevRow)
                    return new(MouseHitKind.TimelinePagePrev, Action: "l");
                if (mouse.Row == regions.LeftTimelineStripNextRow)
                    return new(MouseHitKind.TimelinePageNext, Action: "l");
                if (regions.LeftTimelineTicks is not null &&
                    regions.LeftTimelineTicks.TryGetValue(mouse.Row, out var leftTarget))
                    return new(MouseHitKind.TimelineTick, Index: leftTarget.TurnIndex, Action: "l", Extra: leftTarget.ScrollOffset);
                return new(MouseHitKind.TimelineTick, Index: -1, Action: "l", Extra: -1);
            }
            if (mouse.Row == regions.SidebarTabRow && regions.SidebarTabZones is { Length: > 0 } tabZones)
            {
                foreach (var zone in tabZones)
                    if (mouse.Column >= zone.Start && mouse.Column < zone.End)
                        return new(MouseHitKind.SidebarTab, Action: zone.Action);
            }
            if (regions.LeftTimelinePreviewOpen)
            {
                if (mouse.Row == regions.LeftTimelinePageButtonRow)
                {
                    if (regions.LeftTimelinePrevPage is { } prev && mouse.Column >= prev.Start && mouse.Column < prev.End)
                        return new(MouseHitKind.TimelinePagePrev, Action: "l");
                    if (regions.LeftTimelineNextPage is { } next && mouse.Column >= next.Start && mouse.Column < next.End)
                        return new(MouseHitKind.TimelinePageNext, Action: "l");
                }
                if (regions.LeftTimelineTicks is not null &&
                    regions.LeftTimelineTicks.TryGetValue(mouse.Row, out var previewTarget))
                    return new(MouseHitKind.TimelinePreviewItem, Index: previewTarget.TurnIndex, Action: "l", Extra: previewTarget.ScrollOffset);
            }
            string? leftBodyAction = null;
            regions.LeftSidebarBodyActions?.TryGetValue(mouse.Row, out leftBodyAction);
            return new(MouseHitKind.SidebarBody, Index: mouse.Row, Action: leftBodyAction);
        }

        // 3. Right sidebar + its inner timeline tick column + close button + preview/paging controls.
        if (regions.RightSidebarWidth > 0 && regions.RightSidebarStart >= 0 &&
            mouse.Column >= regions.RightSidebarStart &&
            mouse.Column < regions.RightSidebarStart + regions.RightSidebarWidth)
        {
            var relCol = mouse.Column - regions.RightSidebarStart;
            if (mouse.Row == regions.SidebarTabRow + 1 && regions.RightCloseZone is { } rightClose &&
                relCol >= rightClose.Start && relCol < rightClose.End)
                return new(MouseHitKind.SidebarCloseRight, Action: rightClose.Action);
            if (mouse.Row == regions.SidebarTabRow && regions.RightTimelineToggle is { } rightToggle &&
                relCol >= rightToggle.Start && relCol < rightToggle.End)
                return new(MouseHitKind.TimelineToggle, Action: rightToggle.Action);
            if (regions.RightTimelineStartCol >= 0 && relCol >= regions.RightTimelineStartCol &&
                relCol < regions.RightTimelineEndCol && mouse.Row >= 2)
            {
                if (mouse.Row == regions.RightTimelineStripPrevRow)
                    return new(MouseHitKind.TimelinePagePrev, Action: "r");
                if (mouse.Row == regions.RightTimelineStripNextRow)
                    return new(MouseHitKind.TimelinePageNext, Action: "r");
                if (regions.RightTimelineTicks is not null &&
                    regions.RightTimelineTicks.TryGetValue(mouse.Row, out var rightTarget))
                    return new(MouseHitKind.TimelineTick, Index: rightTarget.TurnIndex, Action: "r", Extra: rightTarget.ScrollOffset);
                return new(MouseHitKind.TimelineTick, Index: -1, Action: "r", Extra: -1);
            }
            if (mouse.Row == regions.SidebarTabRow && regions.RightSidebarTabZones is { Length: > 0 } rightTabZones)
            {
                foreach (var zone in rightTabZones)
                    if (relCol >= zone.Start && relCol < zone.End)
                        return new(MouseHitKind.RightSidebarTab, Action: zone.Action);
            }
            if (regions.RightTimelinePreviewOpen)
            {
                if (mouse.Row == regions.RightTimelinePageButtonRow)
                {
                    if (regions.RightTimelinePrevPage is { } prev && relCol >= prev.Start && relCol < prev.End)
                        return new(MouseHitKind.TimelinePagePrev, Action: "r");
                    if (regions.RightTimelineNextPage is { } next && relCol >= next.Start && relCol < next.End)
                        return new(MouseHitKind.TimelinePageNext, Action: "r");
                }
                if (regions.RightTimelineTicks is not null &&
                    regions.RightTimelineTicks.TryGetValue(mouse.Row, out var previewTarget))
                    return new(MouseHitKind.TimelinePreviewItem, Index: previewTarget.TurnIndex, Action: "r", Extra: previewTarget.ScrollOffset);
            }
            string? rightBodyAction = null;
            regions.RightSidebarBodyActions?.TryGetValue(mouse.Row, out rightBodyAction);
            return new(MouseHitKind.RightSidebarBody, Index: mouse.Row, Action: rightBodyAction);
        }

        if (regions.SidebarWidth > 0 && mouse.Column == regions.SidebarWidth)
            return new(MouseHitKind.SidebarDividerLeft);

        var chatColumn = mouse.Column - regions.ChatOffsetX;
        if (chatColumn < 0) return MouseHit.None;
        if (regions.ChatWidth > 0 && chatColumn >= regions.ChatWidth) return MouseHit.None;

        if (mouse.Row == regions.ApprovalRow && regions.ApprovalRow >= 0)
        {
            if (regions.ApprovalAllowStart >= 0 && chatColumn >= regions.ApprovalAllowStart &&
                chatColumn < regions.ApprovalAllowEnd)
                return new(MouseHitKind.ApprovalAllow);
            if (regions.ApprovalSessionStart >= 0 && chatColumn >= regions.ApprovalSessionStart &&
                chatColumn < regions.ApprovalSessionEnd)
                return new(MouseHitKind.ApprovalSession);
            if (regions.ApprovalRejectStart >= 0 && chatColumn >= regions.ApprovalRejectStart &&
                chatColumn < regions.ApprovalRejectEnd)
                return new(MouseHitKind.ApprovalReject);
        }

        if (regions.DialogTop >= 0)
        {
            if (regions.DialogScrollbarCol >= 0 && chatColumn == regions.DialogScrollbarCol &&
                mouse.Row >= regions.DialogScrollbarTop && mouse.Row <= regions.DialogScrollbarBottom)
                return new(MouseHitKind.DialogScrollbar, Index: mouse.Row);
            if (regions.DialogHits is { Length: > 0 } dialogHits)
            {
                for (var i = 0; i < dialogHits.Length; i++)
                {
                    var dh = dialogHits[i];
                    if (mouse.Row == dh.Row && chatColumn >= dh.StartCol && chatColumn < dh.EndCol)
                        return new(MouseHitKind.DialogControl, Index: i, Action: dh.Action);
                }
            }
            if (mouse.Row == regions.ComposerToolbarRow && regions.ComposerToolbarRow >= 0 &&
                regions.ComposerToolbarZones is { Length: > 0 } dialogToolbarZones)
            {
                foreach (var zone in dialogToolbarZones)
                    if (chatColumn >= zone.Start && chatColumn < zone.End)
                        return new(MouseHitKind.StatusAction, Action: zone.Action);
            }
            return MouseHit.None;
        }

        if (mouse.Row == regions.TabBarRow && regions.TabBarRow >= 0 && regions.TabBarZones is { Length: > 0 } tabBarZones)
        {
            foreach (var zone in tabBarZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.HeaderAction, Action: zone.Action);
        }

        if (mouse.Row == regions.HeaderRow && regions.HeaderRow >= 0 && regions.HeaderZones is { Length: > 0 } headerZones)
        {
            foreach (var zone in headerZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.HeaderAction, Action: zone.Action);
        }

        if (mouse.Row == regions.ComposerBottomRow && regions.ComposerBottomRow >= 0 &&
            regions.ComposerBottomZones is { Length: > 0 } bottomZones)
        {
            foreach (var zone in bottomZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.ComposerHintAction, Action: zone.Action);
        }

        if (mouse.Row == regions.ComposerToolbarRow && regions.ComposerToolbarRow >= 0 &&
            regions.ComposerToolbarZones is { Length: > 0 } toolbarZones)
        {
            foreach (var zone in toolbarZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.StatusAction, Action: zone.Action);
        }

        if (regions.PickerTop >= 0)
        {
            var pickerBottom = regions.PickerBottom >= regions.PickerTop
                ? regions.PickerBottom
                : regions.PickerTop + regions.PickerVisible + 1;
            if (mouse.Row >= regions.PickerTop && mouse.Row <= pickerBottom)
            {
                if (regions.PickerScrollbarCol >= 0 && chatColumn == regions.PickerScrollbarCol &&
                    mouse.Row >= regions.PickerScrollbarTop && mouse.Row <= regions.PickerScrollbarBottom)
                    return new(MouseHitKind.PickerScrollbar, Index: mouse.Row);
                if (regions.PickerControlHits is { Length: > 0 } controlHits)
                {
                    for (var i = 0; i < controlHits.Length; i++)
                    {
                        var ch = controlHits[i];
                        if (mouse.Row == ch.Row && chatColumn >= ch.StartCol && chatColumn < ch.EndCol)
                            return new(MouseHitKind.PickerControl, Index: i, Action: ch.SettingKey, Extra: ch.ItemIndex);
                    }
                }
                if (regions.PickerVisible > 0 && regions.PickerColumns > 0 &&
                    mouse.Row > regions.PickerTop &&
                    chatColumn >= regions.PickerLeftColumn && chatColumn < regions.PickerColumns)
                {
                    var visibleRow = mouse.Row - regions.PickerTop - 1;
                    if (visibleRow < regions.PickerVisible)
                        return new(MouseHitKind.PickerItem, regions.PickerStart + visibleRow);
                }
                // Header, border, footer, and split-picker right detail pane remain non-clickable.
                return MouseHit.None;
            }
        }

        if (mouse.Row == regions.StatusRow && regions.StatusRow >= 0)
        {
            if (regions.StatusZones is { Length: > 0 } zones)
            {
                foreach (var zone in zones)
                    if (chatColumn >= zone.Start && chatColumn < zone.End)
                        return new(MouseHitKind.StatusAction, Action: zone.Action);
            }
            if (regions.ComposerTop >= 0)
                return new(MouseHitKind.ComposerResizeHandle, Index: mouse.Row);
        }

        if (regions.PickerTop >= 0 && mouse.Row < regions.PickerTop)
            return new(MouseHitKind.PickerOutside);

        if (regions.TranscriptScrollbarCol >= 0 && chatColumn == regions.TranscriptScrollbarCol &&
            mouse.Row >= regions.TranscriptScrollbarTop && mouse.Row <= regions.TranscriptScrollbarBottom)
            return new(MouseHitKind.TranscriptScrollbar, Index: mouse.Row);

        if (mouse.Row == regions.PinnedPromptRow && regions.PinnedPromptRow >= 0)
            return new(MouseHitKind.PinnedPrompt, Index: regions.PinnedPromptScroll);

        if (mouse.Row == regions.JumpLatestRow && regions.JumpLatestRow >= 0 &&
            (regions.JumpLatestStart < 0 ||
             (chatColumn >= regions.JumpLatestStart && chatColumn < regions.JumpLatestEnd)))
            return new(MouseHitKind.JumpLatest);

        if (regions.DockRowActions is not null && regions.DockRowActions.TryGetValue(mouse.Row, out var dockAction))
            return new(MouseHitKind.DockAction, Action: dockAction);

        if (regions.AttachmentCards is { Length: > 0 } cards)
        {
            foreach (var card in cards)
            {
                if (mouse.Row >= card.RowStart && mouse.Row <= card.RowEnd &&
                    chatColumn >= card.ColStart && chatColumn < card.ColEnd)
                {
                    var isClose = mouse.Row == card.CloseRow &&
                        chatColumn >= card.CloseStart && chatColumn < card.CloseEnd;
                    var cardAction = card.PasteToken is { Length: > 0 } pt
                        ? (isClose ? $"paste-detach:{pt}" : $"paste-preview:{pt}")
                        : (isClose ? $"detach:{card.Index}" : $"preview:{card.Index}");
                    return new(MouseHitKind.AttachmentHeader, Index: card.Index, Action: cardAction);
                }
            }
        }

        if (mouse.Row == regions.AttachmentHeaderRow && regions.AttachmentHeaderRow >= 0)
            return new(MouseHitKind.AttachmentHeader);

        if (regions.WelcomeRowZones is not null && regions.WelcomeRowZones.TryGetValue(mouse.Row, out var welcomeZones))
        {
            foreach (var zone in welcomeZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.WelcomeAction, Action: zone.Action);
        }

        if (regions.ToolRows is { Length: > 0 } && regions.ToolRows.Contains(mouse.Row))
        {
            var blockIndex = regions.ToolRowBlocks is not null && regions.ToolRowBlocks.TryGetValue(mouse.Row, out var idx)
                ? idx : -1;
            return new(MouseHitKind.Tool, Index: blockIndex);
        }

        if (regions.TranscriptLinks is not null && regions.TranscriptLinks.TryGetValue(mouse.Row, out var linkZones))
        {
            foreach (var zone in linkZones)
                if (chatColumn >= zone.Start && chatColumn < zone.End)
                    return new(MouseHitKind.TranscriptLink, Action: zone.Action);
        }

        if (regions.ThinkingRows is { Length: > 0 } && regions.ThinkingRows.Contains(mouse.Row))
            return new(MouseHitKind.ThinkingBlock, Index: mouse.Row);

        if (regions.ComposerTop >= 0 && regions.ComposerRows > 0 && regions.ComposerLines is not null &&
            regions.ComposerStarts is not null && mouse.Row >= regions.ComposerTop &&
            mouse.Row < regions.ComposerTop + regions.ComposerRows)
        {
            var line = mouse.Row - regions.ComposerTop;
            if (line < regions.ComposerLines.Length && line < regions.ComposerStarts.Length)
            {
                var column = chatColumn;
                if (column < regions.ComposerPromptWidth) return new(MouseHitKind.Composer, regions.ComposerStarts[line]);
                column -= regions.ComposerPromptWidth;
                var source = regions.ComposerLines[line];
                var offset = TerminalText.IndexAtColumn(source, Math.Max(0, column));
                return new(MouseHitKind.Composer, regions.ComposerStarts[line] + offset);
            }
        }

        if (regions.TranscriptTopRow >= 0 && mouse.Row >= regions.TranscriptTopRow &&
            mouse.Row <= regions.TranscriptBottomRow)
            return new(MouseHitKind.ChatArea);

        return regions.SidebarWidth > 0 || regions.RightSidebarWidth > 0
            ? new(MouseHitKind.ChatArea)
            : MouseHit.None;
    }

    internal static bool IsRoutedKey(ConsoleKey key) => key == RoutedKey;
    internal static ConsoleKeyInfo RoutedKeyInfo => new('\0', RoutedKey, false, false, false);

    internal static void Stage(MouseEvent mouse, MouseHit hit)
    {
        lock (PendingGate)
        {
            if (PendingQueue.Count >= 64) PendingQueue.Dequeue();
            PendingQueue.Enqueue((mouse, hit));
        }
    }

    internal static bool TryTake(out MouseEvent mouse, out MouseHit hit)
    {
        lock (PendingGate)
        {
            if (PendingQueue.Count == 0)
            {
                mouse = default;
                hit = MouseHit.None;
                return false;
            }
            (mouse, hit) = PendingQueue.Dequeue();
            return true;
        }
    }

    internal static void ClearPending()
    {
        lock (PendingGate) PendingQueue.Clear();
    }

    // Capability gate shared by TerminalSurface and tests. Redirected streams and
    // dumb/unknown Windows console handles must not emit mouse modes.
    internal static bool CanEnableMouse(bool inputRedirected, bool outputRedirected,
        bool windowsAttached, bool windows, string? term) =>
        !inputRedirected && !outputRedirected &&
        (windows ? windowsAttached : !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase));

    private static bool TryDigit(string text, out int value)
    {
        value = 0;
        if (text.Length == 0) return false;
        foreach (var c in text)
            if (c is < '0' or > '9') return false;
        return int.TryParse(text, out value);
    }
}
