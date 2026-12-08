using Fufucode.Core.Extensions;

using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>RPC 型后端（Pi/OMP）的工厂登记：按进程规格造客户端工厂，真正启动发生在打开会话时。</summary>
public sealed record RpcBackend(BackendId Backend, Func<BackendProcessSpec, IRpcClientFactory?> Create);

/// <summary>
/// 外部后端挂载点（每进程一个，由扩展运行时持有）。后端扩展激活时登记、停用时撤回；
/// 未登记即不可用，调用方如实报告，不回退其他引擎。
/// </summary>
public sealed class ExternalBackends
{
    public Contributions<IBackendSessionFactory> Sessions { get; } = new();
    public Contributions<RpcBackend> Rpc { get; } = new();

    public IBackendSessionFactory? GetSessionFactory(BackendId backend) =>
        Sessions.Items.LastOrDefault(f => f.Backend == backend);

    public IRpcClientFactory? CreateRpcFactory(BackendProcessSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return Rpc.Items.LastOrDefault(r => r.Backend == spec.Backend)?.Create(spec);
    }

    public bool IsRegistered(BackendId backend) =>
        GetSessionFactory(backend) is not null || Rpc.Items.Any(r => r.Backend == backend);
}

public static class BackendScopeExtensions
{
    public static void AddBackend(this IExtensionScope scope, IBackendSessionFactory factory) =>
        scope.Add(scope.Require<ExternalBackends>().Sessions.Add(scope.Context.Id, factory));

    public static void AddBackend(this IExtensionScope scope, BackendId backend, Func<BackendProcessSpec, IRpcClientFactory?> create) =>
        scope.Add(scope.Require<ExternalBackends>().Rpc.Add(scope.Context.Id, new RpcBackend(backend, create)));
}
