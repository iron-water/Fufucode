using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core;
using Fufucode.Core.Plugins;
using Fufucode.Pi;

namespace Fufucode.Plugins.Omp;

/// <summary>
/// OMP 后端插件入口。OMP 的 RPC 线路与 Pi 相同，插件携带 Fufucode.Plugins.Pi.dll；
/// 与 Pi/Claude/Codex/DSH 同一套注册约定：激活时向作用域登记 RPC 工厂，停用时自动注销。
/// </summary>
public sealed class OmpBackendPluginPackage : IPluginPackage
{
    public const string PluginId = "backend.omp";

    public string Id => PluginId;
    public string Version => "1.0.0";

    public IReadOnlyList<PluginDependencyDeclaration> Dependencies =>
        Array.Empty<PluginDependencyDeclaration>();

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        BackendPluginLoader.RegisterRpcClientFactory(BackendId.Omp, spec => new PiRpcClientFactory(spec));
        scope.OnDispose(() => BackendPluginLoader.UnregisterRpcClientFactory(BackendId.Omp));
        return Task.CompletedTask;
    }
}
