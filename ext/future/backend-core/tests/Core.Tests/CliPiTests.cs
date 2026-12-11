// 隔离存档：CLI 经 FakePi 的聊天流式、审批与会话展示/删除回归（原 CliTests 前半段）。
using FuFuCode.App.Abstractions;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Pi;
using System.Text.Json;

internal static class CliPiTests
{
    public static async Task RunAsync(string root, string fake, string dotnet)
    {
        var work = Path.Combine(root, "tmp", "cli-fake-pi");
        Directory.CreateDirectory(work);
        PiRpcOptions Options() => new(dotnet, [fake], work);
        await using (var chat = await PiSessions.ConnectAsync(Options()))
        {
            using var output = new StringWriter();
            var result = await CliChatRunner.RunAsync(chat, chat, "stream", json: false,
                output, new StringReader(""));
            if (result.Outcome != SessionOutcome.Completed || result.Text != "Final answer" ||
                !output.ToString().Contains("Hel", StringComparison.Ordinal) || !output.ToString().Contains("Final answer", StringComparison.Ordinal))
                throw new Exception($"CLI chat runner did not stream the FakePi assistant response. outcome={result.Outcome} text={result.Text} output={output}");
            Console.WriteLine("PASS CLI chat runner streams FakePi text and waits for settled outcome");
        }

        await using (var chat = await PiSessions.ConnectAsync(Options()))
        {
            using var output = new StringWriter();
            var result = await CliChatRunner.RunAsync(chat, chat, "stream", json: true,
                output, new StringReader(""));
            if (result.Outcome != SessionOutcome.Completed || !output.ToString().Contains("Final answer", StringComparison.Ordinal) ||
                !output.ToString().TrimStart().StartsWith('{'))
                throw new Exception("CLI JSON chat output is not a final machine-readable result.");
            Console.WriteLine("PASS CLI JSON chat runner returns final FakePi transcript");
        }

        await TestApprovalsAsync(Options);
        await TestSessionsAsync(root, fake, dotnet);
        await CliSettingsTests.RunAsync(root, fake, dotnet);
        await CliMaintenanceTests.RunAsync(root, fake, dotnet);
    }

