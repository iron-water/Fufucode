using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

/// <summary>
/// FUI 启动闸门：宿主报告该项目还有未决的受保护资源时，人类在终端里当场决定，
/// 决定经宿主写入 <c>desktop.db</c>（与 App / CLI 同一份），之后同一个项目不再追问。
/// </summary>
internal static class FuiProjectTrust
{
    /// <summary>
    /// 返回 false 表示人类选择退出、没有记录任何决定。宿主暂时不可用或版本不认识该操作时返回 true，
    /// 让后续打开路径自己报错，不在这里挡住启动。
    /// </summary>
    internal static async Task<bool> EnsureAsync(RemoteSessionOptions options, string project,
        CancellationToken cancellationToken, Func<ProjectTrustStatus, ProjectTrustDecision?>? ask = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        if (!Directory.Exists(project)) return true;
        var host = new RemoteHostClient(options);
        ProjectTrustStatus status;
        try
        {
            status = await host.ProjectTrustAsync(AppDataLayout.NormalizeProjectPath(project), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is HostRequestException or HostUnavailableException)
        {
            return true;
        }
        if (!status.RequiresDecision) return true;
        var decision = (ask ?? FuiTrustPrompt.Ask)(status);
        if (decision is null) return false;
        await host.SetProjectTrustAsync(status.ProjectPath, decision.Value, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
