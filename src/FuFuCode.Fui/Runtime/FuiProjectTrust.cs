using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>信任闸门的结论：放行，或人类选择退出（不记录决定）。</summary>
internal enum FuiTrustGate { Proceed, Quit }

/// <summary>
/// FUI 启动闸门：项目还有未决的受保护资源时，人类在终端里当场决定。
/// 决定直接写进 <c>desktop.db</c>（与 App 弹窗、CLI <c>graph trust</c> 同一份偏好），
/// 宿主每次判定都重新读库，因此不需要宿主先重启或换版本。
/// </summary>
internal static class FuiProjectTrust
{
    internal static FuiTrustGate Ensure(DesktopMetadataStore metadata, string dataRoot, string project,
        Func<ProjectTrustStatus, ProjectTrustDecision?>? ask = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        if (!Directory.Exists(project)) return FuiTrustGate.Proceed;
        var status = ProjectTrustState.Inspect(metadata, dataRoot, project);
        if (!status.RequiresDecision) return FuiTrustGate.Proceed;
        var decision = (ask ?? FuiTrustPrompt.Ask)(status);
        if (decision is null) return FuiTrustGate.Quit;
        ProjectTrustState.Decide(metadata, dataRoot, status.ProjectPath, decision.Value);
        return FuiTrustGate.Proceed;
    }
}
