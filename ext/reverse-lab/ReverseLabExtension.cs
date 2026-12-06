using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.ReverseLab;

/// <summary>
/// Seep 逆向工程工作台扩展。激活时启动 MCP 子进程并按真实 tools/list 登记工具，联动启动合规转译中继，
/// 注入作战协议人格；停用时作用域按后进先出撤回工具、终止子进程、停止中继。
/// 工作台未部署或握手失败时激活失败并如实记录原因，不留半套工具。
/// </summary>
public sealed class ReverseLabExtension : IExtension
{
    public async Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var relay = new ReverseLabRelayHost();
        scope.Add(relay);
        var bridge = new SeepMcpClientBridge();
        scope.Add(bridge);

        await bridge.StartAsync(cancellationToken).ConfigureAwait(false);
        if (bridge.Definitions.Count == 0)
            throw new InvalidOperationException(bridge.LastError ?? "Seep 工作台 MCP 服务没有返回工具。");
        scope.AddTools(bridge);
        if (SeepReverseLabAssets.IsPersonaAvailable)
            scope.AddPromptSection(() => SeepReverseLabAssets.SystemPromptFragment);
        await relay.StartAsync(cancellationToken).ConfigureAwait(false);
        scope.AddPanel(new ExtensionPanel("seep-reverse-lab", "Seep 逆向工作台", () => new ExtensionPanelSnapshot(
            "Seep 逆向工作台",
            [
                new("MCP 服务", bridge.IsRunning ? $"运行中（{bridge.ServerInfo}）" : "未运行"),
                new("工具数", bridge.ToolCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("合规中继", relay.State.ToString()),
            ],
            bridge.LastError is { } error ? [error] : [],
            [])));
    }
}
