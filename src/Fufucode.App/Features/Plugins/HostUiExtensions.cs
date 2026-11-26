namespace Fufucode.App.Features.Plugins;

/// <summary>
/// 本进程唯一的界面扩展登记表。组合根经插件服务解析把它交给插件；
/// 文件预览、会话导出与交互组件在使用时读取它，因此插件装卸后无需重建这些宿主对象。
/// </summary>
internal static class HostUiExtensions
{
    public static UiExtensionRegistry Registry { get; } = new();
}
