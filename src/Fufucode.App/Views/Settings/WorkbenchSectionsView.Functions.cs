using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

/// <summary>设置 → 会话与消息、名称、通知渠道、功能状态与配置文件。</summary>
public sealed partial class WorkbenchSectionsView
{
    private void RenderConversation(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        Group(rows, "消息",
            ToggleRow("会话头", null, s => s.ShowSessionHeader, value => vm.Change(s => s with { ShowSessionHeader = value })),
            ToggleRow("消息操作常显", null, s => s.MessageActions == "show", value => vm.Change(s => s with { MessageActions = value ? "show" : "hover" })),
            ToggleRow("逐轮变更摘要", null, s => s.ShowChangeSummary, value => vm.Change(s => s with { ShowChangeSummary = value })),
            ToggleRow("逐轮生成产物", null, s => s.ShowArtifactSummary, value => vm.Change(s => s with { ShowArtifactSummary = value })));
        Group(rows, "头像与名称",
            ToggleRow("头像", null, s => s.ShowAvatars, value => vm.Change(s => s with { ShowAvatars = value })),
            ToggleRow("用户名称", null, s => s.ShowUserNames, value => vm.Change(s => s with { ShowUserNames = value })),
            ToggleRow("助手名称", null, s => s.ShowAssistantNames, value => vm.Change(s => s with { ShowAssistantNames = value })),
            ToggleRow("消息时间", null, s => s.ShowMessageTimes, value => vm.Change(s => s with { ShowMessageTimes = value })));
        Group(rows, "输入区",
            ChoiceRow(vm, "输入区宽度", null, ["全宽", "跟随阅读宽度", "沉浸式"],
                s => s.Composer, (s, v) => s with { Composer = v }, "Edit", "wide", "reading", "hidden"));
    }

    private void RenderNames(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        Group(rows, "显示名称",
            TextRow(vm, "用户称呼", null, s => s.UserName, (s, v) => s with { UserName = v }),
            TextRow(vm, "助手名称", null, s => s.AssistantName, (s, v) => s with { AssistantName = v }));
        Group(rows, "会话命名",
            ChoiceRow(vm, "自动取名", null, ["子代理取名", "截取首条消息"], s => s.SessionNaming,
                (s, v) => s with { SessionNaming = v }, "Edit", "subagent", "mechanical"),
            ToggleRow("把名称偏好发送给模型", null, s => s.UseNamesInPrompt, value => vm.Change(s => s with { UseNamesInPrompt = value })));
    }

    private void RenderFloating(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        if (_delivery is not { } delivery)
        {
            Group(rows, "通知提示", SettingsLayout.Row("通知提示尚未就绪", null, null));
            return;
        }
        Group(rows, "提醒渠道",
            HostToggleRow("应用内提示", null, () => delivery.DeliversToToast, value => delivery.DeliversToToast = value),
            HostToggleRow("通知页提示", null, () => delivery.DeliversToPage, value => delivery.DeliversToPage = value),
            HostToggleRow("Windows 系统通知", delivery.WindowsDeliveryStatus, () => delivery.DeliversToWindows, value => delivery.DeliversToWindows = value));
        rows.Children.Add(SettingsLayout.Note(delivery.DeliverySummary));
        if (delivery.SaveError is { } error) rows.Children.Add(SettingsLayout.Note("提醒设置未保存：" + error, warning: true));
    }

    private void RenderFeatureStatus(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        var status = vm.StatusOf(Page);
        var badge = new Border { VerticalAlignment = VerticalAlignment.Center };
        badge.Classes.Add("badge");
        badge.Child = new TextBlock { Text = status.State, Classes = { "caption" } };

        Group(rows, "运行状态",
            SettingsLayout.Row("当前状态", status.Detail, badge, IconForFeature(Page)));

        if (!string.IsNullOrWhiteSpace(status.ActionLabel))
        {
            Group(rows, "打开功能",
                SettingsLayout.ChevronRow(status.ActionLabel!, null, () =>
                {
                    if (status.ActionId is { Length: > 0 } action) ActionRequested?.Invoke(action);
                    else if (status.PageId is { Length: > 0 } page) PageRequested?.Invoke(page);
                }, IconForFeature(Page)));
        }

        Group(rows, "配置位置",
            SettingsLayout.ChevronRow("扩展管理", null, () => PageRequested?.Invoke("marketplace"), "PuzzlePiece"),
            SettingsLayout.ChevronRow("工作台模块", null, () => PageRequested?.Invoke("modules"), "AppsList"));
    }

    private static string IconForFeature(string pageId) => pageId switch
    {
        "terminal" => "Terminal",
        "files" => "Folder",
        "automation" => "Automation",
        _ => "Info",
    };

