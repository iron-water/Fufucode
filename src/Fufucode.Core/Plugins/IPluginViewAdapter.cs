using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Plugins;

/// <summary>
/// 宿主视图适配器契约（如 Avalonia UI 适配层）。
/// 仅在提供匹配 <see cref="HostAdapter"/> 的图形宿主上加载，并通过共享的
/// <see cref="IPluginScope"/> 挂载界面贡献与可逆清理回调。
/// </summary>
public interface IPluginViewAdapter
{
    IReadOnlyList<Type> Optional => [];
    string PluginId { get; }
    string HostAdapter { get; }
    Task AttachAsync(IPluginScope scope, CancellationToken cancellationToken = default);
}
