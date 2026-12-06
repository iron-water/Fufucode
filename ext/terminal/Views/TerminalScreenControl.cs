using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.Extensions.Terminal.Features.TerminalExperience;
using Fufucode.Extensions.Terminal.Infrastructure;
using Fufucode.Extensions.Terminal.ViewModels;

namespace Fufucode.Extensions.Terminal.Views;

/// <summary>Native fixed-cell terminal surface. It renders the PTY's interpreted screen and bounded scrollback.</summary>
public sealed class TerminalScreenControl : Control
{
    internal Func<string, KeyEventArgs, bool>? ShortcutMatches { get; set; }
    public const double OriginX = 10;
    public const double OriginY = 0;
    internal event Action? CellMetricsChanged;

    /// <summary>Font size restored by Ctrl+0; falls back to the tab settings or 13 when unset.</summary>
    public double? DefaultFontSizeDip { get; set; }

    /// <summary>Glyph size in DIP; the fixed cell advances scale with it (monospace metrics).</summary>
    public double FontSizeDip
    {
        get => _fontSizeDip;
        set
        {
            var next = Math.Clamp(double.IsFinite(value) ? value : 13, 9, 28);
            if (Math.Abs(next - _fontSizeDip) < 0.01) return;
            _fontSizeDip = next;
            _textCache.Clear();
            RecomputeCellMetrics();
            InvalidateMeasure(); InvalidateVisual();
        }
    }
    private double _fontSizeDip = 13;
    private double _cellWidth = 7.8, _cellHeight = 18;
    /// <summary>Measured fixed-cell advance for the current font and size.</summary>
    public double CellWidth => _cellWidth;
    public double CellHeight => _cellHeight;

