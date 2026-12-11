using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core.Updates;

internal static class CliUpdateTests
{
    public static async Task RunAsync()
    {
        void Check(bool ok, string msg)
        {
            if (!ok) throw new Exception("FAIL CliUpdateTests: " + msg);
            Console.WriteLine("PASS cli update: " + msg);
        }

        // 1. CliOptions 解析 update 子命令与参数
        var helpOpt = CliOptions.Parse(["update", "--help"]);
        Check(helpOpt.Command == "update" && helpOpt.Help, "fufucode update --help 正确解析");
        var applyOpt = CliOptions.Parse(["update", "apply", "--from", "pkg.zip", "--component", "fui", "--json"]);
        Check(applyOpt.Command == "update" && applyOpt.Json && applyOpt.Arguments.Count == 5,
            "fufucode update apply 参数透传至 CliUpdateCommands");

        var root = Path.Combine(Path.GetTempPath(), "fufucode-cli-update-" + Guid.NewGuid().ToString("N")[..10]);
        var installRoot = Path.Combine(root, "install");
        var dataRoot = Path.Combine(root, "data");
        var pkgDir = Path.Combine(root, "pkg-2.1.0");
        var zipPath = Path.Combine(root, "FuFuCodeNative.zip");
        Directory.CreateDirectory(dataRoot);
        try
        {
            // 2. 本地构建不带 --repo 执行 check → exit 2 + not_release_build
            var localBuild = new BuildInfo("2.0.0", DateTimeOffset.UtcNow, "local", Commit: "aaa1111");
            var swLocal = new StringWriter();
            var localExit = await CliUpdateCommands.RunAsync(
                CliOptions.Parse(["update", "check", "--json", "--app-data", dataRoot]),
                swLocal, CancellationToken.None, buildOverride: localBuild);
            Check(localExit == 2 && swLocal.ToString().Contains("not_release_build", StringComparison.Ordinal),
                "本地开发构建无 --repo 时明确返回 not_release_build（exit 2）");

            // 3. 发布构建通过 UpdateService 检查更新（离线 stub）
            var zipSha = new string('a', 64);
            var releaseJson = $$"""
            {
              "tag_name": "v2.1.0",
              "draft": false,
              "prerelease": false,
              "body": "Minor update",
              "published_at": "2026-12-08T10:00:00Z",
              "assets": [
                {"name": "FuFuCodeNative.zip", "browser_download_url": "https://example.invalid/FuFuCodeNative.zip", "size": 2048, "digest": "sha256:{{zipSha}}"}
              ]
            }
            """;
            var releaseBuild = new BuildInfo("2.0.0", DateTimeOffset.UtcNow, "github", "iron-water/FuFuCode", "bbb2222");
            using var stubService = new UpdateService(new HttpClient(new StubHandler(releaseJson)));
            var swCheck = new StringWriter();
            var checkExit = await CliUpdateCommands.RunAsync(
                CliOptions.Parse(["update", "check", "--json", "--app-data", dataRoot]),
                swCheck, CancellationToken.None, updateServiceOverride: stubService, buildOverride: releaseBuild);
            Check(checkExit == 0, "发布构建 update check 返回 0");
            using (var doc = JsonDocument.Parse(swCheck.ToString()))
            {
                Check(doc.RootElement.GetProperty("status").GetString() == "UpdateAvailable", "JSON 状态为 UpdateAvailable");
                Check(doc.RootElement.GetProperty("targetVersion").GetString() == "2.1.0", "JSON 目标版本为 2.1.0");
            }

            // 4. 构造安装目录与 2.1.0 zip，端到端执行 fufucode update apply --from ... --sha256 ... --install-root ...
            CreateInstall(installRoot, "2.0.0");
            CreateInstall(pkgDir, "2.1.0");
            ZipFile.CreateFromDirectory(pkgDir, zipPath);
            var actualSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zipPath))).ToLowerInvariant();

            // 错误 SHA-256 必须失败
            var badShaRejected = false;
            try
            {
                await CliUpdateCommands.RunAsync(
                    CliOptions.Parse(["update", "apply", "--from", zipPath, "--sha256", new string('0', 64),
                        "--install-root", installRoot, "--app-data", dataRoot, "--json"]),
                    new StringWriter(), CancellationToken.None, buildOverride: releaseBuild);
            }
            catch (InvalidDataException) { badShaRejected = true; }
            Check(badShaRejected, "错误 --sha256 被拒绝");

            // 仅更新 fui 组件：cli 与 app 保持 2.0.0，fui 热切至 2.1.0
            var swFuiOnly = new StringWriter();
            var fuiExit = await CliUpdateCommands.RunAsync(
                CliOptions.Parse(["update", "apply", "--from", zipPath, "--sha256", actualSha,
                    "--component", "fui", "--install-root", installRoot, "--app-data", dataRoot, "--json"]),
                swFuiOnly, CancellationToken.None, buildOverride: releaseBuild);
            Check(fuiExit == 0, "--component fui 返回 0");
            Check(BuildInfo.Read(Path.Combine(installRoot, "cli"))?.Version == "2.0.0", "--component fui 不触碰 cli/");
            if (OperatingSystem.IsWindows())
            {
                var ptr = (await File.ReadAllTextAsync(Path.Combine(installRoot, "fui", "current.txt"))).Trim();
                Check(ptr == "versions/2.1.0/fui.dll", "--component fui 原子更新 fui/current.txt");
            }

            // 全量 apply：cli / host / app / fui 全部更新至 2.1.0
            var swFull = new StringWriter();
            var fullExit = await CliUpdateCommands.RunAsync(
                CliOptions.Parse(["update", "apply", "--from", zipPath, "--sha256", actualSha,
                    "--install-root", installRoot, "--app-data", dataRoot, "--json"]),
                swFull, CancellationToken.None, buildOverride: releaseBuild);
            Check(fullExit == 0, "全量 update apply 返回 0");
            using (var doc = JsonDocument.Parse(swFull.ToString()))
            {
                Check(doc.RootElement.GetProperty("ok").GetBoolean(), "全量 apply JSON ok=true");
                Check(doc.RootElement.GetProperty("fuiRelaunchAvailable").GetBoolean(), "JSON 报告 fuiRelaunchAvailable=true");
                Check(doc.RootElement.GetProperty("appRestartAvailable").GetBoolean(), "JSON 报告 appRestartAvailable=true");
            }
            Check(BuildInfo.Read(Path.Combine(installRoot, "cli"))?.Version == "2.1.0", "全量 apply 更新 cli/ 至 2.1.0");
            if (OperatingSystem.IsWindows())
            {
                var appPtr = (await File.ReadAllTextAsync(Path.Combine(installRoot, "app", "current.txt"))).Trim();
                Check(appPtr == "versions/2.1.0/FuFuCode.App.dll", "全量 apply 原子切换 app/current.txt 至 2.1.0");
                Check(BuildInfo.Read(Path.Combine(installRoot, "app", "versions", "2.1.0"))?.Version == "2.1.0",
                    "全量 apply 写入 app/versions/2.1.0/build-info.json");
            }
            else
            {
                Check(BuildInfo.Read(Path.Combine(installRoot, "app"))?.Version == "2.1.0", "全量 apply 更新 app/ 至 2.1.0");
            }
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static void CreateInstall(string dir, string version)
    {
        Directory.CreateDirectory(Path.Combine(dir, "cli"));
        Directory.CreateDirectory(Path.Combine(dir, "app"));
        Directory.CreateDirectory(Path.Combine(dir, "ext", "chat.interactive-ui"));
        var build = new BuildInfo(version, DateTimeOffset.UtcNow, "github", "iron-water/FuFuCode", "1234abcd");
        build.Write(Path.Combine(dir, "cli"));
        File.WriteAllText(Path.Combine(dir, "cli", "FuFuCode.Cli.dll"), $"cli-{version}");
        File.WriteAllText(Path.Combine(dir, "ext", "chat.interactive-ui", "manifest.json"), $"{{\"id\":\"chat.interactive-ui\",\"version\":\"{version}\"}}");
        if (OperatingSystem.IsWindows())
        {
            var appVer = Path.Combine(dir, "app", "versions", version);
            var fuiVer = Path.Combine(dir, "fui", "versions", version);
            var hostVer = Path.Combine(dir, "host", "versions", version);
            Directory.CreateDirectory(appVer);
            Directory.CreateDirectory(fuiVer);
            Directory.CreateDirectory(hostVer);
            build.Write(appVer);
            build.Write(fuiVer);
            build.Write(hostVer);
            File.WriteAllText(Path.Combine(appVer, "FuFuCode.App.dll"), $"app-{version}");
            File.WriteAllText(Path.Combine(dir, "app", "FuFuCode.App.exe"), "stub-app");
            File.WriteAllText(Path.Combine(dir, "app", "current.txt"), $"versions/{version}/FuFuCode.App.dll\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(fuiVer, "fui.dll"), $"fui-{version}");
            File.WriteAllText(Path.Combine(hostVer, "FumoHost.dll"), $"host-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui.exe"), "stub-fui");
            File.WriteAllText(Path.Combine(dir, "fui", "current.txt"), $"versions/{version}/fui.dll\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "host", "FumoHost.exe"), "stub-host");
            File.WriteAllText(Path.Combine(dir, "host", "current.txt"), $"versions/{version}/FumoHost.dll\n", Encoding.ASCII);
            File.WriteAllText(Path.Combine(dir, "FuFuCode.exe"), "launcher");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(dir, "fui"));
            Directory.CreateDirectory(Path.Combine(dir, "host"));
            Directory.CreateDirectory(Path.Combine(dir, "bin"));
            build.Write(Path.Combine(dir, "app"));
            build.Write(Path.Combine(dir, "fui"));
            build.Write(Path.Combine(dir, "host"));
            File.WriteAllText(Path.Combine(dir, "app", "FuFuCode.App.dll"), $"app-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui.dll"), $"fui-{version}");
            File.WriteAllText(Path.Combine(dir, "fui", "fui"), $"fui-{version}");
            File.WriteAllText(Path.Combine(dir, "host", "FumoHost.dll"), $"host-{version}");
            File.WriteAllText(Path.Combine(dir, "bin", "fui"), "#!/bin/sh\n");
            File.WriteAllText(Path.Combine(dir, "bin", "fufucode"), "#!/bin/sh\n");
        }
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }
}
