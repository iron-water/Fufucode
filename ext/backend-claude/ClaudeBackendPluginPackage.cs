using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Claude;

/// <summary>
/// Claude 后端插件的物理包入口。安装/启用后在激活作用域内注册会话工厂；
/// 停用/卸载时自动注销，Core 随即报告后端不可用，不保留半连接状态。
/// </summary>
public sealed class ClaudeBackendPluginPackage : IPluginPackage
{
    public const string PluginId = "backend.claude";

    public string Id => PluginId;
    public string Version => "1.0.0";

    public IReadOnlyList<PluginDependencyDeclaration> Dependencies =>
        Array.Empty<PluginDependencyDeclaration>();

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        // 只登记工厂，不在磁盘/内存里做隐式探测；作用域释放时对称注销。
        BackendPluginLoader.RegisterSessionFactory(new ClaudeSessionFactory());
        scope.OnDispose(() => BackendPluginLoader.UnregisterSessionFactory(BackendId.Claude));
        return Task.CompletedTask;
    }
}
