using System.Globalization;

namespace Fufucode.Fui;

internal enum FuiDialogControlKind
{
    Note,
    Toggle,
    Slider,
    Segmented,
    Radio,
    Checkbox,
    TextInput,
    ColorPalette
}

internal enum FuiDialogHitKind
{
    None,
    Close,
    Toggle,
    SliderTrack,
    SliderMinus,
    SliderPlus,
    SegmentedOption,
    RadioOption,
    CheckboxOption,
    TextInput,
    Button,
    Scrollbar,
    ColorSwatch,
    Tab
}

internal readonly record struct FuiDialogHit(
    FuiDialogHitKind Kind,
    int Row,
    int StartCol,
    int EndCol,
    int FieldIndex = -1,
    int SubIndex = -1,
    string? Action = null);

internal sealed record FuiDialogOption(string Value, string Label, string? Hint = null, string? Description = null, bool Recommended = false);

internal sealed record FuiDialogTab(string Id, string Label, bool Completed = false);

internal sealed record FuiDialogButton(string Id, string Label, bool Primary = false, bool Destructive = false);

internal sealed class FuiDialogField
{
    public string Id { get; }
    public string Label { get; }
    public FuiDialogControlKind Kind { get; }
    public string? Hint { get; }
    public bool BoolValue { get; set; }
    public double NumericValue { get; set; }
    public double Min { get; }
    public double Max { get; }
    public double Step { get; }
    public double CoarseStep { get; }
    public Func<double, string>? FormatValue { get; }
    public IReadOnlyList<FuiDialogOption> Options { get; }
    public int SelectedIndex { get; set; }
    public HashSet<int> CheckedIndices { get; }
    public string TextValue { get; set; }
    public int TextCursor { get; set; }
    public string Placeholder { get; }
    public bool Multiline { get; }
    public int[] SwatchColors { get; }
    public int SwatchCols { get; }
    public int ColorRgb { get; set; }
    public Action<FuiDialogField>? OnLiveChange { get; }

    public bool IsInteractive => Kind != FuiDialogControlKind.Note;

    private FuiDialogField(
        string id,
        string label,
        FuiDialogControlKind kind,
        string? hint = null,
        bool boolValue = false,
        double numericValue = 0,
        double min = 0,
        double max = 100,
        double step = 1,
        double coarseStep = 5,
        Func<double, string>? formatValue = null,
        IReadOnlyList<FuiDialogOption>? options = null,
        int selectedIndex = 0,
        IEnumerable<int>? checkedIndices = null,
        string? textValue = null,
        string? placeholder = null,
        bool multiline = false,
        int[]? swatchColors = null,
        int swatchCols = 12,
        int colorRgb = 0,
        Action<FuiDialogField>? onLiveChange = null)
    {
        Id = id;
        Label = label;
        Kind = kind;
        Hint = hint;
        BoolValue = boolValue;
        NumericValue = numericValue;
        Min = min;
        Max = max;
        Step = step <= 0 ? 1 : step;
        CoarseStep = coarseStep <= 0 ? Step : coarseStep;
        FormatValue = formatValue;
        Options = options ?? [];
        SwatchColors = swatchColors ?? [];
        SwatchCols = Math.Max(1, swatchCols);
        ColorRgb = colorRgb & 0xFFFFFF;
        SelectedIndex = SwatchColors.Length > 0
            ? Math.Clamp(selectedIndex, 0, SwatchColors.Length - 1)
            : Options.Count == 0 ? 0 : Math.Clamp(selectedIndex, 0, Options.Count - 1);
        CheckedIndices = checkedIndices is null ? [] : [.. checkedIndices.Where(i => i >= 0 && i < Options.Count)];
        TextValue = textValue ?? "";
        TextCursor = TextValue.Length;
        Placeholder = placeholder ?? "";
        Multiline = multiline;
        OnLiveChange = onLiveChange;
    }

    internal static FuiDialogField Note(string id, string text) =>
        new(id, text, FuiDialogControlKind.Note);

