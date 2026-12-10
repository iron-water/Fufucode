using System.Buffers;
using System.Text.Json;
using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>
/// 把 FUMO/协议插件的 <see cref="PureAgentMessage"/> 历史映射为与 Pi get_entries 同形的条目，
/// 供桌面时间线回放。工具参数（<see cref="PureToolCall.ArgumentsJson"/>）已经以 JSON 文本形式持有，
/// 校验后直接写入原始 JSON（不建 JsonDocument、不做序列化往返），非法 JSON 保持原有语义写入 null。
/// </summary>
internal static class NativeEntries
{
    public static List<JsonElement> Build(IReadOnlyList<PureAgentMessage> messages, bool stableIds = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0) return [];
        var buffer = new ArrayBufferWriter<byte>(Math.Max(1024, messages.Count * 512));
        using (var writer = new Utf8JsonWriter(buffer))
            WriteEntriesArray(writer, messages, stableIds);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var clonedArray = document.RootElement.Clone();
        var entries = new List<JsonElement>(messages.Count);
        foreach (var item in clonedArray.EnumerateArray()) entries.Add(item);
        return entries;
    }

    /// <summary>一次写入整包 { entries, leafId }，省去逐条 MemoryStream/JsonDocument 与二次整包序列化。</summary>
    public static JsonElement BuildEntriesResponse(IReadOnlyList<PureAgentMessage> messages, bool stableIds = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var buffer = new ArrayBufferWriter<byte>(Math.Max(1024, messages.Count * 512));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("entries");
            WriteEntriesArray(writer, messages, stableIds);
            if (messages.Count == 0)
                writer.WriteNull("leafId");
            else
                writer.WriteString("leafId", stableIds ? StableId(messages[^1]) : $"entry_{messages.Count - 1}");
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteEntriesArray(Utf8JsonWriter writer, IReadOnlyList<PureAgentMessage> messages, bool stableIds)
    {
        writer.WriteStartArray();
        string? parent = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var id = stableIds ? StableId(messages[i]) : $"entry_{i}";
            WriteEntry(writer, messages[i], id, parent);
            parent = id;
        }
        writer.WriteEndArray();
    }

    private static void WriteEntry(Utf8JsonWriter writer, PureAgentMessage message, string id, string? parent)
    {
        writer.WriteStartObject();
        writer.WriteString("id", id);
        if (parent is null) writer.WriteNull("parentId");
        else writer.WriteString("parentId", parent);
        writer.WriteString("type", "message");
        writer.WriteStartObject("message");
        writer.WriteString("role", message.Role switch
        {
            PureAgentRole.User when message.Images is not { Count: > 0 } &&
                                    NativeCSharpChatSession.IsContextDeltaNote(message.Content) => "system",
            PureAgentRole.User => "user",
            PureAgentRole.Assistant => "assistant",
            PureAgentRole.Tool => "toolResult",
            _ => "system",
        });
        writer.WriteStartArray("content");
        if (message.Role == PureAgentRole.Assistant && !string.IsNullOrEmpty(message.ReasoningContent))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "thinking");
            writer.WriteString("thinking", message.ReasoningContent);
            writer.WriteEndObject();
        }
        if (message.Role == PureAgentRole.Assistant && message.WebSearches is { Count: > 0 } searches)
        {
            foreach (var search in searches)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "toolCall");
                writer.WriteString("id", search.Id);
                writer.WriteString("name", "web_search");
                writer.WritePropertyName("arguments");
                WriteArguments(writer, PureWebSearchFormat.FormatArgumentsJson(search.Query));
                writer.WriteEndObject();
            }
        }
        if (!string.IsNullOrEmpty(message.Content))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", message.Content);
            writer.WriteEndObject();
        }
        if (message.ToolCalls is { Count: > 0 } calls)
        {
            foreach (var call in calls)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "toolCall");
                writer.WriteString("id", call.Id);
                writer.WriteString("name", call.Name);
                writer.WritePropertyName("arguments");
                WriteArguments(writer, call.ArgumentsJson);
                writer.WriteEndObject();
            }
        }
        writer.WriteEndArray();
        if (message.Usage is { } known)
        {
            writer.WriteStartObject("usage");
            // Pi 的 usage.input 是「未命中缓存的输入」，与 cacheRead/cacheWrite 并列相加；
            // FUMO 的 PureUsage.InputTokens 是含缓存的总量，写盘前必须减回去，
            // 否则下游按 input+read+write 算占比会把缓存重复计入。
            WriteNullableNumber(writer, "input", UncachedInput(known));
            WriteNullableNumber(writer, "output", known.OutputTokens);
            WriteNullableNumber(writer, "totalTokens", known.TotalTokens);
            WriteNullableNumber(writer, "cacheRead", known.CacheReadTokens);
            WriteNullableNumber(writer, "cacheWrite", known.CacheWriteTokens);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("usage");
        }
        if (message.Role == PureAgentRole.Tool)
        {
            if (!string.IsNullOrEmpty(message.ToolCallId))
                writer.WriteString("toolCallId", message.ToolCallId);
            if (message.ToolIsError is { } isError)
                writer.WriteBoolean("isError", isError);
            if (message.ToolCancelled == true)
                writer.WriteBoolean("cancelled", true);
            if (message.ToolExitCode is { } exitCode)
                writer.WriteNumber("exitCode", exitCode);
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Pi 的 usage.input 是未命中缓存的输入。FUMO 的 PureUsage.InputTokens 是含缓存的总量
    /// （OpenAI 的 prompt_tokens 本身包含 cached_tokens；Anthropic 驱动已把三类合并），
    /// 两者不能直接互相赋值。缓存字段异常时按 0 处理并保持非负，不产出负数输入。
    /// </summary>
    internal static long? UncachedInput(PureUsage usage) => usage.InputTokens is { } input
        ? Math.Max(0, input - (usage.CacheReadTokens ?? 0) - (usage.CacheWriteTokens ?? 0))
        : null;

    /// <summary>最后一条消息的条目 id（空历史时为 null）。</summary>
    public static JsonElement Leaf(IReadOnlyList<PureAgentMessage> messages, bool stableIds = false) => messages.Count == 0
        ? JsonSerializer.SerializeToElement((string?)null)
        : JsonSerializer.SerializeToElement(stableIds ? StableId(messages[^1]) : $"entry_{messages.Count - 1}");

    private static string StableId(PureAgentMessage message) => "native_" + message.EntryId;

    public static int ResolveIndex(IReadOnlyList<PureAgentMessage> messages, string entryId)
    {
        // Legacy positional IDs must never silently select a different message after compaction.
        if (!entryId.StartsWith("native_", StringComparison.Ordinal)) return -1;
        var found = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            if (!string.Equals(StableId(messages[i]), entryId, StringComparison.Ordinal)) continue;
            if (found >= 0) return -1; // Ambiguous persisted identities are not valid selections.
            found = i;
        }
        return found;
    }

    private static void WriteArguments(Utf8JsonWriter writer, string? argumentsJson)
    {
        // 与旧实现一致：空或非法参数写成 null，而不是伪造空对象。
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                // 校验后直接写原始 JSON：不分配 JsonDocument，也不做序列化往返。
                writer.WriteRawValue(argumentsJson, skipInputValidation: false);
                return;
            }
            catch (JsonException) { }
        }
        writer.WriteNullValue();
    }

    private static void WriteNullableNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number) writer.WriteNumber(name, number);
        else writer.WriteNull(name);
    }
}
