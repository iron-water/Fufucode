using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fufucode.Core.Backend;

/// <summary>
/// Google Gemini API（POST /v1beta/models/{model}:streamGenerateContent?alt=sse / :generateContent）原生客户端，纯 HTTP。
/// - 原生搜索：请求在 <c>tools</c> 中附加 <c>{"google_search":{}}</c>，解析 <c>groundingMetadata</c>
///   （<c>webSearchQueries</c>、<c>groundingChunks[].web</c>、<c>groundingSupports</c>）为统一 <see cref="PureWebSearchEvent"/>。
/// - 思考与签名：<c>thought: true</c> 文本分片流入 FUMO 思考区；含 <c>thoughtSignature</c> / <c>thought</c> 的模型分块
///   原样保存至 <see cref="PureModelResponse.ProviderState"/>，下一轮逐字节回放。
/// - 前缀稳定：<c>systemInstruction</c>、<c>tools</c>、<c>generationConfig</c> 在前，<c>contents</c> 放最末。
/// - 降级容错：网关或旧模型拒绝 <c>google_search</c>、<c>thinkingConfig</c> 或回传签名时自动剥离重发，不消耗重试预算。
/// </summary>
public sealed class GoogleGeminiModelClient : SseModelClientBase
{
    internal const string StateKind = "google-generative-ai";

    private bool _noWebSearch;
    private bool _noThinkingConfig;
    private bool _stripProviderState;
    private bool _webSearchSent;
    private bool _thinkingConfigSent;
    private bool _replayedState;

    public GoogleGeminiModelClient(string baseUrl, string? apiKey = null, string defaultModelId = "",
        HttpClient? httpClient = null, TimeSpan? requestTimeout = null)
        : base(baseUrl, apiKey, defaultModelId, httpClient, requestTimeout) { }

    protected override string ProtocolId => ModelApi.GoogleGenerativeAi;

    public override string Endpoint =>
        ResolveEndpoint(string.IsNullOrWhiteSpace(DefaultModelId) ? "{model}" : DefaultModelId, streaming: false);

    protected override string ResolveEndpoint(string model, bool streaming)
    {
        var normalizedModel = StripModelsPrefix(model);
        var root = NormalizeBaseRoot(BaseUrl);
        var action = streaming ? "streamGenerateContent?alt=sse" : "generateContent";
        return $"{root}/models/{normalizedModel}:{action}";
    }

    internal static string StripModelsPrefix(string model)
    {
        var trimmed = model.Trim().TrimStart('/');
        return trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? trimmed["models/".Length..]
            : trimmed;
    }

