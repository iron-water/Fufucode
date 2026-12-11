using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using SkiaSharp;
using FuFuCode.Core.Reading;

namespace FuFuCode.Fui;

internal enum Ink
{
    Plain, Header, User, Assistant, Tool, Quiet, Error, Status, Approval, Composer, PanelTitle, Selection,
    Heading, Code, CodeFence, Thinking, Info,
    SyntaxKeyword, SyntaxType, SyntaxString, SyntaxNumber, SyntaxComment, SyntaxFunction, SyntaxProperty,
    SyntaxOperator, DiffAdded, DiffRemoved, DiffMeta, Link, MarkdownStrong, MarkdownEmphasis, MarkdownStrike,
    QuoteBar, Quote, ToolSuccess, ToolRunning,
    ToolBorder, ToolTitle, ToolTarget, ToolPath, ToolWarn, ToolError,
    AnimDim, AnimLow, AnimMid, AnimBright, AnimPeak, AnimNoteLow, AnimNotePeak,
    MarkdownStrongEmphasis, MarkdownUnderline, MarkdownHighlight, MarkdownKbd, MarkdownScript, MarkdownAbbr,
    Heading1, Heading2, Heading3, Heading4, Heading5, Heading6,
    AlertNote, AlertTip, AlertImportant, AlertWarning, AlertCaution,
    CodeLineNumber, CodeHighlight, BorderActive, GroupHeader
}

internal readonly record struct TranscriptScrollAnchor(
    int BlockIndex,
    int RowOffsetInBlock,
    int ViewportRowOffset,
    int TranscriptTopRow = -1);

internal readonly record struct StyledSpan(
    string Text,
    Ink Ink = Ink.Plain,
    string? Link = null,
    int? FgRgb = null,
    int? BgRgb = null);
internal readonly record struct ImageStrip(int Column, string Sixel);
internal readonly record struct ScreenRow(string Text, Ink Ink = Ink.Plain, IReadOnlyList<ImageStrip>? Images = null,
    int ImageIndent = 0, StyledSpanList? Spans = null);
internal sealed record PaneColumnsSnapshot(
    ScreenRow[]? LeftRows, int LeftWidth, bool LeftFocused, bool LeftDragging,
    ScreenRow[] ChatRows, int ChatOffsetX, int ChatWidth,
    ScreenRow[]? RightRows, int RightStartCol, int RightWidth, bool RightFocused, bool RightDragging);
internal sealed record TranscriptScrollbarSnapshot(
    int Column, int TopRow, int BottomRow, int ThumbStart, int ThumbEnd, bool Dragging);
internal sealed record TerminalFrame(int Width, ScreenRow[] Rows, int CursorRow, int CursorColumn, int ViewportRows, int MaxScroll,
    int PickerRows = 0, bool CanApprove = false, MouseRegions? Mouse = null, PaneColumnsSnapshot? Panes = null,
    TranscriptScrollbarSnapshot? Scrollbar = null);

internal sealed class TerminalLayout
{
    private readonly List<MessageBlock> _blocks = [];
    private readonly List<int> _timelineUserIndices = [];
    private readonly List<bool> _assistantRails = [];
    private readonly MarkdownLines _composerPreviewMarkdown = new();
    private int _columns;
    private ImageCells? _cell;
    private bool _cards;
    private string? _project;
    private MarkdownRenderOptions _markdownOptions = MarkdownRenderOptions.Default;
    private FormulaRenderOptions _mathOptions = FormulaRenderOptions.Default;
    private int _total, _bodyRows, _transcriptTopRow, _viewportFirst;
    private readonly Dictionary<string, (string Row0, string Row1)> _cardThumbCache = new(StringComparer.Ordinal);
    private sealed record AttachmentTrayPlan(
        bool UseCardGrid,
        int RowCount,
        int CardsPerRow,
        int CardWidth,
        int VisibleCount,
        int CardHeight = 5);

    internal int ScrollToLine(int transcriptIndex)
    {
        if (_blocks.Count == 0) return 0;
        var index = Math.Clamp(transcriptIndex, 0, _blocks.Count - 1);
        while (index < _blocks.Count - 1 && _blocks[index].RowCount == 0) index++;
        var target = _blocks[index].First + _blocks[index].ContentRowOffset;
        return Math.Clamp(_total - _bodyRows - target, 0, Math.Max(0, _total - _bodyRows));
    }

    private int FindBlockForRow(int targetRow)
    {
        int lo = 0, hi = _blocks.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_blocks[mid].First + _blocks[mid].RowCount <= targetRow) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal TranscriptScrollAnchor? CaptureScrollAnchor(int? preferredScreenRow = null)
    {
        if (_blocks.Count == 0 || _bodyRows <= 0) return null;
        var viewportOffset = preferredScreenRow is { } screenRow &&
                             screenRow >= _transcriptTopRow &&
                             screenRow < _transcriptTopRow + _bodyRows
            ? screenRow - _transcriptTopRow
            : 0;
        var targetLine = Math.Clamp(_viewportFirst + viewportOffset, 0, Math.Max(0, _total - 1));
        var idx = FindBlockForRow(targetLine);
        if (idx < _blocks.Count)
        {
            var block = _blocks[idx];
            if (block.RowCount > 0 && targetLine >= block.First && targetLine < block.First + block.RowCount)
                return new(idx, targetLine - block.First, viewportOffset, _transcriptTopRow);
        }
        return null;
    }

    internal int ResolveScrollAnchor(TranscriptScrollAnchor anchor)
    {
        if (_blocks.Count == 0 || _bodyRows <= 0) return 0;
        var maxScroll = Math.Max(0, _total - _bodyRows);
        var idx = Math.Clamp(anchor.BlockIndex, 0, _blocks.Count - 1);
        while (idx > 0 && _blocks[idx].RowCount == 0) idx--;
        while (idx < _blocks.Count - 1 && _blocks[idx].RowCount == 0) idx++;
        var block = _blocks[idx];
        var clampedOffset = block.RowCount > 0 ? Math.Clamp(anchor.RowOffsetInBlock, 0, block.RowCount - 1) : 0;
        var desiredLine = block.First + clampedOffset;
        var targetViewportOffset = anchor.TranscriptTopRow >= 0
            ? anchor.ViewportRowOffset + (anchor.TranscriptTopRow - _transcriptTopRow)
            : anchor.ViewportRowOffset;
        var desiredFirst = Math.Max(0, desiredLine - Math.Clamp(targetViewportOffset, 0, Math.Max(0, _bodyRows - 1)));
        var desiredEnd = desiredFirst + _bodyRows;
        return Math.Clamp(_total - desiredEnd, 0, maxScroll);
    }

    internal TerminalFrame ArrangeAnchored(TuiView view, int width, int height,
        int? preserveAnchorRow, Action<int>? applyAnchoredScroll, ImageCells? cell = null)
    {
        TranscriptScrollAnchor? anchor = applyAnchoredScroll is not null
            ? CaptureScrollAnchor(preserveAnchorRow)
            : null;
        var frame = Arrange(view, width, height, cell);
        if (anchor is { } captured && applyAnchoredScroll is not null)
        {
            var appliedScroll = view.Scroll;
            for (var pass = 0; pass < 2; pass++)
            {
                var anchoredScroll = ResolveScrollAnchor(captured);
                if (anchoredScroll == appliedScroll) break;
                appliedScroll = anchoredScroll;
                applyAnchoredScroll(anchoredScroll);
                frame = Arrange(view with { Scroll = anchoredScroll }, width, height, cell);
            }
        }
        return frame;
    }

    internal TerminalFrame Arrange(TuiView view, int width, int height, ImageCells? cell = null)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var totalColumns = width - 1; // leave the terminal's wrap-pending cell unused, even on the bottom line
        FuiSidePanelCatalog.ComputeWidths(totalColumns, view.SidePanel, view.RightPanel,
            out var sidebarWidth, out var rightSidebarWidth);
        var chatOffsetX = sidebarWidth > 0 ? sidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var rightTotalWidth = rightSidebarWidth > 0 ? rightSidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var columns = Math.Max(0, totalColumns - chatOffsetX - rightTotalWidth);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var composerShape = ComposerShape(view.ComposerShape);
        var prompt = ComposerPrompt(columns, view.EditorMode, composerShape);
        var draft = TerminalText.CleanMapped(view.Draft, view.Cursor, out var cursor, out var draftOffsetMap);
        var selectionStart = -1;
        var selectionEnd = -1;
        if (view.SelectionStart >= 0 && view.SelectionEnd > view.SelectionStart)
        {
            selectionStart = CeilingGrapheme(draft,
                draftOffsetMap[Math.Clamp(view.SelectionStart, 0, view.Draft.Length)]);
            selectionEnd = CeilingGrapheme(draft,
                draftOffsetMap[Math.Clamp(view.SelectionEnd, 0, view.Draft.Length)]);
        }
        var promptWidth = TerminalText.Width(prompt);
        var boxedComposer = composerShape == "box" && columns >= 8 && prompt.Length > 0 && prompt[0] == '│';
        var draftWidth = Math.Max(1, columns - promptWidth - (boxedComposer ? 2 : 0));
        var draftLines = new List<TerminalText.Slice>();
        TerminalText.Wrap(draft, draftWidth, 0, draftLines);
        var caretLine = draftLines.FindLastIndex(line => line.Start <= cursor);
        var caretStart = draftLines[caretLine].Start;
        var caretCell = Math.Min(draftWidth, TerminalText.Width(draft.AsSpan(caretStart, cursor - caretStart)));

        var dialog = view.Approval is null || view.Dialog?.Id == TuiController.ExitDialogId ? view.Dialog : null;
        var overlay = view.Approval is null && dialog is null ? view.Overlay : null;
        var hasModal = overlay is not null || dialog is not null;
        var showHeader = height >= (!hasModal ? 4 : 6);
        var showTabBar = showHeader && view.Tabs is { Count: > 1 } && height >= (!hasModal ? 6 : 8) && columns >= 12;
        var headerRows = (showHeader ? 1 : 0) + (showTabBar ? 1 : 0);
        var statusRows = height >= (!hasModal ? 5 : 7) ? 1 : 0;
        var composerToolbarRows = height >= 8 && columns >= 8 ? 1 : 0;
        var composerBottomRows = composerShape == "box" && columns >= 8 && height >= 9 ? 1 : 0;
        var keepTranscript = height >= 3 ? 1 : 0;

        var request = view.Approval is null ? "" : TerminalText.Clean(view.Approval).Trim();
        var requestBreak = request.IndexOf('\n');
        var approvalTitle = requestBreak >= 0 ? request[..requestBreak] : request;
        var approvalDetail = requestBreak >= 0 ? request[(requestBreak + 1)..] : "";
        var approvalTitleFits = TerminalText.Width(approvalTitle) + 16 <= columns;
        var approvalContent = approvalTitleFits ? approvalDetail : request;
        var approval = new List<TerminalText.Slice>();
        var approvalWidth = Math.Max(1, columns - (columns >= 8 ? 3 : 2));
        if (approvalContent.Length != 0) TerminalText.Wrap(approvalContent, approvalWidth, 0, approval);
        var approvalRoom = Math.Max(1, height - headerRows - statusRows - composerBottomRows - composerToolbarRows -
            keepTranscript - 1);
        var approvalRows = view.Approval is null
            ? 0
            : Math.Min(2 + approval.Count, Math.Min(Math.Max(3, height / 3), approvalRoom));
        var allowKeys = ApprovalKeys(view.ApprovalAllowsSession);
        // Native confirms put the tool name on the first line and its arguments on the following lines.
        // The title and action sit in the card rules, so a short approval still paints one detail row.
        var visibleDetails = approvalRows >= 3 && approval.Take(approvalRows - 2)
            .Any(line => !string.IsNullOrWhiteSpace(line.Text));
        var canApprove = approvalRows >= 3 && columns >= TerminalText.Width(allowKeys) && visibleDetails &&
            (requestBreak < 0 || approvalTitleFits || approvalRows - 2 >= approval.Count);
        var composerHint = ComposerHint(view, overlay);

        var attachments = view.Attachments ?? [];
        var trayEntries = CollectTrayEntries(attachments, view.ComposerAtoms, view.Draft);
        var maxTrayRoom = Math.Max(0, height - headerRows - statusRows - approvalRows - composerBottomRows - composerToolbarRows - keepTranscript - 2);
        var attachmentTray = PlanAttachmentTray(trayEntries, columns, maxTrayRoom, boxedComposer);
        var attachmentTrayRows = attachmentTray.RowCount;

        var remaining = height - headerRows - statusRows - composerBottomRows - composerToolbarRows - approvalRows - attachmentTrayRows;
        var markdownOptions = view.MarkdownOptions ?? MarkdownRenderOptions.Default;
        var maxDraftRows = Math.Clamp(view.MaxDraftRows, 2, 16);
        var composerPreviewActive = view.ComposerMarkdownPreview && string.IsNullOrWhiteSpace(view.InlineEditHint);
        List<ScreenRow>? composerPreviewRows = null;
        var composerPreviewMaxScroll = 0;
        var composerPreviewScroll = 0;
        int draftRows;
        if (composerPreviewActive)
        {
            composerPreviewRows = BuildComposerPreviewRows(draft, draftWidth, markdownOptions, view.MarkdownPreviewKey);
            var previewCap = Math.Clamp(Math.Max(maxDraftRows, 10), 2, Math.Max(2, height / 2));
            draftRows = Math.Min(composerPreviewRows.Count, Math.Min(previewCap, Math.Max(0, remaining - keepTranscript)));
            composerPreviewMaxScroll = Math.Max(0, composerPreviewRows.Count - draftRows);
            composerPreviewScroll = Math.Clamp(view.ComposerPreviewScroll, 0, composerPreviewMaxScroll);
            if (composerHint.Length == 0)
            {
                composerHint = composerPreviewMaxScroll > 0
                    ? $"MD 预览 {composerPreviewScroll + 1}-{composerPreviewScroll + draftRows}/{composerPreviewRows.Count} · {view.MarkdownPreviewKey} 返回编辑 · ↑↓ 滚动"
                    : $"MD 预览 · {view.MarkdownPreviewKey} 返回编辑";
            }
        }
        else
        {
            draftRows = Math.Min(draftLines.Count, Math.Min(Math.Clamp(height / 3, 1, maxDraftRows), Math.Max(0, remaining - keepTranscript)));
        }
        var panelRoom = Math.Max(0, remaining - draftRows - (height >= 4 ? 1 : 0));
        var panelLimit = dialog is not null
            ? Math.Min(Math.Max(6, (height * 3) / 4), panelRoom)
            : overlay is { Kind: FuiOverlayKind.Outline or FuiOverlayKind.Transcript or FuiOverlayKind.Copy
            or FuiOverlayKind.Context or FuiOverlayKind.Capabilities or FuiOverlayKind.Extensions
            or FuiOverlayKind.Mcp or FuiOverlayKind.Jobs or FuiOverlayKind.Help }
            ? panelRoom
            : overlay is { Kind: FuiOverlayKind.Slash }
            ? Math.Min(Math.Max(14, (height * 2) / 3), panelRoom)
            : Math.Min(Math.Max(1, height / 2), panelRoom);
        var panelRows = dialog is not null
            ? Math.Min(FuiDialogPanel.DesiredRows(dialog, columns), panelLimit)
            : overlay is null ? 0 : Math.Min(PickerPanel.DesiredRows(overlay), panelLimit);
        var dockRoom = !hasModal && view.Approval is null && remaining - draftRows - panelRows >= 6
            ? Math.Min(Math.Max(0, (remaining - draftRows - panelRows) / 2), Math.Max(0, remaining - draftRows - panelRows - 4))
            : 0;
        var dockRowsList = FuiComposerDocks.BuildRows(view, columns, dockRoom, hasModal, out var dockActions);
        var dockRows = dockRowsList.Count;
        var bodyRows = remaining - draftRows - panelRows - dockRows;

        // Cards need enough room for a header, content, and a closing rail. Narrow or tiny terminals
        // keep the same wrapped text with a compact role rail so a resize never makes rows disappear.
        var cardLayout = view.CompactCards && columns >= 24 && bodyRows >= 4;
        var palette = TuiTheme.FromEnvironment(view.Theme).Palette;
        var isDark = palette switch
        {
            TuiPalette.Light => false,
            TuiPalette.Dark => true,
            _ => cell is not null ? FormulaRaster.InferIsDark(cell) : true
        };
        var baseMath = view.MathOptions ?? FormulaRenderOptions.Default;
        var mathOptions = baseMath with
        {
            IsDark = isDark,
            ColorMode = palette == TuiPalette.Mono ? "mono" : baseMath.ColorMode
        };
        var total = UpdateTranscript(view.Lines, columns, view.ExpandTools, view.DetailedTools, view.ShowThinking, view.Busy, view.Approval,
            view.Project, cell, cardLayout, view.ResolveImage, view.ImageGeneration, view.ToolOverrides, markdownOptions, mathOptions);

        var allowScrollChrome = !hasModal && view.Approval is null && bodyRows >= 6;
        var selectionCoversTop = view.TranscriptSelection is { } selTop &&
            Math.Min(selTop.AnchorRow, selTop.HeadRow) <= headerRows;
        var selectionCoversBottom = view.TranscriptSelection is { } selBot &&
            Math.Max(selBot.AnchorRow, selBot.HeadRow) >= headerRows + bodyRows - 1;
        var tentativeMaxScroll = Math.Max(0, total - bodyRows);
        var tentativeScroll = Math.Clamp(view.Scroll, 0, tentativeMaxScroll);
        var showJumpLatest = allowScrollChrome && tentativeScroll > 0 && !selectionCoversBottom;
        MessageBlock? pinnedPrompt = null;
        if (allowScrollChrome && tentativeScroll > 0 && !selectionCoversTop)
        {
            var probeEnd = Math.Max(0, total - tentativeScroll);
            var probeFirst = Math.Max(0, probeEnd - bodyRows);
            for (var i = _blocks.Count - 1; i >= 0; i--)
            {
                var candidate = _blocks[i];
                if (IsTimelineUserPrompt(candidate) && candidate.First < probeFirst)
                {
                    pinnedPrompt = candidate;
                    break;
                }
            }
        }
        var pinnedPromptRows = pinnedPrompt is not null ? 1 : 0;
        var jumpLatestRows = showJumpLatest ? 1 : 0;
        var transcriptRows = Math.Max(1, bodyRows - pinnedPromptRows - jumpLatestRows);

        (_total, _bodyRows) = (total, transcriptRows);
        var maxScroll = Math.Max(0, total - transcriptRows);
        var scroll = Math.Clamp(view.Scroll, 0, maxScroll);
        var end = Math.Max(0, total - scroll);
        var first = Math.Max(0, end - transcriptRows);
        _transcriptTopRow = headerRows + pinnedPromptRows;
        _viewportFirst = first;

        var headerRowIndex = -1;
        MouseZone[]? headerZones = null;
        var tabBarRowIndex = -1;
        MouseZone[]? tabBarZones = null;
        if (showHeader)
        {
            headerRowIndex = 0;
            rows[0] = HeaderRow(view, columns, out headerZones);
        }
        if (showTabBar && view.Tabs is { Count: > 1 } tabs)
        {
            tabBarRowIndex = 1;
            rows[1] = TabBarRow(tabs, columns, out tabBarZones);
        }
        var row = headerRows;
        var pinnedPromptRow = -1;
        var pinnedPromptScroll = 0;
        if (pinnedPrompt is not null && row < rows.Length)
        {
            pinnedPromptRow = row;
            pinnedPromptScroll = Math.Clamp(total - transcriptRows - (pinnedPrompt.First + pinnedPrompt.ContentRowOffset), 0, maxScroll);
            rows[row++] = PinnedPromptBar(TimelinePromptPreview(pinnedPrompt), columns);
        }

        List<int>? toolRows = null;
        Dictionary<int, int>? toolRowBlocks = null;
        List<int>? thinkingRows = null;
        Dictionary<int, MouseZone[]>? transcriptLinks = null;
        Dictionary<int, MouseZone[]>? welcomeRowZones = null;
        if (view.ShowWelcome && view.Lines.Count == 0 && transcriptRows > 0)
        {
            var welcomeStart = row;
            var welcome = WelcomeRows(view, columns, transcriptRows, out var hintLocalRow, out var hintZones);
            for (var i = 0; i < welcome.Count && i < transcriptRows; i++) rows[row++] = welcome[i];
            if (hintLocalRow >= 0 && hintLocalRow < transcriptRows && hintZones is { Length: > 0 })
                welcomeRowZones = new Dictionary<int, MouseZone[]> { [welcomeStart + hintLocalRow] = hintZones };
        }
        else
        {
            // Only materialize visible rows; jump straight to first visible block via binary search.
            var startBlock = FindBlockForRow(first);
            for (var blockIdx = startBlock; blockIdx < _blocks.Count; blockIdx++)
            {
                var block = _blocks[blockIdx];
                if (block.First >= end) break;
                var from = Math.Max(0, first - block.First);
                var to = Math.Min(block.RowCount, end - block.First);
                if (to > from && block.Kind == "tool")
                {
                    toolRows ??= [];
                    toolRowBlocks ??= [];
                    for (var i = 0; i < to - from; i++)
                    {
                        toolRows.Add(row + i);
                        toolRowBlocks[row + i] = blockIdx;
                    }
                }
                else if (to > from && block.Kind == "thinking")
                {
                    thinkingRows ??= [];
                    for (var i = 0; i < to - from; i++) thinkingRows.Add(row + i);
                }
                for (var i = from; i < to; i++)
                {
                    var painted = block.Visible(i, columns);
                    var paintedRowIndex = row;
                    rows[row++] = painted;
                    if (painted.Spans is { Count: > 0 } rowSpans)
                    {
                        List<MouseZone>? rowLinkList = null;
                        var spanCol = 0;
                        foreach (var sp in rowSpans)
                        {
                            var w = TerminalText.Width(sp.Text);
                            if (sp.Link is { Length: > 0 } link && w > 0)
                            {
                                rowLinkList ??= [];
                                rowLinkList.Add(new(spanCol, spanCol + w, link));
                            }
                            spanCol += w;
                        }
                        if (rowLinkList is not null)
                        {
                            transcriptLinks ??= [];
                            transcriptLinks[paintedRowIndex] = rowLinkList.ToArray();
                        }
                    }
                }
            }
        }

        row = headerRows + pinnedPromptRows + transcriptRows;
        var transcriptTopRow = headerRows + pinnedPromptRows;
        var transcriptBottomRow = Math.Max(transcriptTopRow, row - 1);
        var jumpLatestRow = -1;
        var jumpLatestStart = -1;
        var jumpLatestEnd = -1;
        if (showJumpLatest && row < rows.Length)
        {
            jumpLatestRow = row;
            rows[row++] = JumpLatestBar(view.UnseenLines, columns, out jumpLatestStart, out jumpLatestEnd);
        }

        // Apply mouse drag / double-click selection highlight cleanly in chat-local coordinates.
        TranscriptSelectionHelper.ApplyHighlight(rows, view.TranscriptSelection,
            transcriptTopRow, transcriptBottomRow, columns);

        // Compute sleek 1-column draggable overlay scrollbar (painted by TerminalSurface without
        // mutating transcript row text, keeping copy-selection & DECSTBM hardware scroll 100% pure).
        var transcriptScrollbarCol = -1;
        var transcriptScrollbarTop = -1;
        var transcriptScrollbarBottom = -1;
        TranscriptScrollbarSnapshot? scrollbarSnapshot = null;
        if (maxScroll > 0 && transcriptRows >= 3 && columns >= 24 && dialog is null)
        {
            transcriptScrollbarCol = columns - 1;
            transcriptScrollbarTop = transcriptTopRow;
            transcriptScrollbarBottom = transcriptBottomRow;
            var trackHeight = transcriptBottomRow - transcriptTopRow + 1;
            var thumbSize = Math.Clamp((int)Math.Round(trackHeight * (transcriptRows / (double)Math.Max(1, total))), 1, Math.Max(1, trackHeight - 1));
            var travel = Math.Max(0, trackHeight - thumbSize);
            var ratio = 1.0 - Math.Clamp(scroll / (double)maxScroll, 0.0, 1.0);
            var thumbStart = transcriptTopRow + (int)Math.Round(ratio * travel);
            var thumbEnd = Math.Min(transcriptBottomRow, thumbStart + thumbSize - 1);
            scrollbarSnapshot = new(chatOffsetX + transcriptScrollbarCol, transcriptTopRow, transcriptBottomRow,
                thumbStart, thumbEnd, view.DraggingDivider == 3);
        }

