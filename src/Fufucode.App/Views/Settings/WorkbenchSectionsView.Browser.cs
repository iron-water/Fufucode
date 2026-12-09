using System;
using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Fufucode.App.Features.Plugins;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

/// <summary>设置 → 浏览器（内置浏览器按平台可用性门控，外部浏览器控制桥跨平台可用）。</summary>
public sealed partial class WorkbenchSectionsView
{
    private void RenderBrowserSettings(WorkbenchCustomizationViewModel vm, StackPanel rows)
    {
        var browser = _browserSettings;
        if (browser is null)
        {
            Group(rows, "浏览器", SettingsLayout.Row("浏览器设置尚未就绪", null, null));
            return;
        }

        if (BuiltInBrowserSupport.IsSupportedOnCurrentOs)
        {
            Group(rows, "",
                HostToggleRow("让智能体控制内置浏览器", null,
                    () => browser.BrowserUseEnabled, value => browser.BrowserUseEnabled = value, "Globe"));

            Group(rows, "常规",
                HostChoiceRow("网页链接打开位置", null, ["内置浏览器", "系统默认浏览器"],
                    () => browser.WebUrlOpenTargetIndex, v => browser.WebUrlOpenTargetIndex = v, "Globe"),
                HostChoiceRow("本地文件打开位置", null, ["内置浏览器", "系统默认浏览器"],
                    () => browser.LocalUrlOpenTargetIndex, v => browser.LocalUrlOpenTargetIndex = v, "Document"),
                HostToggleRow("显示完整网址", null, () => browser.ShowFullUrl, value => browser.ShowFullUrl = value, "Search"),
                HostChoiceRow("截图策略", null, ["始终包含", "询问", "从不"],
                    () => browser.ScreenshotModeIndex, v => browser.ScreenshotModeIndex = v, "Document"),
                HostTextFieldRow("搜索地址模板", null, () => browser.SearchUrlTemplate, v => browser.SearchUrlTemplate = v),
                HostTextFieldRow("页面 User-Agent", null, () => browser.UserAgent, v => browser.UserAgent = v),
                HostToggleRow("表单自动填充", null, () => browser.EnableAutofill, value => browser.EnableAutofill = value, "Person"),
                HostToggleRow("密码自动保存", null, () => browser.EnablePasswordAutosave, value => browser.EnablePasswordAutosave = value, "Key"),
                HostToggleRow("标注时附带区域截图", null, () => browser.AnnotationIncludeScreenshot, value => browser.AnnotationIncludeScreenshot = value, "ArrowDownload"),
                BuildBrowserClearRow(browser),
                BuildBrowserHistoryRow(browser));

            Group(rows, "内存与后台",
                HostTextFieldRow("WebView2 内存预算 (MB)", null,
                    () => browser.BrowserMemoryBudgetMb.ToString(), value => { if (int.TryParse(value, out var mb)) browser.BrowserMemoryBudgetMb = mb; }),
                HostTextFieldRow("热页签上限", null,
                    () => browser.BrowserHotTabLimit.ToString(), value => { if (int.TryParse(value, out var count)) browser.BrowserHotTabLimit = count; }),
                HostTextFieldRow("后台挂起（分钟）", null,
                    () => browser.BrowserBackgroundSuspendMinutes.ToString(), value => { if (int.TryParse(value, out var minutes)) browser.BrowserBackgroundSuspendMinutes = minutes; }),
                HostTextFieldRow("后台丢弃（分钟）", null,
                    () => browser.BrowserBackgroundDiscardMinutes.ToString(), value => { if (int.TryParse(value, out var minutes)) browser.BrowserBackgroundDiscardMinutes = minutes; }),
                HostTextFieldRow("后台全部丢弃（分钟）", null,
                    () => browser.BrowserBackgroundDiscardAllMinutes.ToString(), value => { if (int.TryParse(value, out var minutes)) browser.BrowserBackgroundDiscardAllMinutes = minutes; }));

            Group(rows, "下载",
                HostTextFieldRow("默认下载位置", null, () => browser.DefaultDownloadDirectory, v => browser.DefaultDownloadDirectory = v),
                HostToggleRow("下载前询问保存位置", null, () => browser.PromptDownloadLocation, value => browser.PromptDownloadLocation = value, "ArrowDownload"),
                HostToggleRow("记录下载历史", null, () => browser.DownloadHistoryEnabled, value => browser.DownloadHistoryEnabled = value, "History"),
                BuildBrowserDownloadHistoryRow(browser));

            Group(rows, "权限与智能体控制",
                HostToggleRow("启用站点工具（WebMCP）", null, () => browser.EnableSiteTools, value => browser.EnableSiteTools = value, "PuzzlePiece"),
                HostChoiceRow("智能体浏览权限", null, ["需要批准", "始终允许", "禁止访问"],
                    () => browser.DefaultBrowsePermissionIndex, v => browser.DefaultBrowsePermissionIndex = v, "ShieldCheckmark"),
                HostChoiceRow("智能体下载权限", null, ["需要批准", "始终允许", "禁止下载"],
                    () => browser.DefaultDownloadPermissionIndex, v => browser.DefaultDownloadPermissionIndex = v, "ArrowDownload"),
                BuildBrowserSitesRow(browser),
                SettingsLayout.Note("扩展目录：" + browser.ExtensionsDirectory));

            Group(rows, "开发者模式", BuildCdpRow(vm));
        }

        Group(rows, "设备自带浏览器扩展",
            HostToggleRow("启用外部浏览器控制桥", null, () => browser.ExternalBrowserEnabled, value => browser.ExternalBrowserEnabled = value, "PuzzlePiece"),
            HostTextFieldRow("扩展端口", null,
                () => browser.ExternalBrowserPort.ToString(), value => { if (int.TryParse(value, out var port)) browser.ExternalBrowserPort = port; }),
            HostTextFieldRow("配对 PIN", null, () => browser.ExternalBrowserPin, value => browser.ExternalBrowserPin = value),
            BuildExternalBrowserStatusRow(browser));

        if (browser.HasLoadError)
            rows.Children.Add(SettingsLayout.Note("browser-settings.json 加载失败：" + browser.LoadError, warning: true));
        if (!string.IsNullOrWhiteSpace(browser.Status))
            rows.Children.Add(SettingsLayout.Note(browser.Status));
        rows.Children.Add(SettingsLayout.Note("配置文件：" + browser.SettingsPath));
    }

