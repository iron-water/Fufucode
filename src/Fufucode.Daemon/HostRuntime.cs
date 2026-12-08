using System.Security.Cryptography;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

internal sealed record HostRuntimeOptions(AppDataLayout Layout)
{
    /// <summary>0 取随机端口；客户端从端点文件读真实端口。</summary>
    public int Port { get; init; }

    /// <summary>没有订阅者、没在跑的会话闲置多久后卸载。</summary>
    public TimeSpan IdleGrace { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>扩展根目录；null 按安装布局查找，测试传空表即不加载任何扩展。</summary>
    public IReadOnlyList<string>? ExtensionRoots { get; init; }

    /// <summary>测试接缝：按扩展 ID 注入内存夹具，不加载磁盘程序集。</summary>
    public IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? ExtensionFactories { get; init; }

    /// <summary>H5：定时任务轮询间隔；null 默认 2 秒，TimeSpan.Zero 关闭轮询。</summary>
    public TimeSpan? SchedulePollInterval { get; init; }

    /// <summary>H6：宿主全局最大并发活跃回合数；null 表示不限。</summary>
    public int? MaxConcurrentTurns { get; init; }

    /// <summary>H6：可选全局 token 预算（观测口径）。</summary>
    public long? TokenBudget { get; init; }

    /// <summary>H7：是否托管统一浏览器网关；进程内单测默认关闭以免争用端口，FumoHost 进程默认开启。</summary>
    public bool BrowserRelayEnabled { get; init; }

    /// <summary>H7：浏览器网关端口；null 取 browser-settings.json 或默认 54321，0 取随机端口。</summary>
    public int? BrowserRelayPort { get; init; }

    /// <summary>H7：浏览器网关监听地址；null 默认 127.0.0.1。</summary>
    public string? BrowserRelayBind { get; init; }

    /// <summary>H7：测试或无头模式下自动批准非阻止的外部浏览器动作。</summary>
    public bool BrowserRelayAutoApprove { get; init; }
}

internal sealed class HostAlreadyRunningException(string dataRoot)
    : Exception($"数据根 {dataRoot} 已有 FumoHost 在运行。");

/// <summary>
/// 宿主组合根：一个数据根一个实例。会话管理器、只含无头部件的扩展运行时（各端共享同一套工具与提示段）、
/// 会话中枢与本机 WebSocket 入口都在这里装配；端点文件最后写出，写出即可连。
/// </summary>
internal sealed class HostRuntime : IAsyncDisposable
{
    private readonly HostInstanceLock _lock;
    private readonly ExtensionRuntime _extensions;
    private readonly HostResourcePool _resources;
    private readonly HostExtensionService _extensionService;
    private HostScheduleRunner? _scheduler;
    private HostBrowserRelayService? _browserRelay;
    private readonly TaskCompletionSource _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HostServer? _server;
    private int _disposed;

    private HostRuntime(HostRuntimeOptions options, HostInstanceLock instanceLock, HostLog log, SessionHub hub,
        ExtensionRuntime extensions, HostResourcePool resources, HostExtensionService extensionService)
    {
        Options = options;
        _lock = instanceLock;
        Log = log;
        Hub = hub;
        _extensions = extensions;
        _resources = resources;
        _extensionService = extensionService;
        Welcome = new(HostProtocol.Version, Epoch, Environment.ProcessId, options.Layout.Root);
    }

    public HostRuntimeOptions Options { get; }

    public HostLog Log { get; }

    public SessionHub Hub { get; }

    public ExtensionRuntime Extensions => _extensions;

    public HostExtensionService ExtensionService => _extensionService;

    public HostResourcePool Resources => _resources;

    public HostBrowserRelayService? BrowserRelay => _browserRelay;

    public HostBrowserRelayStatus BrowserRelayStatus() =>
        _browserRelay?.Status() ?? new HostBrowserRelayStatus(false, 0, "127.0.0.1", false, false, false, null, Hub.FocusedSessionId, []);

    public string Epoch { get; } = Guid.NewGuid().ToString("N");

    public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;

    public HostWelcome Welcome { get; }

    public int Port => _server?.Port ?? 0;

    /// <summary>收到退出请求（host.shutdown 或进程信号）时完成。</summary>
    public Task StopRequested => _stopRequested.Task;

