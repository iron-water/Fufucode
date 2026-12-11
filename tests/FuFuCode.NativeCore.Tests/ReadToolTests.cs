using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>read_file / list_dir：页预算、越界回退、编码错误、共享读、选区钳制、空结果口径。</summary>
internal static class ReadToolTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("read-tools");
        try
        {
            var dispatcher = new ProductionToolDispatcher(root);
            Task<PureToolResult> Read(object args) =>
                dispatcher.DispatchAsync(new("read-test", "read_file", JsonSerializer.Serialize(args)));

            // 分页有字符预算：一页不会大到被循环层折叠中段，并给出可续读的 offset。
            var wide = Path.Combine(root, "wide.txt");
            await File.WriteAllLinesAsync(wide, Enumerable.Range(1, 3000).Select(i => $"row {i:D5} " + new string('w', 80)));
            var page = await Read(new { path = "wide.txt", offset = 1, limit = 2000 });
            checks.Check(page.Success && page.Content == NativeAgentLoop.PruneForTest(page.Content),
                "a paged read fits the loop budget without middle folding");
            var hint = System.Text.RegularExpressions.Regex.Match(page.Content, @"本页已达输出上限，读取至第 (\d+) 行。使用 offset: (\d+)");
            checks.Check(hint.Success && int.Parse(hint.Groups[2].Value) == int.Parse(hint.Groups[1].Value) + 1 &&
                         page.Content.Contains($"{hint.Groups[1].Value}\trow {int.Parse(hint.Groups[1].Value):D5}"),
                "the budget stop names the last emitted line and the next offset");

            // 跟着续读提示走完整个文件，行不丢不重。
            var seen = new List<int>();
            var offset = 1;
            for (var guard = 0; guard < 20; guard++)
            {
                var next = await Read(new { path = "wide.txt", offset, limit = 5000 });
                foreach (var line in next.Content.Split('\n'))
                {
                    var tab = line.IndexOf('\t');
                    if (tab > 0 && int.TryParse(line.AsSpan(0, tab), out var n)) seen.Add(n);
                }
                var more = System.Text.RegularExpressions.Regex.Match(next.Content, @"使用 offset: (\d+)");
                if (!more.Success) break;
                offset = int.Parse(more.Groups[1].Value);
            }
            checks.Check(seen.SequenceEqual(Enumerable.Range(1, 3000)), "following continuation hints reads every line exactly once");

            // 越界回退：末尾长行也要截断，总量受页预算约束。
            var longTail = Path.Combine(root, "long-tail.txt");
            await File.WriteAllLinesAsync(longTail, Enumerable.Range(1, 300).Select(i => $"T{i} " + new string('t', 20_000)));
            var past = await Read(new { path = "long-tail.txt", offset = 9999 });
            checks.Check(past.Success && past.Content.Contains("超出文件总行数（共 300 行）") && past.Content.Contains("300\tT300") &&
                         past.Content.Contains("已截断") && past.Content == NativeAgentLoop.PruneForTest(past.Content),
                "out-of-range offset returns a bounded tail with capped long lines");
            var shortTail = await Read(new { path = "wide.txt", offset = 9999 });
            checks.Check(shortTail.Content.Contains("最后 200 行") && shortTail.Content.Contains("2801\trow 02801") &&
                         !shortTail.Content.Contains("2800\trow"), "short-line tail still returns the last 200 lines");

            // 非 UTF-8 文本在每条读取路径上都给出明确错误，而不是工具异常。
            var gbk = Path.Combine(root, "gbk.txt");
            await File.WriteAllBytesAsync(gbk, [(byte)'a', 0xC4, 0xE3, 0xBA, 0xC3, (byte)'\n']);
            foreach (var args in new object[] { new { path = "gbk.txt" }, new { path = "gbk.txt", offset = 1 }, new { path = "gbk.txt:1" } })
            {
                var result = await Read(args);
                checks.Check(!result.Success && result.Content.Contains("不是 UTF-8"), "non UTF-8 text is reported: " + JsonSerializer.Serialize(args));
            }

            // 正被其它进程写入（写句柄共享读写）的日志可以读取。
            var log = Path.Combine(root, "live.log");
            await using (var writer = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.Write("first\nsecond\n"u8);
                writer.Flush();
                var paged = await Read(new { path = "live.log", offset = 1, limit = 10 });
                var selected = await Read(new { path = "live.log:2" });
                var whole = await Read(new { path = "live.log" });
                checks.Check(paged.Success && paged.Content.Contains("2\tsecond") && selected.Success &&
                             selected.Content.Contains("2\tsecond") && whole.Success && whole.Content.Contains("second"),
                    "files held open by a writer remain readable on every path");
            }

            // 选区终点越界钳到末行，起点越界才报错；选区输出同样受预算约束。
            var select = Path.Combine(root, "select.txt");
            await File.WriteAllLinesAsync(select, Enumerable.Range(1, 50).Select(i => $"line{i}"));
            var clamped = await Read(new { path = "select.txt:48-60" });
            checks.Check(clamped.Success && clamped.Content.Contains("50\tline50") && !clamped.Content.Contains("超出"),
                "a selection end beyond EOF is clamped");
            checks.Check(!(await Read(new { path = "select.txt:60-70" })).Success, "a selection start beyond EOF is rejected");
            var bigSelect = await Read(new { path = "wide.txt:1-3000" });
            checks.Check(bigSelect.Success && bigSelect.Content.Contains("选区输出已达上限") &&
                         bigSelect.Content.Contains("wide.txt:") && bigSelect.Content == NativeAgentLoop.PruneForTest(bigSelect.Content),
                "a large selection stops at the page budget and names the remaining range");

            // 空结果有明确文字，不返回空串。
            await File.WriteAllTextAsync(Path.Combine(root, "empty.txt"), "");
            checks.Check((await Read(new { path = "empty.txt" })).Content == "（文件为空）", "whole-read of an empty file says so");
            Directory.CreateDirectory(Path.Combine(root, "empty-dir"));
            var emptyDir = await dispatcher.DispatchAsync(new("ls-empty", "list_dir", """{"path":"empty-dir"}"""));
            checks.Check(emptyDir.Success && emptyDir.Content == "（空目录）", "list_dir of an empty directory says so");

            // 逐行整读分支不把 LF 改写成 CRLF。
            var lf = Path.Combine(root, "lf.txt");
            await File.WriteAllTextAsync(lf, string.Concat(Enumerable.Range(1, 9000).Select(i => $"lf line {i}\n")));
            var lfRead = await Read(new { path = "lf.txt" });
            checks.Check(lfRead.Success && lfRead.Content.Contains("lf line 1\nlf line 2\n") && !lfRead.Content.Contains('\r'),
                "line-bounded whole reads keep LF line endings");

            var listed = await dispatcher.DispatchAsync(new("ls", "list_dir", "{}"));
            checks.Check(listed.Success && listed.Content.Contains("[DIR]  empty-dir") && listed.Content.Contains("[FILE] wide.txt"),
                "list_dir keeps the [DIR]/[FILE] contract");
        }
        finally { TestTemp.Delete(root); }
    }
}
