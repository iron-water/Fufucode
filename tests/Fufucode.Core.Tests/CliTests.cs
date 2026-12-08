using Fufucode.App.Abstractions;
using Fufucode.Cli;
using Fufucode.Core;
using Fufucode.Core.Backend;
using System.Text.Json;

internal static class CliTests
{
    public static async Task RunAsync(string root, string dotnet)
    {
        await TestDispatchAsync();
        await TestStatusAndRenameAsync(root);
        await TestGraphMcpStdioAsync(root, dotnet);
        await TestNativeSessionDeletionAsync(root);
        await TestSessionSurfaceAsync(root);
        // The headless UI group drives the App; it is skipped when the App cannot render in this environment.
        if (Environment.GetEnvironmentVariable("FUFUCODE_SKIP_UI_GROUP") != "1") await RunUiAsync(root);
        await RunContractsAsync(root);
    }

    public static Task RunUiAsync(string root) => CliUiTests.RunAsync(root);
    public static async Task RunContractsAsync(string root)
    {
        SessionUsageQueryTests.Run();
        await ReadOnlyReportTests.RunAsync(root);
        await TestSessionGrantRepliesAsync();
    }

    /// <summary>FUMO confirms for an outside command start directory accept "session"; other confirms take no value.</summary>
    private static async Task TestSessionGrantRepliesAsync()
    {
        const string session = Fufucode.Core.Security.CommandDirectoryApproval.SessionResponse;
        var grant = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        using var output = new StringWriter();
        await CliApprovalCommands.ExecuteAsync(grant, ["accept", "r1", session], true, output);
        Check(grant.Responses.Single() is { Kind: PiExtensionUiResponseKind.Value, Value: session } &&
              output.ToString().Contains("\"accepted\":true", StringComparison.Ordinal),
            "CLI approve accept <id> session grants an outside command start directory for the session");

        var once = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        await CliApprovalCommands.ExecuteAsync(once, ["accept", "r1"], true, TextWriter.Null);
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            new StubApprovals(new { allowSession = true }), ["accept", "r1", "always"], true, TextWriter.Null));
        Check(once.Responses.Single() is { Kind: PiExtensionUiResponseKind.Confirmation, Confirmed: true },
            "CLI approve accept <id> without a value still approves the outside directory once");

        var plain = new StubApprovals(new { title = "工具执行确认" });
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            plain, ["accept", "r1", session], true, TextWriter.Null));
        Check(plain.Responses.Count == 0, "CLI refuses a session grant on a confirm that does not offer one");
    }

    private static async Task TestDispatchAsync()
    {
        var oldIn = Console.In; var oldOut = Console.Out; var oldError = Console.Error;
        using var output = new StringWriter(); using var errors = new StringWriter();
        try
        {
            Console.SetIn(TextReader.Null); Console.SetOut(output); Console.SetError(errors);
            foreach (var args in new[] { new[] { "approve" }, new[] { "approve", "accept" }, new[] { "sessions", "show" },
                new[] { "models", "set" }, new[] { "chat", "--unknown" }, new[] { "--project" } })
                if (await Fufucode.Cli.Program.Main(args) != 2) throw new Exception("CLI incomplete command did not return exit 2.");
            if (errors.ToString().Length == 0 || output.ToString().Length != 0)
                throw new Exception("CLI incomplete command diagnostics did not stay on stderr.");
        }
        finally { Console.SetIn(oldIn); Console.SetOut(oldOut); Console.SetError(oldError); }
        Console.WriteLine("PASS CLI incomplete commands return exit 2 with diagnostics only on stderr");
        var literal = CliOptions.Parse(["chat", "--json", "--", "--project", "literal prompt"]);
        Check(literal.LiteralArguments && literal.Arguments.SequenceEqual(["--project", "literal prompt"]),
            "CLI -- preserves option-like prompt content");
        var direct = CliOptions.Parse(["fix", "the", "build"]);
        Check(direct.Command == "chat" && direct.Arguments.SequenceEqual(["fix", "the", "build"]),
            "CLI treats an unknown first positional as a direct chat prompt");
        var flags = CliOptions.Parse(["-c", "-y", "--plan", "-m", "provider/model", "review", "this"]);
        Check(flags.Continue && flags.AutoApprove && flags.PermissionMode == "plan" &&
            flags.ModelOverride == "provider/model" && flags.Command == "chat",
            "CLI parses continue, auto-approve, plan and model override together");
        var resume = CliOptions.Parse(["-r"]);
        Check(resume.Continue && resume.SessionId is null,
            "CLI -r without an id resumes the most recent conversation");
    }

    /// <summary>状态总览只读、会话改名不依赖外部后端运行时。</summary>
    private static async Task TestStatusAndRenameAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-status", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "before", BackendId.NativeCSharp);

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            using var output = new StringWriter();
            Console.SetOut(output);
            var statusCode = await Fufucode.Cli.Program.Main(["status", "--json", "--project", project,
                "--app-data", layout.Root]);
            Console.SetOut(oldOut);
            var statusJson = output.ToString();
            output.GetStringBuilder().Clear();
            Check(statusCode == 0, "CLI status exits 0");
            using (var status = JsonDocument.Parse(statusJson))
            {
                Check(status.RootElement.GetProperty("sessions").GetProperty("count").GetInt32() == 1,
                    "CLI status reports project sessions without opening one");
            }

            Console.SetOut(output);
            var renameCode = await Fufucode.Cli.Program.Main(["sessions", "rename", record.Id, "after", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            Check(renameCode == 0, "CLI sessions rename succeeds for a closed session");
            Check(metadata.GetSession(record.Id).Name == "after",
                "CLI sessions rename persists the new name without starting the backend");

            output.GetStringBuilder().Clear();
            Console.SetOut(output);
            var commandsCode = await Fufucode.Cli.Program.Main(["commands", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            var commandsJson = output.ToString();
            Check(commandsCode == 0, "CLI commands lists the native tool surface without a model call");
            using (var commands = JsonDocument.Parse(commandsJson))
            {
                var names = commands.RootElement.EnumerateArray()
                    .Select(command => command.GetProperty("name").GetString())
                    .ToArray();
                Check(names.Contains("read_file") && names.Contains("update_plan"),
                    "CLI commands reports builtin tools and the plan tool");
            }
        }
        finally
        {
            Console.SetOut(oldOut); Console.SetError(oldError);
            if (Fufucode.Core.Hosting.HostEndpointFile.Read(layout) is not null)
            {
                try
                {
                    await Fufucode.Core.Hosting.RemoteSession.QueryAsync<object>(
                        new Fufucode.Core.Hosting.RemoteSessionOptions(layout, "cli-test-cleanup") { StartHost = false },
                        Fufucode.Core.Hosting.HostProtocol.Ops.Shutdown,
                        new Fufucode.Core.Hosting.HostShutdownArgs(Force: true));
                }
                catch { }
            }
        }
    }

    /// <summary>真实子进程 fufucode graph mcp 经 FUMO StdioMcpTransport + McpClient 握手、列工具与只读查询。</summary>
    private static async Task TestGraphMcpStdioAsync(string root, string dotnet)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-graph-mcp", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        await File.WriteAllTextAsync(Path.Combine(project, "src", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        await File.WriteAllTextAsync(Path.Combine(project, "src", "App.cs"), "public static class App { }\n");

        var oldOut = Console.Out;
        try
        {
            using var scanOut = new StringWriter();
            Console.SetOut(scanOut);
            var scanCode = await Fufucode.Cli.Program.Main(["graph", "scan", "--project", project, "--app-data", layout.Root]);
            Console.SetOut(oldOut);
            Check(scanCode == 0, "CLI graph scan initializes project graph before MCP server launch");
        }
        finally { Console.SetOut(oldOut); }

        var cliDll = typeof(Fufucode.Cli.Program).Assembly.Location;
        var config = new McpServerConfig(
            Name: "fufucode-graph",
            Transport: "stdio",
            Command: dotnet,
            Args: [cliDll, "graph", "mcp", "--project", project, "--app-data", layout.Root],
            WorkingDirectory: project,
            TimeoutSeconds: 30);
        await using var client = new McpClient(config, new StdioMcpTransport(config));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var tools = await client.ListToolsAsync(cts.Token);
        Check(tools.Count == 5 &&
              tools.Select(t => t.Name).Order(StringComparer.Ordinal).SequenceEqual(
                  ["graph_context", "graph_metrics", "graph_organization", "graph_read", "graph_reference"]),
            "CLI graph mcp child process serves the 5 read-only Graph tools over real stdio MCP");

        using var readArgs = JsonDocument.Parse("""{"full":true}""");
        var readResult = await client.CallToolAsync("graph_read", readArgs.RootElement, cts.Token);
        Check(readResult.Success && readResult.Content.Contains("App.cs", StringComparison.Ordinal),
            "McpClient calls graph_read over stdio and receives scanned project modules");

        using var writeArgs = JsonDocument.Parse("""{"title":"t","goal":"g","moduleIds":[],"acceptance":["a"]}""");
        var writeResult = await client.CallToolAsync("graph_create_ticket", writeArgs.RootElement, cts.Token);
        Check(!writeResult.Success,
            "CLI graph mcp rejects unbound mutation calls over stdio with isError=true");
    }

    /// <summary>FUMO 会话删除按 fumo/ 租约目录拒绝活会话。</summary>
    private static async Task TestNativeSessionDeletionAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-native-delete", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var manager = new PersistentSessionManager(layout);
        string sessionId; string sessionFile;
        await using (var live = await manager.CreateAsync(project))
        {
            sessionId = live.Session.Id;
            sessionFile = live.Session.FilePath!;
            await ExpectAsync<InvalidOperationException>(() =>
                CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null));
            Check(manager.Metadata.GetSession(sessionId).Id == sessionId,
                "CLI sessions delete refuses a live FUMO session lease");
        }
        // 新会话可能尚未落盘；写入一个合法 JSON 历史后再验证删除确实移除 .json 文件。
        Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
        var journal = new KernelEventLog(); journal.Bind(sessionFile);
        journal.Append(new("selection") { Selection = new(null, "off", "full", ApprovalLevel.Full) });
        await CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null);
        var projectRecord = manager.Metadata.GetOrCreateProject(project);
        Check(!File.Exists(sessionFile) &&
            manager.Metadata.ListSessions(projectRecord.Id).All(s => s.Id != sessionId),
            "CLI sessions delete removes the FUMO .json history and metadata");
    }

    /// <summary>FUMO 离线报告、离线查看/导出、--new/--backend 与后端选择。</summary>
    private static async Task TestSessionSurfaceAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-session-surface",
            Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "offline",
            BackendId.NativeCSharp);
        var file = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var messages = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "hello"),
            new(PureAgentRole.Assistant, "world", Usage: new PureUsage(10, 5, 15))
        };
        var journal = new KernelEventLog(); journal.Bind(file);
        foreach (var message in messages) journal.Append(new("message", Message: message));
        journal.Append(new("selection") { Selection = new("test-model", "high", "plan", ApprovalLevel.Human) });
        metadata.UpdateSessionFile(record.Id, file);

        var report = ReadOnlySessionReport.Load(layout, project, record.Id);
        Check(report.History.Entries.Count == 2 && report.ModelId == "test-model" &&
            report.ThinkingLevel == "high" && report.ExecutionMode == "plan",
            "ReadOnlySessionReport parses FUMO .json history and session settings");
        Check(SessionUsageQuery.QueryHistory(report.History).Session.TotalTokens.Value == 15,
            "FUMO offline usage keeps the recorded token total");

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            async Task<(int Code, string Out)> Run(params string[] args)
            {
                using var writer = new StringWriter();
                Console.SetOut(writer);
                try { return (await Fufucode.Cli.Program.Main(args), writer.ToString()); }
                finally { Console.SetOut(oldOut); }
            }

            var usage = await Run("usage", "show", "--project", project, "--app-data", layout.Root, "--json");
            Check(usage.Code == 0, "CLI usage show works for the default FUMO backend");
            using (var usageJson = JsonDocument.Parse(usage.Out))
                Check(usageJson.RootElement.GetProperty("report").GetProperty("session")
                    .GetProperty("totalTokens").GetProperty("value").GetInt64() == 15,
                    "CLI usage show reports the FUMO token total");

            var shown = await Run("sessions", "show", record.Id, "--offline", "--project", project,
                "--app-data", layout.Root, "--json");
            Check(shown.Code == 0, "CLI sessions show defaults to offline and does not take a lease");
            using (var shownJson = JsonDocument.Parse(shown.Out))
                Check(shownJson.RootElement.GetProperty("backend").GetString() == "fumo" &&
                    shownJson.RootElement.GetProperty("model").GetString() == "test-model" &&
                    shownJson.RootElement.GetProperty("summary").GetArrayLength() == 2,
                    "CLI sessions show reports offline FUMO entries and model");

            var markdown = await Run("sessions", "export", record.Id, "--format", "md",
                "--project", project, "--app-data", layout.Root);
            Check(markdown.Code == 0 && markdown.Out.Contains("hello") && markdown.Out.Contains("world"),
                "CLI sessions export writes Markdown text to stdout");

            var exportPath = Path.Combine(layout.Root, "session-export.json");
            var exported = await Run("sessions", "export", record.Id, "--format", "json", "-o", exportPath,
                "--project", project, "--app-data", layout.Root, "--json");
            Check(exported.Code == 0 && File.Exists(exportPath),
                "CLI sessions export writes JSON to a new file");
            using (var exportedJson = JsonDocument.Parse(File.ReadAllText(exportPath)))
                Check(exportedJson.RootElement.GetProperty("messages").GetArrayLength() == 2,
                    "CLI sessions JSON export contains the offline branch messages");

            var parsed = CliOptions.Parse(["--new", "hello"]);
            Check(parsed.NewSession && parsed.Command == "chat",
                "CLI parses --new for a fresh conversation");
            await ExpectAsync<ArgumentException>(() =>
            {
                CliOptions.Parse(["--new", "--session", "abc", "hello"]);
                return Task.CompletedTask;
            });
            Console.WriteLine("PASS CLI rejects --new with --session");
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class GateReader : TextReader
    {
        private readonly ManualResetEventSlim _release = new(false);
        public override string? ReadLine() { _release.Wait(); return null; }
        public void Release() => _release.Set();
        protected override void Dispose(bool disposing) { if (disposing) Release(); base.Dispose(disposing); }
    }

    /// <summary>One pending confirm "r1" with the given payload; records every reply.</summary>
    private sealed class StubApprovals(object payload) : IExtensionUiSession
    {
        private readonly ExtensionUiRequest[] _pending =
            [new(Guid.NewGuid(), "r1", "confirm", JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))];
        public List<PiExtensionUiResponse> Responses { get; } = [];
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => _pending;
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Verified;
        public string? ApprovalDiagnostic => null;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived { add { } remove { } }
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed { add { } remove { } }
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
            CancellationToken cancellationToken = default)
        {
            Responses.Add(response);
            return Task.CompletedTask;
        }
    }
}