    internal static FuiDialogField Toggle(string id, string label, bool value, string? hint = null,
        Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.Toggle, hint, boolValue: value, onLiveChange: onLiveChange);

    internal static FuiDialogField Slider(string id, string label, double value, double min, double max,
        double step = 1, double? coarseStep = null, Func<double, string>? formatValue = null,
        string? hint = null, Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.Slider, hint,
            numericValue: Math.Clamp(value, min, max), min: min, max: max, step: step,
            coarseStep: coarseStep ?? step * 5, formatValue: formatValue, onLiveChange: onLiveChange);

    internal static FuiDialogField Segmented(string id, string label, IReadOnlyList<FuiDialogOption> options,
        int selectedIndex = 0, string? hint = null, Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.Segmented, hint, options: options, selectedIndex: selectedIndex,
            onLiveChange: onLiveChange);

    internal static FuiDialogField Radio(string id, string label, IReadOnlyList<FuiDialogOption> options,
        int selectedIndex = 0, string? hint = null, Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.Radio, hint, options: options, selectedIndex: selectedIndex,
            onLiveChange: onLiveChange);

    internal static FuiDialogField Checkbox(string id, string label, IReadOnlyList<FuiDialogOption> options,
        IEnumerable<int>? checkedIndices = null, string? hint = null, Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.Checkbox, hint, options: options, checkedIndices: checkedIndices,
            onLiveChange: onLiveChange);

    internal static FuiDialogField TextInput(string id, string label, string initialValue = "",
        string placeholder = "", bool multiline = false, string? hint = null,
        Action<FuiDialogField>? onLiveChange = null) =>
        new(id, label, FuiDialogControlKind.TextInput, hint, textValue: initialValue,
            placeholder: placeholder, multiline: multiline, onLiveChange: onLiveChange);

    internal static FuiDialogField ColorPalette(string id, string label, int[] swatches, int cols,
        int initialRgb, string? hint = null, Action<FuiDialogField>? onLiveChange = null)
    {
        var nearest = FindNearestSwatch(swatches, initialRgb);
        return new(id, label, FuiDialogControlKind.ColorPalette, hint,
            swatchColors: swatches, swatchCols: cols, selectedIndex: nearest, colorRgb: initialRgb,
            onLiveChange: onLiveChange);
    }

    internal void SyncColorRgb(int rgb)
    {
        ColorRgb = rgb & 0xFFFFFF;
        if (SwatchColors.Length > 0)
            SelectedIndex = FindNearestSwatch(SwatchColors, ColorRgb);
    }

    internal static int FindNearestSwatch(int[] swatches, int rgb)
    {
        if (swatches.Length == 0) return 0;
        var tr = (rgb >> 16) & 0xFF;
        var tg = (rgb >> 8) & 0xFF;
        var tb = rgb & 0xFF;
        var best = 0;
        var bestDist = int.MaxValue;
        for (var i = 0; i < swatches.Length; i++)
        {
            var s = swatches[i];
            var dr = ((s >> 16) & 0xFF) - tr;
            var dg = ((s >> 8) & 0xFF) - tg;
            var db = (s & 0xFF) - tb;
            var dist = dr * dr + dg * dg + db * db;
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
                if (dist == 0) break;
            }
        }
        return best;
    }

    internal string SelectedOptionValue =>
        Options.Count > 0 && SelectedIndex >= 0 && SelectedIndex < Options.Count
            ? Options[SelectedIndex].Value
            : "";

    internal string[] CheckedOptionValues =>
        Enumerable.Range(0, Options.Count)
            .Where(i => CheckedIndices.Contains(i))
            .Select(i => Options[i].Value)
            .ToArray();

    internal string FormattedNumericValue =>
        FormatValue is not null
            ? FormatValue(NumericValue)
            : Math.Abs(Step - Math.Round(Step)) < 1e-6
                ? Math.Round(NumericValue).ToString("0", CultureInfo.InvariantCulture)
                : Math.Round(NumericValue, 2).ToString("0.##", CultureInfo.InvariantCulture);

    internal bool SetNumericSnapped(double raw)
    {
        var clamped = Math.Clamp(raw, Min, Max);
        var steps = Math.Round((clamped - Min) / Step);
        var snapped = Math.Clamp(Min + steps * Step, Min, Max);
        // Clean floating-point drift (e.g. 0.28000000000000003).
        snapped = Math.Round(snapped, 6);
        if (Math.Abs(snapped - NumericValue) < 1e-9) return false;
        NumericValue = snapped;
        OnLiveChange?.Invoke(this);
        return true;
    }

    internal bool StepNumeric(int direction, bool coarse)
    {
        var delta = (coarse ? CoarseStep : Step) * Math.Sign(direction);
        return SetNumericSnapped(NumericValue + delta);
    }

    internal bool SetSliderRatio(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        return SetNumericSnapped(Min + (Max - Min) * clamped);
    }

    internal double NormalizedRatio =>
        Max <= Min ? 0.0 : Math.Clamp((NumericValue - Min) / (Max - Min), 0.0, 1.0);
}

