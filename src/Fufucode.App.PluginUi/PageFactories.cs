namespace Fufucode.App.Features.Plugins;

/// <summary>
/// 浏览器页面由 App 组合根创建，插件只负责声明页面贡献和生命周期。
/// 这样 WebView2、设置桥和聊天引用仍由宿主接线，插件不必复制产品 UI。
/// </summary>
public interface IBrowserPageFactory
{
    IPluginWorkspacePage CreatePage();
}

/// <summary>资料库页面由 App 组合根创建；插件只声明安装生命周期。</summary>
public interface ILibraryPageFactory
{
    IPluginWorkspacePage CreatePage();
}

/// <summary>本地审查页面由 App 组合根创建；插件只声明安装生命周期。</summary>
public interface ILocalReviewPageFactory
{
    IPluginWorkspacePage CreatePage();
}