    public static async Task<HostRuntime> StartAsync(HostRuntimeOptions options, CancellationToken cancellationToken = default)
    {
        var layout = options.Layout;
        var instanceLock = HostInstanceLock.TryAcquire(layout) ?? throw new HostAlreadyRunningException(layout.Root);
        var log = new HostLog(layout);
        ExtensionRuntime? extensions = null;
        HostResourcePool? resources = null;
        HostRuntime? runtime = null;
        try
        {
            // 外部后端只经扩展挂载；显式空路径关闭 Core 自己的探测，与 FUI 一致。
            var manager = new PersistentSessionManager("", "", layout, ompExecutablePath: "", claudeExecutablePath: "",
                codexExecutablePath: "", dshExecutablePath: "") { ClientName = "host" };
            SessionHub? hubRef = null;
            HostExtensionService? extServiceRef = null;
            extensions = new ExtensionRuntime(new()
            {
                DataRoot = layout.Root,
                Roots = options.ExtensionRoots,
                Factories = options.ExtensionFactories,
                Interaction = () => extServiceRef?.CreateInteraction(),
            });
            extServiceRef = new HostExtensionService(extensions, () => hubRef, log,
                () => Enum.GetValues<BackendId>()
                    .Where(manager.IsBackendAvailable)
                    .Select(BackendCapabilities.StorageId)
                    .ToArray());
            resources = new HostResourcePool(layout.Root, extensions.Services, options.MaxConcurrentTurns, options.TokenBudget);
            var services = new HostServices(manager, extensions, resources, log);
            manager.Backends = extensions.Backends;
            manager.BindKernel = (project, session) =>
            {
                var launch = services.Launches.Bind(session.Id);
                return extensions.Bind(new KernelHost("host", project.Path)
                    { ProcessEnvironment = launch?.Environment, CheckpointsMode = launch?.CheckpointsMode });
            };
            await extensions.StartAsync(null, cancellationToken).ConfigureAwait(false);

            var hub = new SessionHub(services, options.IdleGrace);
            hubRef = hub;
            runtime = new HostRuntime(options, instanceLock, log, hub, extensions, resources, extServiceRef);
            var scheduleInterval = options.SchedulePollInterval ?? TimeSpan.FromSeconds(2);
            if (scheduleInterval > TimeSpan.Zero)
                runtime._scheduler = new HostScheduleRunner(extensions, hub, log, scheduleInterval);
            if (options.BrowserRelayEnabled)
            {
                runtime._browserRelay = await HostBrowserRelayService.StartAsync(layout, hub, extensions, log, options, cancellationToken)
                    .ConfigureAwait(false);
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            runtime._server = new HostServer(runtime, token, options.Port);
            runtime._server.Start();
            HostEndpointFile.Write(layout, new(Environment.ProcessId, runtime.Port, token, HostProtocol.Version, runtime.Epoch,
                runtime.StartedAtUtc));
            log.Write($"started epoch={runtime.Epoch} port={runtime.Port} dataRoot={layout.Root}");
            return runtime;
        }
        catch (Exception e)
        {
            log.Write("start failed: " + e);
            if (runtime is not null) await runtime.DisposeAsync().ConfigureAwait(false);
            else
            {
                if (resources is not null) await resources.DisposeAsync().ConfigureAwait(false);
                if (extensions is not null) await extensions.DisposeAsync().ConfigureAwait(false);
                instanceLock.Dispose();
            }
            throw;
        }
    }

    public HostStatus Status() => new(Epoch, Environment.ProcessId, StartedAtUtc, Hub.Live());

    /// <summary>有会话在跑、在排队或在等审批时只在 <paramref name="force"/> 下退出；强制退出会中断正在跑的工具进程。</summary>
    public bool RequestShutdown(bool force)
    {
        if (!force && Hub.AnyBusy) return false;
        Log.Write(force ? "shutdown requested (force)" : "shutdown requested");
        _stopRequested.TrySetResult();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopRequested.TrySetResult();
        HostEndpointFile.Delete(Options.Layout, Epoch);
        if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        if (_browserRelay is not null) await _browserRelay.DisposeAsync().ConfigureAwait(false);
        if (_scheduler is not null) await _scheduler.DisposeAsync().ConfigureAwait(false);
        await Hub.DisposeAsync().ConfigureAwait(false);
        await _resources.DisposeAsync().ConfigureAwait(false);
        await _extensions.DisposeAsync().ConfigureAwait(false);
        Log.Write("stopped epoch=" + Epoch);
        _lock.Dispose();
    }
}
