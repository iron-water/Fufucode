using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Fui;

/// <summary>信任闸门的结论：放行、人类退出，或宿主还是不提供信任查询的旧版本。</summary>
internal enum FuiTrustGate { Proceed, Quit, HostLacksTrustQuery }

/// <summary>
/// FUI 启动闸门：宿主报告该项目还有未决的受保护资源时，人类在终端里当场决定，
/// 决定经宿主写入 <c>desktop.db</c>（与 App / CLI 同一份），之后同一个项目不再追问。
/// </summary>
internal static class FuiProjectTrust
{
    /// <summary>
    /// 人类选择退出时不记录任何决定。宿主暂时连不上，或还是没有 <c>project.trust</c> 的旧版本时，
    /// 不在这里挡住启动：交给后续打开路径自己报错。
    /// </summary>
    internal static async Task<FuiTrustGate> EnsureAsync(RemoteSessionOptions options, string project,
        CancellationToken cancellationToken, Func<ProjectTrustStatus, ProjectTrustDecision?>? ask = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        if (!Directory.Exists(project)) return FuiTrustGate.Proceed;
        var host = new RemoteHostClient(options);
        ProjectTrustStatus status;
        try
        {
            status = await host.ProjectTrustAsync(AppDataLayout.NormalizeProjectPath(project), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostRequestException)
        {
            return FuiTrustGate.HostLacksTrustQuery;
        }
        catch (HostUnavailableException)
        {
            return FuiTrustGate.Proceed;
        }
        if (!status.RequiresDecision) return FuiTrustGate.Proceed;
        var decision = (ask ?? FuiTrustPrompt.Ask)(status);
        if (decision is null) return FuiTrustGate.Quit;
        await host.SetProjectTrustAsync(status.ProjectPath, decision.Value, cancellationToken).ConfigureAwait(false);
        return FuiTrustGate.Proceed;
    }
}
