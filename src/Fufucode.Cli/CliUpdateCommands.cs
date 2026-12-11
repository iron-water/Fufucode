using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Updates;

namespace Fufucode.Cli;

public static class CliUpdateCommands
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public const string Usage = """
        Fufucode self-update commands

        Usage:
          fufucode update [--component <all|fui|host|cli|app>] [--installer] [--force] [--prerelease] [--repo <owner/repo>] [--json]
          fufucode update check [--prerelease] [--repo <owner/repo>] [--json]
          fufucode update apply --from <zip|tar.gz|url> [--sha256 <hex>] [--component <all|fui|host|cli|app>] [--install-root <dir>] [--version <x.y.z>] [--json]

        Notes:
          - 默认下载当前平台发布归档并校验 SHA-256，对 Windows 下的 app/、fui/ 与 host/ 走版本目录 + current.txt 原子热切换，不中断运行中的桌面端、FUI 或 FumoHost。
          - 若归档为旧平铺布局且桌面端 App 正在运行，默认跳过 app/ 避免破坏窗口；关闭桌面端后重跑 fufucode update 或加 --installer 走静默安装器。
          - 本地开发构建（channel=local）默认不自动连 GitHub 覆盖；需显式传 --from <归档> 或 --repo <owner/repo>。
        """;

    private sealed record UpdateArgs(
        string Action,
        string? From,
        string? Sha256,
        string? Repository,
        string? InstallRoot,
        string? VersionOverride,
        UpdateComponentScope Scope,
        bool UseInstaller,
        bool PreRelease,
        bool Force);

    public static async Task<int> RunAsync(
        CliOptions options,
        TextWriter output,
        CancellationToken cancellationToken,
        UpdateService? updateServiceOverride = null,
        BuildInfo? buildOverride = null)
    {
        var parsed = Parse(options.Arguments);
        if (parsed.Action == "help")
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        var layout = new AppDataLayout(options.AppDataRoot);
        var build = buildOverride ?? BuildInfo.ResolveCurrent();
        var installRoot = !string.IsNullOrWhiteSpace(parsed.InstallRoot)
            ? Path.GetFullPath(parsed.InstallRoot)
            : SelfUpdateInstaller.ResolveInstallRoot();
        var includePre = parsed.PreRelease || build.IsTestChannel;
        var repository = !string.IsNullOrWhiteSpace(parsed.Repository)
            ? parsed.Repository.Trim()
            : build.GitHubRepository;

        if (parsed.Action == "check")
            return await RunCheckAsync(build, installRoot, repository, includePre, parsed.Force, options.Json, output, updateServiceOverride, cancellationToken);

        return await RunApplyAsync(layout, build, installRoot, repository, includePre, parsed, options.Json, output, updateServiceOverride, cancellationToken);
    }

    private static async Task<int> RunCheckAsync(
        BuildInfo build,
        string? installRoot,
        string? repository,
        bool includePre,
        bool force,
        bool json,
        TextWriter output,
        UpdateService? updateServiceOverride,
        CancellationToken ct)
    {
        var pendingFui = SelfUpdateInstaller.DetectPendingFuiRelaunch(runningBuild: build);
        if (string.IsNullOrWhiteSpace(repository))
        {
            var msg = build.IsLocalChannel
                ? "当前为本地开发构建（channel=local），未绑定 GitHub 仓库。本机请使用部署脚本，或传 --repo owner/repo 检查远端版本。"
                : "当前构建缺少 githubRepository 坐标，无法查询 GitHub Release。";
            if (json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    ok = false,
                    status = "not_release_build",
                    currentVersion = build.Version,
                    channel = build.Channel,
                    installRoot,
                    pendingFuiRelaunch = pendingFui,
                    message = msg,
                }, PrettyJson));
            }
            else
            {
                await output.WriteLineAsync(msg);
            }
            return 2;
        }

        var ownsService = updateServiceOverride is null;
        var service = updateServiceOverride ?? new UpdateService();
        try
        {
            var result = await service.CheckPackageAsync(
                build.Version, repository, includePreReleases: includePre, force: force, cancellationToken: ct);
            if (json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    ok = result.Status != UpdateCheckStatus.Failed,
                    status = result.Status.ToString(),
                    currentVersion = build.Version,
                    channel = build.Channel,
                    repository,
                    installRoot,
                    targetVersion = result.TargetVersion,
                    latestReleaseVersion = result.LatestReleaseVersion,
                    archive = result.Archive,
                    installer = result.Installer,
                    pendingFuiRelaunch = pendingFui,
                    message = result.Message,
                }, PrettyJson));
            }
            else
            {
                await output.WriteLineAsync($"当前版本：{build.Version}（channel={build.Channel}）");
                await output.WriteLineAsync($"安装目录：{installRoot ?? "(非安装拓扑)"}");
                await output.WriteLineAsync($"检查结果：{result.Message}");
                if (result.Archive is not null)
                    await output.WriteLineAsync($"便携归档：{result.Archive.Name} ({result.Archive.SizeBytes / 1024d / 1024d:F1} MB)");
                if (result.Installer is not null)
                    await output.WriteLineAsync($"安装程序：{result.Installer.Name} ({result.Installer.SizeBytes / 1024d / 1024d:F1} MB)");
                if (pendingFui is not null)
                    await output.WriteLineAsync($"FUI 已有已就绪版本：{pendingFui.TargetVersion ?? pendingFui.CurrentTargetDirectory}（新开 fui 或在 FUI 中运行 /update relaunch 立即切换）");
            }
            return result.Status == UpdateCheckStatus.Failed ? 1 : 0;
        }
        finally
        {
            if (ownsService) service.Dispose();
        }
    }

    private static async Task<int> RunApplyAsync(
        AppDataLayout layout,
        BuildInfo build,
        string? installRoot,
        string? repository,
        bool includePre,
        UpdateArgs parsed,
        bool json,
        TextWriter output,
        UpdateService? updateServiceOverride,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(parsed.From))
        {
            if (string.IsNullOrWhiteSpace(installRoot))
                throw new InvalidOperationException("未检测到已安装目录（可能为源码直接运行），请传 --install-root <安装目录>。");

            var stagingDir = Path.Combine(layout.UpdatesDirectory, "cli-download");
            var progress = CreateProgress(json, output);
            var localArchive = await SelfUpdateInstaller.DownloadArchiveAsync(
                parsed.From, stagingDir, parsed.Sha256, httpClient: null, progress, ct);
            if (!json) await output.WriteLineAsync();

            var applied = SelfUpdateInstaller.ApplyArchive(
                localArchive, installRoot, parsed.VersionOverride, parsed.Scope, layout.UpdatesDirectory);
            await PrintApplyResultAsync(applied, json, output);
            return applied.Success ? 0 : 1;
        }

        if (string.IsNullOrWhiteSpace(repository))
        {
            var msg = build.IsLocalChannel
                ? "当前为本地开发构建（channel=local），禁止默认覆盖。请使用本机部署脚本，或显式传 --from <归档> / --repo <owner/repo>。"
                : "当前构建缺少 githubRepository 坐标，无法执行自更新。";
            if (json)
                await output.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, message = msg }, PrettyJson));
            else
                await output.WriteLineAsync(msg);
            return 2;
        }

        var ownsService = updateServiceOverride is null;
        var service = updateServiceOverride ?? new UpdateService();
        try
        {
            var check = await service.CheckPackageAsync(
                build.Version, repository, includePreReleases: includePre, force: parsed.Force, cancellationToken: ct);
            if (check.Status == UpdateCheckStatus.Failed)
            {
                if (json)
                    await output.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, status = "Failed", message = check.Message }, PrettyJson));
                else
                    await output.WriteLineAsync(check.Message);
                return 1;
            }
            if (check.Status == UpdateCheckStatus.UpToDate && !parsed.Force)
            {
                if (json)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        upToDate = true,
                        currentVersion = build.Version,
                        targetVersion = check.TargetVersion,
                        message = check.Message,
                    }, PrettyJson));
                }
                else
                {
                    await output.WriteLineAsync(check.Message);
                }
                return 0;
            }

            if (parsed.UseInstaller)
            {
                if (!OperatingSystem.IsWindows())
                    throw new InvalidOperationException("--installer 仅适用于 Windows 安装器；Linux 请直接运行 fufucode update。");
                if (check.Installer is null)
                    throw new InvalidOperationException($"Release v{check.TargetVersion} 未提供 Windows 安装器资产。");

                var manifest = new AppUpdateManifest(
                    check.TargetVersion!,
                    check.PublishedAt,
                    check.ReleaseNotes,
                    check.Installer.DownloadUrl,
                    check.Installer.Sha256,
                    check.Installer.SizeBytes);
                using var appUpdater = new AppUpdateService(layout, new AppSettingsStore(layout));
                var progress = CreateProgress(json, output);
                var installerPath = await appUpdater.DownloadUpdateAsync(manifest, progress, ct);
                if (!json) await output.WriteLineAsync();
                var plan = await appUpdater.PrepareUpdateAsync(build.Version, manifest, installerPath, hasActiveTasks: false);
                if (plan.IsBlocked)
                    throw new InvalidOperationException(plan.BlockReason ?? "安装准备被阻止。");

                Process.Start(new ProcessStartInfo(plan.InstallerPath!, plan.Arguments ?? string.Empty) { UseShellExecute = true });
                if (json)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        ok = true,
                        mode = "installer",
                        targetVersion = check.TargetVersion,
                        installerPath = plan.InstallerPath,
                        arguments = plan.Arguments,
                        message = $"已启动静默安装器升级至 v{check.TargetVersion}。",
                    }, PrettyJson));
                }
                else
                {
                    await output.WriteLineAsync($"已校验并启动安装器升级至 v{check.TargetVersion}（{plan.InstallerPath}）。");
                }
                return 0;
            }

            if (string.IsNullOrWhiteSpace(installRoot))
                throw new InvalidOperationException("未检测到已安装目录（可能为源码直接运行），请传 --install-root <安装目录> 或加 --installer。");
            if (check.Archive is null)
                throw new InvalidOperationException($"Release v{check.TargetVersion} 未提供当前平台的便携更新归档；Windows 可尝试加 --installer。");

            if (!json)
                await output.WriteLineAsync($"发现新版本 v{check.TargetVersion}，开始下载 {check.Archive.Name}...");

            var downloadDir = layout.UpdateStagingDirectory(check.TargetVersion!);
            var dlProgress = CreateProgress(json, output);
            var archivePath = await SelfUpdateInstaller.DownloadArchiveAsync(
                check.Archive.DownloadUrl, downloadDir, check.Archive.Sha256, httpClient: null, dlProgress, ct);
            if (!json) await output.WriteLineAsync();

            var applied = SelfUpdateInstaller.ApplyArchive(
                archivePath, installRoot, check.TargetVersion, parsed.Scope, layout.UpdatesDirectory);
            try { File.Delete(archivePath); } catch { }
            await PrintApplyResultAsync(applied, json, output);
            return applied.Success ? 0 : 1;
        }
        finally
        {
            if (ownsService) service.Dispose();
        }
    }

    private static async Task PrintApplyResultAsync(SelfUpdateResult result, bool json, TextWriter output)
    {
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                ok = result.Success,
                installRoot = result.InstallRoot,
                previousVersion = result.PreviousVersion,
                targetVersion = result.TargetVersion,
                fuiRelaunchAvailable = result.FuiRelaunchAvailable,
                fuiLauncherPath = result.FuiLauncherPath,
                appRestartAvailable = result.AppRestartAvailable,
                appLauncherPath = result.AppLauncherPath,
                components = result.Components.Select(c => new
                {
                    component = c.Component,
                    state = c.State.ToString(),
                    detail = c.Detail,
                    activeTarget = c.ActiveTarget,
                }),
                message = result.Message,
            }, PrettyJson));
            return;
        }

        await output.WriteLineAsync(result.Message);
        await output.WriteLineAsync($"  安装目录：{result.InstallRoot}");
        foreach (var c in result.Components)
            await output.WriteLineAsync($"  - {c.Component,-5} [{c.State}] {c.Detail}");
        if (result.FuiRelaunchAvailable)
            await output.WriteLineAsync("  提示：运行中的 FUI 未被中断；新开 fui 即使用新版，或在已有 FUI 窗口输入 /update relaunch 无缝重附着。");
        if (result.AppRestartAvailable)
            await output.WriteLineAsync("  提示：运行中的桌面端未被中断；重启桌面端或在设置页点击「重启使用新版」即切入新版。");
    }

    private static IProgress<UpdateProgressInfo>? CreateProgress(bool json, TextWriter output)
    {
        if (json) return null;
        var lastPct = -10;
        return new Progress<UpdateProgressInfo>(info =>
        {
            var bucket = (int)info.Percentage;
            if (bucket >= lastPct + 10 || bucket >= 100)
            {
                lastPct = bucket;
                output.Write($"\r  {info.StatusText}   ");
            }
        });
    }

    private static UpdateArgs Parse(IReadOnlyList<string> args)
    {
        var action = "apply";
        string? from = null, sha256 = null, repo = null, installRoot = null, version = null;
        var scope = UpdateComponentScope.All;
        bool useInstaller = false, preRelease = false, force = false;
        var idx = 0;

        if (args.Count > 0 && !args[0].StartsWith('-'))
        {
            action = args[0].ToLowerInvariant() switch
            {
                "check" or "status" => "check",
                "apply" or "install" => "apply",
                "help" => "help",
                _ => throw new ArgumentException($"未知的 update 子命令：{args[0]}\n\n{Usage}"),
            };
            idx = 1;
        }

        string Require(string flag) =>
            ++idx < args.Count && !string.IsNullOrWhiteSpace(args[idx])
                ? args[idx]
                : throw new ArgumentException($"参数 {flag} 缺少值。");

        for (; idx < args.Count; idx++)
        {
            switch (args[idx].ToLowerInvariant())
            {
                case "--help" or "-h": action = "help"; break;
                case "--check": action = "check"; break;
                case "--from": from = Require("--from"); break;
                case "--sha256": sha256 = Require("--sha256"); break;
                case "--repo": repo = Require("--repo"); break;
                case "--install-root": installRoot = Require("--install-root"); break;
                case "--version": version = Require("--version"); break;
                case "--component":
                    var raw = Require("--component").ToLowerInvariant();
                    scope = raw switch
                    {
                        "all" => UpdateComponentScope.All,
                        "fui" => UpdateComponentScope.Fui,
                        "host" => UpdateComponentScope.Host,
                        "cli" => UpdateComponentScope.Cli,
                        "app" => UpdateComponentScope.App,
                        _ => throw new ArgumentException($"无效的 --component 值：{raw}（可选：all|fui|host|cli|app）。"),
                    };
                    break;
                case "--installer": useInstaller = true; break;
                case "--prerelease": preRelease = true; break;
                case "--force": force = true; break;
                default:
                    throw new ArgumentException($"未知的 update 参数：{args[idx]}\n\n{Usage}");
            }
        }

        if (useInstaller && !string.IsNullOrWhiteSpace(from))
            throw new ArgumentException("--installer 不能与 --from 同时使用。");

        return new UpdateArgs(action, from, sha256, repo, installRoot, version, scope, useInstaller, preRelease, force);
    }
}
