using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core;
using Fufucode.Core.Plugins;
using Fufucode.Pi;

namespace Fufucode.Plugins.Pi;

/// <summary>
/// Pi 后端插件的物理包入口。默认包不随附本程序集；插件市场安装后由
/// <see cref="Fufucode.Core.BackendPluginLoader"/> 动态加载，并按需创建 RPC 客户端。
///
/// 与 OMP/Claude/Codex/DSH 同一套注册约定：激活时向作用域登记 RPC 工厂，停用时自动注销。
/// </summary>
public sealed class PiBackendPluginPackage : IPluginPackage
{
    public const string PluginId = "backend.pi";

    public string Id => PluginId;
    public string Version => "1.0.0";

    public IReadOnlyList<PluginDependencyDeclaration> Dependencies => Array.Empty<PluginDependencyDeclaration>();

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        // 只登记工厂委托，不启动任何进程；真正启动发生在会话打开时。
        BackendPluginLoader.RegisterRpcClientFactory(BackendId.Pi, spec => new PiRpcClientFactory(spec));
        scope.OnDispose(() => BackendPluginLoader.UnregisterRpcClientFactory(BackendId.Pi));
        return Task.CompletedTask;
    }
}
