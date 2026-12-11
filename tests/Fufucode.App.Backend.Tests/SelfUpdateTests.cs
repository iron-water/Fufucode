using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Fufucode.Core.Updates;

namespace Fufucode.App.Backend.Tests;

internal static class SelfUpdateTests
{
    public static async Task RunAsync(Checks checks)
    {
        TestSha256SumsParsing(checks);
        await TestCheckPackageWindowsAndLinuxMinorSkipAsync(checks);
        await TestApplyZipHotSwitchAndSafetyAsync(checks);
        await TestAppFlatToVersionedMigrationAndLegacyFallbackAsync(checks);
        await TestApplyTarGzAndTamperRejectionAsync(checks);
    }

    private static void TestSha256SumsParsing(Checks checks)
    {
        var h1 = new string('a', 64);
        var h2 = new string('b', 64);
        var text = $"# comment\n{h1}  FufucodeNative.zip\n{h2} *Fufucode-2.0.0-linux-x64.tar.gz\ninvalid line\n";
        var parsed = UpdateService.ParseSha256Sums(text);
        checks.Equal(2, parsed.Count, "SHA256SUMS 解析两条有效条目并忽略注释和非法行");
        checks.Equal(h1, parsed["FufucodeNative.zip"], "SHA256SUMS 正确解析双空格条目");
        checks.Equal(h2, parsed["Fufucode-2.0.0-linux-x64.tar.gz"], "SHA256SUMS 正确剥离二进制模式星号");
    }

