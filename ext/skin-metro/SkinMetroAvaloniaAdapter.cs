using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.SkinMetro;

/// <summary>Metro 皮肤的 Avalonia 视图适配器：皮肤资源与宿主主题令牌同源，只在安装/启用后登记可用性。</summary>
public sealed class SkinMetroAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "skin.metro";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        scope.AddSkin(new PluginSkinContribution(
            StorageKey: "metro",
            DisplayName: "Metro",
            Summary: "Win8 直角平面色块",
            Description: "Windows 8 风格样板：直角、平面色块、整块强调色选择态（固定强调色）。",
            TokenDictionaryUri: "avares://Fufucode.App/Styles/Skins/Metro.axaml",
            ScopedStylesUri: "avares://Fufucode.App/Styles/Skins/MetroStyles.axaml"));

        return Task.CompletedTask;
    }
}
