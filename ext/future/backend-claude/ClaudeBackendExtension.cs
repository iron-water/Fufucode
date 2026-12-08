using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.Claude;

/// <summary>Claude 后端扩展：激活时登记会话工厂，停用时作用域撤回；不在激活时探测或启动进程。</summary>
public sealed class ClaudeBackendExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddBackend(new ClaudeSessionFactory());
        return Task.CompletedTask;
    }
}
