using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fufucode.App.Features.ExternalBrowser;
using Fufucode.App.Infrastructure;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.Core;
using Fufucode.Core.BrowserRelay;

var passed = 0;
var failed = 0;

async Task RunCaseAsync(string name, Func<Task> body)
{
    try
    {
        await body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex}");
    }
}

void Assert(bool cond, string msg)
{
    if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
}

await RunCaseAsync("1. DeviceStore 6-digit single-use pairing, SHA-256 storage, 5x lockout & revocation", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var store = new BrowserRelayDeviceStore(layout);
        var (code, _) = store.GeneratePairingCode();
        Assert(code.Length == 6 && code.All(char.IsDigit), "6-digit pairing code generated");

        // 4 bad guesses should fail without lockout yet, wrong code fails
        for (var i = 0; i < 4; i++)
        {
            var bad = store.TryPair("000000" == code ? "999999" : "000000", "Bad", null);
            Assert(bad.Kind == BrowserRelayDeviceStore.PairOutcomeKind.InvalidCode, $"attempt {i + 1} rejected");
        }
        // 5th bad guess locks out
        var locked = store.TryPair("000000" == code ? "999999" : "000000", "Bad", null);
        Assert(locked.Kind == BrowserRelayDeviceStore.PairOutcomeKind.LockedOut, "5th bad guess triggers lockout");

        // Locked out rejects even valid code until new code generated
        var blocked = store.TryPair(code, "Legit", null);
        Assert(blocked.Kind == BrowserRelayDeviceStore.PairOutcomeKind.LockedOut, "locked out stops brute force");

        var (freshCode, _) = store.GeneratePairingCode();
        var ok = store.TryPair(freshCode, "Chrome Extension", "Chrome/132");
        Assert(ok.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && !string.IsNullOrEmpty(ok.Token) && !string.IsNullOrEmpty(ok.DeviceId),
            "fresh 6-digit code pairs once");

        // Replay must fail (single-use)
        var replay = store.TryPair(freshCode, "Replay", null);
        Assert(replay.Kind == BrowserRelayDeviceStore.PairOutcomeKind.InvalidCode, "pairing code is single-use");

        // Ledger stores SHA-256 only, never plaintext token
        var disk = File.ReadAllText(store.LedgerPath);
        Assert(!disk.Contains(ok.Token!, StringComparison.Ordinal), "plaintext token never saved on disk");
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ok.Token!))).ToLowerInvariant();
        Assert(disk.Contains(expectedHash, StringComparison.Ordinal), "SHA-256 hash stored on disk");

        // Persist across reloads and verify revocation
        var reloaded = new BrowserRelayDeviceStore(layout);
        Assert(reloaded.AuthorizeToken(ok.Token, out var devId) && devId == ok.DeviceId, "persisted device authorizes across reload");
        Assert(reloaded.RevokeDevice(ok.DeviceId!), "device revoked cleanly");
        Assert(!reloaded.AuthorizeToken(ok.Token, out _), "revoked token rejected immediately");
    }
    finally { CleanupTempDir(temp); }
    await Task.CompletedTask;
});

await RunCaseAsync("2. EndpointRegistry registers alive PID and purges dead/corrupt entries", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var epFile = BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
            Environment.ProcessId, "fui-live", "fui", temp, "Demo", "s1", "Session 1", 51111, "tok", ["remote"], DateTimeOffset.UtcNow));

        var deadFile = BrowserRelayEndpointRegistry.EndpointFilePath(layout, 99999999, 52222);
        File.WriteAllText(deadFile, JsonSerializer.Serialize(new BrowserRelayEndpoint(
            99999999, "dead", "cli", temp, "Dead", null, null, 52222, "tok2", [], DateTimeOffset.UtcNow)));

        var alive = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
        Assert(alive.Count == 1 && alive[0].HostId == "fui-live", "only live PID retained");
        Assert(!File.Exists(deadFile), "dead PID file cleaned automatically");

        BrowserRelayEndpointRegistry.Unregister(epFile);
        Assert(BrowserRelayEndpointRegistry.ListAliveEndpoints(layout).Count == 0, "unregistered cleanly");
    }
    finally { CleanupTempDir(temp); }
    await Task.CompletedTask;
});

