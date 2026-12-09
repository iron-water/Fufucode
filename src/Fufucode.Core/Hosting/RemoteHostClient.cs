using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;

namespace Fufucode.Core.Hosting;

/// <summary>客户端访问 <c>FumoHost</c> 无头扩展运行时与全局资源池的轻量 RPC 封装（H5 / H6）。</summary>
public sealed class RemoteHostClient(RemoteSessionOptions options)
{
    public RemoteSessionOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));

    public Task<HostExtensionsSnapshot> ListExtensionsAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostExtensionsSnapshot>(Options, HostProtocol.Ops.ExtensionsList, null, ct);

    public Task<HostExtensionsSnapshot> SetExtensionEnabledAsync(string id, bool enabled, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostExtensionsSnapshot>(Options, HostProtocol.Ops.ExtensionsSetEnabled,
            new HostExtensionEnableArgs(id, enabled), ct);

    public Task<HostExtensionsSnapshot> ResetExtensionAsync(string id, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostExtensionsSnapshot>(Options, HostProtocol.Ops.ExtensionsReset,
            new HostExtensionIdArgs(id), ct);

    public Task<HostExtensionsSnapshot> RetryExtensionAsync(string id, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostExtensionsSnapshot>(Options, HostProtocol.Ops.ExtensionsRetry,
            new HostExtensionIdArgs(id), ct);

    public Task<HostExtensionsSnapshot> RescanExtensionsAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostExtensionsSnapshot>(Options, HostProtocol.Ops.ExtensionsRescan, null, ct);

    public Task SetExtensionProjectAsync(string? projectPath, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<object>(Options, HostProtocol.Ops.ExtensionsSetProject,
            new HostProjectArgs(projectPath), ct);

    /// <summary>项目的信任状态与受保护资源：宿主是唯一读者，各端据它决定是否先问人类。</summary>
    public Task<ProjectTrustStatus> ProjectTrustAsync(string projectPath, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<ProjectTrustStatus>(Options, HostProtocol.Ops.ProjectTrust,
            new HostProjectTrustArgs(projectPath), ct);

    /// <summary>保存人类的项目信任决定并返回生效后的状态。</summary>
    public Task<ProjectTrustStatus> SetProjectTrustAsync(string projectPath, ProjectTrustDecision decision,
        CancellationToken ct = default) =>
        RemoteSession.QueryAsync<ProjectTrustStatus>(Options, HostProtocol.Ops.ProjectTrustSet,
            new HostProjectTrustSetArgs(projectPath, decision), ct);

    public Task<IReadOnlyList<HostExtensionSettingsSection>> ExtensionSettingsAsync(string id, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<IReadOnlyList<HostExtensionSettingsSection>>(Options, HostProtocol.Ops.ExtensionsSettings,
            new HostExtensionIdArgs(id), ct);

    public Task<IReadOnlyList<HostExtensionSettingsSection>> WriteExtensionSettingAsync(string id, string @namespace,
        string key, string value, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<IReadOnlyList<HostExtensionSettingsSection>>(Options, HostProtocol.Ops.ExtensionsWriteSetting,
            new HostExtensionSettingWriteArgs(id, @namespace, key, value), ct);

    public Task<IReadOnlyList<HostExtensionPanelSnapshot>> ExtensionPanelsAsync(string id, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<IReadOnlyList<HostExtensionPanelSnapshot>>(Options, HostProtocol.Ops.ExtensionsPanels,
            new HostExtensionIdArgs(id), ct);

    public async Task<string> RunExtensionPanelActionAsync(string id, string panelId, string actionId, CancellationToken ct = default) =>
        (await RemoteSession.QueryAsync<HostTextResult>(Options, HostProtocol.Ops.ExtensionsRunPanelAction,
            new HostExtensionPanelActionArgs(id, panelId, actionId), ct).ConfigureAwait(false)).Text;

    public Task<IReadOnlyList<HostDiagramRendererInfo>> DiagramsAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<IReadOnlyList<HostDiagramRendererInfo>>(Options, HostProtocol.Ops.ExtensionsDiagrams, null, ct);

    public Task<HostDiagramRenderResult> RenderDiagramAsync(HostDiagramRenderArgs args, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostDiagramRenderResult>(Options, HostProtocol.Ops.ExtensionsRenderDiagram, args, ct);

    public Task<HostResourceSnapshot> ResourcesAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostResourceSnapshot>(Options, HostProtocol.Ops.Resources, null, ct);

    public Task<HostWorkspaceLease> AcquireWorkspaceAsync(HostWorkspaceAcquireArgs args, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostWorkspaceLease>(Options, HostProtocol.Ops.WorkspaceAcquire, args, ct);

    public Task ReleaseWorkspaceAsync(string leaseId, bool reusable = true, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<object>(Options, HostProtocol.Ops.WorkspaceRelease,
            new HostWorkspaceReleaseArgs(leaseId, reusable), ct);

    public Task FocusSessionAsync(string sessionId, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<object>(Options, HostProtocol.Ops.Focus,
            new HostSessionArgs(sessionId), ct);

    public Task<HostBrowserRelayStatus> BrowserRelayStatusAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostBrowserRelayStatus>(Options, HostProtocol.Ops.BrowserRelayStatus, null, ct);

    public Task<HostBrowserRelayPairResult> BrowserRelayPairAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostBrowserRelayPairResult>(Options, HostProtocol.Ops.BrowserRelayPair, null, ct);

    public Task<IReadOnlyList<BrowserRelayDeviceRecord>> BrowserRelayDevicesAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<IReadOnlyList<BrowserRelayDeviceRecord>>(Options, HostProtocol.Ops.BrowserRelayDevices, null, ct);

    public Task<HostBrowserRelayRevokeResult> BrowserRelayRevokeDeviceAsync(string deviceId, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostBrowserRelayRevokeResult>(Options, HostProtocol.Ops.BrowserRelayRevoke,
            new HostBrowserRelayDeviceIdArgs(deviceId), ct);

    public Task<HostBrowserRelayClaimResult> BrowserRelayClaimAsync(string agentId, string? browserId = null, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostBrowserRelayClaimResult>(Options, HostProtocol.Ops.BrowserRelayClaim,
            new HostBrowserRelayClaimArgs(agentId, browserId), ct);

    public Task<HostBrowserRelayReleaseResult> BrowserRelayReleaseAsync(string agentId, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostBrowserRelayReleaseResult>(Options, HostProtocol.Ops.BrowserRelayRelease,
            new HostBrowserRelayReleaseArgs(agentId), ct);

    public Task<HostSchedulesSnapshot> SchedulesListAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSchedulesSnapshot>(Options, HostProtocol.Ops.SchedulesList, null, ct);

    public Task<HostSchedulesSnapshot> SchedulesSaveAsync(IReadOnlyList<ScheduledTaskItem> tasks, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSchedulesSnapshot>(Options, HostProtocol.Ops.SchedulesSave,
            new HostSchedulesSaveArgs(tasks), ct);

    public Task<HostScheduleClaimResult> SchedulesClaimAsync(string id, string state, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostScheduleClaimResult>(Options, HostProtocol.Ops.SchedulesClaim,
            new HostScheduleClaimArgs(id, state), ct);

    public Task<HostSpeechStatus> SpeechStatusAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechStatus, null, ct);

    public Task<HostSpeechStatus> SpeechSpeakAsync(string text, int? rate = null, int? volume = null, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechSpeak,
            new HostSpeechSpeakArgs(text, rate, volume), ct);

    public Task<HostSpeechStatus> SpeechPauseAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechPause, null, ct);

    public Task<HostSpeechStatus> SpeechResumeAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechResume, null, ct);

    public Task<HostSpeechStatus> SpeechStopAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechStop, null, ct);

    public Task<HostSpeechStatus> SpeechConfigureAsync(int? rate = null, int? volume = null, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSpeechStatus>(Options, HostProtocol.Ops.SpeechConfigure,
            new HostSpeechConfigureArgs(rate, volume), ct);

    public Task<HostStatus> StatusAsync(CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostStatus>(Options, HostProtocol.Ops.Status, null, ct);

    public Task<HostPendingApprovalsSnapshot> ListApprovalsAsync(string? sessionId = null, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostPendingApprovalsSnapshot>(Options, HostProtocol.Ops.ApprovalsList,
            new HostApprovalsListArgs(sessionId), ct);

    public Task<HostApprovalClosed> ApproveAsync(string sessionId, string approvalId, string decision, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostApprovalClosed>(Options, HostProtocol.Ops.Approve,
            new HostApproveArgs(sessionId, approvalId, decision), ct);

    public Task RespondDialogAsync(HostDialogArgs args, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<object>(Options, HostProtocol.Ops.RespondDialog, args, ct);

    public Task<HostSessionInfo> RenameSessionAsync(string sessionId, string name, bool userSet = true, CancellationToken ct = default) =>
        RemoteSession.QueryAsync<HostSessionInfo>(Options, HostProtocol.Ops.Rename,
            new HostRenameArgs(sessionId, name, userSet), ct);
}
