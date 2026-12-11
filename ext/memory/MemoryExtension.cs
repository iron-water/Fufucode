using System.Globalization;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Memory;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Security;

namespace FuFuCode.Extensions.Memory;

/// <summary>
/// 记忆扩展：激活期间把 <c>memory/MEMORY.md</c> 注入每轮 FUMO 会话，并提供保存与删除工具及数据面板。
/// 记忆文件本身由 Core 的 <see cref="MemoryNotebook"/> 定义，停用扩展不删除文件。
/// </summary>
public sealed class MemoryExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var notebook = new MemoryNotebook(scope.Context.DataRoot);
        scope.AddPromptSection(notebook.BuildPromptSection);
        scope.AddTools(MemoryTools.Create(notebook));
        scope.AddPanel(new ExtensionPanel("memory-notebook", "记忆", () => BuildSnapshot(notebook)));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(MemoryNotebook notebook)
    {
        var entries = notebook.Read();
        var exists = File.Exists(notebook.FilePath);
        var rows = entries
            .Select(entry => entry.Date is { } date ? $"{date:yyyy-MM-dd} {entry.Text}" : entry.Text)
            .ToArray();
        return new ExtensionPanelSnapshot(
            "记忆",
            [
                new("条目数", entries.Count.ToString(CultureInfo.InvariantCulture)),
                new("文件路径", notebook.FilePath),
                new("文件状态", exists ? "存在" : "未创建"),
            ],
            rows,
            [
                new ExtensionPanelAction(
                    "refresh",
                    "读取状态",
                    _ =>
                    {
                        var current = notebook.Read();
                        var fileExists = File.Exists(notebook.FilePath);
                        return ValueTask.FromResult(fileExists
                            ? $"已读取 {current.Count} 条记忆：{notebook.FilePath}"
                            : $"记忆文件未创建：{notebook.FilePath}");
                    }),
            ]);
    }
}

/// <summary>memory_save / memory_forget：读写记忆文件，外部效应按未知处理。</summary>
public sealed class MemoryTools(MemoryNotebook notebook)
{
    private const string SaveTool = "memory_save";
    private const string ForgetTool = "memory_forget";

    public static Capability[] Create(MemoryNotebook notebook)
    {
        var tools = new MemoryTools(notebook);
        return
        [
            ExtensionToolScopeExtensions.Tool(SaveTool,
            "记住一条跨会话、跨项目都成立的信息：用户明确要你记住的事、用户陈述的偏好或规则、用户对你的更正。" +
            "只记用户的原意，不泛化成更宽的规则；不要记代码、文件或环境里能直接查到的事实，不要记任务进度或密钥。一条只写一件事。",
            "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\",\"description\":\"一条自成一体的记忆，最多 500 字\"}},\"required\":[\"text\"]}",
                tools.ExecuteAsync),
            ExtensionToolScopeExtensions.Tool(ForgetTool,
            "删除一条记忆：用户说它错了、过时了或不再需要时使用。text 为原文或能唯一定位它的片段；匹配多条时不删除并列出候选。",
            "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\",\"description\":\"记忆原文或唯一片段\"}},\"required\":[\"text\"]}",
                tools.ExecuteAsync),
        ];
    }

    public Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken) =>
        Task.FromResult(Execute(call));

    private PureToolResult Execute(PureToolCall call)
    {
        string text;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            text = document.RootElement.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException error)
        {
            return Fail(call, "参数 JSON 无效：" + error.Message);
        }
        if (string.IsNullOrWhiteSpace(text)) return Fail(call, "缺少 text。");

        try
        {
            return call.Name switch
            {
                SaveTool => Save(call, text),
                ForgetTool => Forget(call, text),
                _ => Fail(call, $"未知记忆工具 '{call.Name}'。"),
            };
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Fail(call, error.Message);
        }
    }

    private PureToolResult Save(PureToolCall call, string text)
    {
        if (SecurityContentScanner.ContainsSecret(text, new SecuritySettings()))
            return Fail(call, "内容像是密钥或令牌，记忆不保存敏感信息。");
        var before = notebook.Read().Count;
        var entry = notebook.Add(text);
        var added = notebook.Read().Count > before;
        return new PureToolResult(call.Id, true, (added ? "已记住：" : "已存在相同记忆：") + entry.Text);
    }

    private PureToolResult Forget(PureToolCall call, string text)
    {
        var result = notebook.Forget(text);
        if (result.Removed.Count > 0)
            return new PureToolResult(call.Id, true, "已删除：" + string.Join("；", result.Removed.Select(entry => entry.Text)));
        if (result.Candidates.Count == 0) return Fail(call, "没有匹配的记忆。");
        var builder = new StringBuilder("匹配到多条，未删除。请用原文再试：");
        foreach (var candidate in result.Candidates) builder.AppendLine().Append("- ").Append(candidate.Text);
        return Fail(call, builder.ToString());
    }

    private static PureToolResult Fail(PureToolCall call, string message) => new(call.Id, false, message);
}
