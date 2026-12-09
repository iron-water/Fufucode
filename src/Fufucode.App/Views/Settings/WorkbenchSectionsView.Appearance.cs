using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Fufucode.App.Infrastructure;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

/// <summary>设置 → 外观、前端功能排布与辅助栏。</summary>
public sealed partial class WorkbenchSectionsView
{
    private void RenderAppearance(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        Group(rows, "主题与风格",
            ChoiceRow(vm, "主题", null, ["跟随系统", "浅色", "深色"], s => s.Theme, (s, v) => s with { Theme = v }, "Color", "system", "light", "dark"),
            CustomChoiceRow("预设", null, ["标准", "紧凑", "阅读"], PresetOf, value => vm.Preset(value), "ArrowClockwise", "standard", "compact", "reading"));

        Group(rows, "主题色与强调色",
            ToggleRow("跟随系统主题色", null, s => s.Accent == "system",
                value => vm.Change(s => s with { Accent = value ? "system" : Hex(s.EffectiveAccent) })),
            ColorPickerRow(vm, "自定义主题色", null,
                s => s.Accent == "system" ? Hex(s.EffectiveAccent) : s.Accent,
                (s, value) => s with { Accent = value }),
            EmphasisPickerRow(vm));

        var baseGroupStart = rows.Children.Count;
        Group(rows, "底色（Fluent 暗色）",
            CustomChoiceRow("窗口底色", null,
                WorkbenchAppearance.BaseBackgroundLabels.ToArray(), s => s.BaseBackground,
                value => vm.Change(s => s with { BaseBackground = value }), "Color",
                WorkbenchAppearance.BaseBackgroundChoices.ToArray()),
            CustomChoiceRow("一般栏", null,
                WorkbenchAppearance.BaseBarLabels.ToArray(), s => s.BaseBar,
                value => vm.Change(s => s with { BaseBar = value }), "Color",
                WorkbenchAppearance.BaseBarChoices.ToArray()),
            CustomChoiceRow("高亮", null,
                WorkbenchAppearance.BaseHighlightLabels.ToArray(), s => s.BaseHighlight,
                value => vm.Change(s => s with { BaseHighlight = value }), "Color",
                WorkbenchAppearance.BaseHighlightChoices.ToArray()));
        var baseGroup = rows.Children.Skip(baseGroupStart).ToArray();
        _bindings.Add(current =>
        {
            var dark = current.Theme switch
            {
                "light" => false,
                "dark" => true,
                _ => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark,
            };
            foreach (var control in baseGroup) control.IsVisible = dark;
        });

        Group(rows, "字体与密度",
            FontRow(vm, "英文字体", AppTypography.EnglishChoices,
                s => s.EnglishFont, (s, v) => s with { EnglishFont = v }, "appearance-english-font"),
            FontRow(vm, "中文字体", AppTypography.ChineseChoices,
                s => s.ChineseFont, (s, v) => s with { ChineseFont = v }, "appearance-chinese-font"),
            ChoiceRow(vm, "字号", null, ["11", "12", "13", "14", "16", "18", "20", "24"],
                s => ((int)Math.Round(s.FontSize)).ToString(), (s, v) => s with { FontSize = double.Parse(v) }, "Document", "11", "12", "13", "14", "16", "18", "20", "24"),
            ChoiceRow(vm, "密度", null, ["紧凑", "舒适", "宽松"], s => s.Density, (s, v) => s with { Density = v }, "AppsList", "compact", "cozy", "airy"),
            ChoiceRow(vm, "圆角", null, ["无", "中", "大"], s => s.Radius, (s, v) => s with { Radius = v }, "PanelRight", "none", "mid", "high"),
            ChoiceRow(vm, "阅读宽度", null, ["窄", "标准", "宽", "自由"], s => s.ReadingWidth, (s, v) => s with { ReadingWidth = v }, "Document", "narrow", "standard", "wide", "free"));

        var arrangeEntry = SettingsLayout.ChevronRow("前端功能排布", null,
            () => PageRequested?.Invoke("appearance.arrange"), "PanelLeft");
        rows.Children.Add(SettingsLayout.Group(arrangeEntry));
    }

