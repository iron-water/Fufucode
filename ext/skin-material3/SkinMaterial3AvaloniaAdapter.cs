using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.SkinMaterial3;

/// <summary>Material 3 皮肤的 Avalonia 视图适配器：皮肤资源与宿主主题令牌同源，只在安装/启用后登记可用性。</summary>
public sealed class SkinMaterial3AvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "skin.material3";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        scope.AddSkin(new PluginSkinContribution(
            StorageKey: "material3",
            DisplayName: "Material 3",
            Summary: "胶囊形与色调分层",
            Description: "Material 3 样板：胶囊按钮、色调分层容器、状态层叠加（固定强调色）。",
            TokenDictionaryUri: "avares://Fufucode.App/Styles/Skins/Material3.axaml",
            ScopedStylesUri: "avares://Fufucode.App/Styles/Skins/Material3Styles.axaml"));

        return Task.CompletedTask;
    }
}