    /// <summary>Measure a monospace glyph so the grid follows the real font metrics instead of a fixed ratio.</summary>
    private void RecomputeCellMetrics()
    {
        try
        {
            var probe = new FormattedText("M", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily, FontStyle.Normal, FontWeight.Normal), _fontSizeDip, Brushes.White);
            _cellWidth = Math.Max(4, Math.Round(probe.WidthIncludingTrailingWhitespace, 2));
            // Include line spacing so rows never overlap descenders across fonts.
            _cellHeight = Math.Max(10, Math.Round(Math.Max(probe.Height, _fontSizeDip * 1.32), 2));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            _cellWidth = Math.Round(_fontSizeDip * 0.6, 2);
            _cellHeight = Math.Round(_fontSizeDip * 1.385, 2);
        }
        CellMetricsChanged?.Invoke();
    }

    internal (int Columns, int Rows)? GridForViewport(Size viewport)
    {
        var width = viewport.Width - 2 * OriginX;
        var height = viewport.Height - OriginY;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 10 * CellWidth || height < 3 * CellHeight) return null;
        return ((int)Math.Min(400, Math.Floor(width / CellWidth)), (int)Math.Min(160, Math.Floor(height / CellHeight)));
    }

    /// <summary>Cursor blink; the style comes from the shell's DECSCUSR, this only stops the animation.</summary>
    public bool BlinkCursor
    {
        get => _blinkCursor;
        set { _blinkCursor = value; UpdateCursorTimer(); }
    }
    /// <summary>Whether Ctrl+Click opens OSC 8 hyperlinks.</summary>
    public bool OpenLinks { get; set; } = true;

    private bool _blinkCursor = true, _cursorPhase = true, _attached;
    private readonly DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(530) };
    private TerminalColorScheme _scheme = TerminalColorScheme.Dark;
    public TerminalColorScheme ColorScheme => _scheme;

    private IBrush SelectionBrush => SelectionFill ?? Translucent(_scheme.Selection, 0x48);
    private IBrush SearchBrush => Translucent(_scheme.Search, 0x58);
    private static IBrush Translucent(int rgb, byte alpha) =>
        new SolidColorBrush(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    public void ApplyColorScheme(TerminalColorScheme scheme)
    {
        _scheme = scheme;
        SurfaceBrush = Brush(scheme.Background);
        TextBrush = Brush(scheme.Foreground);
        SelectionFill = Translucent(scheme.Selection, 0x48);
        _textCache.Clear();
        InvalidateVisual();
    }

    public event EventHandler? InputSent;
    internal bool CursorTimerRunning => _cursorTimer.IsEnabled;
    internal int CachedTextCount => _textCache.Count;

    private void UpdateCursorTimer()
    {
        var shouldBlink = _attached && IsEffectivelyVisible && IsFocused && BlinkCursor &&
            Session?.IsRunning == true && _snapshot is { CursorVisible: true, CursorStyle: 0 or 1 or 3 or 5 };
        if (shouldBlink) _cursorTimer.Start();
        else { _cursorTimer.Stop(); _cursorPhase = true; }
        InvalidateVisual();
    }

    private void AfterInput()
    {
        Session?.OutputSelection.Clear();
        _cursorPhase = true;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InputSent?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public static readonly StyledProperty<FontFamily> FontFamilyProperty = AvaloniaProperty.Register<TerminalScreenControl, FontFamily>(
        nameof(FontFamily), new FontFamily("Consolas, Cascadia Mono, Microsoft YaHei UI"));
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    private DateTime _bellFlashUntil;

    /// <summary>Visual bell: a brief surface flash, used when the shell sends BEL and the setting is “visual”.</summary>
    public void FlashBell()
    {
        _bellFlashUntil = DateTime.UtcNow.AddMilliseconds(140);
        InvalidateVisual();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
        timer.Tick += (_, _) => { timer.Stop(); InvalidateVisual(); };
        timer.Start();
    }

    public static readonly StyledProperty<TerminalTabViewModel?> SessionProperty = AvaloniaProperty.Register<TerminalScreenControl, TerminalTabViewModel?>(nameof(Session));
    public static readonly StyledProperty<IBrush?> SurfaceBrushProperty = AvaloniaProperty.Register<TerminalScreenControl, IBrush?>(nameof(SurfaceBrush));
    public static readonly StyledProperty<IBrush?> TextBrushProperty = AvaloniaProperty.Register<TerminalScreenControl, IBrush?>(nameof(TextBrush));
    public static readonly StyledProperty<IBrush?> SelectionFillProperty = AvaloniaProperty.Register<TerminalScreenControl, IBrush?>(nameof(SelectionFill));
    public IBrush? SurfaceBrush { get => GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public IBrush? TextBrush { get => GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public IBrush? SelectionFill { get => GetValue(SelectionFillProperty); set => SetValue(SelectionFillProperty, value); }
    private readonly Dictionary<int, SolidColorBrush> _brushes = new();
    private TerminalSnapshot? _snapshot;
    private TerminalTabViewModel? _subscribed;

    public TerminalTabViewModel? Session { get => GetValue(SessionProperty); set => SetValue(SessionProperty, value); }

    /// <summary>Raised after a pointer selection gesture or a cleared selection.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised when Ctrl+F asks for the output find bar.</summary>
    public event EventHandler? FindRequested;

    /// <summary>Raised on Escape while the find bar is active.</summary>
    public event EventHandler? FindDismissRequested;

    /// <summary>Raised after clipboard text was merged into the current tab's command draft.</summary>
    public event EventHandler? PasteCompleted;

    /// <summary>Raised on Ctrl+Click over an OSC 8 hyperlink with its URI.</summary>
    public event EventHandler<string>? LinkActivated;

    /// <summary>Set by the dock so Escape only stops reaching the shell while the find bar is open.</summary>
    public bool FindActive { get; set; }

    /// <summary>Test seam: replaces the real clipboard writer.</summary>
    internal Func<string, Task>? ClipboardWriterForTesting { get; set; }

    /// <summary>Test seam: replaces the real clipboard reader.</summary>
    internal Func<Task<string?>>? ClipboardReaderForTesting { get; set; }

    /// <summary>Snapshot currently rendered; also the anchor identity for selection and search.</summary>
    public TerminalSnapshot? CurrentSnapshot => _snapshot;

    /// <summary>True when the current tab holds copyable selected output.</summary>
    public bool HasSelection => Session?.OutputSelection.HasText == true;

    static TerminalScreenControl()
    {
        AffectsRender<TerminalScreenControl>(SurfaceBrushProperty, TextBrushProperty, SelectionFillProperty);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TerminalAutomationPeer(this);

    private sealed class TerminalAutomationPeer(TerminalScreenControl owner) : ControlAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => "Terminal";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetNameCore() =>
            owner.Session?.OutputSelection.Text is { Length: > 0 } selected ? selected : "终端输出";
        protected override string GetHelpTextCore() =>
            "终端输出面：拖拽选择文本，Ctrl+Shift+C 复制，Ctrl+F 查找。";
    }

    public TerminalScreenControl()
    {
        Focusable = true; ClipToBounds = true;
        this.Bind(FontFamilyProperty, new DynamicResourceExtension("AppMonoFont"));
        ApplyColorScheme(TerminalColorScheme.Dark);
        RecomputeCellMetrics();
        _cursorTimer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible || !IsFocused) { UpdateCursorTimer(); return; }
            _cursorPhase = !_cursorPhase;
            InvalidateVisual();
        };
        GotFocus += (_, _) => UpdateCursorTimer();
        LostFocus += (_, _) => UpdateCursorTimer();
        TextInput += (_, e) =>
        {
            if (Session?.IsRunning != true || string.IsNullOrEmpty(e.Text)) return;
            Session.SendRaw(e.Text);
            AfterInput();
            e.Handled = true;
        };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerWheelChanged += OnPointerWheelChanged;
        PointerCaptureLost += (_, _) =>
        {
            _applicationMousePressed = false;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        };
        KeyDown += OnTerminalKeyDown;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontFamilyProperty)
        {
            _textCache.Clear();
            RecomputeCellMetrics(); InvalidateMeasure(); InvalidateVisual();
        }
        if (change.Property == IsVisibleProperty) UpdateCursorTimer();
        if (change.Property != SessionProperty) return;
        UnsubscribeSession();
        _subscribed = Session;
        SubscribeSession();
        _cursorPhase = true;
        OnBufferChanged();
    }

    private void SubscribeSession()
    {
        if (_subscribed is null) return;
        _subscribed.Buffer.Changed -= OnBufferChanged;
        _subscribed.Buffer.Changed += OnBufferChanged;
        _subscribed.PropertyChanged -= OnSessionChanged;
        _subscribed.PropertyChanged += OnSessionChanged;
    }

    private void UnsubscribeSession()
    {
        if (_subscribed is null) return;
        _subscribed.Buffer.Changed -= OnBufferChanged;
        _subscribed.PropertyChanged -= OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalTabViewModel.IsRunning) or nameof(TerminalTabViewModel.SessionGeneration))
            UpdateCursorTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _cursorTimer.Stop();
        UnsubscribeSession();
        base.OnDetachedFromVisualTree(e);
    }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        SubscribeSession();
        OnBufferChanged();
    }
    private void OnBufferChanged()
    {
        _snapshot = Session?.Snapshot;
        UpdateCursorTimer();
        InvalidateMeasure(); InvalidateVisual();
    }
    protected override Size MeasureOverride(Size availableSize) => new(double.IsFinite(availableSize.Width) ? availableSize.Width : (Session?.Buffer.Columns ?? 100) * CellWidth + 2 * OriginX, OriginY + (_snapshot?.Lines.Length ?? 3) * CellHeight);
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(SurfaceBrush ?? Brush(_scheme.Background), new Rect(Bounds.Size));
        if (_bellFlashUntil > DateTime.UtcNow)
            context.FillRectangle(Translucent(_scheme.Foreground, 0x1C), new Rect(Bounds.Size));
        if (_snapshot is null) return;
        var scroller = this.FindAncestorOfType<ScrollViewer>();
        var firstRow = scroller is null ? 0 : Math.Max(0, (int)((scroller.Offset.Y - OriginY) / CellHeight));
        var lastRow = scroller is null || scroller.Viewport.Height <= 0 ? _snapshot.Lines.Length : Math.Min(_snapshot.Lines.Length, firstRow + (int)Math.Ceiling(scroller.Viewport.Height / CellHeight) + 2);
        var selection = Session?.OutputSelection;
        var activeSelection = selection is { } candidate && candidate.IsOnSnapshot(_snapshot) && candidate.HasRange ? candidate : null;
        // Resolve the grapheme-expanded range once per frame; every row highlight reuses it.
        var resolvedSelection = activeSelection?.ResolvedRange;
        var search = Session?.Search;
        var searchMatch = search is not null && search.IsCurrent(_snapshot) ? search.Current : null;
        var hoveredLink = Session?.HoveredLink;
        for (var row = firstRow; row < lastRow; row++)
        {
            var line = _snapshot.Lines[row];
            for (var col = 0; col < line.Length; col++)
            {
                var cell = line[col];
                var background = ResolveBackground(cell);
                if (cell.Reverse || cell.Background.Kind != TerminalColorKind.Default)
                    context.FillRectangle(Brush(background), new Rect(OriginX + col * CellWidth, OriginY + row * CellHeight, CellWidth, CellHeight));
            }
            if (searchMatch is { } hit && hit.Row == row)
                context.FillRectangle(SearchBrush, CellRect(row, hit.StartColumn, hit.EndColumn));
            if (resolvedSelection is { } range && TryRowSegment(range, row, line.Length, out var from, out var to))
                context.FillRectangle(SelectionFill ?? SelectionBrush, CellRect(row, from, to));
            // Coalesce neighbouring cells with the same style into one text run. This keeps the
            // per-frame DrawText count proportional to colour changes instead of cell count.
            for (var col = 0; col < line.Length;)
            {
                var cell = line[col];
                if (string.IsNullOrEmpty(cell.Text) || cell.Text == " " || cell.Conceal) { col++; continue; }
                var origin = new Point(OriginX + col * CellWidth, OriginY + row * CellHeight);
                if (hoveredLink is not null && cell.Link == hoveredLink)
                {
                    // Hovered hyperlink: dim cell background + underline makes the target obvious without a cursor change.
                    context.FillRectangle(SelectionFill is { } fill ? fill : SelectionBrush,
                        new Rect(origin.X, origin.Y, Math.Max(CellWidth, cell.Text.Length * CellWidth), CellHeight));
                }
                if (IsWideGlyph(cell.Text))
                {
                    DrawRun(context, cell.Text, cell, origin, CellWidth);
                    col += 2; // wide glyph + its continuation cell
                    continue;
                }
                var start = col;
                var style = StyleKeyFor(cell);
                var builder = new StringBuilder(cell.Text);
                col++;
                while (col < line.Length && builder.Length < 256)
                {
                    var next = line[col];
                    if (string.IsNullOrEmpty(next.Text) || next.Text == " " || next.Conceal) break;
                    if (IsWideGlyph(next.Text) || !StyleKeyFor(next).Equals(style)) break;
                    builder.Append(next.Text);
                    col++;
                }
                DrawRun(context, builder.ToString(), cell, origin, (col - start) * CellWidth);
            }
        }
        if (_snapshot.CursorVisible && Session?.IsRunning == true && !selectionFocusHidesCursor && _cursorPhase)
        {
            var cursorColumn = Math.Min(_snapshot.CursorColumn, Session.Buffer.Columns - 1);
            var cursorRect = new Rect(OriginX + cursorColumn * CellWidth, OriginY + _snapshot.CursorLine * CellHeight, CellWidth, CellHeight);
            var cursorBrush = Brush(_scheme.Cursor);
            if (!IsFocused)
            {
                context.DrawRectangle(null, new Pen(cursorBrush, 1), cursorRect.Deflate(0.5));
            }
            else switch (_snapshot.CursorStyle)
            {
                case 3: case 4: // underline
                    context.FillRectangle(cursorBrush, new Rect(cursorRect.X, cursorRect.Bottom - 2, CellWidth, 2));
                    break;
                case 5: case 6: // vertical bar
                    context.FillRectangle(cursorBrush, new Rect(cursorRect.X, cursorRect.Y, 2, CellHeight));
                    break;
                default: // block cursor (steady or blinking); invert covered glyph for readability
                    context.FillRectangle(cursorBrush, cursorRect);
                    if (_snapshot.CursorLine < _snapshot.Lines.Length && cursorColumn < _snapshot.Lines[_snapshot.CursorLine].Length)
                    {
                        var cell = _snapshot.Lines[_snapshot.CursorLine][cursorColumn];
                        if (!cell.Conceal && !string.IsNullOrWhiteSpace(cell.Text))
                            context.DrawText(TextFor(cell.Text, _scheme.Background, TypefaceFor(cell), Brush(_scheme.Background), false), cursorRect.TopLeft);
                    }
                    break;
            }
        }
    }

    private bool selectionFocusHidesCursor => Session?.OutputSelection.HasRange == true;

    internal int ResolveBackground(TerminalCell cell) => cell.Reverse
        ? _scheme.Resolve(cell.Foreground, overrides: _snapshot?.PaletteOverrides)
        : _scheme.Resolve(cell.Background, background: true, overrides: _snapshot?.PaletteOverrides);

    internal int ResolveColor(TerminalCell cell) => cell.Reverse
        ? _scheme.Resolve(cell.Background, background: true, overrides: _snapshot?.PaletteOverrides)
        : _scheme.Resolve(cell.Foreground, overrides: _snapshot?.PaletteOverrides);

    private IBrush ResolveForeground(TerminalCell cell) => cell.Dim
        ? Translucent(ResolveColor(cell), 0x9A)
        : Brush(ResolveColor(cell));

    private readonly record struct RunStyleKey(int Color, bool Dim, bool Bold, bool Italic, bool Underline, bool Strike, string? Link);
    private RunStyleKey StyleKeyFor(TerminalCell cell) =>
        new(ResolveColor(cell), cell.Dim, cell.Bold, cell.Italic, cell.Underline || cell.Link is not null, cell.Strike, cell.Link);

    private void DrawRun(DrawingContext context, string text, TerminalCell cell, Point origin, double width)
    {
        var typeface = TypefaceFor(cell);
        var foreground = ResolveForeground(cell);
        var formatted = TextFor(text, ResolveColor(cell), typeface, foreground, cell.Dim);
        context.DrawText(formatted, origin);
        if (cell.Underline || cell.Link is not null)
            context.FillRectangle(foreground, new Rect(origin.X, origin.Y + CellHeight - 2, Math.Max(width, formatted.Width), 1));
        if (cell.Strike)
            context.FillRectangle(foreground, new Rect(origin.X, origin.Y + CellHeight / 2, Math.Max(width, formatted.Width), 1));
    }

    private static bool IsWideGlyph(string glyph)
    {
        if (glyph.Length == 0) return false;
        var codepoint = char.ConvertToUtf32(glyph, 0);
        return codepoint >= 0x1100 && (codepoint <= 0x115F || codepoint is >= 0x2E80 and <= 0xA4CF
            || codepoint is >= 0xAC00 and <= 0xD7A3 || codepoint is >= 0xF900 and <= 0xFAFF
            || codepoint is >= 0xFE10 and <= 0xFE6F || codepoint is >= 0xFF00 and <= 0xFF60
            || codepoint >= 0x1F300);
    }

    private readonly record struct TextKey(string Text, int Color, bool Dim, bool Bold, bool Italic, double Size);

    private readonly Dictionary<TextKey, FormattedText> _textCache = new();

    /// <summary>
    /// Cached <see cref="FormattedText"/> per (text, color, style, size). Static output and scrollback reuse
    /// the same objects across frames instead of allocating one per cell per repaint.
    /// </summary>
    private FormattedText TextFor(string text, int color, Typeface typeface, IBrush brush, bool dim)
    {
        var key = new TextKey(text, color, dim, typeface.Weight == FontWeight.Bold, typeface.Style == FontStyle.Italic, _fontSizeDip);
        if (_textCache.TryGetValue(key, out var cached)) return cached;
        if (_textCache.Count >= 4096) _textCache.Clear();
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, _fontSizeDip, brush);
        _textCache[key] = formatted;
        return formatted;
    }

    private Typeface TypefaceFor(TerminalCell cell) =>
        new(FontFamily,
            cell.Italic ? FontStyle.Italic : FontStyle.Normal,
            cell.Bold ? FontWeight.Bold : FontWeight.Normal);

    private Rect CellRect(int row, int fromColumn, int toColumn) =>
        new(OriginX + fromColumn * CellWidth, OriginY + row * CellHeight, Math.Max(CellWidth, (toColumn - fromColumn + 1) * CellWidth), CellHeight);

    private static bool TryRowSegment((TerminalCellPosition Start, TerminalCellPosition End) range, int row, int lineLength, out int from, out int to)
    {
        var (start, end) = range;
        from = 0; to = 0;
        if (row < start.Row || row > end.Row) return false;
        var last = Math.Max(0, lineLength - 1);
        from = Math.Clamp(row == start.Row ? start.Column : 0, 0, last);
        to = Math.Clamp(row == end.Row ? end.Column : last, from, last);
        return true;
    }

    /// <summary>Select the whole snapshot (screen + scrollback) for “全选”.</summary>
    public bool SelectAll()
    {
        if (Session is not { } tab || _snapshot is null) return false;
        if (!tab.OutputSelection.SelectAll(_snapshot)) return false;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        return true;
    }

    /// <summary>Copy the frozen selection text. Works after the shell exits; a no-op without a selection.</summary>
    public Task CopySelectionAsync()
    {
        var text = Session?.OutputSelection.Text ?? string.Empty;
        return text.Length == 0 ? Task.CompletedTask : WriteClipboardAsync(text);
    }

    /// <summary>
    /// Paste directly into the running shell (interactive programs such as vim/REPLs need this).
    /// When the application enabled bracketed paste the text is wrapped so embedded newlines are safe;
    /// control characters other than tab/newline are filtered and multiline unprotected paste confirms first.
    /// </summary>
    public Func<Task<bool>>? ConfirmMultilinePaste { get; set; }
    private bool _pasting;

    public async Task<bool> PasteToShellAsync()
    {
        if (_pasting || Session is not { IsRunning: true, IsDisposed: false } tab) return false;
        var generation = tab.SessionGeneration;
        bool IsCurrent() => ReferenceEquals(Session, tab) && !tab.IsDisposed && tab.IsRunning && generation == tab.SessionGeneration;
        _pasting = true;
        try
        {
            var text = TerminalPaste.Normalize(await ReadClipboardAsync());
            if (text.Length == 0 || !IsCurrent()) return false;
            if (!tab.Buffer.BracketedPaste && text.Contains('\n'))
            {
                if (ConfirmMultilinePaste is not { } confirm || !await confirm() || !IsCurrent()) return false;
            }
            tab.SendRaw(TerminalPaste.Encode(text, tab.Buffer.BracketedPaste));
            AfterInput();
            return true;
        }
        finally { _pasting = false; }
    }

    /// <summary>Read the clipboard and merge it into the current tab's command draft (never sent to the shell).</summary>
    public async Task PasteToDraftAsync()
    {
        // Bind the target tab before awaiting: a pending clipboard read must never be retargeted to
        // whichever tab happens to be selected by the time the read completes.
        if (Session is not { } tab) return;
        var text = await ReadClipboardAsync();
        if (string.IsNullOrEmpty(text) || tab.IsDisposed) return;
        tab.PasteToDraft(text);
        // Only hand focus to the command box when the initiating tab is still the visible one.
        if (ReferenceEquals(Session, tab)) PasteCompleted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Focus this surface and write one text input in the same step. The dock routes characters here
    /// when a keystroke arrives while the output surface is not yet the focused element, so a focus
    /// change that lands one input event late can never drop the first character of a fast burst.
    /// Returns false (and writes nothing) when there is no running session or the text is empty.
    /// </summary>
    internal bool CaptureInput(string? text)
    {
        if (Session is not { IsRunning: true } tab) return false;
        Focus();
        if (string.IsNullOrEmpty(text)) return false;
        tab.SendRaw(text);
        AfterInput();
        return true;
    }

    /// <summary>Establish keyboard focus for this surface without writing anything.</summary>
    internal void FocusForInput() => Focus();

    private Task WriteClipboardAsync(string text)
    {
        if (ClipboardWriterForTesting is { } writer) return writer(text);
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        return clipboard is null ? Task.CompletedTask : ClipboardExtensions.SetTextAsync(clipboard, text);
    }

    private async Task<string?> ReadClipboardAsync()
    {
        if (ClipboardReaderForTesting is { } reader) return await reader();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return null;
        try { return await clipboard.TryGetTextAsync(); }
        catch (Exception) { return null; }
    }

    private bool _applicationMousePressed;

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();
        if (Session is not { } tab || _snapshot is null) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        // Applications that enabled mouse tracking receive the click; Shift keeps text selection available.
        if (_snapshot.MouseTracking && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
            TrySendMouse(point.Position, button: 0, release: false, wheel: 0))
        {
            _applicationMousePressed = true;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        // Double/triple click select a word/row; dragging afterwards extends the same selection.
        if (e.ClickCount >= 2 && CellAt(point.Position) is { } clicked)
        {
            if (e.ClickCount >= 3) tab.OutputSelection.SelectRow(_snapshot, clicked.Row);
            else tab.OutputSelection.SelectWord(_snapshot, clicked);
            e.Pointer.Capture(this);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (LinkAt(point.Position) is { Length: > 0 } link)
        {
            // Ctrl+Click opens an OSC 8 hyperlink; a plain click keeps selecting text.
            if (OpenLinks && e.KeyModifiers == KeyModifiers.Control) { LinkActivated?.Invoke(this, link); e.Handled = true; return; }
        }
        if (CellAt(point.Position) is not { } cell) return;
        tab.OutputSelection.Begin(_snapshot, cell);
        e.Pointer.Capture(this);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var position = e.GetCurrentPoint(this).Position;
        UpdateHoverLink(position);
        if (_snapshot?.MouseTracking == true && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) &&
            (_snapshot.MouseMode == 1003 || _snapshot.MouseMode == 1002 && _applicationMousePressed) &&
            TrySendMouse(position, button: _applicationMousePressed ? 32 : 35, release: false, wheel: 0))
        {
            e.Handled = true;
            return;
        }
        if (_applicationMousePressed) return;
        // Capture is only taken by a left-button press, so a captured move is always a drag.
        if (!ReferenceEquals(e.Pointer.Captured, this) || Session is not { } tab || _snapshot is null) return;
        // Drag beyond the viewport scrolls one row per event so long scrollback is reachable while selecting.
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroller)
        {
            var maximum = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
            var viewportY = position.Y - scroller.Offset.Y;
            if (viewportY < OriginY) scroller.Offset = new Vector(0, Math.Max(0, scroller.Offset.Y - CellHeight));
            else if (viewportY > scroller.Viewport.Height - OriginY) scroller.Offset = new Vector(0, Math.Min(maximum, scroller.Offset.Y + CellHeight));
        }
        if (CellAt(position) is not { } cell) return;
        if (!tab.OutputSelection.Extend(_snapshot, cell)) return;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>Track the OSC 8 hyperlink under the pointer; the renderer highlights it.</summary>
    private void UpdateHoverLink(Point position)
    {
        var link = CellAt(position) is { } cell && _snapshot is not null ? _snapshot.Lines[cell.Row][cell.Column].Link : null;
        if (Session is not { } tab || string.Equals(tab.HoveredLink, link, StringComparison.Ordinal)) return;
        tab.HoveredLink = link;
        InvalidateVisual();
    }

    /// <summary>The OSC 8 link at a position, or null when the cell has none.</summary>
    public string? LinkAt(Point position) =>
        CellAt(position) is { } cell && _snapshot is not null ? _snapshot.Lines[cell.Row][cell.Column].Link : null;

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_applicationMousePressed)
        {
            if (_snapshot?.MouseTracking == true)
                TrySendMouse(e.GetCurrentPoint(this).Position, button: 0, release: true, wheel: 0);
            _applicationMousePressed = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (!ReferenceEquals(e.Pointer.Captured, this)) return;
        if (Session is { } tab && _snapshot is not null && CellAt(e.GetCurrentPoint(this).Position) is { } cell)
            tab.OutputSelection.Extend(_snapshot, cell);
        e.Pointer.Capture(null);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Session is not { } tab || _snapshot?.MouseTracking != true || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        // Wheel up = 64, wheel down = 65 in both X10 and SGR encodings.
        if (TrySendMouse(e.GetPosition(this), button: 0, release: false, wheel: e.Delta.Y > 0 ? 64 : 65)) e.Handled = true;
    }

    private bool TrySendMouse(Point position, int button, bool release, int wheel)
    {
        if (Session is not { IsRunning: true } tab || _snapshot is null) return false;
        var cell = CellAt(position);
        if (cell is null) return false;
        var screenRow = cell.Value.Row - Math.Max(0, _snapshot.Lines.Length - tab.Buffer.Rows);
        if (screenRow < 0 || screenRow >= tab.Buffer.Rows) return false;
        var x = cell.Value.Column + 1;
        var y = screenRow + 1;
        if (!_snapshot.MouseSgrEncoding && (x > 223 || y > 223)) return false;
        if (_snapshot.MouseSgrEncoding)
        {
            var code = wheel != 0 ? wheel : button;
            tab.SendRaw($"\u001b[<{code};{x};{y}{(release ? 'm' : 'M')}");
        }
        else
        {
            var code = wheel != 0 ? wheel : release ? 3 : button;
            tab.SendRaw($"\u001b[M{(char)(32 + code)}{(char)(32 + x)}{(char)(32 + y)}");
        }
        return true;
    }

    private TerminalCellPosition? CellAt(Point position)
    {
        if (_snapshot is null || _snapshot.Lines.Length == 0) return null;
        var row = Math.Clamp((int)Math.Floor((position.Y - OriginY) / CellHeight), 0, _snapshot.Lines.Length - 1);
        var column = Math.Clamp((int)Math.Floor((position.X - OriginX) / CellWidth), 0, Math.Max(0, _snapshot.Lines[row].Length - 1));
        return new TerminalCellPosition(row, column);
    }

    private SolidColorBrush Brush(int color)
    {
        if (!_brushes.TryGetValue(color, out var brush))
        {
            if (_brushes.Count >= 512) _brushes.Clear();
            brush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color)); _brushes[color] = brush;
        }
        return brush;
    }
    private void OnTerminalKeyDown(object? sender, KeyEventArgs e)
    {
        var tab = Session;
        if (tab is null) return;
        var control = e.KeyModifiers == KeyModifiers.Control;
        var controlShift = e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift);
        // Direct paste must precede the configurable draft shortcut, which may include Ctrl+V.
        if (controlShift && e.Key == Key.V) { e.Handled = true; _ = PasteToShellAsync(); return; }
        // Copy / paste / find stay available after the shell exits so old output is still readable.
        if (Matches("terminal.copy", controlShift && e.Key == Key.C)) { e.Handled = true; _ = CopySelectionAsync(); return; }
        if (Matches("terminal.paste", control && e.Key == Key.V || e.KeyModifiers == KeyModifiers.Shift && e.Key == Key.Insert)) { e.Handled = true; _ = PasteToDraftAsync(); return; }
        if (Matches("terminal.find", control && e.Key == Key.F)) { e.Handled = true; FindRequested?.Invoke(this, EventArgs.Empty); return; }
        if (controlShift && e.Key == Key.A) { e.Handled = true; SelectAll(); return; }
        if ((control || controlShift) && e.Key is Key.OemPlus or Key.Add) { e.Handled = true; FontSizeDip += 1; return; }
        if (control && e.Key is Key.OemMinus or Key.Subtract) { e.Handled = true; FontSizeDip -= 1; return; }
        if (control && e.Key is Key.D0 or Key.NumPad0) { e.Handled = true; FontSizeDip = DefaultFontSizeDip ?? Session?.Settings.FontSize ?? 13; return; }
        if (e.Key == Key.Escape && FindActive) { e.Handled = true; FindDismissRequested?.Invoke(this, EventArgs.Empty); return; }
        // With a selection Ctrl+C copies; without one it must still interrupt the running shell command.
        if (Matches("terminal.copy-or-interrupt", e.KeyModifiers == KeyModifiers.Control && e.Key == Key.C))
        { e.Handled = true; if (HasSelection) _ = CopySelectionAsync(); else tab.Interrupt(); return; }
        if (tab.IsRunning != true) return;
        var text = TerminalKeySequences.Encode(e.Key, e.KeyModifiers, _snapshot?.ApplicationCursorKeys == true);
        if (text is null) return;
        tab.SendRaw(text);
        AfterInput();
        e.Handled = true;
        bool Matches(string id, bool standaloneDefault) => ShortcutMatches?.Invoke(id, e) ?? standaloneDefault;
    }
}