    private void RenderConfig(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        Group(rows, "",
            SettingsLayout.Row("当前范围", vm.ScopePath, TextButton(vm.HasProject ? (vm.ProjectScope ? "改到全局" : "改到此项目覆盖") : "无项目", () => vm.ProjectScope = !vm.ProjectScope), "Folder"),
            SettingsLayout.Row("撤销与重做", null, IconButtons(
                ("ArrowUndo", "撤销 UI 配置", vm.Undo), ("ArrowRedo", "重做 UI 配置", vm.Redo))),
            SettingsLayout.Row("导入与导出", null, IconButtons(
                ("ArrowUpload", "导入配置 JSON 文件", () => _ = ImportAsync(vm)),
                ("ArrowDownload", "导出配置 JSON 文件", () => _ = ExportAsync(vm)),
                ("ArrowClockwise", "从文件重新加载", vm.Reload))),
            SettingsLayout.Row("重置", null, ResetControls(vm)));

        var json = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 240, MaxHeight = 420,
            [!TextBox.FontFamilyProperty] = new DynamicResourceExtension("AppMonoFont"),
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 8),
        };
        json.Bind(TextBox.TextProperty, new Binding(nameof(vm.Json)) { Mode = BindingMode.TwoWay });
        rows.Children.Add(SettingsLayout.GroupHeader("JSON"));
        var apply = new Button { Content = "应用 JSON", HorizontalAlignment = HorizontalAlignment.Left };
        apply.Click += (_, _) => vm.ApplyJson();
        var copy = new Button { Content = "复制", Margin = new Thickness(8, 0, 0, 0) };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(vm.Json);
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), Children = { apply, copy } };
        var card = new Border { Child = new StackPanel { Children = { json, actions } } };
        card.Classes.Add("settingsPanel");
        rows.Children.Add(card);
    }

    private Control ResetControls(WorkbenchCustomizationViewModel vm)
    {
        var resetScope = new ComboBox
        {
            MinWidth = 150, Margin = new Thickness(0, 0, 8, 0), SelectedIndex = -1,
            PlaceholderText = "选择范围", VerticalAlignment = VerticalAlignment.Center,
        };
        resetScope.Items.Add(new ComboBoxItem { Content = "仅恢复布局" });
        resetScope.Items.Add(new ComboBoxItem { Content = "恢复全部默认设置" });
        var reset = new Button { Content = "执行", MinWidth = 72, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(reset, "settings-reset-apply");
        resetScope.SelectionChanged += (_, _) => reset.Content = resetScope.SelectedIndex switch { 1 => "恢复全部", 0 => "恢复布局", _ => "执行" };
        reset.Click += async (_, _) =>
        {
            if (resetScope.SelectedIndex == 0) { vm.ResetLayout(); vm.Status = "已恢复默认布局"; return; }
            if (resetScope.SelectedIndex != 1) { vm.Status = "请选择重置范围"; return; }
            await ConfirmResetAsync(vm, reset);
        };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { resetScope, reset } };
    }

    private async Task ConfirmResetAsync(WorkbenchCustomizationViewModel vm, Control returnFocus)
    {
        var yes = new Button { Content = "恢复全部默认设置", Classes = { "accent" } };
        var no = new Button { Content = "取消" };
        AutomationProperties.SetAutomationId(no, "settings-reset-cancel");
        var dialog = new Window
        {
            Title = "恢复全部默认设置", Width = 420, Height = 170, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "确认重置全部界面设置与布局？", TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } },
                },
            },
        };
        dialog.Opened += (_, _) => no.Focus();
        no.Click += (_, _) => { vm.Status = "已取消"; dialog.Close(); };
        yes.Click += (_, _) => { vm.Reset(); vm.Status = "已恢复全部默认设置"; dialog.Close(); };
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            vm.Status = "已取消"; dialog.Close(); e.Handled = true;
        };
        try
        {
            if (TopLevel.GetTopLevel(this) is Window parent) await SkinDialog.ShowAsync(dialog, parent);
            else dialog.Show();
        }
        catch (InvalidOperationException) { return; }
        returnFocus.Focus();
    }

    private async Task ImportAsync(WorkbenchCustomizationViewModel vm)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this); if (top is null) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "导入 UI 配置", FileTypeFilter = [new("JSON") { Patterns = ["*.json"] }] });
            if (files.Count == 0) return;
            using var stream = await files[0].OpenReadAsync(); using var reader = new StreamReader(stream);
            vm.Json = await reader.ReadToEndAsync(); vm.ApplyJson();
        }
        catch (Exception error) { vm.Json = ""; WorkbenchErrors.Report(this, error); }
    }

    private async Task ExportAsync(WorkbenchCustomizationViewModel vm)
    {
        try
        {
            var top = TopLevel.GetTopLevel(this); if (top is null) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "导出 UI 配置", SuggestedFileName = "fufucode-ui.json", DefaultExtension = "json" });
            if (file is null) return;
            using var stream = await file.OpenWriteAsync(); stream.SetLength(0); using var writer = new StreamWriter(stream);
            await writer.WriteAsync(vm.Json);
        }
        catch (Exception error) { WorkbenchErrors.Report(this, error); }
    }
}