internal sealed record FuiDialogView(
    string Id,
    string Title,
    string? Subtitle,
    IReadOnlyList<FuiDialogField> Fields,
    IReadOnlyList<FuiDialogButton> Buttons,
    int FocusedControlIndex,
    int FocusedSubIndex,
    int Scroll,
    string FooterHint,
    IReadOnlyList<FuiDialogTab>? Tabs = null,
    int ActiveTabIndex = 0,
    bool IsExtensionDialog = false);

internal sealed class FuiDialog
{
    private readonly List<FuiDialogField> _fields;
    private readonly List<FuiDialogButton> _buttons;
    private readonly List<int> _focusableFieldIndices;
    private List<FuiDialogTab>? _tabs;
    private int _activeTabIndex;
    private int _focusSlot; // 0.._focusableFieldIndices.Count-1 => field; >= => button
    private int _focusedSubIndex;
    private int _scroll;

    public string Id { get; }
    public string Title { get; private set; }
    public string? Subtitle { get; private set; }
    public string FooterHint { get; private set; }
    public bool IsExtensionDialog { get; }
    public Action<string, FuiDialog>? OnSubmit { get; }
    public Func<string, FuiDialog, bool>? OnBeforeSubmit { get; set; }
    public Action<int, FuiDialog>? OnTabSelected { get; set; }
    public Action<FuiDialog>? OnCancel { get; }
    public IReadOnlyList<FuiDialogField> Fields => _fields;
    public IReadOnlyList<FuiDialogButton> Buttons => _buttons;
    public IReadOnlyList<FuiDialogTab>? Tabs => _tabs;
    public int ActiveTabIndex => _activeTabIndex;
    public int Scroll { get => _scroll; set => _scroll = Math.Max(0, value); }

    internal FuiDialog(
        string id,
        string title,
        IReadOnlyList<FuiDialogField> fields,
        IReadOnlyList<FuiDialogButton> buttons,
        string? subtitle = null,
        string? footerHint = null,
        bool isExtensionDialog = false,
        Action<string, FuiDialog>? onSubmit = null,
        Action<FuiDialog>? onCancel = null,
        IReadOnlyList<FuiDialogTab>? tabs = null,
        int activeTabIndex = 0,
        Action<int, FuiDialog>? onTabSelected = null,
        Func<string, FuiDialog, bool>? onBeforeSubmit = null)
    {
        Id = id;
        Title = title;
        Subtitle = subtitle;
        _fields = [.. fields];
        _buttons = buttons.Count > 0 ? [.. buttons] : [new("ok", "确定", Primary: true), new("cancel", "取消")];
        FooterHint = footerHint ?? "Tab 切换控件 · ←→ 调节/选择 · Space 开关 · Enter 确认 · Esc 取消";
        IsExtensionDialog = isExtensionDialog;
        OnSubmit = onSubmit;
        OnCancel = onCancel;
        OnTabSelected = onTabSelected;
        OnBeforeSubmit = onBeforeSubmit;
        _tabs = tabs is { Count: > 0 } ? [.. tabs] : null;
        _activeTabIndex = _tabs is { Count: > 0 } ? Math.Clamp(activeTabIndex, 0, _tabs.Count - 1) : 0;
        _focusableFieldIndices = [];
        RebuildFocusableIndices();
    }

