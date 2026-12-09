using Fufucode.Core;
using Fufucode.Daemon;

namespace Fufucode.Fui.Tests;

internal static class MultiTabAndExitTests
{
    public static async Task RunAsync()
    {
        CheckTabBarLayoutAndHitTest();
        CheckExitSettingPersistence();
        await CheckSharedTabsStreamingApprovalAndExitAsync();
    }

    private static void CheckTabBarLayoutAndHitTest()
    {
        var layout = new TerminalLayout();
        var single = new TuiView("C:\\repo", "sess-12345678", "m", "就绪", [], "", 0, 0, null);
        var singleFrame = layout.Arrange(single, 80, 20);
        Check(singleFrame.Mouse is not null && singleFrame.Mouse.TabBarRow == -1,
            "single-tab view should not reserve a tab bar row");

        var tabs = new FuiTabInfo[]
        {
            new(1, "sess-11111111", "主会话标题", Active: true, Busy: true, HasApproval: false, UnseenCount: 0),
            new(2, "sess-22222222", "第二个很长很长的标签标题", Active: false, Busy: false, HasApproval: true, UnseenCount: 3),
            new(3, "sess-33333333", "三号", Active: false, Busy: false, HasApproval: false, UnseenCount: 12),
        };
        var multi = single with { Tabs = tabs };
        foreach (var width in new[] { 14, 24, 48, 80, 120 })
        {
            var frame = layout.Arrange(multi, width, 20);
            var maxCols = width - 1;
            Check(frame.Mouse is not null && frame.Mouse.TabBarRow == 1, $"tab bar missing at width {width}");
            var rowText = frame.Rows[1].Text;
            Check(TerminalText.Width(rowText) <= maxCols,
                $"tab bar overflowed at width {width}: {TerminalText.Width(rowText)} > {maxCols} ({rowText})");
        }

        var wide = layout.Arrange(multi, 80, 20);
        var zones = wide.Mouse!.TabBarZones!;
        Check(zones.Any(z => z.Action == "tab:0") && zones.Any(z => z.Action == "tab:1"),
            "missing clickable tab zones");
        var cloneZone = zones.First(z => z.Action == "tab:clone");
        var closeZone = zones.First(z => z.Action == "tab:close");
        var tab1Zone = zones.First(z => z.Action == "tab:1");
        var hitTab1 = MouseInput.HitTest(wide.Mouse, new MouseEvent(0, tab1Zone.Start, 1, false, MouseWheel.None, false, true));
        var hitClone = MouseInput.HitTest(wide.Mouse, new MouseEvent(0, cloneZone.Start, 1, false, MouseWheel.None, false, true));
        var hitClose = MouseInput.HitTest(wide.Mouse, new MouseEvent(0, closeZone.Start, 1, false, MouseWheel.None, false, true));
        Check(hitTab1 is { Kind: MouseHitKind.HeaderAction, Action: "tab:1" }, "tab:1 hit mismatch");
        Check(hitClone is { Kind: MouseHitKind.HeaderAction, Action: "tab:clone" }, "tab:clone hit mismatch");
        Check(hitClose is { Kind: MouseHitKind.HeaderAction, Action: "tab:close" }, "tab:close hit mismatch");
    }

    private static void CheckExitSettingPersistence()
    {
        var temp = Directory.CreateTempSubdirectory("fui-exit-set-");
        try
        {
            var store = FuiSettingsStore.Load(temp.FullName);
            Check(store.Current.ExitWhileRunning == "ask", "default ExitWhileRunning should be ask");
            var def = FuiSettingCatalog.Find("exit-while-running");
            Check(def is not null, "exit-while-running missing from FuiSettingCatalog");
            var updated = FuiSettingCatalog.Set(store.Current, def!, "background");
            Check(store.Update(_ => updated).Ok, "failed to persist exit-while-running");
            var reloaded = FuiSettingsStore.Load(temp.FullName);
            Check(reloaded.Current.ExitWhileRunning == "background", "reloaded ExitWhileRunning mismatch");
            var stopSet = FuiSettingCatalog.Set(reloaded.Current, def!, "stop");
            Check(store.Update(_ => stopSet).Ok, "failed to update to stop");
            Check(FuiSettingsStore.Load(temp.FullName).Current.ExitWhileRunning == "stop", "reloaded stop mismatch");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch { }
        }
    }

    private static async Task CheckSharedTabsStreamingApprovalAndExitAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-tabs-");
        var previousRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var previousStartHost = FumoClientRuntime.StartHostForTesting;
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var credential = "FUFUCODE_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(credential, "loopback-fixture");
        FumoClientRuntime.StartHostForTesting = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var project = root.CreateSubdirectory("project").FullName;
            await using var endpoint = new RuntimeTests.Loopback();
            new AppSettingsStore(layout).Update(s => s with
            {
                Endpoint = new("fixture", endpoint.Url, "fixture-model", credential)
            });