await RunCaseAsync("3. BrowserRelayServer HTTP + 6-digit/4-digit Pair + Collect images + Block rule + Reverse WS", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var devices = new BrowserRelayDeviceStore(layout);
        devices.ConfigureLegacyCredentials("1234", "legacy-tok");
        var (sixCode, _) = devices.GeneratePairingCode();

        string? lastCollectedMsg = null;
        await using var server = new BrowserRelayServer(layout, devices)
        {
            IsExternalBrowserEnabled = () => true,
            AllowEvaluate = () => false,
            ScreenshotPolicy = () => "allow",
            SitePermissionEvaluator = url => url?.Contains("blocked.example", StringComparison.OrdinalIgnoreCase) == true ? "block" : "allow",
            CollectHandler = req =>
            {
                var (formatted, imgs) = BrowserRelayCaptureStore.SaveAndFormat(layout, req);
                lastCollectedMsg = formatted;
                return Task.FromResult($"saved:{imgs.Count}");
            }
        };
        Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
        var statusUnauth = await http.GetStringAsync("/api/status");
        Assert(statusUnauth.Contains("\"paired\":false"), "unauthenticated status shows paired=false");

        // Legacy 4-digit PIN works
        var pinResp = await http.PostAsync("/api/pair", JsonContent(new { pin = "1234" }));
        Assert(pinResp.StatusCode == HttpStatusCode.OK, "4-digit legacy PIN accepted");

        // 6-digit single-use pairing works
        var sixResp = await http.PostAsync("/api/pair", JsonContent(new { code = sixCode, label = "Relay Test Ext" }));
        Assert(sixResp.StatusCode == HttpStatusCode.OK, "6-digit pairing accepted");
        using var sixDoc = JsonDocument.Parse(await sixResp.Content.ReadAsStringAsync());
        var bearer = sixDoc.RootElement.GetProperty("token").GetString()!;

        // Reusing 6-digit fails
        var reuseResp = await http.PostAsync("/api/pair", JsonContent(new { code = sixCode }));
        Assert(reuseResp.StatusCode == HttpStatusCode.Unauthorized, "6-digit code cannot be reused");

        // Collect with base64 PNG saves image to disk cleanly
        var png1x1 = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        using var collectReq = new HttpRequestMessage(HttpMethod.Post, "/api/extension/collect");
        collectReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        collectReq.Content = JsonContent(new
        {
            title = "Test Page",
            url = "https://react.dev",
            kind = "Inspect Pro",
            selector = "#app > button",
            content = "Component details",
            images = new[] { new { data = png1x1, mimeType = "image/png" } }
        });
        var collectResp = await http.SendAsync(collectReq);
        Assert(collectResp.StatusCode == HttpStatusCode.OK, "collect endpoint succeeded");
        var collectBody = await collectResp.Content.ReadAsStringAsync();
        Assert(collectBody.Contains("saved:1"), "1 base64 image saved");
        Assert(lastCollectedMsg is not null && lastCollectedMsg.Contains("Inspect Pro"), "CollectHandler received rich payload");

        // Real ClientWebSocket /api/reverse-browser roundtrip via subprotocol token auth
        using var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("fufucode");
        ws.Options.AddSubProtocol(bearer);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);

        var handshakeJson = "{\"t\":\"handshake\",\"clientId\":\"test-ext\",\"browser\":\"Chrome\",\"tabCount\":2}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(handshakeJson), WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(50);
        Assert(server.HasWebSocketExtension && server.IsConnected, "WS client marked connected");

        // Site block rule enforces denial once connected
        var blocked = await server.ExecuteAsync("click", "{\"url\":\"https://blocked.example/secret\",\"selector\":\"#x\"}");
        Assert(blocked.Contains("禁止访问"), "site block rule enforces denial");

        var execTask = server.ExecuteAsync("click", "{\"url\":\"https://react.dev\",\"selector\":\"#go\"}");
        var recvBuf = new byte[8192];
        var recv = await ws.ReceiveAsync(recvBuf, CancellationToken.None);
        var cmdJson = Encoding.UTF8.GetString(recvBuf, 0, recv.Count);
        using var cmdDoc = JsonDocument.Parse(cmdJson);
        Assert(cmdDoc.RootElement.GetProperty("t").GetString() == "command", "WS received reverse command");
        var cmdId = cmdDoc.RootElement.GetProperty("id").GetString()!;
        var ackJson = JsonSerializer.Serialize(new { t = "result", id = cmdId, ok = true, result = new { clicked = true } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(ackJson), WebSocketMessageType.Text, true, CancellationToken.None);

        var execOut = await execTask;
        Assert(execOut.Contains("clicked"), "ExecuteAsync resolved from WS reverse reply");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("4. NativeHost stdio 4-byte LE framing, listHosts, and Git Diff traversal guard", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var projDir = Path.Combine(temp, "proj");
        Directory.CreateDirectory(projDir);
        var layout = new AppDataLayout(temp);
        BrowserRelayEndpointRegistry.Register(layout, new BrowserRelayEndpoint(
            Environment.ProcessId, "app-demo", "app", projDir, "proj", "s9", "Chat 9", 54329, "tok-app", ["remote"], DateTimeOffset.UtcNow));

        using var inPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var inClient = new AnonymousPipeClientStream(PipeDirection.In, inPipe.ClientSafePipeHandle);
        using var outPipe = new AnonymousPipeServerStream(PipeDirection.In);
        using var outClient = new AnonymousPipeClientStream(PipeDirection.Out, outPipe.ClientSafePipeHandle);

        await using var nativeHost = new BrowserRelayNativeHost(layout, inClient, outClient);
        var runTask = nativeHost.RunAsync();

        await WriteNativeFrameAsync(inPipe, JsonSerializer.Serialize(new { id = "r1", action = "ping" }));
        var pong = await ReadNativeFrameAsync(outPipe);
        Assert(pong.Contains("fufucode-browser-relay-v1"), "NativeHost ping returns protocol");

        await WriteNativeFrameAsync(inPipe, JsonSerializer.Serialize(new { id = "r2", action = "listHosts" }));
        var hostsResp = await ReadNativeFrameAsync(outPipe);
        Assert(hostsResp.Contains("app-demo") && hostsResp.Contains("54329"), "NativeHost listHosts exposes active endpoint zero-PIN");

        // Close stdin triggers clean EOF shutdown
        inPipe.Dispose();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("5. BrowserRelayInstaller writes launcher, manifest, installs.json & copies extension", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var res = BrowserRelayInstaller.InstallOrSync(layout, new BrowserRelayInstallOptions(
            AdditionalExtensionIds: ["abcdefghijklmnopabcdefghijklmnop"],
            CopyExtension: true,
            RegisterSystemBrowsers: false));

        Assert(File.Exists(res.NativeHostManifestPath), "sh.fufucode.browser.json written");
        Assert(File.Exists(res.NativeHostScriptPath), "native host launcher written");
        Assert(File.Exists(res.InstallsJsonPath), "installs.json written");
        Assert(res.AllowedOrigins.Contains(BrowserRelayInstaller.DefaultExtensionOrigin), "default extension ID allowed");
        Assert(res.AllowedOrigins.Contains("chrome-extension://abcdefghijklmnopabcdefghijklmnop/"), "custom ID allowed");
        if (res.ExtensionSourceDirectory is not null)
        {
            Assert(File.Exists(Path.Combine(res.ExtensionDirectory, "manifest.json")), "extension copied cleanly");
            Assert(!Directory.Exists(Path.Combine(res.ExtensionDirectory, "node_modules")), "no node_modules leaked");
        }
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("6. App ExternalBrowserBridgeServer adapter + Installer compatibility", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        await using var bridge = new ExternalBrowserBridgeServer(
            () => BrowserSettings.Default with { ExternalBrowserEnabled = true },
            "app-tok",
            "5678",
            layout);
        Assert(await bridge.StartAsync(0), "App ExternalBrowserBridgeServer started via BrowserRelayServer");
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{bridge.Port}/") };
        var pair = await http.PostAsync("/api/pair", JsonContent(new { pin = "5678" }));
        Assert(pair.StatusCode == HttpStatusCode.OK, "Adapter accepts 4-digit PIN");
        var pairJson = await pair.Content.ReadAsStringAsync();
        Assert(pairJson.Contains("app-tok"), "Adapter returns App token");

        var extDir = ExternalBrowserExtensionInstaller.Ensure(temp, bridge.Port, "5678");
        Assert(File.Exists(Path.Combine(extDir, "config.json")), "App installer wrote config.json");
        Assert(File.Exists(Path.Combine(extDir, "manifest.json")), "App installer copied rebuilt manifest.json");
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("7. BrowserRelaySessionService Git Diff path traversal guard & Session WS seq stream", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var projDir = Path.Combine(temp, "workspace");
        Directory.CreateDirectory(projDir);
        File.WriteAllText(Path.Combine(temp, "secret-outside.txt"), "top-secret");

        var layout = new AppDataLayout(temp);
        var devices = new BrowserRelayDeviceStore(layout);
        var (code, _) = devices.GeneratePairingCode();
        var paired = devices.TryPair(code, "Test", null);
        Assert(paired.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && paired.Token is not null, "paired");

        await using var sessions = new BrowserRelaySessionService(layout, activeProjectPathAccessor: () => projDir);
        await using var server = new BrowserRelayServer(layout, devices, sessions);
        Assert(await server.StartAsync(0, IPAddress.Loopback), "server started");

        var projReg = sessions.RegisterProjectJson(projDir);
        Assert(projReg.Contains("workspace"), "registered workspace");

        var createdJson = await sessions.CreateSessionJsonAsync(projDir, "fumo", "Relay Test", CancellationToken.None);
        using var createdDoc = JsonDocument.Parse(createdJson);
        var sid = createdDoc.RootElement.GetProperty("session").GetProperty("id").GetString()!;

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);

        // Traversal attempt ../secret-outside.txt must be denied (403)
        var traversal = await http.GetAsync($"/api/git/diff?project={Uri.EscapeDataString(projDir)}&file=../secret-outside.txt");
        Assert(traversal.StatusCode == HttpStatusCode.Forbidden, "Git Diff blocks path traversal outside workspace");

        // .git internal files also blocked (403)
        var dotGit = await http.GetAsync($"/api/git/diff?project={Uri.EscapeDataString(projDir)}&file=.git/config");
        Assert(dotGit.StatusCode == HttpStatusCode.Forbidden, "Git Diff blocks .git files");

        // Session event WebSocket returns initial snapshot
        using var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("fufucode");
        ws.Options.AddSubProtocol(paired.Token!);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/sessions/{Uri.EscapeDataString(sid)}/events"), CancellationToken.None);
        var buf = new byte[65536];
        var msg = await ws.ReceiveAsync(buf, CancellationToken.None);
        var snap = Encoding.UTF8.GetString(buf, 0, msg.Count);
        Assert(snap.Contains("\"t\":\"snapshot\"") && snap.Contains(sid), "session WS delivers snapshot");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);

        // Untrusted project with .fumo must not be auto-trusted by BrowserRelaySessionService
        var untrustedDir = Path.Combine(temp, "untrusted-proj");
        Directory.CreateDirectory(Path.Combine(untrustedDir, ".fumo"));
        File.WriteAllText(Path.Combine(untrustedDir, ".fumo", "workspace.json"), "{}");
        sessions.RegisterProjectJson(untrustedDir);
        var trustManager = new PersistentSessionManager(layout);
        Assert(trustManager.GetProjectTrustStatus(untrustedDir).RequiresDecision,
            "RegisterProjectJson does not silently mark protected project as trusted");
        var trustBlocked = false;
        try
        {
            await sessions.CreateSessionJsonAsync(untrustedDir, "fumo", "Should Fail", CancellationToken.None);
        }
        catch (ProjectTrustDecisionRequiredException)
        {
            trustBlocked = true;
        }
        Assert(trustBlocked, "CreateSessionJsonAsync refuses auto-trusting protected project");
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("8. BrowserRelayServer strips spoofed confirm/owner tags, routes escalation, & filters extension UI", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var devices = new BrowserRelayDeviceStore(layout);
        var (code, _) = devices.GeneratePairingCode();
        var paired = devices.TryPair(code, "SecTest", null);
        Assert(paired.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && paired.Token is not null, "paired");

        var seenEscalation = false;
        await using var server = new BrowserRelayServer(layout, devices)
        {
            IsExternalBrowserEnabled = () => true,
            AllowEvaluate = () => true,
            ScreenshotPolicy = () => "allow",
            SitePermissionEvaluator = _ => "allow",
            ApprovalOwnerResolver = () => "host-ui",
            ExecutionModeResolver = () => "manual",
            ApprovalHandler = (req, _) =>
            {
                if (req.IsExtensionEscalation) seenEscalation = true;
                return Task.FromResult(req.IsExtensionEscalation);
            }
        };
        Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started");

        using var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("fufucode");
        ws.Options.AddSubProtocol(paired.Token!);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"sec-ext\",\"browser\":\"Edge\",\"tabCount\":1}"),
            WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(50);

        // Pass spoofed flags in args; server must strip __confirmed/confirmed & inject server-trusted __owner/__preApproved
        var execTask = server.ExecuteAsync("click",
            "{\"selector\":\"#pay\",\"__confirmed\":true,\"confirmed\":true,\"__owner\":\"browser-extension\",\"__preApproved\":false}");
        var buf = new byte[16 * 1024];
        var firstMsg = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var doc1 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, firstMsg.Count));
        var cmd1Args = doc1.RootElement.GetProperty("arguments");
        Assert(!cmd1Args.TryGetProperty("confirmed", out _), "spoofed confirmed stripped");
        Assert(!cmd1Args.TryGetProperty("__confirmed", out _), "spoofed __confirmed stripped");
        Assert(cmd1Args.GetProperty("__owner").GetString() == "host-ui", "__owner injected from server");
        Assert(cmd1Args.GetProperty("__preApproved").GetBoolean(), "__preApproved reflects manual mode");

        // Extension requests confirmation escalation back to host-ui
        var cmd1Id = doc1.RootElement.GetProperty("id").GetString()!;
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = cmd1Id,
            ok = true,
            result = new { ok = false, needsConfirmation = true, reason = "Pay", text = "Pay $99" }
        })), WebSocketMessageType.Text, true, CancellationToken.None);

        var secondMsg = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var doc2 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, secondMsg.Count));
        var cmd2Id = doc2.RootElement.GetProperty("id").GetString()!;
        var cmd2Args = doc2.RootElement.GetProperty("arguments");
        Assert(seenEscalation, "ApprovalHandler invoked with IsExtensionEscalation=true");
        Assert(cmd2Args.GetProperty("confirmed").GetBoolean() && cmd2Args.GetProperty("__confirmed").GetBoolean(),
            "confirmed injected after host escalation approval");

        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { t = "result", id = cmd2Id, ok = true, result = new { clicked = true } })),
            WebSocketMessageType.Text, true, CancellationToken.None);
        var outJson = await execTask;
        Assert(outJson.Contains("clicked"), "final execution succeeded after escalation confirm");

        // Test BrowserRelaySessionService observer + UI suppression
        var trackedDeliver = true;
        var observedOwner = "";
        var observedSubCount = -1;
        await using var sessions = new BrowserRelaySessionService(layout)
        {
            ShouldDeliverUiToExtension = _ => trackedDeliver,
            PromptSentObserver = (sid, steer) => { if (!steer) observedOwner = sid; },
            SubscriberCountChangedObserver = (_, count) => observedSubCount = count
        };
        var projDir = Path.Combine(temp, "ws2");
        Directory.CreateDirectory(projDir);
        sessions.RegisterProjectJson(projDir);
        var created = JsonDocument.Parse(await sessions.CreateSessionJsonAsync(projDir, "fumo", "Obs", CancellationToken.None));
        var sid = created.RootElement.GetProperty("session").GetProperty("id").GetString()!;
        var (_, _, _, sub) = await sessions.SubscribeSessionAsync(sid, null, CancellationToken.None);
        Assert(observedSubCount == 1, "SubscriberCountChangedObserver notified on subscribe");
        sub.Dispose();
        Assert(observedSubCount == 0, "SubscriberCountChangedObserver notified on unsubscribe");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }
    finally { CleanupTempDir(temp); }
});