    private static async Task TestApprovalsAsync(Func<PiRpcOptions> options)
    {
        foreach (var json in new[] { false, true })
        {
            var marker = Path.Combine(options().WorkingDirectory, "approved-" + Guid.NewGuid().ToString("N"));
            var fixture = options() with { Arguments = options().Arguments.Concat(["--approval-path", marker]).ToArray() };
            await using var chat = await PiSessions.ConnectAsync(fixture);
            using var output = new StringWriter(); using var errors = new StringWriter();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await CliChatRunner.RunAsync(chat, chat, "cli_approval", json, output,
                new StringReader("approve list\napprove accept approval-1\n"), timeout.Token, errors);
            Check(result.Outcome == SessionOutcome.Completed && output.ToString().Contains("approval-1") &&
                File.Exists(marker) && File.ReadAllText(marker) == "approved",
                "CLI approve list and accept use the pending Core token and execute the approved action");
            if (json)
            {
                foreach (var line in output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                { using var record = JsonDocument.Parse(line); }
                Check(!output.ToString().Contains("Allow?") && !output.ToString().Contains("Stop failed:"),
                    "CLI JSON approval records contain data only");
            }
        }
        await using (var chat = await PiSessions.ConnectAsync(options()))
        {
            using var output = new StringWriter(); using var errors = new StringWriter();
            var result = await CliChatRunner.RunAsync(chat, chat, "cli_approval", true, output,
                new StringReader("approve reject approval-1\n"), diagnostics: errors);
            Check(result.Outcome == SessionOutcome.Failed && result.Error is not null && errors.ToString().Length > 0,
                "CLI approve reject reports an approval failure");
        }
        await using (var chat = await PiSessions.ConnectAsync(options()))
        {
            var result = await CliChatRunner.RunAsync(chat, chat, "cli_approval", true, TextWriter.Null,
                new StringReader("approve reject approval-1 extra\n"), diagnostics: TextWriter.Null);
            Check(result.Outcome == SessionOutcome.Failed && result.FailureExitCode == 2,
                "CLI malformed approval commands retain the usage-error exit code instead of succeeding");
        }
        await using (var chat = await PiSessions.ConnectAsync(options()))
        {
            using var output = new StringWriter();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await CliChatRunner.RunAsync(chat, chat, "cli_approval", true, output,
                new StringReader(""), timeout.Token, TextWriter.Null);
            Check(result.Outcome == SessionOutcome.Failed && result.Error!.Contains("EOF"),
                "CLI unattended EOF terminates instead of waiting on approval");
        }
        await using (var chat = await PiSessions.ConnectAsync(options()))
        {
            using var source = new GateReader();
            using var input = new CliInputReader(source);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await CliChatRunner.RunAsync(chat, chat, "approval", true, TextWriter.Null,
                input, timeout.Token, TextWriter.Null);
            source.Release();
            Check(result.Outcome == SessionOutcome.Failed && result.Error!.Contains("expired"),
                "CLI approval deadline terminates a still-open stdin pipe without waiting for further input");
        }
        await using (var chat = await PiSessions.ConnectAsync(options()))
        {
            using var output = new StringWriter();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await CliChatRunner.RunAsync(chat, chat, "cli_dialogs", true, output,
                new StringReader("approve accept select-1 Allow\napprove accept input-1 \"\"\napprove reject editor-1\n"),
                timeout.Token, TextWriter.Null);
            Check(result.Outcome == SessionOutcome.Failed && output.ToString().Contains("select-1") &&
                output.ToString().Contains("input-1") && output.ToString().Contains("editor-1"),
                "CLI serializes concurrent select, input and editor approvals without competing stdin readers");
            await ExpectAsync<InvalidOperationException>(() => CliApprovalCommands.ExecuteAsync(chat,
                ["accept", "select-1", "Allow"], true, TextWriter.Null));
            Console.WriteLine("PASS CLI refuses late approval tokens");
        }
        Check(CliCommandLine.Split("approve accept input-1 \"\"").SequenceEqual(["approve", "accept", "input-1", ""]) &&
            CliCommandLine.Split("extensions enable 'C:\\a b\\extension.ts'")[2] == "C:\\a b\\extension.ts",
            "CLI REPL preserves empty quoted values and Windows paths");
        foreach (var prompt in new[] { "handled", "/slow.ui" })
        {
            await using var chat = await PiSessions.ConnectAsync(options());
            using var output = new StringWriter();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await CliChatRunner.RunAsync(chat, chat, prompt, true, output,
                new StringReader("approve accept slow-ui\n"), timeout.Token, TextWriter.Null);
            using var record = JsonDocument.Parse(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
            Check(result.Outcome == SessionOutcome.Completed && result.Handled && record.RootElement.GetProperty("outcome").GetString() == "handled",
                "CLI handled extension command finishes only after Core get_state confirms idle, without claiming model text");
        }
    }

    private static async Task TestSessionsAsync(string root, string fake, string dotnet)
    {
        var layout = new AppDataLayout(Path.Combine(root, "tmp", "cli-session-tests", Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project"); var foreign = Path.Combine(layout.Root, "foreign");
        Directory.CreateDirectory(project); Directory.CreateDirectory(foreign);
        var manager = new PersistentSessionManager(dotnet, fake, layout) { Backends = TestBackends.All };
        string id; string file;
        await using (var session = await manager.CreateAsync(project, backend: BackendId.Pi))
        {
            id = session.Session.Id; file = session.Session.FilePath!;
            await CliChatRunner.RunAsync(session.Chat, null, "persist_continue", true, TextWriter.Null, new StringReader(""));
            await session.RefreshHistoryAsync();
            using var output = new StringWriter();
            await CliSessionCommands.ShowAsync(session, true, output);
            using var shown = JsonDocument.Parse(output.ToString());
            Check(shown.RootElement.GetProperty("id").GetString() == id && shown.RootElement.GetProperty("summary").GetArrayLength() > 0,
                "CLI sessions show returns FakePi metadata and bounded transcript summaries");
            await ExpectAsync<InvalidOperationException>(() => CliSessionCommands.DeleteAsync(layout, project, id, true, TextWriter.Null));
            Check(File.Exists(file), "Core session deletion refuses a live session lease");
        }
        await ExpectAsync<InvalidOperationException>(() => CliSessionCommands.DeleteAsync(layout, foreign, id, true, TextWriter.Null));
        Check(File.Exists(file), "Core session deletion verifies project ownership");
        manager.Metadata.SetDraft(id, "draft");
        using (var output = new StringWriter())
        {
            await CliSessionCommands.DeleteAsync(layout, project, id, true, output);
            using var deleted = JsonDocument.Parse(output.ToString());
            Check(deleted.RootElement.GetProperty("deleted").GetBoolean() && !File.Exists(file) && manager.Metadata.GetDraft(id) is null &&
                !manager.Metadata.ListSessions(manager.Metadata.GetOrCreateProject(project).Id).Any(s => s.Id == id),
                "CLI sessions delete removes the closed Pi JSONL and Core metadata including its draft");
        }
        var outside = Path.Combine(layout.Root, "outside.jsonl"); File.WriteAllText(outside, "keep");
        var tampered = manager.Metadata.CreateSession(manager.Metadata.GetOrCreateProject(project));
        manager.Metadata.UpdateSessionFile(tampered.Id, outside);
        await ExpectAsync<InvalidOperationException>(() => CliSessionCommands.DeleteAsync(layout, project, tampered.Id, true, TextWriter.Null));
        Check(File.ReadAllText(outside) == "keep" && manager.Metadata.GetSession(tampered.Id).FilePath == outside,
            "Core session deletion rejects paths outside the project directory without modifying data");
    }

}
