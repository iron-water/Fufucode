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
    private readonly StringBuilder _diffBuffer = new(8192);
    private static readonly int[] ScrollDeltas = [1, -1, 2, -2, 3, -3];
    private TuiHyperlinkPolicy _hyperlinks = TuiHyperlinkPolicy.Disabled;
    private readonly FuiTerminalDetection _terminal;
    private TuiTheme _theme;
    private ImageCells? _paintedCell;
    private readonly object _gate = new();
    private TextWriter _output = Console.Out;
    private Encoding? _encoding;
    private WindowsModes? _modes;
    private TerminalFrame? _previous;
    private TuiTheme? _paintedTheme;
    private bool? _paintedHyperlinks;
    private bool _alt, _changedCtrlC, _disposed;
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

    public TerminalSurface(string theme = "auto", FuiTerminalDetection? terminal = null)
    {
        _terminal = terminal ?? FuiTerminalDetector.DetectCurrent();
        _keyboardProtocols = KeyboardReportingProtocols(_terminal);
        _theme = TuiTheme.FromEnvironment(theme);
        _keys = new(_graphics.Reply, ColorReply);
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
        }
        catch { Dispose(); throw; }
    }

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
            if (themeChanged)
                _theme = TuiTheme.FromEnvironment(view.Theme, _reportedBackground);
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
            var repaint = !ReferenceEquals(_paintedTheme, _theme) || _paintedHyperlinks != _hyperlinks.Enabled;
            _diffBuffer.Clear();
            var nextTitle = FuiTerminalTitle.FormatWindowTitle(view);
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
        // No blocking ReadKey on idle. Bound a marker-only or large paste read so the controller can drain model events.
        for (var i = 0; i < 512 && Console.KeyAvailable; i++)
        {
            _keys.Feed(Console.ReadKey(intercept: true), Environment.TickCount64);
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
        // 1..3 rows (no sidebars, no SIXEL inside the scrolling band), ask the terminal GPU to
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
        if (!paintedRows && old is not null && old.CursorRow == next.CursorRow && old.CursorColumn == next.CursorColumn) return;
        if (next.CursorRow >= 0)
            paint.Append("\x1b[").Append(next.CursorRow + 1).Append(';').Append(next.CursorColumn + 1).Append('H');
        if (reset || old is null || (old.CursorRow < 0) != (next.CursorRow < 0))
            paint.Append(next.CursorRow >= 0 ? "\x1b[?25h" : "\x1b[?25l");
        if (paintedRows) paint.Append("\x1b[?2026l");
    }

    private static void PaintText(StringBuilder paint, ScreenRow row, TuiTheme theme, TuiHyperlinkPolicy hyperlinks)
    {
        if (row.Spans is not { Count: > 0 } spans ||
            !string.Equals(spans.Text, row.Text, StringComparison.Ordinal))
        {
            PaintSpan(paint, row.Text, row.Ink, null, theme, hyperlinks);
            return;
        }
        foreach (var span in spans) PaintSpan(paint, span.Text, span.Ink, span.Link, theme, hyperlinks);
    }

    private static void PaintSpan(StringBuilder paint, string text, Ink ink, string? link, TuiTheme theme,
        TuiHyperlinkPolicy hyperlinks)
    {
        var style = theme.StylingEnabled && ink != Ink.Plain ? theme.Style(ink) : "";
        if (style.Length > 0) paint.Append(style);
        paint.Append(hyperlinks.Wrap(text, link));
        if (style.Length > 0) paint.Append(theme.Reset);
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
        var t = nm.TranscriptTopRow;
        var b = nm.TranscriptBottomRow;
        var bandHeight = b - t + 1;
        if (bandHeight < 6 || b >= next.Rows.Length || b >= old.Rows.Length) return false;
        for (var r = t; r <= b; r++)
        {
            if (old.Rows[r].Images is not null || next.Rows[r].Images is not null) return false;
        }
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
        if (mouse.IsLeftDrag || mouse.IsLeftRelease)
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

    private void Write(string value) { _output.Write(value); _output.Flush(); }
    private void WriteBuffer(StringBuilder buffer)
    {
        foreach (var chunk in buffer.GetChunks()) _output.Write(chunk.Span);
        _output.Flush();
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
