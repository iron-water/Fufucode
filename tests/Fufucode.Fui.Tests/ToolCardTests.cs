using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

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
        CommandRenderingOverhaul();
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
        projection.OnEvent(null, new SessionEvent.MessageStarted("m", MessageRole.Assistant, null, 1));
        projection.OnEvent(null, new SessionEvent.BlockStarted("m", 0, MessageBlockKind.ToolCall, "call-1", "read_file"));
        projection.OnEvent(null, new SessionEvent.ToolCallAppended("m", 0, "call-1", "{\"path\":\"a"));
        projection.OnEvent(null, new SessionEvent.ToolCallAppended("m", 0, "call-1", ".txt\"}"));
        projection.OnEvent(null, new SessionEvent.ToolCallStatusChanged("m", 0, "call-1",
            ToolCallStatus.Running, "读取中", 5));

        var messages = Drain(channel.Reader);
        var running = messages.Last(message => message.Tool is not null);
        Eq("{\"path\":\"a.txt\"}", running.Tool!.ArgumentsJson, "streaming event exposes assembled arguments");
        Eq(ToolCallStatus.Running, running.Tool.Status, "streaming event exposes running status");
        Eq<long?>(5L, running.Tool.DurationMs, "streaming event preserves reported duration");

        projection.OnEvent(null, new SessionEvent.BlockFinished("m", 0,
            new ToolCallBlock("call-1", "read_file", "{\"path\":\"a.txt\"}",
                ToolCallStatus.Completed, "已读取 1 行", "alpha", false, 12)));
        var finished = Drain(channel.Reader).Last(message => message.Tool is not null);
        Eq(ToolCallStatus.Completed, finished.Tool!.Status, "BlockFinished supplies terminal status");
        Eq("alpha", finished.Tool.Output, "BlockFinished supplies exact output");
        Eq<long?>(12L, finished.Tool.DurationMs, "BlockFinished supplies reported duration");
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

        var varArgs = """{"command":"Set-StrictMode -Version Latest\n$f=\"C:\\Projects\\Fucode\\Fufucode\\src\\edit.ts\"\nGet-Content $f | Select-Object -First 30"}""";
        var varCard = Project("run_command", varArgs, ToolCallStatus.Completed, "ExitCode: 0\nSTDOUT:\nline1\nSTDERR:", false, 240);
        Check(varCard.Target is { Length: > 0 } && !varCard.Target.StartsWith("$f=", StringComparison.Ordinal) &&
              varCard.Target.Contains("edit.ts", StringComparison.Ordinal),
            $"variable preamble expands short filename in summary (got [{varCard.Target}])");

        // 3. Hidden thinking block does not split consecutive collapsed tool calls.
        var mixedLines = new TuiLine[]
        {
            new("tool", "read_file", new ToolCallSnapshot("read_file", """{"path":"C:\\Projects\\Fufucode\\src\\a.cs"}""",
                ToolCallStatus.Completed, null, "line1", false, 18)),
            new("thinking", "hidden reasoning"),
            new("tool", "run_command", new ToolCallSnapshot("run_command", """{"command":"dotnet test"}""",
                ToolCallStatus.Completed, null, "ExitCode: 0\nSTDOUT:\npassed\nSTDERR:", false, 3500))
        };
        var layout = new TerminalLayout();
        var groupedFrame = layout.Arrange(new TuiView(@"C:\Projects\Fufucode", "S", "M", "就绪", mixedLines, "", 0, 0, null,
            ShowThinking: false), 100, 24);
        var groupedText = string.Join('\n', groupedFrame.Rows.Select(r => r.Text));
        Check(groupedText.Contains("╭── ● 工具调用 (2)", StringComparison.Ordinal) &&
              !groupedText.Contains("C:\\Projects\\Fufucode\\src\\", StringComparison.Ordinal) &&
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
        var diffFrame = layout.Arrange(new TuiView(@"C:\Projects\Fufucode", "S", "M", "就绪", [diffInfo], "", 0, 0, null), 80, 20);
        Check(diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffAdded && s.Text.Contains("+new"))) &&
              diffFrame.Rows.Any(r => r.Spans is not null && r.Spans.Any(s => s.Ink == Ink.DiffRemoved && s.Text.Contains("-old"))),
            "/diff structured info renders colored DiffAdded/DiffRemoved spans");

        // 5. Sidebar wrap avoids orphan closing paren on its own line.
        var panel = new FuiSidePanelView("plan", false, false, 0.25, 0,
            [new FuiSidePanelTab("plan", "", "计划")],
            [new ScreenRow("· 6. 步骤 6: 提取 DeepSeek Harness 工具定义 (node_modules 源码)", Ink.ToolTarget)],
            "", FuiSidePanelSide.Right, TimelineExpanded: false);
        var panelFrame = layout.Arrange(new TuiView(@"C:\Projects\Fufucode", "S", "M", "就绪", [], "", 0, 0, null, RightPanel: panel), 110, 20);
        Check(!panelFrame.Rows.Any(r => r.Text.Trim() is ")" or "）"),
            "sidebar wrap prevents lonely closing paren orphan line");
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
