using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Abstractions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.Library;
using Fufucode.App.Features.Plugins;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Fufucode.App.Views;

/// <summary>内建模块（浏览器、资料库）的启停与按项目保存的模块偏好。</summary>
internal sealed class BuiltInModules(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal string ModulePreferenceKey() => "workbench:modules:v1:" + _shell.LayoutContext;

    internal void ApplyBrowserModuleState(bool enabled)
    {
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
            new WorkbenchModulePreferences(BrowserEnabled: _shell.WorkbenchPages.ContainsKey("browser"),
                BrowserState: _shell.BrowserPageState,
                LibraryEnabled: _shell.WorkbenchPages.ContainsKey("library"),
                LocalReviewEnabled: _shell.WorkbenchPages.ContainsKey("local-review"),
                AutomationEnabled: false, AutomationDatabase: null).Serialize());
    }

    internal void ApplyLibraryModuleState(bool enabled)
    {
        _shell.WorkbenchPages.SetEnabled("library", enabled, MainWindow.DetachWorkbenchControl);
        _shell.PluginPages.PruneDockLayout();
        _shell.Dock.RenderDockPages();
        _shell.Actions.RefreshCapabilities();
    }

    internal string SetLibraryModuleEnabled(bool enabled)
    {
        ApplyLibraryModuleState(enabled);
        _shell.ModulePreferencesCanWrite = true;
        if (_shell.Host is null) return (enabled ? "已启用" : "已停用") + " · 当前演示窗口";
        try { SaveModulePreferences(); return (enabled ? "已启用" : "已停用") + " · 已保存到此项目"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _shell.ViewModel?.Timeline.AddNotification("模块状态保存失败：" + error.Message);
            return "状态已变更 · 保存失败，重开后可能恢复原状态";
        }
    }
}
