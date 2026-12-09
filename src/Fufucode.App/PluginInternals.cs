using System.Runtime.CompilerServices;

// 定向测试使用宿主内部接缝（例如设置与终端测试注入点）。
// 扩展只经 Fufucode.App.ExtensionUi 契约访问宿主，不再编译期引用 Fufucode.App，也不保留旧版类型转发相容层。
[assembly: InternalsVisibleTo("Fufucode.App.Settings.Tests")]
[assembly: InternalsVisibleTo("Fufucode.App.Browser.Tests")]
[assembly: InternalsVisibleTo("Fufucode.App.SelfTest")]
[assembly: InternalsVisibleTo("Fufucode.App.Terminal.Tests")]
[assembly: InternalsVisibleTo("Fufucode.App.Ui1.Tests")]
