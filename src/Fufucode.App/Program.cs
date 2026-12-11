using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Fufucode.App.Features.Performance;
using Fufucode.App.Integration;
using Fufucode.App.Infrastructure;

namespace Fufucode.App;

public static class Program
{
    /// <summary>无头自测模式：跳过启动期主题应用（自测自行控制 RequestedThemeVariant）。</summary>
    internal static bool SelfTestMode { get; set; }

    /// <summary>自测隔离的数据根目录（AppSettingsStore/诊断用）；产品路径为 null。</summary>
    internal static string? SelfTestDataRoot { get; set; }
    internal static bool NativeModuleSelfTest { get; set; }
    internal static bool NativeMotionSelfTest { get; set; }

    /// <summary>测试宿主在扩展运行时取得数据根前准备扩展启停状态；产品路径为 null。</summary>
    internal static Action<string>? PrepareExtensionRootForTesting { get; set; }

    /// <summary>独立测试组件进入无头自测模式：隔离数据根并跳过启动期主题/产品路径副作用。</summary>
    public static void EnterSelfTestMode(string dataRoot)
    {
        SelfTestMode = true;
        SelfTestDataRoot = dataRoot;
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            Integration.ActivationInbox.Configure(dataRoot);
        }
    }

    /// <summary>当前进程的启动追踪；为 null 表示数据根不可写或未启动。</summary>
    internal static StartupTrace? Startup { get; private set; }

    /// <summary>本进程持有的单实例守卫；自测/探针或命名对象不可用时为 null。</summary>
    internal static SingleInstanceGuard? SingleInstance { get; private set; }

    /// <summary>自重启前主动释放单实例 Mutex，避免新拉起的进程误判已有实例在运行而立即退出。</summary>
    internal static void ReleaseSingleInstanceForRestart()
    {
        var guard = SingleInstance;
        SingleInstance = null;
        try { guard?.Dispose(); } catch { }
    }

    /// <summary>本进程启动时携带的审批协议负载；交给窗口在会话就绪后应答。</summary>
    internal static string? StartupActivationPayload { get; set; }

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 诊断入口：只跑一次发布更新检查并打印结果，不启动 UI。
        // 用于验证发布包能否连上 GitHub Release（也可在 CI 里当冒烟）。
        if (args.Contains("--check-updates"))
        {
            var build = Fufucode.Core.Updates.BuildInfo.ResolveCurrent();
            if (!Fufucode.Core.Updates.UpdateService.IsReleaseBuild(build))
            {
                Console.WriteLine($"not-release-build version={build.Version} channel={build.Channel}");
                Environment.Exit(2);
            }
            using var updater = new Fufucode.Core.Updates.UpdateService();
            var result = updater.CheckAsync(build.Version, build.GitHubRepository!,
                includePreReleases: build.IsTestChannel).GetAwaiter().GetResult();
            Console.WriteLine($"status={result.Status} current={build.Version} repo={build.GitHubRepository}");
            Console.WriteLine("message=" + result.Message);
            if (result.Manifest is { } manifest)
            {
                Console.WriteLine($"manifest={manifest.Version} size={manifest.PackageSizeBytes} " +
                                  $"url={manifest.PackageUrl} sha256={manifest.Sha256}");
            }
            Environment.Exit(result.Status == Fufucode.Core.Updates.UpdateCheckStatus.Failed ? 1 : 0);
        }

        var startupOptions = AppOptions.Parse(args);
        // 显式 --data-root 不进环境变量；撤销备份与激活投递箱必须跟随本进程的实际数据根。
        var startupLayout = startupOptions.CreateAppDataLayout();
        Integration.ActivationInbox.Configure(startupLayout.Root);
        StartupActivationPayload = startupOptions.ActivationPayload;
        // 并行审查有自己的隔离数据根；不把它的启动污染进用户性能目录。
        var isolatedRun = args.Contains("--parallel-review");

        // 单实例：同一登录会话只允许一个 Fufucode。第二个实例先唤醒已有窗口（可能在托盘），
        // 再自己退出；不在用户数据目录留下启动记录。自测可并行，不参与单实例。
        if (!isolatedRun)
        {
            // --data-root 不写环境变量：必须显式传入，否则隔离实例会算出默认根的名字，
            // 把用户安装版的单实例槽位占住（表现就是点任务栏没反应）。
            var singleInstance = SingleInstanceGuard.TryAcquire(null, out var guard,
                startupOptions.AppDataRootOverride);
            if (singleInstance == SingleInstanceAcquireResult.AlreadyRunning)
            {
                // 系统通知按钮以协议激活启动第二个进程：先留下负载，已运行实例取走后再应答审批。
                if (startupOptions.ActivationPayload is { } payload) Integration.ActivationInbox.Enqueue(payload);
                SingleInstanceGuard.SignalExisting(null, startupOptions.AppDataRootOverride);
                return;
            }
            if (singleInstance == SingleInstanceAcquireResult.Acquired) SingleInstance = guard;
        }

        if (!isolatedRun)
        {
            Startup = StartupTrace.Start(startupOptions.CreateAppDataLayout());
            if (Startup is { } startupTrace)
                Fufucode.Core.Diagnostics.StartupProbe.Handler = startupTrace.Mark;
            Startup?.Mark("process.main", "Program.Main entered");
        }

        // 用户按需安装到 Fufucode 的工具链（node/bun/python/git-bash 等）对子进程可见；
        // 系统已有工具链时排在最前，不改变现有行为。
        try
        {
            Fufucode.Core.Runtimes.ToolchainEnvironment.ApplyToProcess(new Fufucode.Core.AppDataLayout());
        }
        catch (Exception error)
        {
            Console.WriteLine("工具链 PATH 注入失败：" + error.Message);
        }
        // 部署的收尾：上次"部署最新构建"留下的锁定文件必须在本进程加载程序集之前替换，
        // 否则会一直读到旧程序集、且 restart-pending.json 永远残留。
        try
        {
            Startup?.Mark("deploy.pending", "pending update apply");
            new Fufucode.Core.Updates.BuildDeploymentService(
                new Fufucode.Core.AppDataLayout()).ApplyPendingOnStartup();
        }
        catch (Exception error)
        {
            Console.WriteLine("待重启部署收尾失败：" + error.Message);
        }

        Startup?.Mark("avalonia.setup", "Avalonia app builder configured");
        // 默认后端为 FUMO 原生内核；--mock 回到脚本化演示会话
        try
        {
            // 启动前读取内存优化开关：软件渲染必须在 Avalonia 初始化之前决定。
            MemoryProfile.Apply(new Fufucode.Core.AppSettingsStore(startupOptions.CreateAppDataLayout()).Current.Performance);
        }
        catch (Exception error)
        {
            Console.WriteLine("读取内存优化设置失败：" + error.Message);
        }
        BuildAvaloniaApp(startupOptions).StartWithClassicDesktopLifetime(args);
        Startup?.Mark("avalonia.exited", "desktop lifetime returned");
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => BuildAvaloniaApp(AppOptions.Mock);

    public static AppBuilder BuildAvaloniaApp(AppOptions options)
    {
        var builder = AppBuilder.Configure(() => new App(options))
            .UsePlatformDetect()
            .WithInterFont()
            .WithAppTypography()
            .LogToTrace();
        // 低内存模式：不初始化 ANGLE/D3D，不加载显卡驱动的大块模块。
        if (MemoryProfile.SoftwareRendering)
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = new[] { Win32RenderingMode.Software },
            });
        }
        else
        {
            // 按主机内存档位自适应限制 Skia GPU 资源缓存，避免写合并显存/纹理长期无上限膨胀，
            // 同时为高内存机器留足热缓存空间以保持滚动与渲染性能。
            builder = builder.With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = MemoryProfile.SkiaGpuCacheBytes,
            });
        }
        return builder;
    }
}
