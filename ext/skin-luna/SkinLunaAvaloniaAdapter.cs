using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.SkinLuna;

/// <summary>Windows XP Luna 皮肤的 Avalonia 视图适配器：皮肤资源与宿主主题令牌同源，只在安装/启用后登记可用性。</summary>
public sealed class SkinLunaAvaloniaAdapter : IPluginViewAdapter
{
    public string PluginId => "skin.luna";
    public string HostAdapter => "avalonia";

    public Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        scope.AddSkin(new PluginSkinContribution(
            StorageKey: "luna",
            DisplayName: "Luna",
            Summary: "XP 经典圆润高对比",
            Description: "Windows XP Luna Blue 风格：圆润控件、经典蓝标题栏与高对比选择态。",
            TokenDictionaryUri: "avares://Fufucode.App/Styles/Skins/Luna.axaml",
            ScopedStylesUri: "avares://Fufucode.App/Styles/Skins/LunaStyles.axaml"));

        return Task.CompletedTask;
    }
}
