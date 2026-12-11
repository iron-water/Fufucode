using System.ComponentModel;
using System.Diagnostics;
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

    /// <summary>
    /// 优雅（或强制）停止当前数据根的 FumoHost 并立即以当前进程权限重新拉起新宿主；
    /// 正在连接的 RemoteSession 会通过断线重连自动接管新宿主并恢复会话。
    /// </summary>
    public async Task<HostWelcome> RestartHostAsync(bool force = false, CancellationToken ct = default)
    {
        var layout = Options.Layout;
        string? previousEpoch = null;
        int? previousPid = null;
        try
        {
            await using var existing = await FumoHostClient.ConnectAsync(layout, Options.ClientName + "-restart", ct)
                .ConfigureAwait(false);
            previousEpoch = existing.Welcome.HostEpoch;
            previousPid = existing.Welcome.Pid;
            try
            {
                await existing.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs(Force: force), ct)
                    .ConfigureAwait(false);
            }
            catch (HostRequestException ex) when (string.Equals(ex.Error, "busy", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("FumoHost 有运行中任务，拒绝平滑重启；请等待当前回合结束或使用 /host restart force 强制重启。", ex);
            }
        }
        catch (HostUnavailableException)
        {
            // 宿主已不在运行，直接按当前进程权限启动。
        }

        if (previousPid is { } pid)
            await WaitForHostExitAsync(layout, pid, previousEpoch, ct).ConfigureAwait(false);

        await using var restarted = await HostLauncher.ConnectOrStartAsync(layout, Options.ClientName + "-restart",
            Options.HostExecutable, cancellationToken: ct).ConfigureAwait(false);
        return restarted.Welcome;
    }

    internal static async Task WaitForHostExitAsync(AppDataLayout layout, int pid, string? previousEpoch, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // 普通权限客户端等待高权限 FumoHost 退出时，WaitForExitAsync 可能因跨完整性拒绝访问抛出 Win32Exception；
            // 回退为轮询端点文件与进程存活状态。
        }

        while (!limit.IsCancellationRequested)
        {
            var current = HostEndpointFile.Read(layout);
            if (current is null || current.Pid != pid ||
                (!string.IsNullOrEmpty(previousEpoch) && !string.Equals(current.Epoch, previousEpoch, StringComparison.Ordinal)))
                return;
            await Task.Delay(80, limit.Token).ConfigureAwait(false);
        }
    }
}
