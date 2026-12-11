using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>WorkbenchSectionsView 共享行构件（下拉、开关、文本、颜色、字体、按钮）。</summary>
public sealed partial class WorkbenchSectionsView
{
    private Control FontRow(WorkbenchCustomizationViewModel vm, string label,
        IReadOnlyList<AppFontChoice> available, Func<WorkbenchAppearance, string> get,
        Func<WorkbenchAppearance, string, WorkbenchAppearance> set, string automationId)
    {
        var picker = new FontPicker(available, label);
        AutomationProperties.SetAutomationId(picker, automationId);
        picker.SelectionCommitted += value =>
        {
            if (!_refreshing && !value.Equals(get(vm.Current), StringComparison.OrdinalIgnoreCase))
                vm.Change(current => set(current, value));
        };
        _bindings.Add(current => picker.SetValue(get(current)));
        return SettingsLayout.Row(label, null, picker, "Document");
    }

    private Control ChoiceRow(WorkbenchCustomizationViewModel vm, string label, string? description, string[] labels,
        Func<WorkbenchAppearance, string> get, Func<WorkbenchAppearance, string, WorkbenchAppearance> set,
        string? icon, params string[] values)
        => BuildChoice(label, description, labels, get, value => vm.Change(current => set(current, value)), icon, values);

    private Control CustomChoiceRow(string label, string? description, string[] labels,
        Func<WorkbenchAppearance, string> get, Action<string> apply, string? icon, params string[] values)
        => BuildChoice(label, description, labels, get, apply, icon, values);

    private Control BuildChoice(string label, string? description, string[] labels,
        Func<WorkbenchAppearance, string> get, Action<string> apply, string? icon, string[] values)
    {
        var combo = new ComboBox { ItemsSource = labels, Width = 220, VerticalAlignment = VerticalAlignment.Center };
        var applying = false;
        combo.SelectionChanged += (_, _) =>
        {
            if (_refreshing || applying || combo.SelectedIndex < 0) return;
            applying = true;
            try { apply(values[combo.SelectedIndex]); }
            finally { applying = false; }
        };
        _bindings.Add(current =>
        {
            var index = Math.Max(0, Array.IndexOf(values, get(current)));
            applying = true;
            try { if (combo.SelectedIndex != index) combo.SelectedIndex = index; }
            finally { applying = false; }
        });
        return SettingsLayout.Row(label, description, combo, icon);
    }

    private Control ToggleRow(string label, string? description, Func<WorkbenchAppearance, bool> get, Action<bool> set,
        Func<bool>? getOverride = null, string? tooltip = null)
    {
        var control = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        if (tooltip is not null) AutomationProperties.SetHelpText(control, tooltip);
        var applying = false;
        control.IsCheckedChanged += (_, _) =>
        {
            if (_refreshing || applying) return;
            applying = true;
            try { set(control.IsChecked == true); }
            finally { applying = false; }
        };
        _bindings.Add(current =>
        {
            applying = true;
            try { control.IsChecked = getOverride?.Invoke() ?? get(current); }
            finally { applying = false; }
        });
        return SettingsLayout.ToggleRow(label, description, control);
    }

    private Control TextRow(WorkbenchCustomizationViewModel vm, string label, string? description,
        Func<WorkbenchAppearance, string> get, Func<WorkbenchAppearance, string, WorkbenchAppearance> set)
    {
        var input = new TextBox { MaxLength = 80, Width = 180, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center };
        input.KeyDown += (_, e) => { if (e.Key != Key.Enter) return; Apply(); e.Handled = true; };
        input.LostFocus += (_, _) => Apply();
        void Apply()
        {
            var value = (input.Text ?? "").Trim();
            if (string.IsNullOrEmpty(value) || string.Equals(value, get(vm.Current), StringComparison.Ordinal)) return;
            vm.Change(current => set(current, value));
        }
        _bindings.Add(current => { if (!input.IsFocused && input.Text != get(current)) input.Text = get(current); });
        return SettingsLayout.Row(label, description, input);
    }

