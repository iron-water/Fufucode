using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.NativeCore.Tests;

internal static class Case17GrepEvidenceTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("grep-evidence");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
            Task<PureToolResult> Search(string path, string pattern, int context = 0, int limit = 100, string? cursor = null) =>
                dispatcher.DispatchAsync(new("grep-test", "grep_search", JsonSerializer.Serialize(new { path, pattern,
                    context_lines = context, max_matches = limit, cursor }, options)));

            async Task<string[]> CollectMatchesAsync(string path, string pattern, int limit, int context = 0,
                bool ignoreCase = false)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var matches = new List<string>();
                string? cursor = null;
                for (var i = 0; i < 10; i++)
                {
                    var page = await dispatcher.DispatchAsync(new("grep-test", "grep_search",
                        JsonSerializer.Serialize(new
                        {
                            path, pattern, context_lines = context, max_matches = limit, cursor, ignore_case = ignoreCase
                        }, options)));
                    checks.Check(page.Success, $"cursor page {i + 1} succeeds for {path}");
                    checks.Check(page.Content == NativeAgentLoop.PruneForTest(page.Content),
                        "an entire grep page fits the model output budget");
                    foreach (var row in page.Content.Split('\n'))
                    {
                        var colon = row.IndexOf(": ", StringComparison.Ordinal);
                        if (colon > 0 && int.TryParse(row.AsSpan(0, colon), out _)) matches.Add(row.TrimEnd('\r'));
                    }
                    cursor = ReadCursor(page.Content);
                    if (cursor is null) return matches.ToArray();
                    checks.Check(seen.Add(cursor), "next_cursor advances without repeating a position");
                }
                throw new InvalidOperationException("Grep cursor did not reach the end of the fixture");
            }

            var path = Path.Combine(root, "trace.txt");
            var tag = "Release_Tag=7a9b2e";
            await File.WriteAllTextAsync(path, new string('a', 62000) + tag + new string('b', 38000));
            foreach (var pattern in new[] { "Release_Tag=", @"Release_Tag=\w{6}" })
            {
                var evidence = await Search(path, pattern);
                checks.Check(evidence.Success && NativeAgentLoop.PruneForTest(evidence.Content).Contains(tag),
                    "the matched value in the middle of a long line survives the tool-to-model boundary");
                checks.Check(evidence.Content.Length < 4096 && evidence.Content.Contains('…'), "long grep line is an explicitly bounded excerpt");
            }

            await File.WriteAllTextAsync(path, "before\nhit A\nhit B\nbetween\nhit C\nafter\nlast\n");
            var around = (await Search(path, "hit", context: 1)).Content;
            checks.Check(around.Contains("3 处命中") && around.Contains("2: hit A") && around.Contains("3: hit B") && around.Contains("5: hit C"),
                "overlapping windows still mark every matching line as a match");
            checks.Check(around.Split("4- between").Length == 2 && around.Contains("6- after"), "overlapping context emitted once in line order");
            var last = (await Search(path, "hit", context: 1, limit: 1)).Content;
            checks.Check(last.Contains("1- before") && last.Contains("3- hit B") && !last.Contains("4- between"), "last allowed hit gets its requested trailing context");
            checks.Check(ReadCursor(last) == "2:trace.txt", "the cursor points at the last hit, not the trailing context");
            var singleFile = await CollectMatchesAsync(path, "hit", limit: 1, context: 1);
            checks.Check(singleFile.SequenceEqual(new[] { "2: hit A", "3: hit B", "5: hit C" }),
                "paging an explicit file recovers every hit, including a hit previously shown only as context");
            checks.Check(!(await Search(path, "hit", cursor: "99:trace.txt")).Success,
                "a cursor beyond the end of a shortened file is rejected");
            checks.Check(!(await Search(path, "hit", cursor: "invalid")).Success,
                "invalid cursor arguments are rejected");
            var legacyOffset = await dispatcher.DispatchAsync(new("grep-legacy-offset", "grep_search",
                JsonSerializer.Serialize(new { path, pattern = "hit", offset = 1 })));
            checks.Check(!legacyOffset.Success && legacyOffset.Content.Contains("next_cursor"),
                "the removed offset argument is rejected with a cursor hint");

            var dir = Directory.CreateDirectory(Path.Combine(root, "pages")).FullName;
            foreach (var name in new[] { "a", "b", "c" }) await File.WriteAllTextAsync(Path.Combine(dir, name + ".txt"), "match\n");
            var visited = new List<string>();
            string? pageCursor = null;
            for (var pageNo = 0; pageNo < 3; pageNo++)
            {
                var page = (await Search(dir, "match", limit: 1, cursor: pageCursor)).Content;
                checks.Check(page.Contains("## pages/") && page.Split("## ").Length == 2,
                    "cursor page reaches exactly one file group: " + pageNo);
                visited.Add(page[page.IndexOf("## ", StringComparison.Ordinal)..].Split('\n')[0]);
                pageCursor = ReadCursor(page);
            }
            checks.Check(visited.SequenceEqual(new[] { "## pages/a.txt (1 处命中)", "## pages/b.txt (1 处命中)", "## pages/c.txt (1 处命中)" }),
                "cursor paging visits every file once in traversal order (got " + string.Join("|", visited) + ")");
            checks.Check(pageCursor is not null, "命中上限触发的末页仍给出 next_cursor");
            var beyond = await Search(dir, "match", limit: 1, cursor: pageCursor);
            checks.Check(beyond.Success && beyond.Content.StartsWith("未找到匹配项。", StringComparison.Ordinal),
                "再往后一页如实返回未命中，而不是重复上一页");

            var cursorDir = Directory.CreateDirectory(Path.Combine(root, "cursor-pages")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(cursorDir, "z-child")).FullName;
            await File.WriteAllLinesAsync(Path.Combine(cursorDir, "a.txt"), ["CURSOR_HIT A1", "CURSOR_HIT A2", "CURSOR_HIT A3"]);
            await File.WriteAllLinesAsync(Path.Combine(cursorDir, "b.txt"), ["no match", "CURSOR_HIT B2", "CURSOR_HIT B3"]);
            await File.WriteAllTextAsync(Path.Combine(nested, "c.txt"), "CURSOR_HIT C1\n");
            var expected = new[] { "1: CURSOR_HIT A1", "2: CURSOR_HIT A2", "3: CURSOR_HIT A3",
                "2: CURSOR_HIT B2", "3: CURSOR_HIT B3", "1: CURSOR_HIT C1" };
            foreach (var scope in new[] { "cursor-pages", "." })
            {
                var actual = await CollectMatchesAsync(scope, "CURSOR_HIT", limit: 2);
                checks.Check(actual.SequenceEqual(expected), $"cursor spans files and directories without loss in {scope}");
            }
            checks.Check(!(await Search(path, "hit", cursor: "1:cursor-pages/a.txt")).Success,
                "a cursor cannot select a file outside the query scope");

            var budgetFile = Path.Combine(root, "budget.txt");
            var longMatch = "BUDGET_HIT " + new string('x', 500);
            await File.WriteAllLinesAsync(budgetFile, Enumerable.Repeat(longMatch, 200));
            var budgetPage = await Search(budgetFile, "BUDGET_HIT", context: 20, limit: 1000);
            checks.Check(budgetPage.Success && ReadCursor(budgetPage.Content) is not null,
                "the output budget also emits a cursor before the match limit is reached");
            var budgetMatches = await CollectMatchesAsync(budgetFile, "BUDGET_HIT", limit: 1000, context: 20);
            checks.Check(budgetMatches.SequenceEqual(Enumerable.Range(1, 200).Select(i => $"{i}: {longMatch}")),
                "no match is lost to model-output pruning, even with long lines and context");

            await CheckScopedTraversalAsync(checks, root, dispatcher);
            await CheckOutputModesAsync(checks, root, dispatcher);
            await CheckParallelPrefilterAsync(checks, root, dispatcher, CollectMatchesAsync);
            await CheckWildcardsAsync(checks, root, dispatcher);
            await GrepUpgradeTests.RunAsync(checks);
            await GrepAlignmentTests.RunAsync(checks);
            CheckManagedWorkspaceBoundary(checks, root);
        }
        finally { TestTemp.Delete(root); }
    }

    /// <summary>output_mode 三态与二进制跳过：聚合模式只列文件/计数，二进制不参与文本检索。</summary>
    private static async Task CheckOutputModesAsync(Checks checks, string root, ProductionToolDispatcher dispatcher)
    {
        var modes = Directory.CreateDirectory(Path.Combine(root, "modes")).FullName;
        await File.WriteAllLinesAsync(Path.Combine(modes, "a.txt"), ["MODE_HIT 1", "MODE_HIT 2", "no"]);
        await File.WriteAllLinesAsync(Path.Combine(modes, "b.txt"), ["MODE_HIT 3"]);
        await File.WriteAllLinesAsync(Path.Combine(modes, "c.txt"), ["no match"]);

        var files = await dispatcher.DispatchAsync(new("mode-files", "grep_search",
            JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", output_mode = "files_with_matches" })));
        checks.Check(files.Success && files.Content.Contains("modes/a.txt") && files.Content.Contains("modes/b.txt")
                     && !files.Content.Contains("MODE_HIT") && !files.Content.Contains("c.txt"),
            "files_with_matches lists only matching files without hit lines");

        var counts = await dispatcher.DispatchAsync(new("mode-count", "grep_search",
            JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", output_mode = "count" })));
        checks.Check(counts.Success && counts.Content.Contains("modes/a.txt: 2") && counts.Content.Contains("modes/b.txt: 1"),
            "count reports per-file hit totals");

        checks.Check(!(await dispatcher.DispatchAsync(new("mode-bad", "grep_search",
                    JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", output_mode = "files" })))).Success,
            "an unknown output_mode is rejected");
        checks.Check(!(await dispatcher.DispatchAsync(new("mode-cursor", "grep_search",
                    JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", output_mode = "count", cursor = "1:modes/a.txt" })))).Success,
            "aggregate output modes reject a content cursor");
        checks.Check(!(await dispatcher.DispatchAsync(new("mode-offset", "grep_search",
                    JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", offset = 1 })))).Success,
            "the removed offset argument is rejected instead of silently ignored");

        // 前 8 KiB 含 NUL 就是二进制：不能作为文本参与匹配。
        byte[] binaryBytes = [0x00, 0x01, 0x02, 0x00, (byte)'M', (byte)'O', (byte)'D', (byte)'E', (byte)'_', (byte)'H', (byte)'I', (byte)'T'];
        await File.WriteAllBytesAsync(Path.Combine(modes, "bin.dat"), binaryBytes);
        var skipped = await dispatcher.DispatchAsync(new("mode-binary", "grep_search",
            JsonSerializer.Serialize(new { path = "modes", pattern = "MODE_HIT", output_mode = "files_with_matches" })));
        checks.Check(skipped.Success && !skipped.Content.Contains("bin.dat") && skipped.Content.Contains("二进制文件"),
            "binary files are skipped and reported instead of matching as text");
    }

    /// <summary>并行预筛：跨多批、块边界与大小写都不能丢命中，且顺序与串行遍历一致。</summary>
    private static async Task CheckParallelPrefilterAsync(Checks checks, string root, ProductionToolDispatcher dispatcher,
        Func<string, string, int, int, bool, Task<string[]>> collect)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "parallel")).FullName;
        int[] hits = [3, 40, 41, 130, 299];
        for (var i = 0; i < 300; i++)
            await File.WriteAllTextAsync(Path.Combine(dir, $"f{i:D3}.txt"),
                hits.Contains(i) ? $"noise\nPAR_HIT {i}\n" : "noise only\n");
        // 字面量正好跨越 64K 字符分块边界，且大小写不同（需配合 ignore_case）。
        await File.WriteAllTextAsync(Path.Combine(dir, "z-boundary.txt"),
            new string('a', 64 * 1024 - 3) + "par_hit boundary\n");

        var expected = hits.Select(i => $"2: PAR_HIT {i}").Append("1: " + new string('a', 64 * 1024 - 3)).ToArray();
        var paged = await collect("parallel", "PAR_HIT", 1, 0, true);
        checks.Check(paged.Length == expected.Length && paged.Take(hits.Length).SequenceEqual(expected.Take(hits.Length)) &&
                     paged[^1].Contains("par_hit boundary"),
            "parallel prefilter keeps every hit in traversal order across batches and chunk boundaries");

        var files = await dispatcher.DispatchAsync(new("parallel-files", "grep_search",
            JsonSerializer.Serialize(new
            {
                path = "parallel", pattern = "PAR_HIT", output_mode = "files_with_matches", ignore_case = true
            })));
        checks.Check(files.Success && files.Content.Split('\n').Count(line => line.EndsWith(".txt")) == hits.Length + 1 &&
                     files.Content.EndsWith($"[共 {hits.Length + 1} 个文件]"),
            "files_with_matches over many batches lists exactly the matching files");

        var regex = await dispatcher.DispatchAsync(new("parallel-regex", "grep_search",
            JsonSerializer.Serialize(new { path = "parallel", pattern = @"PAR_HIT \d{3}", output_mode = "count" })));
        checks.Check(regex.Success && regex.Content.Contains("parallel/f130.txt: 1") && regex.Content.Contains("parallel/f299.txt: 1") &&
                     !regex.Content.Contains("f040.txt") && !regex.Content.Contains("z-boundary.txt"),
            "regex prefilter matches per line case-sensitively by default");
    }

    /// <summary>grep 的 glob 与 glob_files 共用通配符翻译：花括号、字符集、? 不跨目录、反斜杠分隔符。</summary>
    private static async Task CheckWildcardsAsync(Checks checks, string root, ProductionToolDispatcher dispatcher)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "wild", "sub")).FullName;
        foreach (var name in new[] { "a.cs", "b.xaml", "c.md", "d1.txt", "dx.txt" })
            await File.WriteAllTextAsync(Path.Combine(dir, name), "WILD_HIT\n");

        async Task<string> Grep(string glob) => (await dispatcher.DispatchAsync(new("wild-grep", "grep_search",
            JsonSerializer.Serialize(new { path = "wild", pattern = "WILD_HIT", glob, output_mode = "files_with_matches" })))).Content;
        async Task<PureToolResult> Glob(string pattern) => await dispatcher.DispatchAsync(new("wild-glob", "glob_files",
            JsonSerializer.Serialize(new { path = "wild", pattern })));

        var braces = await Grep("*.{cs,xaml}");
        checks.Check(braces.Contains("sub/a.cs") && braces.Contains("sub/b.xaml") && !braces.Contains("c.md"),
            "grep glob expands {a,b} alternatives instead of matching them literally");
        var classes = await Grep("d[0-9].txt");
        checks.Check(classes.Contains("d1.txt") && !classes.Contains("dx.txt"), "grep glob supports character classes");
        var negated = await Grep("d[!0-9].txt");
        checks.Check(negated.Contains("dx.txt") && !negated.Contains("d1.txt"), "grep glob supports negated character classes");

        var nested = await Glob(@"**\sub\*.{md,txt}");
        checks.Check(nested.Success && nested.Content.Contains("sub/c.md") && nested.Content.Contains("sub/d1.txt") &&
                     !nested.Content.Contains("a.cs"),
            "glob_files accepts backslash separators and nested braces");
        var question = await Glob("wild?sub/*.cs");
        checks.Check(question.Success && !question.Content.Contains("a.cs"), "? never crosses a directory separator");
        checks.Check(!(await Glob("*.{cs")).Success && !(await Glob("[abc")).Success,
            "unbalanced braces and brackets are rejected instead of silently matching nothing");

        // 模式可以相对 path 书写，与相对工作区根等价。
        var scoped = await Glob("sub/*.cs");
        checks.Check(scoped.Success && scoped.Content.Trim() == "wild/sub/a.cs", "glob_files pattern may be relative to path");
        checks.Check((await Grep("sub/*.{cs,md}")).Contains("wild/sub/c.md"), "grep glob may be relative to path");

        var exact = await dispatcher.DispatchAsync(new("wild-exact", "glob_files",
            JsonSerializer.Serialize(new { path = "wild", pattern = "*.txt", max_results = 2 })));
        checks.Check(exact.Success && !exact.Content.Contains("截断"), "exactly max_results files is not reported as truncated");
        var cut = await dispatcher.DispatchAsync(new("wild-cut", "glob_files",
            JsonSerializer.Serialize(new { path = "wild", pattern = "*", max_results = 2 })));
        checks.Check(cut.Success && cut.Content.StartsWith("wild/sub/a.cs\nwild/sub/b.xaml\n") && cut.Content.Contains("截断"),
            "a truncated subtree listing keeps the first entries in sorted traversal order");
    }

    internal static string? ReadCursor(string page)
    {
        const string prefix = "next_cursor: ";
        var line = page[(page.LastIndexOf('\n') + 1)..];
        return line.StartsWith(prefix, StringComparison.Ordinal) ? JsonSerializer.Deserialize<string>(line[prefix.Length..]) : null;
    }

    private static void CheckManagedWorkspaceBoundary(Checks checks, string root)
    {
        var data = Path.Combine(root, "AppData", "managed-data");
        var tree = Directory.CreateDirectory(Path.Combine(data, "workspaces", "candidate", "tree")).FullName;
        var policy = new SecurityPolicyStore(data);
        policy.Update(settings => settings with { Enabled = true });
        var ordinary = new SecurityPolicyEvaluator(policy, tree);
        var managed = new SecurityPolicyEvaluator(policy, tree) { ManagedWorkspaceRoot = tree };
        PureToolCall Call(string tool, string path) => new("managed-boundary", tool, JsonSerializer.Serialize(new { path }));

        checks.Check(ordinary.Evaluate(Call("edit_file", "source.cs")).Action == SecurityAction.Deny,
            "ordinary sessions cannot write inside app data");
        checks.Check(managed.Evaluate(Call("edit_file", "source.cs")).Action == SecurityAction.Allow,
            "host-bound worktree can edit its own files inside app data");
        checks.Check(managed.Evaluate(Call("read_file", "../manifest.json")).Action == SecurityAction.Deny &&
                     managed.Evaluate(Call("read_file", ".git:1")).Action == SecurityAction.Deny,
            "the worktree cannot read sibling app data or Git metadata");
        policy.Update(settings => settings with
        {
            Enabled = true,
            FileRules = [new FileSecurityRule(Path.Combine(tree, "source.cs"), Write: SecurityAction.Deny)]
        });
        checks.Check(managed.Evaluate(Call("edit_file", "source.cs")).Action == SecurityAction.Deny,
            "host-bound worktrees still enforce absolute user rules targeting their files");
        policy.Update(settings => settings with { Enabled = false });
        checks.Check(managed.Evaluate(Call("write_file", Path.Combine(root, "outside.cs"))).Action == SecurityAction.Deny,
            "disabling user policy does not remove the host worktree boundary");
    }

    private static async Task CheckScopedTraversalAsync(Checks checks, string root, ProductionToolDispatcher dispatcher)
    {
        var scope = Directory.CreateDirectory(Path.Combine(root, "scoped")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "scoped/ignored.cs\n");
        await File.WriteAllTextAsync(Path.Combine(root, "root-only.cs"), "SCOPED_ROOT_ONLY SCOPED_NEW");
        await File.WriteAllTextAsync(Path.Combine(unrelated, "outside.cs"), "SCOPED_SIBLING_ONLY SCOPED_NEW");
        await File.WriteAllTextAsync(Path.Combine(scope, "old.cs"), "SCOPED_OLD");
        await File.WriteAllTextAsync(Path.Combine(scope, "ignored.cs"), "SCOPED_IGNORED");
        await File.WriteAllTextAsync(Path.Combine(scope, "blocked.cs"), "SCOPED_BLOCKED");

        // Prime the root index, then add a file below the scoped directory without changing
        // the workspace root timestamp. Scoped tools must still see it immediately.
        var primed = await dispatcher.DispatchAsync(new("scope-prime", "grep_search",
            JsonSerializer.Serialize(new { path = ".", pattern = "SCOPED_" })));
        checks.Check(primed.Success && primed.Content.Contains("scoped/old.cs"),
            "root grep primes the workspace index before scoped freshness checks");
        await File.WriteAllTextAsync(Path.Combine(scope, "new.cs"), "SCOPED_NEW");

        var grep = await ScopedDispatchWithinAsync(checks, dispatcher, "grep_search",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "SCOPED_NEW" }),
            "scoped grep");
        checks.Check(grep.Success && grep.Content.Contains("scoped/new.cs") &&
                     !grep.Content.Contains("root-only.cs") && !grep.Content.Contains("outside.cs"),
            "scoped grep sees a new child file and excludes root/sibling content");

        var glob = await ScopedDispatchWithinAsync(checks, dispatcher, "glob_files",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "*.cs" }),
            "scoped glob");
        checks.Check(glob.Success && glob.Content.Contains("scoped/new.cs") &&
                     !glob.Content.Contains("root-only.cs") && !glob.Content.Contains("outside.cs") &&
                     !glob.Content.Contains("scoped/ignored.cs"),
            "scoped glob sees a new child file, honors gitignore, and excludes root/sibling content");
        var ignoredGrep = await dispatcher.DispatchAsync(new("scope-ignored-grep", "grep_search",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "SCOPED_IGNORED" })));
        checks.Check(ignoredGrep.Success && !ignoredGrep.Content.Contains("ignored.cs"),
            "scoped grep honors gitignore");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await checks.ThrowsAsync<OperationCanceledException>(() =>
                    dispatcher.DispatchAsync(new("scope-cancel-grep", "grep_search",
                        JsonSerializer.Serialize(new { path = "scoped", pattern = "SCOPED_" })), cancelled.Token),
                "scoped grep propagates cancellation");
            await checks.ThrowsAsync<OperationCanceledException>(() =>
                    dispatcher.DispatchAsync(new("scope-cancel-glob", "glob_files",
                        JsonSerializer.Serialize(new { path = "scoped", pattern = "*.cs" })), cancelled.Token),
                "scoped glob propagates cancellation");
        }

        var policyRoot = Path.Combine(root, ".security-policy");
        var policy = new SecurityPolicyStore(policyRoot);
        var rules = new List<FileSecurityRule>
        {
            new("scoped/blocked.cs", SecurityAction.Deny, SecurityAction.Deny, SecurityAction.Deny)
        };
        for (var index = 0; index < 600; index++)
            rules.Add(new FileSecurityRule($"policy-only/{index:D3}/**",
                SecurityAction.Allow, SecurityAction.Allow, SecurityAction.Allow));
        policy.Update(settings => settings with
        {
            Enabled = true,
            FileRules = rules
        });
        dispatcher.SecurityEvaluator = new SecurityPolicyEvaluator(policy, root);

        var deniedGrep = await dispatcher.DispatchAsync(new("scope-sec-grep", "grep_search",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "SCOPED_BLOCKED" })));
        checks.Check(deniedGrep.Success && !deniedGrep.Content.Contains("blocked.cs"),
            "scoped grep keeps the security evaluator boundary");
        var deniedGlob = await dispatcher.DispatchAsync(new("scope-sec-glob", "glob_files",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "blocked.cs" })));
        checks.Check(deniedGlob.Success && !deniedGlob.Content.Contains("blocked.cs"),
            "scoped glob keeps the security evaluator boundary");

        // Each file name forces another security-policy read. A workspace-wide index would
        // touch all of these entries; the scoped path must complete without enumerating them.
        for (var directory = 0; directory < 20; directory++)
        {
            var child = Directory.CreateDirectory(Path.Combine(unrelated, directory.ToString("D3"))).FullName;
            for (var file = 0; file < 10; file++)
                File.Create(Path.Combine(child, $"{file:D3}.txt")).Dispose();
        }

        var boundedGrep = await ScopedDispatchWithinAsync(checks, dispatcher, "grep_search",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "SCOPED_NEW" }),
            "bounded scoped grep");
        checks.Check(boundedGrep.Success && boundedGrep.Content.Contains("scoped/new.cs"),
            "scoped grep completes under a small timeout despite a large unrelated sibling tree");
        var boundedGlob = await ScopedDispatchWithinAsync(checks, dispatcher, "glob_files",
            JsonSerializer.Serialize(new { path = "scoped", pattern = "new.cs" }),
            "bounded scoped glob");
        checks.Check(boundedGlob.Success && boundedGlob.Content.Contains("scoped/new.cs"),
            "scoped glob completes under a small timeout despite a large unrelated sibling tree");
    }

    private static async Task<PureToolResult> ScopedDispatchWithinAsync(Checks checks,
        ProductionToolDispatcher dispatcher, string tool, string arguments, string label)
    {
        var timeout = TimeSpan.FromSeconds(2);
        using var cts = new CancellationTokenSource(timeout);
        var started = Stopwatch.StartNew();
        var task = dispatcher.DispatchAsync(new("scope-bounded", tool, arguments), cts.Token);
        try
        {
            var result = await task.WaitAsync(timeout);
            started.Stop();
            checks.Check(started.Elapsed < timeout, $"{label} finishes within {timeout.TotalSeconds:0}s");
            return result;
        }
        catch (TimeoutException)
        {
            cts.Cancel();
            try { await task; } catch (OperationCanceledException) { }
            throw new InvalidOperationException($"FAIL {label} exceeded {timeout.TotalSeconds:0}s");
        }
    }
}
