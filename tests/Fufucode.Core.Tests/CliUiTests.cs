using Fufucode.Core;
using System.Buffers.Binary;
using System.Text.Json;

internal static class CliUiTests
{
    public static async Task RunAsync(string root)
    {
        var binary = new DirectoryInfo(AppContext.BaseDirectory);
        var hostName = OperatingSystem.IsWindows() ? "Fufucode.HeadlessUi.exe" : "Fufucode.HeadlessUi";
        // 允许用环境变量指向另一份宿主构建，避免正在运行的实例锁住测试输出；也兼容 --artifacts-path 隔离构建。
        string app;
        if (Environment.GetEnvironmentVariable("FUFUCODE_UI_HOST") is { Length: > 0 } overrideHost)
        {
            app = Path.GetFullPath(overrideHost);
        }
        else if (binary.Parent?.Parent is { } artifactsBin
            && string.Equals(artifactsBin.Name, "bin", StringComparison.OrdinalIgnoreCase)
            && Path.Combine(artifactsBin.FullName, "Fufucode.HeadlessUi", binary.Name, hostName) is var artifactsHost
            && File.Exists(artifactsHost))
        {
            app = artifactsHost;
        }
        else
        {
            app = Path.Combine(root, "ext", "headless-ui", "bin", binary.Parent!.Name, binary.Name, hostName);
        }
        if (!File.Exists(app))
        {
            Console.WriteLine("FAIL CLI UI: Build ext/headless-ui before running GUI CLI acceptance: " + app);
            Environment.ExitCode = 1;
            return;
        }
        var artifacts = Path.Combine(root, "tmp", "cli-ui-" + Guid.NewGuid().ToString("N") + " space!");
        Directory.CreateDirectory(artifacts);
        var records = new List<object>();
        async Task<(int Code, string Out, string Error)> Run(params string[] args)
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            var savedOutput = Console.Out; var savedError = Console.Error;
            int code;
            try
            {
                Console.SetOut(output); Console.SetError(error);
                code = await Fufucode.Cli.Program.Main(["ui", .. args, "--ui-host", app]);
            }
            finally { Console.SetOut(savedOutput); Console.SetError(savedError); }
            records.Add(new { command = new[] { "ui" }.Concat(args).Concat(["--ui-host", app]), exitCode = code,
                stdout = output.ToString(), stderr = error.ToString() });
            return (code, output.ToString(), error.ToString());
        }
        void Check(bool condition, string name)
        {
            if (!condition) throw new UiTestFailure(name);
            Console.WriteLine("PASS " + name);
        }
        try
        {
            Check(!TryParseReport((2, "{}", "App startup failed"), out _, out var failed) &&
                failed.Contains("exit 2") && failed.Contains("App startup failed") &&
                !TryParseReport((0, "", ""), out _, out var empty) && empty.Contains("empty stdout") &&
                !TryParseReport((0, "invalid JSON", ""), out _, out var malformed) && malformed.Contains("invalid JSON"),
                "R-002 failed, empty and malformed UI output returns diagnostics without throwing");
            var initial = await Run("snapshot");
            using var chat = ReadReport(initial);
            Check(initial.Code == 0 && initial.Error.Length == 0 && chat.RootElement.GetProperty("page").GetString() == "chat" &&
                chat.RootElement.GetProperty("mode").GetString() == "headless-preview" &&
                chat.RootElement.GetProperty("sessionSource").GetString() == "mock" &&
                !chat.RootElement.GetProperty("truncated").GetBoolean(), "CLI ui snapshot returns real headless controls with explicit mock provenance");
            var nodes = Flatten(chat.RootElement.GetProperty("tree")).ToArray();
            var navigation = chat.RootElement.GetProperty("navigation").EnumerateArray().ToArray();
            Check(new[] { "nav.chat", "nav.settings" }.All(id =>
                navigation.Count(node => node.GetProperty("id").GetString() == id) == 1),
                "R-001 navigation IDs are unique in the shared action registry");
            Check(nodes.Any(node => node.GetProperty("type").GetString() == "ChatPage") &&
                new[] { "nav.chat", "nav.settings" }.All(id => navigation.Any(node =>
                    node.GetProperty("id").GetString() == id && node.GetProperty("enabled").GetBoolean() &&
                    node.GetProperty("source").GetString() == "shared-action-registry" &&
                    node.GetProperty("actions").EnumerateArray().Any(action => action.GetString() == "invoke"))),
                "CLI snapshot includes actual ChatPage and the enabled shared navigation actions");
            foreach (var (page, type) in new[] { ("settings", "SettingsPage"), ("chat", "ChatPage") })
            {
                var result = await Run("invoke", "nav." + page);
                using var tree = ReadReport(result);
                Check(result.Code == 0 && result.Error.Length == 0 && tree.RootElement.GetProperty("page").GetString() == page &&
                    Flatten(tree.RootElement.GetProperty("tree")).Any(node => node.GetProperty("type").GetString() == type),
                    "CLI ui invoke reaches actual " + type + " via shared action registry");
            }
            var action = await Run("invoke", "session.new", "--allow-action");
            using (var actionTree = ReadReport(action))
                Check(action.Code == 0 && action.Error.Length == 0 &&
                    actionTree.RootElement.GetProperty("invoked").GetString() == "session.new",
                    "CLI ui invoke executes business actions only with --allow-action");
            var controlSet = await Run("set", "SettingsSearchBox", "hello", "--page", "settings", "--allow-action");
            using (var setTree = ReadReport(controlSet))
                Check(controlSet.Code == 0 && setTree.RootElement.GetProperty("control")
                    .GetProperty("value").GetString() == "hello",
                    "CLI ui set writes a TextBox by x:Name");
            var controlFocus = await Run("focus", "SettingsSearchBox", "--page", "settings", "--allow-action");
            using (var focusTree = ReadReport(controlFocus))
                Check(controlFocus.Code == 0 && focusTree.RootElement.GetProperty("control")
                    .GetProperty("focused").GetBoolean(),
                    "CLI ui focus targets a control by name");
            var controlClick = await Run("click", "SettingsBackButton", "--page", "settings", "--allow-action");
            using (var clickTree = ReadReport(controlClick))
                Check(controlClick.Code == 0 && clickTree.RootElement.GetProperty("page").GetString() == "chat",
                    "CLI ui click executes a command-bound button and navigates back");
            var controlDenied = await Run("click", "SettingsBackButton");
            Check(controlDenied.Code == 2 && controlDenied.Out.Length == 0 &&
                controlDenied.Error.Contains("--allow-action"),
                "CLI ui control commands require --allow-action");
            var png = Path.Combine(artifacts, "settings.png");
            var screenshot = await Run("screenshot", png, "--page", "settings");
            using var shot = ReadReport(screenshot);
            var bytes = await File.ReadAllBytesAsync(png);
            Check(screenshot.Code == 0 && screenshot.Error.Length == 0 && bytes.Length > 5000 &&
                bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)) == shot.RootElement.GetProperty("width").GetInt32() &&
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)) == shot.RootElement.GetProperty("height").GetInt32() &&
                shot.RootElement.GetProperty("page").GetString() == "settings", "CLI screenshot is a rendered PNG with matching dimensions and requested page");
            var overwrite = await Run("screenshot", png);
            var preserved = await File.ReadAllBytesAsync(png);
            Check(overwrite.Code == 3 && overwrite.Out.Length == 0 && overwrite.Error.Contains("already exists") &&
                bytes.SequenceEqual(preserved), "CLI screenshot refuses overwrite and preserves existing bytes");
            var denied = await Run("invoke", "input.send");
            Check(denied.Code == 2 && denied.Out.Length == 0 && denied.Error.Contains("Only nav."),
                "CLI preview refuses business actions rather than bypassing approvals");
            var noAllow = await Run("set", "EndpointKeyBox", "text", "not-a-key");
            Check(noAllow.Code == 2 && noAllow.Out.Length == 0 && noAllow.Error.Contains("--allow-action"),
                "CLI preview refuses direct control without --allow-action");
            var invalid = await Run("snapshot", "--page", "other");
            Check(invalid.Code == 2 && invalid.Error.Contains("Unknown preview page"), "CLI preview rejects unknown pages");
            using var errors = new StringWriter();
            using var output = new StringWriter();
            try
            {
                await Fufucode.Cli.CliUiCommands.RunAsync(["snapshot", "--ui-host", Path.Combine(artifacts, "missing.exe")], output, errors);
                throw new UiTestFailure("Missing host was accepted.");
            }
            catch (FileNotFoundException) { Console.WriteLine("PASS CLI preview reports a missing host without starting a real session"); }
            var savedRoots = Environment.GetEnvironmentVariable("FUFUCODE_EXTENSION_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("FUFUCODE_EXTENSION_ROOT", artifacts);
                await Fufucode.Cli.CliUiCommands.RunAsync(["snapshot"], output, errors);
                throw new UiTestFailure("Absent extension was accepted.");
            }
            catch (FileNotFoundException missing) when (missing.Message.Contains("no installed extension provides"))
            {
                Console.WriteLine("PASS CLI ui reports that no installed extension provides it");
            }
            finally { Environment.SetEnvironmentVariable("FUFUCODE_EXTENSION_ROOT", savedRoots); }
        }
        catch (Exception error) when (error is UiTestFailure or JsonException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            Console.WriteLine("FAIL CLI UI: " + error.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(artifacts, "report.json"), JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("UI artifacts: " + artifacts);
        }
    }

    private sealed class UiTestFailure(string message) : Exception(message);

    private static JsonDocument ReadReport((int Code, string Out, string Error) result)
    {
        if (!TryParseReport(result, out var document, out var diagnostic))
            throw new UiTestFailure(diagnostic);
        return document!;
    }

    private static bool TryParseReport((int Code, string Out, string Error) result,
        out JsonDocument? document, out string diagnostic)
    {
        document = null;
        var context = $"exit {result.Code}; stderr: {result.Error}; stdout length: {result.Out.Length}";
        if (result.Code != 0 || !string.IsNullOrWhiteSpace(result.Error) || string.IsNullOrWhiteSpace(result.Out))
        {
            diagnostic = "UI command failed or returned empty stdout; " + context;
            return false;
        }
        try
        {
            // 40 visual levels contain both node objects and children arrays.
            document = JsonDocument.Parse(result.Out, new JsonDocumentOptions { MaxDepth = 128 });
            diagnostic = "";
            return true;
        }
        catch (JsonException error)
        {
            diagnostic = "UI command returned invalid JSON: " + error.Message + "; " + context;
            return false;
        }
    }

    private static IEnumerable<JsonElement> Flatten(JsonElement node)
    {
        yield return node;
        foreach (var child in node.GetProperty("children").EnumerateArray())
            foreach (var descendant in Flatten(child)) yield return descendant;
    }
}
