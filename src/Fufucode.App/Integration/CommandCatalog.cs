using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core;

namespace Fufucode.App.Integration;

/// <summary>get_commands 返回的单条命令（扩展命令 / 提示词模板 / 技能）。</summary>
public sealed record CommandEntry(
    string Name,
    string? Description,
    string Source,
    string? SourcePath,
    string? SourceBaseDir,
    string? SourceScope)
{
    /// <summary>输入框调用名：技能形如 skill:x → /skill:x；扩展/提示词 → /name（decisions.md [轨道B]）。</summary>
    public string Invocation => "/" + Name;
}

/// <summary>输入区命令目录：经会话协调器查询 get_commands。</summary>
public sealed class CommandCatalog(ISessionCoordinator coordinator)
{
    /// <summary>查询失败或响应不符时返回空列表。</summary>
    public async Task<IReadOnlyList<CommandEntry>> QueryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await coordinator.QueryCommandsAsync(cancellationToken);
            return response.Success && response.Data is { } data ? ParseCommands(data, out _) : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>解析 get_commands 的 data.commands[]：缺字段容忍为 null；结构完全不符时报 parseError。</summary>
    public static IReadOnlyList<CommandEntry> ParseCommands(JsonElement data, out string? parseError)
    {
        parseError = null;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("commands", out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            parseError = "get_commands 响应缺少 commands 数组";
            return [];
        }

        var commands = new List<CommandEntry>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = String(item, "name");
            if (name is null)
            {
                continue;
            }
            // 自有加载事实证明是内部命令，不向用户命令选择器暴露实现细节。
            if (name.StartsWith("fufucode-proof-", StringComparison.Ordinal)) continue;

            string? sourcePath = null, baseDir = null, scope = null;
            if (item.TryGetProperty("sourceInfo", out var info) &&
                info.ValueKind == JsonValueKind.Object)
            {
                sourcePath = String(info, "path");
                baseDir = String(info, "baseDir");
                scope = String(info, "scope");
            }

            commands.Add(new CommandEntry(
                name,
                String(item, "description"),
                String(item, "source") ?? "unknown",
                sourcePath,
                baseDir,
                scope));
        }

        return commands;
    }

    private static string? String(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