    internal void ReplacePage(
        string title,
        string? subtitle,
        IReadOnlyList<FuiDialogField> fields,
        IReadOnlyList<FuiDialogButton> buttons,
        IReadOnlyList<FuiDialogTab>? tabs,
        int activeTabIndex,
        string? footerHint = null)
    {
        Title = title;
        Subtitle = subtitle;
        if (footerHint is not null) FooterHint = footerHint;
        _fields.Clear();
        _fields.AddRange(fields);
        _buttons.Clear();
        _buttons.AddRange(buttons.Count > 0 ? buttons : [new("ok", "确定", Primary: true), new("cancel", "取消")]);
        _tabs = tabs is { Count: > 0 } ? [.. tabs] : null;
        _activeTabIndex = _tabs is { Count: > 0 } ? Math.Clamp(activeTabIndex, 0, _tabs.Count - 1) : 0;
        _scroll = 0;
        RebuildFocusableIndices();
    }

    private void RebuildFocusableIndices()
    {
        _focusableFieldIndices.Clear();
        for (var i = 0; i < _fields.Count; i++)
            if (_fields[i].IsInteractive) _focusableFieldIndices.Add(i);

        if (_focusableFieldIndices.Count == 0)
        {
            var primary = _buttons.FindIndex(b => b.Primary);
            _focusSlot = primary >= 0 ? primary : 0;
            _focusedSubIndex = 0;
        }
        else
        {
            _focusSlot = 0;
            SyncSubIndexForFocusedField();
        }
    }

    internal int TotalFocusSlots => _focusableFieldIndices.Count + _buttons.Count;

    internal int FocusedControlIndex =>
        _focusSlot < _focusableFieldIndices.Count
            ? _focusableFieldIndices[_focusSlot]
            : _fields.Count + (_focusSlot - _focusableFieldIndices.Count);

    internal FuiDialogField? FocusedField =>
        _focusSlot >= 0 && _focusSlot < _focusableFieldIndices.Count
            ? _fields[_focusableFieldIndices[_focusSlot]]
            : null;

    internal FuiDialogButton? FocusedButton =>
        _focusSlot >= _focusableFieldIndices.Count && _focusSlot < TotalFocusSlots
            ? _buttons[_focusSlot - _focusableFieldIndices.Count]
            : null;

    internal string PrimaryButtonId =>
        _buttons.FirstOrDefault(b => b.Primary)?.Id ?? _buttons[0].Id;

