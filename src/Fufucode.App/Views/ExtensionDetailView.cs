using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Views;

/// <summary>设置 → 扩展 → 某扩展。清单信息、扩展贡献的设置分区与状态面板；与设置页共用行卡样式。</summary>
public sealed class ExtensionDetailView : UserControl
{
    private ExtensionDetailViewModel? _model;
    private readonly StackPanel _body = new() { Spacing = 0 };

    public ExtensionDetailView()
    {
        Content = _body;
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as ExtensionDetailViewModel;
            if (_model is not null)
            {
                _model.PropertyChanged += OnModelChanged;
                _ = _model.RefreshAsync();
            }
            Render();
        };
        // 每次显示都重读：面板是快照，设置可能被会话或其他端改过。
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible) _ = _model?.RefreshAsync();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Render();

    private void Render()
    {
        _body.Children.Clear();
        if (_model is not { } model) return;
        var manifest = model.Manifest;

        var about = new List<Control>
        {
            SettingsLayout.Row(manifest.Description.Length > 0 ? manifest.Description : manifest.Name,
                $"{manifest.Id} · v{manifest.Version} · {manifest.Author}", null, "PuzzlePiece"),
        };
        if (manifest.Permissions.Count > 0)
            about.Add(SettingsLayout.Row("权限", string.Join("\n", manifest.Permissions), null));
        if (manifest.Requires.Count > 0)
            about.Add(SettingsLayout.Row("依赖", string.Join("、", manifest.Requires), null));
        _body.Children.Add(SettingsLayout.Group(about.ToArray()));

        if (model.Status is { Length: > 0 } status)
            _body.Children.Add(SettingsLayout.Note(status, warning: model.StatusIsError));
        if (model.Detail?.HostError is { Length: > 0 } hostError)
            _body.Children.Add(SettingsLayout.Note(hostError, warning: true));
        if (model.Detail is not { } detail) return;

        foreach (var section in detail.Sections)
        {
            _body.Children.Add(SettingsLayout.GroupHeader(section.Title));
            _body.Children.Add(SettingsLayout.Group(section.Fields.Select(field => FieldRow(model, field)).ToArray()));
        }
        foreach (var panel in detail.Panels)
        {
            _body.Children.Add(SettingsLayout.GroupHeader(panel.Title));
            var rows = new List<Control>();
            foreach (var metric in panel.Metrics)
            {
                var value = new TextBlock { Text = metric.Value, VerticalAlignment = VerticalAlignment.Center };
                value.Classes.Add("mono");
                rows.Add(SettingsLayout.Row(metric.Label, null, value));
            }
            foreach (var line in panel.Rows)
                rows.Add(SettingsLayout.Row(line, null, null));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var action in panel.Actions)
            {
                var button = new Button { Content = action.Label };
                AutomationProperties.SetAutomationId(button, $"extension-action-{panel.PanelId}-{action.Id}");
                button.Click += (_, _) => _ = model.RunAsync(action);
                actions.Children.Add(button);
            }
            var refresh = new Button { Content = "刷新" };
            AutomationProperties.SetAutomationId(refresh, $"extension-panel-refresh-{panel.PanelId}");
            refresh.Click += (_, _) => _ = model.RefreshAsync();
            actions.Children.Add(refresh);
            rows.Add(SettingsLayout.Row("操作", null, actions));
            _body.Children.Add(SettingsLayout.Group(rows.ToArray()));
        }
    }

    private static Border FieldRow(ExtensionDetailViewModel model, ExtensionDetailField field)
    {
        var automationId = $"extension-setting-{field.Namespace}-{field.Key}";
        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
            {
                var toggle = new ToggleSwitch { OnContent = "", OffContent = "", IsChecked = ExtensionDetailViewModel.IsTruthy(field.Value) };
                AutomationProperties.SetAutomationId(toggle, automationId);
                toggle.IsCheckedChanged += (_, _) => _ = model.WriteAsync(field, toggle.IsChecked == true ? "true" : "false");
                return SettingsLayout.ToggleRow(field.Label, null, toggle);
            }
            case ExtensionSettingKind.Choice:
            {
                var combo = new ComboBox { ItemsSource = field.Choices, SelectedItem = field.Choices.FirstOrDefault(c => c == field.Value), MinWidth = 160 };
                AutomationProperties.SetAutomationId(combo, automationId);
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedItem is string choice && choice != field.Value) _ = model.WriteAsync(field, choice);
                };
                return SettingsLayout.Row(field.Label, null, combo);
            }
            case ExtensionSettingKind.Number:
            {
                var box = new NumericUpDown
                {
                    MinWidth = 140,
                    Minimum = field.Min is { } min ? (decimal)min : decimal.MinValue,
                    Maximum = field.Max is { } max ? (decimal)max : decimal.MaxValue,
                    Increment = (decimal)(field.Step ?? 1),
                    Value = double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (decimal)number : null,
                };
                AutomationProperties.SetAutomationId(box, automationId);
                void Commit()
                {
                    if (box.Value is not { } value) return;
                    var text = ExtensionDetailViewModel.FormatNumber((double)value);
                    if (text != field.Value) _ = model.WriteAsync(field, text);
                }
                box.LostFocus += (_, _) => Commit();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
                return SettingsLayout.Row(field.Label, null, box);
            }
            default:
            {
                var box = new TextBox { Text = field.Value, MinWidth = 240 };
                AutomationProperties.SetAutomationId(box, automationId);
                void Commit()
                {
                    var text = box.Text ?? "";
                    if (text != field.Value) _ = model.WriteAsync(field, text);
                }
                box.LostFocus += (_, _) => Commit();
                box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Commit(); } };
                return SettingsLayout.Row(field.Label, null, box);
            }
        }
    }
}
