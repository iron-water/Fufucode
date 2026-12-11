using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FuFuCode.Core;
using FuFuCode.Core.Updates;

namespace FuFuCode.App.Views;

/// <summary>更新动作完成、等待宿主执行的收尾请求：热切换自重启或启动外部安装器。</summary>
internal sealed record UpdateInstallRequest(
    bool IsSelfRestart,
    string? ExecutablePath,
    string? Arguments = null);

/// <summary>
/// 「发现新版本」提示窗口：显示版本、体积与发布说明，用户确认后原地下载并校验；
/// - 便携归档模式：校验后直接调用 <see cref="SelfUpdateInstaller"/> 原子热切换各组件（不中断 FUI/FumoHost），交由宿主自重启；
/// - 独立安装器回退模式：下载安装器并把静默启动参数交由宿主执行。
///
/// 只在发布渠道构建里出现（调用方用 <see cref="UpdateService.IsReleaseBuild"/> 把关）；
/// 关闭窗口或点「稍后」返回 null，下载中途关闭会取消任务，不在磁盘留下半包。
/// </summary>
internal sealed class UpdatePromptDialog : Window
{
    private sealed record HotSwitchContext(
        string InstallRoot,
        ReleasePackageAsset Archive,
        AppDataLayout Layout);

    private readonly AppUpdateManifest _manifest;
    private readonly string _currentVersion;
    private readonly AppUpdateService? _legacyUpdates;
    private readonly HotSwitchContext? _hotSwitch;
    private readonly ProgressBar _progress;
    private readonly TextBlock _status;
    private readonly Button _download;
    private readonly Button _later;
    private CancellationTokenSource? _cts;
    private bool _busy;

    /// <summary>便携归档原子热切换模式（优先使用，不中断运行中的 FUI/FumoHost）。</summary>
    public UpdatePromptDialog(
        string currentVersion,
        ReleasePackageCheckResult checkResult,
        string installRoot,
        AppDataLayout layout)
        : this(
            new AppUpdateManifest(
                checkResult.TargetVersion!,
                checkResult.PublishedAt,
                checkResult.ReleaseNotes,
                checkResult.Archive!.DownloadUrl,
                checkResult.Archive.Sha256,
                checkResult.Archive.SizeBytes),
            currentVersion,
            legacyUpdates: null,
            new HotSwitchContext(installRoot, checkResult.Archive, layout))
    {
    }

    /// <summary>传统安装器回退模式（无便携归档或非标准安装目录时使用）。</summary>
    public UpdatePromptDialog(AppUpdateManifest manifest, string currentVersion, AppUpdateService updates)
        : this(manifest, currentVersion, updates, hotSwitch: null)
    {
    }

    private UpdatePromptDialog(
        AppUpdateManifest manifest,
        string currentVersion,
        AppUpdateService? legacyUpdates,
        HotSwitchContext? hotSwitch)
    {
        _manifest = manifest;
        _currentVersion = currentVersion;
        _legacyUpdates = legacyUpdates;
        _hotSwitch = hotSwitch;

        Title = "软件更新";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Bind(BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppDialogBackground"));

        var sizeMb = _manifest.PackageSizeBytes / (1024d * 1024d);
        var summary = sizeMb > 0
            ? $"当前 v{currentVersion} · 新版本 {sizeMb:F1} MB · 发布于 {_manifest.ReleaseDate:yyyy-MM-dd}"
            : $"当前 v{currentVersion} · 发布于 {_manifest.ReleaseDate:yyyy-MM-dd}";

        var notes = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_manifest.ReleaseNotes) ? "（该版本没有发布说明）" : _manifest.ReleaseNotes.Trim(),
            TextWrapping = TextWrapping.Wrap,
        };
        var notesBox = new ScrollViewer { MaxHeight = 180, Content = notes };

