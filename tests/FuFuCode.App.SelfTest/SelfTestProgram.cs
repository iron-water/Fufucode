using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;

namespace FuFuCode.App.SelfTest;

/// <summary>
/// 桌面端自测入口（开发构建专用，不进生产 exe）：
/// 无参数或 --selftest 跑无头自测；--native-graph / --native-motion / --native-security /
/// --native-module / --browser-sidebar 跑真实窗口自测，旧的 *-only 子开关照旧可用。
/// </summary>
internal static class SelfTestProgram
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            FuFuCode.Core.Runtimes.ToolchainEnvironment.ApplyToProcess(new FuFuCode.Core.AppDataLayout());
        }
        catch (Exception error)
        {
            Console.WriteLine("工具链 PATH 注入失败：" + error.Message);
        }
        Program.PrepareExtensionRootForTesting = SelfTestTerminalPlugin.EnsureInstalled;

        if (Has(args, "--native-graph")) return RunNativeGraph(args);
        if (Has(args, "--native-motion")) return RunNativeMotion(args);
        if (Has(args, "--native-security")) return RunNativeSecurity();
        if (Has(args, "--native-module") || Has(args, "--browser-sidebar")) return RunNativeModule(args);
        Program.SelfTestMode = true;
        return RunHeadless(args.Where(arg => arg != "--selftest").ToArray());
    }

    /// <summary>兼容旧写法 --native-graph-selftest 与新写法 --native-graph。</summary>
    private static bool Has(string[] args, string flag) => args.Contains(flag) || args.Contains(flag + "-selftest");

    private static int RunOnWindow(AppOptions options, string dataRoot, Func<MainWindow, Task<int>> run,
        string failureLabel, bool closeWindow = false)
    {
        Program.SelfTestDataRoot = dataRoot;
        var completion = new TaskCompletionSource<int>();
        Dispatcher.UIThread.Post(async () =>
        {
            var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
            lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = (MainWindow)lifetime.MainWindow!;
            var code = 1;
            try { code = await run(window); }
            catch (Exception error) { Console.WriteLine(failureLabel + " failed: " + error); }
            finally
            {
                if (closeWindow)
                {
                    window.Close();
                    await Task.Delay(1000);
                }
                completion.TrySetResult(code);
                lifetime.Shutdown(code);
            }
        }, DispatcherPriority.Background);
        try
        {
            Program.BuildAvaloniaApp(options).StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        catch (Exception error) { Console.Error.WriteLine(failureLabel + " startup failed: " + error); }
        return completion.Task.IsCompleted ? completion.Task.Result : 1;
    }

    private static int RunNativeGraph(string[] args)
    {
        var options = AppOptions.Parse(args) with { StartGraph = true, ParallelReview = true };
        Program.SelfTestMode = true;
        var root = options.CreateAppDataLayout().Root;
        var evidence = Path.Combine(root, "evidence");
        return RunOnWindow(options, root, window =>
            args.Contains("--graph-interaction-only") ? NativeGraphInteractionSelfTest.RunAsync(window, evidence)
            : args.Contains("--workspace-modes-only") ? NativeWorkModesSelfTest.RunAsync(window, evidence)
            : NativeGraphSelfTest.RunAsync(window, evidence, args.Contains("--autodev-settings-only")),
            "Native Graph");
    }

    private static int RunNativeMotion(string[] args)
    {
        Program.SelfTestMode = Program.NativeMotionSelfTest = true;
        var root = Path.GetFullPath("tmp/dock-motion-native-data");
        return RunOnWindow(AppOptions.Mock with { AppDataRootOverride = root }, root, window =>
            args.Contains("--stream-smoothness-only") ? NativeStreamSmoothnessSelfTest.RunAsync(window)
            : args.Contains("--skeleton-only") ? NativeSkeletonSelfTest.RunAsync(window)
            : args.Contains("--chat-icons-only") ? NativeChatIconsSelfTest.RunAsync(window)
            : args.Contains("--markdown-table-only") ? NativeMarkdownTableSelfTest.RunAsync(window)
            : args.Contains("--model-switch-only") ? NativeModelSwitchSelfTest.RunAsync(window)
            : args.Contains("--typography-only") ? NativeTypographySelfTest.RunAsync(window)
            : args.Contains("--chat-feedback-only") ? NativeChatFeedbackSelfTest.RunAsync(window)
            : NativeDockMotionSelfTest.RunAsync(window),
            "Native motion test");
    }

    private static int RunNativeSecurity()
    {
        Program.SelfTestMode = true;
        var root = Path.GetFullPath("tmp/security-center-native-data");
        return RunOnWindow(AppOptions.Mock with { AppDataRootOverride = root }, root,
            NativeSecurityCenterSelfTest.RunAsync, "Native security test");
    }

    private static int RunNativeModule(string[] args)
    {
        Program.SelfTestMode = Program.NativeModuleSelfTest = true;
        var root = Path.GetFullPath("tmp/native-modules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var log = new StreamWriter(Path.Combine(root, "native-selftest.log")) { AutoFlush = true };
        Console.SetOut(log);
        Console.SetError(log);
        return RunOnWindow(AppOptions.Mock with { AppDataRootOverride = root }, root, window =>
            Has(args, "--browser-sidebar") ? NativeBrowserSidebarSelfTest.RunAsync(window)
            : NativeBrowserModuleSelfTest.RunAsync(window),
            "Native module test", closeWindow: true);
    }

    private static int RunHeadless(string[] args)
    {
        var completion = new TaskCompletionSource<int>();
        // 消息循环由 StartWithClassicDesktopLifetime 阻塞式驱动：先把自测投递到 UI 调度器，结束后关闭生命周期。
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await SelfTestRunner.RunAsync(args));
            }
            catch (Exception error)
            {
                Console.WriteLine("自测入口异常：" + error);
                completion.TrySetResult(1);
            }
            finally
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                    lifetime.Shutdown();
            }
        }, DispatcherPriority.Background);

        try
        {
            AppBuilder.Configure<App>()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions())
                .UseSkia()
                .WithInterFont()
                .WithAppTypography()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        catch (Exception error)
        {
            Console.WriteLine("无头生命周期异常：" + error);
            completion.TrySetResult(1);
        }
        return completion.Task.IsCompleted ? completion.Task.Result : 1;
    }
}
