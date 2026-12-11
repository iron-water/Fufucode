using CommunityToolkit.Mvvm.ComponentModel;

namespace FuFuCode.App.ViewModels;

// 视图模型的公共基类，位于插件界面契约程序集：宿主与插件引用同一个类型，
// 插件的页面视图模型不需要、也不允许引用 FuFuCode.App.exe。

/// <summary>ObservableObject 的可复用基类。</summary>
public abstract class ViewModelBase : ObservableObject
{
}