    private Control ColorPickerRow(WorkbenchCustomizationViewModel vm, string title, string? description,
        Func<WorkbenchAppearance, string> get, Func<WorkbenchAppearance, string, WorkbenchAppearance> set)
    {
        var picker = new ColorPicker { IsAlphaEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        picker.ColorChanged += (_, _) =>
        {
            if (_refreshing) return;
            var color = Hex(picker.Color);
            if (color.Equals(get(vm.Current), StringComparison.OrdinalIgnoreCase)) return;
            vm.Change(s => set(s, color));
        };
        _bindings.Add(current => { var color = Color.Parse(get(current)); if (picker.Color != color) picker.Color = color; });

        var custom = new TextBox { Width = 110, MaxWidth = 140, PlaceholderText = "#RRGGBB", VerticalAlignment = VerticalAlignment.Center };
        custom.KeyDown += (_, e) => { if (e.Key != Key.Enter) return; Commit(); e.Handled = true; };
        custom.LostFocus += (_, _) => Commit();
        _bindings.Add(current => { if (!custom.IsFocused) custom.Text = get(current); });

        void Commit()
        {
            var text = custom.Text?.Trim();
            if (string.IsNullOrEmpty(text)) { custom.Text = get(vm.Current); return; }
            var value = text.StartsWith('#') ? text : "#" + text;
            if (value.Length != 7 || !value.Skip(1).All(Uri.IsHexDigit))
            {
                vm.Status = "颜色格式应为 #RRGGBB";
                return;
            }
            var normalized = value.ToUpperInvariant();
            custom.Text = normalized;
            if (normalized.Equals(get(vm.Current), StringComparison.OrdinalIgnoreCase)) return;
            vm.Change(s => set(s, normalized));
        }

        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { custom, picker } };
        return SettingsLayout.Row(title, description, host);
    }

    private Control EmphasisPickerRow(WorkbenchCustomizationViewModel vm) =>
        ColorPickerRow(vm, "强调色", null, s => s.Emphasis, (s, value) => s with { Emphasis = value });

    private Control ActionRow(string label, string? description, string buttonText, Action action, string automationId)
    {
        var button = new Button { Content = buttonText, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) => action();
        return SettingsLayout.Row(label, description, button);
    }

    private Control HostToggleRow(string label, string? description, Func<bool> get, Action<bool> set, string? icon = null)
    {
        var control = new ToggleSwitch { OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        var applying = false;
        control.IsCheckedChanged += (_, _) =>
        {
            if (_refreshing || applying) return;
            applying = true;
            try { set(control.IsChecked == true); }
            finally { applying = false; }
        };
        _bindings.Add(_ =>
        {
            applying = true;
            try { control.IsChecked = get(); }
            finally { applying = false; }
        });
        return SettingsLayout.ToggleRow(label, description, control, icon);
    }

    private Control HostChoiceRow(string label, string? description, string[] labels,
        Func<int> get, Action<int> set, string? icon)
    {
        var combo = new ComboBox { ItemsSource = labels, MinWidth = 160, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center };
        var applying = false;
        combo.SelectionChanged += (_, _) =>
        {
            if (_refreshing || applying || combo.SelectedIndex < 0) return;
            applying = true;
            try { set(combo.SelectedIndex); }
            finally { applying = false; }
        };
        _bindings.Add(_ =>
        {
            var index = Math.Clamp(get(), 0, labels.Length - 1);
            applying = true;
            try { if (combo.SelectedIndex != index) combo.SelectedIndex = index; }
            finally { applying = false; }
        });
        return SettingsLayout.Row(label, description, combo, icon);
    }

    private Control HostTextFieldRow(string label, string? description, Func<string> get, Action<string> set, int width = 220)
    {
        var input = new TextBox { Width = width, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center };
        input.KeyDown += (_, e) => { if (e.Key != Key.Enter) return; Commit(); e.Handled = true; };
        input.LostFocus += (_, _) => Commit();
        void Commit()
        {
            var value = (input.Text ?? "").Trim();
            if (string.Equals(value, get(), StringComparison.Ordinal)) return;
            set(value);
        }
        _bindings.Add(_ => { if (!input.IsFocused && input.Text != get()) input.Text = get(); });
        return SettingsLayout.Row(label, description, input);
    }

    private static Control IconButtons(params (string Icon, string Title, Action Action)[] buttons)
    {
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (icon, title, action) in buttons)
        {
            var button = WorkbenchUi.IconButton(icon, title);
            button.Click += (_, _) => action();
            host.Children.Add(button);
        }
        return host;
    }

    private static Button TextButton(string content, Action action)
    {
        var button = new Button { Content = content, VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => action();
        return button;
    }
}
