using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Features.Plugins;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.App.Views;

namespace FuFuCode.App.Views;

/// <summary>扩展页：挂接进程级扩展运行时，按扩展启停同步页面、动作与停靠布局。</summary>
internal sealed class PluginPagesModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    /// <summary>由扩展页自动注册的动作：pageId → actionId。纯代码贡献的页面也能进入统一动作面。</summary>
    private readonly Dictionary<string, string> _pluginPageActions = new(StringComparer.Ordinal);
    /// <summary>
    /// 在共享外壳就绪后挂接进程级扩展运行时与当前窗口的扩展页面宿主。
    /// 终端、性能监控等页面由已启用扩展贡献；浏览器、资料库、本地审查已归 App 内建。
    /// </summary>
    internal void InitializePluginPages()
    {
        var root = _shell.Browser.BrowserSettingsRoot();
        Program.PrepareExtensionRootForTesting?.Invoke(root);

        _shell.ExtensionHostState ??= AppExtensionHost.Acquire(root);
        _shell.PluginPageHost = new PluginWorkspacePageHost(_shell.WorkbenchPages,
            () => _shell.Options.Mode == AppSessionMode.Mock, _shell.ExtensionHostState);
        _shell.ChatPage.ComposerPluginHost = new Features.Plugins.PluginComposerHost(_shell.Owner);
        _shell.PluginPageHost.ComposerContributionsChanged += _shell.ChatPage.RefreshComposerPluginMenu;
        _shell.ExtensionHostState.Ui.Changed += OnUiExtensionsChanged;
        _shell.ExtensionHostState.StateChanged += OnExtensionRuntimeChanged;
        _shell.PluginPageHost.PagesChanged += OnPluginPagesChanged;

        _shell.InitializePerformance(root);
        _shell.PerfWiring?.Attach(_shell.ExtensionHostState);
        _shell.Browser.AttachBrowserBridgeToExtensionHost();
        _shell.AttachComputerCursorOverlay();

        _shell.PluginPageHost.Start(_shell.Host?.ProjectPath ?? _shell.Options.ProjectPath ?? Environment.CurrentDirectory);
        _shell.Browser.OnBrowserPluginStateChanged();
        _shell.SyncSpeechService();
        SyncTerminalPageReference();
        _shell.SyncPerformanceSettings();
        PruneDockLayout();
        _shell.RenderDockPages();
        SyncPluginPageActions();
        _shell.Customization.SetActions(_shell.Actions.Actions);
        _shell.Customization.NotifyPagesChanged();
        _shell.PerfWiring?.OnExtensionsSynced();
    }

    /// <summary>
    /// 为没有专用动作的扩展页自动生成“打开 X”动作，并移除已消失扩展的动作。
    /// 已有专用动作（terminal/perf 等）不被覆盖，保证动作语义仍由公共目录定义。
    /// </summary>
    private void SyncPluginPageActions()
    {
        if (_shell.PluginPageHost is null) return;
        var active = _shell.PluginPageHost.ActivePages.Values
            .GroupBy(page => page.PageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var (pageId, actionId) in _pluginPageActions.ToArray())
        {
            if (active.ContainsKey(pageId)) continue;
            _shell.Actions.Unregister(actionId);
            _pluginPageActions.Remove(pageId);
        }

        foreach (var page in active.Values)
        {
            if (_shell.Actions.Contains(page.PageId) || _shell.Actions.Contains("page." + page.PageId)) continue;
            var actionId = "page." + page.PageId;
            if (_pluginPageActions.Values.Contains(actionId, StringComparer.Ordinal)) continue;
            var title = _shell.WorkbenchPages.ContainsKey(page.PageId) ? _shell.WorkbenchPages[page.PageId].Title : page.PageId;
            _shell.Actions.Register(new AppActionDefinition(actionId, "打开" + title, "工作台", "",
                "打开扩展贡献的工作区页面",
                () => { _shell.OpenDockPage(page.PageId, DockZone.Right); return Task.CompletedTask; },
                () => _shell.WorkbenchPages.ContainsKey(page.PageId) ? null : "扩展页面当前不可用。",
                HideWhenUnavailable: true));
            _pluginPageActions[page.PageId] = actionId;
        }
    }

    /// <summary>扩展登记变更可能来自非 UI 线程，投影前统一切回 UI 线程。</summary>
    internal void OnUiExtensionsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => OnUiExtensionsChanged(sender, e)); return; }
        if (!_shell.IsClosed && _shell.Customization is not null) _shell.BuildActionSurfaces(_shell.Customization.Current);
    }

    internal void OnExtensionRuntimeChanged()
    {
        if (_shell.IsClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell.IsClosed) return;
            _shell.Browser.OnBrowserPluginStateChanged();
            _shell.SyncSpeechService();
            _shell.SyncPerformanceSettings();
            _shell.PerfWiring?.OnExtensionsSynced();
        });
    }

    private void OnPluginPagesChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnPluginPagesChanged); return; }
        SyncTerminalPageReference();
        _shell.SyncPerformanceSettings();
        PruneDockLayout();
        _shell.RenderDockPages();
        SyncPluginPageActions();
        _shell.Actions.RefreshCapabilities();
        _shell.ChatPage.RefreshComposerPluginMenu();
        _shell.Customization.SetActions(_shell.Actions.Actions);
        _shell.Customization.NotifyPagesChanged();
        _shell.PerfWiring?.OnExtensionsSynced();
    }

    /// <summary>解析当前终端页面并接线快捷键匹配；扩展启停时由页面变化事件重新调用。</summary>
    internal void SyncTerminalPageReference()
    {
        var next = _shell.PluginPageHost?.TryGet("terminal", out var page) == true ? page : null;
        var gained = _shell.TerminalPage is null && next is not null;
        if (!ReferenceEquals(next, _shell.TerminalPage))
        {
            if (_shell.TerminalPage is not null) _shell.TerminalPage.StateChanged -= _shell.OnPluginPageStateChanged;
            _shell.TerminalPage = next;
            _shell.TerminalPageVisible = next?.IsVisible == true;
            if (_shell.TerminalPage is not null)
            {
                _shell.TerminalPage.StateChanged += _shell.OnPluginPageStateChanged;
                _shell.TerminalPage.ShortcutMatches = (id, e) => _shell.ShortcutActions.FirstOrDefault(action => action.Id == id) is { } action &&
                    _shell.Shortcuts.Manager.EffectiveGestures(action).Any(gesture => gesture.Key == e.Key && gesture.Modifiers == e.KeyModifiers);
            }
        }
        // 默认不预置终端页签；扩展启用后才把它放进底部停靠区。
        if (gained && _shell.DockLayout.Find("terminal") is null && _shell.DockLayout.FindFloating("terminal") is null) _shell.OpenDockPage("terminal", DockZone.Bottom);
        if (_shell.Shortcuts is not null) _shell.UpdateShortcutLabels();
        _shell.Actions.RefreshCapabilities();
    }

    /// <summary>移除布局里已不存在的页面（扩展被停用），避免留下死页签或空停靠区。</summary>
    internal void PruneDockLayout()
    {
        foreach (var zone in new[] { DockZone.Left, DockZone.Right, DockZone.Bottom })
        {
            var pages = _shell.DockLayout.Pages[zone];
            pages.RemoveAll(id => !_shell.WorkbenchPages.ContainsKey(id));
            if (_shell.DockLayout.Selected[zone] is { } selected && !_shell.WorkbenchPages.ContainsKey(selected))
                _shell.DockLayout.Selected[zone] = pages.FirstOrDefault();
            if (pages.Count == 0) _shell.DockLayout.Hidden[zone] = true;
        }
        var known = _shell.WorkbenchPages.KnownPageIds.ToHashSet(StringComparer.Ordinal);
        foreach (var floating in _shell.DockLayout.Floating)
        {
            floating.Pages.RemoveAll(id => !known.Contains(id));
            if (floating.Selected is { } selected && !known.Contains(selected)) floating.Selected = floating.Pages.FirstOrDefault();
        }
        _shell.DockLayout.Floating.RemoveAll(floating => floating.Pages.Count == 0);
    }
}
