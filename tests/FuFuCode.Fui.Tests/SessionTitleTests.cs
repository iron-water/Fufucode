using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Daemon;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class SessionTitleTests
{
    internal static async Task RunAsync()
    {
        TitleFormattingAndSanitization();
        await ControllerAutoNamingAndTitleModelSettingAsync();
        await FumoSessionAutoTitleLoopbackAndPersistenceAsync();
    }

    private static void TitleFormattingAndSanitization()
    {
        Eq("修复滚轮跳转", FuiTerminalTitle.NormalizeSessionTitle("标题：《修复滚轮跳转》。\n多余说明"),
            "normalizes prefixes, quotes, punctuation, and multiline output");
        Eq("Fix scroll", FuiTerminalTitle.NormalizeSessionTitle("# \"Fix scroll\"!"),
            "strips markdown headings and ASCII quotes");
        Eq((string?)null, FuiTerminalTitle.NormalizeSessionTitle("   \n  "), "blank title returns null");

        var baseView = new TuiView(@"C:\Projects\FuFuCode", "sess-1", "m", "就绪", [], "", 0, 0, null,
            SessionTitle: "左侧栏实现");
        Eq("✦ 左侧栏实现 · FuFuCode", FuiTerminalTitle.FormatWindowTitle(baseView), "idle window title includes session title");
        foreach (var path in new[] { "/projects/FuFuCode/", @"\\server\share\FuFuCode\" })
            Eq("✦ 左侧栏实现 · FuFuCode", FuiTerminalTitle.FormatWindowTitle(baseView with { Project = path }), "window title uses only the project directory name");
        if (!OperatingSystem.IsWindows())
            Eq(@"✦ 左侧栏实现 · Fu\fu", FuiTerminalTitle.FormatWindowTitle(baseView with { Project = @"/projects/Fu\fu" }), "a backslash in a Unix name is preserved");
        Eq("◐ 左侧栏实现 · FuFuCode", FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true }), "busy window title shows spinner glyph");
        Eq("! 左侧栏实现 · FuFuCode", FuiTerminalTitle.FormatWindowTitle(baseView with { Approval = "allow?" }), "approval window title shows alert glyph");

        var injected = FuiTerminalTitle.Osc0Sequence("ok\x1b]0;pwn\x07\x1b[31m");
        Require(injected.StartsWith("\x1b]0;", StringComparison.Ordinal) && injected.EndsWith("\a", StringComparison.Ordinal),
            "OSC 0 frame wraps title");
        var payload = injected[4..^1];
        Require(!payload.Contains('\x1b') && !payload.Contains('\a'), "OSC 0 payload strips control escapes");
    }

    private static async Task ControllerAutoNamingAndTitleModelSettingAsync()
    {
        var root = NewTempDir("title-ctrl");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var session = new TitleTestSession();
            var ui = new TuiController(session, CancellationToken.None, dataRoot: root.FullName, settings: store);

            session.Emit(new TuiEvent.Message("u1", "user", "帮我把 FUI 的左侧栏实现一下"));
            session.Emit(new TuiEvent.Message("a1", "assistant", "好的，已经实现 Ctrl+L 左侧栏和 /panel。"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() =>
            {
                ui.Update();
                return session.SessionTitle == "实现左侧栏";
            });
            Eq((string?)null, session.LastPreferredModel, "default auto-naming passes null to use main conversation model");
            Eq("实现左侧栏", ui.View().SessionTitle, "view exposes persisted session title");

            var frame = new TerminalLayout().Arrange(ui.View(), 100, 20);
            Require(frame.Rows[0].Text.Contains("实现左侧栏", StringComparison.Ordinal),
                "header row renders generated session title");

            // Configure dedicated naming model via /settings title-model and verify persistence + invocation.
            Type(ui, "/settings title-model fast-namer-v1");
            ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
            ui.Update();
            Eq("fast-namer-v1", FuiSettingsStore.Load(root.FullName).Current.TitleModel,
                "/settings title-model persists custom naming model");

            var session2 = new TitleTestSession(id: "title-s2");
            var ui2 = new TuiController(session2, CancellationToken.None, dataRoot: root.FullName,
                settings: FuiSettingsStore.Load(root.FullName));
            session2.Emit(new TuiEvent.Message("u1", "user", "测试自定义命名模型"));
            session2.Emit(new TuiEvent.Message("a1", "assistant", "已测试"));
            session2.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() =>
            {
                ui2.Update();
                return session2.SessionTitle == "实现左侧栏";
            });
            Eq("fast-namer-v1", session2.LastPreferredModel, "custom TitleModel is passed to generator");

            // Reset back to default main model.
            Type(ui2, "/settings title-model default");
            ui2.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
            ui2.Update();
            Eq("", FuiSettingsStore.Load(root.FullName).Current.TitleModel, "/settings title-model default restores main model");

            // Streaming deltas arriving in the same Update batch as TurnFinished must flush before building title context.
            var streamSession = new TitleTestSession(id: "title-stream");
            var streamUi = new TuiController(streamSession, CancellationToken.None, dataRoot: root.FullName,
                settings: FuiSettingsStore.CreateEphemeral());
            streamSession.Emit(new TuiEvent.Message("u1", "user", "测试同批流式增量"));
            streamSession.Emit(new TuiEvent.Message("a1", "assistant", ""));
            streamSession.Emit(new TuiEvent.Message("a1", "assistant", "已流式返回正文", Append: true));
            streamSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() =>
            {
                streamUi.Update();
                return streamSession.SessionTitle == "实现左侧栏";
            });
            Eq(1, streamSession.GenerateCalls, "flushed streaming delta triggers default auto-title");

            // Disabled AutoTitle must not trigger generation.
            store.Update(s => s with { AutoTitle = false });
            var session3 = new TitleTestSession(id: "title-s3");
            var ui3 = new TuiController(session3, CancellationToken.None, dataRoot: root.FullName, settings: store);
            session3.Emit(new TuiEvent.Message("u1", "user", "不应自动命名"));
            session3.Emit(new TuiEvent.Message("a1", "assistant", "收到"));
            session3.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            ui3.Update();
            await Task.Delay(80);
            ui3.Update();
            Eq(0, session3.GenerateCalls, "AutoTitle=false skips automatic naming");
        }
        finally
        {
            ForceDeleteDirectory(root);
        }
    }

    private static async Task FumoSessionAutoTitleLoopbackAndPersistenceAsync()
    {
        var root = NewTempDir("title-fumo");
        var projectDir = Path.Combine(root.FullName, "proj");
        var dataDir = Path.Combine(root.FullName, "data");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(dataDir);

        var requestedModels = new List<string>();
        var port = FreeTcpPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                if (ctx.Request.Url?.AbsolutePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) == true)
                {
                    using var doc = JsonDocument.Parse(body);
                    var model = doc.RootElement.GetProperty("model").GetString() ?? "";
                    var isStream = doc.RootElement.TryGetProperty("stream", out var streamProp) && streamProp.ValueKind == JsonValueKind.True;
                    if (isStream)
                    {
                        var sse =
                            "data: {\"id\":\"chatcmpl-turn\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"已确认打包边界。\"}}]}\n\n" +
                            "data: {\"id\":\"chatcmpl-turn\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                            "data: [DONE]\n\n";
                        var sseBytes = Encoding.UTF8.GetBytes(sse);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "text/event-stream";
                        await ctx.Response.OutputStream.WriteAsync(sseBytes);
                    }
                    else
                    {
                        lock (requestedModels) requestedModels.Add(model);
                        var responseJson = JsonSerializer.Serialize(new
                        {
                            id = "chatcmpl-title",
                            @object = "chat.completion",
                            choices = new[]
                            {
                                new
                                {
                                    index = 0,
                                    finish_reason = "stop",
                                    message = new { role = "assistant", content = "标题：重构CLI发布布局。" }
                                }
                            }
                        });
                        var bytes = Encoding.UTF8.GetBytes(responseJson);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                    }
                }
                else
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes("""{"data":[{"id":"main-chat-model"},{"id":"custom-title-model"}]}""");
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                }
                ctx.Response.Close();
            }
        });

        var previousRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var credential = "FUFUCODE_TITLE_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(credential, "loopback-fixture");
        try
        {
            var layout = new AppDataLayout(dataDir);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
            var settingsStore = new AppSettingsStore(layout);
            settingsStore.Update(s => s with
            {
                Endpoint = new CompatibleEndpoint("loopback", $"http://127.0.0.1:{port}/v1", "main-chat-model", credential,
                    Api: ModelApi.OpenAiCompletions)
            });

            await using var host = await HostRuntime.StartAsync(new(layout) { ExtensionRoots = [] });
            await using var session = await FumoTuiSession.OpenAsync(projectDir, dataDir, null, false, CancellationToken.None, checkpointsMode: "off");
            // Regression guard (H2): brand-new unnamed FumoHost session must expose null SessionTitle, not "新会话".
            Eq((string?)null, session.SessionTitle, "brand-new unnamed FumoTuiSession exposes null SessionTitle");

            // End-to-end default hybrid ("first") mode over live FumoHost + RemoteSession + TuiController.
            var fuiSettings = FuiSettingsStore.Load(dataDir);
            var ui = new TuiController(session, CancellationToken.None, dataRoot: dataDir, settings: fuiSettings);
            await session.SendAsync("拆分 CLI 和 App 运行时", CancellationToken.None);
            await WaitUntilAsync(() =>
            {
                ui.Update();
                return session.SessionTitle == "重构CLI发布布局";
            }, timeoutMs: 8000);
            Eq("重构CLI发布布局", ui.View().SessionTitle, "TuiController view reflects auto-generated FumoHost title");

            // Verify persisted directly in desktop.db metadata store (including NameAutoAttempted).
            var metadata = new DesktopMetadataStore(layout);
            var stored = metadata.GetSession(session.Id);
            Eq("重构CLI发布布局", stored.Name, "renamed title persisted in desktop.db");
            Require(SessionPresentation.Load(metadata, session.Id).NameAutoAttempted,
                "NameAutoAttempted persisted after successful auto-title");

            // Subsequent rename must immediately update SessionTitle (no stale State.Title) and clear manual lock when unlockUserSet=true.
            await ((IFuiWorkbenchSession)session).ExecuteAsync("rename", "用户手工标题", CancellationToken.None);
            Eq("用户手工标题", session.SessionTitle, "manual rename immediately updates FumoTuiSession.SessionTitle");
            Require(SessionPresentation.Load(metadata, session.Id).NameUserSet,
                "manual rename sets NameUserSet lock in desktop.db");

            await session.RenameSessionByAiAsync("AI二次总结标题", unlockUserSet: true, CancellationToken.None);
            Eq("AI二次总结标题", session.SessionTitle, "second AI rename immediately updates FumoTuiSession.SessionTitle");
            Require(!SessionPresentation.Load(metadata, session.Id).NameUserSet,
                "explicit AI rename with unlockUserSet clears NameUserSet lock");

            // Verify explicit naming model hits endpoint with that exact model ID.
            var customTitle = await session.GenerateAutoTitleAsync("拆分 CLI", "完成", "custom-title-model", CancellationToken.None);
            Eq("重构CLI发布布局", customTitle, "custom naming model produces normalized title");
            lock (requestedModels)
            {
                Eq(2, requestedModels.Count, "two naming requests hit loopback endpoint");
                Eq("main-chat-model", requestedModels[0], "default naming request uses main conversation model");
                Eq("custom-title-model", requestedModels[1], "explicit naming request uses configured title model");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(credential, null);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, previousRoot);
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
            ForceDeleteDirectory(root);
        }
    }

    private static void ForceDeleteDirectory(DirectoryInfo dir)
    {
        if (!dir.Exists) return;
        foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try { file.Attributes = FileAttributes.Normal; } catch { }
        }
        try { dir.Delete(true); } catch { }
    }

    private static int FreeTcpPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Timed out waiting for session title.");
    }

    private static DirectoryInfo NewTempDir(string tag)
    {
        var root = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "fui-title-tests");
        var path = Path.Combine(root, $"{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return new DirectoryInfo(path);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class TitleTestSession(string id = "title-s1") : ITuiSession, IFuiSessionTitleSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => @"C:\Projects\FuFuCode";
        public string Id => id;
        public string? Model => "main-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? SessionTitle { get; private set; }
        public string? LastPreferredModel { get; private set; }
        public int GenerateCalls { get; private set; }

        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);

        public Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply,
            string? preferredModel, CancellationToken ct)
        {
            GenerateCalls++;
            LastPreferredModel = preferredModel;
            return Task.FromResult<string?>("实现左侧栏");
        }

        public Task RenameSessionAsync(string title, CancellationToken ct)
        {
            SessionTitle = title;
            return Task.CompletedTask;
        }

        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
