using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Plugins;

/// <summary>插件运行时通知级别（宿主无关）。</summary>
public enum PluginNoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// 宿主无关的插件运行时交互原语：由桌面 App、FUI 或无头测试宿主各自实现，
/// 让无头插件在不依赖任何具体 UI 框架的前提下完成选择、确认、输入、编辑、提示与状态汇报。
/// </summary>
public interface IPluginInteraction
{
    Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct = default);
    Task<bool> ConfirmAsync(string title, string message, CancellationToken ct = default);
    Task<string?> InputAsync(string title, string? placeholder = null, string? initialValue = null, CancellationToken ct = default);
    Task<string?> EditAsync(string title, string? prefill = null, CancellationToken ct = default);
    void Notify(string message, PluginNoticeLevel level = PluginNoticeLevel.Info);
    void SetStatus(string key, string? text);
}