        row = headerRows + bodyRows;
        Dictionary<int, string>? dockRowActions = null;
        for (var i = 0; i < dockRows && row < rows.Length; i++)
        {
            var dockRowIndex = row;
            rows[row++] = dockRowsList[i];
            if (i < dockActions.Count && dockActions[i] is { Length: > 0 } dockAct)
            {
                dockRowActions ??= [];
                dockRowActions[dockRowIndex] = dockAct;
            }
        }
        var statusRow = -1;
        MouseZone[] statusZones = [];
        if (statusRows > 0)
        {
            statusRow = row;
            var selectionHint = view.TranscriptSelection is { } activeSel && !TranscriptSelectionHelper.IsEmpty(activeSel)
                ? "📋 复制 · Esc 取消"
                : "";
            var leftHint = selectionHint.Length > 0
                ? selectionHint
                : composerShape == "box" && composerBottomRows == 0 ? composerHint : "";
            rows[row++] = StatusRow(view, scroll, columns, composerShape, leftHint);
            statusZones = StatusZones(rows[statusRow].Text);
        }
        var approvalRow = -1;
        var approvalAction = "";
        if (approvalRows > 0)
        {
            rows[row++] = ApprovalTopRow(approvalTitleFits ? approvalTitle : "", columns);
            if (approvalRows == 2)
                rows[row++] = ApprovalDividerRow(columns);
            else if (approvalRows >= 3)
            {
                for (var i = 0; i < approvalRows - 2; i++)
                    rows[row++] = ApprovalContentRow(approval[i].Text, columns);
                approvalRow = row;
                var actionRow = ApprovalActionRow(canApprove, view.ApprovalAllowsSession, columns);
                approvalAction = actionRow.Text;
                rows[row++] = actionRow;
            }
        }

        var pickerRows = 0;
        var pickerTop = -1;
        var pickerBottom = -1;
        var pickerStart = 0;
        var pickerVisible = 0;
        var pickerLeftColumn = 0;
        var pickerColumns = 0;
        PickerControlHit[]? pickerControlHits = null;
        var pickerScrollbarCol = -1;
        var pickerScrollbarTop = -1;
        var pickerScrollbarBottom = -1;
        var pickerTotalItems = 0;
        var pickerDetailMaxScroll = 0;
        var pickerDetailStartCol = -1;
        var pickerDetailEndCol = -1;
        var pickerDetailScrollbarCol = -1;
        var pickerDetailScrollbarTop = -1;
        var pickerDetailScrollbarBottom = -1;

        var dialogTop = -1;
        var dialogBottom = -1;
        FuiDialogHit[]? dialogHits = null;
        var dialogScrollbarCol = -1;
        var dialogScrollbarTop = -1;
        var dialogScrollbarBottom = -1;
        var dialogMaxScroll = 0;
        var dialogCursorRow = -1;
        var dialogCursorCol = -1;

        if (dialog is not null && panelRows > 0)
        {
            dialogTop = row;
            dialogBottom = row + panelRows - 1;
            var painted = FuiDialogPanel.Paint(dialog, rows.AsSpan(row, panelRows), row, columns);
            dialogHits = painted.Hits;
            dialogScrollbarCol = painted.ScrollbarCol;
            dialogScrollbarTop = painted.ScrollbarTopRow;
            dialogScrollbarBottom = painted.ScrollbarBottomRow;
            dialogMaxScroll = painted.MaxScroll;
            dialogCursorRow = painted.CursorRow;
            dialogCursorCol = painted.CursorCol;
            row += panelRows;
        }
        else if (overlay is not null)
        {
            pickerTop = row;
            pickerBottom = row + Math.Max(0, panelRows - 1);
            pickerTotalItems = overlay.Items.Count;
            var helpSettings = FuiSettings.Default with { EnterScheme = view.EnterScheme };
            var painted = PickerPanel.PaintDetailed(overlay, rows.AsSpan(row, panelRows), row, columns, helpSettings);
            pickerRows = painted.Visible;
            pickerControlHits = painted.ControlHits.Length > 0 ? painted.ControlHits : null;
            pickerScrollbarCol = painted.ScrollbarCol;
            pickerScrollbarTop = painted.ScrollbarTop;
            pickerScrollbarBottom = painted.ScrollbarBottom;
            pickerDetailMaxScroll = painted.DetailMaxScroll;
            pickerDetailStartCol = painted.DetailPaneStartCol;
            pickerDetailEndCol = painted.DetailPaneEndCol;
            pickerDetailScrollbarCol = painted.DetailScrollbarCol;
            pickerDetailScrollbarTop = painted.DetailScrollbarTop;
            pickerDetailScrollbarBottom = painted.DetailScrollbarBottom;
            if (overlay.Kind == FuiOverlayKind.Help)
            {
                (pickerStart, pickerVisible) = FuiHelpOverlay.Window(overlay, panelRows, columns);
                (pickerLeftColumn, pickerColumns) = FuiHelpOverlay.CommandHitRange(columns, Math.Max(0, panelRows - 3));
            }
            else
            {
                (pickerStart, pickerVisible) = PickerWindow(overlay, panelRows, columns);
                pickerColumns = PickerHitColumns(overlay, panelRows, columns);
            }
            row += panelRows;
        }

        var attachmentHeaderRow = -1;
        AttachmentCardHit[]? attachmentCards = null;
        if (attachmentTrayRows != 0)
        {
            var trayRowsBuilt = BuildAttachmentTray(trayEntries, attachmentTray, columns, cell, row, view.ComposerAtoms,
                view.Draft, boxedComposer, out attachmentCards);
            attachmentHeaderRow = row;
            foreach (var trayRow in trayRowsBuilt)
                rows[row++] = trayRow;
        }

        var start = Math.Clamp(caretLine - draftRows + 1, 0, Math.Max(0, draftLines.Count - draftRows));
        var anyPanelFocused = view.SidePanel is { Focused: true } || view.RightPanel is { Focused: true };
        var cursorRow = dialog is not null
            ? dialogCursorRow
            : draftRows == 0 || anyPanelFocused || composerPreviewActive ? -1 : row + caretLine - start;
        var cursorColumn = dialog is not null && dialogCursorCol >= 0
            ? Math.Min(width - 1, chatOffsetX + dialogCursorCol)
            : Math.Min(width - 1, chatOffsetX + promptWidth + caretCell);
        var composerTop = draftRows == 0 ? -1 : row;
        string[]? composerLines = draftRows == 0 || composerPreviewActive ? null : new string[draftRows];
        int[]? composerStarts = draftRows == 0 || composerPreviewActive ? null : new int[draftRows];
        var inverse = InverseMap(draftOffsetMap, view.Draft.Length);
        var continuationPrefix = promptWidth > 0 && prompt.Length > 0 && prompt[0] is '│' or '▌' or '▎'
            ? prompt[0] + new string(' ', Math.Max(0, promptWidth - 1))
            : new string(' ', promptWidth);
        if (composerPreviewActive && composerPreviewRows is not null)
        {
            for (var i = 0; i < draftRows; i++)
            {
                var previewRow = composerPreviewRows[composerPreviewScroll + i];
                rows[row++] = columns == 0
                    ? new("", Ink.Composer)
                    : ComposerPreviewRow(continuationPrefix, previewRow, columns, boxedComposer);
            }
        }
        else
        {
            for (var i = 0; i < draftRows; i++)
            {
                var lineIndex = start + i;
                var line = draftLines[lineIndex];
                var prefix = lineIndex == 0 ? prompt : continuationPrefix;
                rows[row++] = composerShape != "box" && i == 0 && view.Draft.Length == 0
                    ? ComposerEmptyRow(prefix, composerHint, columns)
                    : columns == 0
                        ? new("", Ink.Composer)
                        : ComposerRow(prefix, line, lineIndex, draft, draftLines, selectionStart, selectionEnd,
                            view.ComposerAtoms, boxedComposer ? columns : 0);
                if (composerLines is not null && composerStarts is not null)
                {
                    var rawStart = inverse[Math.Clamp(line.Start, 0, inverse.Length - 1)];
                    composerStarts[i] = rawStart;
                    var rawEnd = view.Draft.IndexOf('\n', Math.Min(rawStart, view.Draft.Length));
                    if (rawEnd < 0) rawEnd = view.Draft.Length;
                    composerLines[i] = rawStart <= rawEnd ? view.Draft[rawStart..rawEnd] : "";
                }
            }
        }
        var composerBottomRow = -1;
        MouseZone[]? composerBottomZones = null;
        if (composerBottomRows != 0 && row < rows.Length)
        {
            composerBottomRow = row;
            var bottomRow = ComposerBottomRow(columns, composerHint);
            rows[row++] = bottomRow;
            composerBottomZones = ComposerBottomZones(bottomRow.Text, !string.IsNullOrWhiteSpace(view.InlineEditHint));
        }
        var composerToolbarRow = -1;
        MouseZone[]? composerToolbarZones = null;
        if (composerToolbarRows != 0 && row < rows.Length)
        {
            composerToolbarRow = row;
            var rawSegments = view.StatusSegments is { Count: > 0 } ? string.Join(" · ", view.StatusSegments) : "";
            rows[row++] = ComposerToolbarRow(view, rawSegments, columns, out composerToolbarZones);
        }

        MouseZone[]? sidebarTabZones = null;
        var sidebarMaxScroll = 0;
        var sidebarTabRow = -1;
        MouseZone? leftTimelineToggle = null;
        MouseZone? leftCloseZone = null;
        var leftTimelineStartCol = -1;
        var leftTimelineEndCol = -1;
        IReadOnlyDictionary<int, TimelineRowTarget>? leftTimelineTicks = null;
        var leftTimelinePreviewOpen = false;
        var leftTimelinePage = 0;
        var leftTimelinePageCount = 1;
        MouseZone? leftTimelinePrevPage = null;
        MouseZone? leftTimelineNextPage = null;
        var leftTimelinePageButtonRow = -1;
        var leftTimelineStripPrevRow = -1;
        var leftTimelineStripNextRow = -1;
        IReadOnlyDictionary<int, string>? leftSidebarBodyActions = null;

        MouseZone[]? rightSidebarTabZones = null;
        var rightSidebarMaxScroll = 0;
        MouseZone? rightTimelineToggle = null;
        MouseZone? rightCloseZone = null;
        var rightTimelineStartCol = -1;
        var rightTimelineEndCol = -1;
        IReadOnlyDictionary<int, TimelineRowTarget>? rightTimelineTicks = null;
        var rightTimelinePreviewOpen = false;
        var rightTimelinePage = 0;
        var rightTimelinePageCount = 1;
        MouseZone? rightTimelinePrevPage = null;
        MouseZone? rightTimelineNextPage = null;
        var rightTimelinePageButtonRow = -1;
        var rightTimelineStripPrevRow = -1;
        var rightTimelineStripNextRow = -1;
        IReadOnlyDictionary<int, string>? rightSidebarBodyActions = null;

        var leftDividerCol = sidebarWidth > 0 ? sidebarWidth : -1;
        var rightDividerCol = rightSidebarWidth > 0 ? chatOffsetX + columns + (FuiSidePanelCatalog.DividerColumns - 1) : -1;
        var rightSidebarStart = rightSidebarWidth > 0 ? rightDividerCol + 1 : -1;
        PaneColumnsSnapshot? panes = null;

