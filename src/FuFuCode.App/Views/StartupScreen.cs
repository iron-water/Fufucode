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

/// <summary>启动遮罩：启动进度、失败重试、选择项目与最近项目、淡出。</summary>
internal sealed class StartupScreen(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal Func<Task>? StartupRetry { get; set; }

    /// <summary>启动遮罩“选择项目”态：主按钮弹文件夹选择器，下方列最近项目（最多 5 个）。</summary>
    internal void ShowProjectPicker(IReadOnlyList<string> recent)
    {
        ShowStartup("选择一个可信项目开始。FUMO 默认以你的完整系统权限运行；命令及其后果由你负责。", inProgress: false);
        _shell.StartupArt.IsVisible = false;
        _shell.StartupPickProject.IsVisible = true;
        _shell.StartupRecentProjects.ItemsSource = recent;
        // 从失败/未信任态转入：隐藏原操作按钮。
        _shell.StartupRetryButton.IsVisible = false;
        _shell.StartupOpenOtherButton.IsVisible = false;
    }

    /// <summary>失败/未信任态“打开其他项目…”：进入与首次启动相同的选择项目态（最近列表含当前失败项目）。</summary>
    internal void StartupOpenOther_Click(object? sender, RoutedEventArgs e)
    {
        var metadata = new DesktopMetadataStore(_shell.Options.CreateAppDataLayout());
        var recent = ProjectPreferences.LoadRecent(metadata).Where(Directory.Exists).Take(5).ToArray();
        ShowProjectPicker(recent);
    }

    internal async void StartupOpenProject_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await _shell.Window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "打开项目文件夹",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (path is not null)
        {
            BeginProject(path);
        }
        // 取消选择器：停留在“选择项目”态。
    }

    internal void StartupRecentProject_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is string path)
        {
            BeginProject(path);
        }
    }

    /// <summary>选定项目后走标准真实启动流程（放弃任何 --session 指定，恢复该项目最近会话）。</summary>
    private void BeginProject(string path)
    {
        _shell.Options = _shell.Options with { ProjectPath = path, SessionId = null };
        _shell.StartupPickProject.IsVisible = false;
        if (_shell.Options.StartGraph) _ = _shell.Graph.OpenProjectGraphAsync(path);
        else _ = _shell.BootstrapRealAsync();
    }

    internal async void StartupRetryButton_Click(object? sender, RoutedEventArgs e)
    {
        _shell.StartupRetryButton.IsVisible = false;
        await (StartupRetry ?? _shell.BootstrapRealAsync)();
    }

    internal void ShowStartup(string message, bool inProgress)
    {
        // 启动/切换进行中仍显示启动卡：否则露出半成品工作台，只剩右下角转圈。
        _shell.NavigationProgress.IsVisible = false;
        _shell.StartupText.Text = message;
        _shell.StartupProgress.IsVisible = inProgress;
        // 失败态（非进行中）显示 interrupted 空态插画；进行中保持原标识。
        _shell.StartupArt.IsVisible = !inProgress;
        // 进行中态不显示“打开其他项目…”；失败态由各自 catch 分支决定。
        if (inProgress)
        {
            _shell.StartupOpenOtherButton.IsVisible = false;
        }

        // 进行中只显示页面骨架与顶边进度；结果与选择留给中央卡片。状态文字仍供无障碍读取。
        _startupSkeleton ??= CreateStartupSkeleton();
        _startupSkeleton.IsVisible = inProgress;
        _shell.StartupCard.IsVisible = !inProgress;
        Avalonia.Automation.AutomationProperties.SetName(_startupSkeleton, message);
        _shell.StartupOverlay.Opacity = 1;
        _shell.StartupOverlay.IsVisible = true;
        if (inProgress) _startupSkeleton.Restart();
    }

    private Views.SkeletonSurface? _startupSkeleton;

    private Views.SkeletonSurface CreateStartupSkeleton()
    {
        var skeleton = Views.WorkbenchSkeleton.Create();
        _shell.StartupSkeletonHost.Child = skeleton;
        return skeleton;
    }

    private DispatcherTimer? _startupFadeTimer;

    /// <summary>启动页淡出：180ms 透明度过渡期间不阻塞 UI；结束后从可视化树移除。</summary>
    internal void HideStartupOverlay()
    {
        _shell.NavigationProgress.IsVisible = _shell.NavigationPending || _shell.Switching;
        if (!_shell.StartupOverlay.IsVisible) return;
        if (Program.SelfTestMode || MotionPreference.ReducedMotion || _shell.IsClosed)
        {
            _shell.StartupOverlay.IsVisible = false;
            _shell.StartupOverlay.Opacity = 1;
            return;
        }
        if (_shell.StartupOverlay.Transitions is not { Count: > 0 })
            _shell.StartupOverlay.Transitions = new Transitions
            {
                new DoubleTransition { Property = Avalonia.Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() },
            };
        _shell.StartupOverlay.Opacity = 0;
        _startupFadeTimer ??= CreateFadeTimer();
        _startupFadeTimer.Stop();
        _startupFadeTimer.Start();
    }

    private DispatcherTimer CreateFadeTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _shell.StartupOverlay.IsVisible = false;
            _shell.StartupOverlay.Opacity = 1;
        };
        return timer;
    }
}
