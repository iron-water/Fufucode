using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core.Backend;
using Fufucode.Core.Security;

namespace Fufucode.NativeCore.Tests;

internal static class Case17GrepEvidenceTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("grep-evidence");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            Task<PureToolResult> Search(string path, string pattern, int context = 0, int limit = 100, int offset = 0) =>
                dispatcher.DispatchAsync(new("grep-test", "grep_search", JsonSerializer.Serialize(new { path, pattern,
                    context_lines = context, max_matches = limit, offset })));

            var path = Path.Combine(root, "trace.txt");
            var tag = "Release_Tag=7a9b2e";
            await File.WriteAllTextAsync(path, new string('a', 62000) + tag + new string('b', 38000));
            foreach (var pattern in new[] { "release_tag=", @"Release_Tag=\w{6}" })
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

            var dir = Directory.CreateDirectory(Path.Combine(root, "pages")).FullName;
            foreach (var name in new[] { "a", "b", "c" }) await File.WriteAllTextAsync(Path.Combine(dir, name + ".txt"), "match\n");
            for (var offset = 0; offset < 3; offset++)
            {
                var page = (await Search(dir, "match", limit: 1, offset: offset)).Content;
                checks.Check(page.Contains($"## pages/{(char)('a' + offset)}.txt") && page.Split("## ").Length == 2,
                    "file offset reaches the next unique group: " + offset);
                if (offset < 2) checks.Check(page.Contains($"offset: {offset + 1}"), "full page supplies an advancing file cursor");
            }
            checks.Check(!(await Search(dir, "match", limit: 1, offset: int.MaxValue)).Content.Contains("## "),
                "large offset cannot overflow or allocate proportional to the offset");

            await CheckScopedTraversalAsync(checks, root, dispatcher);
            CheckManagedWorkspaceBoundary(checks, root);
        }
        finally { TestTemp.Delete(root); }
    }

    private static void CheckManagedWorkspaceBoundary(Checks checks, string root)
    {
        var data = Path.Combine(root, "AppData", "managed-data");
        var tree = Directory.CreateDirectory(Path.Combine(data, "workspaces", "candidate", "tree")).FullName;
        var policy = new SecurityPolicyStore(data);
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
