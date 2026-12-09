using System.Diagnostics;
using System.Threading.Channels;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        TuiOptions options;
        try { options = TuiOptions.Parse(args); }
        catch (ArgumentException error) { return Fail(error.Message, 2); }
        if (options.Help) { Console.WriteLine(TuiOptions.Usage); return 0; }
        if (!TerminalSurface.IsSupported)
            return Fail("FUI 需要交互终端；脚本和管道请使用 fufucode（CLI）。", 2);

        using var lifetime = new CancellationTokenSource();
        using var wakeSignal = new SemaphoreSlim(0, 1);
        var wakePending = 0;
        void SignalWake()
        {
            if (Interlocked.Exchange(ref wakePending, 1) == 0)
            {
                try { wakeSignal.Release(); }
                catch (ObjectDisposedException) { }
                catch (SemaphoreFullException) { }
            }
        }

        FuiSettingsStore? loadedSettings = null;
        FuiRelaunchRequest? relaunch = null;
        var legacyHost = false;
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        try
        {
            var layout = new AppDataLayout(options.AppData);
            // Also isolate tools which consult the process environment rather than the session's layout.
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
            var settings = FuiSettingsStore.Load(layout.Root);
            loadedSettings = settings;
            var terminal = FuiTerminalDetector.DetectCurrent();
            // 信任闸门跑在整屏接管之前：项目里还有未决的受保护资源时，人类先在这里决定，
            // 决定经宿主落盘（与 App / CLI 同一份），之后不再追问。
            var trustOptions = new RemoteSessionOptions(layout, "fui")
            {
                CheckpointsMode = options.CheckpointsMode,
                StartHost = FumoClientRuntime.StartHostForTesting,
            };
            var gate = await FuiProjectTrust.EnsureAsync(trustOptions, options.Project, lifetime.Token);
            if (gate == FuiTrustGate.Quit) return 0;
            legacyHost = gate == FuiTrustGate.HostLacksTrustQuery;
            // 闸门期间 Ctrl+C 走默认终止（终端里 ReadKey 不能被取消）；进整屏之后再接管它。
            Console.CancelKeyPress += cancel;
            using (var surface = new TerminalSurface(settings.Current.Theme, terminal, onInput: SignalWake,
                borderColor: settings.Current.BorderColor))
            {
                var session = await FumoTuiSession.OpenAsync(options.Project, layout.Root, options.SessionId, options.Continue,
                    lifetime.Token, checkpointsMode: options.CheckpointsMode);
                var controller = new TuiController(session, lifetime.Token, layout.Root, settings: settings,
                    terminal: terminal, terminalState: surface.DiagnosticsState(layout.Root),
                    notification: (current, title, body) => surface.Notify(current, title, body),
                    osc52Copy: surface.WriteOsc52Copy,
                    wake: SignalWake,
                    soundPlayer: (timbre, sync) => FuiAudioPlayer.Play(timbre, synchronous: sync),
                    checkpointsMode: options.CheckpointsMode);
                try
                {
                    var lastAnimBucket = -1L;
                    var eventWatchers = new Dictionary<ChannelReader<TuiEvent>, Task>(ReferenceEqualityComparer.Instance);
                    void EnsureEventWatchers(IReadOnlyList<ChannelReader<TuiEvent>> readers)
                    {
                        if (eventWatchers.Count > readers.Count)
                        {
                            var stale = eventWatchers.Keys.Where(r => !readers.Contains(r)).ToArray();
                            foreach (var r in stale) eventWatchers.Remove(r);
                        }
                        foreach (var reader in readers)
                        {
                            if (eventWatchers.TryGetValue(reader, out var existing) && !existing.IsCompleted)
                                continue;
                            eventWatchers[reader] = WatchChannelAsync(reader, SignalWake, lifetime.Token);
                        }
                    }

                    while (!controller.Exiting)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        controller.Update();
                        if (surface.SizeChanged) controller.InvalidateApprovalFrame();
                        if (surface.ConsumeFocusGained()) controller.NotifyTerminalFocusGained();
                        for (var n = 0; n < 128 && !controller.Exiting; n++)
                        {
                            var key = surface.PollKey(out var pasted);
                            if (pasted is not null) controller.PasteText(pasted);
                            else if (key is { } k) controller.Key(k, surface.ViewportRows, surface.MaxScroll, surface.PickerRows);
                            else break;
                        }
                        var animBucket = Environment.TickCount64 / 80;
                        var animTickDue = controller.NeedsAnimation && animBucket != lastAnimBucket;
                        if (controller.Dirty || animTickDue || surface.SizeChanged)
                        {
                            var preserveAnchor = controller.TakeScrollAnchorRequest(out var anchorRow);
                            surface.Draw(controller.View(),
                                preserveAnchorRow: preserveAnchor ? anchorRow : null,
                                applyAnchoredScroll: preserveAnchor ? controller.ScrollTo : null);
                            controller.UpdateLayoutMetrics(surface.TerminalColumns, surface.SidebarWidth, surface.SidebarMaxScroll,
                                surface.RightSidebarWidth, surface.RightSidebarMaxScroll, surface.LastFrame);
                            if (controller.TakeScrollTarget() is { } target)
                            {
                                controller.ScrollTo(surface.ScrollToLine(target));
                                surface.Draw(controller.View());
                                controller.UpdateLayoutMetrics(surface.TerminalColumns, surface.SidebarWidth, surface.SidebarMaxScroll,
                                    surface.RightSidebarWidth, surface.RightSidebarMaxScroll, surface.LastFrame);
                            }
                            controller.Painted(surface.MaxScroll, surface.CanApprove);
                            lastAnimBucket = animBucket;
                        }
                        if (controller.Exiting) break;
                        if (controller.Dirty || surface.HasBufferedInput || controller.HasPendingSessionEvents || surface.SizeChanged)
                            continue;

                        var waitMs = controller.HasPendingBackgroundWork ? 16 : 250;
                        if (controller.NeedsAnimation)
                        {
                            var untilAnim = 80 - (int)(Environment.TickCount64 % 80);
                            waitMs = Math.Min(waitMs, Math.Clamp(untilAnim, 1, 80));
                        }
                        var flushDelay = surface.NextInputFlushDelayMs;
                        if (flushDelay < waitMs)
                            waitMs = Math.Max(1, flushDelay);

                        EnsureEventWatchers(controller.AllSessionEvents);
                        Volatile.Write(ref wakePending, 0);
                        if (surface.HasBufferedInput || controller.HasPendingSessionEvents || controller.Dirty)
                            continue;
                        await wakeSignal.WaitAsync(waitMs, lifetime.Token);
                    }
                }
                finally
                {
                    relaunch = controller.PendingRelaunch;
                    lifetime.Cancel();
                    await controller.FinishAsync();
                }
            }

            if (relaunch is not null)
                return await RunRelaunchedProcessAsync(relaunch);
            return 0;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return 130; }
        catch (Exception error)
        {
            TryPlayCrashSound(loadedSettings?.Current);
            // 宿主还是没有 project.trust 的旧版本（例如新包已装但旧进程仍在跑）：把话说准，不负责任地提示重开。
            if (legacyHost && error is InvalidOperationException { InnerException: HostRequestException { Error: "project-trust-required" } })
                return Fail("项目尚未确认信任；当前 FumoHost 未提供信任确认，运行 fufucode host restart（或等它空闲退出）后重开 fui 会先询问，也可在桌面端改选。", 3);
            return Fail(Describe(error), 3);
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static async Task<int> RunRelaunchedProcessAsync(FuiRelaunchRequest relaunch)
    {
        var psi = new ProcessStartInfo(relaunch.ExecutablePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (var arg in relaunch.Arguments)
            psi.ArgumentList.Add(arg);

        using var child = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法拉起新版 FUI：{relaunch.ExecutablePath}");
        await child.WaitForExitAsync();
        return child.ExitCode;
    }

    private static void TryPlayCrashSound(FuiSettings? settings)
    {
        try
        {
            if (settings is not null && !settings.NotificationSound) return;
            var env = FuiTerminalDetector.EnvironmentDictionary();
            if (FuiTerminalDetector.NotificationsDisabled(env)) return;
            var sound = settings?.SoundOnError ?? FuiAudioPlayer.DefaultErrorId;
            FuiAudioPlayer.Play(sound, synchronous: true);
        }
        catch
        {
            // Crash sound must never mask the actual exception or exit code.
        }
    }

    private static async Task WatchChannelAsync(ChannelReader<TuiEvent> reader, Action signal, CancellationToken ct)
    {
        try
        {
            if (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                signal();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 外层消息已经是我们写给用户的说明（例如宿主拒绝码翻译后的中文）时不再换成内部异常原文：
    /// <see cref="Exception.GetBaseException"/> 会把 <c>session.create：project-trust-required</c> 这类宿主编码直接顶到终端。
    /// 只有聚合异常才继续往里走一层。
    /// </summary>
    private static string Describe(Exception error) => error switch
    {
        AggregateException { InnerExceptions.Count: 1 } aggregate => Describe(aggregate.InnerExceptions[0]),
        _ => error.Message,
    };

    private static int Fail(string message, int code)
    {
        // Exception messages can contain a project path or other untrusted terminal text.
        Console.Error.WriteLine(TerminalText.SingleLine(message));
        return code;
    }
}

internal sealed record TuiOptions(string Project, string? AppData, string? SessionId, bool Continue, bool Help,
    string? CheckpointsMode = null)
{
    internal const string Usage = """
        FUI · FUMO

        fui [--project <目录>] [--app-data <目录>] [--session <ID> | --continue] [--checkpoints <auto|on|off> | --no-checkpoints]

        默认新建 FUMO 会话；--continue 恢复本项目最近的 FUMO 会话。
        --no-checkpoints / --checkpoints=<auto|on|off> 仅覆写本次运行的影子 Git 检查点模式。
        Ctrl+P 打开命令面板，F1 查看按键。无界面、管道和 JSON 输出使用独立的 fufucode CLI。
        """;

    internal static TuiOptions Parse(string[] args)
    {
        string? project = null, appData = null, session = null, checkpointsMode = null;
        bool resume = false, help = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void SetCheckpoints(string raw)
        {
            if (checkpointsMode is not null)
                throw new ArgumentException("--checkpoints 与 --no-checkpoints 不能重复或同时使用。");
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("--checkpoints 缺少参数值。");
            checkpointsMode = FumoSettings.NormalizeCheckpointsMode(raw);
        }
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--checkpoints=", StringComparison.Ordinal) && !seen.Add(arg))
                throw new ArgumentException($"重复参数：{arg}");
            string Value() => i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]) &&
                !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] :
                throw new ArgumentException($"{arg} 缺少参数值。");
            switch (arg)
            {
                case "--project": project = Value(); break;
                case "--app-data": appData = Value(); break;
                case "--session": session = Value(); break;
                case "--continue": resume = true; break;
                case "--no-checkpoints": SetCheckpoints(FumoSettings.CheckpointsOff); break;
                case "--checkpoints": SetCheckpoints(Value()); break;
                case string opt when opt.StartsWith("--checkpoints=", StringComparison.Ordinal):
                    SetCheckpoints(opt["--checkpoints=".Length..]); break;
                case "--help" or "-h": help = true; break;
                default: throw new ArgumentException($"未知参数：{arg}。使用 --help 查看用法。");
            }
        }
        if (session is not null && resume) throw new ArgumentException("--session 与 --continue 不能同时使用。");
        return new(project ?? Environment.CurrentDirectory, appData, session, resume, help, checkpointsMode);
    }
}
