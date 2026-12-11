using FuFuCode.Core;
using FuFuCode.Pi;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Pi;

/// <summary>Pi 后端扩展：激活时登记会话工厂，停用时作用域撤回；不在激活时探测或启动进程。</summary>
public sealed class PiBackendExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddBackend(BackendId.Pi, spec => new PiRpcClientFactory(spec));
        return Task.CompletedTask;
    }
}