    internal FuiDialogField? FindField(string id) =>
        _fields.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.Ordinal));

    internal FuiDialogView Snapshot() =>
        new(Id, Title, Subtitle, _fields, _buttons, FocusedControlIndex, _focusedSubIndex, _scroll, FooterHint, _tabs, _activeTabIndex, IsExtensionDialog);

    internal void FocusField(int fieldIndex, int subIndex = -1)
    {
        var slot = _focusableFieldIndices.IndexOf(fieldIndex);
        if (slot < 0) return;
        _focusSlot = slot;
        if (subIndex >= 0) _focusedSubIndex = subIndex;
        else SyncSubIndexForFocusedField();
    }

    internal void FocusButton(int buttonIndex)
    {
        if (buttonIndex < 0 || buttonIndex >= _buttons.Count) return;
        _focusSlot = _focusableFieldIndices.Count + buttonIndex;
        _focusedSubIndex = 0;
    }

    internal bool PasteText(string text)
    {
        if (FocusedField is not { Kind: FuiDialogControlKind.TextInput } input) return false;
        var insert = input.Multiline ? text.Replace("\r\n", "\n").Replace('\r', '\n') : TerminalText.SingleLine(text);
        if (insert.Length == 0) return false;
        var cursor = Math.Clamp(input.TextCursor, 0, input.TextValue.Length);
        input.TextValue = input.TextValue.Insert(cursor, insert);
        input.TextCursor = cursor + insert.Length;
        input.OnLiveChange?.Invoke(input);
        return true;
    }

    internal (bool Handled, bool Closed, string? SubmittedButtonId, bool Cancelled) HandleKey(ConsoleKeyInfo key)
    {
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);

        if (key.Key == ConsoleKey.Escape || (ctrl && key.Key == ConsoleKey.C))
            return (true, true, null, true);

        // Multi-tab shortcut navigation (Ctrl+Tab / Alt+Left / Alt+Right).
        if (_tabs is { Count: > 1 } && OnTabSelected is not null)
        {
            if ((ctrl && key.Key == ConsoleKey.Tab) ||
                (alt && key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow))
            {
                var step = (key.Key == ConsoleKey.LeftArrow || (key.Key == ConsoleKey.Tab && shift)) ? -1 : 1;
                var nextTab = (_activeTabIndex + step + _tabs.Count) % _tabs.Count;
                OnTabSelected(nextTab, this);
                return (true, false, null, false);
            }
        }

        if (key.Key == ConsoleKey.Tab && !ctrl && !alt)
        {
            MoveFocus(shift ? -1 : 1);
            return (true, false, null, false);
        }

        // Focused on a text input field: allow typing, cursor movement, backspace, newline (if multiline).
        if (FocusedField is { Kind: FuiDialogControlKind.TextInput } input)
        {
            if (key.Key == ConsoleKey.Enter)
            {
                if (input.Multiline && !ctrl)
                {
                    InsertInto(input, "\n");
                    return (true, false, null, false);
                }
                return (true, true, PrimaryButtonId, false);
            }
            if (HandleTextInputKey(input, key, ctrl, alt))
                return (true, false, null, false);
        }

        // Focused on a button.
        if (FocusedButton is { } btn)
        {
            if (key.Key is ConsoleKey.Enter or ConsoleKey.Spacebar)
                return (true, true, btn.Id, false);
            if (key.Key is ConsoleKey.LeftArrow or ConsoleKey.UpArrow)
            {
                MoveFocus(-1);
                return (true, false, null, false);
            }
            if (key.Key is ConsoleKey.RightArrow or ConsoleKey.DownArrow)
            {
                MoveFocus(1);
                return (true, false, null, false);
            }
            return (true, false, null, false);
        }

        // Focused on an interactive non-text control.
        if (FocusedField is { } field)
        {
            if (key.Key == ConsoleKey.Enter)
                return (true, true, PrimaryButtonId, false);

            switch (field.Kind)
            {
                case FuiDialogControlKind.Toggle:
                    if (key.Key == ConsoleKey.Spacebar)
                    {
                        field.BoolValue = !field.BoolValue;
                        field.OnLiveChange?.Invoke(field);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.LeftArrow)
                    {
                        if (field.BoolValue) { field.BoolValue = false; field.OnLiveChange?.Invoke(field); }
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.RightArrow)
                    {
                        if (!field.BoolValue) { field.BoolValue = true; field.OnLiveChange?.Invoke(field); }
                        return (true, false, null, false);
                    }
                    break;

                case FuiDialogControlKind.Slider:
                    if (key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
                    {
                        field.StepNumeric(key.Key == ConsoleKey.RightArrow ? 1 : -1, coarse: shift);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.Home)
                    {
                        field.SetNumericSnapped(field.Min);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.End)
                    {
                        field.SetNumericSnapped(field.Max);
                        return (true, false, null, false);
                    }
                    break;

                case FuiDialogControlKind.Segmented:
                    if (key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow && field.Options.Count > 0)
                    {
                        var delta = key.Key == ConsoleKey.RightArrow ? 1 : -1;
                        field.SelectedIndex = (field.SelectedIndex + delta + field.Options.Count) % field.Options.Count;
                        field.OnLiveChange?.Invoke(field);
                        return (true, false, null, false);
                    }
                    if (!ctrl && !alt && key.KeyChar is >= '1' and <= '9')
                    {
                        var idx = key.KeyChar - '1';
                        if (idx < field.Options.Count)
                        {
                            field.SelectedIndex = idx;
                            field.OnLiveChange?.Invoke(field);
                            return (true, false, null, false);
                        }
                    }
                    break;

                case FuiDialogControlKind.Radio:
                    if (_tabs is { Count: > 1 } && OnTabSelected is not null &&
                        key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
                    {
                        var step = key.Key == ConsoleKey.LeftArrow ? -1 : 1;
                        var nextTab = (_activeTabIndex + step + _tabs.Count) % _tabs.Count;
                        OnTabSelected(nextTab, this);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.UpArrow)
                    {
                        if (field.SelectedIndex > 0)
                        {
                            field.SelectedIndex--;
                            _focusedSubIndex = field.SelectedIndex;
                            field.OnLiveChange?.Invoke(field);
                        }
                        else MoveFocus(-1);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.DownArrow)
                    {
                        if (field.SelectedIndex + 1 < field.Options.Count)
                        {
                            field.SelectedIndex++;
                            _focusedSubIndex = field.SelectedIndex;
                            field.OnLiveChange?.Invoke(field);
                        }
                        else MoveFocus(1);
                        return (true, false, null, false);
                    }
                    if (!ctrl && !alt && key.KeyChar is >= '1' and <= '9')
                    {
                        var idx = key.KeyChar - '1';
                        if (idx < field.Options.Count)
                        {
                            field.SelectedIndex = idx;
                            _focusedSubIndex = idx;
                            field.OnLiveChange?.Invoke(field);
                            return (true, false, null, false);
                        }
                    }
                    break;

                case FuiDialogControlKind.Checkbox:
                    if (_tabs is { Count: > 1 } && OnTabSelected is not null &&
                        key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow)
                    {
                        var step = key.Key == ConsoleKey.LeftArrow ? -1 : 1;
                        var nextTab = (_activeTabIndex + step + _tabs.Count) % _tabs.Count;
                        OnTabSelected(nextTab, this);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.UpArrow)
                    {
                        if (_focusedSubIndex > 0) _focusedSubIndex--;
                        else MoveFocus(-1);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.DownArrow)
                    {
                        if (_focusedSubIndex + 1 < field.Options.Count) _focusedSubIndex++;
                        else MoveFocus(1);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.Spacebar && field.Options.Count > 0)
                    {
                        var idx = Math.Clamp(_focusedSubIndex, 0, field.Options.Count - 1);
                        ToggleChecked(field, idx);
                        return (true, false, null, false);
                    }
                    if (!ctrl && !alt && key.KeyChar is >= '1' and <= '9')
                    {
                        var idx = key.KeyChar - '1';
                        if (idx < field.Options.Count)
                        {
                            _focusedSubIndex = idx;
                            ToggleChecked(field, idx);
                            return (true, false, null, false);
                        }
                    }
                    break;

                case FuiDialogControlKind.ColorPalette when field.SwatchColors.Length > 0:
                    var cols = Math.Max(1, field.SwatchCols);
                    var count = field.SwatchColors.Length;
                    if (key.Key == ConsoleKey.LeftArrow)
                    {
                        field.SelectedIndex = (field.SelectedIndex - 1 + count) % count;
                        _focusedSubIndex = field.SelectedIndex;
                        field.ColorRgb = field.SwatchColors[field.SelectedIndex];
                        field.OnLiveChange?.Invoke(field);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.RightArrow)
                    {
                        field.SelectedIndex = (field.SelectedIndex + 1) % count;
                        _focusedSubIndex = field.SelectedIndex;
                        field.ColorRgb = field.SwatchColors[field.SelectedIndex];
                        field.OnLiveChange?.Invoke(field);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.UpArrow)
                    {
                        if (field.SelectedIndex >= cols)
                        {
                            field.SelectedIndex -= cols;
                            _focusedSubIndex = field.SelectedIndex;
                            field.ColorRgb = field.SwatchColors[field.SelectedIndex];
                            field.OnLiveChange?.Invoke(field);
                        }
                        else MoveFocus(-1);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.DownArrow)
                    {
                        if (field.SelectedIndex + cols < count)
                        {
                            field.SelectedIndex += cols;
                            _focusedSubIndex = field.SelectedIndex;
                            field.ColorRgb = field.SwatchColors[field.SelectedIndex];
                            field.OnLiveChange?.Invoke(field);
                        }
                        else MoveFocus(1);
                        return (true, false, null, false);
                    }
                    if (key.Key == ConsoleKey.Spacebar)
                    {
                        field.ColorRgb = field.SwatchColors[Math.Clamp(field.SelectedIndex, 0, count - 1)];
                        field.OnLiveChange?.Invoke(field);
                        return (true, false, null, false);
                    }
                    break;
            }
        }

        if (key.Key == ConsoleKey.UpArrow) { MoveFocus(-1); return (true, false, null, false); }
        if (key.Key == ConsoleKey.DownArrow) { MoveFocus(1); return (true, false, null, false); }
        return (true, false, null, false);
    }

    internal (bool Closed, string? SubmittedButtonId, bool Cancelled, bool StartSliderDrag) HandleClick(
        FuiDialogHit hit, int chatCol, bool isDoubleClick = false)
    {
        switch (hit.Kind)
        {
            case FuiDialogHitKind.Close:
                return (true, null, true, false);

            case FuiDialogHitKind.Tab:
                if (_tabs is { Count: > 0 } && hit.SubIndex >= 0 && hit.SubIndex < _tabs.Count)
                    OnTabSelected?.Invoke(hit.SubIndex, this);
                return (false, null, false, false);

            case FuiDialogHitKind.Button:
                var btnIdx = _buttons.FindIndex(b => string.Equals(b.Id, hit.Action, StringComparison.Ordinal));
                if (btnIdx >= 0) FocusButton(btnIdx);
                return (true, hit.Action ?? PrimaryButtonId, false, false);

            case FuiDialogHitKind.Toggle when ValidField(hit.FieldIndex, out var tf):
                FocusField(hit.FieldIndex);
                tf.BoolValue = !tf.BoolValue;
                tf.OnLiveChange?.Invoke(tf);
                return (false, null, false, false);

            case FuiDialogHitKind.SliderMinus when ValidField(hit.FieldIndex, out var sm):
                FocusField(hit.FieldIndex);
                sm.StepNumeric(-1, coarse: false);
                return (false, null, false, false);

            case FuiDialogHitKind.SliderPlus when ValidField(hit.FieldIndex, out var sp):
                FocusField(hit.FieldIndex);
                sp.StepNumeric(1, coarse: false);
                return (false, null, false, false);

            case FuiDialogHitKind.SliderTrack when ValidField(hit.FieldIndex, out var st):
                FocusField(hit.FieldIndex);
                var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
                st.SetSliderRatio((chatCol - hit.StartCol) / (double)span);
                return (false, null, false, true);

            case FuiDialogHitKind.SegmentedOption when ValidField(hit.FieldIndex, out var seg):
                FocusField(hit.FieldIndex);
                if (hit.SubIndex >= 0 && hit.SubIndex < seg.Options.Count)
                {
                    seg.SelectedIndex = hit.SubIndex;
                    seg.OnLiveChange?.Invoke(seg);
                }
                return (false, null, false, false);

            case FuiDialogHitKind.RadioOption when ValidField(hit.FieldIndex, out var rad):
                FocusField(hit.FieldIndex, hit.SubIndex);
                if (hit.SubIndex >= 0 && hit.SubIndex < rad.Options.Count)
                {
                    rad.SelectedIndex = hit.SubIndex;
                    rad.OnLiveChange?.Invoke(rad);
                    if (isDoubleClick)
                        return (true, PrimaryButtonId, false, false);
                }
                return (false, null, false, false);

            case FuiDialogHitKind.CheckboxOption when ValidField(hit.FieldIndex, out var chk):
                FocusField(hit.FieldIndex, hit.SubIndex);
                if (hit.SubIndex >= 0 && hit.SubIndex < chk.Options.Count)
                    ToggleChecked(chk, hit.SubIndex);
                return (false, null, false, false);

            case FuiDialogHitKind.TextInput when ValidField(hit.FieldIndex, out var ti):
                FocusField(hit.FieldIndex);
                var rel = Math.Max(0, chatCol - hit.StartCol);
                ti.TextCursor = TerminalText.IndexAtColumn(ti.TextValue, rel);
                return (false, null, false, false);

            case FuiDialogHitKind.ColorSwatch when ValidField(hit.FieldIndex, out var pal):
                FocusField(hit.FieldIndex, hit.SubIndex);
                if (hit.SubIndex >= 0 && hit.SubIndex < pal.SwatchColors.Length)
                {
                    pal.SelectedIndex = hit.SubIndex;
                    pal.ColorRgb = pal.SwatchColors[hit.SubIndex];
                    pal.OnLiveChange?.Invoke(pal);
                }
                return (false, null, false, false);

            default:
                return (false, null, false, false);
        }
    }

    internal bool DragSlider(FuiDialogHit hit, int chatCol)
    {
        if (hit.Kind != FuiDialogHitKind.SliderTrack || !ValidField(hit.FieldIndex, out var field))
            return false;
        var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
        return field.SetSliderRatio((chatCol - hit.StartCol) / (double)span);
    }

    private bool ValidField(int index, out FuiDialogField field)
    {
        if (index >= 0 && index < _fields.Count)
        {
            field = _fields[index];
            return true;
        }
        field = null!;
        return false;
    }

    private static void ToggleChecked(FuiDialogField field, int index)
    {
        if (!field.CheckedIndices.Add(index))
            field.CheckedIndices.Remove(index);
        field.OnLiveChange?.Invoke(field);
    }

    private void MoveFocus(int delta)
    {
        if (TotalFocusSlots <= 0) return;
        _focusSlot = (_focusSlot + delta + TotalFocusSlots) % TotalFocusSlots;
        SyncSubIndexForFocusedField();
    }

    private void SyncSubIndexForFocusedField()
    {
        if (FocusedField is { Kind: FuiDialogControlKind.Radio or FuiDialogControlKind.ColorPalette } sel)
            _focusedSubIndex = sel.SelectedIndex;
        else
            _focusedSubIndex = 0;
    }

    private static bool HandleTextInputKey(FuiDialogField input, ConsoleKeyInfo key, bool ctrl, bool alt)
    {
        var cursor = Math.Clamp(input.TextCursor, 0, input.TextValue.Length);
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow when !alt:
                input.TextCursor = Math.Max(0, cursor - 1);
                return true;
            case ConsoleKey.RightArrow when !alt:
                input.TextCursor = Math.Min(input.TextValue.Length, cursor + 1);
                return true;
            case ConsoleKey.Home:
                input.TextCursor = 0;
                return true;
            case ConsoleKey.End:
                input.TextCursor = input.TextValue.Length;
                return true;
            case ConsoleKey.Backspace:
                if (cursor > 0)
                {
                    input.TextValue = input.TextValue.Remove(cursor - 1, 1);
                    input.TextCursor = cursor - 1;
                    input.OnLiveChange?.Invoke(input);
                }
                return true;
            case ConsoleKey.Delete:
                if (cursor < input.TextValue.Length)
                {
                    input.TextValue = input.TextValue.Remove(cursor, 1);
                    input.OnLiveChange?.Invoke(input);
                }
                return true;
            case ConsoleKey.U when ctrl:
                input.TextValue = "";
                input.TextCursor = 0;
                input.OnLiveChange?.Invoke(input);
                return true;
            case ConsoleKey.UpArrow when input.Multiline:
            case ConsoleKey.DownArrow when input.Multiline:
                return false;
        }
        if (!ctrl && !alt && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            InsertInto(input, key.KeyChar.ToString());
            return true;
        }
        return false;
    }

    private static void InsertInto(FuiDialogField input, string text)
    {
        var cursor = Math.Clamp(input.TextCursor, 0, input.TextValue.Length);
        input.TextValue = input.TextValue.Insert(cursor, text);
        input.TextCursor = cursor + text.Length;
        input.OnLiveChange?.Invoke(input);
    }
}
