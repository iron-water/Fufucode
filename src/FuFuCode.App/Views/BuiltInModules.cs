using System;
using System.IO;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Views;

namespace FuFuCode.App.Views;

/// <summary>
/// 内置浏览器（当前后端为 Windows WebView2）的平台可用性判定。
/// 目前暂不在 Linux / macOS 提供安装与启用，但并不意味着未来永久为 Windows 专属；
/// 接入跨平台 WebView 后端后可直接在此放开。
/// </summary>
internal static class BuiltInBrowserSupport
{
    internal static bool IsSupportedOnCurrentOs => OperatingSystem.IsWindows();
}

/// <summary>内建模块（内置浏览器）的启停与按项目保存的模块偏好。</summary>
internal sealed class BuiltInModules(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal string ModulePreferenceKey() => "workbench:modules:v1:" + _shell.LayoutContext;

    internal void ApplyBrowserModuleState(bool enabled)
    {
        if (!BuiltInBrowserSupport.IsSupportedOnCurrentOs)
        {
            return;
        }

        if (!enabled && _shell.WorkbenchPages.ContainsKey("browser") &&
            _shell.WorkbenchPages["browser"].Content is BrowserView oldView)
        {
            _shell.BrowserPageState = oldView.CaptureState();
            _shell.BrowserDormantZone = _shell.DockLayout.Find("browser");
        }
        _shell.WorkbenchPages.SetEnabled("browser", enabled, MainWindow.DetachWorkbenchControl);
        if (enabled && _shell.WorkbenchPages.ContainsKey("browser") &&
            _shell.WorkbenchPages["browser"].Content is BrowserView newView)
        {
            if (_shell.BrowserPageState is { } state) newView.RestoreState(state);
            _shell.Dock.OpenDockPage("browser", _shell.BrowserDormantZone ?? DockZone.Right);
        }
        _shell.PluginPages.PruneDockLayout();
        _shell.Dock.RenderDockPages();
        _shell.Actions.RefreshCapabilities();
    }

    internal string SetBrowserModuleEnabled(bool enabled)
    {
        if (!BuiltInBrowserSupport.IsSupportedOnCurrentOs)
        {
            return "当前平台暂未提供内置浏览器";
        }

        ApplyBrowserModuleState(enabled);
        _shell.ModulePreferencesCanWrite = true;
        var status = enabled ? "已启用" : "已停用";
        if (_shell.Host is null) return status + " · 当前演示窗口";
        try
        {
            SaveModulePreferences();
            return status + " · 已保存到此项目";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _shell.ViewModel?.Timeline.AddNotification("模块状态保存失败：" + error.Message);
            return status + " · 保存失败，重开后可能恢复原状态";
        }
    }

    internal void SaveModulePreferences()
    {
        if (_shell.Host is null || !_shell.ModulePreferencesCanWrite) return;
        if (_shell.WorkbenchPages.ContainsKey("browser") &&
            _shell.WorkbenchPages["browser"].Content is BrowserView browserView)
            _shell.BrowserPageState = browserView.CaptureState();
        _shell.Host.Manager.Metadata.SetPreference(ModulePreferenceKey(),
            new WorkbenchModulePreferences(
                BrowserEnabled: BuiltInBrowserSupport.IsSupportedOnCurrentOs && _shell.WorkbenchPages.ContainsKey("browser"),
                BrowserState: _shell.BrowserPageState,
                LocalReviewEnabled: _shell.WorkbenchPages.ContainsKey("local-review"),
                AutomationEnabled: false,
                AutomationDatabase: null).Serialize());
    }
}
