using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive ListDir = new(new(new("list_dir",
            "列出目录直接子项，不递归。已知路径无需先列目录；按名找用 glob_files，按内容找用 grep_search。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "目录，默认工作区根" }
                }
            }
            """), ToolEffect.Read, PathArgument: "path"),
        static (d, c, t) => Task.Run(() => d.ExecuteListDir(c), t));

    private PureToolResult ExecuteListDir(PureToolCall call)
    {
        var relPath = ".";
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } p)
                relPath = p;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");

        const int limit = 500;
        var entries = Directory.GetFileSystemEntries(target)
            .OrderBy(entry => Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)
            .Take(limit + 1)
            .ToArray();

        var lines = new List<string>(Math.Min(entries.Length, limit));
        foreach (var entry in entries.Take(limit))
        {
            if (!SecurityReadable(entry)) continue;
            var isDir = Directory.Exists(entry);
            lines.Add((isDir ? "[DIR]  " : "[FILE] ") + Path.GetFileName(entry));
        }
        if (entries.Length > limit)
            lines.Add($"[列表已截断，仅显示前 {limit} 项]");

        return new PureToolResult(call.Id, true, string.Join("\n", lines));
    }
}