            var host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
            try
            {
                var settingsStore = FuiSettingsStore.Load(layout.Root);
                var sessionA = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
                var sessionId = sessionA.Id;
                var controller = new TuiController(sessionA, ct, layout.Root, settings: settingsStore);
                try
                {
                    // 1. Clone current session into Tab 2 via /tab clone
                    TypeAndSubmitCommand(controller, "/tab clone");
                    await WaitUntilAsync(controller, () => controller.TabCount == 2 && controller.ActiveTabIndex == 1, ct,
                        "tab clone did not open second tab");
                    Check(controller.View().Session == sessionId, "cloned tab should share the same session id");
                    Check(controller.View().Tabs is { Count: 2 }, "TuiView.Tabs should report 2 tabs");

                    // Switch back to Tab 1 with Alt+1
                    controller.Key(new ConsoleKeyInfo('1', ConsoleKey.D1, false, true, false), 20, 0);
                    Check(controller.ActiveTabIndex == 0, "Alt+1 did not switch to tab 1");

                    // Tab 1 sends; Tab 2 drains in background with real-time streaming & unseen badge
                    var streamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    endpoint.When("hello-tabs", false,
                        RuntimeTests.Frame(new { content = "part1 " }),
                        streamGate.Task,
                        RuntimeTests.Frame(new { content = "part2" }, "stop"));
                    await sessionA.SendAsync("hello-tabs", ct);
                    await WaitUntilAsync(controller, () =>
                        controller.View().Lines.Any(l => l.Kind == "assistant" && l.Text.Contains("part1")) &&
                        controller.View().Tabs![1].Busy &&
                        controller.View().Tabs![1].UnseenCount > 0, ct,
                        "background tab did not observe live streaming & unseen count");

                    streamGate.SetResult();
                    await WaitUntilAsync(controller, () =>
                        !controller.View().Busy &&
                        controller.View().Lines.Any(l => l.Kind == "assistant" && l.Text == "part1 part2") &&
                        !controller.View().Tabs![1].Busy, ct,
                        "shared turn did not finish on both tabs");

                    // Switch to Tab 2 via Alt+2 and confirm full message is present and unseen cleared
                    controller.Key(new ConsoleKeyInfo('2', ConsoleKey.D2, false, true, false), 20, 0);
                    Check(controller.ActiveTabIndex == 1, "Alt+2 did not switch to tab 2");
                    Check(controller.View().Lines.Any(l => l.Kind == "assistant" && l.Text == "part1 part2"),
                        "tab 2 missing streamed reply from tab 1");

                    // 2. Approval targets ONLY originating tab (Tab 2); closing Tab 2 transfers approval to Tab 1
                    TypeAndSubmitCommand(controller, $"/mode {FuiPermissionModes.RequestEdit}");
                    await WaitUntilAsync(controller, () =>
                        controller.View().ExecutionMode == FuiPermissionModes.RequestEdit &&
                        controller.View().Lines.Any(l => l.Kind == "info" && l.Text.Contains("执行模式", StringComparison.Ordinal)), ct,
                        "mode switch to request-edit did not propagate");

                    endpoint.Tool("need-approve", "approved-by-tab1.txt");
                    endpoint.When("need-approve", true, RuntimeTests.Frame(new { content = "tool-done" }, "stop"));
                    TypeAndSendPrompt(controller, "need-approve");
                    await WaitUntilAsync(controller, () => controller.View().Approval is not null, ct,
                        "originating tab 2 did not receive approval");
                    Check(!controller.View().Tabs![0].HasApproval,
                        "non-originating tab 1 should NOT see targeted approval while tab 2 is connected");

                    // Close Tab 2 while approval is pending -> Tab 1 becomes active and receives broadcast approval
                    controller.CloseActiveTab();
                    Check(controller.TabCount == 1 && controller.ActiveTabIndex == 0, "closing tab 2 should leave tab 1 active");
                    await WaitUntilAsync(controller, () => controller.View().Approval is not null, ct,
                        "tab 1 did not receive transferred approval after tab 2 closed");

                    // Paint and approve via F2 on Tab 1
                    controller.Painted(0, canApprove: true);
                    controller.Key(new ConsoleKeyInfo('\0', ConsoleKey.F2, false, false, false), 20, 0);
                    await WaitUntilAsync(controller, () =>
                        !controller.View().Busy &&
                        controller.View().Approval is null &&
                        controller.View().Lines.Any(l => l.Kind == "assistant" && l.Text == "tool-done"), ct,
                        "turn did not complete after tab 1 approved");
                    Check(File.Exists(Path.Combine(project, "approved-by-tab1.txt")),
                        "approved write_file did not write file");

                    // 3. Host restart triggers HistorySynced resync
                    await host.DisposeAsync();
                    host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] }, ct);
                    await WaitUntilAsync(controller, () =>
                        controller.View().Status.Contains("同步") || controller.View().Status.Contains("重新连接"), ct,
                        "controller did not resync after host restart");
                    Check(controller.View().Lines.Any(l => l.Kind == "assistant" && l.Text == "tool-done"),
                        "history lost after host restart resync");

                    // 4. ExitWhileRunning = "ask" -> Ctrl+D opens dialog, choosing background persists & leaves host turn alive
                    var bgGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    endpoint.When("run-bg", false,
                        RuntimeTests.Frame(new { content = "bg-start " }),
                        bgGate.Task,
                        RuntimeTests.Frame(new { content = "bg-finish" }, "stop"));
                    await sessionA.SendAsync("run-bg", ct);
                    await WaitUntilAsync(controller, () => controller.View().Busy, ct, "bg turn did not start");

                    controller.Key(new ConsoleKeyInfo('\x04', ConsoleKey.D, false, false, true), 20, 0);
                    Check(!controller.Exiting, "ask policy should not exit immediately while busy");
                    Check(controller.ActiveDialog?.Id == TuiController.ExitDialogId,
                        "ask policy should open exit-while-running dialog");
                    // Default radio option is "background"; press Enter to confirm
                    controller.Key(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false), 20, 0);
                    Check(controller.Exiting && !controller.StopOnExit, "confirming background should exit without stopping");
                    Check(FuiSettingsStore.Load(layout.Root).Current.ExitWhileRunning == "background",
                        "exit choice should persist to settings.json");

                    await controller.FinishAsync();
                    controller = null!;

                    // Host turn is still running; release gate and verify new client sees bg-finish
                    bgGate.SetResult();
                    await using (var observer = await FumoTuiSession.OpenAsync(project, layout.Root, sessionId, false, ct))
                    {
                        var obsCtrl = new TuiController(observer, ct, layout.Root, settings: settingsStore);
                        try
                        {
                            await WaitUntilAsync(obsCtrl, () =>
                                !obsCtrl.View().Busy &&
                                obsCtrl.View().Lines.Any(l => l.Kind == "assistant" && l.Text == "bg-start bg-finish"), ct,
                                "background host turn did not finish after FUI detached");
                        }
                        finally { await obsCtrl.FinishAsync(); }
                    }

                    // 5. ExitWhileRunning = "stop" -> Ctrl+D exits and FinishAsync stops the live host turn
                    settingsStore.Update(s => s with { ExitWhileRunning = "stop" });
                    var sessionStop = await FumoTuiSession.OpenAsync(project, layout.Root, sessionId, false, ct);
                    var stopCtrl = new TuiController(sessionStop, ct, layout.Root, settings: settingsStore);
                    var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    endpoint.When("run-stop", false,
                        RuntimeTests.Frame(new { content = "stopping" }),
                        stopGate.Task,
                        RuntimeTests.Frame(new { content = "never" }, "stop"));
                    await sessionStop.SendAsync("run-stop", ct);
                    await WaitUntilAsync(stopCtrl, () =>
                        stopCtrl.View().Busy &&
                        stopCtrl.View().Lines.Any(l => l.Kind == "assistant" && l.Text.Contains("stopping")), ct,
                        "stop-mode turn did not start streaming");
                    stopCtrl.Key(new ConsoleKeyInfo('\x04', ConsoleKey.D, false, false, true), 20, 0);
                    Check(stopCtrl.Exiting && stopCtrl.StopOnExit, "stop policy should set Exiting and StopOnExit");
                    await stopCtrl.FinishAsync();

                    var live = host.Hub.FindLive(sessionId);
                    var stopDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (live is not null && live.Session.Chat.Activity != Fufucode.App.Abstractions.SessionActivity.Idle &&
                           DateTime.UtcNow < stopDeadline)
                        await Task.Delay(25, ct);
                    Check(live is null || live.Session.Chat.Activity == Fufucode.App.Abstractions.SessionActivity.Idle,
                        "stop policy did not stop the running host turn on exit");
                }
                finally
                {
                    if (controller is not null) await controller.FinishAsync();
                }
            }
            finally
            {
                await host.DisposeAsync();
            }
        }
        finally
        {
            FumoClientRuntime.StartHostForTesting = previousStartHost;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, previousRoot);
            Environment.SetEnvironmentVariable(credential, null);
            try { root.Delete(recursive: true); } catch { }
        }
    }

    private static void TypeAndSubmitCommand(TuiController controller, string command)
    {
        foreach (var ch in command)
            controller.Key(new ConsoleKeyInfo(ch, 0, false, false, false), 20, 0);
        // IdleNewline default uses Ctrl+Enter to submit; slash commands also accept Ctrl+Enter
        controller.Key(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, true), 20, 0);
    }

    private static void TypeAndSendPrompt(TuiController controller, string text)
    {
        foreach (var ch in text)
            controller.Key(new ConsoleKeyInfo(ch, 0, false, false, false), 20, 0);
        controller.Key(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, true), 20, 0);
    }

    private static async Task WaitUntilAsync(TuiController controller, Func<bool> predicate, CancellationToken ct, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            controller.Update();
            if (predicate()) return;
            await Task.Delay(20, ct);
        }
        controller.Update();
        if (!predicate())
            throw new InvalidOperationException($"{message} (status={controller.View().Status}, busy={controller.View().Busy}, tabs={controller.TabCount}, active={controller.ActiveTabIndex})");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
