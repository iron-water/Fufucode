using FuFuCode.Core.Services;

namespace FuFuCode.Core.Extensions;

/// <summary>
/// 扩展部件入口。无头部件（清单 <c>fumo</c>）与端部件（清单 <c>faces.&lt;端&gt;</c>）实现同一个接口；
/// 同一扩展的部件共用一个加载上下文与一个作用域，先激活无头部件再激活本端部件。
/// 部件只向作用域登记贡献；停用时作用域按后进先出撤回全部登记。
/// </summary>
public interface IExtension
{
    /// <summary>必须就绪的宿主服务；缺任一项时扩展等待，服务出现后自动激活。</summary>
    IReadOnlyList<Type> Requires => [];

    /// <summary>可选宿主服务；它们出现、更换或消失时扩展重新激活。</summary>
    IReadOnlyList<Type> Optional => [];

    /// <summary>扩展向服务表发布的契约（激活时经 <see cref="IExtensionScope.Provide{T}"/> 提供）。</summary>
    IReadOnlyList<Type> Provides => [];

    Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken);
}

/// <summary>扩展的激活作用域：取宿主服务、登记贡献、挂清理。</summary>
public interface IExtensionScope
{
    ExtensionContext Context { get; }

    /// <summary>扩展停用时取消；后台循环与长任务用它，不要用激活调用的令牌。</summary>
    CancellationToken Stopping { get; }

    /// <summary>宿主服务或运行时登记表；没有时返回 null。</summary>
    T? Get<T>() where T : class;

    /// <summary>发布 <see cref="IExtension.Provides"/> 声明过的服务；停用时撤回。</summary>
    void Provide<T>(T value) where T : class;

    /// <summary>撤回时按后进先出执行。</summary>
    void OnDispose(Func<ValueTask> cleanup);
}

/// <summary>扩展可见的运行环境。项目会随宿主切换，读 <see cref="Project"/> 的当前值或订阅变化。</summary>
public sealed record ExtensionContext(
    string Id,
    string Directory,
    string DataRoot,
    string? Face,
    ExtensionProject Project,
    IExtensionInteraction? Interaction)
{
    /// <summary>扩展自己的可写数据目录（按需创建）；载荷目录只读。</summary>
    public string DataDirectory => System.IO.Path.Combine(DataRoot, "extensions", Id);
}

/// <summary>宿主当前项目；<see cref="ExtensionRuntime.SetProjectAsync"/> 更新它，不重启扩展。</summary>
public sealed class ExtensionProject
{
    private volatile string? _path;

    public ExtensionProject(string? path) => _path = path;

    public string? Path => _path;

    /// <summary>项目切换后触发；参数是新路径。</summary>
    public event Action<string?>? Changed;

    internal void Set(string? path)
    {
        if (string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)) return;
        _path = path;
        Changed?.Invoke(path);
    }
}

public static class ExtensionScopeExtensions
{
    public static void OnDispose(this IExtensionScope scope, Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        scope.OnDispose(() => { cleanup(); return ValueTask.CompletedTask; });
    }

    public static void Add(this IExtensionScope scope, IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        scope.OnDispose(resource.Dispose);
    }

    public static void Add(this IExtensionScope scope, IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        scope.OnDispose(resource.DisposeAsync);
    }

    /// <summary>取必需服务；缺失说明宿主没有提供该端能力。</summary>
    public static T Require<T>(this IExtensionScope scope) where T : class =>
        scope.Get<T>() ?? throw new InvalidOperationException($"宿主未提供 {typeof(T).Name}。");

    /// <summary>向登记表加入一项贡献，作用域撤回时移除。</summary>
    public static void Contribute<T>(this IExtensionScope scope, T item) where T : class =>
        scope.Add(scope.Require<Contributions<T>>().Add(scope.Context.Id, item));

    public static void AddPromptSection(this IExtensionScope scope, Func<string?> build) =>
        scope.Contribute(new ExtensionPromptSection(scope.Context.Id, build));

    public static void AddSettings(this IExtensionScope scope, ExtensionSettingsSection section) => scope.Contribute(section);

    public static void AddPanel(this IExtensionScope scope, ExtensionPanel panel) => scope.Contribute(panel);
}

/// <summary>扩展贡献的动态 System 段（例如记忆文件），会话每轮拉取。</summary>
public sealed record ExtensionPromptSection(string ExtensionId, Func<string?> Build);

internal sealed class ExtensionScope(ExtensionContext context, ServiceLifetime lifetime, Func<Type, object?> fallback) : IExtensionScope
{
    public ExtensionContext Context { get; } = context;

    public CancellationToken Stopping => lifetime.Token;

    public T? Get<T>() where T : class => lifetime.Get<T>() ?? fallback(typeof(T)) as T;

    public void Provide<T>(T value) where T : class => lifetime.Provide(value ?? throw new ArgumentNullException(nameof(value)));

    public void OnDispose(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lifetime.OnDispose(cleanup);
    }
}
