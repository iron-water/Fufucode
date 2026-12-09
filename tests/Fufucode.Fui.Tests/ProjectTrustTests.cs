using Fufucode.Core;
using Fufucode.Daemon;

namespace Fufucode.Fui.Tests;

/// <summary>
/// 项目信任闸门：有受保护资源的未决项目先在终端问人类，决定直接落 <c>desktop.db</c>，
/// 同一份偏好宿主下一回合就读到（不需要宿主重启），之后不再追问；放弃则不记录任何决定。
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
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = timeout.Token;
            var plain = root.CreateSubdirectory("plain").FullName;
            var risky = root.CreateSubdirectory("risky").FullName;
            Directory.CreateDirectory(Path.Combine(risky, ".agents", "skills"));
            await using var host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
            var metadata = new DesktopMetadataStore(layout);
            FuiTrustGate Gate(string path, Func<ProjectTrustStatus, ProjectTrustDecision?> ask) =>
                FuiProjectTrust.Ensure(metadata, layout.Root, path, ask);

            // 没有受保护资源：不问，也不落盘任何决定。
            var asked = 0;
            RuntimeTests.Check(Gate(plain, _ => { asked++; return ProjectTrustDecision.DoNotTrust; }) == FuiTrustGate.Proceed,
                "受保护资源为空的项目没有放行");
            RuntimeTests.Check(asked == 0 && host.Hub.Manager.GetProjectTrustStatus(plain).Decision is null,
                "受保护资源为空的项目仍追问或落盘了决定");

            // 受保护资源未决：不回决定就建不了会话（宿主自己的判定）。
            await RuntimeTests.Reject<InvalidOperationException>(() =>
                FumoTuiSession.OpenAsync(risky, layout.Root, null, false, ct));

            // 问一次，人类信任后决定落盘，宿主下一个请求就读到。
            ProjectTrustStatus? prompted = null;
            RuntimeTests.Check(Gate(risky, status => { prompted = status; return ProjectTrustDecision.Trust; }) ==
                FuiTrustGate.Proceed, "选择信任后没有放行");
            RuntimeTests.Check(prompted is { ProtectedResources.Count: > 0 } seen && seen.ProjectPath == risky,
                "询问拿到的不是该项目的受保护资源");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(risky).Decision == ProjectTrustDecision.Trust,
                "宿主角看不到刚写入的信任决定");
            var trusted = await FumoTuiSession.OpenAsync(risky, layout.Root, null, false, ct);
            RuntimeTests.Check(trusted.Id.Length > 0, "信任后仍开不起会话");
            await trusted.DisposeAsync();

            // 已有决定：不再追问。
            asked = 0;
            RuntimeTests.Check(Gate(risky, _ => { asked++; return null; }) == FuiTrustGate.Proceed, "已有决定的项目没有放行");
            RuntimeTests.Check(asked == 0, "已有决定的项目又问了一次");

            // 放弃：不记录决定，下次还会问，会话照旧开不起来。
            var declined = root.CreateSubdirectory("declined").FullName;
            var pi = Directory.CreateDirectory(Path.Combine(declined, ".pi")).FullName;
            File.WriteAllText(Path.Combine(pi, "settings.json"), "{}");
            RuntimeTests.Check(Gate(declined, _ => null) == FuiTrustGate.Quit, "放弃没有拦住启动");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(declined).Decision is null, "放弃仍落盘了决定");

            // 不信任也是决定：跳过项目资源、照常启动，之后不再追问。
            RuntimeTests.Check(Gate(declined, _ => ProjectTrustDecision.DoNotTrust) == FuiTrustGate.Proceed,
                "记录不信任后没有放行");
            asked = 0;
            RuntimeTests.Check(Gate(declined, _ => { asked++; return null; }) == FuiTrustGate.Proceed && asked == 0,
                "已记录的不信任决定又问了一次");
            RuntimeTests.Check(host.Hub.Manager.GetProjectTrustStatus(declined).Decision == ProjectTrustDecision.DoNotTrust,
                "不信任决定没有落盘");
            var refused = await FumoTuiSession.OpenAsync(declined, layout.Root, null, false, ct);
            RuntimeTests.Check(refused.Id.Length > 0, "记录不信任后仍开不起会话");
            await refused.DisposeAsync();

            // 不存在的目录不追问（留给后续打开路径自己报错）。
            asked = 0;
            RuntimeTests.Check(Gate(Path.Combine(root.FullName, "absent"), _ => { asked++; return null; }) ==
                FuiTrustGate.Proceed, "不存在的目录没有放行");
            RuntimeTests.Check(asked == 0, "不存在的目录被拿去追问");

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