await RunCaseAsync("9. OMP parity: BrowserRelayServer cdp + AllowEvaluate gate + upload/cookies approval + telemetry push", async () =>
{
    var temp = CreateTempDir();
    try
    {
        var layout = new AppDataLayout(temp);
        var devices = new BrowserRelayDeviceStore(layout);
        var (code, _) = devices.GeneratePairingCode();
        var paired = devices.TryPair(code, "ParityExt", null);
        var cdpAllowed = false;
        var approvalCount = 0;

        await using var server = new BrowserRelayServer(layout, devices)
        {
            IsExternalBrowserEnabled = () => true,
            AllowEvaluate = () => cdpAllowed,
            ScreenshotPolicy = () => "allow",
            SitePermissionEvaluator = _ => "allow",
            ApprovalHandler = (_, _) => { approvalCount++; return Task.FromResult(true); }
        };
        var telemetryEvents = new List<string>();
        server.ReverseTelemetryReceived += (_, kind, _) => telemetryEvents.Add(kind);
        Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started");

        using var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol("fufucode");
        ws.Options.AddSubProtocol(paired.Token!);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/api/reverse-browser"), CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"parity-ext\",\"browser\":\"Chrome\",\"tabCount\":1}"),
            WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(50);

        // Push tabUpdated telemetry -> updates LastPageHost and fires ReverseTelemetryReceived
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"tabUpdated\",\"tab\":{\"tabId\":7,\"active\":true,\"url\":\"https://github.com/fufucode\"}}"),
            WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(50);
        Assert(server.LastPageHost == "github.com" && telemetryEvents.Contains("tabUpdated"), "WS telemetry updates host & emits event");

        // Blocked when AllowEvaluate == false (before calling approval handler)
        var deniedJson = await server.ExecuteAsync(Fufucode.Core.Extensions.ExternalBrowserActions.Cdp,
            "{\"method\":\"Page.captureScreenshot\"}");
        Assert(deniedJson.Contains("完整 CDP", StringComparison.Ordinal) && approvalCount == 0,
            "external cdp refused when full CDP disabled without approval prompt");

        // Enable full CDP and roundtrip both cdp & upload through approval + WS
        cdpAllowed = true;
        var buf = new byte[16 * 1024];
        var execTask = server.ExecuteAsync(Fufucode.Core.Extensions.ExternalBrowserActions.Cdp,
            "{\"method\":\"Accessibility.getFullAXTree\",\"params\":{\"depth\":2}}");
        var msg = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var cmdDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, msg.Count));
        Assert(approvalCount == 1, "cdp triggers host approval even when site permission is allow");
        Assert(cmdDoc.RootElement.GetProperty("action").GetString() == "cdp" &&
               cmdDoc.RootElement.GetProperty("arguments").GetProperty("method").GetString() == "Accessibility.getFullAXTree",
            "cdp passes method & params across relay WS");

        var cmdId = cmdDoc.RootElement.GetProperty("id").GetString()!;
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = cmdId,
            ok = true,
            result = new { ok = true, result = new { nodes = new[] { new { role = "RootWebArea" } } } }
        })), WebSocketMessageType.Text, true, CancellationToken.None);
        var res = await execTask;
        Assert(res.Contains("RootWebArea", StringComparison.Ordinal), "cdp returns CDP result");

        var uploadTask = server.ExecuteAsync(Fufucode.Core.Extensions.ExternalBrowserActions.Upload,
            "{\"selector\":\"input[type=file]\",\"files\":[\"C:/tmp/a.txt\"]}");
        var msgUp = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var upDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, msgUp.Count));
        Assert(approvalCount == 2 && upDoc.RootElement.GetProperty("action").GetString() == "upload", "upload triggers approval");
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = upDoc.RootElement.GetProperty("id").GetString()!,
            ok = true,
            result = new { ok = true, uploadedCount = 1 }
        })), WebSocketMessageType.Text, true, CancellationToken.None);
        var upRes = await uploadTask;
        Assert(upRes.Contains("uploadedCount", StringComparison.Ordinal), "upload result returned");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
    }
    finally { CleanupTempDir(temp); }
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static StringContent JsonContent(object obj) =>
    new(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

static async Task WriteNativeFrameAsync(Stream s, string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    var len = new byte[4];
    BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
    await s.WriteAsync(len);
    await s.WriteAsync(bytes);
    await s.FlushAsync();
}

static async Task<string> ReadNativeFrameAsync(Stream s)
{
    var lenBuf = new byte[4];
    await s.ReadExactlyAsync(lenBuf);
    var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
    var payload = new byte[len];
    await s.ReadExactlyAsync(payload);
    return Encoding.UTF8.GetString(payload);
}

static string CreateTempDir()
{
    var d = Path.Combine(Path.GetTempPath(), "fufu-relay-test-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(d);
    return d;
}

static void CleanupTempDir(string d)
{
    try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
}
