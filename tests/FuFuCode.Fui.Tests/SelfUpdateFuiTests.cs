using System.Threading.Channels;
using FuFuCode.Core.Updates;

namespace FuFuCode.Fui.Tests;

internal static class SelfUpdateFuiTests
{
    public static async Task RunAsync()
    {
        CheckCommandRegistrationAndDocs();
        CheckArgumentParsing();
        await CheckStagedRelaunchAndAsyncApplyAsync();
    }

    private static void CheckCommandRegistrationAndDocs()
    {
        var cmd = FuiCommands.Get("update");
        Check(cmd is not null && cmd.Id == "update", "/update 命令已注册到 FuiCommands");
        var doc = FuiCommandDocs.BuildDetail(cmd!);
        Check(doc.Contains("/update", StringComparison.Ordinal) && doc.Contains("relaunch", StringComparison.Ordinal),
            "/update 命令在 FuiCommandDocs 中具备完整帮助文档");
    }

    private static void CheckArgumentParsing()
    {
        var def = TuiController.ParseUpdateCommandArgs("");
        Check(def is { Action: "apply", Scope: UpdateComponentScope.All, Force: false }, "无参 /update 默认 apply all");

        var chk = TuiController.ParseUpdateCommandArgs("check --prerelease --repo owner/repo");
        Check(chk is { Action: "check", PreRelease: true, Repository: "owner/repo" }, "/update check 参数解析正确");

        var rel = TuiController.ParseUpdateCommandArgs("reload");
        Check(rel.Action == "relaunch", "/update reload 映射为 relaunch");

        var from = TuiController.ParseUpdateCommandArgs("--from \"C:/my path/FuFuCodeNative.zip\" --component fui --force");
        Check(from is { Action: "apply", From: "C:/my path/FuFuCodeNative.zip", Scope: UpdateComponentScope.Fui, Force: true },
            "带引号 --from 与 --component 解析正确");

        var badThrown = false;
        try { TuiController.ParseUpdateCommandArgs("unknown-sub"); }
        catch (ArgumentException) { badThrown = true; }
        Check(badThrown, "未知 /update 子命令抛 ArgumentException");
    }

    private static async Task CheckStagedRelaunchAndAsyncApplyAsync()
    {
        // 1. 磁盘已就绪新版时，/update 立即触发原地热重附着，并保持 StopOnExit=false（不中断后台回合）
        var session1 = new FakeUpdateSession();
        var ui1 = new TuiController(session1, CancellationToken.None, dataRoot: "C:/isolated-data", checkpointsMode: "off");
        ui1.PendingRelaunchDetectorForTests = () => new PendingFuiUpdateInfo(
            "C:/install", "C:/install/fui/versions/2.0.0", "C:/install/fui/versions/2.1.0",
            "2.0.0", "2.1.0", "C:/install/fui/fui.exe");
        Submit(ui1, "/update");
        ui1.Update();
        Check(ui1.Exiting && !ui1.StopOnExit, "检测到已就绪新版后立即退出以便重附着且不停止后台任务");
        Check(ui1.PendingRelaunch is { ExecutablePath: "C:/install/fui/fui.exe", TargetVersion: "2.1.0" },
            "PendingRelaunch 指向正确启动器与目标版本");
        var args1 = ui1.PendingRelaunch!.Arguments;
        Check(HasPair(args1, "--project", session1.Project) &&
              HasPair(args1, "--session", session1.Id) &&
              HasPair(args1, "--app-data", "C:/isolated-data") &&
              HasPair(args1, "--checkpoints", "off"),
            "原地重附着保留 --project、--session、--app-data 与 --checkpoints");

        // 2. /update check 异步执行并写入提示消息，不触发退出
        var session2 = new FakeUpdateSession();
        var ui2 = new TuiController(session2, CancellationToken.None);
        ui2.PendingRelaunchDetectorForTests = () => null;
        ui2.UpdateExecutorForTests = (req, _) => Task.FromResult(new FuiUpdateOutcome(
            Notice: $"checked:{req.Action}:up-to-date"));
        Submit(ui2, "/update check");
        await WaitUntilAsync(ui2, () => ui2.View().Lines.Any(l => l.Text.Contains("checked:check:up-to-date", StringComparison.Ordinal)));
        Check(!ui2.Exiting && ui2.PendingRelaunch is null, "/update check 仅输出检查结果不退出");

        // 3. /update apply 完成后若返回 RelaunchExecutable，触发无缝重附着
        var session3 = new FakeUpdateSession();
        var ui3 = new TuiController(session3, CancellationToken.None, dataRoot: "C:/data3");
        ui3.PendingRelaunchDetectorForTests = () => null;
        ui3.UpdateExecutorForTests = (_, _) => Task.FromResult(new FuiUpdateOutcome(
            Notice: "已更新至 v2.2.0",
            RelaunchExecutable: "C:/install/fui/fui.exe",
            TargetVersion: "2.2.0"));
        Submit(ui3, "/update");
        await WaitUntilAsync(ui3, () => ui3.Exiting);
        Check(ui3.PendingRelaunch is { ExecutablePath: "C:/install/fui/fui.exe", TargetVersion: "2.2.0" } && !ui3.StopOnExit,
            "/update 异步更新完成后自动触发原地无缝重附着");
    }

    private static void Submit(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 40);
        ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 20, 40);
    }

    private static async Task WaitUntilAsync(TuiController ui, Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            ui.Update();
            if (predicate()) return;
            await Task.Delay(15);
        }
        throw new TimeoutException("SelfUpdateFuiTests timed out waiting for async update job.");
    }

    private static bool HasPair(IReadOnlyList<string> args, string flag, string value)
    {
        for (var i = 0; i + 1 < args.Count; i++)
            if (args[i] == flag && args[i + 1] == value)
                return true;
        return false;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SelfUpdateFuiTests failed: " + message);
    }

    private sealed class FakeUpdateSession : ITuiSession
    {
        private readonly Channel<TuiEvent> _channel = Channel.CreateUnbounded<TuiEvent>();
        public string Project => "C:/demo/project";
        public string Id => "sess-update-01";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _channel.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
