using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.Plugins;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Extensions;
using Fufucode.App.Views;

namespace Fufucode.App;

public partial class MainWindow
{
    /// <summary>由扩展页自动注册的动作：pageId → actionId。纯代码贡献的页面也能进入统一动作面。</summary>
    private readonly Dictionary<string, string> _pluginPageActions = new(StringComparer.Ordinal);
    private AppExtensionHost? _extensionHost;

    internal AppExtensionHost? ExtensionHost => _extensionHost;
    internal ExtensionRuntime? ExtensionRuntime => _extensionHost?.Runtime;
    internal ChatPage ChatPageForPlugins => _chatPage;

    /// <summary>
    /// 在共享外壳就绪后挂接进程级扩展运行时与当前窗口的扩展页面宿主。
    /// 终端、性能监控等页面由已启用扩展贡献；浏览器、资料库、本地审查已归 App 内建。
    /// </summary>
    private void InitializePluginPages()
    {
        var root = _browserSettingsRoot();
        if (Program.SelfTestMode)
        {
            SelfTest.SelfTestTerminalPlugin.EnsureInstalled(root);
        }

        _extensionHost ??= AppExtensionHost.Acquire(root);
        _pluginPageHost = new PluginWorkspacePageHost(_workbenchPages,
            () => _options.Mode == AppSessionMode.Mock, _extensionHost);
        _chatPage.ComposerPluginHost = new Features.Plugins.PluginComposerHost(this);
        _pluginPageHost.ComposerContributionsChanged += _chatPage.RefreshComposerPluginMenu;
        _extensionHost.Ui.Changed += OnUiExtensionsChanged;
        _extensionHost.StateChanged += OnExtensionRuntimeChanged;
        _pluginPageHost.PagesChanged += OnPluginPagesChanged;

        InitializePerformance(root);
        _perfWiring?.Attach(_extensionHost);
        AttachBrowserBridgeToExtensionHost();
        AttachComputerCursorOverlay();

        _pluginPageHost.Start(_host?.ProjectPath ?? _options.ProjectPath ?? Environment.CurrentDirectory);
        OnBrowserPluginStateChanged();
        SyncSpeechService();
        SyncTerminalPageReference();
        SyncPerformanceSettings();
        PruneDockLayout();
        RenderDockPages();
        SyncPluginPageActions();
        _customization.SetActions(_actions.Actions);
        _customization.NotifyPagesChanged();
        _perfWiring?.OnExtensionsSynced();
    }

    /// <summary>
    /// 为没有专用动作的扩展页自动生成“打开 X”动作，并移除已消失扩展的动作。
    /// 已有专用动作（terminal/perf 等）不被覆盖，保证动作语义仍由公共目录定义。
    /// </summary>
    private void SyncPluginPageActions()
    {
        if (_pluginPageHost is null) return;
        var active = _pluginPageHost.ActivePages.Values
            .GroupBy(page => page.PageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var (pageId, actionId) in _pluginPageActions.ToArray())
        {
            if (active.ContainsKey(pageId)) continue;
            _actions.Unregister(actionId);
            _pluginPageActions.Remove(pageId);
        }

        foreach (var page in active.Values)
        {
            if (_actions.Contains(page.PageId) || _actions.Contains("page." + page.PageId)) continue;
            var actionId = "page." + page.PageId;
            if (_pluginPageActions.Values.Contains(actionId, StringComparer.Ordinal)) continue;
            var title = _workbenchPages.ContainsKey(page.PageId) ? _workbenchPages[page.PageId].Title : page.PageId;
            _actions.Register(new AppActionDefinition(actionId, "打开" + title, "工作台", "",
                "打开扩展贡献的工作区页面",
                () => { OpenDockPage(page.PageId, DockZone.Right); return Task.CompletedTask; },
                () => _workbenchPages.ContainsKey(page.PageId) ? null : "扩展页面当前不可用。",
                HideWhenUnavailable: true));
            _pluginPageActions[page.PageId] = actionId;
        }
    }

    /// <summary>扩展登记变更可能来自非 UI 线程，投影前统一切回 UI 线程。</summary>
    private void OnUiExtensionsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => OnUiExtensionsChanged(sender, e)); return; }
        if (!_closed && _customization is not null) BuildActionSurfaces(_customization.Current);
    }

    private void OnExtensionRuntimeChanged()
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            OnBrowserPluginStateChanged();
            SyncSpeechService();
            SyncPerformanceSettings();
            RefreshNewSessionBackends();
            _perfWiring?.OnExtensionsSynced();
        });
    }

    private void OnPluginPagesChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnPluginPagesChanged); return; }
        SyncTerminalPageReference();
        SyncPerformanceSettings();
        PruneDockLayout();
        RenderDockPages();
        SyncPluginPageActions();
        _actions.RefreshCapabilities();
        _chatPage.RefreshComposerPluginMenu();
        _customization.SetActions(_actions.Actions);
        _customization.NotifyPagesChanged();
        _perfWiring?.OnExtensionsSynced();
    }

    /// <summary>解析当前终端页面并接线快捷键匹配；扩展启停时由页面变化事件重新调用。</summary>
    private void SyncTerminalPageReference()
    {
        var next = _pluginPageHost?.TryGet("terminal", out var page) == true ? page : null;
        var gained = _terminalPage is null && next is not null;
        if (!ReferenceEquals(next, _terminalPage))
        {
            if (_terminalPage is not null) _terminalPage.StateChanged -= OnPluginPageStateChanged;
            _terminalPage = next;
            _terminalPageVisible = next?.IsVisible == true;
            if (_terminalPage is not null)
            {
                _terminalPage.StateChanged += OnPluginPageStateChanged;
                _terminalPage.ShortcutMatches = (id, e) => _shortcutActions.FirstOrDefault(action => action.Id == id) is { } action &&
                    _shortcuts.EffectiveGestures(action).Any(gesture => gesture.Key == e.Key && gesture.Modifiers == e.KeyModifiers);
            }
        }
        // 默认不预置终端页签；扩展启用后才把它放进底部停靠区。
        if (gained && _dockLayout.Find("terminal") is null && _dockLayout.FindFloating("terminal") is null) OpenDockPage("terminal", DockZone.Bottom);
        if (_shortcuts is not null) UpdateShortcutLabels();
        _actions.RefreshCapabilities();
    }

    /// <summary>移除布局里已不存在的页面（扩展被停用），避免留下死页签或空停靠区。</summary>
    private void PruneDockLayout()
    {
        foreach (var zone in new[] { DockZone.Left, DockZone.Right, DockZone.Bottom })
        {
            var pages = _dockLayout.Pages[zone];
            pages.RemoveAll(id => !_workbenchPages.ContainsKey(id));
            if (_dockLayout.Selected[zone] is { } selected && !_workbenchPages.ContainsKey(selected))
                _dockLayout.Selected[zone] = pages.FirstOrDefault();
            if (pages.Count == 0) _dockLayout.Hidden[zone] = true;
        }
        var known = _workbenchPages.KnownPageIds.ToHashSet(StringComparer.Ordinal);
        foreach (var floating in _dockLayout.Floating)
        {
            floating.Pages.RemoveAll(id => !known.Contains(id));
            if (floating.Selected is { } selected && !known.Contains(selected)) floating.Selected = floating.Pages.FirstOrDefault();
        }
        _dockLayout.Floating.RemoveAll(floating => floating.Pages.Count == 0);
    }
}
