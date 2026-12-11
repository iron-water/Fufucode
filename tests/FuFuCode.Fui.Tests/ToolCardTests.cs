using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class ToolCardTests
{
    internal static void Run()
    {
        Registry();
        ReadWriteEdit();
        SearchAndPlan();
        CommandFacts();
        StreamingJsonAndSanitization();
        Fallbacks();
        BoundedOutput();
        Layout();
        EventProjection();
        HistoryOutcomeReplay();
        CommandRenderingOverhaul();
        SubagentNotificationCards();
    }

    private static void Registry()
    {
        var expected = new Dictionary<string, ToolCardKind>(StringComparer.Ordinal)
        {
            ["read_file"] = ToolCardKind.Read,
            ["write_file"] = ToolCardKind.Write,
            ["edit_file"] = ToolCardKind.Edit,
            ["list_dir"] = ToolCardKind.List,
            ["grep_search"] = ToolCardKind.Grep,
            ["glob_files"] = ToolCardKind.Glob,
            ["run_command"] = ToolCardKind.Command,
            ["update_plan"] = ToolCardKind.Plan,
            ["task"] = ToolCardKind.Task,
            ["subagent"] = ToolCardKind.Task,
            ["mcp__browser_click"] = ToolCardKind.Extension,
            ["plugin.search"] = ToolCardKind.Extension,
            ["web_search"] = ToolCardKind.WebSearch,
            ["fetch"] = ToolCardKind.Fetch,
            ["unmapped_tool"] = ToolCardKind.Unknown
        };
        foreach (var (name, kind) in expected) Eq(kind, ToolCardRegistry.Classify(name), "registry " + name);
    }

    private static void ReadWriteEdit()
    {
        var read = Project("read_file", """{"path":"src/中文.cs"}""", ToolCallStatus.Completed,
            "1\tclass 中 { }\n2\t// 内容\n3\tend", null);
        Eq(ToolCardKind.Read, read.Kind, "read kind");
        Eq("src/中文.cs", read.Target, "read target");
        Check(read.Stats.Contains("内容 3 行"), "read output line count");
        Check(read.Sections.Any(section => section.Lines.Any(line => line.Language == "csharp")),
            "read path selects C# highlighting");

        var content = "第一行\nsecond line\n";
        var write = Project("write_file", JsonSerializer.Serialize(new { path = "docs/说明.md", content }),
            ToolCallStatus.Completed, $"已成功写入文件 'docs/说明.md'（{content.Length} 字符）。", null);
        Eq(ToolCardKind.Write, write.Kind, "write kind");
        Eq("docs/说明.md", write.Target, "write target");
        Check(write.Stats.Contains("内容 2 行"), "write content line count");
        Check(write.Sections.Any(section => section.Title == "写入内容" &&
            string.Join('\n', section.Lines.Select(line => line.Text)) == "第一行\nsecond line"), "write content preview");

        var editArgs = JsonSerializer.Serialize(new
        {
            path = "src/Program.cs",
            old_string = "old",
            new_string = "new\nsecond"
        });
        var edit = Project("edit_file", editArgs, ToolCallStatus.Completed,
            "已成功更新 'src/Program.cs'（替换了 2 处）。\n@@ 第 1 行附近变更 @@\n- old\n+ new\n+ second", null);
        Eq(ToolCardKind.Edit, edit.Kind, "edit kind");
        Check(edit.Stats.Contains("1 处编辑"), "edit argument count");
        Check(edit.Stats.Contains("替换 2 处"), "edit replacement count from output");
        Check(edit.Stats.Contains("+2 / -1"), "edit diff line counts from output");
        Check(edit.Sections.Any(section => section.Title == "改动参数" && section.Truncated == false),
            "edit argument diff preview");
    }

    private static void SearchAndPlan()
    {
        var list = Project("list_dir", """{"path":"src"}""", ToolCallStatus.Completed,
            "[DIR]  src\n[FILE] a.cs\n[FILE] 中.txt\n[列表已截断，仅显示前 500 项]", null);
        Check(list.Stats.Contains("目录 1 · 文件 2"), "list group counts");
        Check(list.Stats.Contains("含截断标记"), "list truncation marker");

        var grep = Project("grep_search", """{"pattern":"TODO","path":"src"}""", ToolCallStatus.Completed,
            "## a.cs (2 处命中)\n1: TODO\n2: TODO\n## b.cs (1 处命中)\n9: TODO", null);
        Check(grep.Stats.Contains("3 处 · 2 文件"), "grep grouped counts");
        Eq("TODO", grep.Target, "grep pattern target");
        var grepCount = Project("grep_search", """{"pattern":"TODO","output_mode":"count"}""", ToolCallStatus.Completed,
            "a.cs: 2\nb.cs: 1\n\n[共 2 个文件，3 行命中]", null);
        Check(grepCount.Stats.Contains("3 处 · 2 文件"), "grep aggregate totals");

        var glob = Project("glob_files", """{"pattern":"**/*.cs","path":"."}""", ToolCallStatus.Completed,
            "a.cs\nsrc/中.cs\n[已达到最大数量（100 条），列表被截断。]", null);
        Check(glob.Stats.Contains("2 个文件"), "glob file count");
        Check(glob.Stats.Contains("含截断标记"), "glob truncation marker");

        var planArgs = """{"steps":[{"title":"检查投影","status":"completed"},{"title":"接入布局","status":"in_progress"},{"title":"真实回放","status":"pending"}],"notes":"保留证据"}""";
        var plan = Project("update_plan", planArgs, ToolCallStatus.Completed,
            "[计划已更新]\n[x] 1. 检查投影 (completed)\n[>] 2. 接入布局 (in_progress)\n[ ] 3. 真实回放 (pending)\n备注: 保留证据",
            null);
        Eq(ToolCardKind.Plan, plan.Kind, "plan kind");
        Eq("接入布局", plan.Target, "plan active step");
        Check(plan.Stats.Contains("计划 1/3"), "plan progress");
        Check(plan.Sections.Any(section => section.Title == "计划" &&
            section.Lines.Any(line => line.Text.Contains("检查投影", StringComparison.Ordinal))), "plan steps");
    }

    private static void CommandFacts()
    {
        const string args = """{"command":"dotnet build","cwd":"src","shell":"pwsh","timeout_seconds":60}""";
        var failure = Project("run_command", args, ToolCallStatus.Failed,
            "ExitCode: 1\nSTDOUT:\nbuild started\nSTDERR:\nerror CS1000", null);
        Eq("dotnet build", failure.Target, "command target");
        Eq("失败", failure.StatusLabel, "command failure state");
        Check(failure.Stats.Contains("退出码 1"), "command exit code");
        Check(failure.Stats.Contains("stdout 1 行"), "command stdout count");
        Check(failure.Stats.Contains("stderr 1 行"), "command stderr count");
        Check(failure.Sections.Select(section => section.Title)
            .SequenceEqual(new[] { "参数", "命令", "ExitCode", "STDOUT", "STDERR" }), "command fact sections");
        Check(failure.Sections.Single(section => section.Title == "命令")
            .Lines.All(line => line.Language == "powershell"), "command syntax highlighting");

        var success = Project("run_command", args, ToolCallStatus.Completed,
            "ExitCode: 0\nSTDOUT:\nline1\nline2\nSTDERR:\n", null);
        Eq("完成", success.StatusLabel, "command success state");
        Check(!success.Stats.Any(stat => stat.StartsWith("退出码", StringComparison.Ordinal)),
            "succeeded command omits noisy exit code 0 from collapsed stats");
        Check(success.Stats.Contains("stdout 2 行"), "succeeded command keeps stdout line count");
        Check(success.Sections.Any(section => section.Title == "ExitCode" &&
            section.Lines.Any(line => line.Text == "0" && line.Ink == Ink.ToolSuccess)),
            "detailed command view still exposes green ExitCode 0");

        var plain = Project("run_command", args, ToolCallStatus.Completed,
            "ordinary text mentions ExitCode: 7 but is not FUMO's structured body", null);
        Check(!plain.Sections.Any(section => section.Title is "STDOUT" or "STDERR" or "ExitCode"),
            "plain command output never fabricates split streams");
        Check(!plain.Stats.Any(stat => stat.StartsWith("退出码", StringComparison.Ordinal)),
            "plain command output never fabricates an exit code");

        var nonzeroCompleted = Project("run_command", args, ToolCallStatus.Completed,
            "ExitCode: -532462766 (0xE0434352)\nSTDOUT:\n\nSTDERR:\nUnhandled exception", false);
        Eq("完成", nonzeroCompleted.StatusLabel, "command non-zero exit keeps completed status");
        Check(!nonzeroCompleted.IsError, "command non-zero exit is not marked tool error");
        Check(nonzeroCompleted.Stats.Contains("退出码 -532462766"), "negative exit code extracted to collapsed stats");
        Check(nonzeroCompleted.Sections.Any(section => section.Title == "ExitCode" &&
            section.Lines.Any(line => line.Text == "-532462766 (0xE0434352)" && line.Ink == Ink.ToolWarn)),
            "completed non-zero command exit code highlights with ToolWarn instead of Error");
    }

    private static void StreamingJsonAndSanitization()
    {
        const string hostileArgs = "{\"path\":\"src/中\x1b]52;c;discard\a";
        var pending = Project("read_file", hostileArgs, ToolCallStatus.Pending, null, null);
        Eq(null, pending.Target, "incomplete JSON does not fabricate a target");
        Eq("待执行", pending.StatusLabel, "pending state");
        Check(pending.Sections.Any(section => section.Title == "参数（未完整）"), "partial JSON fallback");
        var all = AllToolText(pending);
        Check(!all.Contains('\x1b') && !all.Contains('\a') && !all.Contains('\u009b'),
            "tool card sanitizes ANSI and OSC fragments");

        var hostileOutput = "safe\x1b[31m red\x1b]0;owned\a\n中\u009b2J";
        var running = Project("grep_search", """{"pattern":"中","path":"."}""", ToolCallStatus.Running,
            hostileOutput, null);
        Eq("执行中", running.StatusLabel, "running state");
        all = AllToolText(running);
        Check(!all.Contains('\x1b') && !all.Contains('\a') && !all.Contains('\u009b'),
            "tool output cannot inject controls");
        Check(all.Contains("safe"), "sanitized output remains visible");
    }

    private static void Fallbacks()
    {
        var unknown = Project("fancy_tool", """{"job":"作业名","secret":"值"}""", ToolCallStatus.Completed,
            "UNKNOWN-OUTPUT", false);
        Eq(ToolCardKind.Unknown, unknown.Kind, "unknown kind");
        Eq("fancy_tool", unknown.Verb, "unknown semantic label is its real name");
        Eq("作业名", unknown.Target, "unknown target from a concrete string argument");
        Check(unknown.Sections.Any(section => section.Title == "参数"), "unknown bounded arguments");
        Check(unknown.Sections.Any(section => section.Title == "输出"), "unknown bounded output");

        var plugin = Project("mcp__browser_click", """{"selector":"#save"}""", ToolCallStatus.Completed,
            "clicked", false);
        Eq(ToolCardKind.Extension, plugin.Kind, "MCP kind");
        Eq("扩展工具", plugin.Verb, "MCP verb");

        var task = Project("subagent", """{"agent":"reviewer","task":"检查中文路径","prompt":"只读" }""",
            ToolCallStatus.Running, null, null);
        Eq(ToolCardKind.Task, task.Kind, "subagent kind");
        Eq("reviewer", task.Target, "subagent job name");
        Check(task.Sections.Any(section => section.Title == "任务"), "subagent assignment facts");

        Eq(ToolCardKind.WebSearch, Project("web_search", """{"query":"FUMO 中文"}""",
            ToolCallStatus.Running, null, null).Kind, "web search kind");
        Eq("https://example.test/中", Project("fetch", """{"url":"https://example.test/中"}""",
            ToolCallStatus.Running, null, null).Target, "fetch URL target");
    }

    private static void BoundedOutput()
    {
        var lines = Enumerable.Range(1, 400).Select(i => $"第 {i} 行 " + new string('中', 40));
        var output = string.Join('\n', lines);
        var card = Project("read_file", """{"path":"large.txt"}""", ToolCallStatus.Completed, output, null);
        var section = card.Sections.Single(s => s.Title == "内容");
        Check(section.Truncated, "large output marks section truncated");
        var text = string.Join('\n', section.Lines.Select(line => line.Text));
        Check(text.Contains("已截断", StringComparison.Ordinal), "large output has explicit Chinese truncation marker");
        Check(text.Contains("共 400 行", StringComparison.Ordinal), "large output reports exact source line count");
        Check(section.Lines.Count < 160, "large output is row-bounded");

        var hugeArgs = """{"path":"x","content":""" + JsonSerializer.Serialize(new string('中', 20_000)) + "}";
        var write = Project("write_file", hugeArgs, ToolCallStatus.Pending, null, null);
        var contentPreview = write.Sections.First(s => s.Title == "写入内容");
        Check(contentPreview.Truncated, "large arguments are bounded");
        Check(string.Join('\n', contentPreview.Lines.Select(line => line.Text)).Contains("已截断", StringComparison.Ordinal),
            "large arguments keep the explicit truncation marker");
    }

    private static void Layout()
    {
        var snapshot = new ToolCallSnapshot("read_file", """{"path":"src/中文.cs"}""",
            ToolCallStatus.Running, "读取中", "1\tclass 中 { }\nSECRET-BODY", false, 1234);
        var lines = new[] { new TuiLine("tool", "read_file", snapshot) };
        var view = new TuiView("C:/项目", "S1", "model", "运行中", lines, "", 0, 0, null);
        var layout = new TerminalLayout();

        var collapsed = layout.Arrange(view, 80, 30);
        var collapsedText = string.Join('\n', collapsed.Rows.Select(row => row.Text));
        Check(collapsedText.Contains("▸ ", StringComparison.Ordinal) &&
              collapsedText.Contains("读取", StringComparison.Ordinal) &&
              collapsedText.Contains("执行中", StringComparison.Ordinal) &&
              collapsedText.Contains("src/中文.cs", StringComparison.Ordinal), "collapsed tool header facts");
        Check(!collapsedText.Contains("SECRET-BODY", StringComparison.Ordinal), "collapsed tool hides body");

        var compactView = view with { ExpandTools = true };
        var compact = layout.Arrange(compactView, 80, 30);
        var compactText = string.Join('\n', compact.Rows.Select(row => row.Text));
        Check(compactText.Contains("▾ ", StringComparison.Ordinal), "compact tool disclosure marker");
        Check(compactText.Contains("参数", StringComparison.Ordinal) &&
              !compactText.Contains("SECRET-BODY", StringComparison.Ordinal), "compact tool shows section previews only");

        var expandedView = view with { ExpandTools = true, DetailedTools = true };
        var expanded = layout.Arrange(expandedView, 80, 40);
        var expandedText = string.Join('\n', expanded.Rows.Select(row => row.Text));
        Check(expandedText.Contains("≡ ", StringComparison.Ordinal), "detailed tool disclosure marker");
        Check(expandedText.Contains("参数", StringComparison.Ordinal) &&
              expandedText.Contains("内容", StringComparison.Ordinal), "expanded tool sections");
        Check(expandedText.Contains("SECRET-BODY", StringComparison.Ordinal), "expanded tool shows output");
        Check(expanded.Rows.Any(row => row.Ink == Ink.Code || row.Spans?.Any(span => span.Ink != Ink.Tool) == true),
            "expanded code uses semantic syntax spans");

        var failed = new TuiView("C:/项目", "S1", "model", "失败",
            [new TuiLine("tool", "run_command", new ToolCallSnapshot("run_command",
                """{"command":"dotnet build"}""", ToolCallStatus.Failed, "退出码 1",
                "ExitCode: 1\nSTDOUT:\n\nSTDERR:\nerror", true))], "", 0, 0, null,
            ExpandTools: true);
        Check(layout.Arrange(failed, 80, 30).Rows.Any(row => row.Ink == Ink.Error &&
            row.Text.Contains("失败", StringComparison.Ordinal)), "failed tool uses error tone");

        foreach (var width in new[] { 12, 20, 40, 80, 120 })
        {
            foreach (var state in new[] { (Expand: false, Detailed: false), (Expand: true, Detailed: false),
                         (Expand: true, Detailed: true) })
            {
                var frame = layout.Arrange(view with { ExpandTools = state.Expand, DetailedTools = state.Detailed }, width, 32);
                Check(frame.Rows.All(row => TerminalText.Width(row.Text) < width && !row.Text.Any(char.IsControl)),
                    $"tool card stays within width {width}, expand={state.Expand}, detailed={state.Detailed}");
                Check(frame.CursorRow >= -1 && frame.CursorRow < 32 && frame.CursorColumn >= 0 &&
                      frame.CursorColumn < width, $"caret stays inside {width}x32");
            }
        }

        var stream = new TuiLine("tool", "read_file", snapshot);
        var live = new TerminalLayout();
        foreach (var fragment in new[] { "{\"pa", "th\":\"中", "文.cs\"}", "\x1b[3", "1m" })
        {
            var next = fragment.StartsWith('{') ? fragment : stream.Tool!.ArgumentsJson + fragment;
            stream = stream with { Tool = stream.Tool! with { ArgumentsJson = next } };
            var sample = view with { Lines = [stream], ExpandTools = true };
            Check(new TerminalLayout().Arrange(sample, 55, 30).Rows
                .SequenceEqual(live.Arrange(sample, 55, 30).Rows), "streaming tool card equals a fresh card");
        }
    }

    private static void EventProjection()
    {
        var channel = Channel.CreateUnbounded<TuiEvent>();
        var projection = new FumoEventProjection(channel.Writer);
        projection.OnEvent(new SessionEvent.MessageStarted("m", MessageRole.Assistant, null, 1));
        projection.OnEvent(new SessionEvent.BlockStarted("m", 0, MessageBlockKind.ToolCall, "call-1", "read_file"));
        projection.OnEvent(new SessionEvent.ToolCallAppended("m", 0, "call-1", "{\"path\":\"a"));
        projection.OnEvent(new SessionEvent.ToolCallAppended("m", 0, "call-1", ".txt\"}"));
        projection.OnEvent(new SessionEvent.ToolCallStatusChanged("m", 0, "call-1",
            ToolCallStatus.Running, "读取中", 5));

        var messages = Drain(channel.Reader);
        var running = messages.Last(message => message.Tool is not null);
        Eq("{\"path\":\"a.txt\"}", running.Tool!.ArgumentsJson, "streaming event exposes assembled arguments");
        Eq(ToolCallStatus.Running, running.Tool.Status, "streaming event exposes running status");
        Eq<long?>(5L, running.Tool.DurationMs, "streaming event preserves reported duration");

        projection.OnEvent(new SessionEvent.BlockFinished("m", 0,
            new ToolCallBlock("call-1", "read_file", "{\"path\":\"a.txt\"}",
                ToolCallStatus.Completed, "已读取 1 行", "alpha", false, 12)));
        var finished = Drain(channel.Reader).Last(message => message.Tool is not null);
        Eq(ToolCallStatus.Completed, finished.Tool!.Status, "BlockFinished supplies terminal status");
        Eq("alpha", finished.Tool.Output, "BlockFinished supplies exact output");
        Eq<long?>(12L, finished.Tool.DurationMs, "BlockFinished supplies reported duration");
    }

    private static void HistoryOutcomeReplay()
    {
        var call1 = new PureToolCall("tc-fail-plain", "edit_file", """{"path":"a.cs"}""");
        var call2 = new PureToolCall("tc-cancel-plain", "run_command", """{"command":"sleep 10"}""");
        var call3 = new PureToolCall("tc-nonzero", "run_command", """{"command":"dotnet test"}""");
        var events = new KernelEvent[]
        {
            new("message", Message: new PureAgentMessage(PureAgentRole.User, "check history")),
            new("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "", ToolCalls: [call1, call2, call3])),
            // Old persisted events had no ToolIsError on message, only on KernelEvent.Result!
            new("result", Call: call1, Result: new PureToolResult(call1.Id, false, "文件不存在：'a.cs'。")),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "文件不存在：'a.cs'。", ToolCallId: call1.Id)),
            new("result", Call: call2, Result: new PureToolResult(call2.Id, false, "命令已被用户中断。") { Cancelled = true }),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "命令已被用户中断。", ToolCallId: call2.Id)),
            new("result", Call: call3, Result: new PureToolResult(call3.Id, true, "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:") { ExitCode = 1 }),
            new("message", Message: new PureAgentMessage(PureAgentRole.Tool, "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:", ToolCallId: call3.Id)),
        };

        var transcript = ContextRenderer.Transcript(events);
        var entriesJson = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { id = "native_u1", parentId = (string?)null, type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = "check history" } } } },
                new
                {
                    id = "native_" + transcript[1].EntryId,
                    parentId = "native_u1",
                    type = "message",
                    message = new
                    {
                        role = "assistant",
                        content = new object[]
                        {
                            new { type = "toolCall", id = call1.Id, name = call1.Name, arguments = new { path = "a.cs" } },
                            new { type = "toolCall", id = call2.Id, name = call2.Name, arguments = new { command = "sleep 10" } },
                            new { type = "toolCall", id = call3.Id, name = call3.Name, arguments = new { command = "dotnet test" } },
                        }
                    }
                },
                new { id = "native_" + transcript[2].EntryId, parentId = "native_" + transcript[1].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call1.Id, isError = true, content = new object[] { new { type = "text", text = "文件不存在：'a.cs'。" } } } },
                new { id = "native_" + transcript[3].EntryId, parentId = "native_" + transcript[2].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call2.Id, isError = true, cancelled = true, content = new object[] { new { type = "text", text = "命令已被用户中断。" } } } },
                new { id = "native_" + transcript[4].EntryId, parentId = "native_" + transcript[3].EntryId, type = "message", message = new { role = "toolResult", toolCallId = call3.Id, isError = false, content = new object[] { new { type = "text", text = "ExitCode: 1\nSTDOUT:\nfailed test\nSTDERR:" } } } },
            },
            leafId = "native_" + transcript[4].EntryId,
        });
        using var entriesDoc = JsonDocument.Parse(entriesJson);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(entriesDoc.RootElement, replace: true);
        var (lines, _) = FumoEventProjection.ReadHistoryWithSources(history, transcript, sessionFilePath: null);
        var tools = lines.Where(l => l.Tool is not null).Select(l => l.Tool!).ToArray();
        Eq(3, tools.Length, "all three tool calls projected from transcript");
        Eq(ToolCallStatus.Failed, tools[0].Status, "failed tool without <tool_use_error> prefix stays Failed on resume");
        Check(tools[0].IsErrorOutput, "failed tool keeps IsErrorOutput on resume");
        Eq(ToolCallStatus.Cancelled, tools[1].Status, "cancelled tool stays Cancelled on resume");
        Eq(ToolCallStatus.Completed, tools[2].Status, "non-zero exit command stays Completed on resume");
        Check(!tools[2].IsErrorOutput, "non-zero exit command is not marked IsErrorOutput on resume");
    }

    private static void CommandRenderingOverhaul()
    {
        // 1. FUMO RunCommand.Trim() strips trailing newline after empty STDERR:; must still structure ExitCode & STDOUT.
        var trimmedCmd = Project("run_command", """{"command":"dotnet --version"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\n9.0.100\nSTDERR:", false, 320);
        Check(trimmedCmd.Sections.Any(s => s.Title == "ExitCode") &&
              trimmedCmd.Sections.Any(s => s.Title == "STDOUT") &&
              !trimmedCmd.Sections.Any(s => s.Title == "STDERR"),
            "structured command output with empty trimmed STDERR keeps ExitCode+STDOUT and omits empty STDERR");

        // 2. Smart summarization for PowerShell here-strings and preambles.
        var hereArgs = """{"command":"@'\nimport sys\nprint('ok')\n'@ | python - | Select-Object -First 20"}""";
        var hereCard = Project("run_command", hereArgs, ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nok\nSTDERR:", false, 1500);
        Check(hereCard.Target is { Length: > 0 } && !hereCard.Target.StartsWith("@'", StringComparison.Ordinal) &&
              hereCard.Target.Contains("python", StringComparison.Ordinal),
            $"here-string summarizes meaningful pipeline instead of '$ @'' (got [{hereCard.Target}])");

        var varArgs = """{"command":"Set-StrictMode -Version Latest\n$f=\"C:\\Projects\\Fucode\\FuFuCode\\src\\edit.ts\"\nGet-Content $f | Select-Object -First 30"}""";
        var varCard = Project("run_command", varArgs, ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nline1\nSTDERR:", false, 240);
        Check(varCard.Target is { Length: > 0 } && !varCard.Target.StartsWith("$f=", StringComparison.Ordinal) &&
              varCard.Target.Contains("edit.ts", StringComparison.Ordinal),
            $"variable preamble expands short filename in summary (got [{varCard.Target}])");

        Eq("git status", Project("run_command", """{"command":"cd C:\\Projects\\Fucode; git status"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nclean\nSTDERR:", false, 120).Target,
            "semicolon-separated leading cd skips redundant path");
        Eq("dotnet test", Project("run_command", """{"command":"cd \"C:\\Projects\\Fucode\" && dotnet test"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\npassed\nSTDERR:", false, 120).Target,
            "and-chained leading cd skips redundant path");
        Eq("Set-Location C:\\Projects\\Fucode", Project("run_command", """{"command":"Set-Location C:\\Projects\\Fucode"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nSTDERR:", false, 15).Target,
            "standalone cd statement preserves itself as summary");
        Eq("git add a && git commit -m ok", Project("run_command", """{"command":"git add a && git commit -m ok"}""",
            ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nSTDERR:", false, 90).Target,
            "non-cd && command stays intact");

        // 3. Hidden thinking block does not split consecutive collapsed tool calls.
        var mixedLines = new TuiLine[]
        {
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"C:\\Projects\\FuFuCode\\src\\a.cs"}""",
                ToolCallStatus.Completed, null, "line1", false, 18)),
            new("thinking", "hidden reasoning"),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet test"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\npassed\nSTDERR:", false, 3500))
        };
        var layout = new TerminalLayout();
        var groupedFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", mixedLines, "", 0, 0, null,
            ShowThinking: false), 100, 24);
        var groupedText = string.Join('\n', groupedFrame.Rows.Select(r => r.Text));
        Check(groupedText.Contains("╭ ● 工具调用 (2)", StringComparison.Ordinal) &&
              !groupedText.Contains("C:\\Projects\\FuFuCode\\src\\", StringComparison.Ordinal) &&
              groupedText.Contains("a.cs", StringComparison.Ordinal),
            "hidden thinking skips grouping split and full project root is stripped");
        var slowRow = groupedFrame.Rows.First(r => r.Text.Contains("3.5s", StringComparison.Ordinal));
        Check(slowRow.Spans is not null && slowRow.Spans.Any(s => s.Ink == Ink.ToolWarn && s.Text == "3.5s"),
            "slow command duration uses amber ToolWarn accent");

        // 4. Structured info cards: /doctor display-width alignment, /diff red/green, file preview highlighting.
        var docText = FuiDoctor.Format(FuiSettings.Default,
            FuiTerminalDetector.Detect(new Dictionary<string, string?> { ["WT_SESSION"] = "1" }, windows: true, false),
            new FuiTerminalRuntimeState(120, 40, 65001, 65001, "UTF-8", true, true, "支持", TuiTheme.Resolve("dark"), "data"),
            new Dictionary<string, string?>());
        var docLines = docText.Split('\n');
        var termLine = docLines.First(l => l.StartsWith("终端  ", StringComparison.Ordinal));
        var shellLine = docLines.First(l => l.StartsWith("shell  ", StringComparison.Ordinal));
        var termGap = termLine.IndexOf("  ", StringComparison.Ordinal);
        var shellGap = shellLine.IndexOf("  ", StringComparison.Ordinal);
        var termPrefixLen = termLine.Length - termLine.Substring(termGap).TrimStart().Length;
        var shellPrefixLen = shellLine.Length - shellLine.Substring(shellGap).TrimStart().Length;
        Eq(TerminalText.Width(termLine.Substring(0, termPrefixLen)),
           TerminalText.Width(shellLine.Substring(0, shellPrefixLen)),
           "FuiDoctor aligns CJK and ASCII labels to the exact same display column");

        var diffInfo = new TuiLine("info", "src/a.cs · +1 -1\n@@ -1,2 +1,2 @@\n-old\n+new\n unchanged");
        var diffFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", [diffInfo], "", 0, 0, null), 80, 20);
        Check(diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffAdded && s.Text.Contains("+new"))) &&
              diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffRemoved && s.Text.Contains("-old"))),
            "/diff structured info renders colored DiffAdded/DiffRemoved spans");

        // 5. Sidebar wrap avoids orphan closing paren on its own line.
        var panel = new FuiSidePanelView("plan", false, false, 0.25, 0,
            [new FuiSidePanelTab("plan", "", "计划")],
            [new ScreenRow("· 6. 步骤 6: 提取 DeepSeek Harness 工具定义 (node_modules 源码)", Ink.ToolTarget)],
            "", FuiSidePanelSide.Right, TimelineExpanded: false);
        var panelFrame = layout.Arrange(new TuiView(@"C:\Projects\FuFuCode", "S", "M", "就绪", [], "", 0, 0, null, RightPanel: panel), 110, 20);
        Check(!panelFrame.Rows.Any(r => r.Text.Trim() is ")" or "）"),
            "sidebar wrap prevents lonely closing paren orphan line");
    }

    private static void SubagentNotificationCards()
    {
        const string screenshotNotification = """
            <subagent_notification jobId="f173b0ee9f464b8f" agent="general" workspace="shared_rw" turn="1" status="completed">
            [子代理 general · shared_rw · Provision isolated .NET SDK]
            jobId: f173b0ee9f464b8f
            status: completed
            model: codex/gpt-6.2-sol
            tools: 8 (cmd=8) · 318250 ms · tokens in=158285 cached=122752 out=4974 total=163259

            C:\Users\test\AppData\Local\Temp\dotnet-sdk-11.0.101-win-x64\sdk\dotnet.exe

            The official Windows x64 ZIP from Microsoft Builds matched the supplied SHA512 before extraction.
            </subagent_notification>
            """;

        // 1. Live wakeup events project into a single collapsible tool card, NEVER a "user" message.
        var channel = Channel.CreateUnbounded<TuiEvent>();
        var projection = new FumoEventProjection(channel.Writer);
        projection.OnEvent(new SessionEvent.MessageStarted("wake-1", MessageRole.User, null, 1));
        projection.OnEvent(new SessionEvent.TextAppended("wake-1", 0, screenshotNotification));
        projection.OnEvent(new SessionEvent.MessageFinished("wake-1",
            new ChatMessage("wake-1", MessageRole.User, null, [new TextBlock(screenshotNotification)], null, true), null));

        var liveMessages = Drain(channel.Reader);
        Check(liveMessages.Count >= 1 && liveMessages.All(m => m.Kind == "tool" && m.Tool is not null),
            "live <subagent_notification> emits only tool card events and never impersonates user input");
        var liveCardMsg = liveMessages[^1];
        Eq("wake-1:0", liveCardMsg.Id, "subagent notification reuses stable row key across TextAppended and MessageFinished");
        Eq(SubagentNotificationParser.SubagentToolName, liveCardMsg.Tool!.Name, "tool snapshot name");
        Eq(ToolCallStatus.Completed, liveCardMsg.Tool.Status, "completed status");
        Eq<long?>(318250L, liveCardMsg.Tool.DurationMs, "parsed duration from tools line");

        var view = ToolCallProjection.Project(liveCardMsg.Tool);
        Eq(ToolCardKind.SubagentResult, view.Kind, "classifies as SubagentResult");
        Eq("子代理结果", view.Verb, "verb is 子代理结果");
        Eq("general · Provision isolated .NET SDK", view.Target, "target combines agent and description");
        Check(view.Stats.Contains("8 工具"), "stats include tool count");
        Check(view.Stats.Contains("163.3k tok"), "stats include compact token total");
        Check(view.Stats.Contains("耗时 5 min 18 s"), "stats include formatted duration");
        Check(view.Sections.Any(s => s.Title == "元信息" &&
            s.Lines.Any(l => l.Text.Contains("codex/gpt-6.2-sol", StringComparison.Ordinal) &&
                             l.Text.Contains("shared_rw", StringComparison.Ordinal) &&
                             l.Text.Contains("f173b0ee9f464b8f", StringComparison.Ordinal))),
            "metadata section summarizes model, workspace, and jobId");
        var reportSection = view.Sections.FirstOrDefault(s => s.Title == "结果");
        Check(reportSection is not null && reportSection.Markdown &&
              reportSection.Lines.Any(l => l.Text.Contains("official Windows x64 ZIP", StringComparison.Ordinal)) &&
              !reportSection.Lines.Any(l => l.Text.Contains("<subagent_notification", StringComparison.Ordinal)),
            "report section is Markdown and strips XML wrapper and metadata header lines");

        // 2. Default collapsed layout hides body and renders as tool card (no blue user bar);
        //    compact/detailed expand cleanly.
        var layout = new TerminalLayout();
        var subLine = new TuiLine("tool", liveCardMsg.Text, liveCardMsg.Tool);
        var collapsedFrame = layout.Arrange(
            new TuiView(@"C:\Projects\Fucode", "S", "M", "就绪", [subLine], "", 0, 0, null, ExpandTools: false),
            120, 20);
        var collapsedText = string.Join('\n', collapsedFrame.Rows.Select(r => r.Text));
        Check(collapsedText.Contains("▸ ✓ 子代理结果", StringComparison.Ordinal) &&
              collapsedText.Contains("Provision isolated .NET SDK", StringComparison.Ordinal) &&
              !collapsedText.Contains("<subagent_notification", StringComparison.Ordinal) &&
              !collapsedText.Contains("official Windows x64 ZIP", StringComparison.Ordinal) &&
              !collapsedText.Contains("▌ ", StringComparison.Ordinal),
            "default collapsed subagent result renders 1 concise tool row without leaking body or user rail");

        var compactFrame = layout.Arrange(
            new TuiView(@"C:\Projects\Fucode", "S", "M", "就绪", [subLine], "", 0, 0, null, ExpandTools: true, DetailedTools: false),
            120, 24);
        var compactText = string.Join('\n', compactFrame.Rows.Select(r => r.Text));
        Check(compactText.Contains("元信息", StringComparison.Ordinal) &&
              compactText.Contains("结果", StringComparison.Ordinal) &&
              compactText.Contains("再点查看详情", StringComparison.Ordinal),
            "compact expanded subagent card previews metadata and report with drill-down footer");

        var detailedFrame = layout.Arrange(
            new TuiView(@"C:\Projects\Fucode", "S", "M", "就绪", [subLine], "", 0, 0, null, ExpandTools: true, DetailedTools: true),
            120, 28);
        var detailedText = string.Join('\n', detailedFrame.Rows.Select(r => r.Text));
        Check(detailedText.Contains("├── 元信息", StringComparison.Ordinal) &&
              detailedText.Contains("├── 结果", StringComparison.Ordinal) &&
              detailedText.Contains("official Windows x64 ZIP", StringComparison.Ordinal) &&
              detailedText.Contains("点击折叠", StringComparison.Ordinal),
            "detailed expanded subagent card shows full metadata, markdown report, and collapse footer");

        // 3. History replay splits coalesced multi-notifications, handles failed/stopped + patch + background command,
        //    and leaves normal human text mentioning <subagent_notification> inline as a normal "user" line.
        const string coalescedHistory = """
            <subagent_notification jobId="job-fail" agent="coder" workspace="worktree" turn="2" status="failed">
            [子代理 coder · worktree · Fix parser bug]
            jobId: job-fail
            status: failed
            turn: 2
            changedFiles: src/Parser.cs
            tools: 3 (edit=1, cmd=2) · 4200 ms · tokens in=5000 out=800 total=5800
            error: Build exited with code 1

            Build failed on line 42.

            <patch>
            --- a/src/Parser.cs
            +++ b/src/Parser.cs
            @@ -1,1 +1,1 @@
            -old
            +new
            </patch>
            </subagent_notification>

            <subagent_notification jobId="job-stop" agent="explore" workspace="read_only" turn="1" status="stopped">
            [子代理 explore · read_only · Scan repo]
            jobId: job-stop
            status: stopped
            tools: 1 · 900 ms
            </subagent_notification>
            """;
        const string bgCommandNote = """
            <background_command_completed command="dotnet test -c Release" success="true">
            ExitCode: 0
            STDOUT:
            Passed!
            STDERR:
            </background_command_completed>
            """;
        const string humanInlineMention = "为什么 <subagent_notification> 会出现？";

        var responseJson = JsonSerializer.Serialize(new
        {
            entries = new object[]
            {
                new { id = "e1", parentId = (string?)null, type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = coalescedHistory } } } },
                new { id = "e2", parentId = "e1", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = bgCommandNote } } } },
                new { id = "e3", parentId = "e2", type = "message", message = new { role = "user", content = new object[] { new { type = "text", text = humanInlineMention } } } },
            },
            leafId = "e3"
        });
        using var entriesDoc = JsonDocument.Parse(responseJson);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(entriesDoc.RootElement, replace: true);
        var (replayedLines, replayedSources) = FumoEventProjection.ReadHistoryWithSources(history, nativeHistory: null, sessionFilePath: null);

        Eq(4, replayedLines.Count, "coalesced 2 subagent notifications + 1 bg command + 1 human line = 4 lines");
        Eq(4, replayedSources.Count, "replayed sources stay 1:1 with lines");
        Eq("tool", replayedLines[0].Kind, "failed subagent history entry becomes tool card");
        var failedCard = ToolCallProjection.Project(replayedLines[0].Tool!);
        Eq(ToolCallStatus.Failed, failedCard.Status, "failed subagent status");
        Check(failedCard.IsError, "failed subagent marks IsError");
        Check(failedCard.Stats.Contains("改 1 文件") && failedCard.Stats.Contains("第 2 轮"), "failed subagent stats include changed files & turn");
        Check(failedCard.Sections.Any(s => s.Title == "错误" && s.Lines.Any(l => l.Text.Contains("Build exited", StringComparison.Ordinal))),
            "failed subagent extracts error section");
        Check(failedCard.Sections.Any(s => s.Title == "补丁" && s.Lines.Any(l => l.Language == "diff")),
            "subagent card extracts <patch> into diff-highlighted section");

        Eq("tool", replayedLines[1].Kind, "stopped subagent history entry becomes tool card");
        var stoppedCard = ToolCallProjection.Project(replayedLines[1].Tool!);
        Eq(ToolCallStatus.Cancelled, stoppedCard.Status, "stopped subagent maps to Cancelled");
        Eq("已停止", stoppedCard.StatusLabel, "stopped subagent displays 已停止 label");

        Eq("tool", replayedLines[2].Kind, "background_command_completed becomes tool card");
        var bgCard = ToolCallProjection.Project(replayedLines[2].Tool!);
        Eq(ToolCardKind.BackgroundCommand, bgCard.Kind, "background command classifies as BackgroundCommand");
        Eq("后台命令", bgCard.Verb, "background command verb is 后台命令");
        Check(bgCard.Target is not null && bgCard.Target.Contains("dotnet test", StringComparison.Ordinal),
            "background command target keeps command summary");

        Eq("user", replayedLines[3].Kind, "normal human text mentioning <subagent_notification> inline stays user line");
        Eq(humanInlineMention, replayedLines[3].Text, "human prose preserved verbatim");

        // 4. Chunked streaming prefix never flashes raw XML as "user".
        var streamCh = Channel.CreateUnbounded<TuiEvent>();
        var streamProj = new FumoEventProjection(streamCh.Writer);
        streamProj.OnEvent(new SessionEvent.MessageStarted("chunk-1", MessageRole.User, null, 1));
        streamProj.OnEvent(new SessionEvent.TextAppended("chunk-1", 0, "<subagent_notification jobId=\"c1\" agent=\"explore\" workspace=\"ro\" turn=\"1\" status=\"completed\">\n"));
        Eq(0, Drain(streamCh.Reader).Count, "incomplete opening <subagent_notification> chunk is buffered without flashing user row");
        streamProj.OnEvent(new SessionEvent.TextAppended("chunk-1", 0, "done\n</subagent_notification>"));
        var chunked = Drain(streamCh.Reader);
        Eq(1, chunked.Count, "closing tag flushes collapsible tool card");
        Eq("tool", chunked[0].Kind, "chunked notification emits tool card");

        // 5. Core helper detects both notification tags cleanly.
        Check(NativeCSharpChatSession.IsBackgroundNotificationNote(screenshotNotification), "Core identifies <subagent_notification>");
        Check(NativeCSharpChatSession.IsBackgroundNotificationNote(bgCommandNote), "Core identifies <background_command_completed>");
        Check(!NativeCSharpChatSession.IsBackgroundNotificationNote(humanInlineMention), "Core ignores inline mention in human prompt");
    }

    private static ToolCardView Project(string name, string arguments, ToolCallStatus? status,
        string? output, bool? isError, long? duration = null, string? statusText = null) =>
        ToolCallProjection.Project(new ToolCallSnapshot(name, arguments, status, statusText,
            output, isError ?? false, duration));

    private static List<TuiEvent.Message> Drain(ChannelReader<TuiEvent> reader)
    {
        var messages = new List<TuiEvent.Message>();
        while (reader.TryRead(out var item))
            if (item is TuiEvent.Message message) messages.Add(message);
        return messages;
    }

    private static string AllToolText(ToolCardView card) =>
        string.Join('\n', card.Sections.SelectMany(section => section.Lines.Select(line => line.Text))
            .Prepend(card.Target ?? ""));

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{context}: expected [{expected}], got [{actual}]");
    }

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new Exception(context);
    }
}
