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

    /// <summary>测试接缝：按扩展 ID 注入内存夹具，不加载磁盘程序集。</summary>
    internal static IReadOnlyDictionary<string, Func<IReadOnlyList<IExtension>>>? ExtensionFactoriesForTesting { get; set; }

    public FumoClientRuntime(AppDataLayout layout, string? checkpointsMode = null)
    {
        Layout = layout;
        Metadata = new DesktopMetadataStore(layout);
        Settings = new AppSettingsStore(layout);
        Credentials = new LocalMagpieCredentialResolver(layout);
        Remote = new RemoteSessionOptions(layout, "fui") { CheckpointsMode = checkpointsMode };
        Interaction = new FuiExtensionInteraction();
        Extensions = new ExtensionRuntime(new()
        {
            DataRoot = layout.Root,
            Face = ExtensionFaces.Fui,
            Factories = ExtensionFactoriesForTesting,
            Interaction = () => Interaction,
        });
    }

    public AppDataLayout Layout { get; }
    public DesktopMetadataStore Metadata { get; }
    public AppSettingsStore Settings { get; }
    public ICredentialResolver Credentials { get; }
    public RemoteSessionOptions Remote { get; }
    public ExtensionRuntime Extensions { get; }
    public FuiExtensionInteraction Interaction { get; }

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
