using FuFuCode.Core;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    /// <summary>宿主在会话空闲时热切换模型客户端并写入全局端点设置，失败时恢复原设置。</summary>
    public async Task<ITuiSession> ReconnectWithEndpointAsync(CompatibleEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using var operation = BeginOperation(ct);
        await FuiHostCalls.Run(() => _remote.ReconnectAsync(endpoint, operation.Token));
        return this;
    }
}
