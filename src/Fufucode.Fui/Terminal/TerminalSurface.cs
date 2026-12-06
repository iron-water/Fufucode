using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Fufucode.Fui;

[Flags]
internal enum TerminalKeyboardProtocols
{
    None = 0,
    Kitty = 1,
    ModifyOtherKeys = 2,
    Win32Input = 4
}

internal sealed class TerminalSurface : IDisposable
{
    private readonly TerminalLayout _layout = new();
    private readonly SixelSupport _graphics = new(Environment.GetEnvironmentVariable("FUI_GRAPHICS"));
    private readonly PasteKeys _keys;
    private readonly ConcurrentQueue<(ConsoleKeyInfo Key, long Timestamp, double PreciseMs)> _rawKeys = new();
    private readonly Action? _onInput;
    private Thread? _inputThread;
    private readonly StringBuilder _diffBuffer = new(8192);
    private static readonly int[] ScrollDeltas = [1, -1, 2, -2, 3, -3, 4, -4, 5, -5, 6, -6];
    private TuiHyperlinkPolicy _hyperlinks = TuiHyperlinkPolicy.Disabled;
    private readonly FuiTerminalDetection _terminal;
    private TuiTheme _theme;
    private ImageCells? _paintedCell;
    private readonly object _gate = new();
    private TextWriter _output = Console.Out;
    private Stream? _rawOutput;
    private byte[] _utf8Buffer = new byte[16384];
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly Encoder _utf8Encoder = Utf8NoBom.GetEncoder();
    private Encoding? _encoding;
    private WindowsModes? _modes;
    private TerminalFrame? _previous;
    private TuiTheme? _paintedTheme;
    private bool? _paintedHyperlinks;
    private bool _alt, _changedCtrlC;
    private volatile bool _disposed;
    private int _focusGained;
    private int _refreshWindowsAccent;

    internal bool ConsumeFocusGained() => Interlocked.Exchange(ref _focusGained, 0) != 0;
    private bool _oldCursorVisible = true;
    private bool _mouseWheel = true;
    private TerminalKeyboardProtocols _keyboardProtocols;
    private int _originalCodePage = Console.OutputEncoding.CodePage;
    private int? _reportedBackground;
    private string? _lastWindowTitle;
    private string? _originalConsoleTitle;

    internal const string MouseOnSequence = "\x1b[?1000h\x1b[?1002h\x1b[?1006h";
    internal const string MouseOffSequence = "\x1b[?1006l\x1b[?1002l\x1b[?1000l";

    public static bool IsSupported => MouseInput.CanEnableMouse(
        Console.IsInputRedirected, Console.IsOutputRedirected,
        OperatingSystem.IsWindows() && WindowsModes.Attached, OperatingSystem.IsWindows(),
        Environment.GetEnvironmentVariable("TERM"));

