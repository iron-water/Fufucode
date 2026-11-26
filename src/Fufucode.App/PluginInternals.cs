using System.Runtime.CompilerServices;

// 定向测试使用宿主内部接缝（例如终端测试注入点）。插件只经 Fufucode.App.PluginUi 契约访问宿主，
// 不使用 InternalsVisibleTo；可选插件在运行时动态加载，App 不静态引用插件程序集。
[assembly: InternalsVisibleTo("Fufucode.App.Settings.Tests")]
[assembly: InternalsVisibleTo("Fufucode.App.Terminal.Tests")]

// 插件界面契约已迁入 Fufucode.App.PluginUi。按 Fufucode.App 编译的已安装插件经类型转发继续加载。
[assembly: TypeForwardedTo(typeof(Fufucode.App.ViewModels.ViewModelBase))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IPluginWorkspacePage))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IPluginPageProvider))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.PluginPageView))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IBrowserPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.ILibraryPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.ILocalReviewPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Infrastructure.ImeEnterGuard))]
