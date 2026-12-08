using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;

namespace Fufucode.Cli;

internal static class CliBrowserRelayCommands
{
    public const string Usage = """
        Fufucode browser relay commands

        Usage:
          fufucode browser-relay install [--id <extensionId>]... [--source <dir>] [--no-copy] [--no-register] [--json]
          fufucode browser-relay sync [--id <extensionId>]... [--source <dir>] [--no-copy] [--no-register] [--json]
          fufucode browser-relay status [--json]
          fufucode browser-relay pair [--json]
          fufucode browser-relay devices list [--json]
          fufucode browser-relay devices revoke <deviceId> [--json]
          fufucode browser-relay serve [--bind <ip>] [--port <n>] [--pin <4digits>] [--allowed-origin <origin>]... [--no-pair] [--auto-approve] [--json]
          fufucode browser-relay native-host [--data-root <dir>]
        """;

    public static async Task<int> RunAsync(
        CliOptions options,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var args = options.Arguments;
        var layout = new AppDataLayout(options.AppDataRoot);
        if (args.Count == 0 || args[0] is "help" or "--help" or "-h")
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "native-host":
            {
                await using var host = new BrowserRelayNativeHost(layout, autoStartHost: true);
                await host.RunAsync(cancellationToken);
                return 0;
            }
            case "install" or "sync":
                return await RunInstallOrSyncAsync(layout, args.Skip(1).ToArray(), options.Json, output);
            case "status":
                return await RunStatusAsync(layout, options.Json, output, cancellationToken);
            case "pair":
                return await RunPairAsync(layout, options.Json, output, cancellationToken);
            case "devices":
                return await RunDevicesAsync(layout, args.Skip(1).ToArray(), options.Json, output, cancellationToken);
            case "serve":
                return await RunServeAsync(layout, options, args.Skip(1).ToArray(), output, cancellationToken);
            default:
                throw new ArgumentException($"未知的 browser-relay 子命令：{args[0]}\n\n{Usage}");
        }
    }

    private static async Task<int> RunInstallOrSyncAsync(
        AppDataLayout layout,
        string[] args,
        bool json,
        TextWriter output)
    {
        string? source = null;
        var ids = new List<string>();
        var copy = true;
        var register = true;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--id" or "--extension-id" or "--origin" when i + 1 < args.Length:
                    ids.Add(args[++i]);
                    break;
                case "--source" when i + 1 < args.Length:
                    source = args[++i];
                    break;
                case "--no-copy":
                    copy = false;
                    break;
                case "--no-register":
                    register = false;
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        var result = BrowserRelayInstaller.InstallOrSync(layout, new BrowserRelayInstallOptions(
            ExtensionSourcePath: source,
            AdditionalExtensionIds: ids,
            CopyExtension: copy,
            RegisterSystemBrowsers: register));

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            await output.WriteLineAsync($"Fufucode Browser Relay 已完成安装与同步：");
            await output.WriteLineAsync($"  数据根目录：{result.DataRoot}");
            await output.WriteLineAsync($"  扩展目录：  {result.ExtensionDirectory}");
            await output.WriteLineAsync($"  宿主清单：  {result.NativeHostManifestPath}");
            await output.WriteLineAsync($"  启动脚本：  {result.NativeHostScriptPath}");
            await output.WriteLineAsync($"  允许来源：  {string.Join(", ", result.AllowedOrigins)}");
            await output.WriteLineAsync($"  已登记浏览器：{(result.RegisteredBrowsers.Count == 0 ? "(未修改系统注册表)" : string.Join(", ", result.RegisteredBrowsers))}");
            foreach (var w in result.Warnings)
                await output.WriteLineAsync($"  [警告] {w}");
            await output.WriteLineAsync();
            await output.WriteLineAsync("在 Chrome/Edge 打开 chrome://extensions，开启“开发者模式”并“加载已解压的扩展程序”选择上面的扩展目录即可。");
        }
        return 0;
    }

    private static async Task<int> RunStatusAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        HostBrowserRelayStatus? hostRelay = null;
        try
        {
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli") { StartHost = false });
            hostRelay = await client.BrowserRelayStatusAsync(ct);
        }
        catch { }

        var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
        var devices = new BrowserRelayDeviceStore(layout).ListDevices();
        var installsExists = File.Exists(BrowserRelayInstaller.InstallsJsonPath(layout));
        var manifestPath = BrowserRelayInstaller.NativeHostManifestPath(layout);

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                dataRoot = layout.Root,
                nativeHostInstalled = File.Exists(manifestPath) && installsExists,
                nativeHostManifestPath = manifestPath,
                extensionId = BrowserRelayInstaller.DefaultExtensionId,
                hostRelay,
                endpoints = endpoints.Select(e => new
                {
                    e.Pid,
                    e.HostId,
                    e.HostType,
                    e.ProjectPath,
                    e.ProjectName,
                    e.SessionId,
                    e.SessionTitle,
                    e.Port,
                    e.Capabilities,
                    e.StartedAtUtc
                }),
                devices
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            await output.WriteLineAsync($"Browser Relay 状态 ({layout.Root}):");
            await output.WriteLineAsync($"  Native Host 清单：{(File.Exists(manifestPath) ? manifestPath : "(未安装，运行 fufucode browser-relay install)")}");
            await output.WriteLineAsync($"  默认扩展 ID：     {BrowserRelayInstaller.DefaultExtensionId}");
            if (hostRelay is not null)
            {
                var summary = hostRelay.Running
                    ? $"运行中 {hostRelay.BindAddress}:{hostRelay.Port} · 浏览器 {hostRelay.Browsers.Count} 个 · 聚焦会话 {hostRelay.FocusedSessionId ?? "-"}"
                    : $"未启动{(string.IsNullOrWhiteSpace(hostRelay.LastError) ? "" : "（" + hostRelay.LastError + "）")}";
                await output.WriteLineAsync($"  FumoHost 网关：   {summary}");
                foreach (var b in hostRelay.Browsers)
                    await output.WriteLineAsync($"    - {b.BrowserId} ({b.BrowserName ?? "?"}) WS={b.WebSocketConnected} Tabs={b.TabCount} 占用={b.ClaimedByAgent ?? "-"}");
            }
            await output.WriteLineAsync($"  活跃宿主进程：    {endpoints.Count}");
            foreach (var ep in endpoints)
                await output.WriteLineAsync($"    - [{ep.HostType}] PID={ep.Pid} Port={ep.Port} 项目={ep.ProjectName} 会话={ep.SessionTitle ?? ep.SessionId ?? "-"}");
            await output.WriteLineAsync($"  已配对设备数：    {devices.Count}");
            foreach (var dev in devices)
                await output.WriteLineAsync($"    - {dev.DeviceId} ({dev.Label}) 最近活跃={dev.LastSeenUtc:u}");
        }
        return 0;
    }

    private static async Task<int> RunPairAsync(AppDataLayout layout, bool json, TextWriter output, CancellationToken ct)
    {
        try
        {
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli") { StartHost = HostLauncher.FindExecutable() is not null });
            var pair = await client.BrowserRelayPairAsync(ct);
            if (json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new { code = pair.Code, expiresUtc = pair.ExpiresUtc, port = pair.Port }));
            }
            else
            {
                await output.WriteLineAsync($"6 位一次性配对码：{pair.Code} （有效期至 {pair.ExpiresUtc.ToLocalTime():HH:mm:ss}）");
                await output.WriteLineAsync($"目标宿主：[host] http://127.0.0.1:{pair.Port}");
            }
            return 0;
        }
        catch (HostUnavailableException) { }
        catch (HostRequestException) { }

        var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
        var target = endpoints.FirstOrDefault(e => e.Port > 0 && !string.IsNullOrWhiteSpace(e.Token));
        if (target is null)
            throw new InvalidOperationException("当前没有运行中的 FumoHost 浏览器网关。");

        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{target.Port}/api/pair/code");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"申请配对码失败 ({(int)resp.StatusCode})：{body}");

        if (json)
        {
            await output.WriteLineAsync(body);
        }
        else
        {
            using var doc = JsonDocument.Parse(body);
            var code = doc.RootElement.GetProperty("code").GetString();
            var exp = doc.RootElement.GetProperty("expiresUtc").GetDateTimeOffset();
            await output.WriteLineAsync($"6 位一次性配对码：{code} （有效期至 {exp.ToLocalTime():HH:mm:ss}）");
            await output.WriteLineAsync($"目标宿主：[{target.HostType}] http://127.0.0.1:{target.Port}");
        }
        return 0;
    }

    private static async Task<int> RunDevicesAsync(AppDataLayout layout, string[] args, bool json, TextWriter output, CancellationToken ct)
    {
        var remote = new RemoteHostClient(new RemoteSessionOptions(layout, "cli") { StartHost = false });
        if (args.Length == 0 || args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<BrowserRelayDeviceRecord> list;
            try { list = await remote.BrowserRelayDevicesAsync(ct); }
            catch { list = new BrowserRelayDeviceStore(layout).ListDevices(); }
            if (json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new { devices = list }, new JsonSerializerOptions { WriteIndented = true }));
            }
            else
            {
                if (list.Count == 0)
                    await output.WriteLineAsync("暂无已配对远程设备。");
                foreach (var d in list)
                    await output.WriteLineAsync($"{d.DeviceId,-14} {d.Label,-24} Created={d.CreatedUtc:u} LastSeen={d.LastSeenUtc:u}");
            }
            return 0;
        }
        if (args.Length >= 2 && args[0].Equals("revoke", StringComparison.OrdinalIgnoreCase))
        {
            bool removed;
            try { removed = (await remote.BrowserRelayRevokeDeviceAsync(args[1], ct)).Ok; }
            catch { removed = new BrowserRelayDeviceStore(layout).RevokeDevice(args[1]); }
            if (json)
                await output.WriteLineAsync(JsonSerializer.Serialize(new { ok = removed, deviceId = args[1] }));
            else
                await output.WriteLineAsync(removed ? $"已吊销设备：{args[1]}" : $"未找到设备：{args[1]}");
            return removed ? 0 : 1;
        }
        throw new ArgumentException("用法：fufucode browser-relay devices list | revoke <deviceId>");
    }

    private static async Task<int> RunServeAsync(
        AppDataLayout layout,
        CliOptions options,
        string[] args,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var bindIp = IPAddress.Loopback;
        var port = 54321;
        string? legacyPin = null;
        var autoPair = true;
        var standalone = false;
        var customEndpoint = false;
        var origins = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--bind" when i + 1 < args.Length:
                    bindIp = IPAddress.Parse(args[++i]);
                    customEndpoint = true;
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[++i], out var p):
                    port = p;
                    customEndpoint = true;
                    break;
                case "--pin" when i + 1 < args.Length:
                    legacyPin = args[++i];
                    standalone = true;
                    break;
                case "--allowed-origin" when i + 1 < args.Length:
                    origins.Add(args[++i]);
                    standalone = true;
                    break;
                case "--no-pair":
                    autoPair = false;
                    break;
                case "--standalone":
                    standalone = true;
                    break;
                default:
                    throw new ArgumentException($"未知 serve 参数：{args[i]}");
            }
        }

        // H7：默认复用/按需拉起 FumoHost 托管的唯一浏览器网关，避免重复占端口。
        if (!standalone && !customEndpoint && HostLauncher.FindExecutable() is not null)
        {
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli") { StartHost = true });
            var status = await client.BrowserRelayStatusAsync(cancellationToken);
            if (status.Running)
            {
                HostBrowserRelayPairResult? pair = autoPair
                    ? await client.BrowserRelayPairAsync(cancellationToken)
                    : null;
                if (options.Json)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        running = true,
                        managedByHost = true,
                        bind = status.BindAddress,
                        port = status.Port,
                        url = $"http://{status.BindAddress}:{status.Port}",
                        browsers = status.Browsers.Count,
                        pairingCode = pair?.Code,
                        pairingExpiresUtc = pair?.ExpiresUtc
                    }));
                }
                else
                {
                    await output.WriteLineAsync($"FumoHost 浏览器网关已运行：http://{status.BindAddress}:{status.Port}（已连 {status.Browsers.Count} 个浏览器）");
                    if (pair is not null)
                        await output.WriteLineAsync($"6 位一次性配对码：{pair.Code} （有效期至 {pair.ExpiresUtc.ToLocalTime():HH:mm:ss}）");
                }
                return 0;
            }
        }

        var devices = new BrowserRelayDeviceStore(layout);
        var hostToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        devices.ConfigureLegacyCredentials(legacyPin, hostToken);

        var manager = new PersistentSessionManager(options.PiNodePath ?? string.Empty, options.PiCliPath ?? string.Empty, layout)
        {
            ClientName = "browser-relay-serve"
        };
        await using var sessions = new BrowserRelaySessionService(
            layout,
            manager,
            activeProjectPathAccessor: () => options.ProjectPath);
        await using var server = new BrowserRelayServer(layout, devices, sessions)
        {
            IsExternalBrowserEnabled = () => true,
            AllowEvaluate = () => true,
            ScreenshotPolicy = () => "allow",
            SitePermissionEvaluator = _ => "allow",
            ApprovalHandler = (req, ct) => Task.FromResult(options.AutoApprove),
            CollectHandler = req =>
            {
                var (text, imgs) = BrowserRelayCaptureStore.SaveAndFormat(layout, req);
                return Task.FromResult(imgs.Count > 0
                    ? $"已接收网页上下文与 {imgs.Count} 张截图：{imgs[0]}"
                    : $"已接收网页上下文（{text.Length} 字符）。");
            }
        };

        var extensions = await CliExtensionHost.BindAsync(manager, options.ProjectPath, cancellationToken);
        await using var browserBridge = await extensions.ProvideAsync<ExternalBrowserBridge>(server, cancellationToken);

        foreach (var o in origins)
            server.AddAllowedOrigin(o);

        if (!await server.StartAsync(port, bindIp, fallbackRandomPort: port == 54321))
            throw new InvalidOperationException($"无法绑定监听 {bindIp}:{port}。");

        var epPath = BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
            Environment.ProcessId,
            $"cli-{Environment.ProcessId}-{server.Port}",
            "cli",
            options.ProjectPath,
            Path.GetFileName(options.ProjectPath),
            options.SessionId,
            null,
            server.Port,
            hostToken,
            ["remote", "reverse-browser", "collect", "git-diff"],
            DateTimeOffset.UtcNow));

        try
        {
            string? pairCode = null;
            DateTimeOffset? expires = null;
            if (autoPair)
                (pairCode, expires) = devices.GeneratePairingCode();

            var hostDisplay = IPAddress.IsLoopback(bindIp) ? "127.0.0.1" : bindIp.ToString();
            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    running = true,
                    bind = hostDisplay,
                    port = server.Port,
                    url = $"http://{hostDisplay}:{server.Port}",
                    pairingCode = pairCode,
                    pairingExpiresUtc = expires
                }));
                await output.FlushAsync();
            }
            else
            {
                await output.WriteLineAsync($"Fufucode Browser Relay 服务已启动：http://{hostDisplay}:{server.Port}");
                if (pairCode is not null)
                    await output.WriteLineAsync($"6 位一次性配对码：{pairCode} （有效期 5 分钟，可在扩展中随时配对）");
                await output.WriteLineAsync("按 Ctrl+C 停止服务。");
            }

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) { }
            return 0;
        }
        finally
        {
            BrowserRelayEndpointRegistry.Unregister(epPath);
        }
    }
}