        _progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, IsVisible = false };
        _status = new TextBlock
        {
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        var policy = new TextBlock
        {
            Classes = { "caption" },
            Text = _manifest.PolicyNotice,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
        };

        var body = new StackPanel
        {
            Spacing = 10,
            Children = { notesBox, _progress, _status, policy },
        };

        _later = new Button { Content = "稍后", MinWidth = 88, IsCancel = true };
        _download = new Button
        {
            Content = _hotSwitch is not null ? "更新并重启" : "下载并安装",
            Classes = { "accent" },
            MinWidth = 116,
        };
        _later.Click += (_, _) => { CancelDownload(); Close(null); };
        _download.Click += async (_, _) => await DownloadAndCloseAsync();

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        root.Children.Add(AppDialog.Header("Icon.ArrowDownload", $"发现新版本 v{_manifest.Version}", summary));
        var content = AppDialog.Body(AppDialog.Card(body));
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        var footer = AppDialog.Footer(_later, _download);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;
        Closed += (_, _) => CancelDownload();
    }

    private async Task DownloadAndCloseAsync()
    {
        if (_busy) return;
        _busy = true;
        _download.IsEnabled = false;
        _later.IsEnabled = false;
        _progress.IsVisible = true;
        _status.IsVisible = true;
        _status.Text = "准备下载…";
        _cts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<UpdateProgressInfo>(info =>
            {
                _progress.Value = info.Percentage;
                _status.Text = info.StatusText;
            });

            if (_hotSwitch is { } ctx)
            {
                var downloadDir = ctx.Layout.UpdateStagingDirectory(_manifest.Version);
                var archivePath = await SelfUpdateInstaller.DownloadArchiveAsync(
                    ctx.Archive.DownloadUrl,
                    downloadDir,
                    ctx.Archive.Sha256,
                    httpClient: null,
                    progress,
                    _cts.Token);

                _status.Text = "校验通过，正在写入新版本…";
                SelfUpdateResult applied;
                try
                {
                    applied = await Task.Run(
                        () => SelfUpdateInstaller.ApplyArchive(
                            archivePath,
                            ctx.InstallRoot,
                            _manifest.Version,
                            UpdateComponentScope.All,
                            ctx.Layout.UpdatesDirectory),
                        _cts.Token);
                }
                finally
                {
                    try { File.Delete(archivePath); } catch { }
                }

                var appReport = applied.Components.FirstOrDefault(c => c.Component == "app");
                if (appReport?.State == ComponentUpdateState.Deferred)
                {
                    Fail(appReport.Detail);
                    return;
                }

                Close(new UpdateInstallRequest(IsSelfRestart: true, ExecutablePath: applied.AppLauncherPath));
                return;
            }

            if (_legacyUpdates is null)
            {
                Fail("更新服务不可用。");
                return;
            }

            var installer = await _legacyUpdates.DownloadUpdateAsync(_manifest, progress, _cts.Token);
            _status.Text = "校验通过，准备安装…";
            // 更新发生在启动阶段：此时用户还没有在途会话，直接放行。
            var plan = await _legacyUpdates.PrepareUpdateAsync(_currentVersion, _manifest, installer, hasActiveTasks: false);
            if (plan.IsBlocked || plan.InstallerPath is null)
            {
                Fail(plan.BlockReason ?? "安装器不可用。");
                return;
            }
            Close(new UpdateInstallRequest(IsSelfRestart: false, ExecutablePath: plan.InstallerPath, Arguments: plan.Arguments));
        }
        catch (OperationCanceledException)
        {
            // 用户关闭窗口：静默收尾，宿主不再处理。
        }
        catch (Exception error)
        {
            Fail(error.GetBaseException().Message);
        }
    }

    private void Fail(string message)
    {
        _busy = false;
        _progress.IsVisible = false;
        _status.IsVisible = true;
        _status.Text = "更新失败：" + message;
        _download.IsEnabled = true;
        _later.IsEnabled = true;
    }

    private void CancelDownload()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }
}
