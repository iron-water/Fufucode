using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>
/// grep_search 与 ripgrep 对齐后的参数面：默认大小写敏感、word/line 边界、反选、only_matching、
/// glob 数组与否定、type 预置类型、max_filesize、UTF-16 文本，以及改名/移除参数必须显式报错。
/// </summary>
internal static class GrepAlignmentTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("grep-align");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);

            async Task<PureToolResult> Grep(object args) =>
                await dispatcher.DispatchAsync(new("align", "grep_search", JsonSerializer.Serialize(args)));

            async Task<string[]> ListFiles(object args) =>
                (await Grep(args)).Content.Split('\n')
                    .Where(line => line.Length > 0 && !line.StartsWith('[') && !line.StartsWith("next_cursor", StringComparison.Ordinal))
                    .Select(line => line.TrimEnd('\r')).OrderBy(line => line, StringComparer.Ordinal).ToArray();

            void Write(string relative, string content)
            {
                var full = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, content);
            }

            await CheckCaseSensitivityAsync(checks, Grep);
            await CheckBoundariesAsync(checks, Grep, Write);
            await CheckGlobsAndTypesAsync(checks, Grep, Write, ListFiles);
            await CheckFileSizeAndEncodingAsync(checks, Grep, Write);
            await CheckParameterContractAsync(checks, Grep);
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task CheckCaseSensitivityAsync(Checks checks, Func<object, Task<PureToolResult>> grep)
    {
        var file = "case.txt";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.Combine(Directory.GetCurrentDirectory())) ?? ".", file), "");
        var path = Path.Combine(TestTemp.Create("grep-align-case"), "case.txt");
        try
        {
            await File.WriteAllTextAsync(path, "Needle\n");
            var sensitive = await grep(new { path, pattern = "needle" });
            checks.Check(sensitive.Success && sensitive.Content.StartsWith("未找到匹配项。", StringComparison.Ordinal),
                "大小写默认敏感（同 ripgrep）：needle 不命中 Needle");
            var insensitive = await grep(new { path, pattern = "needle", ignore_case = true });
            checks.Check(insensitive.Success && insensitive.Content.Contains("1: Needle"), "ignore_case: true 恢复不区分大小写");
        }
        finally { TestTemp.Delete(Path.GetDirectoryName(path)!); }
    }

    private static async Task CheckBoundariesAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        write("bound/b.txt", "cat\nconcatenate\nconcatenation\ncat.\nCAT\n");

        var word = await grep(new { path = "bound", pattern = "cat", word = true });
        checks.Check(word.Success && word.Content.Contains("b.txt (2 处命中)") && word.Content.Contains("1: cat") &&
                     word.Content.Contains("4: cat.") && !word.Content.Contains("concatenate"),
            "word: 命中两侧必须是非单词字符");

        var line = await grep(new { path = "bound", pattern = "cat", line = true });
        checks.Check(line.Success && line.Content.Contains("(1 处命中)") && line.Content.Contains("1: cat") &&
                     !line.Content.Contains("4: cat."),
            "line: 整行匹配，带标点的行不算命中");

        var lineLiteral = await grep(new { path = "bound", pattern = "cat.", literal = true, line = true });
        checks.Check(lineLiteral.Success && lineLiteral.Content.Contains("4: cat.") && lineLiteral.Content.Contains("(1 处命中)"),
            "line 与 literal 组合按整行原文匹配");

        var invert = await grep(new { path = "bound", pattern = "^cat$", invert_match = true });
        checks.Check(invert.Success && invert.Content.Contains("2: concatenate") && invert.Content.Contains("5: CAT") &&
                     !invert.Content.Contains("1: cat\n"),
            "invert_match 输出不匹配的行");

        var onlyMatching = await grep(new { path = "bound", pattern = "c.t", only_matching = true });
        checks.Check(onlyMatching.Success && onlyMatching.Content.Contains("1: cat") &&
                     onlyMatching.Content.Contains("2: cat") && onlyMatching.Content.Contains("3: cat") &&
                     onlyMatching.Content.Contains("4: cat"),
            "only_matching 逐处输出命中文本（每种一行一处）");

        write("bound/multi.txt", "AAA AAA AAA\n");
        var multi = await grep(new { path = "bound/multi.txt", pattern = "AAA", only_matching = true });
        checks.Check(multi.Success && multi.Content.Contains("(3 处命中)") &&
                     multi.Content.Split("1: AAA").Length == 4,
            "only_matching 一行多处逐处输出且计数一致");

        var rejectWordLine = await grep(new { path = "bound", pattern = "cat", word = true, line = true });
        checks.Check(!rejectWordLine.Success && rejectWordLine.Content.Contains("不能同时使用"),
            "word 与 line 同时给出时明确拒绝");
        var rejectInvertOnly = await grep(new { path = "bound", pattern = "cat", invert_match = true, only_matching = true });
        checks.Check(!rejectInvertOnly.Success && rejectInvertOnly.Content.Contains("不能同时使用"),
            "invert_match 与 only_matching 同时给出时明确拒绝");
        var rejectMultiline = await grep(new { path = "bound", pattern = "cat", multiline = true, invert_match = true });
        checks.Check(!rejectMultiline.Success && rejectMultiline.Content.Contains("multiline"),
            "multiline 与逐行语义参数同时给出时明确拒绝");
    }

    private static async Task CheckGlobsAndTypesAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write, Func<object, Task<string[]>> listFiles)
    {
        write("tree/keep.cs", "TREE_HIT\n");
        write("tree/keep.md", "TREE_HIT\n");
        write("tree/skip.cs", "TREE_HIT\n");
        write("tree/nested/deep.cs", "TREE_HIT\n");
        write("tree/nested/note.txt", "TREE_HIT\n");

        var single = await listFiles(new { path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", glob = "*.cs" });
        checks.Check(single.SequenceEqual(["tree/keep.cs", "tree/nested/deep.cs", "tree/skip.cs"]),
            "glob 不含 / 时按文件名匹配任意深度，与 rg --glob 一致（got " + string.Join(",", single) + "）");

        var anchored = await listFiles(new { path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", glob = "nested/*.cs" });
        checks.Check(anchored.SequenceEqual(["tree/nested/deep.cs"]),
            "glob 含 / 时锚定在检索起点（got " + string.Join(",", anchored) + "）");

        var array = await listFiles(new
        {
            path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", glob = new[] { "*.cs", "*.md" }
        });
        checks.Check(array.SequenceEqual(["tree/keep.cs", "tree/keep.md", "tree/nested/deep.cs", "tree/skip.cs"]),
            "glob 支持数组，多个正向模式取并集（got " + string.Join(",", array) + "）");

        var negated = await listFiles(new
        {
            path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", glob = new[] { "*.cs", "!skip.cs" }
        });
        checks.Check(negated.SequenceEqual(["tree/keep.cs", "tree/nested/deep.cs"]),
            "glob 的 ! 前缀排除，后出现的模式覆盖先出现的（got " + string.Join(",", negated) + "）");

        var types = await listFiles(new { path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", type = "md" });
        checks.Check(types.SequenceEqual(["tree/keep.md"]), "type 按预置类型筛扩展名（got " + string.Join(",", types) + "）");

        var typeArray = await listFiles(new
        {
            path = "tree", pattern = "TREE_HIT", output_mode = "files_with_matches", type = new[] { "cs", "txt" }
        });
        checks.Check(typeArray.SequenceEqual(["tree/keep.cs", "tree/nested/deep.cs", "tree/nested/note.txt", "tree/skip.cs"]),
            "type 支持数组，多个类型取并集（got " + string.Join(",", typeArray) + "）");

        var unknownType = await grep(new { path = "tree", pattern = "TREE_HIT", type = "nosuchtype" });
        checks.Check(!unknownType.Success && unknownType.Content.Contains("未知的 type") && unknownType.Content.Contains("cs"),
            "未知 type 如实报错并列出可用类型");

        var badGlob = await grep(new { path = "tree", pattern = "TREE_HIT", glob = "[abc" });
        checks.Check(!badGlob.Success && badGlob.Content.Contains("无效的 glob"), "非法 glob 报错而不是静默不匹配");

        var scopedAnchored = await listFiles(new
        {
            path = "tree/nested", pattern = "TREE_HIT", output_mode = "files_with_matches", glob = "*.cs"
        });
        checks.Check(scopedAnchored.SequenceEqual(["tree/nested/deep.cs"]),
            "检索起点改变时 basename 模式仍按文件名匹配（got " + string.Join(",", scopedAnchored) + "）");
    }

    private static async Task CheckFileSizeAndEncodingAsync(Checks checks, Func<object, Task<PureToolResult>> grep,
        Action<string, string> write)
    {
        var big = string.Concat(Enumerable.Repeat("x", 4096)) + "SIZE_HIT\n";
        write("size/big.txt", big);
        write("size/small.txt", "SIZE_HIT\n");

        var limited = await grep(new { path = "size", pattern = "SIZE_HIT", output_mode = "files_with_matches", max_filesize = "1K" });
        checks.Check(limited.Success && limited.Content.Contains("size/small.txt") && !limited.Content.Contains("big.txt") &&
                     limited.Content.Contains("超过 1KB"),
            "max_filesize 收窄单文件上限并说明被跳过的文件");

        var relaxed = await grep(new { path = "size", pattern = "SIZE_HIT", output_mode = "files_with_matches", max_filesize = 1 << 20 });
        checks.Check(relaxed.Success && relaxed.Content.Contains("size/big.txt"), "max_filesize 接受字节数");

        var badSize = await grep(new { path = "size", pattern = "SIZE_HIT", max_filesize = "5MB!" });
        checks.Check(!badSize.Success && badSize.Content.Contains("max_filesize"), "非法 max_filesize 报错");

        // UTF-16 带 BOM 的文件按 BOM 解码（二进制嗅探放行，读取也必须放行）。
        var utf16 = Path.Combine(TestTemp.Create("grep-align-utf16"), "utf16.txt");
        try
        {
            await File.WriteAllTextAsync(utf16, "UTF16_HIT 中文\n", Encoding.Unicode);
            var hit = await grep(new { path = utf16, pattern = "UTF16_HIT" });
            checks.Check(hit.Success && hit.Content.Contains("中文"), "UTF-16（带 BOM）文件按 BOM 解码后仍可命中");
        }
        finally { TestTemp.Delete(Path.GetDirectoryName(utf16)!); }
    }

    private static async Task CheckParameterContractAsync(Checks checks, Func<object, Task<PureToolResult>> grep)
    {
        var caseSensitive = await grep(new { pattern = "x", case_sensitive = false });
        checks.Check(!caseSensitive.Success && caseSensitive.Content.Contains("ignore_case"),
            "已移除的 case_sensitive 报错并指向 ignore_case");

        var offset = await grep(new { pattern = "x", offset = 1 });
        checks.Check(!offset.Success && offset.Content.Contains("next_cursor"),
            "已移除的 offset 报错并指向 next_cursor");

        var renamed = await grep(new { pattern = "x", include = "*.cs" });
        checks.Check(!renamed.Success && renamed.Content.Contains("glob"), "旧参数 include 报错并指向 glob");

        var unknown = await grep(new { pattern = "x", regex = true });
        checks.Check(!unknown.Success && unknown.Content.Contains("未知参数") && unknown.Content.Contains("ignore_case"),
            "未知参数报错并列出支持列表");
    }
}