    internal static string NormalizeBaseRoot(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        var queryIndex = trimmed.IndexOf('?');
        if (queryIndex >= 0) trimmed = trimmed[..queryIndex].TrimEnd('/');

        // 允许用户粘贴完整的 .../v1beta/models/gemini-2.5-pro:generateContent 地址。
        var modelsIdx = trimmed.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (modelsIdx >= 0 && (trimmed.Contains(":generateContent", StringComparison.OrdinalIgnoreCase) ||
                               trimmed.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)))
        {
            trimmed = trimmed[..modelsIdx].TrimEnd('/');
        }
        else if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/models".Length].TrimEnd('/');
        }

        if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/v1alpha", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        return trimmed + "/v1beta";
    }

    private bool IsFirstParty =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("googleapis.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase));

    protected override void ApplyHeaders(HttpRequestMessage request)
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return;
        request.Headers.TryAddWithoutValidation("x-goog-api-key", ApiKey);
        if (!IsFirstParty)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ApiKey);
    }

    // ───────────────────────── 请求体 ─────────────────────────

    private static int? ThinkingBudget(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        null or "" or "off" or "none" => null,
        "minimal" or "low" => 2048,
        "medium" => 8192,
        "high" => 16384,
        "xhigh" or "max" => 32768,
        _ => 8192,
    };

    protected override JsonElement BuildBody(PureModelRequest request, string model, bool streaming)
    {
        var body = new JsonObject();

        var system = string.Join("\n\n", request.Messages
            .Where(message => message.Role == PureAgentRole.System && !string.IsNullOrWhiteSpace(message.Content))
            .Select(message => message.Content.Trim()));
        if (system.Length > 0)
        {
            body["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = system }),
            };
        }

        var tools = ResolveTools(request);
        var includeWebSearch = request.NativeWebSearch && !_noWebSearch && !HasClientWebSearch(tools);
        _webSearchSent = includeWebSearch;
        _thinkingConfigSent = false;
        _replayedState = false;

        if (tools.Count > 0 || includeWebSearch)
        {
            var toolsArray = new JsonArray();
            if (tools.Count > 0)
            {
                var declarations = new JsonArray();
                foreach (var tool in tools)
                {
                    var decl = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = SanitizeSchema(JsonNode.Parse(ToolSchema(tool).GetRawText())),
                    };
                    declarations.Add(decl);
                }
                toolsArray.Add(new JsonObject { ["functionDeclarations"] = declarations });
            }
            if (includeWebSearch)
                toolsArray.Add(new JsonObject { ["google_search"] = new JsonObject() });
            body["tools"] = toolsArray;
        }

        var generationConfig = new JsonObject();
        if (request.Temperature is { } temperature)
            generationConfig["temperature"] = temperature;
        var budget = ThinkingBudget(request.ReasoningEffort);
        if (budget is { } thinkingBudget && !_noThinkingConfig)
        {
            generationConfig["thinkingConfig"] = new JsonObject
            {
                ["includeThoughts"] = true,
                ["thinkingBudget"] = thinkingBudget,
            };
            _thinkingConfigSent = true;
        }
        if (generationConfig.Count > 0)
            body["generationConfig"] = generationConfig;

        // 唯一增长的数组放在最末，保持 HTTP 传输前缀逐字节稳定。
        body["contents"] = BuildContents(request.Messages);
        return JsonSerializer.SerializeToElement(body);
    }

    private JsonArray BuildContents(IReadOnlyList<PureAgentMessage> messages)
    {
        var contents = new JsonArray();
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        while (index < messages.Count)
        {
            var message = messages[index];
            if (message.Role == PureAgentRole.System)
            {
                index++;
                continue;
            }

            if (message.Role == PureAgentRole.Tool)
            {
                // 同轮并行工具结果合并进一条 user 消息的 functionResponse 分块列表。
                var toolParts = new JsonArray();
                while (index < messages.Count && messages[index].Role == PureAgentRole.Tool)
                {
                    var toolMsg = messages[index++];
                    var callId = toolMsg.ToolCallId ?? "";
                    var toolName = callNames.TryGetValue(callId, out var resolved) ? resolved : "tool";
                    var responseObj = new JsonObject { ["output"] = toolMsg.Content ?? "" };
                    var fnResp = new JsonObject
                    {
                        ["name"] = toolName,
                        ["response"] = responseObj,
                    };
                    toolParts.Add(new JsonObject { ["functionResponse"] = fnResp });

                    if (toolMsg.Images is { Count: > 0 } toolImages)
                    {
                        var missing = 0;
                        foreach (var img in toolImages)
                        {
                            var data = SessionImageStore.Resolve(img);
                            if (string.IsNullOrEmpty(data)) { missing++; continue; }
                            toolParts.Add(new JsonObject
                            {
                                ["inlineData"] = new JsonObject
                                {
                                    ["mimeType"] = img.MimeType,
                                    ["data"] = data,
                                },
                            });
                        }
                        if (missing > 0)
                        {
                            toolParts.Add(new JsonObject
                            {
                                ["text"] = $"[有 {missing} 张历史工具图片附件已不可读，未随本次请求发送]",
                            });
                        }
                    }
                }
                contents.Add(new JsonObject { ["role"] = "user", ["parts"] = toolParts });
                continue;
            }

            index++;
            if (message.Role == PureAgentRole.Assistant)
            {
                foreach (var call in message.ToolCalls ?? Array.Empty<PureToolCall>())
                {
                    if (!string.IsNullOrWhiteSpace(call.Id) && !string.IsNullOrWhiteSpace(call.Name))
                        callNames[call.Id] = call.Name;
                }

                JsonArray parts;
                if (!_stripProviderState && ReadState(message.ProviderState) is { Count: > 0 } saved)
                {
                    parts = new JsonArray();
                    foreach (var node in saved) parts.Add(node?.DeepClone());
                    _replayedState = true;
                }
                else
                {
                    parts = new JsonArray();
                    if (!string.IsNullOrEmpty(message.Content))
                        parts.Add(new JsonObject { ["text"] = message.Content });
                    foreach (var call in message.ToolCalls ?? Array.Empty<PureToolCall>())
                    {
                        parts.Add(new JsonObject
                        {
                            ["functionCall"] = new JsonObject
                            {
                                ["name"] = call.Name,
                                ["args"] = ParseArgsObject(call.ArgumentsJson),
                            },
                        });
                    }
                    if (parts.Count == 0)
                        parts.Add(new JsonObject { ["text"] = "" });
                }
                contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                continue;
            }

            // User 消息（含可选多模态图片）。
            var userParts = new JsonArray();
            var text = message.Content ?? "";
            var missingImages = 0;
            foreach (var img in message.Images ?? Array.Empty<PureImageAttachment>())
            {
                var data = SessionImageStore.Resolve(img);
                if (string.IsNullOrEmpty(data)) { missingImages++; continue; }
                userParts.Add(new JsonObject
                {
                    ["inlineData"] = new JsonObject
                    {
                        ["mimeType"] = img.MimeType,
                        ["data"] = data,
                    },
                });
            }
            if (missingImages > 0)
                text += (text.Length > 0 ? "\n" : "") + $"[有 {missingImages} 张历史附件的本地文件已不可读，未随本次请求发送]";
            if (text.Length > 0 || userParts.Count == 0)
                userParts.Insert(0, new JsonObject { ["text"] = text });
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = userParts });
        }
        return contents;
    }

    private static JsonObject ParseArgsObject(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return new JsonObject();
        try
        {
            return JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    /// <summary>将 JSON Schema 规范为 Gemini v1beta <c>parameters</c> 接受的子集（去 <c>$schema</c>/<c>additionalProperties</c>，展开联合空类型）。</summary>
    internal static JsonNode SanitizeSchema(JsonNode? node)
    {
        if (node is not JsonObject obj) return new JsonObject { ["type"] = "object" };
        var clean = new JsonObject();
        foreach (var pair in obj)
        {
            if (pair.Key is "$schema" or "$id" or "$comment" or "additionalProperties" or "$defs" or "definitions"
                or "exclusiveMinimum" or "exclusiveMaximum" or "default")
                continue;

            if (pair.Key == "const" && pair.Value is not null)
            {
                clean["enum"] = new JsonArray(pair.Value.DeepClone());
                continue;
            }
            if (pair.Key == "type" && pair.Value is JsonArray typeArray)
            {
                string? primary = null;
                var nullable = false;
                foreach (var entry in typeArray)
                {
                    var name = entry?.GetValue<string>();
                    if (string.Equals(name, "null", StringComparison.OrdinalIgnoreCase)) nullable = true;
                    else primary ??= name;
                }
                if (primary is not null) clean["type"] = primary;
                if (nullable) clean["nullable"] = true;
                continue;
            }
            if (pair.Key == "properties" && pair.Value is JsonObject props)
            {
                var cleanProps = new JsonObject();
                foreach (var prop in props)
                    cleanProps[prop.Key] = SanitizeSchema(prop.Value);
                clean["properties"] = cleanProps;
                continue;
            }
            if (pair.Key == "items" && pair.Value is JsonObject)
            {
                clean["items"] = SanitizeSchema(pair.Value);
                continue;
            }
            if (pair.Key is "anyOf" or "oneOf" && pair.Value is JsonArray variants)
            {
                var cleanVariants = new JsonArray();
                foreach (var variant in variants)
                    cleanVariants.Add(SanitizeSchema(variant));
                clean[pair.Key] = cleanVariants;
                continue;
            }
            clean[pair.Key] = pair.Value?.DeepClone();
        }
        if (!clean.ContainsKey("type") && clean.ContainsKey("properties"))
            clean["type"] = "object";
        return clean;
    }

    internal static JsonArray? ReadState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        try
        {
            var root = JsonNode.Parse(state) as JsonObject;
            return root?["api"]?.GetValue<string>() == StateKind ? root["parts"] as JsonArray : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    protected override bool TryRecover(ModelClientException error)
    {
        var text = (error.ErrorBody ?? "") + " " + error.Message;
        bool Mentions(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

        if (_replayedState && !_stripProviderState &&
            (Mentions("thought_signature") || Mentions("thoughtSignature") || Mentions("signature")))
        {
            _stripProviderState = true;
            return true;
        }
        if (_webSearchSent && !_noWebSearch &&
            (Mentions("google_search") || Mentions("search") ||
             (Mentions("tools") && (Mentions("unsupported") || Mentions("invalid") || Mentions("unknown") || Mentions("cannot")))))
        {
            _noWebSearch = true;
            return true;
        }
        if (_thinkingConfigSent && !_noThinkingConfig &&
            (Mentions("thinkingConfig") || Mentions("thinking_config") || Mentions("thinkingBudget") ||
             Mentions("thinking_budget") || Mentions("includeThoughts") || Mentions("thinking")))
        {
            _noThinkingConfig = true;
            return true;
        }
        return false;
    }

    protected override PureModelResponse ParseResponse(JsonElement root, int statusCode, string rawBody)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
        {
            throw new ModelClientException(ModelClientErrorKind.Unknown, "Gemini 响应缺少 candidates 数组。",
                statusCode, errorBody: Bound(rawBody));
        }
        var parser = new GeminiStreamParser();
        parser.ApplyPayload(root, callbacks: null);
        return parser.Completion.ToResponse() with { ProviderState = parser.ProviderState };
    }

    protected override IModelStreamParser CreateStreamParser() => new GeminiStreamParser();

    // ───────────────────────── 响应与 SSE 解析 ─────────────────────────

    private sealed class GeminiStreamParser : IModelStreamParser
    {
        private readonly StreamedChoice _choice;
        private readonly List<JsonObject> _rawParts = [];
        private readonly List<string> _searchQueries = [];
        private readonly HashSet<string> _seenQueries = new(StringComparer.Ordinal);
        private readonly SortedDictionary<int, (string Url, string? Title)> _groundingChunks = new();
        private readonly Dictionary<int, string> _snippetsByChunk = new();
        private bool _hasStatefulParts;
        private int _nextTool;
        private string? _rawFinishReason;
        private int _lastPublishedSourceCount;
        private int _lastPublishedQueryCount;
        private int _lastPublishedSnippetCount;

        public GeminiStreamParser() => _choice = Completion.Choice(0);

        public StreamedCompletion Completion { get; } = new();

        public bool BreakOnTerminal => false;

        public string? ProviderState =>
            !_hasStatefulParts || _rawParts.Count == 0 ? null : new JsonObject
            {
                ["api"] = StateKind,
                ["parts"] = new JsonArray(_rawParts.Select(part => (JsonNode?)part.DeepClone()).ToArray()),
            }.ToJsonString();

        public bool Apply(ServerSentEvent sse, ModelStreamCallbacks? callbacks)
        {
            using var document = JsonDocument.Parse(sse.Data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("error", out var error) && error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
                throw ModelClientErrorMapper.FromStreamError(error);
            return ApplyPayload(root, callbacks);
        }

        public bool ApplyPayload(JsonElement root, ModelStreamCallbacks? callbacks)
        {
            if (Str(root, "modelVersion") is { Length: > 0 } modelVersion)
                Completion.Model = modelVersion;

            if (root.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var prompt = Long(usage, "promptTokenCount");
                var candidates = Long(usage, "candidatesTokenCount");
                var thoughts = Long(usage, "thoughtsTokenCount");
                var total = Long(usage, "totalTokenCount");
                var cached = Long(usage, "cachedContentTokenCount");
                var output = candidates;
                if (thoughts is > 0 && candidates is { } c && prompt is { } p && total is { } t && p + c < t)
                    output = c + thoughts.Value;
                else
                    output ??= thoughts;
                var parsedUsage = new PureUsage(prompt, output, total, cached);
                if (!parsedUsage.IsEmpty) Completion.Usage = parsedUsage;
            }

            var sawFinish = false;
            if (root.TryGetProperty("candidates", out var candidatesArray) &&
                candidatesArray.ValueKind == JsonValueKind.Array && candidatesArray.GetArrayLength() > 0)
            {
                var candidate = candidatesArray[0];
                if (candidate.ValueKind == JsonValueKind.Object)
                {
                    if (candidate.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
                        content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object) continue;
                            ApplyPart(part, callbacks);
                        }
                    }

                    if (candidate.TryGetProperty("groundingMetadata", out var grounding) &&
                        grounding.ValueKind == JsonValueKind.Object)
                    {
                        ApplyGrounding(grounding, callbacks);
                    }

                    if (Str(candidate, "finishReason") is { Length: > 0 } finishReason)
                    {
                        _rawFinishReason = finishReason;
                        sawFinish = true;
                        UpdateFinishReason();
                    }
                }
            }
            return sawFinish;
        }

        private void ApplyPart(JsonElement part, ModelStreamCallbacks? callbacks)
        {
            var isThought = part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True;
            var hasSignature = part.TryGetProperty("thoughtSignature", out var sigProp) &&
                               sigProp.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(sigProp.GetString());
            if (isThought || hasSignature) _hasStatefulParts = true;

            RecordRawPart(part, isThought, hasSignature);

            if (Str(part, "text") is { Length: > 0 } text)
            {
                if (isThought)
                {
                    _choice.AppendThinking(text);
                    callbacks?.OnThinkingDelta?.Invoke(text);
                }
                else
                {
                    _choice.AppendText(text);
                    callbacks?.OnTextDelta?.Invoke(text);
                }
            }

            if (part.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
            {
                var toolIndex = _nextTool++;
                var id = Str(fc, "id") ?? $"gemini_call_{toolIndex}";
                var name = Str(fc, "name") ?? "";
                var args = fc.TryGetProperty("args", out var argsElem) && argsElem.ValueKind == JsonValueKind.Object
                    ? argsElem.GetRawText() : "{}";
                _choice.AppendToolCallChunk(toolIndex, id, name, args);
                callbacks?.OnToolCallChunk?.Invoke(id, name, args);
                callbacks?.OnToolCallChunkIndexed?.Invoke(toolIndex, id, name, args);
                UpdateFinishReason();
            }
        }

        private void RecordRawPart(JsonElement part, bool isThought, bool hasSignature)
        {
            if (JsonNode.Parse(part.GetRawText()) is not JsonObject obj) return;
            // 无签名的相邻纯文本/纯思考分片就地合并，保持 ProviderState 紧凑。
            if (!hasSignature && !obj.ContainsKey("functionCall") && obj["text"] is JsonValue textVal &&
                textVal.TryGetValue<string>(out var delta) && _rawParts.Count > 0)
            {
                var prev = _rawParts[^1];
                var prevThought = prev["thought"]?.GetValue<bool>() == true;
                var prevHasSig = prev.ContainsKey("thoughtSignature");
                if (!prevHasSig && !prev.ContainsKey("functionCall") && prevThought == isThought &&
                    prev["text"] is JsonValue prevVal && prevVal.TryGetValue<string>(out var prevText))
                {
                    prev["text"] = prevText + delta;
                    return;
                }
            }
            _rawParts.Add(obj);
        }

        private void ApplyGrounding(JsonElement grounding, ModelStreamCallbacks? callbacks)
        {
            if (grounding.TryGetProperty("webSearchQueries", out var queries) && queries.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in queries.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } q && _seenQueries.Add(q))
                        _searchQueries.Add(q);
                }
            }

            if (grounding.TryGetProperty("groundingChunks", out var chunks) && chunks.ValueKind == JsonValueKind.Array)
            {
                var chunkIndex = 0;
                foreach (var chunk in chunks.EnumerateArray())
                {
                    if (chunk.ValueKind == JsonValueKind.Object &&
                        chunk.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object &&
                        Str(web, "uri") is { Length: > 0 } uri)
                    {
                        var title = Str(web, "title");
                        _groundingChunks[chunkIndex] = (uri, title);
                    }
                    chunkIndex++;
                }
            }

            if (grounding.TryGetProperty("groundingSupports", out var supports) && supports.ValueKind == JsonValueKind.Array)
            {
                foreach (var support in supports.EnumerateArray())
                {
                    if (support.ValueKind != JsonValueKind.Object) continue;
                    var segText = support.TryGetProperty("segment", out var seg) && seg.ValueKind == JsonValueKind.Object
                        ? Str(seg, "text") : null;
                    if (string.IsNullOrWhiteSpace(segText)) continue;
                    if (!support.TryGetProperty("groundingChunkIndices", out var indices) || indices.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var idx in indices.EnumerateArray())
                    {
                        if (idx.ValueKind == JsonValueKind.Number && idx.TryGetInt32(out var chunkIdx) &&
                            !_snippetsByChunk.ContainsKey(chunkIdx))
                        {
                            _snippetsByChunk[chunkIdx] = segText.Trim();
                        }
                    }
                }
            }

            if (_searchQueries.Count == 0 && _groundingChunks.Count == 0) return;
            if (_searchQueries.Count == _lastPublishedQueryCount &&
                _groundingChunks.Count == _lastPublishedSourceCount &&
                _snippetsByChunk.Count == _lastPublishedSnippetCount)
            {
                return;
            }

            _lastPublishedQueryCount = _searchQueries.Count;
            _lastPublishedSourceCount = _groundingChunks.Count;
            _lastPublishedSnippetCount = _snippetsByChunk.Count;

            List<PureWebSearchSource>? sources = null;
            if (_groundingChunks.Count > 0)
            {
                sources = new List<PureWebSearchSource>(_groundingChunks.Count);
                foreach (var (chunkIdx, (url, title)) in _groundingChunks)
                {
                    _snippetsByChunk.TryGetValue(chunkIdx, out var snippet);
                    sources.Add(new PureWebSearchSource(url, title, snippet));
                }
            }

            var query = _searchQueries.Count > 0 ? _searchQueries[0] : "";
            var ev = new PureWebSearchEvent("gemini_search_0", query, Completed: true, Sources: sources);
            _choice.RecordWebSearch(ev);
            callbacks?.OnWebSearch?.Invoke(ev);
        }

        private void UpdateFinishReason()
        {
            var mapped = _choice.ToolCalls.Count > 0
                ? "tool_calls"
                : string.Equals(_rawFinishReason, "MAX_TOKENS", StringComparison.OrdinalIgnoreCase)
                    ? "length"
                    : "stop";
            _choice.SetFinishReason(mapped);
        }
    }
}