    private static async Task TestCheckPackageWindowsAndLinuxMinorSkipAsync(Checks checks)
    {
        var winZipSha = new string('1', 64);
        var winSetupSha = new string('2', 64);
        var linuxTarSha = new string('3', 64);

        var releasesListJson = $$"""
        [
          {
            "tag_name": "v2.1.0",
            "draft": false,
            "prerelease": false,
            "body": "Windows minor release",
            "published_at": "2026-12-08T10:00:00Z",
            "assets": [
              {"name": "FufucodeNative.zip", "browser_download_url": "https://example.invalid/v2.1.0/FufucodeNative.zip", "size": 1000},
              {"name": "Fufucode-Native-Setup.exe", "browser_download_url": "https://example.invalid/v2.1.0/Fufucode-Native-Setup.exe", "size": 900, "digest": "sha256:{{winSetupSha}}"},
              {"name": "SHA256SUMS.txt", "browser_download_url": "https://example.invalid/v2.1.0/SHA256SUMS.txt", "size": 120}
            ]
          },
          {
            "tag_name": "v2.0.0",
            "draft": false,
            "prerelease": false,
            "body": "Major dual-platform release",
            "published_at": "2026-12-03T10:00:00Z",
            "assets": [
              {"name": "FufucodeNative.zip", "browser_download_url": "https://example.invalid/v2.0.0/FufucodeNative.zip", "size": 980, "digest": "sha256:{{winZipSha}}"},
              {"name": "Fufucode-2.0.0-linux-x64.tar.gz", "browser_download_url": "https://example.invalid/v2.0.0/Fufucode-2.0.0-linux-x64.tar.gz", "size": 950, "digest": "sha256:{{linuxTarSha}}"}
            ]
          }
        ]
        """;

        var latestJson = $$"""
        {
          "tag_name": "v2.1.0",
          "draft": false,
          "prerelease": false,
          "body": "Windows minor release",
          "published_at": "2026-12-08T10:00:00Z",
          "assets": [
            {"name": "FufucodeNative.zip", "browser_download_url": "https://example.invalid/v2.1.0/FufucodeNative.zip", "size": 1000},
            {"name": "Fufucode-Native-Setup.exe", "browser_download_url": "https://example.invalid/v2.1.0/Fufucode-Native-Setup.exe", "size": 900, "digest": "sha256:{{winSetupSha}}"},
            {"name": "SHA256SUMS.txt", "browser_download_url": "https://example.invalid/v2.1.0/SHA256SUMS.txt", "size": 120}
          ]
        }
        """;

        var sumsText = $"{winZipSha}  FufucodeNative.zip\n{winSetupSha}  Fufucode-Native-Setup.exe\n";

        using var service = new UpdateService(new HttpClient(new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return (HttpStatusCode.OK, sumsText);
            if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
                return (HttpStatusCode.OK, latestJson);
            return (HttpStatusCode.OK, releasesListJson);
        })));

        // Windows 发现 2.1.0，并通过 SHA256SUMS.txt 兜底解析无 digest 的 zip 哈希。
        var winCheck = await service.CheckPackageAsync("2.0.0", "iron-water/Fufucode", runtimeIdentifier: "win-x64");
        checks.Equal(UpdateCheckStatus.UpdateAvailable, winCheck.Status, "Windows 检查发现 2.1.0 小版本更新");
        checks.Equal("2.1.0", winCheck.TargetVersion, "Windows 目标版本为 2.1.0");
        checks.Equal("FufucodeNative.zip", winCheck.Archive?.Name, "Windows 归档命中 FufucodeNative.zip");
        checks.Equal(winZipSha, winCheck.Archive?.Sha256, "归档缺 digest 时自动从 SHA256SUMS.txt 回补校验值");
        checks.Equal("Fufucode-Native-Setup.exe", winCheck.Installer?.Name, "同时解析 Windows 安装器资产");

        // Linux 当前已是 2.0.0：2.1.0 仅含 Windows 资产，应跳过并如实报告当前 Linux 已最新。
        var linuxUpToDate = await service.CheckPackageAsync("2.0.0", "iron-water/Fufucode", runtimeIdentifier: "linux-x64");
        checks.Equal(UpdateCheckStatus.UpToDate, linuxUpToDate.Status, "Linux 跳过仅 Windows 的 2.1.0 并判定 2.0.0 已最新");
        checks.Equal("2.1.0", linuxUpToDate.LatestReleaseVersion, "Linux 报告仍保留全局最新版本号信息");
        checks.Check(linuxUpToDate.Message.Contains("2.1.0", StringComparison.Ordinal), "Linux 提示说明全局有仅 Windows 小版本");

        // Linux 旧版本 1.9.0 仍可定位到最近的 2.0.0 Linux 归档。
        var linuxUpgrade = await service.CheckPackageAsync("1.9.0", "iron-water/Fufucode", runtimeIdentifier: "linux-x64");
        checks.Equal(UpdateCheckStatus.UpdateAvailable, linuxUpgrade.Status, "Linux 1.9.0 发现可用的 2.0.0 大版本归档");
        checks.Equal("Fufucode-2.0.0-linux-x64.tar.gz", linuxUpgrade.Archive?.Name, "Linux 选中 linux-x64.tar.gz 归档");
        checks.Equal(linuxTarSha, linuxUpgrade.Archive?.Sha256, "Linux 归档携带 digest SHA-256");
    }

    private static async Task TestApplyZipHotSwitchAndSafetyAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-selfupdate-" + Guid.NewGuid().ToString("N")[..10]);
        var installRoot = Path.Combine(root, "install");
        var archiveDir = Path.Combine(root, "pkg-2.1.0");
        var zipPath = Path.Combine(root, "FufucodeNative.zip");
        try
        {
            // 构造模拟的 2.0.0 安装目录（含用户自定义可选扩展 + 旧版本目录）
            CreateMockInstall(installRoot, "2.0.0", isWindowsLayout: OperatingSystem.IsWindows());
            var userExtFile = Path.Combine(installRoot, "ext", "custom.user.plugin", "manifest.json");
            Directory.CreateDirectory(Path.GetDirectoryName(userExtFile)!);
            await File.WriteAllTextAsync(userExtFile, "{\"id\":\"custom.user.plugin\"}");
            await File.WriteAllTextAsync(Path.Combine(installRoot, "cli", "obsolete.dll"), "old-only");

            // 验证 ResolveInstallRoot 对各子目录有效且拒绝源码仓
            checks.Equal(Path.GetFullPath(installRoot), SelfUpdateInstaller.ResolveInstallRoot(Path.Combine(installRoot, "cli")),
                "ResolveInstallRoot 从 cli/ 定位安装根");
            var fuiRunningDir = OperatingSystem.IsWindows()
                ? Path.Combine(installRoot, "fui", "versions", "2.0.0")
                : Path.Combine(installRoot, "fui");
            var appRunningDir = OperatingSystem.IsWindows()
                ? Path.Combine(installRoot, "app", "versions", "2.0.0")
                : Path.Combine(installRoot, "app");
            checks.Equal(Path.GetFullPath(installRoot), SelfUpdateInstaller.ResolveInstallRoot(fuiRunningDir),
                "ResolveInstallRoot 从 fui 版本目录定位安装根");
            checks.Equal(Path.GetFullPath(installRoot), SelfUpdateInstaller.ResolveInstallRoot(appRunningDir),
                "ResolveInstallRoot 从 app 版本目录定位安装根");
            var fakeRepo = Path.Combine(root, "repo");
            Directory.CreateDirectory(Path.Combine(fakeRepo, "cli"));
            Directory.CreateDirectory(Path.Combine(fakeRepo, "fui"));
            await File.WriteAllTextAsync(Path.Combine(fakeRepo, "Fufucode.sln"), "");
            checks.Check(SelfUpdateInstaller.ResolveInstallRoot(Path.Combine(fakeRepo, "cli")) is null,
                "ResolveInstallRoot 拒绝将含 Fufucode.sln 的源码仓库识别为安装目录");

            // 构造 2.1.0 归档（含完整 integrity-native.sha256.json，Windows 下 app/fui/host 均带 current.txt）
            CreateMockInstall(archiveDir, "2.1.0", isWindowsLayout: OperatingSystem.IsWindows());
            WriteIntegrityManifest(archiveDir);
            ZipFile.CreateFromDirectory(archiveDir, zipPath);

            // 1) 即使桌面端正在运行（appRunningOverride=true）：App/FUI/Host 全量热切换、CLI/随包 ext 更新、用户扩展保留
            var runningBuild20 = BuildInfo.Read(fuiRunningDir)!;
            var runningAppBuild20 = BuildInfo.Read(appRunningDir)!;
            var res = SelfUpdateInstaller.ApplyArchive(
                zipPath, installRoot, stagingParentDir: Path.Combine(root, "staging"), appRunningOverride: true);
            checks.Check(res.Success, "桌面端运行中时版本化热切换自更新成功");
            checks.Equal("2.1.0", res.TargetVersion, "自更新识别目标版本 2.1.0");
            checks.Check(res.FuiRelaunchAvailable, "自更新完成后提示 FUI 可无缝重附着");
            checks.Check(res.AppRestartAvailable && !string.IsNullOrWhiteSpace(res.AppLauncherPath),
                "自更新完成后提示桌面端可重启切入新版");
            checks.Equal(ComponentUpdateState.HotSwitched,
                res.Components.First(c => c.Component == "fui").State, "FUI 以 HotSwitched 状态更新");
            checks.Equal(ComponentUpdateState.HotSwitched,
                res.Components.First(c => c.Component == "host").State, "FumoHost 以 HotSwitched 状态更新");
            if (OperatingSystem.IsWindows())
            {
                checks.Equal(ComponentUpdateState.HotSwitched,
                    res.Components.First(c => c.Component == "app").State, "Windows 版本化 app/ 在桌面端运行中仍可热切换");
                var appPtr = (await File.ReadAllTextAsync(Path.Combine(installRoot, "app", "current.txt"))).Trim();
                checks.Equal("versions/2.1.0/Fufucode.App.dll", appPtr, "app/current.txt 原子切换至 2.1.0");
                checks.Check(File.Exists(Path.Combine(installRoot, "app", "versions", "2.0.0", "Fufucode.App.dll")),
                    "旧版 app/versions/2.0.0 保留不破坏运行中桌面端");
                var ptr = (await File.ReadAllTextAsync(Path.Combine(installRoot, "fui", "current.txt"))).Trim();
                checks.Equal("versions/2.1.0/fui.dll", ptr, "fui/current.txt 原子切换至 2.1.0");
                checks.Check(File.Exists(Path.Combine(installRoot, "fui", "versions", "2.0.0", "fui.dll")),
                    "旧版 fui/versions/2.0.0 保留不破坏运行中 FUI");
                var hostPtr = (await File.ReadAllTextAsync(Path.Combine(installRoot, "host", "current.txt"))).Trim();
                checks.Equal("versions/2.1.0/FumoHost.dll", hostPtr, "host/current.txt 原子切换至 2.1.0");
            }
            else
            {
                checks.Equal(ComponentUpdateState.Updated,
                    res.Components.First(c => c.Component == "app").State, "Linux app/ 以原子覆盖完成更新");
            }
            checks.Equal("2.1.0", BuildInfo.Read(Path.Combine(installRoot, "cli"))?.Version, "CLI 已更新至 2.1.0");
            checks.Check(!File.Exists(Path.Combine(installRoot, "cli", "obsolete.dll")), "CLI 已清理旧版冗余文件");
            checks.Check(File.Exists(userExtFile), "用户自行安装的可选扩展 ext/custom.user.plugin 完好保留");

            // 验证旧 FUI / 旧桌面端进程均能准确探测待重启新版，且 CLI 目录不会误报
            var pendingFui = SelfUpdateInstaller.DetectPendingFuiRelaunch(fuiRunningDir, runningBuild20);
            checks.Check(pendingFui is not null && pendingFui.TargetVersion == "2.1.0",
                "DetectPendingFuiRelaunch 检测到旧 FUI 落后于已切换的 2.1.0");
            checks.Check(SelfUpdateInstaller.DetectPendingFuiRelaunch(Path.Combine(installRoot, "cli"), runningBuild20) is null,
                "DetectPendingFuiRelaunch 在 cli/ 目录下不误报");

            var pendingApp = SelfUpdateInstaller.DetectPendingAppRestart(appRunningDir, runningAppBuild20);
            checks.Check(pendingApp is not null && pendingApp.TargetVersion == "2.1.0",
                "DetectPendingAppRestart 检测到旧桌面端落后于已切换的 2.1.0");
            checks.Check(SelfUpdateInstaller.DetectPendingAppRestart(Path.Combine(installRoot, "cli"), runningAppBuild20) is null,
                "DetectPendingAppRestart 在 cli/ 目录下不误报");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task TestAppFlatToVersionedMigrationAndLegacyFallbackAsync(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "fufucode-app-migrate-" + Guid.NewGuid().ToString("N")[..10]);
        var installRoot = Path.Combine(root, "install");
        var legacyPkgDir = Path.Combine(root, "legacy-pkg-2.0.5");
        var legacyZip = Path.Combine(root, "legacy-2.0.5.zip");
        var versionedPkgDir = Path.Combine(root, "versioned-pkg-2.1.0");
        var versionedZip = Path.Combine(root, "versioned-2.1.0.zip");
        try
        {
            // 构造旧版平铺 app/ 安装（模拟 v2.2.0 升级前）
            CreateMockInstall(installRoot, "2.0.0", isWindowsLayout: true, versionedApp: false);
            var oldAppDir = Path.Combine(installRoot, "app");
            var oldAppBuild = BuildInfo.Read(oldAppDir)!;

            // 1) 旧平铺归档在桌面端运行中（appRunningOverride=true）时必须继续安全跳过
            CreateMockInstall(legacyPkgDir, "2.0.5", isWindowsLayout: true, versionedApp: false);
            WriteIntegrityManifest(legacyPkgDir);
            ZipFile.CreateFromDirectory(legacyPkgDir, legacyZip);

            var legacyDeferred = SelfUpdateInstaller.ApplyArchive(
                legacyZip, installRoot, scope: UpdateComponentScope.App,
                stagingParentDir: Path.Combine(root, "staging"), appRunningOverride: true);
            checks.Equal(ComponentUpdateState.Deferred,
                legacyDeferred.Components.First(c => c.Component == "app").State,
                "旧平铺归档在桌面端运行中时仍安全延后 app/");
            checks.Equal("2.0.0", BuildInfo.Read(oldAppDir)?.Version, "旧平铺归档跳过时不改动原有 2.0.0 桌面端");

            // 2) 新版本化归档可直接把旧平铺安装一次性迁移为 versions/2.1.0 + current.txt + 新存根
            CreateMockInstall(versionedPkgDir, "2.1.0", isWindowsLayout: true, versionedApp: true);
            await File.WriteAllTextAsync(Path.Combine(versionedPkgDir, "app", "Fufucode.App.exe"), "stub-app-pointer-aware");
            WriteIntegrityManifest(versionedPkgDir);
            ZipFile.CreateFromDirectory(versionedPkgDir, versionedZip);

            var migrated = SelfUpdateInstaller.ApplyArchive(
                versionedZip, installRoot, scope: UpdateComponentScope.App,
                stagingParentDir: Path.Combine(root, "staging"), appRunningOverride: true);
            checks.Equal(ComponentUpdateState.HotSwitched,
                migrated.Components.First(c => c.Component == "app").State,
                "旧平铺 app/ 可直接由版本化归档一次性热迁移");
            checks.Equal("stub-app-pointer-aware",
                await File.ReadAllTextAsync(Path.Combine(oldAppDir, "Fufucode.App.exe")),
                "一次性迁移同步替换为支持 current.txt 的新存根");
            var ptr = (await File.ReadAllTextAsync(Path.Combine(oldAppDir, "current.txt"))).Trim();
            checks.Equal("versions/2.1.0/Fufucode.App.dll", ptr, "迁移后写入 app/current.txt");
            var pendingFromFlat = SelfUpdateInstaller.DetectPendingAppRestart(oldAppDir, oldAppBuild);
            checks.Check(pendingFromFlat is not null && pendingFromFlat.TargetVersion == "2.1.0",
                "旧平铺运行中的桌面端能探测到刚迁移完成的 2.1.0 版本");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task TestApplyTarGzAndTamperRejectionAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-selfupdate-tar-" + Guid.NewGuid().ToString("N")[..10]);
        var installRoot = Path.Combine(root, "install");
        var pkgRoot = Path.Combine(root, "fufucode-linux-x64");
        var tarGzPath = Path.Combine(root, "Fufucode-2.2.0-linux-x64.tar.gz");
        try
        {
            CreateMockInstall(installRoot, "2.0.0", isWindowsLayout: OperatingSystem.IsWindows());
            CreateMockInstall(pkgRoot, "2.2.0", isWindowsLayout: false);
            WriteIntegrityManifest(pkgRoot);

            // 使用纯 .NET 生成带顶层目录的 .tar.gz（模拟 Linux 发布包）
            await using (var fs = File.Create(tarGzPath))
            await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            await using (var tar = new TarWriter(gz, TarEntryFormat.Pax))
            {
                foreach (var file in Directory.EnumerateFiles(pkgRoot, "*", SearchOption.AllDirectories))
                {
                    var rel = "fufucode-linux-x64/" + Path.GetRelativePath(pkgRoot, file).Replace('\\', '/');
                    tar.WriteEntry(file, rel);
                }
            }

            // 远程地址缺少 SHA-256 必须被拒绝
            var rejectedRemote = false;
            try
            {
                await SelfUpdateInstaller.DownloadArchiveAsync(
                    "https://example.invalid/pkg.tar.gz", Path.Combine(root, "dl"), expectedSha256: null);
            }
            catch (InvalidDataException) { rejectedRemote = true; }
            checks.Check(rejectedRemote, "远程归档缺少 SHA-256 时强制拒绝下载");

            // 应用 tar.gz 成功更新
            var tarRes = SelfUpdateInstaller.ApplyArchive(
                tarGzPath, installRoot, stagingParentDir: Path.Combine(root, "staging"), appRunningOverride: false);
            checks.Check(tarRes.Success && tarRes.TargetVersion == "2.2.0", "纯 .NET TarReader 解压并应用单顶层目录 tar.gz");
            checks.Equal("2.2.0", BuildInfo.Read(Path.Combine(installRoot, "cli"))?.Version, "tar.gz 更新后 CLI 版本为 2.2.0");

            // 篡改归档内文件但保留旧 integrity-native.sha256.json → 必须在动安装目录前失败
            var badZip = Path.Combine(root, "tampered.zip");
            await File.WriteAllTextAsync(Path.Combine(pkgRoot, "cli", "Fufucode.Cli.dll"), "TAMPERED-CONTENT");
            ZipFile.CreateFromDirectory(pkgRoot, badZip);
            var tamperedFailed = false;
            try
            {
                SelfUpdateInstaller.ApplyArchive(
                    badZip, installRoot, stagingParentDir: Path.Combine(root, "staging"), appRunningOverride: false);
            }
            catch (InvalidDataException) { tamperedFailed = true; }
            checks.Check(tamperedFailed, "归档内容与 integrity-native.sha256.json 不符时拒绝应用");
            checks.Check((await File.ReadAllTextAsync(Path.Combine(installRoot, "cli", "Fufucode.Cli.dll"))) != "TAMPERED-CONTENT",
                "完整性校验失败时安装目录一字节未改");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    internal static void CreateMockInstall(string dir, string version, bool isWindowsLayout, bool versionedApp = true)
    {
        Directory.CreateDirectory(Path.Combine(dir, "cli"));
        Directory.CreateDirectory(Path.Combine(dir, "app"));
        Directory.CreateDirectory(Path.Combine(dir, "ext", "chat.interactive-ui"));

        var build = new BuildInfo(version, DateTimeOffset.UtcNow, "github", "iron-water/Fufucode", "abcdef123456");
        build.Write(Path.Combine(dir, "cli"));

        File.WriteAllText(Path.Combine(dir, "cli", "Fufucode.Cli.dll"), $"cli-{version}");
        File.WriteAllText(Path.Combine(dir, "ext", "chat.interactive-ui", "manifest.json"),
            $"{{\"id\":\"chat.interactive-ui\",\"version\":\"{version}\"}}");

        if (isWindowsLayout)
        {
            if (versionedApp)
            {
                var appVer = Path.Combine(dir, "app", "versions", version);
                Directory.CreateDirectory(appVer);
                build.Write(appVer);
                File.WriteAllText(Path.Combine(appVer, "Fufucode.App.dll"), $"app-{version}");
                File.WriteAllText(Path.Combine(dir, "app", "Fufucode.App.exe"), "stub-app");
                File.WriteAllText(Path.Combine(dir, "app", "current.txt"), $"versions/{version}/Fufucode.App.dll\n", Encoding.ASCII);
            }
            else
            {
                build.Write(Path.Combine(dir, "app"));
                File.WriteAllText(Path.Combine(dir, "app", "Fufucode.App.dll"), $"app-{version}");
                File.WriteAllText(Path.Combine(dir, "app", "Fufucode.App.exe"), "stub-app-legacy");
            }

            var fuiVer = Path.Combine(dir, "fui", "versions", version);
            var hostVer = Path.Combine(dir, "host", "versions", version);
            Directory.CreateDirectory(fuiVer);
            Directory.CreateDirectory(hostVer);
            build.Write(fuiVer);
            build.Write(hostVer);
            File.WriteAllText(Path.Combine(fuiVer, "fui.dll"), $"fui-{version}");
            File.WriteAllText(Path.Combine(hostVer, "FumoHost.dll"), $"host-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui.exe"), "stub-fui");
            File.WriteAllText(Path.Combine(dir, "fui", "current.txt"), $"versions/{version}/fui.dll\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "host", "FumoHost.exe"), "stub-host");
            File.WriteAllText(Path.Combine(dir, "host", "current.txt"), $"versions/{version}/FumoHost.dll\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "Fufucode.exe"), "launcher");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(dir, "fui"));
            Directory.CreateDirectory(Path.Combine(dir, "host"));
            Directory.CreateDirectory(Path.Combine(dir, "bin"));
            build.Write(Path.Combine(dir, "app"));
            build.Write(Path.Combine(dir, "fui"));
            build.Write(Path.Combine(dir, "host"));
            File.WriteAllText(Path.Combine(dir, "app", "Fufucode.App.dll"), $"app-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui.dll"), $"fui-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui"), $"fui-bin-{version}");
            File.WriteAllText(Path.Combine(dir, "host", "FumoHost.dll"), $"host-{version}");
            File.WriteAllText(Path.Combine(dir, "bin", "fui"), "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(dir, "bin", "fufucode"), "#!/bin/sh\n");
        }
    }

    internal static void WriteIntegrityManifest(string packageRoot)
    {
        var entries = new List<object>();
        foreach (var file in Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(packageRoot, file).Replace('\\', '/');
            if (string.Equals(rel, "integrity-native.sha256.json", StringComparison.OrdinalIgnoreCase)) continue;
            var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
            entries.Add(new { path = rel, sha256 = sha });
        }
        var json = JsonSerializer.Serialize(new { format = 1, files = entries }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(packageRoot, "integrity-native.sha256.json"), json, Encoding.UTF8);
    }
}