    public TerminalSurface(string theme = "auto", FuiTerminalDetection? terminal = null, Action? onInput = null,
        string borderColor = FuiBorderColors.DefaultId)
    {
        _terminal = terminal ?? FuiTerminalDetector.DetectCurrent();
        _onInput = onInput;
        _keyboardProtocols = KeyboardReportingProtocols(_terminal);
        _theme = TuiTheme.FromEnvironment(theme, requestedBorderColor: borderColor);
        _keys = new(_graphics.Reply, ColorReply, onFocusGained: () =>
        {
            Interlocked.Exchange(ref _focusGained, 1);
            Interlocked.Exchange(ref _refreshWindowsAccent, 1);
        });
        if (!IsSupported) throw new InvalidOperationException("FUI 需要交互式终端。");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _modes = new();
                _modes.Enable();
                _oldCursorVisible = Console.CursorVisible;
                try { _originalConsoleTitle = Console.Title; } catch { }
            }
            if (Console.OutputEncoding.CodePage != Encoding.UTF8.CodePage)
            {
                _originalCodePage = Console.OutputEncoding.CodePage;
                _encoding = Console.OutputEncoding;
                Console.OutputEncoding = new UTF8Encoding(false);
                _output = Console.Out;
            }
            _rawOutput = Console.OpenStandardOutput();
            if (!Console.TreatControlCAsInput)
            {
                Console.TreatControlCAsInput = true;
                _changedCtrlC = true;
            }
            AppDomain.CurrentDomain.ProcessExit += Exit;
            AppDomain.CurrentDomain.UnhandledException += Crash;
            _alt = true;
            Write(FuiTerminalTitle.PushTitleSequence + "\x1b[?25s\x1b[?2004s\x1b[?1049h\x1b[?2004h\x1b[?25l" + MouseOnSequence +
                KeyboardEnableSequence(_keyboardProtocols));
            if (_graphics.Probe) Write(SixelSupport.Query);
            else if (_theme.NeedsBackgroundProbe) Write(TuiTheme.BackgroundQuery);
            StartInputReader();
        }
        catch { Dispose(); throw; }
    }

    private void StartInputReader()
    {
        _inputThread = new Thread(ReadInputLoop)
        {
            Name = "FuiConsoleInput",
            IsBackground = true
        };
        _inputThread.Start();
    }

    private void ReadInputLoop()
    {
        while (!_disposed)
        {
            ConsoleKeyInfo key;
            try
            {
                key = Console.ReadKey(intercept: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                break;
            }
            if (_disposed) break;
            _rawKeys.Enqueue((key, Environment.TickCount64, TranscriptWheel.NowMs()));
            _onInput?.Invoke();
        }
    }

    public bool HasBufferedInput => !_rawKeys.IsEmpty || _keys.HasReadyInput;
    public int NextInputFlushDelayMs => _keys.NextFlushDelayMs(Environment.TickCount64);

    public int ViewportRows => _previous?.ViewportRows ?? 0;
    public int MaxScroll => _previous?.MaxScroll ?? 0;
    public int PickerRows => _previous?.PickerRows ?? 0;
    public bool CanApprove => _previous?.CanApprove == true;
    public int SidebarWidth => _previous?.Mouse?.SidebarWidth ?? 0;
    public int SidebarMaxScroll => _previous?.Mouse?.SidebarMaxScroll ?? 0;
    public int RightSidebarWidth => _previous?.Mouse?.RightSidebarWidth ?? 0;
    public int RightSidebarMaxScroll => _previous?.Mouse?.RightSidebarMaxScroll ?? 0;
    public TerminalFrame? LastFrame => _previous;
    public int TerminalColumns => Math.Max(1, Console.WindowWidth);

    public void WriteOsc52Copy(string text)
    {
        var seq = TranscriptSelectionHelper.Osc52CopySequence(text);
        if (seq.Length == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            TryRestore(() => Write(seq));
        }
    }
    public int ScrollToLine(int transcriptIndex) => _layout.ScrollToLine(transcriptIndex);
    public TranscriptScrollAnchor? CaptureScrollAnchor(int? preferredScreenRow = null) =>
        _layout.CaptureScrollAnchor(preferredScreenRow);
    public int ResolveScrollAnchor(TranscriptScrollAnchor anchor) => _layout.ResolveScrollAnchor(anchor);
    public bool SizeChanged => _previous is null || _paintedCell != _graphics.Cell || (Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight)) !=
        (_previous.Width, _previous.Rows.Length);
    internal FuiTerminalDetection Terminal => _terminal;

    internal static TerminalKeyboardProtocols KeyboardReportingProtocols(FuiTerminalDetection terminal)
    {
        if (terminal.Multiplexers.Count != 0) return TerminalKeyboardProtocols.None;
        var protocols = terminal.Profile.Id switch
        {
            "kitty" or "ghostty" or "wezterm" => TerminalKeyboardProtocols.Kitty,
            "windows-terminal" or "conpty" => TerminalKeyboardProtocols.Win32Input,
            "iterm2" or "vscode" or "alacritty" or "vte" or "warp" =>
                TerminalKeyboardProtocols.ModifyOtherKeys,
            _ => TerminalKeyboardProtocols.None
        };
        if (protocols != TerminalKeyboardProtocols.None) return protocols;
        // The generic detector has no xterm/foot profiles. Only infer when the captured TERM
        // evidence names a terminal whose reporting protocol is known.
        if (terminal.Profile.Evidence.Contains("TERM=xterm", StringComparison.OrdinalIgnoreCase))
            return TerminalKeyboardProtocols.ModifyOtherKeys;
        if (terminal.Profile.Evidence.Contains("TERM=foot", StringComparison.OrdinalIgnoreCase))
            return TerminalKeyboardProtocols.Kitty;
        return TerminalKeyboardProtocols.None;
    }

    internal static string KeyboardEnableSequence(TerminalKeyboardProtocols protocols) =>
        (protocols.HasFlag(TerminalKeyboardProtocols.Kitty) ? "\x1b[>1u" : "") +
        (protocols.HasFlag(TerminalKeyboardProtocols.ModifyOtherKeys) ? "\x1b[>4;2m" : "") +
        (protocols.HasFlag(TerminalKeyboardProtocols.Win32Input) ? "\x1b[?9001h" : "");

    internal static string KeyboardRestoreSequence(TerminalKeyboardProtocols protocols) =>
        (protocols.HasFlag(TerminalKeyboardProtocols.Win32Input) ? "\x1b[?9001l" : "") +
        (protocols.HasFlag(TerminalKeyboardProtocols.ModifyOtherKeys) ? "\x1b[>4;0m" : "") +
        (protocols.HasFlag(TerminalKeyboardProtocols.Kitty) ? "\x1b[<u" : "");

    public void Draw(TuiView view, int? preserveAnchorRow = null, Action<int>? applyAnchoredScroll = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var themeChanged = !string.Equals(_theme.RequestedTheme, view.Theme, StringComparison.Ordinal);
            var normalizedBorder = FuiBorderColors.NormalizeOrDefault(view.BorderColor);
            var borderChanged = !string.Equals(_theme.RequestedBorderColor, normalizedBorder, StringComparison.Ordinal);
            if (!borderChanged && normalizedBorder == FuiBorderColors.WindowsId &&
                Interlocked.Exchange(ref _refreshWindowsAccent, 0) != 0)
            {
                borderChanged = FuiBorderColors.ReadWindowsAccentRgb() != _theme.ResolvedWindowsAccent;
            }
            if (themeChanged || borderChanged)
                _theme = TuiTheme.FromEnvironment(view.Theme, _reportedBackground, normalizedBorder);
            _hyperlinks = TuiHyperlinkPolicy.FromEnabled(view.Hyperlinks);
            _mouseWheel = view.MouseWheel;
            var width = Console.WindowWidth;
            var height = Console.WindowHeight;
            if (themeChanged && _theme.NeedsBackgroundProbe) Write(TuiTheme.BackgroundQuery);
            if (_previous is { } last && (last.Width != width || last.Rows.Length != height))
            {
                if (_graphics.Probe) Write("\x1b[16t" + SixelSupport.Colors);
                else if (_theme.NeedsBackgroundProbe) Write(TuiTheme.BackgroundQuery);
            }
            var previousCell = _paintedCell;
            _graphics.ApplyMode(view.GraphicsMode);
            _paintedCell = _graphics.Cell;
            TranscriptScrollAnchor? anchor = applyAnchoredScroll is not null
                ? _layout.CaptureScrollAnchor(preserveAnchorRow)
                : null;
            var frame = _layout.Arrange(view, width, height, _paintedCell);
            if (anchor is { } captured && applyAnchoredScroll is not null)
            {
                var anchoredScroll = _layout.ResolveScrollAnchor(captured);
                if (anchoredScroll != view.Scroll)
                {
                    applyAnchoredScroll(anchoredScroll);
                    frame = _layout.Arrange(view with { Scroll = anchoredScroll }, width, height, _paintedCell);
                }
            }
            var repaint = !ReferenceEquals(_paintedTheme, _theme) || _paintedHyperlinks != _hyperlinks.Enabled ||
                previousCell != _paintedCell;
            _diffBuffer.Clear();
            var nextTitle = FuiTerminalTitle.FormatWindowTitle(view, Environment.TickCount64);
            var titleChanged = !string.Equals(_lastWindowTitle, nextTitle, StringComparison.Ordinal);
            if (titleChanged)
            {
                _lastWindowTitle = nextTitle;
                _diffBuffer.Append(FuiTerminalTitle.Osc0Sequence(nextTitle));
                if (OperatingSystem.IsWindows())
                    TryRestore(() => Console.Title = nextTitle);
            }
            DiffInto(_diffBuffer, repaint ? null : _previous, frame, _theme, _hyperlinks);
            if (_diffBuffer.Length > 0) WriteBuffer(_diffBuffer);
            _previous = frame;
            _paintedTheme = _theme;
            _paintedHyperlinks = _hyperlinks.Enabled;
        }
    }

    public ConsoleKeyInfo? PollKey()
    {
        return PollKeyCore(batchPaste: false, out _);
    }

    public ConsoleKeyInfo? PollKey(out string? pastedText) =>
        PollKeyCore(batchPaste: true, out pastedText);

    private ConsoleKeyInfo? PollKeyCore(bool batchPaste, out string? pastedText)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        pastedText = null;
        if (ReadMouse() is { } mouseKey) return mouseKey;
        if (batchPaste && _keys.TryTakePasteBlock(out var queuedPaste))
        {
            pastedText = queuedPaste;
            return null;
        }
        if (_keys.Read() is { } queued) return queued;
        // Drain from the dedicated blocking input reader thread; bound each batch so large pastes never starve model events.
        for (var i = 0; i < 2048 && _rawKeys.TryDequeue(out var raw); i++)
        {
            _keys.Feed(raw.Key, raw.Timestamp, raw.PreciseMs);
            if (ReadMouse() is { } fedMouseKey) return fedMouseKey;
            if (batchPaste && _keys.TryTakePasteBlock(out var fedPaste))
            {
                pastedText = fedPaste;
                return null;
            }
            if (_keys.Read() is { } key) return key;
        }
        _keys.FlushExpired(Environment.TickCount64);
        if (ReadMouse() is { } delayedMouseKey) return delayedMouseKey;
        if (batchPaste && _keys.TryTakePasteBlock(out var delayedPaste))
        {
            pastedText = delayedPaste;
            return null;
        }
        return _keys.Read();
    }

    internal static string Diff(TerminalFrame? old, TerminalFrame next, bool styling) =>
        Diff(old, next, styling ? TuiTheme.Resolve("dark", colorTerm: "truecolor") : TuiTheme.Unstyled,
            TuiHyperlinkPolicy.Disabled);

    internal static string Diff(TerminalFrame? old, TerminalFrame next, TuiTheme theme,
        TuiHyperlinkPolicy? hyperlinks = null)
    {
        var paint = new StringBuilder(4096);
        DiffInto(paint, old, next, theme, hyperlinks ?? TuiHyperlinkPolicy.Disabled);
        return paint.ToString();
    }

    private static void DiffInto(StringBuilder paint, TerminalFrame? old, TerminalFrame next, TuiTheme theme,
        TuiHyperlinkPolicy hyperlinks)
    {
        var reset = old is null || old.Width != next.Width || old.Rows.Length != next.Rows.Length;
        var paintedRows = false;
        void BeginSyncPaint()
        {
            if (paintedRows) return;
            paintedRows = true;
            paint.Append("\x1b[?2026h");
        }

        if (reset)
        {
            BeginSyncPaint();
            paint.Append("\x1b[2J");
        }

        // Hardware scroll-region fast path (DECSTBM): when scrolling full-width text cleanly by
        // 1..6 rows (no sidebars, no SIXEL inside the scrolling band), ask the terminal GPU to
        // shift existing rows in-place and transmit only the newly revealed edge rows.
        var scrollBandTop = -1;
        var scrollBandBottom = -1;
        var scrollShift = 0; // +k means content moved DOWN by k rows (user scrolled up); -k means UP by k rows
        if (!reset && TryDetectScrollShift(old!, next, out scrollBandTop, out scrollBandBottom, out scrollShift))
        {
            BeginSyncPaint();
            var abs = Math.Abs(scrollShift);
            paint.Append("\x1b[").Append(scrollBandTop + 1).Append(';').Append(scrollBandBottom + 1).Append('r');
            if (scrollShift > 0)
                paint.Append("\x1b[").Append(scrollBandTop + 1).Append(";1H\x1b[").Append(abs).Append('T');
            else
                paint.Append("\x1b[").Append(scrollBandBottom + 1).Append(";1H\x1b[").Append(abs).Append('S');
            paint.Append("\x1b[r");
        }

        var samePaneGeometry = !reset && old!.Panes is { } oldPanes && next.Panes is { } nextPanes &&
            oldPanes.LeftWidth == nextPanes.LeftWidth &&
            oldPanes.ChatOffsetX == nextPanes.ChatOffsetX &&
            oldPanes.ChatWidth == nextPanes.ChatWidth &&
            oldPanes.RightStartCol == nextPanes.RightStartCol &&
            oldPanes.RightWidth == nextPanes.RightWidth &&
            oldPanes.LeftFocused == nextPanes.LeftFocused &&
            oldPanes.LeftDragging == nextPanes.LeftDragging &&
            oldPanes.RightFocused == nextPanes.RightFocused &&
            oldPanes.RightDragging == nextPanes.RightDragging;

        for (var i = 0; i < next.Rows.Length; i++)
        {
            var row = next.Rows[i];
            if (scrollShift != 0 && i >= scrollBandTop && i <= scrollBandBottom)
            {
                var revealed = scrollShift > 0
                    ? i < scrollBandTop + scrollShift
                    : i > scrollBandBottom + scrollShift;
                if (!revealed) continue;
            }
            else if (!reset && row == old!.Rows[i])
            {
                continue;
            }
            if (reset && row.Text.Length == 0 && row.Images is null) continue;
            BeginSyncPaint();

            // Partial-row pane diff when sidebars are open: avoid erasing & retransmitting unchanged
            // sidebar columns and dividers on every scroll frame, slashing ConPTY VT throughput.
            if (samePaneGeometry && old!.Rows[i].Images is null && row.Images is null &&
                TryPaintSingleChangedPane(paint, i, old.Panes!, next.Panes!, theme, hyperlinks))
            {
                continue;
            }

            paint.Append("\x1b[").Append(i + 1).Append(";1H");
            // A changed row is erased as a whole. Computing a suffix from Unicode cell
            // widths is brittle when the host disagrees about ambiguous glyph widths;
            // remnants then look like duplicated text or stale prompt/status segments.
            if (!reset) paint.Append("\x1b[2K");
            PaintText(paint, row, theme, hyperlinks);
            if (row.Images is not null)
                foreach (var image in row.Images)
                    paint.Append("\x1b[").Append(i + 1).Append(';').Append(row.ImageIndent + image.Column + 1)
                        .Append('H').Append(image.Sixel);
        }
        if (next.Scrollbar is { } nextSb &&
            (reset || paintedRows || old?.Scrollbar != nextSb))
        {
            var prevSb = reset ? null : old?.Scrollbar;
            var fullRepaint = reset || prevSb is null ||
                prevSb.Column != nextSb.Column ||
                prevSb.TopRow != nextSb.TopRow ||
                prevSb.BottomRow != nextSb.BottomRow ||
                prevSb.Dragging != nextSb.Dragging ||
                scrollShift != 0;
            var col1 = nextSb.Column + 1;
            for (var r = nextSb.TopRow; r <= nextSb.BottomRow && r < next.Rows.Length; r++)
            {
                var nowThumb = r >= nextSb.ThumbStart && r <= nextSb.ThumbEnd;
                var wasThumb = prevSb is not null && r >= prevSb.ThumbStart && r <= prevSb.ThumbEnd;
                var rowRepainted = !reset && old is not null && r < old.Rows.Length && next.Rows[r] != old.Rows[r];
                if (!fullRepaint && !rowRepainted && nowThumb == wasThumb) continue;
                BeginSyncPaint();
                var glyph = nowThumb ? (nextSb.Dragging ? "█" : "┃") : "│";
                var ink = nowThumb ? (nextSb.Dragging ? Ink.Selection : Ink.BorderActive) : Ink.ToolBorder;
                var style = theme.StylingEnabled ? theme.Style(ink) : "";
                paint.Append("\x1b[").Append(r + 1).Append(';').Append(col1).Append('H')
                    .Append(style).Append(glyph);
                if (style.Length > 0) paint.Append(theme.Reset);
            }
        }
        if (!paintedRows && old is not null && old.CursorRow == next.CursorRow && old.CursorColumn == next.CursorColumn) return;
        if (next.CursorRow >= 0)
            paint.Append("\x1b[").Append(next.CursorRow + 1).Append(';').Append(next.CursorColumn + 1).Append('H');
        if (reset || old is null || (old.CursorRow < 0) != (next.CursorRow < 0))
            paint.Append(next.CursorRow >= 0 ? "\x1b[?25h" : "\x1b[?25l");
        if (paintedRows) paint.Append("\x1b[?2026l");
    }

    private static bool TryPaintSingleChangedPane(StringBuilder paint, int rowIndex,
        PaneColumnsSnapshot oldPanes, PaneColumnsSnapshot nextPanes, TuiTheme theme, TuiHyperlinkPolicy hyperlinks)
    {
        var leftChanged = nextPanes.LeftWidth > 0 && oldPanes.LeftRows is not null && nextPanes.LeftRows is not null &&
            rowIndex < oldPanes.LeftRows.Length && rowIndex < nextPanes.LeftRows.Length &&
            nextPanes.LeftRows[rowIndex] != oldPanes.LeftRows[rowIndex];
        var chatChanged = rowIndex < oldPanes.ChatRows.Length && rowIndex < nextPanes.ChatRows.Length &&
            nextPanes.ChatRows[rowIndex] != oldPanes.ChatRows[rowIndex];
        var rightChanged = nextPanes.RightWidth > 0 && oldPanes.RightRows is not null && nextPanes.RightRows is not null &&
            rowIndex < oldPanes.RightRows.Length && rowIndex < nextPanes.RightRows.Length &&
            nextPanes.RightRows[rowIndex] != oldPanes.RightRows[rowIndex];

        var changedCount = (leftChanged ? 1 : 0) + (chatChanged ? 1 : 0) + (rightChanged ? 1 : 0);
        if (changedCount != 1) return false;

        if (chatChanged)
        {
            var oldChat = oldPanes.ChatRows[rowIndex];
            var nextChat = nextPanes.ChatRows[rowIndex];
            if (nextPanes.RightWidth == 0)
            {
                // No right sidebar: jump straight to chat column and clear to end-of-line (EL 0).
                paint.Append("\x1b[").Append(rowIndex + 1).Append(';').Append(nextPanes.ChatOffsetX + 1).Append('H');
                PaintClippedPane(paint, nextChat, nextPanes.ChatWidth, padToWidth: false, eraseToLineEnd: true, theme, hyperlinks);
                return true;
            }
            if (IsSafeBoundedPaneText(oldChat.Text) && IsSafeBoundedPaneText(nextChat.Text))
            {
                // Dual sidebar / right sidebar: overwrite exact chat cell span without touching either sidebar or divider.
                paint.Append("\x1b[").Append(rowIndex + 1).Append(';').Append(nextPanes.ChatOffsetX + 1).Append('H');
                PaintClippedPane(paint, nextChat, nextPanes.ChatWidth, padToWidth: true, eraseToLineEnd: false, theme, hyperlinks);
                return true;
            }
            return false;
        }

        if (rightChanged)
        {
            var nextRight = nextPanes.RightRows![rowIndex];
            paint.Append("\x1b[").Append(rowIndex + 1).Append(';').Append(nextPanes.RightStartCol + 1).Append('H');
            PaintClippedPane(paint, nextRight, nextPanes.RightWidth, padToWidth: false, eraseToLineEnd: true, theme, hyperlinks);
            return true;
        }

        if (leftChanged)
        {
            var oldLeft = oldPanes.LeftRows![rowIndex];
            var nextLeft = nextPanes.LeftRows![rowIndex];
            if (IsSafeBoundedPaneText(oldLeft.Text) && IsSafeBoundedPaneText(nextLeft.Text))
            {
                paint.Append("\x1b[").Append(rowIndex + 1).Append(";1H");
                PaintClippedPane(paint, nextLeft, nextPanes.LeftWidth, padToWidth: true, eraseToLineEnd: false, theme, hyperlinks);
                return true;
            }
        }
        return false;
    }

    // Strict check for bounded partial-row repaints (to the left of a divider): accept only glyphs with
    // invariant terminal cell widths across ConPTY, Windows Terminal, xterm, Kitty, and WezTerm.
    private static bool IsSafeBoundedPaneText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is >= ' ' and <= '~') continue;
            if (c is >= '\u4e00' and <= '\u9fff' or >= '\uff01' and <= '\uff60' or >= '\u3001' and <= '\u3011') continue;
            if (c is >= '\u2500' and <= '\u257f' or >= '\u2580' and <= '\u2590') continue;
            if (c is '\u25b8' or '\u25be' or '\u25c6' or '\u25c7' or '\u25c8' or '\u25cb' or '\u25cf' or
                '\u25e7' or '\u25e8' or '\u2022' or '\u2026' or '\u203a' or '\u2713' or '\u2715' or '\u276f' or
                '\u00b7' or '\u00d7' or '\u2261' or '\u2211' or '\u2b22' or '\u24d8' or '\u2315' or '\u2317' or
                '\u2190' or '\u2191' or '\u2192' or '\u2193' or '\u21e5' or
                '\u2669' or '\u266a' or '\u266b' or '\u266c')
                continue;
            return false;
        }
        return true;
    }

    private static void PaintClippedPane(StringBuilder paint, ScreenRow row, int maxWidth,
        bool padToWidth, bool eraseToLineEnd, TuiTheme theme, TuiHyperlinkPolicy hyperlinks)
    {
        if (maxWidth <= 0) return;
        var used = 0;
        var activeStyle = "";
        if (row.Spans is { Count: > 0 } spans && string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            for (var i = 0; i < spans.Count && used < maxWidth; i++)
            {
                var span = spans[i];
                var part = TerminalText.Clip(span.Text, maxWidth - used);
                if (part.Length == 0) continue;
                PaintSpanCoalesced(paint, part, span.Ink, span.Link, span.FgRgb, span.BgRgb, theme, hyperlinks, ref activeStyle);
                used += TerminalText.Width(part);
            }
        }
        else if (row.Text.Length > 0)
        {
            var part = TerminalText.Clip(row.Text, maxWidth);
            if (part.Length > 0)
            {
                PaintSpanCoalesced(paint, part, row.Ink, null, null, null, theme, hyperlinks, ref activeStyle);
                used += TerminalText.Width(part);
            }
        }
        if (activeStyle.Length > 0) paint.Append(theme.Reset);
        if (padToWidth && used < maxWidth) paint.Append(' ', maxWidth - used);
        else if (eraseToLineEnd) paint.Append("\x1b[K");
    }

    private static void PaintText(StringBuilder paint, ScreenRow row, TuiTheme theme, TuiHyperlinkPolicy hyperlinks)
    {
        var activeStyle = "";
        if (row.Spans is not { Count: > 0 } spans ||
            !string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            PaintSpanCoalesced(paint, row.Text, row.Ink, null, null, null, theme, hyperlinks, ref activeStyle);
        }
        else
        {
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                PaintSpanCoalesced(paint, span.Text, span.Ink, span.Link, span.FgRgb, span.BgRgb, theme, hyperlinks, ref activeStyle);
            }
        }
        if (activeStyle.Length > 0) paint.Append(theme.Reset);
    }

    private static void PaintSpanCoalesced(StringBuilder paint, string text, Ink ink, string? link,
        int? fgRgb, int? bgRgb, TuiTheme theme, TuiHyperlinkPolicy hyperlinks, ref string activeStyle)
    {
        var nextStyle = theme.StylingEnabled && (ink != Ink.Plain || fgRgb is not null || bgRgb is not null)
            ? theme.Style(ink, fgRgb, bgRgb)
            : "";
        if (!string.Equals(nextStyle, activeStyle, StringComparison.Ordinal))
        {
            // Pure foreground SGR ("\x1b[38;5;Nm" or "\x1b[38;2;R;G;Bm") cleanly overrides another
            // pure foreground without needing Reset. Any bold/dim/italic/underline/background style
            // requires Reset before transitioning so attributes and backgrounds never bleed.
            var pureForegroundTransition = nextStyle.Length > 0 && IsPureForegroundSgr(activeStyle);
            if (activeStyle.Length > 0 && !pureForegroundTransition)
                paint.Append(theme.Reset);
            if (nextStyle.Length > 0)
                paint.Append(nextStyle);
            activeStyle = nextStyle;
        }
        paint.Append(hyperlinks.Wrap(text, link));
    }

    private static bool IsPureForegroundSgr(string sgr)
    {
        if (!sgr.StartsWith("\x1b[38;", StringComparison.Ordinal) || !sgr.EndsWith('m')) return false;
        var body = sgr.AsSpan(5, sgr.Length - 6);
        var semicolons = 0;
        for (var i = 0; i < body.Length; i++)
            if (body[i] == ';') semicolons++;
        return (body.StartsWith("2;", StringComparison.Ordinal) && semicolons == 3) ||
               (body.StartsWith("5;", StringComparison.Ordinal) && semicolons == 1);
    }

    private static bool TryDetectScrollShift(TerminalFrame old, TerminalFrame next,
        out int top, out int bottom, out int shift)
    {
        top = -1;
        bottom = -1;
        shift = 0;
        if (old.Mouse is not { } om || next.Mouse is not { } nm) return false;
        if (om.SidebarWidth > 0 || om.RightSidebarWidth > 0 || nm.SidebarWidth > 0 || nm.RightSidebarWidth > 0)
            return false;
        if (om.TranscriptTopRow < 0 || om.TranscriptTopRow != nm.TranscriptTopRow ||
            om.TranscriptBottomRow != nm.TranscriptBottomRow)
            return false;
        var bandTop = nm.TranscriptTopRow;
        var bandBottom = nm.TranscriptBottomRow;
        if (bandBottom >= next.Rows.Length || bandBottom >= old.Rows.Length) return false;

        // Find the largest contiguous SIXEL-free sub-band so text outside an inline image still uses DECSTBM.
        var bestTop = -1;
        var bestBottom = -2;
        var curTop = -1;
        for (var r = bandTop; r <= bandBottom; r++)
        {
            var hasImage = old.Rows[r].Images is not null || next.Rows[r].Images is not null;
            if (!hasImage)
            {
                if (curTop < 0) curTop = r;
                if (r - curTop > bestBottom - bestTop)
                {
                    bestTop = curTop;
                    bestBottom = r;
                }
            }
            else
            {
                curTop = -1;
            }
        }
        var t = bestTop;
        var b = bestBottom;
        var bandHeight = b - t + 1;
        if (t < 0 || bandHeight < 6) return false;
        foreach (var delta in ScrollDeltas)
        {
            var abs = Math.Abs(delta);
            if (bandHeight <= abs + 2) continue;
            var allMatch = true;
            var hasNonEmpty = false;
            var from = delta > 0 ? t + delta : t;
            var to = delta > 0 ? b : b + delta;
            for (var r = from; r <= to; r++)
            {
                if (next.Rows[r] != old.Rows[r - delta])
                {
                    allMatch = false;
                    break;
                }
                if (next.Rows[r].Text.Length > 0) hasNonEmpty = true;
            }
            if (allMatch && hasNonEmpty)
            {
                // Verify frame actually changed (not uniform blank rows).
                var anyDiff = false;
                for (var r = t; r <= b; r++)
                {
                    if (next.Rows[r] != old.Rows[r]) { anyDiff = true; break; }
                }
                if (!anyDiff) return false;
                top = t;
                bottom = b;
                shift = delta;
                return true;
            }
        }
        return false;
    }

    private ConsoleKeyInfo? ReadMouse()
    {
        if (!_keys.TryReadMouse(out var mouse)) return null;
        if (mouse.Wheel != MouseWheel.None)
        {
            if (!_mouseWheel) return null;
            MouseInput.Stage(mouse, MouseInput.HitTest(_previous?.Mouse, mouse));
            return MouseInput.RoutedKeyInfo;
        }
        if (mouse.IsLeftDrag || mouse.IsLeftRelease || mouse.IsRightClick)
        {
            MouseInput.Stage(mouse, MouseHit.None);
            return MouseInput.RoutedKeyInfo;
        }
        if (!mouse.LeftClick || mouse.Release || mouse.Motion) return null;
        var hit = MouseInput.HitTest(_previous?.Mouse, mouse);
        if (hit.Kind == MouseHitKind.None) return null;
        MouseInput.Stage(mouse, hit);
        return MouseInput.RoutedKeyInfo;
    }

    internal static string RestoreSequence(bool cursorVisible, TuiTheme theme) =>
        RestoreSequence(cursorVisible, theme, TerminalKeyboardProtocols.None);

    internal static string RestoreSequence(bool cursorVisible, TuiTheme theme,
        TerminalKeyboardProtocols keyboardProtocols) =>
        "\x1b]8;;\x1b\\" + "\x1b[?2026l" + theme.Reset + KeyboardRestoreSequence(keyboardProtocols) +
        "\x1b[?2004l" + MouseOffSequence + "\x1b[?1049l" +
        (cursorVisible ? "\x1b[?25h" : "\x1b[?25l") + "\x1b[?25r\x1b[?2004r";

    internal static string RestoreSequence(bool cursorVisible) => RestoreSequence(cursorVisible, TuiTheme.Unstyled);

    private void ColorReply(string payload)
    {
        _graphics.ColorReply(payload);
        if (TuiTheme.TryParseBackgroundReply(payload, out var rgb))
        {
            _reportedBackground = rgb;
            _theme = _theme.WithReportedBackground(rgb);
        }
    }

    internal void Notify(FuiSettings settings, string title, string body)
    {
        try
        {
            var plan = FuiNotificationFormatter.Build(title, body, settings, _terminal,
                FuiTerminalDetector.EnvironmentDictionary());
            if (plan.Enabled && plan.Sequence.Length != 0) Write(plan.Sequence);
        }
        catch (Exception)
        {
            // Background notification is best-effort and must not interrupt the turn or rendering loop.
        }
    }

    internal FuiTerminalRuntimeState DiagnosticsState(string dataRoot) => new(
        Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight),
        _originalCodePage, Console.OutputEncoding.CodePage, Console.OutputEncoding.WebName,
        true, MouseInput.CanEnableMouse(Console.IsInputRedirected, Console.IsOutputRedirected,
            OperatingSystem.IsWindows() && WindowsModes.Attached, OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable("TERM")),
        _graphics.State, _theme, dataRoot);

    private void Write(string value)
    {
        if (value.Length == 0) return;
        if (_rawOutput is { } raw)
        {
            var maxBytes = Utf8NoBom.GetMaxByteCount(value.Length);
            EnsureUtf8Capacity(maxBytes);
            var written = Utf8NoBom.GetBytes(value.AsSpan(), _utf8Buffer);
            raw.Write(_utf8Buffer, 0, written);
            return;
        }
        _output.Write(value);
        _output.Flush();
    }

    private void WriteBuffer(StringBuilder buffer)
    {
        if (buffer.Length == 0) return;
        if (_rawOutput is { } raw)
        {
            // Encode the entire synchronized frame into one contiguous UTF-8 byte buffer so
            // ConPTY receives \x1b[?2026h ... \x1b[?2026l in a single WriteFile syscall
            // instead of .NET Console.Out's 256-byte StreamWriter fragments.
            var maxBytes = Utf8NoBom.GetMaxByteCount(buffer.Length) + 4;
            EnsureUtf8Capacity(maxBytes);
            _utf8Encoder.Reset();
            var offset = 0;
            foreach (var chunk in buffer.GetChunks())
                offset += _utf8Encoder.GetBytes(chunk.Span, _utf8Buffer.AsSpan(offset), flush: false);
            offset += _utf8Encoder.GetBytes(ReadOnlySpan<char>.Empty, _utf8Buffer.AsSpan(offset), flush: true);
            raw.Write(_utf8Buffer, 0, offset);
            return;
        }
        foreach (var chunk in buffer.GetChunks()) _output.Write(chunk.Span);
        _output.Flush();
    }

    private void EnsureUtf8Capacity(int required)
    {
        if (_utf8Buffer.Length >= required) return;
        var next = _utf8Buffer.Length;
        while (next < required) next *= 2;
        _utf8Buffer = new byte[next];
    }
    private void Exit(object? sender, EventArgs args) => Dispose();
    private void Crash(object? sender, UnhandledExceptionEventArgs args) => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            AppDomain.CurrentDomain.ProcessExit -= Exit;
            AppDomain.CurrentDomain.UnhandledException -= Crash;
            // Each restoration is independent: a disconnected stdout must not leave input modes changed.
            if (_alt)
            {
                var restore = RestoreSequence(_oldCursorVisible, _theme, _keyboardProtocols);
                if (_lastWindowTitle is not null) restore += FuiTerminalTitle.PopTitleSequence;
                TryRestore(() => Write(restore));
            }
            if (OperatingSystem.IsWindows() && _originalConsoleTitle is not null && _lastWindowTitle is not null)
                TryRestore(() => Console.Title = _originalConsoleTitle);
            if (_changedCtrlC) TryRestore(() => Console.TreatControlCAsInput = false);
            if (_encoding is not null) TryRestore(() => Console.OutputEncoding = _encoding);
            if (_rawOutput is { } raw)
            {
                _rawOutput = null;
                TryRestore(raw.Dispose);
            }
            _modes?.Restore();
        }
    }

    private static void TryRestore(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException) { }
    }

    private sealed class WindowsModes
    {
        private readonly nint _input = GetStdHandle(-10), _output = GetStdHandle(-11);
        private uint _oldInput, _oldOutput;
        private bool _saved;

        internal static bool Attached => GetConsoleMode(GetStdHandle(-10), out _) && GetConsoleMode(GetStdHandle(-11), out _);

        internal void Enable()
        {
            if (!GetConsoleMode(_input, out _oldInput) || !GetConsoleMode(_output, out _oldOutput)) throw new Win32Exception();
            _saved = true;
            const uint processedOutput = 1, vtOutput = 4, lineInput = 2, echoInput = 4, quickEdit = 64, extendedFlags = 128, vtInput = 512;
            if (!SetConsoleMode(_output, _oldOutput | processedOutput | vtOutput) ||
                !SetConsoleMode(_input, (_oldInput | extendedFlags | vtInput) & ~(lineInput | echoInput | quickEdit))) throw new Win32Exception();
        }

        internal void Restore()
        {
            if (!_saved) return;
            SetConsoleMode(_input, _oldInput);
            SetConsoleMode(_output, _oldOutput);
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GetStdHandle(int handle);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(nint handle, out uint mode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleMode(nint handle, uint mode);
    }
}