        if (sidebarWidth > 0 || rightSidebarWidth > 0)
        {
            var ticks = BuildTimelineTicks(total, transcriptRows, first, end, maxScroll);
            ScreenRow[]? leftRows = null;
            ScreenRow[]? rightRows = null;
            if (sidebarWidth > 0 && view.SidePanel is { } leftPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    leftPanel with { Side = FuiSidePanelSide.Left, TimelineTicks = ticks },
                    sidebarWidth, height);
                leftRows = painted.Rows;
                sidebarTabZones = painted.TabZones;
                sidebarMaxScroll = painted.MaxScroll;
                leftTimelineToggle = painted.TimelineToggleZone;
                leftCloseZone = painted.CloseZone;
                leftTimelineStartCol = painted.TimelineStartCol;
                leftTimelineEndCol = painted.TimelineEndCol;
                leftTimelineTicks = painted.TimelineRowTargets;
                leftTimelinePreviewOpen = painted.TimelinePreviewOpen;
                leftTimelinePage = painted.TimelinePage;
                leftTimelinePageCount = painted.TimelinePageCount;
                leftTimelinePrevPage = painted.TimelinePrevPageZone;
                leftTimelineNextPage = painted.TimelineNextPageZone;
                leftTimelinePageButtonRow = painted.TimelinePageButtonRow;
                leftTimelineStripPrevRow = painted.TimelineStripPrevRow;
                leftTimelineStripNextRow = painted.TimelineStripNextRow;
                leftSidebarBodyActions = painted.BodyRowActions;
                sidebarTabRow = 0;
            }
            if (rightSidebarWidth > 0 && view.RightPanel is { } rightPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    rightPanel with { Side = FuiSidePanelSide.Right, TimelineTicks = ticks },
                    rightSidebarWidth, height);
                rightRows = painted.Rows;
                rightSidebarTabZones = painted.TabZones;
                rightSidebarMaxScroll = painted.MaxScroll;
                rightTimelineToggle = painted.TimelineToggleZone;
                rightCloseZone = painted.CloseZone;
                rightTimelineStartCol = painted.TimelineStartCol;
                rightTimelineEndCol = painted.TimelineEndCol;
                rightTimelineTicks = painted.TimelineRowTargets;
                rightTimelinePreviewOpen = painted.TimelinePreviewOpen;
                rightTimelinePage = painted.TimelinePage;
                rightTimelinePageCount = painted.TimelinePageCount;
                rightTimelinePrevPage = painted.TimelinePrevPageZone;
                rightTimelineNextPage = painted.TimelineNextPageZone;
                rightTimelinePageButtonRow = painted.TimelinePageButtonRow;
                rightTimelineStripPrevRow = painted.TimelineStripPrevRow;
                rightTimelineStripNextRow = painted.TimelineStripNextRow;
                rightSidebarBodyActions = painted.BodyRowActions;
                sidebarTabRow = 0;
            }
            var chatRows = rows;
            var leftFocused = view.SidePanel?.Focused == true;
            var leftDragging = view.DraggingDivider == 1;
            var rightFocused = view.RightPanel?.Focused == true;
            var rightDragging = view.DraggingDivider == 2;
            panes = new PaneColumnsSnapshot(
                leftRows, sidebarWidth, leftFocused, leftDragging,
                chatRows, chatOffsetX, columns,
                rightRows, rightSidebarStart, rightSidebarWidth, rightFocused, rightDragging);
            rows = FuiSidePanelCatalog.ComposeSidebars(
                leftRows, sidebarWidth, leftFocused, leftDragging,
                chatRows,
                rightRows, rightSidebarWidth, rightFocused, rightDragging,
                totalColumns);
        }

        var (allowStart, allowEnd) = canApprove
            ? TextRange(approvalAction, view.ApprovalAllowsSession ? ApprovalOnceKey : "F2 允许") : (-1, -1);
        var (sessionStart, sessionEnd) = canApprove && view.ApprovalAllowsSession
            ? TextRange(approvalAction, ApprovalSessionKey) : (-1, -1);
        var (rejectStart, rejectEnd) = TextRange(approvalAction, "F3 拒绝");
        return new(width, rows, cursorRow, cursorColumn, transcriptRows, maxScroll, pickerRows, canApprove,
            new MouseRegions(pickerTop, pickerStart, pickerVisible, pickerColumns, approvalRow,
                allowStart, allowEnd, rejectStart, rejectEnd, composerTop, draftRows, promptWidth,
                composerLines, composerStarts, statusRow, statusZones, toolRows is null ? [] : toolRows.ToArray(),
                pinnedPromptRow, pinnedPromptScroll, jumpLatestRow, jumpLatestStart, jumpLatestEnd,
                pickerLeftColumn, sidebarWidth, sidebarTabRow, sidebarTabZones, sidebarMaxScroll, chatOffsetX,
                toolRowBlocks,
                leftDividerCol, rightDividerCol, rightSidebarStart, rightSidebarWidth,
                rightSidebarTabZones, rightSidebarMaxScroll,
                leftTimelineToggle, leftTimelineStartCol, leftTimelineEndCol, leftTimelineTicks,
                rightTimelineToggle, rightTimelineStartCol, rightTimelineEndCol, rightTimelineTicks,
                transcriptTopRow, transcriptBottomRow, columns, leftCloseZone, rightCloseZone,
                leftTimelinePreviewOpen, leftTimelinePage, leftTimelinePageCount,
                leftTimelinePrevPage, leftTimelineNextPage, leftTimelinePageButtonRow,
                leftTimelineStripPrevRow, leftTimelineStripNextRow,
                rightTimelinePreviewOpen, rightTimelinePage, rightTimelinePageCount,
                rightTimelinePrevPage, rightTimelineNextPage, rightTimelinePageButtonRow,
                rightTimelineStripPrevRow, rightTimelineStripNextRow,
                headerRowIndex, headerZones, composerBottomRow, composerBottomZones,
                dockRowActions, attachmentHeaderRow, welcomeRowZones,
                thinkingRows is null ? null : thinkingRows.ToArray(),
                transcriptLinks, pickerBottom, leftSidebarBodyActions, rightSidebarBodyActions,
                sessionStart, sessionEnd,
                dialogTop, dialogBottom, dialogHits, dialogScrollbarCol, dialogScrollbarTop, dialogScrollbarBottom, dialogMaxScroll,
                pickerControlHits, pickerScrollbarCol, pickerScrollbarTop, pickerScrollbarBottom, pickerTotalItems,
                transcriptScrollbarCol, transcriptScrollbarTop, transcriptScrollbarBottom, maxScroll,
                attachmentCards, composerToolbarRow, composerToolbarZones, tabBarRowIndex, tabBarZones,
                pickerDetailMaxScroll, pickerDetailStartCol, pickerDetailEndCol,
                pickerDetailScrollbarCol, pickerDetailScrollbarTop, pickerDetailScrollbarBottom,
                composerPreviewMaxScroll),
            panes, scrollbarSnapshot);
    }

    private IReadOnlyList<FuiSidePanelTimelineTick> BuildTimelineTicks(int total, int transcriptRows,
        int viewFirst, int viewEnd, int maxScroll)
    {
        if (_blocks.Count == 0 || total <= 0) return [];
        var userIndices = _timelineUserIndices;
        userIndices.Clear();
        for (var i = 0; i < _blocks.Count; i++)
        {
            if (IsTimelineUserPrompt(_blocks[i]))
                userIndices.Add(i);
        }
        if (userIndices.Count == 0) return [];

        var activeTurn = 0;
        for (var t = 0; t < userIndices.Count; t++)
        {
            var block = _blocks[userIndices[t]];
            if (block.First < viewEnd) activeTurn = t;
            else break;
        }

        var ticks = new FuiSidePanelTimelineTick[userIndices.Count];
        for (var t = 0; t < userIndices.Count; t++)
        {
            var startBlock = _blocks[userIndices[t]];
            var nextStart = t + 1 < userIndices.Count ? _blocks[userIndices[t + 1]].First : total;
            var spanRows = Math.Max(1, nextStart - startBlock.First);
            var targetLine = startBlock.First + startBlock.ContentRowOffset;
            var targetScroll = Math.Clamp(total - transcriptRows - targetLine, 0, maxScroll);
            var pos = userIndices.Count == 1
                ? 0.0
                : Math.Clamp((double)startBlock.First / Math.Max(1, total - 1), 0.0, 1.0);
            var weight = spanRows >= 12 ? 2 : 1;
            var preview = TimelinePromptPreview(startBlock);
            ticks[t] = new(t, targetScroll, pos, t == activeTurn, weight, preview);
        }
        return ticks;
    }

    private static bool IsTimelineUserPrompt(MessageBlock block) =>
        block.RowCount > 0 && IsTimelineUserPrompt(block.Kind, block.SourceText, block.HasImages);

    internal static bool IsTimelineUserPrompt(string kind, string? sourceText, bool hasImages = false)
    {
        if (!string.Equals(kind, "user", StringComparison.Ordinal))
            return false;
        var remainder = StripLeadingSyntheticXml((sourceText ?? "").AsSpan().Trim());
        if (remainder.IsEmpty)
            return hasImages;
        if (remainder.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
            remainder.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal) ||
            remainder.StartsWith("[Request interrupted", StringComparison.OrdinalIgnoreCase) ||
            remainder.StartsWith("[任务已中断]", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static string TimelinePromptPreview(MessageBlock block)
    {
        var stripped = StripLeadingSyntheticXml(block.SourceText.AsSpan().Trim()).ToString();
        var formatted = MessageBlock.FormatUserTranscriptText(stripped);
        var preview = TerminalText.SingleLine(formatted).Trim();
        return preview.Length == 0 && block.HasImages ? "[图片附件]" : preview;
    }

    private static ReadOnlySpan<char> StripLeadingSyntheticXml(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<string> syntheticTags =
        [
            "shell_output",
            "system-reminder",
            "local-command-stdout",
            "local-command-stderr",
            "command-name",
            "task-notification"
        ];

        while (!span.IsEmpty && span[0] == '<')
        {
            var matched = false;
            foreach (var tag in syntheticTags)
            {
                if (!StartsWithOpenTag(span, tag)) continue;
                var openEnd = span.IndexOf('>');
                if (openEnd < 0) return ReadOnlySpan<char>.Empty;
                var closeMarker = $"</{tag}>";
                var closeIdx = span[(openEnd + 1)..].IndexOf(closeMarker.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (closeIdx < 0) return ReadOnlySpan<char>.Empty;
                span = span[(openEnd + 1 + closeIdx + closeMarker.Length)..].TrimStart();
                matched = true;
                break;
            }
            if (!matched) break;
        }
        return span;

        static bool StartsWithOpenTag(ReadOnlySpan<char> text, string tag)
        {
            if (text.Length < tag.Length + 2 || text[0] != '<') return false;
            if (!text.Slice(1, tag.Length).Equals(tag.AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
            var next = text[1 + tag.Length];
            return next is '>' or ' ' or '\t' or '\r' or '\n' or '/';
        }
    }

    private static (int Start, int Visible) PickerWindow(FuiOverlay overlay, int panelRows, int columns)
    {
        var count = overlay.Items.Count;
        if (panelRows < 4)
        {
            var compactRows = panelRows - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
            if (count == 0 || compactRows <= 1) return (0, 0);
            var compactSelected = Math.Clamp(overlay.Selected, 0, count - 1);
            var compactVisible = Math.Max(1, Math.Min(count, compactRows - 1));
            return (Math.Clamp(compactSelected - compactVisible / 2, 0, Math.Max(0, count - compactVisible)),
                compactVisible);
        }
        var bodyRows = panelRows - 2 - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
        if (count == 0 || bodyRows <= 0) return (0, 0);
        var selected = Math.Clamp(overlay.Selected, 0, count - 1);
        var split = columns >= 80 && (bodyRows >= 4 ||
            overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2);
        var visible = split
            ? Math.Max(1, Math.Min(count, bodyRows))
            : VisibleItems(overlay, bodyRows, selected);
        return (Math.Clamp(selected - visible / 2, 0, Math.Max(0, count - visible)), visible);
    }

    private static int VisibleItems(FuiOverlay overlay, int bodyRows, int selected)
    {
        var detail = FuiAgentActivityRoster.IsJobViewTitle(overlay.Title)
            ? TerminalText.SingleLine(overlay.Items[selected].Detail ?? "")
            : TerminalText.SingleLine(overlay.Message ?? overlay.Items[selected].Detail ?? "");
        var hasDetail = detail.Length > 0 && bodyRows >= 2;
        return Math.Max(1, Math.Min(overlay.Items.Count, bodyRows - (hasDetail ? 1 : 0)));
    }

    private static int PickerHitColumns(FuiOverlay overlay, int panelRows, int columns)
    {
        var bodyRows = panelRows - 2 - (string.IsNullOrWhiteSpace(overlay.Footer) ? 0 : 1);
        if (columns >= 80 && overlay.Items.Count > 0 &&
            (bodyRows >= 4 || overlay.Kind != FuiOverlayKind.Picker && bodyRows >= 2))
        {
            var left = PickerPanel.SplitLeftWidth(overlay, columns);
            if (columns - left - 7 >= 18) return left + 3;
        }
        return columns;
    }

    private static (int Start, int End) TextRange(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        if (index < 0) return (-1, -1);
        var start = TerminalText.Width(text.AsSpan(0, index));
        return (start, start + TerminalText.Width(value));
    }

    private static ScreenRow HeaderRow(TuiView view, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0) return new("");
        const string brand = "FUI";
        var brandWidth = TerminalText.Width(brand);
        if (columns <= brandWidth)
        {
            zones = [new(0, columns, "commands")];
            return new(TerminalText.Clip(brand, columns), Ink.Header);
        }

        var project = TerminalText.ProjectLabel(view.Project);
        var title = string.IsNullOrWhiteSpace(view.SessionTitle) ? "" : TerminalText.SingleLine(view.SessionTitle);
        var session = SessionLabel(view.Session);
        var (elevationBadge, elevationInk) = ResolveHeaderElevationBadge(view, columns);
        var elevationWidth = TerminalText.Width(elevationBadge);
        var showPanelToggles = columns >= 60;
        var toggleWidth = showPanelToggles ? 3 : 0; // "◧ ◨"
        var rightReserve = toggleWidth + (elevationWidth > 0 ? elevationWidth + (showPanelToggles ? 2 : 1) : 0);
        var titleText = columns >= 52 && title.Length != 0 ? " · " + TerminalText.Clip(title, Math.Max(8, (columns - rightReserve) / 4)) : "";
        var sessionText = columns >= 72 && session.Length != 0 ? "  #" + session : "";
        var reserved = brandWidth + rightReserve +
            TerminalText.Width(titleText) + TerminalText.Width(sessionText) + (showPanelToggles ? 4 : 2);
        var pathLimit = Math.Max(1, columns - reserved);
        var path = TerminalText.Clip(project, pathLimit, tail: true);
        var left = brand + "  ▸ " + path + titleText + sessionText;
        var fill = Math.Max(1, columns - TerminalText.Width(left) - rightReserve);

        var zoneList = new List<MouseZone>(10);
        var spans = new List<StyledSpan>(14);
        var col = 0;

        void AddSpan(string part, Ink ink, string? action = null)
        {
            if (part.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(part, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        AddSpan(brand, Ink.Header, "commands");
        AddSpan("  ", Ink.Quiet);
        var projectStart = col;
        AddSpan("▸ ", Ink.Quiet);
        AddSpan(path, Ink.Info);
        if (col > projectStart) zoneList.Add(new(projectStart, col, "move"));
        if (titleText.Length != 0) AddSpan(titleText, Ink.Header, "rename");
        if (sessionText.Length != 0) AddSpan(sessionText, Ink.Quiet, "resume");
        if (elevationWidth > 0 || showPanelToggles)
        {
            AddSpan(new string(' ', fill), Ink.Quiet);
            if (elevationWidth > 0)
            {
                AddSpan(elevationBadge, elevationInk, "host-elevation");
                if (showPanelToggles) AddSpan("  ", Ink.Quiet);
            }
            if (showPanelToggles)
            {
                AddSpan("◧", view.SidePanel is not null ? Ink.Header : Ink.Quiet, "panel-left");
                AddSpan(" ", Ink.Quiet);
                AddSpan("◨", view.RightPanel is not null ? Ink.Header : Ink.Quiet, "panel-right");
            }
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Header, Spans: fitted);
    }

    private static (string Badge, Ink Ink) ResolveHeaderElevationBadge(TuiView view, int columns)
    {
        if (columns < 36) return ("", Ink.Quiet);
        if (view.HostIsElevated is not { } hostElevated) return ("", Ink.Quiet);
        if (view.ClientIsElevated && !hostElevated)
            return (columns >= 74 ? "⚠ 宿主普通权限" : "⚠ 普通宿主", Ink.ToolWarn);
        if (!view.ClientIsElevated && hostElevated)
            return (columns >= 74 ? "⚠ 宿主管理员" : "⚠ 高权宿主", Ink.Error);
        if (view.ClientIsElevated && hostElevated)
            return ("⚡ 管理员", Ink.AlertTip);
        return ("", Ink.Quiet);
    }

    private static ScreenRow TabBarRow(IReadOnlyList<FuiTabInfo> tabs, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0 || tabs.Count == 0) return new("");
        const string controls = " + ×";
        var showControls = columns >= 16;
        var budget = Math.Max(1, columns - (showControls ? TerminalText.Width(controls) : 0));
        var perTabMax = Math.Max(6, (budget - Math.Max(0, tabs.Count - 1)) / tabs.Count);
        var zoneList = new List<MouseZone>(tabs.Count + 2);
        var spans = new List<StyledSpan>(tabs.Count * 2 + 4);
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(text, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        for (var i = 0; i < tabs.Count && col < budget; i++)
        {
            if (i > 0) Add(" ", Ink.Quiet);
            if (col >= budget) break;
            var tab = tabs[i];
            var badge = tab.HasApproval ? " !" : tab.Busy ? " ●" : tab.UnseenCount > 0 ? $" +{Math.Min(tab.UnseenCount, 99)}" : "";
            var num = tab.Number.ToString(CultureInfo.InvariantCulture);
            var prefix = tab.Active ? "[" + num + " " : " " + num + " ";
            var suffix = tab.Active ? badge + "]" : badge + " ";
            var remaining = budget - col;
            var slot = Math.Min(perTabMax, remaining);
            var chromeW = TerminalText.Width(prefix) + TerminalText.Width(suffix);
            string piece;
            if (slot <= chromeW)
            {
                var compact = tab.Active ? $"[{num}{badge}]" : $"{num}{badge}";
                piece = TerminalText.Clip(compact, remaining);
            }
            else
            {
                var label = TerminalText.Clip(tab.Label, Math.Min(18, slot - chromeW));
                piece = prefix + label + suffix;
            }
            var ink = tab.HasApproval ? Ink.Approval : tab.Active ? Ink.Header : Ink.Quiet;
            Add(piece, ink, $"tab:{i}");
        }

        if (showControls && col + 4 <= columns)
        {
            var pad = columns - col - 4;
            if (pad > 0) Add(new string(' ', pad), Ink.Quiet);
            Add(" ", Ink.Quiet);
            Add("+", Ink.Info, "tab:clone");
            Add(" ", Ink.Quiet);
            Add("×", Ink.Quiet, "tab:close");
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Quiet, Spans: fitted);
    }

    private static ScreenRow PinnedPromptBar(string promptText, int columns)
    {
        if (columns <= 0) return new("");
        var preview = TerminalText.SingleLine(promptText).Trim();
        if (preview.Length == 0) preview = "(上一条提问)";
        const string prefix = "❯ ";
        var hint = columns >= 46 ? "  ↑ 跳转" : "";
        var budget = Math.Max(1, columns - TerminalText.Width(prefix) - TerminalText.Width(hint));
        var shown = TerminalText.Clip(preview, budget);
        var fill = Math.Max(0, columns - TerminalText.Width(prefix) - TerminalText.Width(shown) - TerminalText.Width(hint));
        var spans = new List<StyledSpan>
        {
            new(prefix, Ink.User),
            new(shown, Ink.Info)
        };
        if (fill > 0) spans.Add(new(new string(' ', fill), Ink.Quiet));
        if (hint.Length > 0) spans.Add(new(hint, Ink.Quiet));
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(prefix + shown + hint, columns), Ink.User, Spans: fitted);
    }

    private static ScreenRow JumpLatestBar(int unseenLines, int columns, out int startCol, out int endCol)
    {
        startCol = -1;
        endCol = -1;
        if (columns <= 0) return new("");
        var pill = unseenLines > 0
            ? $" ↓ 回到最新 · {unseenLines} 条新内容 "
            : " ↓ 回到最新 ";
        var clipped = TerminalText.Clip(pill, columns);
        var pillWidth = TerminalText.Width(clipped);
        var leftPad = Math.Max(0, (columns - pillWidth) / 2);
        startCol = leftPad;
        endCol = leftPad + pillWidth;
        var spans = new List<StyledSpan>(3);
        if (leftPad > 0) spans.Add(new(new string(' ', leftPad), Ink.Quiet));
        spans.Add(new(clipped, Ink.Selection));
        var rightPad = Math.Max(0, columns - endCol);
        if (rightPad > 0) spans.Add(new(new string(' ', rightPad), Ink.Quiet));
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? clipped, Ink.Selection, Spans: fitted);
    }

    private static ScreenRow StatusRow(TuiView view, int scroll, int columns, string shape, string leftHint)
    {
        if (columns <= 0) return new("");
        var status = TerminalText.SingleLine(view.Status);
        var speedText = view.Busy
            ? FuiTokenSpeedTracker.FormatSpeed(view.LiveTokensPerSecond)
            : FuiTokenSpeedTracker.FormatSpeed(view.LastTurnTokensPerSecond);
        var state = view.Approval is not null
            ? "! 等待许可"
            : view.Busy
                ? Spinner() + " " + status + (speedText is not null ? " · " + speedText : "")
                : ((status.Contains("失败", StringComparison.Ordinal) ? "× " :
                    status.Contains("中断", StringComparison.Ordinal) ? "■ " : "● ") + status +
                    (speedText is not null ? " · " + speedText : ""));
        var leftText = leftHint;
        if (scroll > 0) leftText = leftText.Length == 0 ? $"↑ {scroll}" : $"↑ {scroll}  {leftText}";
        if (columns < 8) return new(TerminalText.Clip(state, columns), Ink.Status);

        var isBox = shape == "box";
        var leftBorder = shape switch
        {
            "box" => "╭─",
            "band" => "▌ ",
            "rail" => "▏ ",
            _ => "  "
        };
        var rightBorder = isBox ? " ─╮" : "";
        var fillChar = isBox ? '─' : ' ';
        var available = Math.Max(0, columns - TerminalText.Width(leftBorder) - TerminalText.Width(rightBorder));
        var stateLimit = Math.Max(1, available - (leftText.Length == 0 ? (isBox ? 1 : 0) : 2));
        var shownState = TerminalText.Clip(state, stateLimit);
        var stateWidth = TerminalText.Width(shownState);
        var leadSpace = isBox && shownState.Length > 0 ? 1 : 0;
        var leftLimit = Math.Max(0, available - stateWidth - leadSpace - (leftText.Length > 0 ? (isBox ? 3 : 2) : 0));
        var shownLeft = leftLimit > 0 && leftText.Length > 0 ? TerminalText.Clip(leftText, leftLimit) : "";
        var leftPrefix = shownLeft.Length > 0 && isBox ? " " : "";
        var leftSuffix = shownLeft.Length > 0 ? (isBox ? " " : "  ") : "";
        var usedLeft = TerminalText.Width(leftPrefix) + TerminalText.Width(shownLeft) + TerminalText.Width(leftSuffix);
        var fillCount = Math.Max(0, available - usedLeft - leadSpace - stateWidth);
        var fill = new string(fillChar, fillCount);

        var spans = new List<StyledSpan>(7)
        {
            new(leftBorder, Ink.CodeFence)
        };
        if (shownLeft.Length != 0)
        {
            if (leftPrefix.Length != 0) spans.Add(new(leftPrefix, Ink.CodeFence));
            spans.Add(new(shownLeft, Ink.Quiet));
            if (leftSuffix.Length != 0) spans.Add(new(leftSuffix, isBox ? Ink.CodeFence : Ink.Quiet));
        }
        if (fill.Length != 0) spans.Add(new(fill, isBox ? Ink.CodeFence : Ink.Quiet));
        if (leadSpace != 0) spans.Add(new(" ", Ink.Status));
        if (shownState.Length != 0) spans.Add(new(shownState, Ink.Status));
        if (rightBorder.Length != 0) spans.Add(new(rightBorder, Ink.CodeFence));
        return new(TerminalText.Clip(string.Concat(spans.Select(span => span.Text)), columns), Ink.Status,
            Spans: FitSpans(spans, columns));
    }

    private static ScreenRow ComposerToolbarRow(TuiView view, string rawSegments, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0) return new("");

        var modeLabel = string.IsNullOrWhiteSpace(view.ExecutionMode)
            ? "权限"
            : FuiPermissionModes.Label(view.ExecutionMode);

        // Extract non-redundant right-side live badges (context window, queue, subagents, usage, plugins).
        var rightBadges = new List<(string Text, string? Action)>(4);
        var hasContextBadge = false;
        if (!string.IsNullOrWhiteSpace(rawSegments))
        {
            var parts = rawSegments.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (part.StartsWith("⬢ ", StringComparison.Ordinal) ||
                    part.StartsWith("▸ ", StringComparison.Ordinal) ||
                    part.StartsWith("◒ ", StringComparison.Ordinal) ||
                    part.StartsWith("▣ ", StringComparison.Ordinal) ||
                    part.Equals("FUMO", StringComparison.Ordinal) ||
                    part is "⇥ 0" or "◇ 0" or "∑ ?")
                    continue;
                string? badgeAction = null;
                if (part.StartsWith("◫ ", StringComparison.Ordinal)) { badgeAction = "context"; hasContextBadge = true; }
                else if (part.StartsWith("⇥ ", StringComparison.Ordinal)) badgeAction = "queue";
                else if (part.StartsWith("◇ ", StringComparison.Ordinal)) badgeAction = "agents";
                else if (part.StartsWith("∑ ", StringComparison.Ordinal)) badgeAction = "usage";
                rightBadges.Add((part, badgeAction));
            }
        }
        if (!hasContextBadge && view.ContextWindow is > 0)
            rightBadges.Insert(0, ("◫ " + FuiProviderSetup.CompactTokens(view.ContextWindow.Value), "context"));

        const string sep = "  ";
        var sepW = TerminalText.Width(sep);
        var leftItems = new (string Text, string Action, Ink Ink)[]
        {
            ("⬢ 模型", "model", Ink.Assistant),
            ("▣ " + modeLabel, "mode", Ink.Info),
            ("⊞ 工具", "tools-hub", Ink.Info),
            ("⚙ 设置", "settings", Ink.Info)
        };

        var leadPad = " ";
        var spans = new List<StyledSpan>(16);
        var zoneList = new List<MouseZone>(10);
        var col = 0;

        void Append(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(text, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        Append(leadPad, Ink.Quiet);
        for (var i = 0; i < leftItems.Length; i++)
        {
            var item = leftItems[i];
            var needed = (i > 0 ? sepW : 0) + TerminalText.Width(item.Text);
            if (i > 0 && col + needed > columns) break;
            if (i > 0) Append(sep, Ink.Quiet);
            Append(item.Text, item.Ink, item.Action);
        }

        // Pack right-side live badges (⇥ queue, ◇ agents, ∑ usage, ◫ context), then place the active model
        // immediately to their left using remaining width so live metrics are never pushed off on narrow terminals.
        if (col + 4 < columns)
        {
            var fittedRight = new List<(string Text, string? Action, Ink Ink)>(rightBadges.Count + 1);
            var rightW = 0;
            var budget = columns - col - 2;
            foreach (var badge in rightBadges)
            {
                var w = TerminalText.Width(badge.Text) + (fittedRight.Count > 0 ? sepW : 0);
                if (rightW + w > budget) break;
                fittedRight.Add((badge.Text, badge.Action, Ink.Quiet));
                rightW += w;
            }

            var modelName = TerminalText.SingleLine(view.Model ?? "").Trim();
            if (modelName.Length > 0)
            {
                var modelBudget = budget - rightW - (fittedRight.Count > 0 ? sepW : 0);
                if (modelBudget >= 6)
                {
                    var effort = string.IsNullOrWhiteSpace(view.ThinkingLevel)
                        ? null
                        : FuiThinkingLevels.Normalize(view.ThinkingLevel);
                    var effortSuffix = effort is not null && !string.Equals(effort, "off", StringComparison.OrdinalIgnoreCase)
                        ? " · " + FuiThinkingLevels.ChineseLabel(effort)
                        : null;
                    var maxWithEffort = Math.Min(modelBudget, 38);
                    var maxModelOnly = Math.Min(modelBudget, 32);
                    string shownModel;
                    if (effortSuffix is not null && TerminalText.Width(modelName + effortSuffix) <= maxWithEffort)
                        shownModel = modelName + effortSuffix;
                    else if (TerminalText.Width(modelName) <= maxModelOnly)
                        shownModel = modelName;
                    else
                        shownModel = TerminalText.Clip(modelName, maxModelOnly, tail: true);

                    if (shownModel.Length > 0)
                    {
                        var modelInk = string.Equals(modelName, "未配置模型", StringComparison.Ordinal)
                            ? Ink.ToolWarn
                            : Ink.Info;
                        var modelW = TerminalText.Width(shownModel) + (fittedRight.Count > 0 ? sepW : 0);
                        if (rightW + modelW <= budget)
                        {
                            fittedRight.Insert(0, (shownModel, "model", modelInk));
                            rightW += modelW;
                        }
                    }
                }
            }

            if (fittedRight.Count > 0)
            {
                var gap = Math.Max(2, columns - col - rightW);
                Append(new string(' ', gap), Ink.Quiet);
                for (var i = 0; i < fittedRight.Count; i++)
                {
                    if (i > 0) Append(sep, Ink.Quiet);
                    Append(fittedRight[i].Text, fittedRight[i].Ink, fittedRight[i].Action);
                }
            }
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Quiet, Spans: fitted);
    }

    private static MouseZone[] StatusZones(string row)
    {
        if (row.Length == 0) return [];
        var zones = new List<MouseZone>(4);

        var pillStartChar = row.IndexOfAny(['●', '×', '■', '!', '⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧']);
        if (pillStartChar >= 0)
        {
            var pillEndChar = row.IndexOfAny(['─', '╮'], pillStartChar);
            var slice = (pillEndChar >= 0 ? row[pillStartChar..pillEndChar] : row[pillStartChar..]).TrimEnd();
            if (slice.Length > 0)
            {
                var start = TerminalText.Width(row.AsSpan(0, pillStartChar));
                var end = start + TerminalText.Width(slice);
                if (end > start) zones.Add(new(start, end, "status-pill"));
            }
        }

        var (copyStart, copyEnd) = TextRange(row, "📋 复制");
        if (copyStart >= 0) zones.Add(new(copyStart, copyEnd, "copy-selection"));
        var (clearStart, clearEnd) = TextRange(row, "Esc 取消");
        if (clearStart >= 0) zones.Add(new(clearStart, clearEnd, "clear-selection"));

        var scrollArrow = row.IndexOf("↑ ", StringComparison.Ordinal);
        if (scrollArrow >= 0 && scrollArrow + 2 < row.Length && char.IsDigit(row[scrollArrow + 2]))
        {
            var endIdx = scrollArrow + 2;
            while (endIdx < row.Length && char.IsDigit(row[endIdx])) endIdx++;
            var start = TerminalText.Width(row.AsSpan(0, scrollArrow));
            var end = TerminalText.Width(row.AsSpan(0, endIdx));
            if (end > start) zones.Add(new(start, end, "jump-latest"));
        }
        return zones.ToArray();
    }

    private static string SessionLabel(string value)
    {
        var session = TerminalText.SingleLine(value);
        if (session.Length <= 12) return session;
        return session[..12];
    }

    private static IReadOnlyList<ScreenRow> WelcomeRows(TuiView view, int columns, int rows,
        out int hintRowIndex, out MouseZone[]? hintZones)
    {
        hintRowIndex = -1;
        hintZones = null;
        if (rows <= 0 || columns <= 0) return [];
        var content = columns >= 54
            ? new[]
            {
                "███████╗██╗   ██╗██╗",
                "██╔════╝██║   ██║██║",
                "█████╗  ██║   ██║██║",
                "██╔══╝  ██║   ██║██║",
                "██║     ╚██████╔╝██║",
                "╚═╝      ╚═════╝ ╚═╝"
            }
            : new[] { "FUI" };
        var commandKey = TerminalText.SingleLine(view.CommandKey);
        var hints = columns >= 44
            ? $"/ 命令   @ 文件   {commandKey} 面板   F1 帮助"
            : columns >= 20 ? $"{commandKey} · @ · F1" : "";
        var result = new List<ScreenRow>(content.Length + 4);
        var top = Math.Max(0, (rows - content.Length - (hints.Length == 0 ? 2 : 3)) / 2);
        for (var i = 0; i < top; i++) result.Add(new(""));
        for (var i = 0; i < content.Length; i++)
            result.Add(CenteredGradient(content[i], columns, i));
        result.Add(Centered("FUMO", columns, Ink.Assistant));
        result.Add(new(""));
        if (hints.Length != 0)
        {
            var centeredHint = Centered(hints, columns, Ink.Quiet);
            hintRowIndex = result.Count;
            result.Add(centeredHint);
            var z = new List<MouseZone>(4);
            void AddToken(string label, string action)
            {
                var (s, e) = TextRange(centeredHint.Text, label);
                if (s >= 0 && e > s) z.Add(new(s, e, action));
            }
            if (columns >= 44)
            {
                AddToken("/ 命令", "commands");
                AddToken("@ 文件", "attach");
                AddToken($"{commandKey} 面板", "commands");
                AddToken("F1 帮助", "help");
            }
            else
            {
                AddToken(commandKey, "commands");
                AddToken("@", "attach");
                AddToken("F1", "help");
            }
            if (z.Count > 0) hintZones = z.ToArray();
        }
        return result.Take(rows).ToArray();
    }

    private static ScreenRow Centered(string text, int columns, Ink ink)
    {
        text = TerminalText.Clip(TerminalText.SingleLine(text), columns);
        var left = Math.Max(0, (columns - TerminalText.Width(text)) / 2);
        return new(new string(' ', left) + text, ink);
    }

    private static ScreenRow CenteredGradient(string text, int columns, int phase)
    {
        text = TerminalText.Clip(TerminalText.SingleLine(text), columns);
        var left = Math.Max(0, (columns - TerminalText.Width(text)) / 2);
        var spans = new List<StyledSpan>();
        if (left != 0) spans.Add(new(new string(' ', left), Ink.Quiet));
        Ink[] palette = [Ink.Header, Ink.User, Ink.Heading, Ink.Tool, Ink.Link, Ink.Assistant];
        for (var i = 0; i < text.Length; i++)
        {
            var ink = text[i] == ' ' ? Ink.Quiet : palette[(i / 3 + phase) % palette.Length];
            if (spans.Count != 0 && spans[^1].Ink == ink)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + text[i] };
            else spans.Add(new(text[i].ToString(), ink));
        }
        return new(string.Concat(spans.Select(span => span.Text)), Ink.Header, Spans: StyledSpanList.From(spans));
    }

    private static ScreenRow ComposerBottomRow(int columns, string hint)
    {
        if (columns <= 0) return new("", Ink.Status);
        if (columns == 1) return new("╰", Ink.Status, Spans: StyledSpanList.From([new("╰", Ink.CodeFence)]));
        var inner = Math.Max(0, columns - 2);
        if (inner < 4 || hint.Length == 0)
        {
            var plainRule = "╰" + new string('─', inner) + "╯";
            return new(plainRule, Ink.Status, Spans: StyledSpanList.From([new(plainRule, Ink.CodeFence)]));
        }
        var cleanHint = TerminalText.SingleLine(hint);
        var maxHint = Math.Max(0, inner - 5);
        var shownHint = TerminalText.Clip(cleanHint, maxHint);
        if (shownHint.Length == 0)
        {
            var plainRule = "╰" + new string('─', inner) + "╯";
            return new(plainRule, Ink.Status, Spans: StyledSpanList.From([new(plainRule, Ink.CodeFence)]));
        }
        var lead = "╰─ ";
        var hintW = TerminalText.Width(shownHint);
        var trailDashes = Math.Max(0, columns - TerminalText.Width(lead) - hintW - 2);
        var spans = StyledSpanList.From([
            new(lead, Ink.CodeFence),
            new(shownHint, Ink.Status),
            new(" " + new string('─', trailDashes) + "╯", Ink.CodeFence)
        ]);
        return new(TerminalText.Clip(spans.Text, columns), Ink.Status, Spans: FitSpans(spans, columns));
    }

    private static string ComposerHint(TuiView view, FuiOverlay? overlay)
    {
        if (!string.IsNullOrWhiteSpace(view.InlineEditHint))
        {
            var editHint = TerminalText.SingleLine(view.InlineEditHint);
            return editHint.Contains("Enter", StringComparison.Ordinal)
                ? $"✎ {editHint}"
                : $"✎ {editHint} · Enter 保存 · Esc 取消";
        }
        return "";
    }

    private static MouseZone[] ComposerBottomZones(string row, bool inlineEditing)
    {
        if (row.Length == 0) return [];
        var zones = new List<MouseZone>(6);
        void AddToken(string label, string action)
        {
            var (s, e) = TextRange(row, label);
            if (s >= 0 && e > s) zones.Add(new(s, e, action));
        }

        if (inlineEditing)
        {
            AddToken("Enter 保存", "inline-submit");
            AddToken("Enter 发送", "inline-submit");
            AddToken("Esc 取消", "inline-cancel");
            return zones.ToArray();
        }

        AddToken("Enter 确认", "picker-accept");
        AddToken("Esc 返回", "picker-close");
        AddToken("Esc 停止", "stop");
        AddToken("Enter 插话", "busy-steer");
        AddToken("Ctrl+Enter 插队", "busy-steer");
        AddToken("Shift+Enter 排队", "busy-queue");
        AddToken("Ctrl+Enter 排队", "busy-queue");
        AddToken("Enter 换行", "toggle-enter");
        AddToken("Enter 发送", "toggle-enter");
        AddToken("Shift+Enter 换行", "toggle-enter");
        AddToken("Ctrl+Enter 提交", "submit");
        AddToken("Shift+Tab 权限", "cycle-mode");
        AddToken("@ 文件", "attach");
        AddToken("⚙ 设置", "settings");
        AddToken("返回编辑", "toggle-markdown-preview");
        return zones.ToArray();
    }

    private static void AddComposerPrefixSpans(List<StyledSpan> spans, string prefix)
    {
        if (prefix.Length == 0) return;
        if (prefix[0] is '│' or '▌' or '▎')
        {
            spans.Add(new(prefix[..1], Ink.CodeFence));
            if (prefix.Length > 1) spans.Add(new(prefix[1..], Ink.Composer));
            return;
        }
        spans.Add(new(prefix, Ink.Composer));
    }

    private static ScreenRow ComposerEmptyRow(string prefix, string hint, int columns)
    {
        var available = Math.Max(0, columns - TerminalText.Width(prefix) - 2);
        var shown = TerminalText.Clip(hint, available);
        var spans = new List<StyledSpan>(4);
        AddComposerPrefixSpans(spans, prefix);
        if (shown.Length != 0)
        {
            spans.Add(new("  ", Ink.Quiet));
            spans.Add(new(shown, Ink.Quiet));
        }
        return new(string.Concat(spans.Select(span => span.Text)), Ink.Composer, Spans: FitSpans(spans, columns));
    }

    private static StyledSpanList? FitSpans(IReadOnlyList<StyledSpan> spans, int columns)
    {
        var remaining = Math.Max(0, columns);
        var result = new List<StyledSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (remaining == 0) break;
            var text = TerminalText.Clip(span.Text, remaining);
            if (text.Length == 0) continue;
            result.Add(span with { Text = text });
            remaining -= TerminalText.Width(text);
        }
        return StyledSpanList.From(result);
    }

    private static string Spinner() => (Environment.TickCount64 / 80 % 8) switch
    {
        0 => "⠋", 1 => "⠙", 2 => "⠹", 3 => "⠸", 4 => "⠼", 5 => "⠴", 6 => "⠦", _ => "⠧"
    };

    private readonly record struct TrayCardEntry(FileAttachment? File, int AttachmentIndex, ComposerAtom? PasteAtom);

    private static List<TrayCardEntry> CollectTrayEntries(IReadOnlyList<FileAttachment> attachments,
        IReadOnlyDictionary<string, ComposerAtom>? atoms, string draft)
    {
        var list = new List<TrayCardEntry>(attachments.Count + (atoms?.Count ?? 0));
        for (var i = 0; i < attachments.Count; i++)
            list.Add(new(attachments[i], i, null));
        if (atoms is { Count: > 0 } && !string.IsNullOrEmpty(draft))
        {
            var pastes = new List<ComposerAtom>();
            foreach (var atom in atoms.Values)
            {
                if (atom.Kind == ComposerAtomKind.Paste && draft.Contains(atom.Token, StringComparison.Ordinal))
                    pastes.Add(atom);
            }
            pastes.Sort((a, b) => a.Id.CompareTo(b.Id));
            foreach (var paste in pastes)
                list.Add(new(null, -1, paste));
        }
        return list;
    }

    private static AttachmentTrayPlan PlanAttachmentTray(IReadOnlyList<TrayCardEntry> entries, int columns,
        int maxTrayRoom, bool boxedComposer)
    {
        if (entries.Count == 0 || columns < 8 || maxTrayRoom <= 0)
            return new(false, 0, 0, 0, 0, 0);

        // Visually square attachment tile: terminal cells are ~2:1 tall-to-wide, so 14 cols × 5 rows
        // (falling back to 14 cols × 4 rows when vertical room is tight) yields a compact ~1.25:1 square card.
        const int squareCardWidth = 14;
        var innerColumns = boxedComposer ? Math.Max(0, columns - 2) : columns;
        if (innerColumns >= squareCardWidth + 2 && maxTrayRoom >= 4)
        {
            var maxCardsPerRow = Math.Max(1, (innerColumns - 1) / (squareCardWidth + 1));
            var cardsPerRow = Math.Min(entries.Count, maxCardsPerRow);
            var neededGroups = (entries.Count + cardsPerRow - 1) / cardsPerRow;
            var cardH = neededGroups * 5 <= maxTrayRoom ? 5 : 4;
            if (neededGroups * cardH <= maxTrayRoom)
                return new(true, neededGroups * cardH, cardsPerRow, squareCardWidth, entries.Count, cardH);
        }
        return new(false, 1, 0, 0, entries.Count, 1);
    }

    private static (string Icon, Ink AccentInk) CardStyleFor(FileAttachment file) => file.EffectiveKind switch
    {
        FileAttachmentKind.Image => ("📷", Ink.ToolWarn),
        FileAttachmentKind.Document => ("📑", Ink.ToolTitle),
        FileAttachmentKind.Directory => ("📁", Ink.ToolTitle),
        FileAttachmentKind.Archive => ("📦", Ink.ToolTitle),
        FileAttachmentKind.Binary => ("⚙", Ink.ToolPath),
        _ => ("📄", Ink.ToolTitle)
    };

    private static bool DraftAlreadyShowsIcon(string draft, string? atomToken, string icon) =>
        !string.IsNullOrEmpty(draft) &&
        !string.IsNullOrEmpty(atomToken) &&
        !string.IsNullOrEmpty(icon) &&
        atomToken.Contains(icon, StringComparison.Ordinal) &&
        draft.Contains(atomToken, StringComparison.Ordinal);

    private ScreenRow[] BuildAttachmentTray(IReadOnlyList<TrayCardEntry> entries, AttachmentTrayPlan plan,
        int columns, ImageCells? cell, int startRow, IReadOnlyDictionary<string, ComposerAtom>? atoms,
        string draft, bool boxedComposer, out AttachmentCardHit[] hits)
    {
        if (!plan.UseCardGrid)
            return BuildCompactAttachmentStrip(entries, columns, startRow, atoms, boxedComposer, out hits);

        var hitList = new List<AttachmentCardHit>(entries.Count);
        var rows = new ScreenRow[plan.RowCount];
        var cardW = plan.CardWidth;
        var cardH = Math.Clamp(plan.CardHeight, 4, 5);
        var innerW = Math.Max(4, cardW - 2);
        var textW = Math.Max(4, cardW - 4);
        var rowGroups = (entries.Count + plan.CardsPerRow - 1) / plan.CardsPerRow;

        for (var g = 0; g < rowGroups; g++)
        {
            var rowBase = g * cardH;
            var groupFirstIdx = g * plan.CardsPerRow;
            var groupCount = Math.Min(plan.CardsPerRow, entries.Count - groupFirstIdx);
            var cardStarts = new int[groupCount];
            var curCol = boxedComposer ? 2 : 1; // Reserve col 0 for outer "│" when composer is boxed.
            for (var c = 0; c < groupCount; c++)
            {
                cardStarts[c] = curCol;
                curCol += cardW + 1;
            }

            var lineSpans = new List<StyledSpan>[cardH];
            for (var r = 0; r < cardH; r++)
            {
                lineSpans[r] = new List<StyledSpan>(groupCount * 6 + 4);
                if (boxedComposer) lineSpans[r].Add(new("│", Ink.CodeFence));
            }
            var strips1 = cell is not null ? new List<ImageStrip>(groupCount) : null;
            var strips2 = cell is not null ? new List<ImageStrip>(groupCount) : null;

            for (var c = 0; c < groupCount; c++)
            {
                for (var r = 0; r < cardH; r++)
                    lineSpans[r].Add(new(" ", Ink.Plain));

                var entry = entries[groupFirstIdx + c];
                var cardX = cardStarts[c];

                string icon;
                Ink accentInk;
                int badgeNo;
                string name;
                string formatLabel;
                string sizeLabel;
                string bottomMeta;
                Ink bottomInk;
                string? atomToken;
                var isImage = false;
                FileAttachment? file = entry.File;

                if (entry.PasteAtom is { } paste)
                {
                    icon = "📋";
                    accentInk = Ink.ToolTitle;
                    badgeNo = paste.Id;
                    atomToken = paste.Token;
                    formatLabel = paste.FormatBadge is { Length: > 0 } b ? b : "文本";
                    name = $"粘贴 #{paste.Id}";
                    var byteLen = Encoding.UTF8.GetByteCount(paste.Expansion);
                    sizeLabel = FormatByteSize(byteLen);
                    bottomMeta = $"+{paste.LineCount} 行";
                    bottomInk = Ink.ToolTitle;
                }
                else
                {
                    var f = file!;
                    isImage = f.MimeType is not null;
                    (icon, accentInk) = CardStyleFor(f);
                    badgeNo = ResolveBadgeNumber(f, entry.AttachmentIndex, atoms);
                    atomToken = f.AtomToken;
                    var trimmedPath = f.Path.TrimEnd('/', '\\');
                    name = TerminalText.SingleLine(Path.GetFileName(trimmedPath));
                    if (name.Length == 0) name = TerminalText.SingleLine(f.Path);
                    if (f.EffectiveKind == FileAttachmentKind.Directory) name += "/";
                    else if (!string.IsNullOrEmpty(f.Selector)) name += f.Selector;

                    formatLabel = isImage
                        ? (f.FormatLabel ?? ShortMimeLabel(f.MimeType!))
                        : (f.FormatLabel ?? DetectFileTypeLabel(f.Path, f));
                    var byteCount = f.ByteCount ?? (isImage ? (long)(f.EncodedBytes?.Length ?? 0) : Encoding.UTF8.GetByteCount(f.Text));
                    sizeLabel = byteCount > 0 ? FormatByteSize(byteCount) : "";
                    bottomMeta = isImage
                        ? (f.ImageWidth > 0 && f.ImageHeight > 0 ? $"{f.ImageWidth}×{f.ImageHeight}" : "图片")
                        : (f.SummaryBadge is { Length: > 0 } sb ? sb : FormatLineBadge(f));
                    bottomInk = isImage || f.IsTruncated ? Ink.ToolWarn : accentInk;
                }

                // Avoid duplicating the same emoji when the inline chip right below already displays it.
                var showHeaderIcon = !DraftAlreadyShowsIcon(draft, atomToken, icon);

                // Row 0: ╭─ #2 ─────×─╮  (or ╭─ 📷 #1 ──×─╮ when standalone without inline chip)
                var badgeTag = $"#{badgeNo}";
                var headSpans = new List<StyledSpan>(5) { new("╭─ ", Ink.ToolBorder) };
                var headW = 3;
                if (showHeaderIcon)
                {
                    var iconPart = icon + " ";
                    var iconPartW = TerminalText.Width(iconPart);
                    if (headW + iconPartW + TerminalText.Width(badgeTag) + 3 <= cardW)
                    {
                        headSpans.Add(new(iconPart, accentInk));
                        headW += iconPartW;
                    }
                }
                var tagBudget = Math.Max(1, cardW - headW - 3);
                var shownTag = TerminalText.Clip(badgeTag, tagBudget);
                headSpans.Add(new(shownTag, Ink.ToolWarn));
                headW += TerminalText.Width(shownTag);

                var remBeforeClose = cardW - headW - 3; // reserves "×─╮" (3 cols)
                if (remBeforeClose >= 1)
                {
                    headSpans.Add(new(" " + new string('─', remBeforeClose - 1), Ink.ToolBorder));
                    headW += remBeforeClose;
                }
                var closeColStart = cardX + headW;
                var closeColEnd = closeColStart + 1;
                headSpans.Add(new("×", Ink.ToolPath));
                headSpans.Add(new("─╮", Ink.ToolBorder));
                lineSpans[0].AddRange(headSpans);

                // Body rows (no repeated icon inside the card body):
                // - Sixel-capable image card: full-width miniature thumbnail on rows 1..2 (+ filename on row 3 when cardH == 5).
                // - Text/non-Sixel card: filename, format, and size cleanly stacked inside the square frame.
                var nameShown = Pad(ClipMiddle(name, textW), textW);
                var hasSixelThumb = isImage && file is not null && cell is not null &&
                    file.Preview is { Width: > 0, Height: > 0 } && textW >= 6;
                if (hasSixelThumb)
                {
                    var preview = file!.Preview!;
                    var cInfoVal = cell!.Value;
                    var thumbCols = textW;
                    var thumbKey = $"{Convert.ToHexString(file.Digest)}:{thumbCols}:{cInfoVal.Width}x{cInfoVal.Height}:{cInfoVal.Background:x6}";
                    if (!_cardThumbCache.TryGetValue(thumbKey, out var cachedThumb))
                    {
                        cachedThumb = EncodeCardThumbnail(preview, thumbCols * cInfoVal.Width, 2 * cInfoVal.Height, cInfoVal);
                        if (_cardThumbCache.Count >= 24) _cardThumbCache.Clear();
                        _cardThumbCache[thumbKey] = cachedThumb;
                    }
                    strips1!.Add(new(cardX + 2, cachedThumb.Row0));
                    strips2!.Add(new(cardX + 2, cachedThumb.Row1));

                    var blankInner = new string(' ', innerW);
                    lineSpans[1].Add(new("│", Ink.ToolBorder));
                    lineSpans[1].Add(new(blankInner, Ink.Plain));
                    lineSpans[1].Add(new("│", Ink.ToolBorder));

                    lineSpans[2].Add(new("│", Ink.ToolBorder));
                    lineSpans[2].Add(new(blankInner, Ink.Plain));
                    lineSpans[2].Add(new("│", Ink.ToolBorder));

                    if (cardH >= 5)
                    {
                        lineSpans[3].Add(new("│ ", Ink.ToolBorder));
                        lineSpans[3].Add(new(nameShown, Ink.ToolTarget));
                        lineSpans[3].Add(new(" │", Ink.ToolBorder));
                    }
                }
                else if (cardH >= 5)
                {
                    var fmtShown = Pad(TerminalText.Clip(formatLabel, textW), textW);
                    var sizeShown = Pad(TerminalText.Clip(sizeLabel, textW), textW);

                    lineSpans[1].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[1].Add(new(nameShown, Ink.ToolTarget));
                    lineSpans[1].Add(new(" │", Ink.ToolBorder));

                    lineSpans[2].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[2].Add(new(fmtShown, Ink.ToolPath));
                    lineSpans[2].Add(new(" │", Ink.ToolBorder));

                    lineSpans[3].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[3].Add(new(sizeShown, Ink.ToolPath));
                    lineSpans[3].Add(new(" │", Ink.ToolBorder));
                }
                else
                {
                    var compactInfo = sizeLabel.Length > 0 ? $"{formatLabel} · {sizeLabel}" : formatLabel;
                    var infoShown = Pad(TerminalText.Clip(compactInfo, textW), textW);

                    lineSpans[1].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[1].Add(new(nameShown, Ink.ToolTarget));
                    lineSpans[1].Add(new(" │", Ink.ToolBorder));

                    lineSpans[2].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[2].Add(new(infoShown, Ink.ToolPath));
                    lineSpans[2].Add(new(" │", Ink.ToolBorder));
                }

                // Bottom row: ╰─ 934×371 ──╯ (total display width == cardW)
                var maxMetaW = Math.Max(2, cardW - 5);
                bottomMeta = TerminalText.Clip(bottomMeta, maxMetaW);
                var metaW = TerminalText.Width(bottomMeta);
                var dashCount = Math.Max(0, cardW - 5 - metaW);
                var bottomRowIdx = cardH - 1;
                lineSpans[bottomRowIdx].Add(new("╰─ ", Ink.ToolBorder));
                lineSpans[bottomRowIdx].Add(new(bottomMeta, bottomInk));
                lineSpans[bottomRowIdx].Add(new(" " + new string('─', dashCount) + "╯", Ink.ToolBorder));

                var absRowStart = startRow + rowBase;
                hitList.Add(new(absRowStart, absRowStart + cardH - 1, cardX, cardX + cardW,
                    closeColStart, closeColEnd, absRowStart, entry.AttachmentIndex,
                    entry.PasteAtom?.Token));
            }

            for (var r = 0; r < cardH; r++)
            {
                var rowStrips = r == 1 ? strips1 : r == 2 ? strips2 : null;
                rows[rowBase + r] = MakeCardLine(lineSpans[r], columns, boxedComposer, rowStrips);
            }
        }

        hits = hitList.ToArray();
        return rows;

        static ScreenRow MakeCardLine(List<StyledSpan> spans, int cols, bool boxed, List<ImageStrip>? strips = null)
        {
            if (boxed && cols >= 2)
            {
                var used = 0;
                foreach (var sp in spans) used += TerminalText.Width(sp.Text);
                var pad = cols - 1 - used;
                if (pad > 0) spans.Add(new(new string(' ', pad), Ink.Plain));
                var fittedInner = FitSpans(spans, cols - 1);
                var finalSpans = new List<StyledSpan>((fittedInner?.Count ?? 0) + 1);
                if (fittedInner is not null)
                {
                    for (var i = 0; i < fittedInner.Count; i++) finalSpans.Add(fittedInner[i]);
                }
                var innerW = fittedInner is not null ? TerminalText.Width(fittedInner.Text) : 0;
                if (innerW < cols - 1)
                    finalSpans.Add(new(new string(' ', cols - 1 - innerW), Ink.Plain));
                finalSpans.Add(new("│", Ink.CodeFence));
                var closed = StyledSpanList.From(finalSpans);
                return new(closed.Text, Ink.ToolBorder, strips is { Count: > 0 } ? strips : null, 0, closed);
            }
            var fitted = FitSpans(spans, cols);
            var text = fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), cols);
            return new(text, Ink.ToolBorder, strips is { Count: > 0 } ? strips : null, 0, fitted);
        }
    }

    private static ScreenRow[] BuildCompactAttachmentStrip(IReadOnlyList<TrayCardEntry> entries,
        int columns, int startRow, IReadOnlyDictionary<string, ComposerAtom>? atoms, bool boxedComposer,
        out AttachmentCardHit[] hits)
    {
        var spans = new List<StyledSpan>(entries.Count * 6 + 4);
        var hitList = new List<AttachmentCardHit>(entries.Count);
        var rightLimit = boxedComposer && columns >= 2 ? columns - 1 : columns;
        var col = 0;
        if (boxedComposer && columns >= 2)
        {
            spans.Add(new("│ ", Ink.CodeFence));
            col = 2;
        }
        else
        {
            spans.Add(new(" ", Ink.Plain));
            col = 1;
        }
        for (var i = 0; i < entries.Count; i++)
        {
            if (col >= rightLimit - 4) break;
            if (i > 0)
            {
                spans.Add(new(" ", Ink.Plain));
                col++;
            }
            var entry = entries[i];
            string icon;
            Ink accentInk;
            int badge;
            string name;
            string meta;
            if (entry.PasteAtom is { } paste)
            {
                icon = "📋";
                accentInk = Ink.ToolTitle;
                badge = paste.Id;
                name = paste.FormatBadge is { Length: > 0 } b && b != "文本" ? b : "粘贴";
                meta = $" +{paste.LineCount}行";
            }
            else
            {
                var file = entry.File!;
                var isImage = file.MimeType is not null;
                (icon, accentInk) = CardStyleFor(file);
                badge = ResolveBadgeNumber(file, entry.AttachmentIndex, atoms);
                var trimmed = file.Path.TrimEnd('/', '\\');
                name = TerminalText.SingleLine(Path.GetFileName(trimmed));
                if (name.Length == 0) name = TerminalText.SingleLine(file.Path);
                if (file.EffectiveKind == FileAttachmentKind.Directory) name += "/";
                meta = isImage && file.ImageWidth > 0 && file.ImageHeight > 0
                    ? $" {file.ImageWidth}×{file.ImageHeight}"
                    : !isImage ? $" {(file.SummaryBadge is { Length: > 0 } sb ? sb : FormatLineBadge(file))}" : "";
            }
            var maxChipName = Math.Max(4, (rightLimit - col - 12) / Math.Max(1, entries.Count - i));
            var shortName = ClipMiddle(name, Math.Min(16, maxChipName));

            var startCol = col;
            void AddPart(string t, Ink ink)
            {
                var clipped = TerminalText.Clip(t, Math.Max(0, rightLimit - col));
                if (clipped.Length == 0) return;
                spans.Add(new(clipped, ink));
                col += TerminalText.Width(clipped);
            }
            AddPart("[", Ink.ToolBorder);
            AddPart($"{icon} #{badge}", accentInk);
            AddPart(" " + shortName + meta, Ink.ToolTarget);
            var closeStart = col + 1;
            AddPart(" ×", Ink.ToolPath);
            var closeEnd = Math.Max(closeStart + 1, col);
            AddPart("]", Ink.ToolBorder);

            hitList.Add(new(startRow, startRow, startCol, col, closeStart, closeEnd, startRow,
                entry.AttachmentIndex, entry.PasteAtom?.Token));
        }

        if (boxedComposer && columns >= 2)
        {
            if (col < rightLimit)
                spans.Add(new(new string(' ', rightLimit - col), Ink.Plain));
            spans.Add(new("│", Ink.CodeFence));
        }

        hits = hitList.ToArray();
        var fitted = FitSpans(spans, columns);
        return [new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns), Ink.Composer, Spans: fitted)];
    }

    private static int ResolveBadgeNumber(FileAttachment file, int index, IReadOnlyDictionary<string, ComposerAtom>? atoms)
    {
        if (file.AtomToken is { Length: > 0 } token)
        {
            if (atoms is not null && atoms.TryGetValue(token, out var atom)) return atom.Id;
            var hash = token.IndexOf('#');
            if (hash >= 0)
            {
                var end = hash + 1;
                while (end < token.Length && char.IsDigit(token[end])) end++;
                if (end > hash + 1 && int.TryParse(token.AsSpan(hash + 1, end - hash - 1), out var parsed))
                    return parsed;
            }
        }
        return index + 1;
    }

    private static string ClipMiddle(string text, int maxWidth)
    {
        if (maxWidth <= 0 || text.Length == 0) return "";
        if (TerminalText.Width(text) <= maxWidth) return text;
        if (maxWidth <= 4) return TerminalText.Clip(text, maxWidth);
        var ext = Path.GetExtension(text);
        var extW = TerminalText.Width(ext);
        if (extW > 0 && extW + 3 < maxWidth)
        {
            var headBudget = maxWidth - extW - 1;
            return TerminalText.Clip(text, headBudget + 1) + ext;
        }
        return TerminalText.Clip(text, maxWidth, tail: true);
    }

    private static string FormatByteSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB"
    };

    private static string ShortMimeLabel(string mime) => mime switch
    {
        "image/png" => "PNG",
        "image/jpeg" => "JPEG",
        "image/webp" => "WebP",
        "image/gif" => "GIF",
        "image/bmp" => "BMP",
        "image/svg+xml" => "SVG",
        _ => "IMG"
    };

    internal static string FormatUserTranscriptText(string text) => MessageBlock.FormatUserTranscriptText(text);

    private static string DetectFileTypeLabel(string path, FileAttachment file) =>
        file.IsClipboardAttachment ? "剪贴板" : DetectExtensionLabel(path);

    internal static string DetectExtensionLabel(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cs" or ".csx" => "C#",
            ".ts" or ".tsx" => "TS",
            ".js" or ".jsx" => "JS",
            ".py" => "Python",
            ".json" or ".jsonc" => "JSON",
            ".md" or ".markdown" => "Markdown",
            ".ps1" => "PowerShell",
            ".sh" => "Shell",
            ".rs" => "Rust",
            ".go" => "Go",
            ".xml" or ".axaml" or ".csproj" => "XML",
            ".yaml" or ".yml" => "YAML",
            ".txt" => "文本",
            _ => ext.Length > 1 ? ext[1..].ToUpperInvariant() : "文本"
        };
    }

    private static string FormatLineBadge(FileAttachment file)
    {
        if (file.Text.Length == 0) return "空文件";
        var lines = 1;
        foreach (var ch in file.Text) if (ch == '\n') lines++;
        return $"{lines} 行";
    }

    private static (string Row0, string Row1) EncodeCardThumbnail(ProjectImagePreview preview,
        int targetW, int targetH, ImageCells cell)
    {
        using var src = new SKBitmap(new SKImageInfo(preview.Width, preview.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        src.Pixels = preview.Pixels;
        using var dst = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(dst))
        {
            canvas.Clear(SKColors.Transparent);
            var fit = MathF.Min(targetW / (float)preview.Width, targetH / (float)preview.Height);
            var w = Math.Max(1, (int)MathF.Round(preview.Width * fit));
            var h = Math.Max(1, (int)MathF.Round(preview.Height * fit));
            var rect = new SKRect((targetW - w) / 2f, (targetH - h) / 2f, (targetW + w) / 2f, (targetH + h) / 2f);
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawBitmap(src, rect, paint);
            canvas.Flush();
        }
        var pixels = dst.Pixels;
        var row0 = EncodePreview(pixels, targetW, 0, Math.Min(cell.Height, targetH), cell);
        var row1H = Math.Max(0, targetH - cell.Height);
        var row1 = row1H > 0 ? EncodePreview(pixels, targetW, cell.Height, row1H, cell) : "";
        return (row0, row1);
    }

    // Real-color previews use a compact 6x6x6 palette. Transparent pixels stay unset so the
    // terminal background remains visible; partially transparent pixels blend into that background.
    private static string EncodePreview(SKColor[] pixels, int width, int top, int height, ImageCells cell)
    {
        var palette = new bool[216];
        var indexes = new byte[width * height];
        indexes.AsSpan().Fill(255);
        var start = top * width;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var pixel = pixels[start + y * width + x];
                if (pixel.Alpha == 0) continue;
                var red = Blend(pixel.Red, cell.Background >> 16 & 255, pixel.Alpha);
                var green = Blend(pixel.Green, cell.Background >> 8 & 255, pixel.Alpha);
                var blue = Blend(pixel.Blue, cell.Background & 255, pixel.Alpha);
                var r = (red * 5 + 127) / 255;
                var g = (green * 5 + 127) / 255;
                var b = (blue * 5 + 127) / 255;
                var index = (byte)(r * 36 + g * 6 + b);
                indexes[y * width + x] = index;
                palette[index] = true;
            }

        var bytes = new StringBuilder();
        bytes.Append("\x1bP0;1;0q\"1;1;").Append(width).Append(';').Append(height);
        for (var i = 0; i < palette.Length; i++)
        {
            if (!palette[i]) continue;
            var r = i / 36;
            var g = i / 6 % 6;
            var b = i % 6;
            bytes.Append('#').Append(i).Append(";2;").Append((r * 100 + 2) / 5).Append(';')
                .Append((g * 100 + 2) / 5).Append(';').Append((b * 100 + 2) / 5);
        }

        for (var y = 0; y < height; y += 6)
        {
            if (y != 0) bytes.Append('-');
            var band = Math.Min(6, height - y);
            var used = new bool[216];
            for (var dy = 0; dy < band; dy++)
                for (var x = 0; x < width; x++)
                {
                    var index = indexes[(y + dy) * width + x];
                    if (index != 255) used[index] = true;
                }
            for (var index = 0; index < used.Length; index++)
            {
                if (!used[index]) continue;
                var last = -1;
                for (var x = 0; x < width; x++)
                {
                    var bits = 0;
                    for (var dy = 0; dy < band; dy++)
                        if (indexes[(y + dy) * width + x] == index) bits |= 1 << dy;
                    if (bits != 0) last = x;
                }
                if (last < 0) continue;
                bytes.Append('$').Append('#').Append(index);
                for (var x = 0; x <= last;)
                {
                    var bits = 0;
                    for (var dy = 0; dy < band; dy++)
                        if (indexes[(y + dy) * width + x] == index) bits |= 1 << dy;
                    var count = 1;
                    while (x + count <= last)
                    {
                        var nextBits = 0;
                        for (var dy = 0; dy < band; dy++)
                            if (indexes[(y + dy) * width + x + count] == index) nextBits |= 1 << dy;
                        if (nextBits != bits) break;
                        count++;
                    }
                    var ch = (char)(63 + bits);
                    if (count > 3) bytes.Append('!').Append(count).Append(ch);
                    else bytes.Append(ch, count);
                    x += count;
                }
            }
        }
        return bytes.Append("\x1b\\").ToString();
    }

    private static int Blend(int foreground, int background, int alpha) =>
        (foreground * alpha + background * (255 - alpha) + 127) / 255;

    private static ScreenRow ApprovalTopRow(string title, int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        if (columns == 1) return new("╭", Ink.Approval);
        title = TerminalText.SingleLine(title);
        var spans = new List<StyledSpan>(4);
        var remaining = columns;
        void Push(string text, Ink ink, bool clip = false)
        {
            if (remaining <= 0 || text.Length == 0) return;
            var shown = clip ? TerminalText.Clip(text, remaining) : text;
            var w = TerminalText.Width(shown);
            if (w == 0 || w > remaining) return;
            spans.Add(new(shown, ink));
            remaining -= w;
        }
        Push("╭── ", Ink.ToolBorder);
        Push("! 需要许可", Ink.ToolWarn, clip: true);
        if (title.Length > 0 && remaining > 4)
        {
            Push(" · ", Ink.ToolBorder);
            Push(title, Ink.ToolTitle, clip: true);
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }

    private static ScreenRow ApprovalDividerRow(int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        if (columns == 1) return new("╰", Ink.Approval);
        var text = TerminalText.Clip("╰──", columns);
        return new(text, Ink.Approval, Spans: StyledSpanList.From([new(text, Ink.ToolBorder)]));
    }

    private const string ApprovalOnceKey = "F2 仅本次允许";
    private const string ApprovalSessionKey = "F4 本会话允许在此启动命令";

    // Keys that must fit before an approval is armed. An outside command start directory can also be
    // granted for the rest of the session; that key follows F3 so a narrow bar clips it before reject.
    private static string ApprovalKeys(bool allowSession) =>
        allowSession ? $"! {ApprovalOnceKey} · F3 拒绝" : "! F2 允许 · F3 拒绝";

    private static ScreenRow ApprovalActionRow(bool canApprove, bool allowSession, int columns)
    {
        var text = !canApprove ? "! F3 拒绝 · 放大窗口查看请求"
            : allowSession ? $"{ApprovalKeys(true)} · {ApprovalSessionKey}" : ApprovalKeys(false);
        if (columns <= 0) return new("", Ink.Approval);
        if (columns < 8)
        {
            var clipped = TerminalText.Clip(text, columns);
            return new(clipped, Ink.Approval, Spans: StyledSpanList.From([new(clipped, Ink.ToolWarn)]));
        }

        var spans = new List<StyledSpan>(6);
        var remaining = columns;
        void Push(string part, Ink ink, bool clip = false)
        {
            if (remaining <= 0 || part.Length == 0) return;
            var shown = clip ? TerminalText.Clip(part, remaining) : part;
            var w = TerminalText.Width(shown);
            if (w == 0 || w > remaining) return;
            spans.Add(new(shown, ink));
            remaining -= w;
        }

        Push("╰── ", Ink.ToolBorder);
        if (!canApprove)
        {
            Push("! F3 拒绝", Ink.ToolWarn, clip: true);
            if (remaining >= 4)
            {
                Push(" · ", Ink.ToolBorder);
                Push("放大窗口查看请求", Ink.ToolPath, clip: true);
            }
        }
        else
        {
            Push("! " + (allowSession ? ApprovalOnceKey : "F2 允许"), Ink.ToolWarn, clip: true);
            if (remaining >= 6)
            {
                Push(" · ", Ink.ToolBorder);
                Push("F3 拒绝", Ink.ToolTarget, clip: true);
            }
            if (allowSession && remaining >= 6)
            {
                Push(" · ", Ink.ToolBorder);
                Push(ApprovalSessionKey, Ink.ToolPath, clip: true);
            }
        }

        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }

    private static ScreenRow ApprovalContentRow(string text, int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        var rail = columns >= 8 ? "│  " : "  ";
        var railW = TerminalText.Width(rail);
        var inner = Math.Max(1, columns - railW);
        var clean = TerminalText.Clean(text);
        var shown = TerminalText.Clip(clean, inner);
        if (columns < 8)
            return new(TerminalText.Clip(rail + shown, columns), Ink.Approval);

        var spans = new List<StyledSpan>(4) { new(rail, Ink.ToolBorder) };
        var sep = shown.IndexOfAny([':', '：']);
        if (sep > 0 && sep < 12 && sep + 1 < shown.Length)
        {
            var head = shown[..(sep + 1)];
            var tail = shown[(sep + 1)..];
            spans.Add(new(head, Ink.ToolPath));
            if (tail.Length > 0) spans.Add(new(tail, Ink.ToolTarget));
        }
        else if (shown.Length > 0)
        {
            spans.Add(new(shown, Ink.ToolTarget));
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }

    private List<ScreenRow> BuildComposerPreviewRows(string draft, int draftWidth,
        MarkdownRenderOptions markdownOptions, string previewKey)
    {
        if (string.IsNullOrEmpty(draft))
        {
            var hint = $"Markdown 预览（输入为空 · 按 {previewKey} 返回编辑）";
            return [new(TerminalText.Clip(hint, draftWidth), Ink.Quiet)];
        }
        _composerPreviewMarkdown.Project(draft, draftWidth, markdownOptions);
        var result = new List<ScreenRow>(Math.Max(1, _composerPreviewMarkdown.Count));
        for (var i = 0; i < _composerPreviewMarkdown.Count; i++)
        {
            var item = _composerPreviewMarkdown[i];
            var rowInk = item.Ink == Ink.Plain ? Ink.Composer : item.Ink;
            var spans = MessageBlock.RemapMarkdownSpansForUser(item, Ink.Composer);
            result.Add(new(item.Text, rowInk, Spans: spans));
        }
        if (result.Count == 0) result.Add(new("", Ink.Composer));
        return result;
    }

    private static ScreenRow ComposerPreviewRow(string prefix, ScreenRow previewRow, int columns, bool boxedComposer)
    {
        var spans = new List<StyledSpan>((previewRow.Spans?.Count ?? 1) + 4);
        AddComposerPrefixSpans(spans, prefix);
        if (previewRow.Spans is { Count: > 0 } previewSpans &&
            string.Equals(previewSpans.Text, previewRow.Text, StringComparison.Ordinal))
        {
            for (var i = 0; i < previewSpans.Count; i++)
                spans.Add(previewSpans[i]);
        }
        else if (previewRow.Text.Length > 0)
        {
            spans.Add(new(previewRow.Text, previewRow.Ink));
        }
        if (boxedComposer && columns >= 8)
        {
            var innerLimit = columns - 1;
            var fitted = FitSpans(spans, innerLimit);
            var outSpans = new List<StyledSpan>((fitted?.Count ?? 0) + 2);
            var usedWidth = 0;
            if (fitted is not null)
            {
                for (var i = 0; i < fitted.Count; i++)
                {
                    outSpans.Add(fitted[i]);
                    usedWidth += TerminalText.Width(fitted[i].Text);
                }
            }
            var pad = Math.Max(0, innerLimit - usedWidth);
            if (pad > 0) outSpans.Add(new(new string(' ', pad), Ink.Composer));
            outSpans.Add(new("│", Ink.CodeFence));
            var closed = StyledSpanList.From(outSpans);
            return new(closed.Text, previewRow.Ink, Spans: closed);
        }
        var fittedPlain = FitSpans(spans, columns);
        return new(fittedPlain?.Text ?? TerminalText.Clip(prefix + previewRow.Text, columns),
            previewRow.Ink, Spans: fittedPlain);
    }

    private static ScreenRow ComposerRow(string prefix, TerminalText.Slice line, int lineIndex, string draft,
        IReadOnlyList<TerminalText.Slice> lines, int selectionStart, int selectionEnd,
        IReadOnlyDictionary<string, ComposerAtom>? atoms = null, int boxColumns = 0)
    {
        var sourceEnd = lineIndex + 1 < lines.Count ? lines[lineIndex + 1].Start : draft.Length;
        if (sourceEnd > line.Start && draft[sourceEnd - 1] == '\n') sourceEnd--;
        var source = draft[line.Start..sourceEnd];
        var overlapsSelection = selectionStart >= 0 && selectionStart < sourceEnd && selectionEnd > line.Start;
        var lineAtoms = atoms is { Count: > 0 } ? Composer.FindAtomSpans(line.Text, atoms) : null;
        if (!overlapsSelection && lineAtoms is not { Count: > 0 })
        {
            if (boxColumns >= 8 || (prefix.Length > 0 && prefix[0] is '│' or '▌' or '▎'))
            {
                var railSpans = new List<StyledSpan>(5);
                AddComposerPrefixSpans(railSpans, prefix);
                if (line.Text.Length > 0) railSpans.Add(new(line.Text, Ink.Composer));
                return FinalizeComposerRow(railSpans, prefix + line.Text, boxColumns);
            }
            return new(prefix + line.Text, Ink.Composer);
        }

        var spans = new List<StyledSpan>(10);
        AddComposerPrefixSpans(spans, prefix);
        if (overlapsSelection && !string.Equals(source, line.Text, StringComparison.Ordinal))
        {
            spans.Add(new(line.Text, Ink.Selection));
            return FinalizeComposerRow(spans, prefix + line.Text, boxColumns);
        }

        var selectedStart = overlapsSelection ? Math.Clamp(selectionStart - line.Start, 0, line.Text.Length) : 0;
        var selectedEnd = overlapsSelection ? Math.Clamp(selectionEnd - line.Start, selectedStart, line.Text.Length) : 0;
        var pos = 0;
        var atomIdx = 0;

        while (pos < line.Text.Length)
        {
            if (overlapsSelection && pos >= selectedStart && pos < selectedEnd)
            {
                spans.Add(new(line.Text[pos..selectedEnd], Ink.Selection));
                pos = selectedEnd;
                continue;
            }
            while (lineAtoms is not null && atomIdx < lineAtoms.Count && lineAtoms[atomIdx].End <= pos)
                atomIdx++;
            if (lineAtoms is not null && atomIdx < lineAtoms.Count && pos >= lineAtoms[atomIdx].Start && pos < lineAtoms[atomIdx].End)
            {
                var (_, atomEnd, atom) = lineAtoms[atomIdx];
                var segEnd = overlapsSelection && selectedStart > pos && selectedStart < atomEnd ? selectedStart : atomEnd;
                var seg = line.Text[pos..segEnd];
                AddStyledAtomSegment(spans, seg, atom.Kind);
                pos = segEnd;
                continue;
            }

            var nextStop = line.Text.Length;
            if (overlapsSelection && selectedStart > pos && selectedStart < nextStop) nextStop = selectedStart;
            if (lineAtoms is not null && atomIdx < lineAtoms.Count && lineAtoms[atomIdx].Start > pos && lineAtoms[atomIdx].Start < nextStop)
                nextStop = lineAtoms[atomIdx].Start;
            spans.Add(new(line.Text[pos..nextStop], Ink.Composer));
            pos = nextStop;
        }
        return FinalizeComposerRow(spans, prefix + line.Text, boxColumns);

        static ScreenRow FinalizeComposerRow(List<StyledSpan> spans, string plainText, int boxCols)
        {
            if (boxCols < 8)
                return new(plainText, Ink.Composer, Spans: StyledSpanList.From(spans));
            var innerLimit = boxCols - 1;
            var fitted = FitSpans(spans, innerLimit);
            var outSpans = new List<StyledSpan>((fitted?.Count ?? 0) + 2);
            var usedWidth = 0;
            if (fitted is not null)
            {
                foreach (var s in fitted)
                {
                    outSpans.Add(s);
                    usedWidth += TerminalText.Width(s.Text);
                }
            }
            var pad = Math.Max(0, innerLimit - usedWidth);
            if (pad > 0) outSpans.Add(new(new string(' ', pad), Ink.Composer));
            outSpans.Add(new("│", Ink.CodeFence));
            var result = StyledSpanList.From(outSpans);
            return new(result.Text, Ink.Composer, Spans: result);
        }

        static void AddStyledAtomSegment(List<StyledSpan> spans, string segment, ComposerAtomKind kind)
        {
            var detailInk = kind switch
            {
                ComposerAtomKind.Image => Ink.ToolWarn,
                ComposerAtomKind.Binary => Ink.ToolPath,
                _ => Ink.ToolTitle
            };
            if (segment.Length >= 2 && segment[0] == '[' && segment[^1] == ']')
            {
                spans.Add(new("[", Ink.ToolBorder));
                var inner = segment[1..^1];
                if (kind == ComposerAtomKind.Image)
                {
                    spans.Add(new(inner, Ink.ToolWarn));
                }
                else
                {
                    var dot = inner.IndexOf(" · ", StringComparison.Ordinal);
                    if (dot > 0)
                    {
                        spans.Add(new(inner[..dot], Ink.ToolWarn));
                        spans.Add(new(inner[dot..], detailInk));
                    }
                    else
                    {
                        spans.Add(new(inner, detailInk));
                    }
                }
                spans.Add(new("]", Ink.ToolBorder));
            }
            else
            {
                spans.Add(new(segment, detailInk));
            }
        }
    }

    private static int CeilingGrapheme(string text, int position)
    {
        if (position <= 0) return 0;
        if (position >= text.Length) return text.Length;
        var starts = StringInfo.ParseCombiningCharacters(text);
        var found = Array.BinarySearch(starts, position);
        return found >= 0 ? position : ~found < starts.Length ? starts[~found] : text.Length;
    }

    private static int[] InverseMap(int[] rawToClean, int rawLength)
    {
        var cleanLength = rawLength == 0 ? 0 : rawToClean[rawLength];
        var inverse = new int[cleanLength + 1];
        Array.Fill(inverse, -1);
        for (var raw = 0; raw <= rawLength; raw++)
        {
            var clean = Math.Clamp(rawToClean[raw], 0, cleanLength);
            inverse[clean] = raw;
        }
        for (var clean = 1; clean < inverse.Length; clean++)
            if (inverse[clean] < 0) inverse[clean] = inverse[clean - 1];
        if (inverse.Length != 0 && inverse[^1] < 0) inverse[^1] = rawLength;
        return inverse;
    }

    private static string ComposerShape(string? shape) => shape?.Trim().ToLowerInvariant() switch
    {
        "band" => "band",
        "rail" => "rail",
        "borderless" => "borderless",
        _ => "box"
    };

    private static string ComposerPrompt(int columns, string? mode, string shape)
    {
        var rail = shape switch { "band" => "▌ ", "rail" => "▎ ", "borderless" => "❯ ", _ => "│ " };
        var cursor = shape == "borderless" ? "" : "› ";
        if (mode is "NORMAL")
            return columns >= 20 ? $"{rail}NORMAL {cursor}" : columns >= 10 ? $"{rail}N {cursor}" :
                columns >= 5 ? "N› " : "";
        if (mode is "INSERT")
            return columns >= 20 ? $"{rail}INSERT {cursor}" : columns >= 10 ? $"{rail}I {cursor}" :
                columns >= 5 ? "I› " : "";
        if (columns >= TerminalText.Width(rail) + cursor.Length) return rail + cursor;
        return columns >= 2 ? "› " : "";
    }

    private int UpdateTranscript(IReadOnlyList<TuiLine> lines, int columns, bool expandTools, bool detailedTools, bool showThinking,
        bool busy, string? approval, string project, ImageCells? cell, bool cards,
        Func<string, ResolvedImage?>? resolveImage, long imageGeneration = 0,
        IReadOnlyDictionary<int, string>? toolOverrides = null,
        MarkdownRenderOptions? markdownOptions = null,
        FormulaRenderOptions? mathOptions = null)
    {
        var mdOpts = markdownOptions ?? MarkdownRenderOptions.Default;
        var fmOpts = mathOptions ?? FormulaRenderOptions.Default;
        if (columns != _columns || cell != _cell || cards != _cards ||
            !string.Equals(project, _project, StringComparison.Ordinal) ||
            mdOpts != _markdownOptions || fmOpts != _mathOptions)
        {
            _blocks.Clear();
            _columns = columns;
            _cell = cell;
            _cards = cards;
            _project = project;
            _markdownOptions = mdOpts;
            _mathOptions = fmOpts;
        }
        if (_blocks.Count > lines.Count) _blocks.RemoveRange(lines.Count, _blocks.Count - lines.Count);
        var row = 0;
        string? previousVisibleKind = null;
        var assistantHeaderShownInTurn = false;
        var approvalText = approval is null ? "" : TerminalText.Clean(approval).Trim();
        var projectPrefix = string.IsNullOrWhiteSpace(project) ? "" : project.Trim().TrimEnd('/', '\\');
        // Intermediate ("中途") assistant replies followed by more turn activity (tool, visible thinking,
        // or another assistant reply before the next user message) keep the left vertical rail;
        // the final assistant reply of each turn renders full-width without a left rail.
        _assistantRails.Clear();
        if (_assistantRails.Capacity < lines.Count) _assistantRails.Capacity = lines.Count;
        for (var i = 0; i < lines.Count; i++) _assistantRails.Add(false);
        var seenTurnActivity = false;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var candidate = lines[i];
            if (candidate.Kind == "user")
            {
                seenTurnActivity = false;
                continue;
            }
            if (candidate.Kind == "assistant")
            {
                _assistantRails[i] = seenTurnActivity;
                var hasContent = (busy && i == lines.Count - 1) ||
                    !string.IsNullOrWhiteSpace(candidate.Text) ||
                    candidate.Images is { Count: > 0 };
                if (hasContent) seenTurnActivity = true;
            }
            else if (candidate.Kind == "tool" || (candidate.Kind == "thinking" && showThinking))
            {
                seenTurnActivity = true;
            }
        }
        bool IsSkippableBetweenTools(int index)
        {
            if (index < 0 || index >= lines.Count) return false;
            var candidate = lines[index];
            if (candidate.Kind == "thinking" && !showThinking) return true;
            if (approvalText.Length != 0 && candidate.Kind is "approval" or "info" &&
                string.Equals(TerminalText.Clean(candidate.Text).Trim(), approvalText, StringComparison.Ordinal))
                return true;
            return false;
        }
        bool IsCollapsedToolAt(int index)
        {
            if (index < 0 || index >= lines.Count) return false;
            var candidate = lines[index];
            if (candidate.Kind != "tool") return false;
            var exp = expandTools;
            if (toolOverrides is not null && toolOverrides.TryGetValue(index, out var ov))
                exp = ov != "collapsed";
            return !exp;
        }
        bool HasAdjacentCollapsedTool(int startIndex, int step)
        {
            for (var idx = startIndex + step; idx >= 0 && idx < lines.Count; idx += step)
            {
                if (IsSkippableBetweenTools(idx)) continue;
                return IsCollapsedToolAt(idx);
            }
            return false;
        }
        for (var i = 0; i < lines.Count; i++)
        {
            if (_blocks.Count == i) _blocks.Add(new());
            var block = _blocks[i];
            var line = lines[i];
            var suppressed = approvalText.Length != 0 && line.Kind is "approval" or "info" &&
                string.Equals(TerminalText.Clean(line.Text).Trim(), approvalText, StringComparison.Ordinal);
            var visible = !suppressed && (line.Kind != "thinking" || showThinking);
            var spaced = visible && previousVisibleKind is not null &&
                !(CompactKind(previousVisibleKind) && CompactKind(line.Kind));
            var live = busy && i == lines.Count - 1 && line.Kind == "assistant";
            var showRoleHeader = true;
            if (visible && line.Kind == "user")
            {
                assistantHeaderShownInTurn = false;
            }
            else if (visible && line.Kind == "assistant")
            {
                var hasBody = live || !string.IsNullOrWhiteSpace(line.Text) || line.Images is { Count: > 0 };
                showRoleHeader = hasBody && !assistantHeaderShownInTurn;
                if (hasBody) assistantHeaderShownInTurn = true;
            }
            var blockExpand = expandTools;
            var blockDetailed = detailedTools;
            if (line.Kind == "tool" && toolOverrides is not null && toolOverrides.TryGetValue(i, out var overrideState))
            {
                blockExpand = overrideState != "collapsed";
                blockDetailed = overrideState == "detailed";
            }

            var toolGroup = default(ToolGroupContext);
            if (line.Kind == "tool" && !blockExpand)
            {
                var prevTool = HasAdjacentCollapsedTool(i, -1);
                var nextTool = HasAdjacentCollapsedTool(i, +1);
                if (prevTool || nextTool)
                {
                    var runCount = 0;
                    string? runSummary = null;
                    var runHasError = false;
                    var runHasRunning = false;
                    if (!prevTool)
                    {
                        var endIdx = i;
                        var groupIndices = new List<int>();
                        while (endIdx < lines.Count)
                        {
                            if (IsCollapsedToolAt(endIdx)) groupIndices.Add(endIdx);
                            else if (!IsSkippableBetweenTools(endIdx)) break;
                            endIdx++;
                        }
                        runCount = groupIndices.Count;
                        runSummary = SummarizeToolRun(lines, groupIndices, out runHasError, out runHasRunning);
                    }
                    toolGroup = new(InRun: true, IsFirst: !prevTool, IsLast: !nextTool,
                        RunCount: runCount, RunSummary: runSummary, RunHasError: runHasError,
                        RunHasRunning: runHasRunning, ProjectPrefix: projectPrefix);
                }
                else
                {
                    toolGroup = new(InRun: false, IsFirst: false, IsLast: false,
                        RunCount: 1, RunSummary: null, RunHasError: false,
                        RunHasRunning: false, ProjectPrefix: projectPrefix);
                }
            }
            else if (line.Kind == "tool")
            {
                toolGroup = new(InRun: false, IsFirst: false, IsLast: false,
                    RunCount: 1, RunSummary: null, RunHasError: false,
                    RunHasRunning: false, ProjectPrefix: projectPrefix);
            }

            var showAssistantRail = line.Kind == "assistant" && _assistantRails[i];
            block.Update(line, columns, blockExpand, blockDetailed, showThinking, cards, suppressed, spaced, live,
                cell, resolveImage, imageGeneration, toolGroup, showRoleHeader, mdOpts, fmOpts, project,
                showAssistantRail);
            block.First = row;
            row += block.RowCount;
            if (visible) previousVisibleKind = line.Kind;
        }
        return row;
    }

    private static string SummarizeToolRun(IReadOnlyList<TuiLine> lines, IReadOnlyList<int> indices,
        out bool hasError, out bool hasRunning)
    {
        hasError = false;
        hasRunning = false;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>(6);
        var failed = 0;
        foreach (var i in indices)
        {
            var line = lines[i];
            var tool = line.Tool is { } snap ? ToolCallProjection.Project(snap) : ToolCallProjection.ProjectLegacy(line.Text);
            if (tool.IsError) { hasError = true; failed++; }
            if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending) hasRunning = true;
            var label = tool.Kind switch
            {
                ToolCardKind.Read => "读取",
                ToolCardKind.Grep or ToolCardKind.Glob => "搜索",
                ToolCardKind.List => "目录",
                ToolCardKind.Command => "命令",
                ToolCardKind.Edit => "编辑",
                ToolCardKind.Write => "写入",
                ToolCardKind.Task => "代理",
                ToolCardKind.SubagentResult => "子代理结果",
                ToolCardKind.BackgroundCommand => "后台命令",
                ToolCardKind.WebSearch or ToolCardKind.Fetch => "网络",
                _ => tool.Verb
            };
            if (!counts.TryGetValue(label, out var n))
                order.Add(label);
            counts[label] = n + 1;
        }
        var parts = new List<string>(order.Count + 1);
        foreach (var key in order)
            parts.Add($"{counts[key]} {key}");
        if (failed > 0) parts.Add($"{failed} 失败");
        return string.Join(" · ", parts);
    }

    private readonly record struct ToolGroupContext(
        bool InRun,
        bool IsFirst,
        bool IsLast,
        int RunCount,
        string? RunSummary,
        bool RunHasError,
        bool RunHasRunning,
        string? ProjectPrefix);

    private static bool CompactKind(string kind) => kind is "thinking" or "tool";

    internal static string ShortenPathsInText(string text, string? projectPrefix)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrWhiteSpace(projectPrefix))
        {
            var proj = projectPrefix.Trim().TrimEnd('/', '\\');
            if (proj.Length > 0)
            {
                text = StripPrefixTokens(text, proj, "", comparison);
                var label = TerminalText.ProjectLabel(proj);
                if (label.Length > 0 && text.Length > label.Length + 1 &&
                    text.StartsWith(label, comparison) && text[label.Length] is '/' or '\\')
                {
                    text = text[(label.Length + 1)..];
                }
            }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('/', '\\');
        if (home.Length > 0)
        {
            text = text.Replace(home + "\\", "~\\", comparison)
                       .Replace(home + "/", "~/", comparison);
            if (string.Equals(text, home, comparison)) text = "~";
        }
        return text;

        static string StripPrefixTokens(string value, string root, string replacement, StringComparison cmp)
        {
            value = value.Replace(root + "\\", replacement, cmp)
                         .Replace(root + "/", replacement, cmp);
            return value;
        }
    }

    private static string Pad(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }

    private static string CardTop(string title, int columns)
    {
        if (columns <= 0) return "";
        if (columns == 1) return "╭";
        var shown = TerminalText.Clip(title, Math.Max(0, columns - 4));
        var line = "╭─ " + shown + " ";
        var fill = Math.Max(0, columns - TerminalText.Width(line) - 1);
        return TerminalText.Clip(line + new string('─', fill) + "╮", columns);
    }

    private static string CardBottom(int columns)
    {
        if (columns <= 0) return "";
        if (columns == 1) return "╰";
        return TerminalText.Clip("╰" + new string('─', Math.Max(0, columns - 2)) + "╯", columns);
    }

    private sealed class MessageBlock
    {
        private readonly List<TerminalText.Slice> Pieces = [];
        private readonly List<ScreenRow> _rows = [];
        private readonly List<ScreenRow> _scratchRows = [];
        private RichRows? _rich;
        private MarkdownLines? _markdown;
        private TuiLine? _line;
        private bool _plain, _hidden, _collapsed, _detailed, _cards, _suppressed, _spaced, _live, _hasRemoteImage,
            _showRoleHeader = true, _showAssistantRail;
        private long _imageGeneration;
        private long _diagramGeneration = -1;
        private int _spinnerFrame = -1;
        private ToolGroupContext _toolGroup;
        private string _kind = "";
        private Ink _roleInk;
        private int _columns;

        internal int RowCount => _hidden ? 0 : _rows.Count;
        internal int ContentRowOffset => _spaced ? 1 : 0;
        internal string Kind => _kind;
        internal string SourceText => _line?.Text ?? "";
        internal bool HasImages => _line?.Images is { Count: > 0 };
        internal int First;

        internal ScreenRow Visible(int index, int columns) => columns == 0 ? new("") : _rows[index];

        internal void Update(TuiLine line, int columns, bool expandTools, bool detailedTools, bool showThinking, bool cards, bool suppressed,
            bool spaced, bool live, ImageCells? cell, Func<string, ResolvedImage?>? resolveImage, long imageGeneration = 0,
            ToolGroupContext toolGroup = default, bool showRoleHeader = true,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null,
            bool showAssistantRail = false)
        {
            var hidden = suppressed || line.Kind == "thinking" && !showThinking;
            var collapsed = line.Kind == "tool" && !expandTools;
            var detailed = line.Kind == "tool" && detailedTools;
            var toolRunning = line.Kind == "tool" && line.Tool?.Status is ToolCallStatus.Running or ToolCallStatus.Pending;
            var spinnerFrame = toolRunning ? (int)(Environment.TickCount64 / 80 % 8) : -1;
            var diagramGen = FuiDiagramHost.Default.Generation;
            var sameLine = _line is not null &&
                (ReferenceEquals(line, _line) ||
                 (_line.Kind == line.Kind && ReferenceEquals(_line.Text, line.Text) &&
                  ReferenceEquals(_line.Tool, line.Tool) && ReferenceEquals(_line.Images, line.Images)));
            if (sameLine &&
                !(_hasRemoteImage && _imageGeneration != imageGeneration) &&
                _diagramGeneration == diagramGen &&
                _spinnerFrame == spinnerFrame &&
                _toolGroup == toolGroup &&
                _showRoleHeader == showRoleHeader &&
                _showAssistantRail == showAssistantRail &&
                _cards == cards && _hidden == hidden && _collapsed == collapsed && _detailed == detailed &&
                _suppressed == suppressed && _spaced == spaced && _live == live)
                return;

            if (!sameLine)
            {
                _hasRemoteImage = MarkdownImages.MayContainImage(line.Text) &&
                    (line.Text.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("https://", StringComparison.OrdinalIgnoreCase));
            }

            var old = _line;
            _line = line;
            _cards = cards;
            _suppressed = suppressed;
            _spaced = spaced;
            _live = live;
            _showRoleHeader = showRoleHeader;
            _showAssistantRail = showAssistantRail;
            _columns = columns;
            _imageGeneration = imageGeneration;
            _diagramGeneration = diagramGen;
            _spinnerFrame = spinnerFrame;
            _toolGroup = toolGroup;
            if (_hidden != hidden || _collapsed != collapsed || _detailed != detailed) _plain = false;
            (_hidden, _collapsed, _detailed) = (hidden, collapsed, detailed);
            _rows.Clear();
            _kind = line.Kind;
            _roleInk = RoleInk(_kind);
            if (hidden)
            {
                Pieces.Clear();
                _markdown = null;
                _rich = null;
                _plain = false;
                return;
            }
            if (_spaced) _rows.Add(new(""));
            if (_kind == "tool")
            {
                Pieces.Clear();
                BuildTool(line, columns, collapsed, detailed, cell, resolveImage, toolGroup, markdownOptions, mathOptions, projectRoot);
                return;
            }

            var card = cards && _kind == "error";
            var band = cards && _kind is "user" or "assistant";
            var rail = cards && _kind == "thinking";
            var hasBandRail = band && (_kind == "user" || _showAssistantRail);
            // Reserve the rightmost column for the transcript overlay scrollbar whenever it can appear (columns >= 24).
            var safeCols = columns >= 24 ? columns - 1 : columns;
            var compactLabel = CompactLabel(_kind);
            var showCompactLabel = !card && !rail && TerminalText.Width(compactLabel) + 2 <= safeCols;
            var contentWidth = card ? Math.Max(1, safeCols - 4) :
                hasBandRail ? Math.Max(1, safeCols - 2) :
                band ? Math.Max(1, safeCols) :
                rail ? Math.Max(1, safeCols - 2) : Math.Max(1, safeCols - (showCompactLabel ? TerminalText.Width(compactLabel) : 0));

            if (_kind == "assistant" &&
                (RichRows.MayContainMath(line.Text) ||
                 RichRows.MayContainMermaid(line.Text) ||
                 MarkdownImages.MayContainImage(line.Text) ||
                 RichRows.MayContainDiagramFile(line.Text) ||
                 line.Images is { Count: > 0 } ||
                 MarkdownImages.MayContainDataUri(line.Text)))
            {
                Pieces.Clear();
                _markdown = null;
                _rich ??= new();
                _rich.Project(line.Text, contentWidth, cell, allowMarkdown: true, allowMath: true, resolveImage, line.Images,
                    Ink.Assistant, markdownOptions, mathOptions, projectRoot);
                _plain = false;
                AddRows(_rich.Rows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            if (_kind == "assistant")
            {
                Pieces.Clear();
                _rich = null;
                _markdown ??= new();
                _markdown.Project(line.Text, contentWidth, markdownOptions);
                _plain = false;
                _scratchRows.Clear();
                if (_scratchRows.Capacity < _markdown.Count) _scratchRows.Capacity = _markdown.Count;
                for (var i = 0; i < _markdown.Count; i++)
                {
                    var item = _markdown[i];
                    _scratchRows.Add(new(item.Text, item.Ink == Ink.Plain ? Ink.Assistant : item.Ink,
                        Spans: item.Spans));
                }
                AddRows(_scratchRows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            if (_kind == "user")
            {
                Pieces.Clear();
                var userSource = ExtractUserAttachments(line.Text, out var attachmentCards);
                if (attachmentCards.Count > 0 && IsRedundantAttachmentOnlyText(userSource, attachmentCards))
                    userSource = "";
                _plain = false;
                _scratchRows.Clear();
                if (MarkdownImages.MayContainImage(userSource) || MarkdownImages.MayContainDataUri(userSource))
                {
                    _markdown = null;
                    _rich ??= new();
                    _rich.Project(userSource, contentWidth, cell, allowMarkdown: true, allowMath: false, resolveImage,
                        line.Images, _roleInk, markdownOptions, mathOptions, projectRoot, allowDiagrams: false);
                    for (var i = 0; i < _rich.Rows.Count; i++)
                    {
                        var r = _rich.Rows[i];
                        var rowInk = r.Ink == Ink.Plain ? _roleInk : r.Ink;
                        var spans = RemapScreenRowSpansForUser(r, _roleInk);
                        _scratchRows.Add(r with { Ink = rowInk, Spans = spans });
                    }
                    if (attachmentCards.Count > 0)
                        AppendUserAttachmentCards(_scratchRows, attachmentCards, contentWidth);
                    AddRows(_scratchRows, card, band, rail, showCompactLabel, compactLabel);
                    return;
                }
                if (userSource.Length > 0 || (attachmentCards.Count == 0 && line.Images is not { Count: > 0 }))
                {
                    _markdown ??= new();
                    _markdown.Project(userSource, contentWidth, markdownOptions);
                    if (_scratchRows.Capacity < _markdown.Count) _scratchRows.Capacity = _markdown.Count;
                    for (var i = 0; i < _markdown.Count; i++)
                    {
                        var item = _markdown[i];
                        var rowInk = item.Ink == Ink.Plain ? _roleInk : item.Ink;
                        var spans = RemapMarkdownSpansForUser(item, _roleInk);
                        _scratchRows.Add(new(item.Text, rowInk, Spans: spans));
                    }
                }
                else
                {
                    _markdown = null;
                }
                if (attachmentCards.Count > 0)
                    AppendUserAttachmentCards(_scratchRows, attachmentCards, contentWidth);
                if (line.Images is { Count: > 0 })
                {
                    var monoNoGraphics = cell is null &&
                        string.Equals(mathOptions?.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);
                    if (!monoNoGraphics)
                    {
                        _rich ??= new();
                        _rich.Project("", contentWidth, cell, allowMarkdown: false, allowMath: false,
                            resolveImage: null, line.Images, _roleInk, markdownOptions, mathOptions, projectRoot);
                        foreach (var imgRow in _rich.Rows)
                            _scratchRows.Add(imgRow);
                    }
                    else if (!userSource.Contains("[图片 × ", StringComparison.Ordinal))
                    {
                        _rich = null;
                        foreach (var img in line.Images)
                            _scratchRows.Add(new(TerminalText.Clip($"[图片：{img.Label}]", contentWidth), Ink.Quiet));
                    }
                    else
                    {
                        _rich = null;
                    }
                }
                else
                {
                    _rich = null;
                }
                AddRows(_scratchRows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            if (MarkdownImages.MayContainImage(line.Text) || RichRows.MayContainDiagramFile(line.Text) ||
                line.Images is { Count: > 0 } || MarkdownImages.MayContainDataUri(line.Text))
            {
                Pieces.Clear();
                _markdown = null;
                _rich ??= new();
                _rich.Project(line.Text, contentWidth, cell, allowMarkdown: false, allowMath: false, resolveImage, line.Images,
                    _roleInk, markdownOptions, mathOptions, projectRoot);
                _plain = false;
                AddRows(_rich.Rows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            _rich = null;
            _markdown = null;
            if (_kind == "info" && TryBuildStructuredInfoRows(line.Text, safeCols, projectRoot))
                return;
            // A token may complete the previous grapheme. Reflow the final two rows, not the whole answer.
            // A control sequence split across chunks instead needs the full sanitizer state; never emit its suffix raw.
            if (_plain && old is not null && old.Kind == line.Kind && line.Text.StartsWith(old.Text, StringComparison.Ordinal))
            {
                var suffix = line.Text[old.Text.Length..];
                if (ReferenceEquals(TerminalText.Clean(suffix), suffix))
                {
                    var keep = Math.Max(0, Pieces.Count - 2);
                    var start = Pieces[keep].Start;
                    Pieces.RemoveRange(keep, Pieces.Count - keep);
                    TerminalText.Wrap(line.Text, contentWidth, start, Pieces);
                    AddPieces(card, band, rail, showCompactLabel, compactLabel);
                    return;
                }
            }
            var displaySource = _kind == "user" ? FormatUserTranscriptText(line.Text) : line.Text;
            var clean = TerminalText.Clean(displaySource);
            _plain = ReferenceEquals(clean, line.Text);
            Pieces.Clear();
            TerminalText.Wrap(clean, contentWidth, 0, Pieces);
            AddPieces(card, band, rail, showCompactLabel, compactLabel);
        }

        internal sealed record UserAttachmentCard(
            string Icon,
            Ink AccentInk,
            string RawPath,
            string Title,
            string MetaLine,
            string CompactTag);

        private static readonly (string Prefix, string CloseTag, string Icon, Ink AccentInk, string Category)[] AttachmentEnvelopes =
        [
            ("[项目文件：", "[文件结束]", "📄", Ink.ToolTitle, "文件"),
            ("[文档附件：", "[文档结束]", "📑", Ink.ToolTitle, "文档"),
            ("[项目目录：", "[目录结束]", "📁", Ink.ToolTitle, "目录"),
            ("[压缩包：", "[压缩包结束]", "📦", Ink.ToolTitle, "压缩包"),
            ("[二进制文件：", "[文件结束]", "⚙", Ink.ToolPath, "二进制")
        ];

        internal static string FormatUserTranscriptText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var prose = ExtractUserAttachments(text, out var cards);
            if (cards.Count == 0) return prose;
            var badges = string.Join(' ', cards.Select(c => c.CompactTag));
            if (prose.Length == 0 || IsRedundantAttachmentOnlyText(prose, cards))
                return badges;
            return prose + " " + badges;
        }

        internal static string ExtractUserAttachments(string text, out List<UserAttachmentCard> cards)
        {
            cards = [];
            if (string.IsNullOrEmpty(text)) return text;
            var compacted = CompactPastedContentTags(text);
            if (!MayContainAttachmentEnvelope(compacted)) return compacted;

            var normalized = compacted.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var kept = new List<string>(lines.Length);
            var matchedAny = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (!TryMatchEnvelopeHeader(trimmed, out var env, out var headerInner))
                {
                    kept.Add(lines[i]);
                    continue;
                }

                var depth = 1;
                var closeIdx = -1;
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var candidate = lines[j].Trim();
                    if (string.Equals(candidate, env.CloseTag, StringComparison.Ordinal))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            closeIdx = j;
                            break;
                        }
                        continue;
                    }
                    if (TryMatchEnvelopeHeader(candidate, out var nested, out _) &&
                        string.Equals(nested.CloseTag, env.CloseTag, StringComparison.Ordinal))
                    {
                        depth++;
                    }
                }

                if (closeIdx < 0)
                {
                    kept.Add(lines[i]);
                    continue;
                }

                matchedAny = true;
                var body = closeIdx > i + 1
                    ? string.Join('\n', lines[(i + 1)..closeIdx])
                    : string.Empty;
                cards.Add(BuildUserAttachmentCard(env.Category, env.Icon, env.AccentInk, headerInner, body));
                i = closeIdx;
            }

            if (!matchedAny) return compacted;
            return string.Join('\n', kept).Trim();
        }

        private static bool MayContainAttachmentEnvelope(string text) =>
            text.Contains("[项目文件：", StringComparison.Ordinal) ||
            text.Contains("[文档附件：", StringComparison.Ordinal) ||
            text.Contains("[项目目录：", StringComparison.Ordinal) ||
            text.Contains("[压缩包：", StringComparison.Ordinal) ||
            text.Contains("[二进制文件：", StringComparison.Ordinal);

        private static bool TryMatchEnvelopeHeader(string trimmedLine,
            out (string Prefix, string CloseTag, string Icon, Ink AccentInk, string Category) envelope,
            out string inner)
        {
            foreach (var env in AttachmentEnvelopes)
            {
                if (trimmedLine.StartsWith(env.Prefix, StringComparison.Ordinal) &&
                    trimmedLine.EndsWith(']') &&
                    trimmedLine.Length > env.Prefix.Length + 1)
                {
                    envelope = env;
                    inner = trimmedLine[env.Prefix.Length..^1].Trim();
                    return inner.Length > 0;
                }
            }
            envelope = default;
            inner = "";
            return false;
        }

        private static UserAttachmentCard BuildUserAttachmentCard(
            string category, string icon, Ink accentInk, string headerInner, string body)
        {
            var bodyLines = body.Length == 0 ? 0 : body.Count(c => c == '\n') + 1;
            var byteCount = Encoding.UTF8.GetByteCount(body);
            var sizeText = byteCount > 0 ? FormatByteSize(byteCount) : "";

            string rawPath;
            var metaParts = new List<string>(4);
            string compactSuffix;

            if (category == "文件")
            {
                var truncatedHint = (string?)null;
                var truncMarker = headerInner.IndexOf("（截断预览 · ", StringComparison.Ordinal);
                if (truncMarker > 0 && headerInner.EndsWith('）'))
                {
                    rawPath = headerInner[..truncMarker].Trim();
                    truncatedHint = headerInner[(truncMarker + 1)..^1].Trim();
                }
                else
                {
                    rawPath = headerInner;
                }

                var pathWithoutSelector = StripLineSelectorForExt(rawPath);
                var fmt = DetectExtensionLabel(pathWithoutSelector);
                metaParts.Add(fmt);
                if (truncatedHint is not null)
                {
                    metaParts.Add(truncatedHint);
                }
                else
                {
                    metaParts.Add(bodyLines > 0 ? $"{bodyLines} 行" : "空文件");
                }
                if (sizeText.Length > 0) metaParts.Add(sizeText);
                compactSuffix = bodyLines > 0 ? $" · {bodyLines}行" : "";
            }
            else
            {
                var segments = headerInner.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                rawPath = segments.Length > 0 ? segments[0] : headerInner;
                for (var s = 1; s < segments.Length; s++)
                    metaParts.Add(segments[s]);

                if (category == "文档")
                {
                    if (bodyLines > 0) metaParts.Add($"{bodyLines} 行");
                    if (sizeText.Length > 0) metaParts.Add(sizeText);
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else if (category == "目录")
                {
                    if (metaParts.Count == 0) metaParts.Add(bodyLines > 0 ? $"{bodyLines} 项" : "目录");
                    else metaParts.Insert(0, "目录");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else if (category == "压缩包")
                {
                    if (metaParts.Count == 0) metaParts.Add(bodyLines > 0 ? $"{bodyLines} 项" : "压缩包");
                    else metaParts.Insert(0, "压缩包");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else // 二进制
                {
                    if (metaParts.Count == 0) metaParts.Add("二进制");
                    else metaParts.Add("二进制");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : " · 二进制";
                }
            }

            var cleanPath = TerminalText.SingleLine(rawPath).Trim();
            var title = category == "目录" && !cleanPath.EndsWith('/') && !cleanPath.EndsWith('\\')
                ? cleanPath + "/"
                : cleanPath;
            var shortName = TerminalText.SingleLine(Path.GetFileName(cleanPath.TrimEnd('/', '\\')));
            if (shortName.Length == 0) shortName = title;
            else if (category == "目录" && !shortName.EndsWith('/')) shortName += "/";

            var metaLine = string.Join(" · ", metaParts);
            var compactTag = $"[{icon} {shortName}{compactSuffix}]";
            return new(icon, accentInk, cleanPath, title, metaLine, compactTag);
        }

        private static string StripLineSelectorForExt(string path)
        {
            var lastSlash = path.LastIndexOfAny(['/', '\\']);
            var colon = path.LastIndexOf(':');
            if (colon > lastSlash && colon > 1)
                return path[..colon];
            var q = path.IndexOf('?', Math.Max(0, lastSlash + 1));
            if (q > 0) return path[..q];
            return path;
        }

        private static bool IsRedundantAttachmentOnlyText(string prose, IReadOnlyList<UserAttachmentCard> cards)
        {
            var trimmed = prose.Trim();
            if (trimmed.Length == 0) return true;
            var tokens = trimmed.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens.Length > cards.Count) return false;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var rawTok in tokens)
            {
                var tok = rawTok.Trim('"', '\'');
                if (tok.StartsWith('@')) tok = tok[1..].Trim('"', '\'');
                var matched = false;
                foreach (var card in cards)
                {
                    var cardPath = card.RawPath.TrimEnd('/', '\\');
                    var cardTitle = card.Title.TrimEnd('/', '\\');
                    var cardLeaf = Path.GetFileName(cardPath);
                    var tokNorm = tok.TrimEnd('/', '\\');
                    if (string.Equals(tokNorm, cardPath, cmp) ||
                        string.Equals(tokNorm, cardTitle, cmp) ||
                        (cardLeaf.Length > 0 && string.Equals(tokNorm, cardLeaf, cmp)))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) return false;
            }
            return true;
        }

        private static void AppendUserAttachmentCards(List<ScreenRow> rows, IReadOnlyList<UserAttachmentCard> cards, int contentWidth)
        {
            if (cards.Count == 0 || contentWidth <= 0) return;
            if (contentWidth < 18)
            {
                foreach (var card in cards)
                {
                    var text = TerminalText.Clip(card.CompactTag, contentWidth);
                    rows.Add(new(text, card.AccentInk, Spans: StyledSpanList.From([new(text, card.AccentInk)])));
                }
                return;
            }

            var maxSingleW = Math.Min(56, contentWidth);
            var minCardW = Math.Min(24, contentWidth);
            var cardWidths = new int[cards.Count];
            for (var i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                var topNeeded = 3 + TerminalText.Width(c.Icon) + 1 + TerminalText.Width(c.Title) + 3;
                var midNeeded = 4 + TerminalText.Width(c.MetaLine);
                var ideal = Math.Max(topNeeded, midNeeded);
                cardWidths[i] = Math.Clamp(ideal, minCardW, maxSingleW);
            }

            var idx = 0;
            while (idx < cards.Count)
            {
                var groupStart = idx;
                var used = cardWidths[idx];
                idx++;
                while (idx < cards.Count && used + 1 + cardWidths[idx] <= contentWidth)
                {
                    used += 1 + cardWidths[idx];
                    idx++;
                }

                var row0 = new List<StyledSpan>((idx - groupStart) * 6);
                var row1 = new List<StyledSpan>((idx - groupStart) * 4);
                var row2 = new List<StyledSpan>((idx - groupStart) * 2);

                for (var k = groupStart; k < idx; k++)
                {
                    if (k > groupStart)
                    {
                        row0.Add(new(" ", Ink.Plain));
                        row1.Add(new(" ", Ink.Plain));
                        row2.Add(new(" ", Ink.Plain));
                    }

                    var c = cards[k];
                    var w = cardWidths[k];
                    var innerW = Math.Max(2, w - 2);
                    var textW = Math.Max(1, w - 4);

                    // Top border: ╭─ 📄 title ──╮ (exact display width == w)
                    row0.Add(new("╭─ ", Ink.ToolBorder));
                    var usedTop = 3;
                    var iconPart = c.Icon + " ";
                    var iconW = TerminalText.Width(iconPart);
                    if (usedTop + iconW + 2 <= w)
                    {
                        row0.Add(new(iconPart, c.AccentInk));
                        usedTop += iconW;
                    }
                    var titleBudget = Math.Max(1, w - usedTop - 2);
                    var shownTitle = ClipMiddle(c.Title, titleBudget);
                    row0.Add(new(shownTitle, Ink.ToolTarget));
                    usedTop += TerminalText.Width(shownTitle);
                    var remTop = Math.Max(1, w - usedTop);
                    if (remTop == 1)
                        row0.Add(new("╮", Ink.ToolBorder));
                    else if (remTop == 2)
                        row0.Add(new("─╮", Ink.ToolBorder));
                    else
                        row0.Add(new(" " + new string('─', remTop - 2) + "╮", Ink.ToolBorder));

                    // Middle body: │ meta │ (exact display width == w)
                    var shownMeta = Pad(TerminalText.Clip(c.MetaLine, textW), textW);
                    row1.Add(new("│ ", Ink.ToolBorder));
                    row1.Add(new(shownMeta, Ink.ToolPath));
                    row1.Add(new(" │", Ink.ToolBorder));

                    // Bottom border: ╰───╯ (exact display width == w)
                    row2.Add(new("╰" + new string('─', innerW) + "╯", Ink.ToolBorder));
                }

                var s0 = StyledSpanList.From(row0);
                var s1 = StyledSpanList.From(row1);
                var s2 = StyledSpanList.From(row2);
                rows.Add(new(s0.Text, Ink.ToolBorder, Spans: s0));
                rows.Add(new(s1.Text, Ink.ToolPath, Spans: s1));
                rows.Add(new(s2.Text, Ink.ToolBorder, Spans: s2));
            }
        }

        private static string CompactPastedContentTags(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("<pasted_content ", StringComparison.Ordinal))
                return text;
            var sb = new StringBuilder(text.Length);
            var cursor = 0;
            while (cursor < text.Length)
            {
                var open = text.IndexOf("<pasted_content ", cursor, StringComparison.Ordinal);
                if (open < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var openEnd = text.IndexOf('>', open + 16);
                if (openEnd < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var close = text.IndexOf("</pasted_content", openEnd + 1, StringComparison.Ordinal);
                if (close < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var closeEnd = text.IndexOf('>', close + 16);
                if (closeEnd < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                sb.Append(text, cursor, open - cursor);
                var attrs = text[(open + 16)..openEnd];
                var body = text[(openEnd + 1)..close].Trim('\r', '\n');
                var lines = body.Length == 0 ? 0 : body.Count(c => c == '\n') + 1;
                var id = ExtractXmlAttr(attrs, "id") ?? "paste";
                var fmt = ExtractXmlAttr(attrs, "format");
                var fmtLabel = !string.IsNullOrEmpty(fmt) ? $" · {fmt}" : "";
                sb.Append($"[📋 #{id} · {lines}行{fmtLabel}]");
                cursor = closeEnd + 1;
            }
            return sb.ToString();

            static string? ExtractXmlAttr(string attrs, string name)
            {
                var key = name + "=\"";
                var idx = attrs.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                var start = idx + key.Length;
                var end = attrs.IndexOf('"', start);
                return end > start ? attrs[start..end] : null;
            }
        }

        private void AddPieces(bool card, bool band, bool rail, bool compactLabel, string label)
        {
            _scratchRows.Clear();
            if (_scratchRows.Capacity < Pieces.Count) _scratchRows.Capacity = Pieces.Count;
            for (var i = 0; i < Pieces.Count; i++)
            {
                var rowText = Pieces[i].Text;
                var spans = _kind is "user" or "assistant" ? StyleTranscriptChips(rowText, _roleInk) : null;
                _scratchRows.Add(new(rowText, _roleInk, Spans: spans));
            }
            AddRows(_scratchRows, card, band, rail, compactLabel, label);
        }

        private static StyledSpanList? RemapScreenRowSpansForUser(ScreenRow row, Ink baseInk)
        {
            if (row.Spans is not { Count: > 0 } spans)
                return row.Ink == Ink.Plain || row.Ink == baseInk ? StyleTranscriptChips(row.Text, baseInk) : null;
            var remapped = new List<StyledSpan>(spans.Count + 4);
            var changed = false;
            for (var i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if ((sp.Ink == Ink.Plain || sp.Ink == baseInk) && sp.Link is null && sp.FgRgb is null && sp.BgRgb is null)
                {
                    if (StyleTranscriptChips(sp.Text, baseInk) is { Count: > 0 } chips)
                    {
                        for (var j = 0; j < chips.Count; j++) remapped.Add(chips[j]);
                        changed = true;
                    }
                    else if (sp.Ink != baseInk)
                    {
                        remapped.Add(sp with { Ink = baseInk });
                        changed = true;
                    }
                    else
                    {
                        remapped.Add(sp);
                    }
                }
                else
                {
                    remapped.Add(sp);
                }
            }
            return changed ? StyledSpanList.From(remapped) : spans;
        }

        internal static StyledSpanList? RemapMarkdownSpansForUser(MarkdownLines.Row item, Ink baseInk)
        {
            if (item.Spans is not { Count: > 0 } spans)
                return item.Ink == Ink.Plain ? StyleTranscriptChips(item.Text, baseInk) : null;
            var remapped = new List<StyledSpan>(spans.Count + 4);
            var changed = false;
            for (var i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if (sp.Ink == Ink.Plain && sp.Link is null && sp.FgRgb is null && sp.BgRgb is null)
                {
                    if (StyleTranscriptChips(sp.Text, baseInk) is { Count: > 0 } chips)
                    {
                        for (var j = 0; j < chips.Count; j++) remapped.Add(chips[j]);
                    }
                    else
                    {
                        remapped.Add(sp with { Ink = baseInk });
                    }
                    changed = true;
                }
                else
                {
                    remapped.Add(sp);
                }
            }
            return changed ? StyledSpanList.From(remapped) : spans;
        }

        private static StyledSpanList? StyleTranscriptChips(string text, Ink baseInk)
        {
            if (text.Length < 4 || (!text.Contains('[') && !text.Contains("$$", StringComparison.Ordinal)))
                return null;
            List<StyledSpan>? spans = null;
            var pos = 0;
            var i = 0;
            while (i < text.Length)
            {
                if (text[i] == '[')
                {
                    var close = text.IndexOf(']', i + 2);
                    if (close > i + 2 && close - i <= 48)
                    {
                        var inner = text[(i + 1)..close];
                        var chipInk = ClassifyTranscriptChip(inner);
                        if (chipInk is { } ink)
                        {
                            spans ??= [];
                            if (i > pos) spans.Add(new(text[pos..i], baseInk));
                            spans.Add(new("[", Ink.ToolBorder));
                            spans.Add(new(inner, ink));
                            spans.Add(new("]", Ink.ToolBorder));
                            pos = i = close + 1;
                            continue;
                        }
                    }
                }
                else if (text[i] == '$' && i + 6 < text.Length && text[i + 1] == '$' &&
                         (text.AsSpan(i + 2).StartsWith("IMG", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("ATT", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("VID", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("MDL", StringComparison.Ordinal)))
                {
                    var end = i + 5;
                    while (end < text.Length && char.IsAsciiDigit(text[end]) && end - i < 12) end++;
                    if (end > i + 5 && end + 1 < text.Length && text[end] == '$' && text[end + 1] == '$')
                    {
                        var isImg = text[i + 2] == 'I';
                        spans ??= [];
                        if (i > pos) spans.Add(new(text[pos..i], baseInk));
                        spans.Add(new(text[i..(end + 2)], isImg ? Ink.ToolWarn : Ink.ToolTitle));
                        pos = i = end + 2;
                        continue;
                    }
                }
                i++;
            }
            if (spans is null) return null;
            if (pos < text.Length) spans.Add(new(text[pos..], baseInk));
            return StyledSpanList.From(spans);

            static Ink? ClassifyTranscriptChip(string inner)
            {
                if (inner.StartsWith("📷 #", StringComparison.Ordinal) || inner.StartsWith("图片 × ", StringComparison.Ordinal))
                    return Ink.ToolWarn;
                if (inner.StartsWith("📄 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📑 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📁 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📦 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📋 #", StringComparison.Ordinal) ||
                    inner.StartsWith("🔗 #", StringComparison.Ordinal) ||
                    inner.StartsWith("± #", StringComparison.Ordinal))
                    return Ink.ToolTitle;
                if (inner.StartsWith("⚙ ", StringComparison.Ordinal))
                    return Ink.ToolPath;
                return null;
            }
        }

        private void AddRows(IReadOnlyList<ScreenRow> rows, bool card, bool band, bool rail,
            bool compactLabel, string label)
        {
            var safeCols = _columns >= 24 ? _columns - 1 : _columns;
            if (card)
            {
                var title = RoleTitle(_kind);
                if (safeCols <= 1)
                {
                    _rows.Add(new(CardTop(title, safeCols), _roleInk,
                        Spans: safeCols == 1 ? StyledSpanList.From([new("╭", Ink.ToolBorder)]) : null));
                }
                else
                {
                    var shown = TerminalText.Clip(title, Math.Max(0, safeCols - 4));
                    var fill = Math.Max(0, safeCols - TerminalText.Width("╭─ " + shown + " ") - 1);
                    var topSpans = StyledSpanList.From([
                        new("╭─ ", Ink.ToolBorder),
                        new(shown, _roleInk),
                        new(" " + new string('─', fill) + "╮", Ink.ToolBorder)
                    ]);
                    _rows.Add(new(TerminalText.Clip(topSpans.Text, safeCols), _roleInk, Spans: topSpans));
                }
                foreach (var row in rows)
                {
                    var inner = Math.Max(1, safeCols - 4);
                    var ink = row.Ink == Ink.Plain ? _roleInk : row.Ink;
                    _rows.Add(row with
                    {
                        Text = "│ " + Pad(row.Text, inner) + " │",
                        Ink = ink,
                        ImageIndent = row.ImageIndent + 2,
                        Spans = FrameSpans(row, "│ ", " │", inner, Ink.ToolBorder, ink)
                    });
                }
                var bottomText = CardBottom(safeCols);
                _rows.Add(new(bottomText, _roleInk,
                    Spans: bottomText.Length > 0 ? StyledSpanList.From([new(bottomText, Ink.ToolBorder)]) : null));
                return;
            }
            if (band)
            {
                var hasPrefix = _kind == "user" || _showAssistantRail;
                var bandPrefix = _kind == "user" ? "▌ " : _showAssistantRail ? "│ " : "";
                var railInk = _kind == "user" ? Ink.BorderActive : Ink.ToolBorder;
                if (_kind != "user")
                {
                    if (_showRoleHeader)
                    {
                        var bandLabel = _live ? "◆ FUMO · 生成中" : "◆ FUMO";
                        _rows.Add(new(TerminalText.Clip(bandLabel, safeCols), _roleInk));
                    }
                }
                else if (rows.Count == 0)
                {
                    var clipped = TerminalText.Clip(bandPrefix, safeCols);
                    _rows.Add(new(clipped, _roleInk,
                        Spans: clipped.Length > 0 ? StyledSpanList.From([new(clipped, railInk)]) : null));
                    return;
                }
                foreach (var row in rows)
                {
                    var bodyInk = row.Ink == Ink.Plain ? _roleInk : row.Ink;
                    if (!hasPrefix)
                    {
                        _rows.Add(row with { Ink = bodyInk });
                        continue;
                    }
                    _rows.Add(row with
                    {
                        Text = bandPrefix + row.Text,
                        Ink = bodyInk,
                        ImageIndent = row.ImageIndent + TerminalText.Width(bandPrefix),
                        Spans = FrameSpans(row, bandPrefix, "", -1, railInk, bodyInk)
                    });
                }
                return;
            }
            if (rail)
            {
                foreach (var row in rows)
                    _rows.Add(row with
                    {
                        Text = "┆ " + row.Text,
                        Ink = Ink.Thinking,
                        ImageIndent = row.ImageIndent + 2,
                        Spans = FrameSpans(row, "┆ ", "", -1, Ink.Thinking)
                    });
                return;
            }
            var prefix = compactLabel ? (_showRoleHeader ? label : new string(' ', TerminalText.Width(label))) : "";
            var indent = new string(' ', TerminalText.Width(prefix));
            foreach (var row in rows)
            {
                _rows.Add(row with
                {
                    Text = prefix + row.Text,
                    Ink = row.Ink == Ink.Plain ? _roleInk : row.Ink,
                    ImageIndent = row.ImageIndent + TerminalText.Width(prefix),
                    Spans = FrameSpans(row, prefix, "", -1, row.Ink == Ink.Plain ? _roleInk : row.Ink)
                });
                prefix = indent;
            }
        }

        private static StyledSpanList? FrameSpans(ScreenRow row, string prefix, string suffix,
            int contentWidth, Ink frameInk, Ink? fallbackBodyInk = null)
        {
            if (row.Spans is null || !string.Equals(row.Spans.Text, row.Text, StringComparison.Ordinal))
            {
                if (fallbackBodyInk is not { } bodyInk || bodyInk == frameInk)
                    return null;
                var plain = new List<StyledSpan>(4);
                if (prefix.Length != 0) plain.Add(new(prefix, frameInk));
                if (row.Text.Length != 0) plain.Add(new(row.Text, bodyInk));
                if (contentWidth >= 0)
                {
                    var pad = Math.Max(0, contentWidth - TerminalText.Width(row.Text));
                    if (pad > 0) plain.Add(new(new string(' ', pad), frameInk));
                }
                if (suffix.Length != 0) plain.Add(new(suffix, frameInk));
                return plain.Count == 0 ? null : StyledSpanList.From(plain);
            }
            var spans = new List<StyledSpan>(row.Spans.Count + 3);
            Add(prefix, frameInk, null, null, null);
            foreach (var span in row.Spans) Add(span.Text, span.Ink, span.Link, span.FgRgb, span.BgRgb);
            if (contentWidth >= 0)
                Add(new string(' ', Math.Max(0, contentWidth - TerminalText.Width(row.Text))), frameInk, null, null, null);
            Add(suffix, frameInk, null, null, null);
            return StyledSpanList.From(spans);

            void Add(string text, Ink ink, string? link, int? fgRgb, int? bgRgb)
            {
                if (text.Length == 0) return;
                if (spans.Count != 0 && spans[^1].Ink == ink && spans[^1].Link == link &&
                    spans[^1].FgRgb == fgRgb && spans[^1].BgRgb == bgRgb)
                    spans[^1] = spans[^1] with { Text = spans[^1].Text + text };
                else spans.Add(new(text, ink, link, fgRgb, bgRgb));
            }
        }

        private void BuildTool(TuiLine line, int columns, bool collapsed, bool detailed,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage, ToolGroupContext group,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            var tool = line.Tool is { } snapshot
                ? ToolCallProjection.Project(snapshot)
                : ToolCallProjection.ProjectLegacy(line.Text);
            var safeCols = Math.Max(1, columns - 1);
            var borderInk = tool.IsError ? Ink.ToolError
                : tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending ? Ink.ToolRunning
                : Ink.ToolBorder;

            if (collapsed)
            {
                if (group.InRun && group.IsFirst && group.RunCount >= 2)
                    _rows.Add(BuildToolGroupHeaderRow(group, safeCols));
                _rows.Add(BuildToolHeadRow(tool, collapsed: true, detailed: false, safeCols, group));
                return;
            }

            _rows.Add(BuildToolHeadRow(tool, collapsed: false, detailed, safeCols, group));
            var innerWidth = Math.Max(1, safeCols - 3);
            if (detailed)
            {
                AddToolSections(tool, safeCols, borderInk, cell, resolveImage, markdownOptions, mathOptions, projectRoot);
                AddToolAttachments(line.Images, innerWidth, cell, markdownOptions, mathOptions, projectRoot);
                if (safeCols >= 8)
                    _rows.Add(BuildRailFooterRow("点击折叠", safeCols, borderInk));
            }
            else
            {
                var omitted = AddCompactToolPreview(tool, safeCols, borderInk);
                AddToolAttachments(line.Images, innerWidth, cell, markdownOptions, mathOptions, projectRoot);
                if (safeCols >= 10)
                {
                    var footerText = omitted > 0
                        ? $"还有 {omitted} 段 · 再点查看详情"
                        : "再点查看详情";
                    _rows.Add(BuildRailFooterRow(footerText, safeCols, borderInk));
                }
            }
        }

        private static ScreenRow BuildToolGroupHeaderRow(ToolGroupContext group, int columns)
        {
            var spans = new List<StyledSpan>(8);
            var remaining = Math.Max(0, columns);
            void Push(string text, Ink ink, bool clip = false)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = clip ? TerminalText.Clip(text, remaining) : text;
                var w = TerminalText.Width(shown);
                if (w == 0 || w > remaining) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }
            var dotInk = group.RunHasRunning ? Ink.ToolRunning : group.RunHasError ? Ink.ToolError : Ink.Tool;
            Push("╭ ", Ink.ToolBorder);
            Push("● ", dotInk);
            Push("工具调用 ", Ink.ToolTitle, clip: true);
            Push($"({group.RunCount})", Ink.ToolWarn, clip: true);
            if (!string.IsNullOrWhiteSpace(group.RunSummary) && remaining >= 6)
            {
                Push("  ", Ink.Plain);
                var parts = group.RunSummary.Split(" · ");
                for (var i = 0; i < parts.Length && remaining > 0; i++)
                {
                    if (i > 0) Push(" · ", Ink.ToolBorder);
                    var part = parts[i];
                    var ink = part.EndsWith("失败", StringComparison.Ordinal) ? Ink.ToolError : Ink.ToolPath;
                    Push(part, ink, clip: true);
                }
            }
            var list = StyledSpanList.From(spans);
            return new(TerminalText.Clip(list.Text, columns), Ink.ToolBorder, Spans: list);
        }

        private static ScreenRow BuildRailFooterRow(string hint, int columns, Ink borderInk)
        {
            var shown = TerminalText.Clip(hint, Math.Max(0, columns - 4));
            var spans = new List<StyledSpan>(2) { new("╰── ", borderInk) };
            if (shown.Length > 0) spans.Add(new(shown, Ink.ToolPath));
            var list = StyledSpanList.From(spans);
            return new(TerminalText.Clip(list.Text, columns), borderInk, Spans: list);
        }

        private static ScreenRow BuildToolHeadRow(ToolCardView tool, bool collapsed, bool detailed, int columns,
            ToolGroupContext group)
        {
            var inTree = collapsed && group.InRun;
            var spans = new List<StyledSpan>(14);
            var remaining = Math.Max(0, columns);

            void Push(string text, Ink ink)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = TerminalText.Clip(text, remaining);
                var w = TerminalText.Width(shown);
                if (w == 0) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }

            if (inTree)
            {
                Push(group.IsLast ? "╰ " : "├ ", Ink.ToolBorder);
            }
            else if (!collapsed)
            {
                var railInk = tool.IsError ? Ink.ToolError
                    : tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending ? Ink.ToolRunning
                    : Ink.ToolBorder;
                Push("╭── ", railInk);
            }

            var summary = BuildToolSummarySpans(tool, collapsed, detailed, remaining, group, inTree);
            spans.AddRange(summary);
            var spanList = StyledSpanList.From(spans);
            return new(TerminalText.Clip(spanList.Text, columns), tool.IsError ? Ink.Error : Ink.Tool,
                Spans: spanList);
        }

        private static List<StyledSpan> BuildToolSummarySpans(ToolCardView tool, bool collapsed, bool detailed,
            int budget, ToolGroupContext group, bool inTree)
        {
            var spans = new List<StyledSpan>(12);
            var remaining = Math.Max(0, budget);

            void Push(string text, Ink ink, bool clip = false)
            {
                if (remaining <= 0 || text.Length == 0) return;
                var shown = clip ? TerminalText.Clip(text, remaining) : text;
                var w = TerminalText.Width(shown);
                if (w == 0 || w > remaining) return;
                spans.Add(new(shown, ink));
                remaining -= w;
            }

            // Disclosure chevron on standalone or expanded cards; omitted inside grouped trees to avoid noise.
            if (!inTree)
            {
                var chevron = collapsed ? "▸ " : detailed ? "≡ " : "▾ ";
                Push(chevron, collapsed ? Ink.ToolBorder : Ink.Tool);
            }

            // Status glyph: keep a uniform 2-column status slot on both standalone and grouped collapsed
            // rows so single (`▸ ✓ 编辑`), grouped header (`╭ ● 工具调用`), grouped succeeded (`├ ✓ 编辑`),
            // and grouped running/failed (`╰ ⠴ 命令` / `╰ ✕ 命令`) all align their text strictly at column 4.
            if (tool.IsError)
            {
                Push("✕ ", Ink.ToolError);
            }
            else if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending)
            {
                Push(Spinner() + " ", Ink.ToolRunning);
            }
            else if (tool.Status == ToolCallStatus.Cancelled)
            {
                Push("○ ", Ink.ToolPath);
            }
            else
            {
                Push("✓ ", Ink.ToolSuccess);
            }

            Push(tool.Verb, tool.IsError ? Ink.ToolError : Ink.ToolTitle, clip: true);

            if (tool.Status is ToolCallStatus.Running or ToolCallStatus.Pending or ToolCallStatus.Failed or ToolCallStatus.Cancelled)
                Push(" " + tool.StatusLabel, tool.IsError ? Ink.ToolError
                    : tool.Status == ToolCallStatus.Cancelled ? Ink.ToolPath : Ink.ToolRunning);

            var compactStats = FormatCompactToolStats(tool.Stats);
            var statsWidth = compactStats.Length > 0 ? TerminalText.Width(compactStats) : 0;
            var metaWidth = statsWidth > 0 ? statsWidth + 2 : 0;

            if (tool.Target is { Length: > 0 } rawTarget && remaining >= 4)
            {
                var target = TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(rawTarget), group.ProjectPrefix);
                Push("  ", Ink.Plain);
                if (tool.Kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand)
                {
                    var argsSection = tool.Sections.FirstOrDefault(s => s.Title == "参数");
                    var modeLine = argsSection?.Lines.FirstOrDefault(l => l.Text.StartsWith("模式  ", StringComparison.Ordinal))?.Text;
                    var isLocalShell = modeLine is { Length: > 4 } && modeLine[4] == '!';
                    var prompt = isLocalShell
                        ? (modeLine![4..].StartsWith("!!", StringComparison.Ordinal) ? "!!$ " : "!$ ")
                        : "$ ";
                    var promptInk = tool.IsError || isLocalShell ? Ink.ToolWarn : Ink.Tool;
                    Push(prompt, promptInk);
                }

                var sep = target.LastIndexOfAny(['/', '\\']);
                if (sep > 0 && sep + 1 < target.Length && !target.Contains(' ') &&
                    tool.Kind is not (ToolCardKind.Command or ToolCardKind.BackgroundCommand or ToolCardKind.SubagentResult))
                {
                    var dir = target[..(sep + 1)];
                    var name = target[(sep + 1)..];
                    var nameW = TerminalText.Width(name);
                    var targetBudget = metaWidth > 0 && remaining > metaWidth + 14 ? remaining - metaWidth : remaining;
                    if (inTree)
                    {
                        Push(name, Ink.ToolTarget, clip: true);
                        var dirRoom = Math.Min(remaining, targetBudget - nameW - 2);
                        if (dirRoom >= 6)
                        {
                            Push("  ", Ink.Plain);
                            Push(TerminalText.Clip(dir.TrimEnd('/', '\\'), dirRoom, tail: true), Ink.ToolPath, clip: true);
                        }
                    }
                    else
                    {
                        var dirBudget = targetBudget - nameW;
                        if (dirBudget >= 4)
                        {
                            Push(TerminalText.Clip(dir, dirBudget, tail: true), Ink.ToolPath, clip: true);
                            Push(name, Ink.ToolTarget, clip: true);
                        }
                        else
                        {
                            Push(name, Ink.ToolTarget, clip: true);
                        }
                    }
                }
                else
                {
                    var targetBudget = metaWidth > 0 && remaining > metaWidth + 12
                        ? remaining - metaWidth
                        : remaining;
                    Push(TerminalText.Clip(target, Math.Max(8, targetBudget)), Ink.ToolTarget, clip: true);
                }
            }

            if (compactStats.Length > 0 && remaining >= statsWidth + 2)
            {
                var gap = Math.Max(2, remaining - statsWidth);
                Push(new string(' ', gap), Ink.Plain);
                var statParts = compactStats.Split(" · ");
                for (var i = 0; i < statParts.Length && remaining > 0; i++)
                {
                    if (i > 0) Push(" · ", Ink.ToolBorder);
                    var part = statParts[i];
                    Push(part, StatPartInk(part), clip: true);
                }
            }
            else if (compactStats.Length > 0 && remaining >= 4)
            {
                Push("  " + compactStats, Ink.ToolPath, clip: true);
            }

            return spans;
        }

        private static Ink StatPartInk(string part)
        {
            if (part == "退出码 0")
                return Ink.ToolSuccess;
            if (part.StartsWith("退出码 ", StringComparison.Ordinal) ||
                part.StartsWith("退出 ", StringComparison.Ordinal) ||
                part == "超时")
                return Ink.ToolError;
            if (part.StartsWith("stderr ", StringComparison.Ordinal))
                return Ink.ToolWarn;
            if (part.EndsWith('s') && !part.EndsWith("ms", StringComparison.Ordinal) &&
                double.TryParse(part[..^1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var secs) && secs >= 3.0)
                return Ink.ToolWarn;
            return Ink.ToolPath;
        }

        private static string FormatCompactToolStats(IReadOnlyList<string> stats)
        {
            if (stats.Count == 0) return "";
            var parts = new List<string>(stats.Count);
            foreach (var raw in stats)
            {
                var item = raw.Trim();
                if (item.Length == 0) continue;
                if (item.StartsWith("内容 ", StringComparison.Ordinal)) item = item[3..];
                else if (item.StartsWith("耗时 ", StringComparison.Ordinal))
                    item = item[3..].Replace(" ms", "ms", StringComparison.Ordinal).Replace(" s", "s", StringComparison.Ordinal);
                item = item.Replace(" · 文件 0", "", StringComparison.Ordinal)
                    .Replace("目录 0 · ", "", StringComparison.Ordinal);
                if (item.Length > 0) parts.Add(item);
            }
            return string.Join(" · ", parts);
        }

        private int AddCompactToolPreview(ToolCardView tool, int columns, Ink tone)
        {
            var emitted = 0;
            var shownSections = 0;
            const string rail = "│  ";
            var contentW = Math.Max(1, columns - TerminalText.Width(rail));
            foreach (var section in tool.Sections)
            {
                if (emitted >= 3) break;
                var first = section.Lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line.Text));
                if (first is null) continue;
                var firstClean = TerminalText.SingleLine(first.Text);
                if (tool.Kind is ToolCardKind.Command or ToolCardKind.BackgroundCommand &&
                    section.Title == "命令" && section.Lines.Count == 1 &&
                    !string.IsNullOrWhiteSpace(tool.Target) &&
                    string.Equals(firstClean, TerminalText.SingleLine(tool.Target), StringComparison.Ordinal))
                {
                    shownSections++;
                    continue;
                }
                shownSections++;
                var remaining = Math.Max(0, section.Lines.Count - 1);
                var title = TerminalText.SingleLine(section.Title);
                var titleInk = SectionTitleInk(title, tool.IsError);
                var bodyInk = first.Ink is Ink.Plain or Ink.Tool ? Ink.ToolTarget : first.Ink;
                var tail = remaining == 0 ? "" : $"  +{remaining} 行";
                var spans = new List<StyledSpan>
                {
                    new(rail, tone),
                    new(title + "  ", titleInk),
                    new(firstClean, bodyInk)
                };
                if (tail.Length > 0) spans.Add(new(tail, Ink.ToolPath));
                var fitted = FitSpans(spans, columns);
                _rows.Add(new(fitted?.Text ?? TerminalText.Clip(rail + title + "  " + firstClean + tail, columns), Ink.Assistant, Spans: fitted));
                emitted++;
            }
            if (emitted == 0 && !string.IsNullOrWhiteSpace(tool.StatusText))
            {
                var text = TerminalText.Clip(TerminalText.SingleLine(tool.StatusText), contentW);
                _rows.Add(new(rail + text, Ink.ToolPath, Spans: StyledSpanList.From([new(rail, tone), new(text, Ink.ToolPath)])));
                emitted++;
            }
            return Math.Max(0, tool.Sections.Count - shownSections);
        }

        private static Ink SectionTitleInk(string title, bool isError) => title switch
        {
            "STDERR" or "警告" => Ink.ToolWarn,
            "错误" or "失败" => Ink.ToolError,
            "ExitCode" => isError ? Ink.ToolError : Ink.ToolPath,
            _ => Ink.ToolTitle
        };

        private void AddToolSections(ToolCardView tool, int columns, Ink tone,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            const int maxRows = 320;
            const string rail = "│  ";
            var width = Math.Max(1, columns - TerminalText.Width(rail));
            foreach (var section in tool.Sections)
            {
                if (_rows.Count >= maxRows)
                {
                    AddToolDisplayLimit(columns, tone);
                    return;
                }
                var title = TerminalText.Clip(section.Title, Math.Max(1, columns - 4));
                var titleInk = SectionTitleInk(section.Title, tool.IsError);
                _rows.Add(new("├── " + title, titleInk,
                    Spans: StyledSpanList.From([new("├── ", tone), new(title, titleInk)])));

                foreach (var row in ToolBodyRows(section, width, cell, resolveImage, markdownOptions, mathOptions, projectRoot))
                {
                    if (_rows.Count >= maxRows)
                    {
                        AddToolDisplayLimit(columns, tone);
                        return;
                    }
                    var bodyInk = row.Ink is Ink.Plain or Ink.Tool ? Ink.ToolTarget : row.Ink;
                    _rows.Add(ToolIndented(row with { Ink = bodyInk }, rail, tone));
                }
            }
        }

        private void AddToolAttachments(IReadOnlyList<TuiImage>? images, int width, ImageCells? cell,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            if (images is not { Count: > 0 }) return;
            _rich ??= new();
            _rich.Project("", width, cell, allowMarkdown: false, allowMath: false, resolveImage: null,
                images, Ink.ToolTarget, markdownOptions, mathOptions, projectRoot);
            const string rail = "│  ";
            foreach (var row in _rich.Rows)
            {
                var ink = row.Ink == Ink.Plain ? Ink.ToolTarget : row.Ink;
                _rows.Add(ToolIndented(row with { Ink = ink }, rail, Ink.ToolBorder));
            }
        }

        private void AddToolDisplayLimit(int columns, Ink tone)
        {
            var marker = new ScreenRow("… [显示内容已截断]", Ink.ToolWarn);
            _rows.Add(ToolIndented(marker, "│  ", tone));
        }

        private bool TryBuildStructuredInfoRows(string text, int safeCols, string? projectRoot)
        {
            if (safeCols < 12 || !text.Contains('\n')) return false;
            var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            if (rawLines.Length < 2) return false;
            var first = TerminalText.Clean(rawLines[0]).Trim();
            if (first.Length == 0) return false;

            if (first.StartsWith("FUI doctor", StringComparison.Ordinal))
            {
                BuildDoctorRows(rawLines, safeCols);
                return true;
            }

            if (LooksLikeDiffBlock(first, rawLines))
            {
                BuildDiffInfoRows(first, rawLines, safeCols, projectRoot);
                return true;
            }

            if (LooksLikeFilePreview(first, rawLines, out var filePath))
            {
                BuildFilePreviewRows(first, filePath, rawLines, safeCols, projectRoot);
                return true;
            }

            if (LooksLikeKeyValueDashboard(first, rawLines))
            {
                BuildDashboardInfoRows(first, rawLines, safeCols);
                return true;
            }

            return false;
        }

        private void BuildDoctorRows(string[] rawLines, int columns)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            _rows.Add(new(TerminalText.Clip("╭── ⓘ FUI doctor", columns), Ink.ToolTitle,
                Spans: StyledSpanList.From([new("╭── ", Ink.ToolBorder), new("ⓘ ", Ink.Tool), new("FUI doctor", Ink.ToolTitle)])));

            for (var i = 1; i < rawLines.Length; i++)
            {
                var line = TerminalText.Clean(rawLines[i]).TrimEnd();
                if (line.Length == 0) continue;
                var trimmedStart = line.TrimStart();
                if (line.StartsWith("  ", StringComparison.Ordinal))
                {
                    AddWrappedRailText(trimmedStart, DoctorValueInk(trimmedStart), columns, inner);
                    continue;
                }
                var split = IndexOfDoubleSpace(line);
                if (split > 0)
                {
                    var gap = split;
                    while (gap < line.Length && line[gap] == ' ') gap++;
                    var labelCol = line[..gap];
                    var value = line[gap..];
                    var valInk = DoctorValueInk(value);
                    var labelW = TerminalText.Width(labelCol);
                    if (labelW < inner - 4)
                    {
                        var valBudget = inner - labelW;
                        var wrapped = new List<TerminalText.Slice>();
                        TerminalText.Wrap(value, valBudget, 0, wrapped);
                        var padLabel = new string(' ', labelW);
                        for (var k = 0; k < wrapped.Count; k++)
                        {
                            var prefixLabel = k == 0 ? labelCol : padLabel;
                            var rowText = TerminalText.Clip(rail + prefixLabel + wrapped[k].Text, columns);
                            _rows.Add(new(rowText, valInk, Spans: StyledSpanList.From([
                                new(rail, Ink.ToolBorder),
                                new(prefixLabel, Ink.ToolPath),
                                new(wrapped[k].Text, valInk)
                            ])));
                        }
                        continue;
                    }
                }
                AddWrappedRailText(line, DoctorValueInk(line), columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildDiffInfoRows(string first, string[] rawLines, int columns, string? projectRoot)
        {
            var inner = Math.Max(1, columns - 3);
            var shortFirst = TerminalLayout.ShortenPathsInText(first, projectRoot);
            var spans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new("≡ 差异  ", Ink.ToolTitle),
                new(TerminalText.Clip(shortFirst, Math.Max(1, columns - 10)), Ink.ToolTarget)
            };
            var head = StyledSpanList.From(spans);
            _rows.Add(new(TerminalText.Clip(head.Text, columns), Ink.ToolTitle, Spans: head));

            const int maxRows = 240;
            for (var i = 1; i < rawLines.Length; i++)
            {
                if (_rows.Count >= maxRows)
                {
                    AddWrappedRailText("… [差异显示已截断]", Ink.ToolWarn, columns, inner);
                    break;
                }
                var clean = TerminalText.Clean(rawLines[i]).TrimEnd();
                var ink = clean.StartsWith("@@ ", StringComparison.Ordinal) ? Ink.Tool
                    : clean.StartsWith("diff --git ", StringComparison.Ordinal) ||
                      clean.StartsWith("index ", StringComparison.Ordinal) ||
                      clean.StartsWith("--- ", StringComparison.Ordinal) ||
                      clean.StartsWith("+++ ", StringComparison.Ordinal) ? Ink.DiffMeta
                    : clean.StartsWith('+') ? Ink.DiffAdded
                    : clean.StartsWith('-') ? Ink.DiffRemoved
                    : clean.StartsWith("… ", StringComparison.Ordinal) ? Ink.ToolWarn
                    : Ink.ToolTarget;
                AddWrappedRailText(clean, ink, columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildFilePreviewRows(string first, string filePath, string[] rawLines, int columns, string? projectRoot)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            var shortHead = TerminalLayout.ShortenPathsInText(first, projectRoot);
            var headSpans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new("≡ 预览  ", Ink.ToolTitle),
                new(TerminalText.Clip(shortHead, Math.Max(1, columns - 10)), Ink.ToolTarget)
            };
            var head = StyledSpanList.From(headSpans);
            _rows.Add(new(TerminalText.Clip(head.Text, columns), Ink.ToolTitle, Spans: head));

            var lang = DetectSyntaxLanguage(filePath);
            const int maxRows = 240;
            for (var i = 1; i < rawLines.Length; i++)
            {
                if (_rows.Count >= maxRows)
                {
                    AddWrappedRailText("… [预览显示已截断]", Ink.ToolWarn, columns, inner);
                    break;
                }
                var clean = TerminalText.Clean(rawLines[i]);
                if (lang is not null)
                {
                    var hi = SyntaxHighlighter.Highlight(clean, lang);
                    foreach (var wrapped in StyledText.Wrap(hi, inner))
                    {
                        if (_rows.Count >= maxRows) break;
                        _rows.Add(ToolIndented(new ScreenRow(wrapped.Text, Ink.Code, Spans: wrapped.Spans), rail, Ink.ToolBorder));
                    }
                }
                else
                {
                    AddWrappedRailText(clean, Ink.ToolTarget, columns, inner);
                }
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildDashboardInfoRows(string first, string[] rawLines, int columns)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            var hasStandaloneTitle = IndexOfDoubleSpace(first) < 0 && !first.Contains('：') && !first.StartsWith("会话", StringComparison.Ordinal);
            var title = hasStandaloneTitle ? first : "会话与状态";
            _rows.Add(new(TerminalText.Clip("╭── ⓘ " + title, columns), Ink.ToolTitle,
                Spans: StyledSpanList.From([new("╭── ", Ink.ToolBorder), new("ⓘ ", Ink.Tool), new(TerminalText.Clip(title, Math.Max(1, columns - 6)), Ink.ToolTitle)])));

            var start = hasStandaloneTitle ? 1 : 0;
            for (var i = start; i < rawLines.Length; i++)
            {
                var clean = TerminalText.Clean(rawLines[i]).TrimEnd();
                if (clean.Length == 0) continue;
                var sep = IndexOfDoubleSpace(clean);
                if (sep > 0)
                {
                    var gap = sep;
                    while (gap < clean.Length && clean[gap] == ' ') gap++;
                    var key = clean[..gap];
                    var val = clean[gap..];
                    var labelW = TerminalText.Width(key);
                    if (labelW < inner - 4)
                    {
                        var valBudget = inner - labelW;
                        var wrapped = new List<TerminalText.Slice>();
                        TerminalText.Wrap(val, valBudget, 0, wrapped);
                        var padKey = new string(' ', labelW);
                        var valInk = DoctorValueInk(val);
                        for (var k = 0; k < wrapped.Count; k++)
                        {
                            var prefixKey = k == 0 ? key : padKey;
                            _rows.Add(new(TerminalText.Clip(rail + prefixKey + wrapped[k].Text, columns), valInk,
                                Spans: StyledSpanList.From([new(rail, Ink.ToolBorder), new(prefixKey, Ink.ToolPath), new(wrapped[k].Text, valInk)])));
                        }
                        continue;
                    }
                }
                AddWrappedRailText(clean, DoctorValueInk(clean), columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void AddWrappedRailText(string text, Ink ink, int columns, int inner)
        {
            const string rail = "│  ";
            if (text.Length == 0)
            {
                _rows.Add(new(rail, ink, Spans: StyledSpanList.From([new(rail, Ink.ToolBorder)])));
                return;
            }
            var pieces = new List<TerminalText.Slice>();
            TerminalText.Wrap(text, inner, 0, pieces);
            foreach (var p in pieces)
            {
                _rows.Add(new(TerminalText.Clip(rail + p.Text, columns), ink,
                    Spans: StyledSpanList.From([new(rail, Ink.ToolBorder), new(p.Text, ink)])));
            }
        }

        private static int IndexOfDoubleSpace(string line) => line.IndexOf("  ", StringComparison.Ordinal);

        private static Ink DoctorValueInk(string text)
        {
            if (text.Contains('✗') || text.Contains("失败") || text.Contains("错误") || text.Contains("不可用"))
                return Ink.ToolError;
            if (text.Contains('⚠') || text.Contains("未安装") || text.Contains("降级") || text.Contains("缺失") ||
                text.Contains("未配置") || text.Contains("过旧"))
                return Ink.ToolWarn;
            if (text.Contains('✓') || text.Contains("可用") || text.Contains("正常") || text.Contains("已连接"))
                return Ink.ToolSuccess;
            return Ink.ToolTarget;
        }

        private static bool LooksLikeDiffBlock(string first, string[] rawLines)
        {
            if (first.StartsWith("diff --git ", StringComparison.Ordinal) ||
                first.StartsWith("差异", StringComparison.Ordinal) ||
                (first.Contains(" · +", StringComparison.Ordinal) && first.Contains(" -", StringComparison.Ordinal)))
                return true;
            for (var i = 1; i < Math.Min(rawLines.Length, 16); i++)
            {
                var t = rawLines[i];
                if (t.StartsWith("@@ ", StringComparison.Ordinal) || t.StartsWith("diff --git ", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static bool LooksLikeFilePreview(string first, string[] rawLines, out string path)
        {
            path = "";
            if (rawLines.Length < 2) return false;
            if (first.StartsWith('-') || first.StartsWith('*') || first.StartsWith('#') || first.StartsWith('['))
                return false;
            var metaSep = first.IndexOf(" · ", StringComparison.Ordinal);
            var candidate = (metaSep > 0 ? first[..metaSep] : first).Trim();
            if (candidate.Length == 0 || candidate.Contains(' ')) return false;
            if (!(candidate.Contains('/') || candidate.Contains('\\') || Path.GetExtension(candidate).Length is >= 2 and <= 8))
                return false;
            path = candidate;
            return true;
        }

        private static bool LooksLikeKeyValueDashboard(string first, string[] rawLines)
        {
            if (first.StartsWith("会话  ", StringComparison.Ordinal) ||
                first.StartsWith("运行中 · ", StringComparison.Ordinal))
                return true;
            var kvCount = 0;
            for (var i = 0; i < Math.Min(rawLines.Length, 8); i++)
            {
                var line = rawLines[i].TrimEnd();
                if (IndexOfDoubleSpace(line) > 0 && !line.StartsWith("  ", StringComparison.Ordinal))
                    kvCount++;
            }
            return kvCount >= 3;
        }

        private static string? DetectSyntaxLanguage(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".cs" or ".csx" => "csharp",
                ".ts" or ".tsx" => "typescript",
                ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
                ".json" or ".jsonc" => "json",
                ".py" or ".pyi" => "python",
                ".sh" or ".bash" or ".zsh" => "bash",
                ".ps1" or ".psm1" => "powershell",
                ".rs" => "rust",
                ".go" => "go",
                ".sql" => "sql",
                ".diff" or ".patch" => "diff",
                _ => null
            };
        }

        private IReadOnlyList<ScreenRow> ToolBodyRows(ToolCardSection section, int width,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            var imageSyntax = section.Lines.Any(line => line.Language is null &&
                (MarkdownImages.MayContainImage(line.Text) || MarkdownImages.MayContainDataUri(line.Text) || RichRows.MayContainDiagramFile(line.Text)));
            if (section.Markdown || imageSyntax)
            {
                _rich ??= new();
                _rich.Project(string.Join('\n', section.Lines.Select(line => line.Text)), width, cell,
                    allowMarkdown: section.Markdown, allowMath: section.Markdown, resolveImage,
                    attached: null, Ink.Tool, markdownOptions, mathOptions, projectRoot);
                var rows = new List<ScreenRow>(_rich.Rows.Count);
                foreach (var item in _rich.Rows)
                    rows.Add(item with { Ink = item.Ink == Ink.Plain ? Ink.Tool : item.Ink });
                return rows;
            }

            var output = new List<ScreenRow>();
            foreach (var line in section.Lines)
            {
                var clean = TerminalText.Clean(line.Text);
                if (line.Language is { Length: > 0 } language)
                {
                    var spans = SyntaxHighlighter.Highlight(clean, language);
                    foreach (var wrapped in StyledText.Wrap(spans, width))
                        output.Add(new(wrapped.Text, line.Ink == Ink.Tool ? Ink.Code : line.Ink,
                            Spans: wrapped.Spans));
                    continue;
                }

                var pieces = new List<TerminalText.Slice>();
                TerminalText.Wrap(clean, width, 0, pieces);
                for (var k = 0; k < pieces.Count; k++)
                    output.Add(new ScreenRow(pieces[k].Text, line.Ink));
            }
            return output;
        }

        private static ScreenRow ToolIndented(ScreenRow row, string prefix, Ink prefixInk) =>
            row with
            {
                Text = prefix + row.Text,
                ImageIndent = row.ImageIndent + TerminalText.Width(prefix),
                Spans = row.Spans is not null
                    ? FrameSpans(row, prefix, "", -1, prefixInk)
                    : StyledSpanList.From([new(prefix, prefixInk), new(row.Text, row.Ink)])
            };

        private static string ToolTitle(ToolCardView tool, bool collapsed, bool detailed, int columns)
        {
            var available = Math.Max(1, columns - 4);
            var title = $"工具 {(collapsed ? "▸" : detailed ? "≡" : "▾")} {tool.Verb}";

            void Add(string value, bool clip = false)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                var separator = " · ";
                var remaining = available - TerminalText.Width(title) - TerminalText.Width(separator);
                if (remaining <= 0) return;
                var shown = clip ? TerminalText.Clip(value, remaining) : value;
                if (TerminalText.Width(shown) > remaining) return;
                title += separator + shown;
            }

            Add(tool.StatusLabel);
            if (!string.Equals(tool.ToolName, tool.Verb, StringComparison.Ordinal))
                Add(TerminalText.Clip(tool.ToolName, 24));
            if (tool.Target is { } target) Add(target, clip: true);
            foreach (var stat in tool.Stats) Add(stat);
            return TerminalText.Clip(title, available);
        }

        private static Ink RoleInk(string kind) => kind switch
        {
            "user" => Ink.User,
            "assistant" => Ink.Assistant,
            "thinking" => Ink.Thinking,
            "tool" => Ink.Tool,
            "approval" => Ink.Approval,
            "error" => Ink.Error,
            _ => Ink.Info
        };

        private static string RoleTitle(string kind) => kind switch
        {
            "user" => "",
            "assistant" => "FUMO",
            "approval" => "许可",
            "error" => "错误",
            _ => "信息"
        };

        private static string CompactLabel(string kind) => kind switch
        {
            "user" => "› ",
            "assistant" => "FUMO › ",
            "thinking" => "思考 › ",
            "approval" => "许可 › ",
            "error" => "错误 › ",
            _ => "· "
        };
    }

}