    private void RenderArrangement(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        Group(rows, "区域显隐",
            ToggleRow("左侧边栏", null, _ => true, visible => vm.SetZoneVisible(DockZone.Left, visible), () => !vm.Layout.Hidden[DockZone.Left]),
            ToggleRow("右侧边栏", null, _ => true, visible => vm.SetZoneVisible(DockZone.Right, visible), () => !vm.Layout.Hidden[DockZone.Right]),
            ToggleRow("底部面板", null, _ => true, visible => vm.SetZoneVisible(DockZone.Bottom, visible), () => !vm.Layout.Hidden[DockZone.Bottom]),
            ToggleRow("底部状态栏", null, s => s.ShowStatusBar, value => vm.Change(s => s with { ShowStatusBar = value })));

        var pageRows = vm.Pages
            .GroupBy(page => page.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(page => (Control)CustomChoiceRow(page.Title, null,
                ["左停靠区", "右停靠区", "底停靠区", "隐藏"],
                s => s.LayoutPageZone(page.Id),
                value => MovePage(vm, page.Id, value), null, "0", "1", "2", "3"))
            .ToList();
        pageRows.Add(ActionRow("恢复默认布局", null, "恢复",
            () => { vm.ResetLayout(); vm.Status = "已恢复默认布局"; }, "settings-layout-reset"));
        Group(rows, "页面位置", pageRows.ToArray());

        var auxEntry = SettingsLayout.ChevronRow("辅助栏", null,
            () => PageRequested?.Invoke("appearance.arrange.aux"), "AppsList");
        rows.Children.Add(SettingsLayout.Group(auxEntry));

        var entryRows = vm.Actions.Select(action => PlacementRow(vm, action)).Cast<Control>().ToArray();
        var entryBody = SettingsLayout.Group(entryRows);
        rows.Children.Add(SettingsLayout.CollapsibleGroupHeader("入口位置", entryBody, entryRows.Length, _firstGroup));
        _firstGroup = false;
        rows.Children.Add(entryBody);
    }

    private void RenderAuxiliary(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        var choices = new[] { "左辅助", "右辅助", "不显示" };
        var values = new[] { UiActionPosition.MenuLeft, UiActionPosition.MenuRight, UiActionPosition.Hidden };
        var groups = vm.Actions
            .Where(action => IsAuxiliaryCandidate(vm, action))
            .GroupBy(action => action.Group)
            .OrderBy(group => group.Key, StringComparer.CurrentCulture);

        foreach (var group in groups)
        {
            var groupRows = group.Select(action => (Control)AuxRow(vm, action, choices, values)).ToArray();
            Group(rows, group.Key, groupRows);
        }
    }

    private static bool IsAuxiliaryCandidate(WorkbenchCustomizationViewModel vm, AppActionDefinition action)
    {
        if (action.Id.StartsWith("edit.", StringComparison.Ordinal)) return false;
        if (action.Id.StartsWith("status.", StringComparison.Ordinal)) return false;
        var placement = vm.Current.Actions.GetValueOrDefault(action.Id) ?? WorkbenchActionDefaults.Placement(action.Id);
        return placement.Position is UiActionPosition.MenuLeft or UiActionPosition.MenuRight;
    }

    private Control AuxRow(WorkbenchCustomizationViewModel vm, AppActionDefinition action, string[] choices, UiActionPosition[] values)
    {
        var combo = new ComboBox
        {
            ItemsSource = choices, MinWidth = 110, MaxWidth = 110,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var applying = false;
        combo.SelectionChanged += (_, _) =>
        {
            if (_refreshing || applying || combo.SelectedIndex < 0) return;
            applying = true;
            try
            {
                var placement = vm.Current.Actions.GetValueOrDefault(action.Id) ?? WorkbenchActionDefaults.Placement(action.Id);
                vm.SetPlacement(action.Id, values[combo.SelectedIndex], placement.Order);
            }
            finally { applying = false; }
        };
        _bindings.Add(current =>
        {
            var placement = current.Actions.GetValueOrDefault(action.Id) ?? WorkbenchActionDefaults.Placement(action.Id);
            var index = Math.Max(0, Array.IndexOf(values, placement.Position));
            applying = true;
            try { if (combo.SelectedIndex != index) combo.SelectedIndex = index; }
            finally { applying = false; }
        });
        var row = SettingsLayout.Row(action.Title, null, combo, WorkbenchActionDefaults.Icon(action.Id));
        if (WorkbenchActionDefaults.SubMenu(action.Id) is { } parent)
            AutomationProperties.SetHelpText(row, parent);
        return row;
    }

    private Control PlacementRow(WorkbenchCustomizationViewModel vm, AppActionDefinition action)
    {
        var positions = Enum.GetValues<UiActionPosition>();
        var titles = positions.Select(WorkbenchActionDefaults.PositionTitle).ToArray();
        var selector = new ComboBox { ItemsSource = titles, MinWidth = 125, MaxWidth = 180, VerticalAlignment = VerticalAlignment.Center };
        var order = new NumericUpDown { Minimum = -1000, Maximum = 1000, Width = 80, FormatString = "0", VerticalAlignment = VerticalAlignment.Center };
        var applying = false;
        void Apply()
        {
            if (_refreshing || applying || selector.SelectedIndex < 0) return;
            applying = true;
            try { vm.SetPlacement(action.Id, positions[selector.SelectedIndex], (int)(order.Value ?? 0)); }
            finally { applying = false; }
        }
        selector.SelectionChanged += (_, _) => Apply();
        order.ValueChanged += (_, _) => Apply();
        _bindings.Add(current =>
        {
            var placement = current.Actions.GetValueOrDefault(action.Id) ?? WorkbenchActionDefaults.Placement(action.Id);
            applying = true;
            try
            {
                var index = Array.IndexOf(positions, placement.Position);
                if (selector.SelectedIndex != index) selector.SelectedIndex = index;
                if ((int)(order.Value ?? 0) != placement.Order) order.Value = placement.Order;
            }
            finally { applying = false; }
        });
        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { selector, order } };
        return SettingsLayout.Row(action.Title, null, host, WorkbenchActionDefaults.Icon(action.Id));
    }

    private static void MovePage(WorkbenchCustomizationViewModel vm, string pageId, string value)
        => vm.EditLayout(l =>
        {
            if (value == "3") { l.PinnedPages.Remove(pageId); l.Close(pageId); }
            else l.Move(pageId, (DockZone)int.Parse(value));
        });

    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string PresetOf(WorkbenchAppearance s) =>
        s.Density == "compact" && s.Radius == "none" ? "compact"
        : s.Density == "airy" && s.ReadingWidth == "narrow" ? "reading" : "standard";
}
