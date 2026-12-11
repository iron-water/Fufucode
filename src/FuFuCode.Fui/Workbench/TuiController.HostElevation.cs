using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string HostElevationDialogId = "host-elevation";
    private string? _announcedHostElevationEpoch;
    private bool? _announcedHostElevated;
    private bool _announcedClientElevated;

    private void CheckHostElevationMismatch(bool appendTranscriptNotice = true)
    {
        if (_active is not IFuiStatusProvider statusProvider || statusProvider.HostIsElevated is not { } hostElevated)
            return;

        var clientElevated = HostElevation.IsCurrentProcessElevated();
        var epoch = statusProvider.HostEpoch ?? "";
        if (_announcedHostElevated == hostElevated &&
            _announcedClientElevated == clientElevated &&
            string.Equals(_announcedHostElevationEpoch, epoch, StringComparison.Ordinal))
            return;

        _announcedHostElevationEpoch = epoch;
        _announcedHostElevated = hostElevated;
        _announcedClientElevated = clientElevated;
        Dirty = true;

        if (!appendTranscriptNotice || clientElevated == hostElevated)
            return;

        if (clientElevated)
        {
            AppendLine("info",
                "⚠ 权限提示：当前为管理员终端，但连接的后台 FumoHost 为普通用户权限——AI 工具执行不会提权（手敲 ! 命令为管理员权限）。点击顶栏「⚠ 宿主普通权限」或输入 /host restart 可重启宿主对齐权限。");
        }
        else
        {
            AppendLine("info",
                "⚠ 权限警告：当前为普通终端，但连接的后台 FumoHost 为管理员权限——AI 工具将以管理员权限执行！点击顶栏「⚠ 宿主管理员」或输入 /host restart 可切换回普通权限宿主。");
        }
    }

    private void RunHostCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            OpenHostElevationDialog();
            return;
        }
        if (trimmed.Equals("restart", StringComparison.OrdinalIgnoreCase))
        {
            StartHostRestart(force: false);
            return;
        }
        if (trimmed.Equals("restart force", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("restart --force", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("restart -f", StringComparison.OrdinalIgnoreCase))
        {
            StartHostRestart(force: true);
            return;
        }
        Error($"未知 /host 子命令：{trimmed}。可选：status、restart、restart force。");
    }

    private void OpenHostElevationDialog()
    {
        if (_job is not null)
        {
            Error("请等待当前后台操作完成后再查看宿主状态。");
            return;
        }

        if (_active is not IFuiHostControlSession hostControl)
        {
            var clientElevated = HostElevation.IsCurrentProcessElevated();
            var hostElevated = (_active as IFuiStatusProvider)?.HostIsElevated;
            var hostText = hostElevated is { } h ? HostElevation.Label(h) : "无独立 FumoHost（进程内会话）";
            OpenDialog(new FuiDialog(
                HostElevationDialogId,
                "FumoHost 宿主权限状态",
                [
                    FuiDialogField.Note("client", $"当前终端权限：{HostElevation.Label(clientElevated)}"),
                    FuiDialogField.Note("host", $"后台宿主权限：{hostText}"),
                    FuiDialogField.Note("note", "当前会话未连接到可重启的 FumoHost 实例。")
                ],
                [new("cancel", "关闭", Primary: true)],
                footerHint: "Enter / Esc 关闭"));
            return;
        }

        Begin("host-status", async ct =>
        {
            var snapshot = await hostControl.ReadHostElevationAsync(ct).ConfigureAwait(false);
            return new Result(HostElevation: snapshot);
        }, cancellable: true);
    }

    private void ShowHostElevationDialog(FuiHostElevationSnapshot snapshot)
    {
        var mismatch = snapshot.ClientElevated != snapshot.HostElevated;
        var subtitle = mismatch
            ? snapshot.ClientElevated
                ? "⚠ 当前管理员终端连在普通权限宿主上，AI 工具未提权"
                : "⚠ 当前普通终端连在管理员权限宿主上，AI 工具具备管理员权限"
            : $"✓ 当前终端与 FumoHost 权限一致（{HostElevation.Label(snapshot.HostElevated)}）";

        var epochShort = string.IsNullOrEmpty(snapshot.HostEpoch)
            ? "-"
            : snapshot.HostEpoch[..Math.Min(8, snapshot.HostEpoch.Length)];

        var fields = new List<FuiDialogField>
        {
            FuiDialogField.Note("terminal", $"当前终端权限：{HostElevation.Label(snapshot.ClientElevated)}"),
            FuiDialogField.Note("host",
                $"后台 FumoHost：{HostElevation.Label(snapshot.HostElevated)} · PID {snapshot.HostPid} · Epoch {epochShort}"),
            FuiDialogField.Note("load",
                $"活会话 {snapshot.LiveSessions} 个 · 活跃回合 {snapshot.ActiveTurns} · 排队 {snapshot.WaitingTurns}"),
            FuiDialogField.Note("scope",
                "说明：AI 工具（run_command / 文件读写 / 子代理 / 扩展）继承 FumoHost 权限；输入框手敲 ! / !! 继承当前终端权限。"),
            FuiDialogField.Note("effect",
                mismatch
                    ? $"重启后将以「{HostElevation.Label(snapshot.ClientElevated)}」权限拉起新 FumoHost；所有打开的 FUI 标签页与桌面端会自动重连。"
                    : "重启 FumoHost 会刷新后台宿主进程，随后打开的会话将自动重连。")
        };

        var buttons = mismatch
            ? new FuiDialogButton[]
            {
                new("restart", $"重启宿主为「{HostElevation.Label(snapshot.ClientElevated)}」", Primary: true),
                new("restart-force", "强制重启（中断运行中回合）", Destructive: true),
                new("cancel", "关闭")
            }
            : new FuiDialogButton[]
            {
                new("cancel", "关闭", Primary: true),
                new("restart", "重启 FumoHost")
            };

        OpenDialog(new FuiDialog(
            HostElevationDialogId,
            "FumoHost 宿主权限与状态",
            fields,
            buttons,
            subtitle: subtitle,
            footerHint: "Tab / ←→ 切换按钮 · Enter 执行 · Esc 关闭 · 快捷命令：/host restart [force]",
            onSubmit: (buttonId, _) =>
            {
                CloseDialog();
                if (buttonId == "restart") StartHostRestart(force: false);
                else if (buttonId == "restart-force") StartHostRestart(force: true);
            }));
    }

    private void StartHostRestart(bool force)
    {
        if (_active is not IFuiHostControlSession hostControl)
        {
            Error("当前会话未连接到可重启的 FumoHost。");
            return;
        }
        if (_job is not null)
        {
            Error("请等待当前后台操作完成后再重启 FumoHost。");
            return;
        }
        if (!force && AnyTabRunning())
        {
            Error("当前有正在运行的回合，无法平滑重启 FumoHost；请等回合结束，或执行 /host restart force 强制重启。");
            return;
        }

        Begin("host-restart", async ct =>
        {
            var welcome = await hostControl.RestartHostAsync(force, ct).ConfigureAwait(false);
            return new Result(Action: new(
                $"已重启 FumoHost（PID {welcome.Pid} · 权限：{HostElevation.Label(welcome.IsElevated)}），会话正在自动重连。"));
        }, cancellable: true);
    }
}
