using Fufucode.Core;
using Fufucode.Core.Hosting;
using Fufucode.Daemon;

namespace Fufucode.Fui.Tests;

/// <summary>
/// 项目信任闸门：有受保护资源的未决项目先在终端问人类，决定经宿主落盘到 <c>desktop.db</c>，
/// 同一个项目之后不再追问；放弃则不记录任何决定；旧宿主不提供信任查询时如实降级。
/// </summary>
internal static class ProjectTrustTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-trust-");
        var previousRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var plain = root.CreateSubdirectory("plain").FullName;
            var risky = root.CreateSubdirectory("risky").FullName;
            Directory.CreateDirectory(Path.Combine(risky, ".agents", "skills"));
            await using var host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
            var options = new RemoteSessionOptions(layout, "fui") { StartHost = false, ClientId = "trust" };
            Task<FuiTrustGate> Gate(string path, Func<ProjectTrustStatus, ProjectTrustDecision?> ask) =>
                FuiProjectTrust.EnsureAsync(options, path, ct, ask);

            // 没有受保护资源：不问，也不落盘任何决定。
            var asked = 0;
            RuntimeTests.Check(await Gate(plain, _ => { asked++; return ProjectTrustDecision.DoNotTrust; }) == FuiTrustGate.Proceed,
                "受保护资源为空的项目没有放行");
            RuntimeTests.Check(asked == 0 && host.Hub.Manager.GetProjectTrustStatus(plain).Decision is null,
                "受保护资源为空的项目仍追问或落盘了决定");

            // 受保护资源未决：问一次，人类信任后决定落盘。
            ProjectTrustStatus? prompted = null;
            RuntimeTests.Check(await Gate(risky, status => { prompted = status; return ProjectTrustDecision.Trust; }) ==
                FuiTrustGate.Proceed, "选择信任后没有放行");
            RuntimeTests.Check(prompted is { ProtectedResources.Count: > 0 } seen && seen.ProjectPath == risky,
                "询问拿到的不是该项目的受保护资源");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(risky).Decision == ProjectTrustDecision.Trust,
                "信任决定没有落盘");

            // 已有决定：不再追问。
            asked = 0;
            RuntimeTests.Check(await Gate(risky, _ => { asked++; return null; }) == FuiTrustGate.Proceed, "已有决定的项目没有放行");
            RuntimeTests.Check(asked == 0, "已有决定的项目又问了一次");

            // 放弃：不记录决定，下次还会问。
            var declined = root.CreateSubdirectory("declined").FullName;
            var pi = Directory.CreateDirectory(Path.Combine(declined, ".pi")).FullName;
            File.WriteAllText(Path.Combine(pi, "settings.json"), "{}");
            RuntimeTests.Check(await Gate(declined, _ => null) == FuiTrustGate.Quit, "放弃没有拦住启动");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(declined).Decision is null, "放弃仍落盘了决定");

            // 不信任也是决定：跳过项目资源、照常启动，之后不再追问。
            RuntimeTests.Check(await Gate(declined, _ => ProjectTrustDecision.DoNotTrust) == FuiTrustGate.Proceed,
                "记录不信任后没有放行");
            asked = 0;
            RuntimeTests.Check(await Gate(declined, _ => { asked++; return null; }) == FuiTrustGate.Proceed && asked == 0,
                "已记录的不信任决定又问了一次");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(declined).Decision == ProjectTrustDecision.DoNotTrust,
                "不信任决定没有落盘");

            // 不存在的目录不追问（留给后续打开路径自己报错）。
            asked = 0;
            RuntimeTests.Check(await Gate(Path.Combine(root.FullName, "absent"), _ => { asked++; return null; }) ==
                FuiTrustGate.Proceed, "不存在的目录被拿去追问");
            RuntimeTests.Check(asked == 0, "不存在的目录被拿去追问");

            // 宿主不在线（或旧宿主没有 project.trust）：如实降级，不在启动期硬挡。
            var legacy = new RemoteSessionOptions(layout, "fui") { StartHost = false, ClientId = "legacy" };
            await host.DisposeAsync();
            RuntimeTests.Check(await FuiProjectTrust.EnsureAsync(legacy, risky, ct, _ => null) == FuiTrustGate.Proceed,
                "宿主不在线时没有放行");

            CheckPrompt(new ProjectTrustStatus(risky, null,
            [
                Path.Combine(risky, ".agents", "skills"),
                Path.Combine(Path.GetTempPath(), "shared-skills"),
            ]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, previousRoot);
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckPrompt(ProjectTrustStatus status)
    {
        var lines = FuiTrustPrompt.Lines(status);
        RuntimeTests.Check(lines.Any(line => line.Contains(status.ProjectPath)), "提示里没有项目路径");
        RuntimeTests.Check(lines.Any(line => line.Contains(Path.Combine(".agents", "skills")) &&
            !line.Contains(status.ProjectPath)), "项目内资源没有显示为相对路径");
        RuntimeTests.Check(lines.Any(line => line.Contains(Path.Combine(Path.GetTempPath(), "shared-skills"))),
            "项目外资源丢了绝对路径");
        RuntimeTests.Check(lines.Any(line => line.Contains("1  信任此项目", StringComparison.Ordinal)) &&
            lines.Any(line => line.Contains("2  不信任此项目", StringComparison.Ordinal)) &&
            lines.Any(line => line.Contains("3  退出", StringComparison.Ordinal)), "选项文案缺失");

        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('y', ConsoleKey.Y)) == FuiTrustPrompt.Choice.Trust, "y 不是信任");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('1', ConsoleKey.D1)) == FuiTrustPrompt.Choice.Trust, "1 不是信任");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('n', ConsoleKey.N)) == FuiTrustPrompt.Choice.DoNotTrust, "n 不是不信任");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('2', ConsoleKey.D2)) == FuiTrustPrompt.Choice.DoNotTrust, "2 不是不信任");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('q', ConsoleKey.Q)) == FuiTrustPrompt.Choice.Quit, "q 不是退出");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('3', ConsoleKey.D3)) == FuiTrustPrompt.Choice.Quit, "3 不是退出");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('\u001b', ConsoleKey.Escape)) == FuiTrustPrompt.Choice.Quit, "Esc 不是退出");
        RuntimeTests.Check(FuiTrustPrompt.ChoiceFor(Key('x', ConsoleKey.X)) is null, "无关按键被当成选择");
    }

    private static ConsoleKeyInfo Key(char keyChar, ConsoleKey key) => new(keyChar, key, false, false, false);
}
