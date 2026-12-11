using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>
/// grep_search / glob_files 第五轮：.gitignore 语义（显式路径、嵌套、目录规则、转义、字符集）、include_ignored、
/// 非 UTF-8 说明、multiline、literal、聚合分页与总计、content 按遍历顺序、NonBacktracking 回退。
/// </summary>
internal static class GrepUpgradeTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("grep-upgrade");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            async Task<PureToolResult> Grep(object args) =>
                await dispatcher.DispatchAsync(new("grep-upgrade", "grep_search", JsonSerializer.Serialize(args)));

            await CheckIgnoreAsync(checks, root, dispatcher, Grep);
            await CheckEncodingAndModesAsync(checks, root, Grep);
            await CheckGlobEdgeCasesAndMemoryCeilingAsync(checks);
            await CheckGitProcessHandleLeakAsync(checks);
        }
        finally { TestTemp.Delete(root); }
    }

    private static string[] Listed(string content) => content.Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(line => line.Length > 0 && !line.StartsWith('[') && !line.StartsWith("next_cursor", StringComparison.Ordinal))
        .ToArray();

    private static async Task CheckIgnoreAsync(Checks checks, string root, ProductionToolDispatcher dispatcher,
        Func<object, Task<PureToolResult>> grep)
    {
        void Write(string relative, string content = "IGN_HIT\n")
        {
            var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        Write(".gitignore", "tmp/\n*.log\n!keep.log\ncache/\n\\#hash.txt\n[ab]x.txt\n# comment.txt\n");
        Write("sub/.gitignore", "local.txt\n/anchored.txt\n!/sub-keep.log\n");
        foreach (var file in new[]
                 {
                     "tmp/a.txt", "x.log", "keep.log", "cache/c.txt", "#hash.txt", "ax.txt", "bx.txt", "cx.txt", "cache-tmp",
                     "comment.txt", "sub/local.txt", "sub/deep/local.txt", "sub/anchored.txt", "sub/deep/anchored.txt",
                     "sub/sub-keep.log", "bin/b.txt", ".git/g.txt"
                 })
            Write(file);
        Directory.CreateDirectory(Path.Combine(root, "nested"));
        File.WriteAllText(Path.Combine(root, "nested", "cache"), "IGN_HIT\n"); // 名为 cache 的文件不受 cache/ 目录规则影响

        string[] expected = ["cache-tmp", "comment.txt", "cx.txt", "keep.log", "nested/cache",
            "sub/sub-keep.log", "sub/deep/anchored.txt"];
        var all = await grep(new { pattern = "IGN_HIT", output_mode = "files_with_matches" });
        checks.Check(all.Success && Listed(all.Content).SequenceEqual(expected),
            "gitignore: escapes, classes, dir-only, negation, nested and anchored rules (got " + string.Join(",", Listed(all.Content)) + ")");

        var glob = await dispatcher.DispatchAsync(new("glob-upgrade", "glob_files",
            JsonSerializer.Serialize(new { pattern = "**/*.txt" })));
        checks.Check(glob.Success && !glob.Content.Contains("tmp/a.txt") && !glob.Content.Contains("sub/local.txt") &&
                     glob.Content.Contains("sub/deep/anchored.txt"),
            "glob_files shares the same gitignore semantics");

        var explicitDir = await grep(new { pattern = "IGN_HIT", path = "tmp", output_mode = "files_with_matches" });
        checks.Check(explicitDir.Success && Listed(explicitDir.Content).SequenceEqual(["tmp/a.txt"]),
            "an explicitly given ignored directory is still searched");
        var explicitFile = await grep(new { pattern = "IGN_HIT", path = "sub/local.txt" });
        checks.Check(explicitFile.Success && explicitFile.Content.Contains("## sub/local.txt (1 处命中)"),
            "an explicitly given ignored file is still searched");
        var explicitBin = await grep(new { pattern = "IGN_HIT", path = "bin", output_mode = "files_with_matches" });
        checks.Check(explicitBin.Success && Listed(explicitBin.Content).SequenceEqual(["bin/b.txt"]),
            "an explicitly given default-excluded directory is still searched");

        var included = await grep(new { pattern = "IGN_HIT", output_mode = "files_with_matches", include_ignored = true });
        var includedList = Listed(included.Content);
        checks.Check(included.Success && includedList.Contains("tmp/a.txt") && includedList.Contains("x.log") &&
                     includedList.Contains("bin/b.txt") && includedList.Contains("sub/local.txt") &&
                     includedList.Contains("cache/c.txt") && !includedList.Any(f => f.StartsWith(".git/", StringComparison.Ordinal)),
            "include_ignored searches ignored and default-excluded paths but never .git");
        var globIncluded = await dispatcher.DispatchAsync(new("glob-upgrade", "glob_files",
            JsonSerializer.Serialize(new { pattern = "**/*.txt", include_ignored = true })));
        checks.Check(globIncluded.Success && globIncluded.Content.Contains("tmp/a.txt") && globIncluded.Content.Contains("bin/b.txt") &&
                     !globIncluded.Content.Contains(".git/"),
            "glob_files include_ignored lists ignored files but never .git");
    }

    private static async Task CheckEncodingAndModesAsync(Checks checks, string root, Func<object, Task<PureToolResult>> grep)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "modes5")).FullName;
        string Put(string name, string content)
        {
            File.WriteAllText(Path.Combine(dir, name), content);
            return "modes5/" + name;
        }

        // 非 UTF-8：ASCII 部分仍能命中，并说明有文件无法按 UTF-8 解码。
        await File.WriteAllBytesAsync(Path.Combine(dir, "gbk.txt"),
            [.. Encoding.ASCII.GetBytes("GBK_HIT "), 0xD6, 0xD0, 0xCE, 0xC4, (byte)'\n']);
        var gbk = await grep(new { pattern = "GBK_HIT", path = "modes5" });
        checks.Check(gbk.Success && gbk.Content.Contains("## modes5/gbk.txt (1 处命中)") &&
                     gbk.Content.Contains("[另有 1 个文件不是 UTF-8"),
            "non UTF-8 files are still scanned and counted in a note");
        var gbkMiss = await grep(new { pattern = "NOT_THERE_5", path = "modes5" });
        checks.Check(gbkMiss.Success && gbkMiss.Content.StartsWith("未找到匹配项。") && gbkMiss.Content.Contains("不是 UTF-8"),
            "a miss also says that a non UTF-8 file could hide matches");
        File.Delete(Path.Combine(dir, "gbk.txt"));

        // multiline
        var ml = Put("ml.txt", "start\nmiddle\nend\nstart\r\nmiddle\r\n");
        var rejected = await grep(new { pattern = "start\nmiddle", path = ml });
        checks.Check(!rejected.Success && rejected.Content.Contains("multiline: true"), "a newline in a single-line pattern is rejected with a hint");
        var rejectedEscape = await grep(new { pattern = @"start\nmiddle", path = ml });
        checks.Check(!rejectedEscape.Success && rejectedEscape.Content.Contains("multiline"), "a regex \\n escape is rejected without multiline");
        var escapedBackslash = await grep(new { pattern = @"start\\nmiddle", path = ml });
        checks.Check(escapedBackslash.Success, "an escaped backslash followed by n is not treated as a newline");
        var both = await grep(new { pattern = "start\nmiddle", path = ml, multiline = true });
        checks.Check(both.Success && both.Content.Contains("(2 处命中)") && both.Content.Contains("1: start") &&
                     both.Content.Contains("2: middle") && both.Content.Contains("4: start") && both.Content.Contains("5: middle") &&
                     !both.Content.Contains("3: end"),
            "multiline literal matches across LF and CRLF and shows every spanned line");
        var span = await grep(new { pattern = "start.*end", path = ml, multiline = true });
        checks.Check(span.Success && span.Content.Contains("(1 处命中)") && span.Content.Contains("3: end"),
            "multiline regex: dot matches newline");
        var mlCount = await grep(new { pattern = @"^start$", path = "modes5", multiline = true, output_mode = "count" });
        checks.Check(mlCount.Success && mlCount.Content.Contains("modes5/ml.txt: 2") && mlCount.Content.Contains("2 处命中"),
            "multiline count uses ^/$ per line and counts matches");

        var sb = new StringBuilder();
        for (var i = 0; i < 5; i++) sb.Append("BEGIN ").Append(i).Append("\nEND ").Append(i).Append("\nfiller\n");
        var mlPaged = Put("mlpaged.txt", sb.ToString());
        var begins = new List<string>();
        string? cursor = null;
        for (var pageNo = 0; pageNo < 6; pageNo++)
        {
            var page = await grep(new { pattern = @"BEGIN \d\nEND", path = mlPaged, multiline = true, max_matches = 2, cursor });
            checks.Check(page.Success, "multiline page succeeds");
            begins.AddRange(page.Content.Split('\n').Where(line => line.Contains(": BEGIN ", StringComparison.Ordinal)));
            cursor = Case17GrepEvidenceTests.ReadCursor(page.Content);
            if (cursor is null) break;
        }
        checks.Check(begins.Count == 5 && begins.Distinct().Count() == 5, "multiline cursor pages visit every match exactly once");

        // literal
        var lit = Put("lit.txt", "call a(b here\nabc\n");
        var invalid = await grep(new { pattern = "a(b", path = lit });
        checks.Check(!invalid.Success && invalid.Content.Contains("literal: true"), "an invalid regex suggests literal: true");
        var literal = await grep(new { pattern = "a(b", path = lit, literal = true });
        checks.Check(literal.Success && literal.Content.Contains("1: call a(b here"), "literal matches regex metacharacters verbatim");
        var dot = await grep(new { pattern = "a.c", path = lit, literal = true });
        checks.Check(dot.Success && dot.Content.StartsWith("未找到匹配项。"), "literal dot does not match any character");

        // 回溯引擎回退：NonBacktracking 不支持的反向引用与环视仍可用。
        var back = await grep(new { pattern = @"(\w)\1", path = lit });
        checks.Check(back.Success && back.Content.Contains("1: call a(b here") && !back.Content.Contains("abc"), "backreferences fall back to the backtracking engine");
        var look = await grep(new { pattern = @"a(?=\(b)", path = lit });
        checks.Check(look.Success && look.Content.Contains("1: call a(b here"), "lookarounds fall back to the backtracking engine");

        // content 按遍历顺序，不按命中数。
        Put("order-a.txt", "ORD_HIT\n");
        Put("order-b.txt", "ORD_HIT\nORD_HIT\nORD_HIT\n");
        var order = (await grep(new { pattern = "ORD_HIT", path = "modes5" })).Content;
        checks.Check(order.IndexOf("## modes5/order-a.txt", StringComparison.Ordinal) >= 0 &&
                     order.IndexOf("## modes5/order-a.txt", StringComparison.Ordinal) < order.IndexOf("## modes5/order-b.txt", StringComparison.Ordinal),
            "content pages follow traversal order");

        // 聚合分页与总计：count 计命中行（一行多处只算一次）。
        var agg = Directory.CreateDirectory(Path.Combine(dir, "agg")).FullName;
        for (var i = 0; i < 5; i++) File.WriteAllText(Path.Combine(agg, $"g{i}.txt"), "AGG_HIT AGG_HIT\nnone\nAGG_HIT\n");
        var listed = new List<string>();
        var pages = new List<string>();
        cursor = null;
        for (var pageNo = 0; pageNo < 6; pageNo++)
        {
            var page = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", output_mode = "count", max_matches = 2, cursor });
            checks.Check(page.Success, "aggregate cursor page succeeds");
            pages.Add(page.Content);
            listed.AddRange(Listed(page.Content));
            cursor = Case17GrepEvidenceTests.ReadCursor(page.Content);
            if (cursor is null) break;
        }
        checks.Check(listed.SequenceEqual(Enumerable.Range(0, 5).Select(i => $"modes5/agg/g{i}.txt: 2")),
            "count pages list every file once with exact line counts");
        checks.Check(pages.Count == 3 && pages[0].Contains("[本页 2 个文件，4 行命中]") && pages[2].Contains("[本页 1 个文件，2 行命中]"),
            "aggregate pages carry per-page totals");
        var total = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", output_mode = "count" });
        checks.Check(total.Success && total.Content.EndsWith("[共 5 个文件，10 行命中]"), "a single aggregate page states the totals");
        var regexCount = await grep(new { pattern = "AGG_H.T", path = "modes5/agg", output_mode = "count" });
        checks.Check(regexCount.Success && regexCount.Content.EndsWith("[共 5 个文件，10 行命中]"), "regex probe counts are exact");

        var mixed = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", output_mode = "count", cursor = "3:modes5/agg/g0.txt" });
        checks.Check(!mixed.Success && mixed.Content.Contains("cursor 无效"), "a content cursor is rejected in aggregate mode");
        var unknown = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", output_mode = "count", max_files = 1 });
        checks.Check(!unknown.Success && unknown.Content.Contains("未知参数"),
            "未声明的参数报错而不是被静默忽略");
        var legacy = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", offset = 1 });
        checks.Check(!legacy.Success && legacy.Content.Contains("next_cursor"),
            "已移除的 offset 报错并指向 next_cursor");
    }

    /// <summary>
    /// 回归：.gitignore 与通配符必须使用轻量线性时间匹配器（零 RegexOptions.NonBacktracking），
    /// 遍历 600 个含 25 条规则的嵌套 .gitignore（15,000 条规则）时，托管堆与 LOH 增量受控且无 ReDoS。
    /// </summary>
    private static async Task CheckGlobEdgeCasesAndMemoryCeilingAsync(Checks checks)
    {
        var root = TestTemp.Create("gitignore-mem");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            void Write(string relative, string content = "HIT\n")
            {
                var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }

            // 复杂语义：转义 ! / 空格、** 结尾、**/ 前缀与中段、字符集范围、嵌套花括号、>64 NFA 状态长模式、病态多 ** 无回溯超时。
            Write("edge/.gitignore", "\\!bang.txt\n\\*.star\ntrail\\   \nfoo/**\n**/deep/*.tmp\n[a-c][!0-9].dat\n[]x]z.dat\n");
            foreach (var f in new[]
                     {
                         "edge/!bang.txt", "edge/keep.txt", "edge/foo/a.txt", "edge/foo/bar/b.txt",
                         "edge/a/deep/x.tmp", "edge/deep/y.tmp", "edge/deep/y.keep",
                         "edge/ax.dat", "edge/a1.dat", "edge/dx.dat", "edge/]z.dat", "edge/xz.dat", "edge/yz.dat",
                         "edge/long_segment_for_large_nfa_state_count_testing_0123456789_abcdef.cs"
                     })
                Write(f);

            var edgeGrep = await dispatcher.DispatchAsync(new("edge-grep", "grep_search",
                JsonSerializer.Serialize(new { path = "edge", pattern = "HIT", output_mode = "files_with_matches" })));
            var edgeFiles = Listed(edgeGrep.Content);
            checks.Check(edgeGrep.Success &&
                         !edgeFiles.Contains("edge/!bang.txt") &&
                         edgeFiles.Contains("edge/keep.txt") &&
                         !edgeFiles.Contains("edge/foo/a.txt") &&
                         !edgeFiles.Contains("edge/foo/bar/b.txt") &&
                         !edgeFiles.Contains("edge/a/deep/x.tmp") &&
                         !edgeFiles.Contains("edge/deep/y.tmp") &&
                         edgeFiles.Contains("edge/deep/y.keep") &&
                         !edgeFiles.Contains("edge/ax.dat") &&
                         edgeFiles.Contains("edge/a1.dat") &&
                         edgeFiles.Contains("edge/dx.dat") &&
                         !edgeFiles.Contains("edge/]z.dat") &&
                         !edgeFiles.Contains("edge/xz.dat") &&
                         edgeFiles.Contains("edge/yz.dat"),
                "gitignore handles escapes, foo/**, **/deep/*.tmp, negated ranges and leading ] classes (got " + string.Join(",", edgeFiles) + ")");

            // >64 NFA 状态（触发 IsMatchLarge）与嵌套花括号/空分支
            var largeGlob = await dispatcher.DispatchAsync(new("edge-large", "glob_files",
                JsonSerializer.Serialize(new
                {
                    path = "edge",
                    pattern = "long_segment_for_large_nfa_state_count_testing_0123456789_{xyz,{abc,def}def,abcdef}.{cs,}"
                })));
            checks.Check(largeGlob.Success && largeGlob.Content.Contains("long_segment_for_large_nfa_state_count_testing_0123456789_abcdef.cs"),
                "GlobMatcher handles >64 NFA states and nested braces accurately");

            // 病态多 ** 必须在线性时间内结束（无灾难性回溯）
            var sw = Stopwatch.StartNew();
            var pathological = await dispatcher.DispatchAsync(new("edge-redos", "glob_files",
                JsonSerializer.Serialize(new { path = "edge", pattern = "**/**/**/**/**/**/**/**/never-exists-xyz.bin" })));
            sw.Stop();
            checks.Check(pathological.Success && sw.Elapsed < TimeSpan.FromSeconds(2),
                $"pathological multi-** glob finishes in linear time ({sw.ElapsedMilliseconds}ms)");

            // 600 个嵌套 .gitignore × 25 条规则 = 15,000 条规则：此前 NonBacktracking Regex 会膨胀至数 GB 并击穿 LOH。
            var treeRoot = Path.Combine(root, "many");
            var sampleRules = string.Join('\n',
                "*.log", "*.tmp", "*.bak", "*.swp", "*.pyc", "*.pyo", "*.pyd", "*.min.js", "*.min.css", "*.map",
                "*.tsbuildinfo", "*.cache", ".env.*.local", "node_modules/", "dist/", "build/", "coverage/",
                "__pycache__/", "**/generated/*.g.cs", "sub_[0-9][0-9]/out/", "temp_?/*.dat",
                "!keep.log", "ignored.txt", "[ab]skip.txt", "nested/**/drop_*.bin");
            for (var i = 0; i < 600; i++)
            {
                var sub = Path.Combine(treeRoot, $"d{i:D4}");
                Directory.CreateDirectory(sub);
                File.WriteAllText(Path.Combine(sub, ".gitignore"), sampleRules + $"\nonly_{i:D4}_*.skip\n");
                File.WriteAllText(Path.Combine(sub, "keep.txt"), "ok\n");
                File.WriteAllText(Path.Combine(sub, "ignored.txt"), "no\n");
                File.WriteAllText(Path.Combine(sub, $"only_{i:D4}_1.skip"), "no\n");
            }

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var heapBefore = GC.GetTotalMemory(true);
            var lohBefore = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;

            var manyGlob = await dispatcher.DispatchAsync(new("many-glob", "glob_files",
                JsonSerializer.Serialize(new { path = "many", pattern = "**/*.{txt,skip}", max_results = 1000 })));

            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var heapAfter = GC.GetTotalMemory(true);
            var lohAfter = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
            var heapDeltaMb = (heapAfter - heapBefore) / (1024.0 * 1024.0);
            var lohDeltaMb = (lohAfter - lohBefore) / (1024.0 * 1024.0);

            var keptCount = manyGlob.Content.Split('\n').Count(line => line.EndsWith("/keep.txt", StringComparison.Ordinal));
            checks.Check(manyGlob.Success && keptCount == 600 &&
                         !manyGlob.Content.Contains("ignored.txt") && !manyGlob.Content.Contains(".skip"),
                $"600 nested .gitignore dirs honor all rules accurately (kept={keptCount})");
            checks.Check(heapDeltaMb < 64.0 && lohDeltaMb < 8.0,
                $"600 nested .gitignore files (~15,600 rules) stay within memory ceiling (heapDelta={heapDeltaMb:F2}MB, lohDelta={lohDeltaMb:F2}MB)");
            GC.KeepAlive(dispatcher);
        }
        finally { TestTemp.Delete(root); }
    }

    /// <summary>
    /// 回归：重复调用 ShadowGitHistory.CheckpointAsync（内部经 WorkspaceGit.Run 与 IgnoreChecker 多次启动 git）
    /// 必须显式释放子进程重定向流，不得在 Windows/.NET 11 上永久泄漏管道句柄。
    /// </summary>
    private static async Task CheckGitProcessHandleLeakAsync(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = TestTemp.Create("git-handle-leak");
        var data = TestTemp.Create("git-handle-data");
        try
        {
            File.WriteAllText(Path.Combine(root, "a.txt"), "init\n");
            checks.Check(ShadowGitHistory.TryCreate(root, data, out var history, out var reason) && history is not null,
                "ShadowGitHistory initializes for handle leak test: " + reason);

            // 预热 git 仓库与线程池句柄
            for (var i = 0; i < 3; i++)
            {
                File.WriteAllText(Path.Combine(root, "a.txt"), $"warm-{i}\n");
                await history!.CheckpointAsync(CancellationToken.None);
            }
            for (var g = 0; g < 3; g++) { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); }
            var current = Process.GetCurrentProcess();
            current.Refresh();
            var handlesBefore = current.HandleCount;

            // 连续 20 次检查点（约 80+ 次 git 子进程调用）
            for (var i = 0; i < 20; i++)
            {
                File.WriteAllText(Path.Combine(root, "a.txt"), $"step-{i}\n");
                await history!.CheckpointAsync(CancellationToken.None);
            }
            for (var g = 0; g < 3; g++) { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); }
            current.Refresh();
            var handlesAfter = current.HandleCount;
            var delta = handlesAfter - handlesBefore;
            checks.Check(delta < 20,
                $"20 ShadowGitHistory checkpoints (~80+ git subprocesses) do not leak OS pipe handles (before={handlesBefore}, after={handlesAfter}, delta={delta})");
        }
        finally
        {
            TestTemp.Delete(root);
            TestTemp.Delete(data);
        }
    }
}
