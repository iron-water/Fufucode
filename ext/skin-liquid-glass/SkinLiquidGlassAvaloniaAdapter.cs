using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.SkinLiquidGlass;

/// <summary>Liquid Glass 皮肤的 Avalonia 视图适配器：皮肤资源与宿主主题令牌同源，只在安装/启用后登记可用性。</summary>
public sealed class SkinLiquidGlassAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "skin.liquidglass";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        scope.AddSkin(new PluginSkinContribution(
            StorageKey: "liquidglass",
            DisplayName: "Liquid Glass",
            Summary: "iOS 26 液态玻璃",
            Description: "iOS 26 风格：SKSL 自绘液态玻璃（折射/色散/边缘高光），跟随系统强调色。",
            TokenDictionaryUri: "avares://Fufucode.App/Styles/Skins/LiquidGlass/LiquidGlassTokens.axaml",
            ScopedStylesUri: "avares://Fufucode.App/Styles/Skins/LiquidGlass/LiquidGlassStyles.axaml"));

        return Task.CompletedTask;
    }
}
