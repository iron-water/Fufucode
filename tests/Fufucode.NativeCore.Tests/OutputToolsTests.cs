using System.Reflection;
using System.Text;
using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Security;
using Fufucode.Core.Shell;

namespace Fufucode.NativeCore.Tests;

/// <summary>
/// 输出侧与其他工具回归测试：
/// - CapabilityDescriptor.MaxResultChars 与 NativeAgentLoop.PruneToolResult（代理对安全、null sequence、recall 回读）
/// - write_file（无 BOM UTF-8、防双 BOM、CRLF/LF 与非 UTF-8 编码保持、overwrite diff、append、多文件 files[] 批写、符号链接保持、取消 .json 强拒、设备名拒绝）
/// - edit_file（去读前守卫、无限 edits[]/多文件 files[]、start_line/end_line 范围与纯行号替换、regex 正则、3 阶模糊容错与缩进自适应、非 UTF-8/符号链接/混合 EOL、行号前缀诊断）
/// - run_command（动态 40K stdout/stderr 池化、尾部优先、超长单行非空切片、InvocationDeadline 超时保留部分输出、TryReadExitCode 横幅兼容）
/// - escalate + justification + prefix_rule（CommandPrefixGrants 词元/大小写/复合命令/解释器防护、会话复用、审批载荷透出）
/// - read_file 图片 / update_plan / recall / workspace / kernel / script / mcp / skill
/// </summary>
internal static class OutputToolsTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("output-tools");
        try
        {
            await TestPerToolResultLimitsAndPruneAsync(checks, root);
            await TestWriteFileAsync(checks, root);
            await TestEditFileAsync(checks, root);
            await TestWriteAndEditAdvancedAsync(checks, root);
            await TestRunCommandAsync(checks, root);
            await TestPrefixRuleAndApprovalAsync(checks, root);
            await TestOtherToolsAsync(checks, root);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private static async Task TestPerToolResultLimitsAndPruneAsync(Checks checks, string root)
    {
        checks.Equal(100 * 1024, ProductionToolDispatcher.Describe("write_file").MaxResultChars, "write_file declares 100K MaxResultChars");
        checks.Equal(100 * 1024, ProductionToolDispatcher.Describe("edit_file").MaxResultChars, "edit_file declares 100K MaxResultChars");
        checks.Equal(48 * 1024, ProductionToolDispatcher.Describe("run_command").MaxResultChars, "run_command declares MaxResultChars");
        checks.Equal(8 * 1024, ProductionToolDispatcher.Describe("update_plan").MaxResultChars, "update_plan declares MaxResultChars");

        var text = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"row-{i:D3}-" + new string('x', 20)));
        var withSeq = NativeAgentLoop.PruneForTest(text, maxChars: 800, sequence: 42);
        checks.Check(withSeq.Contains("recall from=42 to=42", StringComparison.Ordinal) && withSeq.Length < text.Length,
            "PruneToolResult honors per-tool maxChars and emits recall sequence");

        var withoutSeq = NativeAgentLoop.PruneForTest(text, maxChars: 800, sequence: null);
        checks.Check(!withoutSeq.Contains("recall from= ", StringComparison.Ordinal) &&
                     !withoutSeq.Contains("recall from= to=", StringComparison.Ordinal),
            "PruneToolResult omits bogus empty recall pointer when sequence is null");

        var emojis = string.Concat(Enumerable.Repeat("😀", 400)); // 800 UTF-16 chars, every boundary is a surrogate pair
        var prunedEmoji = NativeAgentLoop.PruneForTest(emojis, maxChars: 201, sequence: 7);
        checks.Check(!HasUnpairedSurrogate(prunedEmoji), "PruneToolResult never splits UTF-16 surrogate pairs");

        // End-to-end: NativeAgentLoop prunes according to descriptor.MaxResultChars while event log preserves full text for recall.
        var log = new KernelEventLog();
        var fullPayload = "HEAD-MARKER\n" + string.Join('\n', Enumerable.Range(1, 120).Select(i => $"mid-{i:D3}-abcdefghij")) + "\nTAIL-MARKER";
        var model = new ScriptedModel([new("t1", "verbose_tool", "{}")]);
        var dispatcher = new InlineDispatcher((_, _) => Task.FromResult(new PureToolResult("t1", true, fullPayload)));
        var history = new List<PureAgentMessage> { new(PureAgentRole.User, "go") };
        var descriptor = new CapabilityDescriptor(new("verbose_tool", "", "{}"), ToolEffect.Read) { MaxResultChars = 300 };
        await new NativeAgentLoop(model, dispatcher).ExecuteLoopAsync(history, ["verbose_tool"], "offline", new LoopOptions
        {
            Describe = _ => descriptor,
            RecordEvent = e => log.Append(e).Sequence,
        });
        var toolMsg = history.Single(m => m.Role == PureAgentRole.Tool).Content;
        var match = System.Text.RegularExpressions.Regex.Match(toolMsg, @"recall from=(\d+) to=(\d+)");
        checks.Check(match.Success && toolMsg.Contains("HEAD-MARKER") && toolMsg.Contains("TAIL-MARKER") && !toolMsg.Contains("mid-060"),
            "NativeAgentLoop applies tool MaxResultChars with recall pointer");
        var seq = int.Parse(match.Groups[1].Value);
        var ws = Directory.CreateDirectory(Path.Combine(root, "prune-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "prune-data")).FullName;
        var recall = new WorkspaceTimeline(new(ws, data), log).Tools().Single(t => t.Descriptor.Name == "recall");
        var recalled = await recall.Execute(new("rc1", "recall", JsonSerializer.Serialize(new { from = seq, to = seq })), default);
        checks.Check(recalled.Success && recalled.Content.Contains("mid-060-abcdefghij"),
            "recall recovers full unpruned tool output from event log");
    }

    private static async Task TestWriteFileAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "write-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        var created = await Call(d, "write_file", new { path = "fresh.sh", content = "#!/bin/sh\necho ok\n" });
        checks.Check(created.Success && created.Content.Contains("新建") && created.Content.Contains("2 行"),
            "write_file reports create and accurate line count: " + created.Content);
        var freshBytes = await File.ReadAllBytesAsync(Path.Combine(ws, "fresh.sh"));
        checks.Check(!(freshBytes.Length >= 3 && freshBytes[0] == 0xEF && freshBytes[1] == 0xBB && freshBytes[2] == 0xBF),
            "write_file creates new files as UTF-8 without BOM");

        // Overwrite preserves UTF-8 BOM
        var bomPath = Path.Combine(ws, "with-bom.txt");
        await File.WriteAllTextAsync(bomPath, "old", new UTF8Encoding(true));
        var overBom = await Call(d, "write_file", new { path = "with-bom.txt", content = "a\nb\nc" });
        checks.Check(overBom.Success && overBom.Content.Contains("覆盖") && overBom.Content.Contains("原 1 行 → 3 行"),
            "write_file reports overwrite line delta: " + overBom.Content);
        var overBomBytes = await File.ReadAllBytesAsync(bomPath);
        checks.Check(overBomBytes is [0xEF, 0xBB, 0xBF, ..], "write_file preserves existing UTF-8 BOM");

        // Overwrite preserves UTF-32 LE BOM (not misidentified as UTF-16 LE!)
        var utf32Path = Path.Combine(ws, "utf32le.txt");
        await File.WriteAllTextAsync(utf32Path, "hello", new UTF32Encoding(false, true));
        var over32 = await Call(d, "write_file", new { path = "utf32le.txt", content = "世界" });
        checks.Check(over32.Success, "write_file overwrites UTF-32 LE file");
        var over32Bytes = await File.ReadAllBytesAsync(utf32Path);
        checks.Check(over32Bytes is [0xFF, 0xFE, 0x00, 0x00, ..], "write_file preserves 4-byte UTF-32 LE BOM");
        checks.Equal("世界", new UTF32Encoding(false, true).GetString(over32Bytes, 4, over32Bytes.Length - 4),
            "UTF-32 LE content decoded cleanly");

        // Unconstrained .json/.jsonc write + overwrite diff preview + real byte count + CRLF/BOM preservation + anti-double-BOM
        var badJsonc = await Call(d, "write_file", new { path = "settings.jsonc", content = "{ // template {{VAL}}\n \"a\": [ }" });
        checks.Check(badJsonc.Success, "write_file does not block non-standard .json/.jsonc syntax");
        var goodJsonc = await Call(d, "write_file", new { path = "settings.jsonc", content = "{ // ok\n \"a\": 1,\n}" });
        checks.Check(goodJsonc.Success && goodJsonc.Content.Contains("字节") && goodJsonc.Content.Contains("@@ 第 "),
            "write_file reports real byte count and overwrite diff: " + goodJsonc.Content);

        // CRLF preservation + anti-double-BOM on overwrite
        var crlfBomPath = Path.Combine(ws, "win-bom.txt");
        await File.WriteAllBytesAsync(crlfBomPath, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("alpha\r\nbeta\r\n")]);
        var crlfBomRes = await Call(d, "write_file", new { path = "win-bom.txt", content = "\uFEFFalpha\nBETA\n" });
        checks.Check(crlfBomRes.Success && crlfBomRes.Content.Contains("保留原") && crlfBomRes.Content.Contains("CRLF"),
            "write_file reports preserved BOM/CRLF conventions: " + crlfBomRes.Content);
        var crlfBomBytes = await File.ReadAllBytesAsync(crlfBomPath);
        checks.Check(crlfBomBytes is [0xEF, 0xBB, 0xBF, ..] &&
                     !(crlfBomBytes.Length >= 6 && crlfBomBytes[3] == 0xEF && crlfBomBytes[4] == 0xBB && crlfBomBytes[5] == 0xBF),
            "write_file strips duplicate U+FEFF so UTF-8 BOM is never doubled");
        checks.Equal("alpha\r\nBETA\r\n", Encoding.UTF8.GetString(crlfBomBytes, 3, crlfBomBytes.Length - 3),
            "write_file preserves existing CRLF line endings when content uses LF");

        // append: true preserves CRLF and does not inject second BOM
        var appRes = await Call(d, "write_file", new { path = "win-bom.txt", content = "\uFEFFgamma\n", append = true });
        checks.Check(appRes.Success && appRes.Content.Contains("追加"), "write_file append succeeds: " + appRes.Content);
        var appBytes = await File.ReadAllBytesAsync(crlfBomPath);
        checks.Equal("alpha\r\nBETA\r\ngamma\r\n", Encoding.UTF8.GetString(appBytes, 3, appBytes.Length - 3),
            "write_file append keeps CRLF and single BOM");

        // Whitespace path, wrong type, directory target
        checks.Check(!(await Call(d, "write_file", new { path = "   ", content = "x" })).Success, "write_file rejects whitespace path");
        checks.Check(!(await Call(d, "write_file", new { path = 42, content = "x" })).Success, "write_file rejects non-string path");
        Directory.CreateDirectory(Path.Combine(ws, "folder"));
        var dirRes = await Call(d, "write_file", new { path = "folder", content = "x" });
        checks.Check(!dirRes.Success && dirRes.Content.Contains("目录"), "write_file rejects directory target");
    }

    private static async Task TestEditFileAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "edit-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        var desc = ProductionToolDispatcher.Describe("edit_file").Definition.Description;
        checks.Check(desc.Contains("行号\\t", StringComparison.Ordinal), "edit_file description warns against read_file line prefixes");

        // Line-number prefix failure mode (§3)
        var target = Path.Combine(ws, "sample.cs");
        await File.WriteAllTextAsync(target, "line one\n    line two\n    line three\nline four\n");
        var paged = await Call(d, "read_file", new { path = "sample.cs", offset = 2, limit = 2 });
        checks.Check(paged.Success && paged.Content.Contains("2\t    line two"), "fixture read_file paged returns N\\t prefix");
        var linesOnlyPrefix = "2\t    line two\n3\t    line three";
        var withPrefix = await Call(d, "edit_file", new { path = "sample.cs", old_string = linesOnlyPrefix, new_string = "    LINE TWO\n    LINE THREE" });
        checks.Check(!withPrefix.Success && withPrefix.Content.Contains("未找到匹配") && withPrefix.Content.Contains("行号\\t"),
            "edit_file detects read_file line-number prefix copy: " + withPrefix.Content);
        var withFooter = await Call(d, "edit_file", new { path = "sample.cs", old_string = paged.Content, new_string = "    LINE TWO\n    LINE THREE" });
        checks.Check(!withFooter.Success && withFooter.Content.Contains("行号\\t") && withFooter.Content.Contains("续读提示"),
            "edit_file detects read_file full paged copy including continuation footer: " + withFooter.Content);

        // Uniform indentation shift matches cleanly and re-indents new_string; uneven mismatch hints near line
        var shiftTarget = Path.Combine(ws, "indent.cs");
        await File.WriteAllTextAsync(shiftTarget, "line one\n    line two\n    line three\nline four\n");
        var uniformShift = await Call(d, "edit_file", new { path = "indent.cs", old_string = "  line two\n  line three", new_string = "  LINE TWO\n  LINE THREE" });
        checks.Check(uniformShift.Success && (await File.ReadAllTextAsync(shiftTarget)).Contains("    LINE TWO\n    LINE THREE"),
            "edit_file uniform indent shift adapts replacement indentation cleanly: " + uniformShift.Content);
        var unevenIndent = await Call(d, "edit_file", new { path = "sample.cs", old_string = "  line two\n      line three", new_string = "x" });
        checks.Check(!unevenIndent.Success && unevenIndent.Content.Contains("第 2 行附近"),
            "edit_file hints line number on uneven indentation mismatch: " + unevenIndent.Content);

        // Single-line old_string + multi-line new_string on uniform CRLF file
        var crlfFile = Path.Combine(ws, "crlf.txt");
        await File.WriteAllTextAsync(crlfFile, "alpha\r\nbeta\r\ngamma\r\n");
        var crlfEdit = await Call(d, "edit_file", new { path = "crlf.txt", old_string = "beta", new_string = "beta1\nbeta2" });
        checks.Check(crlfEdit.Success, "single-line to multi-line CRLF edit succeeds");
        checks.Equal("alpha\r\nbeta1\r\nbeta2\r\ngamma\r\n", await File.ReadAllTextAsync(crlfFile),
            "single-line to multi-line edit preserves uniform CRLF without injecting bare LF");

        // Same for batch edit
        var crlfBatch = await Call(d, "edit_file", new
        {
            path = "crlf.txt",
            edits = new[] { new { old_string = "gamma", new_string = "g1\ng2" } }
        });
        checks.Check(crlfBatch.Success && (await File.ReadAllTextAsync(crlfFile)).EndsWith("g1\r\ng2\r\n", StringComparison.Ordinal),
            "batch single-line to multi-line edit preserves CRLF");

        // Both old_string and edits rejected; null edits allowed
        var both = await Call(d, "edit_file", new
        {
            path = "sample.cs",
            old_string = "line one",
            new_string = "LINE ONE",
            edits = new[] { new { old_string = "line four", new_string = "LINE FOUR" } }
        });
        checks.Check(!both.Success && both.Content.Contains("不能同时提供"), "edit_file rejects old_string + edits together");
        var nullEdits = await d.DispatchAsync(new("ne1", "edit_file",
            """{"path":"sample.cs","old_string":"line one","new_string":"LINE ONE","edits":null}"""));
        checks.Check(nullEdits.Success, "edit_file treats explicit null edits as omitted");

        // Long unchanged context trimmed in preview + long single line capped + surrogate safe
        var ctxFile = Path.Combine(ws, "ctx.txt");
        var ctxLines = Enumerable.Range(1, 15).Select(i => $"ctx-{i}").ToArray();
        await File.WriteAllTextAsync(ctxFile, string.Join('\n', ctxLines) + "\n");
        var oldBlock = string.Join('\n', ctxLines.Skip(1).Take(10)); // lines 2..11
        var newBlock = oldBlock.Replace("ctx-10", "CHANGED-10");
        var ctxRes = await Call(d, "edit_file", new { path = "ctx.txt", old_string = oldBlock, new_string = newBlock });
        checks.Check(ctxRes.Success && ctxRes.Content.Contains("- ctx-10") && ctxRes.Content.Contains("+ CHANGED-10") &&
                     ctxRes.Content.Contains("第 10 行附近") && !ctxRes.Content.Contains("ctx-2"),
            "BuildEditPreview trims leading unchanged context lines so actual change is shown: " + ctxRes.Content);

        var miniFile = Path.Combine(ws, "mini.js");
        var longEmojiLine = string.Concat(Enumerable.Repeat("😀", 1500));
        await File.WriteAllTextAsync(miniFile, "const a='" + longEmojiLine + "';");
        var miniRes = await Call(d, "edit_file", new { path = "mini.js", old_string = "const a='" + longEmojiLine, new_string = "const b='" + longEmojiLine });
        checks.Check(miniRes.Success && miniRes.Content.Length < 4600 && miniRes.Content.Contains("字符]") && !HasUnpairedSurrogate(miniRes.Content),
            "BuildEditPreview caps ultra-long line without splitting surrogate pairs");

        // Batch > 20 edits succeeds with full previews (no 20-item or Take(3) cutoff)
        var manyFile = Path.Combine(ws, "many.txt");
        await File.WriteAllTextAsync(manyFile, string.Join('\n', Enumerable.Range(1, 25).Select(i => $"key_{i:D2}")) + "\n");
        var manyRes = await Call(d, "edit_file", new
        {
            path = "many.txt",
            edits = Enumerable.Range(1, 25).Select(i => new { old_string = $"key_{i:D2}", new_string = $"val_{i:D2}" }).ToArray()
        });
        checks.Check(manyRes.Success && !manyRes.Content.Contains("已省略预览") &&
                     manyRes.Content.Contains("25 条编辑") && manyRes.Content.Contains("+ val_25"),
            "batch > 20 edits succeeds without 20-item or 3-hunk preview cap: " + manyRes.Content);

        var sameLineFile = Path.Combine(ws, "sameline.txt");
        await File.WriteAllTextAsync(sameLineFile, "x y x y x\n");
        var sameLineRes = await Call(d, "edit_file", new { path = "sameline.txt", old_string = "x", new_string = "Z", replace_all = true });
        checks.Check(sameLineRes.Success && sameLineRes.Content.Contains("共 3 处，位于第 1 行", StringComparison.Ordinal),
            "BuildEditPreview deduplicates repeated line numbers: " + sameLineRes.Content);

        // Binary NUL file, corrupted UTF-8 BOM file, UTF-32 LE edit, empty file, directory
        await File.WriteAllBytesAsync(Path.Combine(ws, "bin.dat"), [(byte)'a', 0, (byte)'b']);
        var binEdit = await Call(d, "edit_file", new { path = "bin.dat", old_string = "a", new_string = "c" });
        checks.Check(!binEdit.Success && binEdit.Content.Contains("NUL"), "edit_file rejects file with embedded NUL bytes");

        await File.WriteAllBytesAsync(Path.Combine(ws, "badbom.txt"), [0xEF, 0xBB, 0xBF, 0xFF, 0xFE]);
        var badBomEdit = await Call(d, "edit_file", new { path = "badbom.txt", old_string = "a", new_string = "b" });
        checks.Check(!badBomEdit.Success && badBomEdit.Content.Contains("拒绝编辑"), "edit_file cleanly rejects corrupt UTF-8 BOM bytes");

        var u32EditFile = Path.Combine(ws, "u32.txt");
        await File.WriteAllTextAsync(u32EditFile, "foo bar", new UTF32Encoding(false, true));
        var u32Edit = await Call(d, "edit_file", new { path = "u32.txt", old_string = "foo", new_string = "baz" });
        var u32Bytes = await File.ReadAllBytesAsync(u32EditFile);
        checks.Check(u32Edit.Success && u32Bytes is [0xFF, 0xFE, 0x00, 0x00, ..] &&
                     new UTF32Encoding(false, true).GetString(u32Bytes, 4, u32Bytes.Length - 4) == "baz bar",
            "edit_file edits UTF-32 LE BOM file without corruption");

        await File.WriteAllTextAsync(Path.Combine(ws, "empty.txt"), "");
        var emptyEdit = await Call(d, "edit_file", new { path = "empty.txt", old_string = "a", new_string = "b" });
        checks.Check(!emptyEdit.Success && emptyEdit.Content.Contains("为空"), "edit_file reports empty file");
        Directory.CreateDirectory(Path.Combine(ws, "subdir"));
        var dirEdit = await Call(d, "edit_file", new { path = "subdir", old_string = "a", new_string = "b" });
        checks.Check(!dirEdit.Success && dirEdit.Content.Contains("目录"), "edit_file reports directory target");
    }

    private static async Task TestWriteAndEditAdvancedAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "adv-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // 1) No read-before-edit guard & no stale rejection on edit_file / write_file
        var directPath = Path.Combine(ws, "direct.txt");
        await File.WriteAllTextAsync(directPath, "v1\nv2\n");
        var directEdit = await Call(d, "edit_file", new { path = "direct.txt", old_string = "v1", new_string = "V1" });
        await File.WriteAllTextAsync(directPath, "ext\nv2\n");
        var extEdit = await Call(d, "edit_file", new { path = "direct.txt", old_string = "ext", new_string = "EXT" });
        var extWrite = await Call(d, "write_file", new { path = "direct.txt", content = "fresh\n" });
        checks.Check(directEdit.Success && extEdit.Success && extWrite.Success,
            "unread and externally modified files can be edited/overwritten directly without observation guard");

        // 2) Fuzzy matching: Unicode lookalikes + trailing whitespace + mixed-EOL local adaptation
        var fuzzyPath = Path.Combine(ws, "fuzzy.ts");
        await File.WriteAllTextAsync(fuzzyPath,
            "const msg = \u201Chello\u201D;\u00A0  \r\n" +
            "const dash = a \u2014 b;  \r\n" +
            "alpha\n" +
            "beta\r\ngamma\r\n");
        var fuzzyRes = await Call(d, "edit_file", new
        {
            path = "fuzzy.ts",
            edits = new[]
            {
                new { old_string = "const msg = \"hello\";\nconst dash = a - b;", new_string = "const msg = \"hi\";\nconst dash = a -- b;" },
                new { old_string = "beta", new_string = "beta1\nbeta2" },
            },
        });
        checks.Check(fuzzyRes.Success, "fuzzy Unicode/trailing-ws + mixed-EOL local edit succeeds: " + fuzzyRes.Content);
        var fuzzyDisk = await File.ReadAllTextAsync(fuzzyPath);
        checks.Check(fuzzyDisk.Contains("const msg = \"hi\";\r\nconst dash = a -- b;") &&
                     fuzzyDisk.Contains("alpha\nbeta1\r\nbeta2\r\ngamma\r\n"),
            "fuzzy edits adapt local CRLF cleanly while leaving bare LF untouched");

        // 3) start_line/end_line scope narrowing + pure line-range replace + delete lines + regex +$ on CRLF
        var scopedPath = Path.Combine(ws, "scoped.cs");
        await File.WriteAllTextAsync(scopedPath, "int X() => 1;\r\nint Y() => 1;\r\nint Z() => 1;\r\n");
        var scopedEdit = await Call(d, "edit_file", new { path = "scoped.cs", start_line = 2, end_line = 2, old_string = "=> 1;", new_string = "=> 2;" });
        checks.Check(scopedEdit.Success && (await File.ReadAllTextAsync(scopedPath)) == "int X() => 1;\r\nint Y() => 2;\r\nint Z() => 1;\r\n",
            "start_line/end_line narrows duplicate anchor uniquely");

        var rangeReplace = await Call(d, "edit_file", new { path = "scoped.cs", start_line = 1, end_line = 2, new_string = "int A() => 10;\nint B() => 20;" });
        checks.Check(rangeReplace.Success && (await File.ReadAllTextAsync(scopedPath)) == "int A() => 10;\r\nint B() => 20;\r\nint Z() => 1;\r\n",
            "pure line-range edit without old_string replaces specified lines cleanly");

        var regexEdit = await Call(d, "edit_file", new { path = "scoped.cs", regex = true, old_string = @"int (\w+)\(\) => (\d+);$", new_string = "long $1() => $2L;", replace_all = true });
        checks.Check(regexEdit.Success && (await File.ReadAllTextAsync(scopedPath)) == "long A() => 10L;\r\nlong B() => 20L;\r\nlong Z() => 1L;\r\n",
            "regex edit supports capture groups and $ line end on CRLF files: " + regexEdit.Content);

        // 4) Empty existing file with old_string: "" succeeds
        var emptyFill = Path.Combine(ws, "fill-empty.txt");
        await File.WriteAllTextAsync(emptyFill, "");
        var fillRes = await Call(d, "edit_file", new { path = "fill-empty.txt", old_string = "", new_string = "hello empty\n" });
        checks.Check(fillRes.Success && (await File.ReadAllTextAsync(emptyFill)) == "hello empty\n",
            "edit_file fills existing empty file when old_string is empty");

        // 5) Multi-file files[] batch write + atomic multi-file files[] batch edit + CustomClaims
        var mfWrite = await Call(d, "write_file", new
        {
            files = new[]
            {
                new { path = "m1.txt", content = "one\n" },
                new { path = "m2.txt", content = "two\n" },
            },
        });
        checks.Check(mfWrite.Success && File.Exists(Path.Combine(ws, "m1.txt")) && File.Exists(Path.Combine(ws, "m2.txt")),
            "write_file files[] creates multiple files in one call");
        var writeClaims = ProductionToolDispatcher.Describe("write_file").Claims(
            new("wc", "write_file", """{"files":[{"path":"m1.txt","content":"a"},{"path":"m2.txt","content":"b"}]}"""), ws);
        checks.Equal(2, writeClaims.Count, "CustomClaims emits distinct per-file write claims for multi-file write_file");

        var mfAtomicFail = await Call(d, "edit_file", new
        {
            files = new object[]
            {
                new { path = "m1.txt", old_string = "one", new_string = "ONE" },
                new { path = "m2.txt", old_string = "MISSING", new_string = "TWO" },
            },
        });
        checks.Check(!mfAtomicFail.Success && (await File.ReadAllTextAsync(Path.Combine(ws, "m1.txt"))) == "one\n",
            "multi-file edit_file fails atomically without partial writes");

        var mfEdit = await Call(d, "edit_file", new
        {
            files = new object[]
            {
                new { path = "m1.txt", old_string = "one", new_string = "ONE" },
                new { path = "m2.txt", old_string = "two", new_string = "TWO" },
            },
        });
        checks.Check(mfEdit.Success &&
                     (await File.ReadAllTextAsync(Path.Combine(ws, "m1.txt"))) == "ONE\n" &&
                     (await File.ReadAllTextAsync(Path.Combine(ws, "m2.txt"))) == "TWO\n",
            "multi-file edit_file commits across files atomically");

        // 6) Non-UTF-8 encoding (GB18030/GBK lossless roundtrip + Windows-1252 auto-upgrade to UTF-8 on Chinese insert)
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbkEnc = Encoding.GetEncoding(54936);
        var gbkPath = Path.Combine(ws, "gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, gbkEnc.GetBytes("标题=旧值\r\n"));
        var gbkEdit = await Call(d, "edit_file", new { path = "gbk.txt", old_string = "旧值", new_string = "新值" });
        var gbkBytes = await File.ReadAllBytesAsync(gbkPath);
        checks.Check(gbkEdit.Success && gbkBytes.AsSpan().SequenceEqual(gbkEnc.GetBytes("标题=新值\r\n")),
            "edit_file decodes and writes back GB18030/GBK losslessly without corrupting bytes");

        var cp1252Enc = Encoding.GetEncoding(1252);
        var latinPath = Path.Combine(ws, "latin.txt");
        await File.WriteAllBytesAsync(latinPath, cp1252Enc.GetBytes("café=1\n"));
        var latinUpgrade = await Call(d, "edit_file", new { path = "latin.txt", old_string = "1", new_string = "中文" });
        var latinBytes = await File.ReadAllBytesAsync(latinPath);
        checks.Check(latinUpgrade.Success && latinUpgrade.Content.Contains("UTF-8") &&
                     Encoding.UTF8.GetString(latinBytes) == "café=中文\n",
            "edit_file automatically upgrades narrow Windows-1252 to UTF-8 without losing inserted Chinese text");

        // 7) Symlink target preserved when editing/writing through symlink (if OS permits symlink creation)
        var realTarget = Path.Combine(ws, "real.txt");
        var linkPath = Path.Combine(ws, "link.txt");
        await File.WriteAllTextAsync(realTarget, "symlink-v1\n");
        var linkCreated = false;
        try
        {
            File.CreateSymbolicLink(linkPath, realTarget);
            linkCreated = true;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }
        if (linkCreated)
        {
            var symEdit = await Call(d, "edit_file", new { path = "link.txt", old_string = "symlink-v1", new_string = "symlink-v2" });
            var symInfo = new FileInfo(linkPath);
            checks.Check(symEdit.Success && symInfo.LinkTarget is not null &&
                         (await File.ReadAllTextAsync(realTarget)) == "symlink-v2\n",
                "edit_file updates real target through symlink without replacing the symlink itself");
        }
    }

    private static async Task TestRunCommandAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "cmd-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        checks.Check(!(await Call(d, "run_command", new { command = "   " })).Success, "run_command rejects whitespace command");
        checks.Check(!(await Call(d, "run_command", new { command = "echo hi", timeout_seconds = 0 })).Success,
            "run_command rejects timeout_seconds=0");
        checks.Check(!(await Call(d, "run_command", new { command = "echo hi", timeout_seconds = "bad" })).Success,
            "run_command rejects non-integer timeout_seconds");

        // Dynamic 40K stdout/stderr pool: 35K stderr with empty stdout is NOT truncated (previously crushed to 10K).
        var capturedType = typeof(ProductionToolDispatcher).GetNestedType("CapturedOutput", BindingFlags.NonPublic)!;
        object Captured(string head, string tail, bool dropped, long total) => Activator.CreateInstance(capturedType, head, tail, dropped, total)!;
        var buildCmdOut = typeof(ProductionToolDispatcher).GetMethod("BuildCommandOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var formatCaptured = typeof(ProductionToolDispatcher).GetMethod("FormatCapturedOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var truncateOut = typeof(ProductionToolDispatcher).GetMethod("TruncateOutput", BindingFlags.Static | BindingFlags.NonPublic)!;

        var stderr35k = new string('E', 35 * 1024);
        var pooledErr = (string)buildCmdOut.Invoke(null, [1, Captured("", "", false, 0), Captured(stderr35k, "", false, stderr35k.Length)])!;
        checks.Check(pooledErr.Contains(stderr35k, StringComparison.Ordinal),
            "BuildCommandOutput gives unused stdout budget to stderr up to 40KB");

        // 50K stdout + 2K stderr: stderr preserved verbatim, stdout gets ~38K.
        var bigOut = string.Join('\n', Enumerable.Range(1, 1000).Select(i => $"out-{i:D4}-" + new string('a', 42)));
        var smallErr = "ERR-KEEP-" + new string('e', 2000);
        var pooledBoth = (string)buildCmdOut.Invoke(null, [0,
            Captured(bigOut[..32768], bigOut[^17000..], false, bigOut.Length),
            Captured(smallErr, "", false, smallErr.Length)])!;
        checks.Check(pooledBoth.Contains(smallErr, StringComparison.Ordinal) &&
                     pooledBoth.Contains("out-1000-", StringComparison.Ordinal),
            "BuildCommandOutput preserves small stderr and stdout tail");

        // Ultra-long single-line output (no newlines): head & tail MUST be non-empty and surrogate-safe!
        var singleHead = "H" + string.Concat(Enumerable.Repeat("😀", 16 * 1024));
        var singleTail = string.Concat(Enumerable.Repeat("🚀", 16 * 1024)) + "Z";
        var droppedSingle = (string)formatCaptured.Invoke(null, [Captured(singleHead, singleTail, true, 120_000), 3000])!;
        checks.Check(droppedSingle.StartsWith("H", StringComparison.Ordinal) &&
                     droppedSingle.TrimEnd().EndsWith("Z", StringComparison.Ordinal) &&
                     !HasUnpairedSurrogate(droppedSingle),
            "FormatCapturedOutput keeps non-empty head and tail on newline-free mega-lines");
        checks.Check(!droppedSingle.Contains("折叠 " + (120_000 - singleHead.Length - singleTail.Length), StringComparison.Ordinal),
            "FormatCapturedOutput reports total unshown chars including head/tail clipping");

        // Accurate omitted line count in TruncateOutput (not hardcoded lineCount - 150)
        var manyWideLines = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"L{i:D3}-" + new string('w', 200)));
        var truncated = (string)truncateOut.Invoke(null, [manyWideLines, 4000])!;
        checks.Check(truncated.Contains("L001-", StringComparison.Ordinal) &&
                     truncated.Contains("L200-", StringComparison.Ordinal) &&
                     !truncated.Contains("中间 50 行", StringComparison.Ordinal),
            "TruncateOutput reports actual omitted lines rather than hardcoded lineCount-150");

        // Real KernelScheduler InvocationDeadline timeout preserves partial stdout!
        var shell = OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Cmd) is not null
            ? CommandShells.Cmd
            : CommandShells.Sh;
        var cmd = shell == CommandShells.Cmd
            ? "echo PARTIAL_MARKER_BEFORE_TIMEOUT & ping -n 10 127.0.0.1 >nul"
            : "echo PARTIAL_MARKER_BEFORE_TIMEOUT; sleep 10";
        var model = new ScriptedModel([new("cmd-timeout", "run_command", JsonSerializer.Serialize(new { command = cmd, shell, timeout_seconds = 1 }))]);
        var engine = new PureCSharpAgentEngine(d, model) { Primitives = d };
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var turn = await engine.RunTurnAsync(new([new(PureAgentRole.User, "run")], ["run_command"], "offline"), watchdog.Token);
        var res = turn.ToolResults.Single();
        checks.Check(!res.Success && res.Content.Contains("超时") && res.Content.Contains("PARTIAL_MARKER_BEFORE_TIMEOUT") &&
                     res.Content.Contains("ExitCode: aborted"),
            "KernelScheduler timeout preserves partial stdout and ExitCode: aborted: " + res.Content);

        // Compaction TryReadExitCode parses through write-isolation & timeout banners
        var tryReadExit = typeof(PureCSharpAgentEngine).GetMethod("TryReadExitCode", BindingFlags.Static | BindingFlags.NonPublic)!;
        checks.Equal("4", (string?)tryReadExit.Invoke(null, ["[此命令在写入隔离下执行]\nExitCode: 4\nSTDOUT:\n"]),
            "TryReadExitCode parses exit code under write-isolation banner");
        checks.Equal("aborted", (string?)tryReadExit.Invoke(null, ["[此命令在写入隔离下执行]\n命令执行超时（超过 5 秒）已被强行终止。\nExitCode: aborted\nSTDOUT:\n"]),
            "TryReadExitCode parses exit code under write-isolation + timeout banners");

        // Negative process exit codes preserve exact decimal+hex instead of 'aborted', ANSI escapes are stripped,
        // and dropped stream output no longer emits misleading 64KB label.
        var coloredBoom = "\x1B[91mboom\x1B[0m";
        var crashFormatted = (string)buildCmdOut.Invoke(null, [-532462766,
            Captured(coloredBoom, "", false, coloredBoom.Length),
            Captured(new string('A', 35_000), new string('Z', 35_000), true, 120_000)])!;
        checks.Check(crashFormatted.StartsWith("ExitCode: -532462766 (0xE0434352)", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("aborted", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("\x1B[", StringComparison.Ordinal) &&
                     crashFormatted.Contains("boom", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("超过 64KB", StringComparison.Ordinal),
            "BuildCommandOutput preserves negative exit code, strips ANSI escapes, and avoids stale 64KB banner");
    }

    private static async Task TestPrefixRuleAndApprovalAsync(Checks checks, string root)
    {
        var grants = new CommandPrefixGrants();
        grants.Grant(["git", "branch", "-d"]);
        checks.Check(grants.Covers("git branch -d feat-1"), "prefix grant matches exact tokens");
        checks.Check(grants.Covers("GIT.exe branch -d feat-2"), "prefix grant matches token[0] case-insensitively and strips .exe");
        checks.Check(!grants.Covers("git branch -D feat-1"), "prefix grant compares flag tokens case-sensitively (-d != -D)");
        checks.Check(!grants.Covers("git branch -d feat-1 && rm -rf ."), "prefix grant rejects compound commands");
        checks.Check(!grants.Covers("git branch -d $(whoami)"), "prefix grant rejects command substitution");
        checks.Check(!grants.Covers("git branch -d \"unclosed"), "prefix grant rejects unclosed quotes");

        // Disallowed interpreters & mismatched prefix proposals
        using (var interp = JsonDocument.Parse("""{"command":"pwsh -c whoami","prefix_rule":["pwsh"]}"""))
        {
            CommandPrefixGrants.TryParseProposal(interp.RootElement, "pwsh -c whoami", out var rule, out _, out _);
            checks.Check(rule is null, "prefix_rule rejects nested shell interpreters");
        }
        using (var mismatch = JsonDocument.Parse("""{"command":"echo hi","prefix_rule":["git","push"],"justification":"need push"}"""))
        {
            CommandPrefixGrants.TryParseProposal(mismatch.RootElement, "echo hi", out var rule, out var just, out _);
            checks.Check(rule is null && just == "need push", "prefix_rule rejected when command does not start with proposed prefix");
        }

        // End-to-end evaluator + SecurityToolDispatcher + NativeCSharpChatSession confirm payload
        var ws = Directory.CreateDirectory(Path.Combine(root, "esc-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "esc-data")).FullName;
        var store = new SecurityPolicyStore(data);
        store.Update(s => s with { WriteIsolation = true });
        var sessionPrefixes = new CommandPrefixGrants();
        var evaluator = new SecurityPolicyEvaluator(store, ws) { CommandPrefixes = sessionPrefixes };
        var audit = new SecurityAuditStore(data);
        var execCount = 0;
        var permittedInside = new List<bool>();
        var inner = new InlineDispatcher((c, _) =>
        {
            execCount++;
            using var doc = JsonDocument.Parse(c.ArgumentsJson);
            var cmd = doc.RootElement.GetProperty("command").GetString()!;
            permittedInside.Add(sessionPrefixes.Permits(c, cmd));
            return Task.FromResult(new PureToolResult(c.Id, true, "ExitCode: 0\nSTDOUT:\nok\nSTDERR:"));
        });
        var guard = new SecurityToolDispatcher(inner, evaluator, audit);

        var firstCall = new PureToolCall("e1", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull origin main",
            description = "拉取远端最新代码",
            escalate = true,
            justification = "需要写入 .git/refs 外的凭证助手缓存",
            prefix_rule = new[] { "git", "pull" }
        }));
        var asks = 0;
        CommandEscalationApproval? seenApproval = null;
        var r1 = await guard.ExecuteCheckedAsync(firstCall, (_, _) =>
        {
            asks++;
            seenApproval = SecurityToolDispatcher.PendingEscalationApproval;
            seenApproval?.RequestSessionGrant();
            return Task.FromResult(true);
        }, ordinaryApproval: false, () => null, default);
        checks.Check(r1.Success && asks == 1 && seenApproval is { AllowsSession: true, FormattedPrefix: "git pull" } && permittedInside[0],
            "first escalate call asks approval with prefix_rule and records session grant");

        var secondCall = new PureToolCall("e2", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull --rebase",
            escalate = true,
        }));
        var r2 = await guard.ExecuteCheckedAsync(secondCall, (_, _) => { asks++; return Task.FromResult(true); },
            ordinaryApproval: false, () => null, default);
        checks.Check(r2.Success && asks == 1 && execCount == 2 && permittedInside[1],
            "subsequent simple command matching granted prefix_rule skips re-prompt and permits escalation");

        var compoundCall = new PureToolCall("e3", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull && echo extra",
            escalate = true,
            prefix_rule = new[] { "git", "pull" }
        }));
        CommandEscalationApproval? compoundApproval = null;
        var r3 = await guard.ExecuteCheckedAsync(compoundCall, (_, _) =>
        {
            asks++;
            compoundApproval = SecurityToolDispatcher.PendingEscalationApproval;
            return Task.FromResult(true);
        }, ordinaryApproval: false, () => null, default);
        checks.Check(r3.Success && asks == 2 && compoundApproval is { AllowsSession: false },
            "compound command never reuses prefix_rule and cannot request session grant");

        // Explicit Deny wins over granted prefix
        store.Update(s => s with { Enabled = true, WriteIsolation = true, BlockedPrograms = ["git"] });
        var denied = await guard.ExecuteCheckedAsync(secondCall, (_, _) => Task.FromResult(true), false, () => null, default);
        checks.Check(!denied.Success, "explicit BlockedPrograms deny wins over granted prefix_rule");

        // NativeCSharpChatSession confirm payload includes description, justification, prefixRule, allowSession
        store.Update(s => s with { Enabled = false, WriteIsolation = true, BlockedPrograms = [] });
        var freshPrefixes = new CommandPrefixGrants();
        var freshEval = new SecurityPolicyEvaluator(store, ws) { CommandPrefixes = freshPrefixes };
        var freshGuard = new SecurityToolDispatcher(inner, freshEval, audit);
        var model = new ScriptedModel([firstCall]);
        using var chat = new NativeCSharpChatSession(new PureCSharpAgentEngine(freshGuard, model));
        await chat.SetExecutionModeAsync("auto");
        JsonElement? capturedPayload = null;
        chat.ExtensionUiRequestReceived += req =>
        {
            capturedPayload = req.Payload.Clone();
            _ = chat.RespondToExtensionUiAsync(req, PiExtensionUiResponse.WithValue(CommandDirectoryApproval.SessionResponse));
        };
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); };
        await chat.SendAsync("pull");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(capturedPayload is { ValueKind: JsonValueKind.Object } p &&
                     p.GetProperty("description").GetString() == "拉取远端最新代码" &&
                     p.GetProperty("prefixRule").GetString() == "git pull" &&
                     p.GetProperty("allowSession").GetBoolean() &&
                     p.GetProperty("message").GetString()!.Contains("拉取远端最新代码", StringComparison.Ordinal) &&
                     freshPrefixes.Covers("git pull origin dev"),
            "NativeCSharpChatSession approval payload surfaces description/justification/prefixRule and persists session grant");
    }

    private static async Task TestOtherToolsAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "other-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "other-data")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // read_file 图片: shared read while held open with FileShare.ReadWrite + non-string path + oversized normalizer
        var pngPath = Path.Combine(ws, "px.png");
        // Minimal valid 1x1 PNG header + IHDR
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0];
        await File.WriteAllBytesAsync(pngPath, png);
        using (var writerLock = new FileStream(pngPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var sharedRead = await Call(d, "read_file", new { path = "px.png" });
            checks.Check(sharedRead.Success && sharedRead.Images?.Count == 1, "read_file reads an image held open by another writer");
        }
        checks.Check(!(await Call(d, "read_file", new { path = 123 })).Success, "read_file rejects non-string path");
        d.ImageNormalizer = (_, mime) => (new byte[ProductionToolDispatcher.MaxReadImageBytes + 1], mime, 1, 1, 1, 1);
        var tooBigNorm = await Call(d, "read_file", new { path = "px.png" });
        checks.Check(!tooBigNorm.Success && tooBigNorm.Content.Contains("仍超过"), "read_file rejects oversized normalized images");
        d.ImageNormalizer = null;

        // update_plan: null notes, whitespace title, non-object step, overly long notes
        var nullNotes = await d.DispatchAsync(new("up1", "update_plan",
            """{"steps":[{"title":"  step 1  ","status":"in_progress"}],"notes":null}"""));
        checks.Check(nullNotes.Success && d.CurrentPlan?.Steps[0].Title == "step 1", "update_plan accepts explicit null notes and trims title");
        checks.Check(!(await Call(d, "update_plan", new { steps = new object[] { "bad" } })).Success, "update_plan rejects non-object step");
        checks.Check(!(await Call(d, "update_plan", new { steps = new[] { new { title = "   ", status = "pending" } } })).Success,
            "update_plan rejects whitespace title");
        checks.Check(!(await Call(d, "update_plan", new { steps = new[] { new { title = "ok", status = "pending" } }, notes = new string('n', 2001) })).Success,
            "update_plan rejects notes > 2000 chars");

        // recall + workspace clean errors & surrogate safety
        var log = new KernelEventLog();
        var timeline = new WorkspaceTimeline(new(ws, data), log);
        var recall = timeline.Tools().Single(t => t.Descriptor.Name == "recall");
        var emptyRecall = await recall.Execute(new("r0", "recall", """{"from":1,"to":1}"""), default);
        checks.Check(!emptyRecall.Success && emptyRecall.Content.Contains("尚无事件"), "recall reports empty log cleanly without throwing");

        log.Append(new("result", Result: new("x", true, string.Concat(Enumerable.Repeat("😀", 10)))));
        var badRange = await recall.Execute(new("r1", "recall", """{"from":1,"to":9}"""), default);
        checks.Check(!badRange.Success && badRange.Content.Contains("1..1"), "recall reports valid event range on out-of-range query");
        var page1 = await recall.Execute(new("r2", "recall", """{"from":1,"to":1,"offset":0,"limit":12}"""), default);
        checks.Check(page1.Success && !HasUnpairedSurrogate(page1.Content), "recall does not split surrogate pair at limit boundary");

        var wsTool = timeline.Tools().Single(t => t.Descriptor.Name == "workspace");
        checks.Check(wsTool.Descriptor.PlanSafeFor(new("wd0", "workspace", """{"action":"diff","from":"a","to":"b"}""")) &&
                     !wsTool.Descriptor.PlanSafeFor(new("wr0", "workspace", """{"action":"restore","id":"a"}""")),
            "workspace PlanSafeFor allows diff and blocks restore");
        var badDiff = await wsTool.Execute(new("wd1", "workspace", """{"action":"diff","from":"not-a-sha","to":"abc"}"""), default);
        checks.Check(!badDiff.Success, "workspace(diff) returns clean failure on invalid checkpoint id");

        // kernel(context / inspect / tighten_approval / configure) & script
        var ctxLog = new KernelEventLog();
        ctxLog.Append(new("model-request")
        {
            Request = new("resp-1", "pref", 100_000, [new("system", "系统", 1000)])
        });
        ctxLog.Append(new("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "", Usage: new(20_000, 500, CacheReadTokens: 15_000)) { EntryId = "resp-1" }));
        await using var catalog = new ScriptCatalog(ws, data, new(() => ModelGrant.All, ModelGrant.All), ctxLog, () => new());
        var perms = new KernelPermissions(ApprovalLevel.Automatic);
        var authority = new ModelAuthority(() => ModelGrant.All, ModelGrant.All);
        var kernelTool = KernelCapability.For(ctxLog, perms, authority, () => new PureCSharpAgentEngine(), catalog, () => 0.85);
        checks.Check(kernelTool.Descriptor.PlanSafe && kernelTool.Descriptor.MaxResultChars == 32 * 1024 &&
                     KernelCapability.IsReadOnlyCall(new("ki0", "kernel", """{"action":"inspect"}""")) &&
                     KernelCapability.IsReadOnlyCall(new("kc0", "kernel", """{"action":"context"}""")) &&
                     !KernelCapability.IsReadOnlyCall(new("ka0", "kernel", """{"action":"tighten_approval","level":"Human"}""")),
            "kernel descriptor has 32K cap and marks inspect/context as read-only");
        var ctxRes = await kernelTool.Execute(new("cr1", "kernel", """{"action":"context"}"""), default);
        using (var doc = JsonDocument.Parse(ctxRes.Content))
        {
            var r = doc.RootElement;
            checks.Equal(100_000L, r.GetProperty("capacityTokens").GetInt64(), "kernel(context) capacityTokens");
            checks.Equal(80_000L, r.GetProperty("remainingTokens").GetInt64(), "kernel(context) remainingTokens");
            checks.Equal(85_000L, r.GetProperty("compactionTargetTokens").GetInt64(), "kernel(context) compactionTargetTokens");
            checks.Equal(65_000L, r.GetProperty("tokensUntilCompaction").GetInt64(), "kernel(context) tokensUntilCompaction");
            checks.Equal(0.75, r.GetProperty("cacheHitRate").GetDouble(), "kernel(context) cacheHitRate");
        }

        var inspectRes = await kernelTool.Execute(new("ki", "kernel", """{"action":"inspect"}"""), default);
        using (var doc = JsonDocument.Parse(inspectRes.Content))
        {
            checks.Equal(80_000L, doc.RootElement.GetProperty("context").GetProperty("remainingTokens").GetInt64(),
                "kernel(inspect) includes context.remainingTokens");
        }
        // kernel is reserved in ScriptCatalog
        var scriptTool = catalog.Tool();
        await checks.ThrowsAsync<InvalidDataException>(() => scriptTool.Execute(new("pm", "script",
            """{"action":"mount","tool":{"name":"kernel","description":"x","parameters":{"type":"object"},"language":"json","source":"{\"constant\":true}"}}"""), default),
            "kernel cannot be shadowed by dynamic script tool");

        // ScriptCatalog returns clean tool error results (not unhandled exceptions) for unknown action/missing script name
        var badScriptAction = await scriptTool.Execute(new("sa0", "script", """{"action":"list"}"""), default);
        var missingScriptCall = await scriptTool.Execute(new("sa1", "script", """{"action":"call","name":"nope"}"""), default);
        var missingNameCall = await scriptTool.Execute(new("sa2", "script", """{"action":"call"}"""), default);
        checks.Check(!badScriptAction.Success && badScriptAction.Content.Contains("未知 action") &&
                     !missingScriptCall.Success && missingScriptCall.Content.Contains("未找到") &&
                     !missingNameCall.Success && missingNameCall.Content.Contains("'name'"),
            "ScriptCatalog returns clean PureToolResult errors instead of throwing on bad action or missing script");

        // kernel(tighten_approval) & kernel(configure) clean error handling
        checks.Check(!(await kernelTool.Execute(new("at1", "kernel", """{"action":"tighten_approval","level":"Bogus"}"""), default)).Success,
            "kernel(tighten_approval) rejects invalid level cleanly");
        checks.Check(!(await kernelTool.Execute(new("kc1", "kernel", """{"action":"configure","setting":"timeout","value":"abc"}"""), default)).Success,
            "kernel(configure) rejects wrong value type cleanly without throwing");

        // McpGateway hard limit preserves 80K for recall, caps > 512K safely, rejects non-object arguments
        var capHard = typeof(McpGatewayDispatcher).GetMethod("CapHardLimit", BindingFlags.Static | BindingFlags.NonPublic)!;
        var hardLimit = (int)typeof(McpGatewayDispatcher).GetField("HardResultLimitChars", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
        var payload80k = new string('m', 80 * 1024);
        checks.Equal(payload80k.Length, ((string)capHard.Invoke(null, [payload80k])!).Length,
            "McpGateway preserves 80K output for event log / recall instead of chopping at 64K");
        var overHard = string.Concat(Enumerable.Repeat("😀", hardLimit / 2 + 100));
        var cappedHard = (string)capHard.Invoke(null, [overHard])!;
        checks.Check(cappedHard.Contains("硬上限") && !HasUnpairedSurrogate(cappedHard),
            "McpGateway CapHardLimit truncates >512K without splitting surrogate pairs");
        await using var emptyMcp = McpManager.Create([]);
        var mcpGw = new McpGatewayDispatcher(d, emptyMcp);
        var badArgs = await mcpGw.DispatchAsync(new("m1", "mcp", """{"action":"call","server":"s","tool":"t","arguments":[1,2]}"""));
        checks.Check(!badArgs.Success && badArgs.Content.Contains("JSON 对象"), "mcp call rejects array arguments");

        // SkillRegistry trims name & avoids dangling colon when no skills exist
        var discoveredSkills = SkillRegistry.Discover(ws, Path.Combine(root, "empty-home"));
        var missingSkill = await discoveredSkills.DispatchAsync(new("sk1", "skill", """{"name":"  nope  "}"""));
        checks.Check(!missingSkill.Success && missingSkill.Content.Contains("'nope'", StringComparison.Ordinal),
            "SkillRegistry trims requested skill name: " + missingSkill.Content);
        var trulyEmptySkills = SkillRegistry.Empty();
        var emptyMissing = await trulyEmptySkills.DispatchAsync(new("sk2", "skill", """{"name":"nope"}"""));
        checks.Check(!emptyMissing.Success && emptyMissing.Content.Contains("当前没有可加载的技能", StringComparison.Ordinal) &&
                     !emptyMissing.Content.Contains("可用：。", StringComparison.Ordinal),
            "SkillRegistry reports missing skill without dangling colon when zero skills exist: " + emptyMissing.Content);
    }

    private static Task<PureToolResult> Call(ProductionToolDispatcher dispatcher, string tool, object args) =>
        dispatcher.DispatchAsync(new PureToolCall(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(args)));

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ScriptedModel(IReadOnlyList<PureToolCall> calls) : IPureModelClient
    {
        private int _step;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(++_step == 1 ? PureModelResponse.FromToolCalls(calls) : PureModelResponse.FromText("done"));
    }

    private sealed class InlineDispatcher(Func<PureToolCall, CancellationToken, Task<PureToolResult>> fn) : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) => fn(call, cancellationToken);
    }
}
