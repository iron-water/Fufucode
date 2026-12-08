using Fufucode.Core;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

/// <summary>
/// FUI 进程里与具体会话无关的部分：数据根、元数据与全局设置（会话目录、草稿、标题标记这类元数据），
/// 连接宿主的选项，以及本进程的扩展运行时（扩展管理、图表渲染与扩展交互）。会话只由 FumoHost 持有。
/// 打开者持有一个临时引用，每个打开的会话再各持一个。
/// </summary>
internal sealed class FumoClientRuntime
{
    private int _references = 1;
    private int _tabSequence;

    /// <summary>测试接缝：按扩展 ID 注入内存夹具，不加载磁盘程序集。</summary>
    internal static IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? ExtensionFactoriesForTesting { get; set; }

    /// <summary>测试接缝：使用进程内宿主并测试宿主重启时关掉自动拉起外部进程，避免与新进程内宿主争锁。</summary>
    internal static bool StartHostForTesting { get; set; } = true;

    public FumoClientRuntime(AppDataLayout layout, string? checkpointsMode = null)
    {
        Layout = layout;
        Metadata = new DesktopMetadataStore(layout);
        Settings = new AppSettingsStore(layout);
        Credentials = new LocalMagpieCredentialResolver(layout);
        Remote = new RemoteSessionOptions(layout, "fui") { CheckpointsMode = checkpointsMode, StartHost = StartHostForTesting };
        Host = new RemoteHostClient(Remote);
        Interaction = new FuiExtensionInteraction();
        Extensions = new ExtensionRuntime(new()
        {
            DataRoot = layout.Root,
            Face = ExtensionFaces.Fui,
            Factories = ExtensionFactoriesForTesting,
            Interaction = () => Interaction,
            // 无头常驻扩展（定时任务、工具、后端等）统一在 FumoHost 中激活（H5）；
            // FUI 进程仅在无测试夹具时保留图表渲染与显式 FUI 端部件，避免重复拉起后台任务。
            ActivationFilter = ExtensionFactoriesForTesting is not null
                ? null
                : pkg => pkg.Manifest.FaceAssembly(ExtensionFaces.Fui) is not null ||
                         string.Equals(pkg.Manifest.Category, "diagram", StringComparison.OrdinalIgnoreCase),
        });
    }

    public AppDataLayout Layout { get; }
    public DesktopMetadataStore Metadata { get; }
    public AppSettingsStore Settings { get; }
    public ICredentialResolver Credentials { get; }
    public RemoteSessionOptions Remote { get; }
    public RemoteHostClient Host { get; }
    public ExtensionRuntime Extensions { get; }
    public FuiExtensionInteraction Interaction { get; }

    public string NextTabId() => "t" + Interlocked.Increment(ref _tabSequence);

    public RemoteSessionOptions RemoteForTab(string? tabId) =>
        string.IsNullOrWhiteSpace(tabId) ? Remote : Remote with { ClientId = tabId };

    public async Task StartAsync(string projectPath, CancellationToken cancellationToken)
    {
        await Extensions.StartAsync(projectPath, cancellationToken).ConfigureAwait(false);
        FuiDiagramHost.Default.Attach(Extensions);
    }

    public void Retain() => Interlocked.Increment(ref _references);

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        Interaction.DetachAll();
        FuiDiagramHost.Default.Detach(Extensions);
        await Extensions.DisposeAsync().ConfigureAwait(false);
    }
}
