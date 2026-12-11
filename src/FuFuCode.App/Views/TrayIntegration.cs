using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Avalonia.VisualTree;

namespace FuFuCode.App.Views;

/// <summary>后台常驻：托盘图标与菜单、关窗隐藏到托盘、从托盘恢复与显式退出。</summary>
internal sealed class TrayIntegration(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal IDisposable? TrayRegistration { get; set; }

    private static bool _applicationExitPending;

    internal AppSettingsStore? BackgroundStore { get; set; }

    private bool _hiddenToTray;
    internal bool IsHiddenToTray => _hiddenToTray;

    internal bool ExitRequested { get; set; }

    /// <summary>自测接缝：无头平台没有真实托盘，用它验证关窗/恢复/退出语义。</summary>
    internal bool SimulateTrayAvailableForTesting { get; set; }


    private bool CloseToTrayEnabled => _shell.EffectiveSettingsStore.Current.Background?.CloseToTray == true;

    /// <summary>托盘入口是否真实可用。创建失败时不隐藏窗口，避免用户失去恢复入口。</summary>
    private bool TrayAvailable => ApplicationWindows.TrayAvailable || SimulateTrayAvailableForTesting;

    internal void AttachBackgroundMode(AppSettingsStore store)
    {
        if (!ReferenceEquals(BackgroundStore, store))
        {
            if (BackgroundStore is not null) BackgroundStore.Changed -= OnBackgroundSettingsChanged;
            BackgroundStore = store;
            BackgroundStore.Changed += OnBackgroundSettingsChanged;
        }
        ApplyBackgroundMode();
    }

    internal void OnBackgroundSettingsChanged(AppSettings settings)
    {
        // 设置存储也可能被后台代码更新；托盘是 UI 对象，统一切回 UI 线程。
        if (Dispatcher.UIThread.CheckAccess()) ApplyBackgroundMode();
        else Dispatcher.UIThread.Post(ApplyBackgroundMode);
    }

    /// <summary>应用运行时托盘图标常驻可见；关闭窗口时是退出还是最小化到托盘由 CloseToTrayEnabled 决定。</summary>
    private void ApplyBackgroundMode()
    {
        if (_shell.IsClosed) return;
        EnsureTrayIcon();
        if (!CloseToTrayEnabled && _hiddenToTray) ShowFromTray();
    }

    private void EnsureTrayIcon()
    {
        TrayRegistration ??= ApplicationWindows.Register(_shell.Owner, ShowFromTray, FillTrayMenu);
    }

    /// <summary>
    /// 组装托盘右键菜单。NativeMenu 的 NeedsUpdate 会在每次打开前调用，
    /// 因此固定/最近会话、当前主题色和设置状态都不会变成启动时的旧快照。
    /// </summary>
    private void FillTrayMenu(NativeMenu menu)
    {
        AddTrayAction(menu, "显示主窗口", ShowFromTray);
        if (ApplicationWindows.OpenWindows.Length > 1)
        {
            var windows = new NativeMenu();
            foreach (var window in ApplicationWindows.OpenWindows)
            {
                var target = window;
                AddTrayAction(windows, ((IMainWindowShell)target).ViewModel?.Sidebar.CurrentName is { Length: > 0 } name ? name : target.Title ?? "FuFuCode", target.ShowFromTray);
            }
            menu.Add(new NativeMenuItem("窗口") { Menu = windows });
        }
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(CreateTraySessionMenu("固定会话", pinned: true));
        menu.Add(CreateTraySessionMenu("最近会话", pinned: false));
        menu.Add(new NativeMenuItemSeparator());

        AddTrayAction(menu, "新建会话", () => _ = RunTrayActionAsync(async () =>
        {
            ShowFromTray();
            await _shell.Commands.NewChatAsync();
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        }));
        AddTrayAction(menu, "关于 FuFuCode", () => OpenFuFuCodeRepository());
        menu.Add(CreateTrayThemeMenu());
        AddTrayAction(menu, "设置", () => _ = RunTrayActionAsync(OpenSettingsFromTrayAsync));

        menu.Add(new NativeMenuItemSeparator());
        AddTrayAction(menu, "退出", ExitApplication);
    }

    internal void FillTrayMenuForTesting(NativeMenu menu) => FillTrayMenu(menu);

    private static void AddTrayAction(NativeMenu menu, string title, Action action)
    {
        var item = new NativeMenuItem(title);
        item.Click += (_, _) => action();
        menu.Add(item);
    }

    private NativeMenuItem CreateTraySessionMenu(string title, bool pinned)
    {
        var submenu = new NativeMenu();
        var sessions = TraySessions(pinned);
        if (sessions.Count == 0)
        {
            submenu.Add(new NativeMenuItem(pinned ? "暂无固定会话" : "暂无最近会话") { IsEnabled = false });
        }
        else
        {
            foreach (var session in sessions.Take(3))
            {
                var target = session;
                var item = new NativeMenuItem(TraySessionTitle(target));
                item.Click += (_, _) => _ = ActivateTraySessionAsync(target);
                submenu.Add(item);
            }
        }
        return new NativeMenuItem(title) { Menu = submenu };
    }

    private IReadOnlyList<SessionRecord> TraySessions(bool pinned)
    {
        if (_shell.Host is null) return [];
        var metadata = _shell.Host.Manager.Metadata;
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var sessions = metadata.ListProjects()
            .SelectMany(project => metadata.ListSessions(project.Id))
            .Where(record => SessionPresence.IsEstablished(metadata, record))
            .Where(record => !SessionArchive.IsArchived(metadata, record, archivedProjects))
            .Select(record => (Record: record, Presentation: SessionPresentation.Load(metadata, record.Id)))
            .Where(pair => pinned ? pair.Presentation.Pinned : !pair.Presentation.Pinned)
            .OrderByDescending(pair => pair.Record.LastOpened)
            .Select(pair => pair.Record)
            .Take(3)
            .ToArray();
        return sessions;
    }

    private string TraySessionTitle(SessionRecord session)
    {
        var title = SessionTitles.Display(session);
        if (_shell.Host is null) return title;
        try
        {
            var project = _shell.Host.Manager.Metadata.GetProject(session.ProjectId);
            var projectName = Path.GetFileName(project.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(projectName) ? title : $"{title} · {projectName}";
        }
        catch (Exception) { return title; }
    }

    private NativeMenuItem CreateTrayThemeMenu()
    {
        var submenu = new NativeMenu();
        var accent = _shell.Customization?.Current.Accent ?? "system";
        AddTrayAccent(submenu, "默认色（跟随系统）", "system", accent);
        submenu.Add(new NativeMenuItemSeparator());
        AddTrayAccent(submenu, "FuFuCode 蓝", "#0078D4", accent);
        AddTrayAccent(submenu, "青绿色", "#087E66", accent);
        AddTrayAccent(submenu, "紫色", "#7B51B5", accent);
        AddTrayAccent(submenu, "玫瑰红", "#B14670", accent);
        AddTrayAccent(submenu, "琥珀橙", "#B15B00", accent);
        AddTrayAccent(submenu, "中性灰", "#6B7075", accent);
        return new NativeMenuItem("主题色") { Menu = submenu };
    }

    private void AddTrayAccent(NativeMenu menu, string title, string value, string current)
    {
        var item = new NativeMenuItem(title)
        {
            IsChecked = string.Equals(current, value, StringComparison.OrdinalIgnoreCase),
            ToggleType = MenuItemToggleType.Radio,
        };
        item.Click += (_, _) => _shell.Customization?.Change(current => current with { Accent = value });
        menu.Add(item);
    }

    private async Task ActivateTraySessionAsync(SessionRecord session)
    {
        try
        {
            ShowFromTray();
            await _shell.SessionsOverview.ActivateSessionAsync(session);
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        }
        catch (Exception error)
        {
            _shell.ViewModel?.Timeline.AddNotification("打开托盘会话失败：" + error.GetBaseException().Message);
        }
    }

    private async Task OpenSettingsFromTrayAsync()
    {
        ShowFromTray();
        await _shell.NavigateWorkspaceAsync(AppPage.Settings);
    }

    private async Task RunTrayActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification("托盘操作失败：" + error.GetBaseException().Message); }
    }

    private static void OpenFuFuCodeRepository()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/iron-water/FuFuCode",
                UseShellExecute = true,
            });
        }
        catch (Exception) { }
    }

    /// <summary>只有用户主动关窗才隐藏；系统注销/关闭与显式退出仍走真实退出流程。</summary>
    internal bool ShouldHideToTray(WindowCloseReason reason) =>
        !_shell.IsClosed && !ExitRequested &&
        reason is WindowCloseReason.WindowClosing or WindowCloseReason.Undefined &&
        CloseToTrayEnabled && TrayAvailable;

    internal void HideToTray()
    {
        if (_hiddenToTray || _shell.IsClosed) return;
        _hiddenToTray = true;
        // 辅助栏窗口由主窗口拥有：Hide() 不会连带隐藏，逐个收起；恢复时由布局重新显示。
        foreach (var host in _shell.FloatingDock.Windows.Values) host.Window.Hide();
        _shell.Window.Hide();
    }

    /// <summary>托盘左键/菜单“显示主窗口”/第二个实例启动时恢复主窗口。</summary>
    internal void ShowFromTray()
    {
        if (_shell.IsClosed) return;
        _hiddenToTray = false;
        if (_shell.Window.WindowState == WindowState.Minimized) _shell.Window.WindowState = WindowState.Normal;
        _shell.Window.Show();
        _shell.FloatingDock.RenderFloatingWindows();
        _shell.Window.Activate();
        // 进程外激活（第二个实例）时 Windows 可能拒绝前台切换：短暂置顶一次把窗口带到用户面前。
        var previous = _shell.Window.Topmost;
        _shell.Window.Topmost = true;
        _shell.Window.Topmost = previous;
    }

    /// <summary>托盘“退出”：标记为显式退出，交给既有关闭流程释放会话与子进程。</summary>
    internal async void ExitApplication()
    {
        if (_shell.IsClosed || _applicationExitPending) return;
        _applicationExitPending = true;
        try
        {
            var windows = ApplicationWindows.OpenWindows;
            foreach (var window in windows)
            {
                if (window.Tray.IsHiddenToTray && ((IMainWindowShell)window).ViewModel?.Settings.HasUnsavedChanges == true) window.ShowFromTray();
                if (!await ((IMainWindowShell)window).ConfirmLeaveSettingsAsync()) return;
            }
            foreach (var window in windows)
            {
                window.Tray.ExitRequested = true;
                window.Close();
            }
        }
        finally { _applicationExitPending = false; }
    }
}
