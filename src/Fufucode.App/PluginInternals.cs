using System.Runtime.CompilerServices;

// 定向测试使用宿主内部接缝（例如终端测试注入点）。插件只经 Fufucode.App.ExtensionUi 契约访问宿主，
// 不再编译期引用 Fufucode.App；可选插件在运行时动态加载，App 不静态引用插件程序集。
// 仅为兼容按旧版 Fufucode.App 编译、已装在用户数据根里的终端插件二进制（其中直接调用 SkinDialog）。
// 新的终端插件源码只引用 PluginUi，编译期已无法访问宿主内部类型；旧版本淘汰后删除此行。
[assembly: InternalsVisibleTo("Fufucode.Extensions.Terminal")]
[assembly: InternalsVisibleTo("Fufucode.App.Settings.Tests")]
[assembly: InternalsVisibleTo("Fufucode.App.Terminal.Tests")]

// 插件界面契约已迁入 Fufucode.App.ExtensionUi。按 Fufucode.App 编译的已安装插件经类型转发继续加载。
[assembly: TypeForwardedTo(typeof(Fufucode.App.ViewModels.ViewModelBase))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Streaming.MessageRebuilder))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Streaming.TimelineEntry))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Streaming.TimelineEntryKind))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Streaming.ErrorEntry))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Streaming.TimelineBatch))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IPluginWorkspacePage))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IPluginPageProvider))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.PluginPageView))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.IBrowserPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.ILibraryPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.Plugins.ILocalReviewPageFactory))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Infrastructure.ImeEnterGuard))]

// 文件预览契约同样迁入 PluginUi（2026-11-26，扩展预览改为运行时插件）。
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.IFilePreviewProvider))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewKind))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewRequest))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewTreeNode))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewTableRow))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewResult))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewPluginMediaKind))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewPluginDescriptor))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.IFilePreviewPlugin))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.FilePreviewPluginRegistry))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.UnsupportedFilePreviewPlugin))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.BuiltInComplexPreviewPlugins))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.SafeFileReadResult))]
[assembly: TypeForwardedTo(typeof(Fufucode.App.Features.FilePreview.SafeFileReader))]
