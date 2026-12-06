using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Fufucode.Core.Backend;

/// <summary>
/// OpenAI Chat Completions 流式增量解析器：
/// 消费一条 SSE data 载荷（单条 JSON），提取 delta.content 与 delta.tool_calls 分片，
/// 并把结果累积到 <see cref="StreamedCompletion"/>。
/// </summary>
public sealed class ChatCompletionSseParser
{
    private readonly StreamedCompletion _completion = new();
    private StreamedChoice? _choice;

    /// <summary>累积结果快照。</summary>
    public StreamedCompletion Completion => _completion;

    /// <summary>
    /// 处理一条 SSE 事件。返回 true 表示事件被识别为流式数据帧（含 delta）；
    /// 明确的空帧或 "ping" 心跳返回 false；其它损坏 JSON 数据帧使整轮失败。
    /// 流内出现标准 error 对象时抛出 <see cref="ModelClientException"/>。
    /// </summary>
    public bool TryApply(ServerSentEvent sse, ModelStreamCallbacks? callbacks)
    {
        ArgumentNullException.ThrowIfNull(sse);
        if (sse.IsDone) return false;

        var data = sse.Data.TrimStart();
        if (data.Length == 0 || string.Equals(data.Trim(), "ping", StringComparison.Ordinal)) return false;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException error)
        {
            // 丢失任何数据帧都可能把工具参数拼成另一个合法 JSON，必须拒绝整个响应。
            throw new ModelClientException(ModelClientErrorKind.StreamError,
                "模型流式响应包含损坏的 JSON 数据帧，本次工具调用未执行。",
                errorCode: "invalid_sse_json", innerException: error);
        }

        using (document)
        {
            _completion.EventCount++;
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("error", out var error) && error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
            {
                throw ModelClientErrorMapper.FromStreamError(error, TryReadInt(root, "status"));
            }

            if (root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String)
            {
                _completion.Model = model.GetString();
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var parsedUsage = ReadUsage(usage);
                if (parsedUsage is not null)
                {
                    _completion.Usage = parsedUsage;
                    callbacks?.OnUsage?.Invoke(parsedUsage);
                }
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            {
                // 部分网关先发一帧只带 id/model 的角色声明，属于合法但无增量的事件。
                return false;
            }

            var applied = false;
            foreach (var choiceElement in choices.EnumerateArray())
            {
                if (choiceElement.ValueKind != JsonValueKind.Object) continue;

                var index = TryReadInt(choiceElement, "index") ?? 0;
                var choice = _completion.Choice(index);
                _choice = choice;
                applied = true;

                if (choiceElement.TryGetProperty("finish_reason", out var finish) &&
                    finish.ValueKind == JsonValueKind.String)
                {
                    choice.SetFinishReason(finish.GetString());
                }

                if (!choiceElement.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // 多 choice 响应里只把主 choice 的增量派发给 UI，避免不同候选交错显示。
                var effectiveCallbacks = index == 0 ? callbacks : null;
                ApplyThinkingDelta(delta, choice, effectiveCallbacks);
                ApplyTextDelta(delta, choice, effectiveCallbacks);
                ApplyToolCallDeltas(delta, choice, effectiveCallbacks);
                ApplyServerToolCalls(delta, choice, effectiveCallbacks);
                ApplyAnnotations(delta, choice, effectiveCallbacks);
            }

            return applied;
        }
    }

    internal static PureUsage? ReadUsage(JsonElement usage)
    {
        var input = TryReadLong(usage, "prompt_tokens") ?? TryReadLong(usage, "input_tokens");
        var output = TryReadLong(usage, "completion_tokens") ?? TryReadLong(usage, "output_tokens");
        var total = TryReadLong(usage, "total_tokens");
        long? cacheRead = null;
        long? cacheWrite = null;

        if (usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            cacheRead = TryReadLong(details, "cached_tokens");
        cacheRead ??= TryReadLong(usage, "cache_read_input_tokens");
        cacheWrite = TryReadLong(usage, "cache_creation_input_tokens");

        var result = new PureUsage(input, output, total, cacheRead, cacheWrite,
            usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var billed) ? billed : null);
        return result.IsEmpty ? null : result;
    }

    private static long? TryReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var parsed) ? parsed : null;

