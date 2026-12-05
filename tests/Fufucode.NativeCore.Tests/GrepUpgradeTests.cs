using System.Text;
using System.Text.Json;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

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
        var span = await grep(new { pattern = "start.*end", path = ml, multiline = true, case_sensitive = true });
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
        var offset = await grep(new { pattern = "AGG_HIT", path = "modes5/agg", output_mode = "count", offset = 1 });
        checks.Check(!offset.Success && offset.Content.Contains("offset"), "offset stays content-only");
    }
}
