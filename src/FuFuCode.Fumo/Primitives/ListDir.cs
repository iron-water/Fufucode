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

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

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
        static (d, c, t) => Task.Run(() => d.ExecuteListDir(c, t), t));

    private PureToolResult ExecuteListDir(PureToolCall call, CancellationToken ct)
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
        FileSystemInfo[] entries;
        try
        {
            // 一次枚举拿到类型属性，不再逐项 stat。
            entries = new DirectoryInfo(target).GetFileSystemInfos()
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new PureToolResult(call.Id, false, $"无法读取目录 '{relPath}'：{ex.Message}");
        }

        // 先过安全策略再计数，截断提示只在确有未显示的可读条目时出现。
        var lines = new List<string>(Math.Min(entries.Length, limit + 1));
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!SecurityReadable(entry.FullName)) continue;
            if (lines.Count == limit) { lines.Add($"[列表已截断，仅显示前 {limit} 项]"); break; }
            lines.Add((entry is DirectoryInfo ? "[DIR]  " : "[FILE] ") + entry.Name);
        }
        if (lines.Count == 0) return new PureToolResult(call.Id, true, "（空目录）");

        return new PureToolResult(call.Id, true, string.Join("\n", lines));
    }
}