    private static void ApplyThinkingDelta(JsonElement delta, StreamedChoice choice, ModelStreamCallbacks? callbacks)
    {
        var thinking = ReadThinking(delta);
        if (string.IsNullOrEmpty(thinking)) return;

        choice.AppendThinking(thinking);
        callbacks?.OnThinkingDelta?.Invoke(thinking);
    }

    internal static string? ReadThinking(JsonElement message)
    {
        if (message.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
            return rc.GetString();
        if (message.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.String)
            return th.GetString();
        if (message.TryGetProperty("reasoning", out var rs) && rs.ValueKind == JsonValueKind.String)
            return rs.GetString();
        return null;
    }

    private static void ApplyTextDelta(JsonElement delta, StreamedChoice choice, ModelStreamCallbacks? callbacks)
    {
        if (!delta.TryGetProperty("content", out var content)) return;

        // 某些实现用 content 数组承载多模态块；只取文本块，避免整体解析失败。
        string? text;
        if (content.ValueKind == JsonValueKind.String)
        {
            text = content.GetString();
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            System.Text.StringBuilder? builder = null;
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out var partText) &&
                    partText.ValueKind == JsonValueKind.String)
                {
                    builder ??= new System.Text.StringBuilder();
                    builder.Append(partText.GetString());
                }
            }
            text = builder?.ToString();
        }
        else
        {
            return;
        }

        if (string.IsNullOrEmpty(text)) return;

        choice.AppendText(text);
        callbacks?.OnTextDelta?.Invoke(text);
    }

    private static void ApplyToolCallDeltas(JsonElement delta, StreamedChoice choice, ModelStreamCallbacks? callbacks)
    {
        if (!delta.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var chunk in toolCalls.EnumerateArray())
        {
            if (chunk.ValueKind != JsonValueKind.Object) continue;

            string? id = null;
            if (chunk.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String)
            {
                id = idElement.GetString();
            }

            string? name = null;
            string arguments = "";
            if (chunk.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
            {
                if (function.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String)
                {
                    name = nameElement.GetString();
                }

                if (function.TryGetProperty("arguments", out var argsElement) &&
                    argsElement.ValueKind == JsonValueKind.String)
                {
                    arguments = argsElement.GetString() ?? "";
                }
            }

            var index = choice.AppendToolCallChunk(TryReadInt(chunk, "index"), id, name, arguments);

            // 任务约定的回调签名：id、name、argsFragment（其余分片为空串）。
            callbacks?.OnToolCallChunk?.Invoke(id ?? "", name ?? "", arguments);
            callbacks?.OnToolCallChunkIndexed?.Invoke(index, id, name, arguments);
        }
    }

    private static void ApplyServerToolCalls(JsonElement delta, StreamedChoice choice, ModelStreamCallbacks? callbacks)
    {
        var searches = ReadServerToolCallSearches(delta);
        if (searches is null) return;
        foreach (var search in searches)
        {
            choice.RecordWebSearch(search);
            callbacks?.OnWebSearch?.Invoke(search);
        }
    }

    /// <summary>
    /// 解析官方 DeepSeek Chat Completions 在 message / delta 上返回的 <c>server_tool_calls</c>（<c>deepseek_web_search</c>）。
    /// 结构：<c>server_tool_calls[].calls[].{ id, type, action.{ query | queries[] }, status, sources[].{ url, title, snippet } }</c>。
    /// </summary>
    internal static IReadOnlyList<PureWebSearchEvent>? ReadServerToolCallSearches(JsonElement container)
    {
        if (!container.TryGetProperty("server_tool_calls", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return null;
        List<PureWebSearchEvent>? results = null;
        var fallbackIndex = 0;
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            if (!group.TryGetProperty("calls", out var calls) || calls.ValueKind != JsonValueKind.Array) continue;
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object) continue;
                var type = TryReadString(call, "type");
                var actionType = call.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object
                    ? TryReadString(action, "type") : null;
                var isSearch = (type is not null && type.Contains("search", StringComparison.OrdinalIgnoreCase)) ||
                               string.Equals(actionType, "search", StringComparison.OrdinalIgnoreCase);
                if (!isSearch) continue;

                var id = TryReadString(call, "id") ?? $"ds_ws_{fallbackIndex++}";
                var query = "";
                if (call.TryGetProperty("action", out var actionObj) && actionObj.ValueKind == JsonValueKind.Object)
                {
                    query = TryReadString(actionObj, "query") ?? "";
                    if (query.Length == 0 && actionObj.TryGetProperty("queries", out var queries) &&
                        queries.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var q in queries.EnumerateArray())
                        {
                            if (q.ValueKind == JsonValueKind.String && q.GetString() is { Length: > 0 } text)
                            {
                                query = text;
                                break;
                            }
                        }
                    }
                    if (query.Length == 0)
                        query = TryReadString(actionObj, "url") ?? "";
                }

                List<PureWebSearchSource>? sources = null;
                if (call.TryGetProperty("sources", out var sourcesElem) && sourcesElem.ValueKind == JsonValueKind.Array)
                {
                    foreach (var src in sourcesElem.EnumerateArray())
                    {
                        if (src.ValueKind != JsonValueKind.Object) continue;
                        var url = TryReadString(src, "url");
                        if (string.IsNullOrWhiteSpace(url)) continue;
                        sources ??= new List<PureWebSearchSource>();
                        sources.Add(new PureWebSearchSource(url, TryReadString(src, "title"),
                            TryReadString(src, "snippet") ?? TryReadString(src, "content")));
                    }
                }

                var status = TryReadString(call, "status");
                var error = status is "failed" or "error" ? status : null;
                var completed = status is null || status is "completed" or "failed" or "error" || sources is { Count: > 0 };
                results ??= new List<PureWebSearchEvent>();
                results.Add(new PureWebSearchEvent(id, query, Completed: completed,
                    Sources: sources is { Count: > 0 } ? sources : null, Error: error));
            }
        }
        return results is { Count: > 0 } ? results : null;
    }

    private static string? TryReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static void ApplyAnnotations(JsonElement delta, StreamedChoice choice, ModelStreamCallbacks? callbacks)
    {
        if (ReadCitationSearch(delta) is not { } search) return;
        choice.RecordWebSearch(search);
        callbacks?.OnWebSearch?.Invoke(search);
    }

    internal static PureWebSearchEvent? ReadCitationSearch(JsonElement container)
    {
        if (!container.TryGetProperty("annotations", out var annotations) || annotations.ValueKind != JsonValueKind.Array)
            return null;
        List<PureWebSearchSource>? sources = null;
        foreach (var note in annotations.EnumerateArray())
        {
            if (note.ValueKind != JsonValueKind.Object) continue;
            var target = note.TryGetProperty("url_citation", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested : note;
            if (!target.TryGetProperty("url", out var urlElem) || urlElem.ValueKind != JsonValueKind.String) continue;
            var url = urlElem.GetString();
            if (string.IsNullOrWhiteSpace(url)) continue;
            var title = target.TryGetProperty("title", out var titleElem) && titleElem.ValueKind == JsonValueKind.String
                ? titleElem.GetString() : null;
            var snippet = target.TryGetProperty("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.String
                ? contentElem.GetString() : null;
            sources ??= new List<PureWebSearchSource>();
            sources.Add(new PureWebSearchSource(url, title, snippet));
        }
        return sources is { Count: > 0 }
            ? new PureWebSearchEvent("ws_citations", "", Completed: true, Sources: sources)
            : null;
    }

    private static int? TryReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>当前主 choice 的结束原因（用于日志/断言）。</summary>
    public string? FinishReason => _choice?.FinishReason;

    /// <summary>已消费的 JSON 事件帧数量。</summary>
    public int EventCount => _completion.EventCount;
}