    private Control BuildCdpRow(WorkbenchCustomizationViewModel vm)
    {
        var browser = _browserSettings;
        var toggle = new ToggleSwitch
        {
            OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center, IsEnabled = false,
        };
        AutomationProperties.SetAutomationId(toggle, "settings-browser-cdp-toggle");
        var applying = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_refreshing || applying || !toggle.IsEnabled || browser is null) return;
            applying = true;
            try { browser.EnableFullCdpAccess = toggle.IsChecked == true; }
            finally { applying = false; }
        };

        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 20 };
        state.Classes.Add("settingsRowDesc");
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        note.Classes.Add("settingsRowDesc");
        AutomationProperties.SetAutomationId(note, "settings-browser-cdp-note");

        void Sync()
        {
            var enabled = PluginAccess.AdvancedControlEnabled(vm);
            toggle.IsEnabled = enabled;
            applying = true;
            try { toggle.IsChecked = enabled && (browser?.EnableFullCdpAccess == true); }
            finally { applying = false; }
            state.Text = enabled ? (browser?.EnableFullCdpAccess == true ? "开" : "关") : "不可用";
            note.Text = PluginAccess.Status(vm);
            note.IsVisible = !enabled;
        }

        _bindings.Add(_ => Sync());
        Sync();

        var host = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        host.Children.Add(state);
        host.Children.Add(toggle);
        var layout = new StackPanel();
        layout.Children.Add(SettingsLayout.Row("启用完整 CDP 访问权限 (Chrome DevTools Protocol)", null, host));
        layout.Children.Add(note);
        return layout;
    }

    private Control BuildBrowserClearRow(BrowserSettingsViewModel browser)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        status.Classes.Add("settingsRowDesc");
        AutomationProperties.SetAutomationId(status, "browser-clear-status");
        void UpdateStatus()
        {
            status.Text = browser.ClearDataStatus;
            status.IsVisible = browser.HasClearDataStatus;
        }
        void Add(string text, Action action, string automationId)
        {
            var button = new Button { Content = text, Padding = new Thickness(10, 4), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (_, _) => { action(); UpdateStatus(); };
            panel.Children.Add(button);
        }
        Add("缓存", browser.ClearCache, "browser-clear-cache");
        Add("Cookie", browser.ClearCookies, "browser-clear-cookies");
        Add("网站数据", browser.ClearSiteData, "browser-clear-sitedata");
        Add("全部", browser.ClearAll, "browser-clear-all");
        _bindings.Add(_ => UpdateStatus());
        UpdateStatus();

        var layout = new StackPanel();
        layout.Children.Add(SettingsLayout.Row("清除浏览数据", null, panel, "History"));
        layout.Children.Add(status);
        return layout;
    }

    private Control BuildBrowserHistoryRow(BrowserSettingsViewModel browser)
    {
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        summary.Classes.Add("settingsRowDesc");
        AutomationProperties.SetAutomationId(summary, "browser-history-status");

        var host = new StackPanel { Spacing = 4 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var refresh = new Button { Content = "刷新", Padding = new Thickness(10, 4) };
        AutomationProperties.SetAutomationId(refresh, "browser-history-refresh");
        refresh.Click += (_, _) => { browser.RefreshDownloadHistory(); Update(); };
        var forget = new Button { Content = "清理失效条目", Padding = new Thickness(10, 4) };
        AutomationProperties.SetAutomationId(forget, "browser-history-prune");
        forget.Click += (_, _) => { browser.RefreshDownloadHistory(); Update(); };
        buttons.Children.Add(refresh); buttons.Children.Add(forget);
        host.Children.Add(buttons);
        host.Children.Add(summary);

        void Update() => summary.Text = browser.DownloadHistoryStatus;
        _bindings.Add(_ => Update());
        Update();
        return SettingsLayout.Row("浏览历史管理", null, host, "History");
    }

    private Control BuildBrowserSitesRow(BrowserSettingsViewModel browser)
    {
        var editor = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 64, MaxHeight = 140,
            Width = 260, MaxWidth = 320, VerticalAlignment = VerticalAlignment.Center,
            PlaceholderText = "example.com = approval",
        };
        AutomationProperties.SetAutomationId(editor, "browser-site-allowlist");
        editor.LostFocus += (_, _) => Commit();
        editor.KeyDown += (_, e) => { if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return; Commit(); e.Handled = true; };
        void Commit()
        {
            var value = editor.Text ?? "";
            if (string.Equals(value, browser.AllowedSitesText, StringComparison.Ordinal)) return;
            browser.AllowedSitesText = value;
        }
        _bindings.Add(_ => { if (!editor.IsFocused) editor.Text = browser.AllowedSitesText; });
        return SettingsLayout.Row("智能体网站白名单与权限例外", null, editor, "ShieldCheckmark");
    }

    private Control BuildExternalBrowserStatusRow(BrowserSettingsViewModel browser)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        status.Classes.Add("settingsRowDesc");
        var path = new TextBlock { TextWrapping = TextWrapping.Wrap };
        path.Classes.Add("settingsRowDesc");
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap };
        details.Classes.Add("settingsRowDesc");
        var open = new Button { Content = "打开扩展目录" };
        AutomationProperties.SetAutomationId(open, "external-browser-open-extension");
        open.Click += (_, _) =>
        {
            var directory = browser.ExternalBrowserExtensionPath;
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        };
        var copy = new Button { Content = "复制配对信息" };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            var text = $"Fufucode 外部浏览器扩展\n端口：{browser.ExternalBrowserActualPort}\nPIN：{browser.ExternalBrowserPin}\n扩展目录：{browser.ExternalBrowserExtensionPath}";
            try { await clipboard.SetTextAsync(text); }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(open);
        buttons.Children.Add(copy);
        var panel = new StackPanel { Spacing = 6, MinWidth = 260 };
        panel.Children.Add(status);
        panel.Children.Add(path);
        panel.Children.Add(details);
        panel.Children.Add(buttons);

        void Sync()
        {
            status.Text = browser.ExternalBrowserStatus;
            path.Text = "扩展目录：" + (string.IsNullOrWhiteSpace(browser.ExternalBrowserExtensionPath)
                ? "未生成"
                : browser.ExternalBrowserExtensionPath);
            open.IsEnabled = !string.IsNullOrWhiteSpace(browser.ExternalBrowserExtensionPath) &&
                             Directory.Exists(browser.ExternalBrowserExtensionPath);
            var browserName = string.IsNullOrWhiteSpace(browser.ExternalBrowserName) ? "未识别浏览器" : browser.ExternalBrowserName;
            var page = string.IsNullOrWhiteSpace(browser.ExternalBrowserActiveUrl) ? "无活动页面" : browser.ExternalBrowserActiveUrl;
            var capabilities = string.IsNullOrWhiteSpace(browser.ExternalBrowserCapabilities) ? "未上报" : browser.ExternalBrowserCapabilities;
            details.Text = $"{browserName} · {browser.ExternalBrowserTabCount} 个标签页\n当前页：{page}\n能力：{capabilities}";
        }
        browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(browser.ExternalBrowserStatus) or nameof(browser.ExternalBrowserConnected) or
                nameof(browser.ExternalBrowserActualPort) or nameof(browser.ExternalBrowserExtensionPath) or
                nameof(browser.ExternalBrowserName) or nameof(browser.ExternalBrowserActiveUrl) or
                nameof(browser.ExternalBrowserTabCount) or nameof(browser.ExternalBrowserCapabilities))
                Sync();
        };
        Sync();
        return SettingsLayout.Row("扩展连接状态", null, panel, "PuzzlePiece");
    }

    private Control BuildBrowserDownloadHistoryRow(BrowserSettingsViewModel browser)
    {
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        count.Classes.Add("settingsRowDesc");
        AutomationProperties.SetAutomationId(count, "browser-download-history");
        _bindings.Add(_ =>
        {
            browser.RefreshDownloadHistory();
            count.Text = browser.DownloadHistoryStatus;
        });
        return SettingsLayout.Row("下载历史记录", null, count, "ArrowDownload");
    }
}
