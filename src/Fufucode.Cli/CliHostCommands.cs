using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.Cli;

internal static class CliHostCommands
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public const string Usage = """
        FumoHost daemon commands

        Usage:
          fufucode host status [--json]
          fufucode host start [--json]
          fufucode host stop [--force] [--json]
          fufucode host restart [--force] [--json]
          fufucode host log [--lines <n>]
          fufucode host autostart status | enable | disable [--exe <path>] [--json]
        """;

    public static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken cancellationToken)
    {
        var args = options.Arguments;
        var layout = new AppDataLayout(options.AppDataRoot);
        if (args.Count == 0)
            return await StatusAsync(layout, options.Json, output, cancellationToken);

        return args[0].ToLowerInvariant() switch
        {
            "help" or "--help" or "-h" => await HelpAsync(output),
            "status" => await StatusAsync(layout, options.Json, output, cancellationToken),
            "start" => await StartAsync(layout, options.Json, output, cancellationToken),
            "stop" => await StopAsync(layout, args.Skip(1).ToArray(), options.Json, output, cancellationToken),
            "restart" => await RestartAsync(layout, args.Skip(1).ToArray(), options.Json, output, cancellationToken),
            "log" => await LogAsync(layout, args.Skip(1).ToArray(), output),
            "autostart" => await AutostartAsync(layout, args.Skip(1).ToArray(), options.Json, output),
            _ => throw new ArgumentException($"未知的 host 子命令：{args[0]}\n\n{Usage}"),
        };
    }

    private static async Task<int> HelpAsync(TextWriter output)
    {
        await output.WriteLineAsync(Usage);
        return 0;
    }

    private static string LogPathOf(AppDataLayout layout) =>
        Path.Combine(HostEndpointFile.DirectoryOf(layout), "host.log");

    private static async Task<int> StatusAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        var executable = HostLauncher.FindExecutable();
        var logPath = LogPathOf(layout);
        var autostart = HostAutostart.GetStatus(layout);
        var endpoint = HostEndpointFile.Read(layout);
        HostStatus? status = null;
        HostResourceSnapshot? resources = null;
        HostBrowserRelayStatus? relay = null;
        string? connectError = null;

        if (endpoint is not null)
        {
            try
            {
                await using var client = await FumoHostClient.ConnectAsync(layout, "cli-host-status", ct);
                status = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, ct);
                resources = await client.RequestAsync<HostResourceSnapshot>(HostProtocol.Ops.Resources, null, ct);
                relay = await client.RequestAsync<HostBrowserRelayStatus>(HostProtocol.Ops.BrowserRelayStatus, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                connectError = ex.GetBaseException().Message;
            }
        }

        var running = status is not null;
        var clientElevated = HostElevation.IsCurrentProcessElevated();
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                running,
                clientElevated,
                dataRoot = layout.Root,
                executable,
                logPath,
                endpoint = endpoint is null ? null : new { endpoint.Pid, endpoint.Port, endpoint.Protocol, endpoint.Epoch, endpoint.StartedAtUtc },
                status,
                resources,
                browserRelay = relay,
                autostart,
                error = connectError,
            }, PrettyJson));
            return 0;
        }

        await output.WriteLineAsync($"FumoHost ({layout.Root}): {(running ? "运行中" : "未运行")}");
        if (status is not null && endpoint is not null)
        {
            var elevationNote = status.IsElevated != clientElevated
                ? $"（与当前终端「{HostElevation.Label(clientElevated)}」权限不一致）"
                : "（与当前终端一致）";
            await output.WriteLineAsync($"  PID={status.Pid}  Port={endpoint.Port}  Epoch={status.Epoch[..Math.Min(8, status.Epoch.Length)]}  Started={status.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            await output.WriteLineAsync($"  权限：{HostElevation.Label(status.IsElevated)}{elevationNote}");
            await output.WriteLineAsync($"  活会话：{status.Sessions.Count}  活跃回合：{resources?.ActiveTurns ?? 0}  排队回合：{resources?.WaitingTurns ?? 0}");
            if (relay is not null)
                await output.WriteLineAsync($"  浏览器网关：{(relay.Running ? $"{relay.BindAddress}:{relay.Port}（浏览器 {relay.Browsers.Count}）" : "未启动")}");
        }
        else if (!string.IsNullOrWhiteSpace(connectError))
        {
            await output.WriteLineAsync($"  连接失败：{connectError}");
        }
        await output.WriteLineAsync($"  可执行文件：{executable ?? "(未找到)"}");
        await output.WriteLineAsync($"  日志：{logPath}");
        await output.WriteLineAsync($"  登录自启：{(autostart.Enabled ? $"已启用 ({autostart.Mechanism})" : "未启用")}");
        return 0;
    }

    private static async Task<int> StartAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        await using var client = await HostLauncher.ConnectOrStartAsync(layout, "cli-host-start", cancellationToken: ct);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                running = true,
                pid = client.Welcome.Pid,
                port = client.Endpoint.Port,
                epoch = client.Welcome.HostEpoch,
                dataRoot = client.Welcome.DataRoot,
                isElevated = client.Welcome.IsElevated,
            }, PrettyJson));
        }
        else
        {
            await output.WriteLineAsync($"FumoHost 运行中：PID={client.Welcome.Pid} Port={client.Endpoint.Port} 权限={HostElevation.Label(client.Welcome.IsElevated)}");
        }
        return 0;
    }

    private static async Task<int> StopAsync(AppDataLayout layout, string[] args, bool json, TextWriter output, CancellationToken ct)
    {
        var force = ParseForceFlag(args, "stop");
        var outcome = await StopCoreAsync(layout, force, ct);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(outcome, PrettyJson));
        }
        else
        {
            await output.WriteLineAsync(outcome.State switch
            {
                "not_running" => "FumoHost 未运行。",
                "busy" => "FumoHost 有运行中任务，拒绝平滑退出；可加 --force 强制停止。",
                _ => $"FumoHost 已停止（PID={outcome.Pid}）。",
            });
        }
        return outcome.State == "busy" ? 1 : 0;
    }

    private static async Task<int> RestartAsync(AppDataLayout layout, string[] args, bool json, TextWriter output, CancellationToken ct)
    {
        var force = ParseForceFlag(args, "restart");
        var stopped = await StopCoreAsync(layout, force, ct);
        if (stopped.State == "busy")
        {
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, reason = "busy", previousPid = stopped.Pid }, PrettyJson));
            else await output.WriteLineAsync("FumoHost 有运行中任务，拒绝平滑重启；可加 --force 强制重启。");
            return 1;
        }
        await using var client = await HostLauncher.ConnectOrStartAsync(layout, "cli-host-restart", cancellationToken: ct);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                previousPid = stopped.Pid,
                pid = client.Welcome.Pid,
                port = client.Endpoint.Port,
                epoch = client.Welcome.HostEpoch,
                isElevated = client.Welcome.IsElevated,
            }, PrettyJson));
        }
        else
        {
            await output.WriteLineAsync($"FumoHost 已重启：PID={client.Welcome.Pid} Port={client.Endpoint.Port} 权限={HostElevation.Label(client.Welcome.IsElevated)}");
        }
        return 0;
    }

    private sealed record StopOutcome(string State, int? Pid);

    private static async Task<StopOutcome> StopCoreAsync(AppDataLayout layout, bool force, CancellationToken ct)
    {
        FumoHostClient client;
        try { client = await FumoHostClient.ConnectAsync(layout, "cli-host-stop", ct); }
        catch (HostUnavailableException) { return new("not_running", null); }

        var pid = client.Welcome.Pid;
        var epoch = client.Welcome.HostEpoch;
        await using (client)
        {
            try
            {
                await client.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs(Force: force), ct);
            }
            catch (HostRequestException ex) when (string.Equals(ex.Error, "busy", StringComparison.OrdinalIgnoreCase))
            {
                return new("busy", pid);
            }
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
                await proc.WaitForExitAsync(wait.Token);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // 普通权限客户端等待高权限宿主退出时可能抛出 Win32Exception，回退轮询端点文件。
        }
        while (!wait.IsCancellationRequested)
        {
            var current = HostEndpointFile.Read(layout);
            if (current is null || current.Pid != pid || !string.Equals(current.Epoch, epoch, StringComparison.Ordinal))
                break;
            await Task.Delay(80, wait.Token);
        }
        return new("stopped", pid);
    }

    private static async Task<int> LogAsync(AppDataLayout layout, string[] args, TextWriter output)
    {
        var count = 50;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--lines" or "-n" && i + 1 < args.Length && int.TryParse(args[i + 1], out var n) && n > 0)
            {
                count = n;
                i++;
            }
            else
            {
                throw new ArgumentException($"未知 log 参数：{args[i]}");
            }
        }
        var path = LogPathOf(layout);
        if (!File.Exists(path))
        {
            await output.WriteLineAsync($"日志文件不存在：{path}");
            return 0;
        }
        var lines = await File.ReadAllLinesAsync(path);
        var start = Math.Max(0, lines.Length - count);
        for (var i = start; i < lines.Length; i++)
            await output.WriteLineAsync(lines[i]);
        return 0;
    }

    private static async Task<int> AutostartAsync(AppDataLayout layout, string[] args, bool json, TextWriter output)
    {
        var sub = args.Length == 0 ? "status" : args[0].ToLowerInvariant();
        string? exeOverride = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--exe" && i + 1 < args.Length) exeOverride = args[++i];
            else throw new ArgumentException($"未知 autostart 参数：{args[i]}");
        }

        HostAutostartStatus status = sub switch
        {
            "status" => HostAutostart.GetStatus(layout),
            "enable" => HostAutostart.Enable(
                exeOverride ?? HostLauncher.FindExecutable() ?? throw new InvalidOperationException("找不到 FumoHost 可执行文件；可用 --exe 指定。"),
                layout),
            "disable" => HostAutostart.Disable(layout),
            _ => throw new ArgumentException("用法：fufucode host autostart status | enable | disable [--exe <path>] [--json]"),
        };

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(status, PrettyJson));
        }
        else
        {
            await output.WriteLineAsync(status.Enabled
                ? $"已启用：{status.EntryName} ({status.Location}) -> {status.Command}"
                : $"未启用：{status.EntryName} ({status.Mechanism})");
            if (status.Enabled && status.Mechanism == "systemd-user")
                await output.WriteLineAsync($"systemctl --user daemon-reload && systemctl --user enable --now {status.EntryName}");
        }
        return 0;
    }

    private static bool ParseForceFlag(string[] args, string command)
    {
        var force = false;
        foreach (var arg in args)
        {
            if (arg is "--force" or "-f") force = true;
            else throw new ArgumentException($"未知 {command} 参数：{arg}");
        }
        return force;
    }
}
