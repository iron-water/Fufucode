using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Fufucode.App.Integration;
using Fufucode.Core.Updates;

namespace Fufucode.App.Views;

/// <summary>启动时检查新版本并提示。</summary>
internal sealed class UpdateCheck(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    private bool _startupUpdateCheckStarted;

    /// <summary>
    /// 启动后在后台检查 GitHub 新版本，有更新就弹提示窗口。
    ///
    /// 只在发布渠道构建（build-info 的 channel=github/test 且写了仓库坐标）里启用：
    /// 本地开发构建不该联网打扰，也没有可比的发布版本。
    /// 延迟几秒再查，避免和首帧渲染、会话恢复抢带宽与 UI 线程。
    /// </summary>
    internal async Task CheckForUpdatesOnStartupAsync()
    {
        if (_startupUpdateCheckStarted) return;
        _startupUpdateCheckStarted = true;
        if (Program.SelfTestMode || _shell.Options.Mode != AppSessionMode.Real) return;

        var build = BuildInfo.ResolveCurrent();
        if (!UpdateService.IsReleaseBuild(build)) return;
        if (!_shell.EffectiveSettingsStore.Current.AutoCheckUpdates) return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            if (_shell.IsClosed) return;

            using var service = new UpdateService();
            var result = await service.CheckPackageAsync(build.Version, build.GitHubRepository!,
                includePreReleases: build.IsTestChannel);
            if (result.Status != UpdateCheckStatus.UpdateAvailable || string.IsNullOrWhiteSpace(result.TargetVersion))
                return;
            if (_shell.IsClosed) return;

            await ShowUpdatePromptAsync(build, result);
        }
        catch (Exception error)
        {
            // 检查更新失败不影响使用：网络不可用、限流、离线都属于正常情况。
            Trace.TraceWarning("_shell.Startup update check failed: {0}", error.GetBaseException().Message);
        }
    }

    /// <summary>
    /// 提示窗口确认后：
    /// - 安装目录下优先走便携归档原子热切换（不中断 FUI/FumoHost），窗口内已应用完成，此处释放单实例锁并重启桌面端；
    /// - 仅在无归档或非标准安装目录时回退独立安装器并退出。
    /// </summary>
    private async Task ShowUpdatePromptAsync(BuildInfo build, ReleasePackageCheckResult checkResult)
    {
        var layout = _shell.Options.CreateAppDataLayout();
        var installRoot = SelfUpdateInstaller.ResolveInstallRoot();

        UpdatePromptDialog dialog;
        AppUpdateService? legacyUpdater = null;
        try
        {
            if (installRoot is not null && checkResult.Archive is not null)
            {
                dialog = new UpdatePromptDialog(build.Version, checkResult, installRoot, layout);
            }
            else if (checkResult.Installer is { } installer)
            {
                var manifest = new AppUpdateManifest(
                    checkResult.TargetVersion!,
                    checkResult.PublishedAt,
                    checkResult.ReleaseNotes,
                    installer.DownloadUrl,
                    installer.Sha256,
                    installer.SizeBytes);
                legacyUpdater = new AppUpdateService(layout, _shell.EffectiveSettingsStore);
                dialog = new UpdatePromptDialog(manifest, build.Version, legacyUpdater);
            }
            else
            {
                return;
            }

            var request = await SkinDialog.ShowAsync<UpdateInstallRequest?>(dialog, _shell.Window);
            if (request is null) return;

            if (request.IsSelfRestart)
            {
                DesktopRestartHelper.ReleaseSingleInstanceAndRestart(request.ExecutablePath);
                return;
            }

            if (string.IsNullOrWhiteSpace(request.ExecutablePath)) return;
            Process.Start(new ProcessStartInfo(request.ExecutablePath, request.Arguments ?? string.Empty)
            {
                UseShellExecute = true,
            });
            DesktopRestartHelper.ShutdownCurrentApplication();
        }
        finally
        {
            legacyUpdater?.Dispose();
        }
    }
}
