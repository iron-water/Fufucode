using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Diagnostics;

namespace Fufucode.Core.Backend;

/// <summary>
/// 纯 C# 原生模型客户端：直接通过原生 HttpClient 调用兼容 OpenAI / DeepSeek / Claude / Local LLM 规范的端点，
/// 无任何外部 Node/Python 管道依赖。
/// 同时支持一次性（stream=false）与真实 Server-Sent Events 流式（stream=true）响应，
/// 流式路径增量派发 delta.content 与 delta.tool_calls 分片，并在 data: [DONE] 处收束。
/// </summary>
public class OpenAiCompatibleModelClient : IPureModelClient, IStreamingModelClient, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly string _defaultModelId;
    private readonly TimeSpan? _requestTimeout;
    private bool _disposed;

    /// <summary>模型请求的可选 wall-clock 超时；null 表示由调用方取消或 HttpClient 自身策略决定。</summary>
    public TimeSpan? RequestTimeout => _requestTimeout;

    /// <summary>流式路径使用的额外请求头（例如自定义网关鉴权）。</summary>
    public IDictionary<string, string> AdditionalHeaders { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public OpenAiCompatibleModelClient(
        string baseUrl,
        string? apiKey = null,
        string defaultModelId = "",
        HttpClient? httpClient = null,
        TimeSpan? requestTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        // 不设内置默认模型：模型一律由端点配置给出，避免悄悄回退到一个过时的名字。
        _defaultModelId = defaultModelId;
        // 不继承 HttpClient 的 100 秒默认超时：长推理请求在真实开发中经常超过它。
        // 生命周期由调用方取消或显式 RequestTimeout 控制；注入的 HttpClient 保持其自身配置。
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _requestTimeout = requestTimeout is { } timeout && timeout > TimeSpan.Zero ? timeout : null;
    }

    /// <summary>只释放本类创建的 HttpClient；调用方注入的实例仍由调用方管理。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    /// <summary>已解析的 Chat Completions 端点。</summary>
    public string Endpoint => _baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
        ? _baseUrl
        : $"{_baseUrl}/chat/completions";

    /// <summary>
    /// 一次性请求：等待完整响应体后解析 choices[0].message。
    /// </summary>
    public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        using var span = PerfTracer.Step("model.http", "mode", "non-streaming");
        for (var attempt = 1; ; attempt++)
        {
            using var httpRequest = CreateRequest(request, streaming: false);
            using var timeout = CreateAttemptTimeout(cancellationToken);
            var attemptToken = timeout?.Token ?? cancellationToken;
            HttpResponseMessage? response = null;
            try
            {
                response = await SendAsync(httpRequest, attemptToken).ConfigureAwait(false);
                span.Tag("status", (long)response.StatusCode);
                var responseJson = await response.Content.ReadAsStringAsync(attemptToken).ConfigureAwait(false);
                span.Tag("responseChars", (long)responseJson.Length);
                return ParseNonStreaming(response, responseJson, span);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                span.Cancel();
                throw;
            }
            catch (OperationCanceledException error) when (timeout?.IsCancellationRequested == true)
            {
                span.Fail("Timeout");
                throw AttemptTimeout(error);
            }
            catch (ModelClientException error) when (request.NativeWebSearch &&
                                                     error.Kind == ModelClientErrorKind.InvalidRequest &&
                                                     TryDowngradeWebSearch(error, span))
            {
                // 端点不支持当前服务端搜索工具（如 deepseek-v4-pro 拒绝 deepseek_web_search，或网关拒绝 web_search）：
                // 降级后立即重试，不消耗重试预算。
                attempt--;
                continue;
            }
            catch (Exception error) when (attempt < MaxAttempts && IsRetryable(error))
            {
                span.Tag($"retry{attempt}", error.GetType().Name);
                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                span.Fail(error.GetType().Name);
                throw;
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    private static PureModelResponse ParseNonStreaming(HttpResponseMessage response, string responseJson, PerfSpan span)
    {
        ThrowIfStreamError(responseJson);

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new ModelClientException(
                ModelClientErrorKind.Unknown,
                "模型响应缺少 choices 数组。",
                (int)response.StatusCode,
                errorBody: Bound(responseJson));
        }

        var firstChoice = choices[0];
        if (!firstChoice.TryGetProperty("message", out var messageElem) || messageElem.ValueKind != JsonValueKind.Object)
        {
            throw new ModelClientException(
                ModelClientErrorKind.Unknown,
                "模型响应缺少 choices[0].message。",
                (int)response.StatusCode,
                errorBody: Bound(responseJson));
        }

        string? text = null;
        if (messageElem.TryGetProperty("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.String)
        {
            text = contentElem.GetString();
        }

        var toolCalls = new List<PureToolCall>();
        if (messageElem.TryGetProperty("tool_calls", out var toolCallsElem) && toolCallsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in toolCallsElem.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idElem) ? idElem.GetString() : null;
                var name = "";
                var args = "{}";
                if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                {
                    if (fn.TryGetProperty("name", out var nameElem) && nameElem.ValueKind == JsonValueKind.String)
                    {
                        name = nameElem.GetString() ?? "";
                    }
                    if (fn.TryGetProperty("arguments", out var argsElem) && argsElem.ValueKind == JsonValueKind.String)
                    {
                        args = argsElem.GetString() ?? "{}";
                    }
                }
                toolCalls.Add(new PureToolCall(id ?? Guid.NewGuid().ToString("N"), name, args));
            }
        }

        span.Tag("toolCalls", toolCalls.Count);
        span.Tag("textChars", text?.Length ?? 0);
        var usage = root.TryGetProperty("usage", out var usageRoot) && usageRoot.ValueKind == JsonValueKind.Object
            ? ChatCompletionSseParser.ReadUsage(usageRoot) : null;
        RecordUsage(span, usage);
        var finishReason = firstChoice.TryGetProperty("finish_reason", out var finish) &&
                           finish.ValueKind == JsonValueKind.String ? finish.GetString() : null;
        var serverSearches = ChatCompletionSseParser.ReadServerToolCallSearches(messageElem);
        var citationSearch = ChatCompletionSseParser.ReadCitationSearch(messageElem);
        IReadOnlyList<PureWebSearchEvent>? webSearches = null;
        if (serverSearches is { Count: > 0 } && citationSearch is not null)
        {
            var merged = new List<PureWebSearchEvent>(serverSearches.Count + 1);
            merged.AddRange(serverSearches);
            merged.Add(citationSearch);
            webSearches = merged;
        }
        else if (serverSearches is { Count: > 0 })
        {
            webSearches = serverSearches;
        }
        else if (citationSearch is not null)
        {
            webSearches = [citationSearch];
        }
        return new PureModelResponse(text, toolCalls, finishReason, usage)
        {
            ReasoningContent = ChatCompletionSseParser.ReadThinking(messageElem),
            WebSearches = webSearches,
        };
    }

    private static void RecordUsage(PerfSpan span, PureUsage? usage)
    {
        if (usage is not { IsEmpty: false }) return;
        if (usage.InputTokens is { } input) span.Tag("promptTokens", input);
        if (usage.OutputTokens is { } output) span.Tag("completionTokens", output);
        if (usage.TotalTokens is { } total) span.Tag("totalTokens", total);
        if (usage.CacheReadTokens is { } cached) span.Tag("cachedTokens", cached);
        if (usage.CacheWriteTokens is { } cacheWrite) span.Tag("cacheWriteTokens", cacheWrite);
    }

    /// <summary>
    /// 流式请求：以 stream=true 发起，增量消费 SSE，回调逐分片派发，
    /// 返回聚合后的完整响应；data: [DONE] 或流结束即收束。
    /// </summary>
    public async Task<PureModelResponse> GenerateStreamingAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks = null,
        CancellationToken cancellationToken = default)
    {
        var completion = await StreamAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        return completion.ToResponse();
    }

    /// <summary>
    /// 流式请求的完整形态：返回带 choice/事件计数/是否见到 [DONE] 的聚合快照，
    /// 便于调用方做落后分片诊断与断言。
    /// </summary>
    public async Task<StreamedCompletion> StreamAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        using var http = PerfTracer.Step("model.http", "mode", "streaming");
        for (var attempt = 1; ; attempt++)
        {
            using var httpRequest = CreateRequest(request, streaming: true);
            using var timeout = CreateAttemptTimeout(cancellationToken);
            var attemptToken = timeout?.Token ?? cancellationToken;
            var delivered = false;
            var tracked = TrackDeliveries(callbacks, () => delivered = true);
            try
            {
                var requestStarted = PerfTracer.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                using var response = await SendAsync(httpRequest, attemptToken).ConfigureAwait(false);
                http.Tag("status", (long)response.StatusCode);
                if (requestStarted != 0)
                    http.Tag("ttfbMs", (long)System.Diagnostics.Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds);
                return await ReadStreamAsync(response, tracked, attemptToken, requestStarted).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested &&
                                                           timeout?.IsCancellationRequested == true)
            {
                http.Fail("Timeout");
                throw AttemptTimeout(error);
            }
            catch (OperationCanceledException)
            {
                http.Cancel();
                throw;
            }
            catch (ModelClientException error) when (!delivered && request.NativeWebSearch &&
                                                     error.Kind == ModelClientErrorKind.InvalidRequest &&
                                                     TryDowngradeWebSearch(error, http))
            {
                // 端点不支持当前服务端搜索工具：降级后立即重试，不消耗重试预算。
                attempt--;
                continue;
            }
            catch (ModelClientException error) when (attempt < MaxAttempts && !delivered &&
                                                     _streamUsageSupported &&
                                                     error.Kind == ModelClientErrorKind.InvalidRequest &&
                                                     MentionsStreamOptions(error))
            {
                // 旧网关不认识 stream_options：去掉它再试，不消耗重试预算。
                _streamUsageSupported = false;
                http.Tag("streamOptions", "unsupported");
                attempt--;
                continue;
            }
            // 瞬时故障可以重放：已经交付过增量时先通知 UI 丢弃半成品，
            // 否则重试文本会拼在旧文本后面。工具尚未执行，重放不会产生副作用。
            catch (Exception error) when (attempt < MaxAttempts && IsRetryable(error))
            {
                http.Tag($"retry{attempt}", error.GetType().Name);
                if (delivered) callbacks?.OnRestart?.Invoke();
                await DelayBeforeRetryAsync(attempt, cancellationToken).ConfigureAwait(false);
            }
            // SSE 通道持续失败但普通通道可用时，降级为一次性请求完成本轮。
            // 工具尚未执行，因此这不是重放副作用；UI 通过 OnRestart 丢弃半成品。
            catch (Exception error) when (attempt >= MaxAttempts && IsRetryable(error))
            {
                http.Tag("fallback", "non-streaming");
                if (delivered) callbacks?.OnRestart?.Invoke();
                return await GenerateNonStreamingCompletionAsync(request, callbacks, error, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                http.Fail(error.GetType().Name);
                throw;
            }
        }
    }

    /// <summary>
    /// 流式通道不可用时的降级路径：走一次性请求，并把最终结果按“整块”回放给回调。
    /// 这是真实的一次性投递，不伪造分片边界。
    /// </summary>
    private async Task<StreamedCompletion> GenerateNonStreamingCompletionAsync(
        PureModelRequest request, ModelStreamCallbacks? callbacks, Exception streamFailure,
        CancellationToken cancellationToken)
    {
        PureModelResponse response;
        try
        {
            response = await GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ModelClientException)
        {
            throw;
        }
        catch (Exception error)
        {
            // 降级通道也失败时必须给出结构化传输错误，而不是把解析异常漏给上层。
            throw new ModelClientException(ModelClientErrorKind.Transport,
                $"流式失败后降级请求也失败：{error.Message}（原始流错误：{streamFailure.Message}）",
                innerException: error);
        }
        var completion = new StreamedCompletion();
        var choice = completion.Choice(0);
        if (!string.IsNullOrEmpty(response.ReasoningContent))
        {
            choice.AppendThinking(response.ReasoningContent);
            callbacks?.OnThinkingDelta?.Invoke(response.ReasoningContent);
        }
        if (response.WebSearches is { Count: > 0 } searches)
        {
            foreach (var search in searches)
            {
                choice.RecordWebSearch(search);
                callbacks?.OnWebSearch?.Invoke(search);
            }
        }
        if (!string.IsNullOrEmpty(response.Text))
        {
            choice.AppendText(response.Text);
            callbacks?.OnTextDelta?.Invoke(response.Text);
        }
        for (var i = 0; i < response.ToolCalls.Count; i++)
        {
            var call = response.ToolCalls[i];
            choice.AppendToolCallChunk(i, call.Id, call.Name, call.ArgumentsJson);
            callbacks?.OnToolCallChunk?.Invoke(call.Id, call.Name, call.ArgumentsJson);
            callbacks?.OnToolCallChunkIndexed?.Invoke(i, call.Id, call.Name, call.ArgumentsJson);
        }
        choice.SetFinishReason(response.FinishReason ?? "stop");
        completion.Usage = response.Usage;
        completion.SawDone = true;
        callbacks?.OnCompleted?.Invoke();
        return completion;
    }

    /// <summary>读取 SSE 流：逐帧解析，并在启用埋点时统计帧数、TTFT 与帧间隔。</summary>
    private async Task<StreamedCompletion> ReadStreamAsync(HttpResponseMessage response,
        ModelStreamCallbacks? callbacks, CancellationToken cancellationToken, long requestStarted)
    {
        using var streamSpan = PerfTracer.Step("model.stream");

        var parser = new ChatCompletionSseParser();
        // 帧间隔统计：最大间隔定位“流式卡顿”，p95 反映整体抖动。只在启用时维护，未启用时零开销。
        var gapWatch = PerfTracer.Enabled ? System.Diagnostics.Stopwatch.StartNew() : null;
        var frameCount = 0;
        long maxGapMs = 0;
        long firstDataMs = -1;
        long firstContentMs = -1;
        var gaps = gapWatch is null ? null : new BoundedGapHistogram();

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await foreach (var sse in ServerSentEvents.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
                {
                    if (sse.IsDone)
                    {
                        parser.Completion.SawDone = true;
                        break;
                    }

                    if (gapWatch is not null)
                    {
                        var now = gapWatch.ElapsedMilliseconds;
                        if (firstDataMs < 0) firstDataMs = now;
                        else
                        {
                            var gap = now - gaps!.LastMs;
                            if (gap > maxGapMs) maxGapMs = gap;
                            gaps.Add(gap);
                        }
                        gaps!.LastMs = now;
                        frameCount++;
                    }

                    parser.TryApply(sse, callbacks);
                    if (requestStarted != 0 && firstContentMs < 0 && parser.Completion.Primary is { } primary &&
                        (primary.TextDeltaCount > 0 || primary.ThinkingDeltaCount > 0 ||
                         primary.ToolCallChunkCount > 0 || primary.WebSearchCount > 0))
                        firstContentMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds;
                }
            }
        }
        catch (ModelClientException error)
        {
            streamSpan.Fail(error.GetType().Name);
            throw;
        }
        catch (OperationCanceledException)
        {
            streamSpan.Cancel();
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            streamSpan.Fail(ex.GetType().Name);
            throw ModelClientErrorMapper.FromTransport(ex);
        }

        if (gapWatch is not null)
        {
            streamSpan.Tag("frames", frameCount);
            if (firstContentMs >= 0) streamSpan.Tag("ttftMs", firstContentMs);
            if (firstDataMs >= 0) streamSpan.Tag("firstFrameMs", firstDataMs);
            streamSpan.Tag("maxGapMs", maxGapMs);
            if (gaps is { Count: > 0 }) streamSpan.Tag("p95GapMs", gaps.Percentile(95));
        }

        if (!parser.Completion.SawDone)
        {
            // 没有 [DONE] 但有有效增量：部分网关直接关流；只要已解析出内容就按正常结束处理。
            if (parser.Completion.EventCount == 0)
            {
                streamSpan.Fail("Transport");
                throw new ModelClientException(
                    ModelClientErrorKind.Transport,
                    "流式响应在收到任何数据帧之前结束。");
            }

            var primary = parser.Completion.Primary;
            if (primary is { ThinkingDeltaCount: > 0, TextDeltaCount: 0, ToolCallChunkCount: 0, FinishReason: null })
            {
                streamSpan.Fail("Transport");
                throw new ModelClientException(ModelClientErrorKind.Transport,
                    "流式响应在思考后中断，尚未收到正文、工具调用或结束信号。");
            }

            // 例外：工具参数必须完整。缺 [DONE] 且没有 finish_reason 时，tool_calls 很可能被截断，
            // 半截 JSON 写入历史会让后续回合持续失败。
            if (primary is { ToolCalls.Count: > 0 } && primary.FinishReason is null)
            {
                foreach (var call in primary.ToolCalls)
                {
                    try
                    {
                        using var _ = JsonDocument.Parse(call.ArgumentsJson);
                    }
                    catch (JsonException)
                    {
                        streamSpan.Fail("Transport");
                        throw new ModelClientException(ModelClientErrorKind.Transport,
                            "流式响应在工具参数传输完成前中断，本次工具调用未执行。");
                    }
                }
            }
        }

        if (parser.Completion.Usage is not null) RecordUsage(streamSpan, parser.Completion.Usage);
        callbacks?.OnCompleted?.Invoke();
        return parser.Completion;
    }

    private HttpRequestMessage CreateRequest(PureModelRequest request, bool streaming)
    {
        var model = string.IsNullOrWhiteSpace(request.ModelId) ? _defaultModelId : request.ModelId;
        if (string.IsNullOrWhiteSpace(model))
            throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                "未配置模型：请在设置中填写端点模型或选择可用模型。");
        var searchToolType = ResolveNativeWebSearchToolType(request, model);
        _lastWebSearchToolType = searchToolType;
        var requestBody = BuildRequestBody(request, model, streaming, _streamUsageSupported,
            includeNativeWebSearch: searchToolType is not null, nativeWebSearchToolType: searchToolType);

        var json = JsonSerializer.Serialize(requestBody);
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        if (streaming)
        {
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        foreach (var header in AdditionalHeaders)
        {
            httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return httpRequest;
    }

    /// <summary>
    /// 单个请求的最大尝试次数（含首次）。只对限流、5xx 与传输层失败重试；
    /// 4xx 参数/鉴权错误重试没有意义，会立即失败。
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>网关明确拒绝 stream_options 后降级，后续请求不再索取流式 usage。</summary>
    private bool _streamUsageSupported = true;

    private enum NativeSearchMode { Auto, StandardOnly, Disabled }

    /// <summary>服务端搜索工具降级状态：官方 DeepSeek 优先 deepseek_web_search，被拒则退回 web_search，再被拒则关闭。</summary>
    private NativeSearchMode _webSearchMode = NativeSearchMode.Auto;
    private string? _lastWebSearchToolType;

    private string? ResolveNativeWebSearchToolType(PureModelRequest request, string model)
    {
        if (!request.NativeWebSearch || _webSearchMode == NativeSearchMode.Disabled) return null;
        if (_webSearchMode == NativeSearchMode.Auto && SseModelClientBase.IsOfficialDeepSeekTarget(_baseUrl, model))
            return "deepseek_web_search";
        return "web_search";
    }

    private bool TryDowngradeWebSearch(ModelClientException error, PerfSpan span)
    {
        if (!MentionsWebSearch(error)) return false;
        if (_lastWebSearchToolType == "deepseek_web_search" && _webSearchMode == NativeSearchMode.Auto)
        {
            _webSearchMode = NativeSearchMode.StandardOnly;
            span.Tag("nativeWebSearch", "standard-fallback");
            return true;
        }
        if (_lastWebSearchToolType == "web_search" && _webSearchMode != NativeSearchMode.Disabled)
        {
            _webSearchMode = NativeSearchMode.Disabled;
            span.Tag("nativeWebSearch", "unsupported");
            return true;
        }
        return false;
    }

    // 重试规则与其他原生客户端共用（ModelRetryPolicy）。
    private static bool IsRetryable(Exception error) => ModelRetryPolicy.IsRetryable(error);

    private static bool MentionsStreamOptions(ModelClientException error) =>
        (error.ErrorBody ?? "").Contains("stream_options", StringComparison.OrdinalIgnoreCase) ||
        (error.Message ?? "").Contains("stream_options", StringComparison.OrdinalIgnoreCase);

    private static bool MentionsWebSearch(ModelClientException error)
    {
        var text = (error.ErrorBody ?? "") + " " + (error.Message ?? "");
        if (text.Contains("web_search", StringComparison.OrdinalIgnoreCase)) return true;
        return text.Contains("tools", StringComparison.OrdinalIgnoreCase) &&
               (text.Contains("function", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("type", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("unknown", StringComparison.OrdinalIgnoreCase));
    }

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken) =>
        ModelRetryPolicy.DelayBeforeRetryAsync(attempt, cancellationToken);

    private static ModelStreamCallbacks? TrackDeliveries(ModelStreamCallbacks? callbacks, Action delivered) =>
        ModelRetryPolicy.TrackDeliveries(callbacks, delivered);

    // 超时属于整次尝试，必须存活到成功/错误响应体或 SSE 消费结束。
    private CancellationTokenSource? CreateAttemptTimeout(CancellationToken cancellationToken)
    {
        if (_requestTimeout is not { } duration) return null;
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(duration);
        return timeout;
    }

    private TimeoutException AttemptTimeout(OperationCanceledException error) =>
        new($"模型请求超过配置的 {_requestTimeout!.Value.TotalSeconds:0.#} 秒超时。", error);

    /// <summary>发送 HTTP 请求。virtual 供本机/离线环境注入脚本化响应（测试与诊断探针）。</summary>
    protected virtual async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            // 尝试 token 尚未取消：注入 HttpClient 自身超时仍按可重试传输失败处理。
            throw new ModelClientException(ModelClientErrorKind.Transport,
                "模型请求被 HTTP 客户端超时取消。", innerException: error);
        }
        catch (OperationCanceledException)
        {
            // 用户取消与配置超时由拥有整次尝试的调用方区分。
            throw;
        }
        catch (Exception ex)
        {
            throw ModelClientErrorMapper.FromTransport(ex);
        }

        if (response.IsSuccessStatusCode) return response;

        try
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw ModelClientErrorMapper.FromStatus(response.StatusCode, errorBody);
        }
        finally
        {
            response.Dispose();
        }
    }

    /// <summary>把非流式的错误响应体（含 error 对象）映射为结构化异常。</summary>
    private static void ThrowIfStreamError(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return;

        try
        {
            using var doc = JsonDocument.Parse(responseJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var error) &&
                error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
            {
                throw ModelClientErrorMapper.FromStreamError(error);
            }
        }
        catch (JsonException)
        {
            // 非 JSON 响应体交由后续解析报错，这里不吞掉原始内容。
        }
    }

    private static string Bound(string body) =>
        body.Length <= ModelClientErrorMapper.MaxErrorBodyLength
            ? body
            : body[..ModelClientErrorMapper.MaxErrorBodyLength] + "…";

    public static Dictionary<string, object> BuildRequestBody(PureModelRequest request, string model, bool streaming,
        bool includeStreamUsage = true, bool includeNativeWebSearch = true, string? nativeWebSearchToolType = null)
    {
        var messagesList = new List<object>();
        List<(string CallId, PureImageAttachment Image)>? pendingToolImages = null;
        void FlushPendingToolImages()
        {
            if (pendingToolImages is not { Count: > 0 }) return;
            var parts = new List<object>(pendingToolImages.Count + 2);
            var callIds = string.Join(", ", pendingToolImages.Select(x => x.CallId).Distinct(StringComparer.Ordinal));
            parts.Add(new { type = "text", text = $"[工具返回的图片附件 · call_id: {callIds}]" });
            var missing = 0;
            foreach (var (_, img) in pendingToolImages)
            {
                var data = SessionImageStore.Resolve(img);
                if (string.IsNullOrEmpty(data)) { missing++; continue; }
                parts.Add(new
                {
                    type = "image_url",
                    image_url = new { url = $"data:{img.MimeType};base64,{data}" }
                });
            }
            if (missing > 0)
                parts.Add(new { type = "text", text = $"[有 {missing} 张历史工具图片附件已不可读，未随本次请求发送]" });
            messagesList.Add(new { role = "user", content = parts });
            pendingToolImages.Clear();
        }
        var requiresReasoningContent = model.Contains("deepseek", StringComparison.OrdinalIgnoreCase) &&
                                       request.ToolNames.Count > 0;
        foreach (var msg in request.Messages)
        {
            if (msg.Role != PureAgentRole.Tool)
                FlushPendingToolImages();

            var roleStr = msg.Role switch
            {
                PureAgentRole.System => "system",
                PureAgentRole.Assistant => "assistant",
                PureAgentRole.Tool => "tool",
                _ => "user",
            };

            var text = msg.Content ?? string.Empty;

            if (msg.Role == PureAgentRole.Tool)
            {
                var callId = msg.ToolCallId ?? "call_0";
                messagesList.Add(new
                {
                    role = "tool",
                    content = text,
                    tool_call_id = callId
                });
                if (msg.Images is { Count: > 0 } toolImgs)
                {
                    pendingToolImages ??= [];
                    foreach (var img in toolImgs)
                        pendingToolImages.Add((callId, img));
                }
            }
            else if (msg.Role == PureAgentRole.Assistant)
            {
                var assistant = new Dictionary<string, object>
                {
                    ["role"] = "assistant",
                    ["content"] = text,
                };
                // DeepSeek 的工具请求要求所有历史助手消息带推理字段，包括未调用工具的轮次。
                // 旧历史没有原值时只补空字段，不把正文或工具结果伪装成推理。
                if (msg.ReasoningContent is not null || requiresReasoningContent)
                    assistant["reasoning_content"] = msg.ReasoningContent ?? string.Empty;
                if (msg.ToolCalls is { Count: > 0 } calls)
                {
                    var tcList = new List<object>();
                    foreach (var c in calls)
                    {
                        tcList.Add(new
                        {
                            id = c.Id,
                            type = "function",
                            function = new
                            {
                                name = c.Name,
                                arguments = c.ArgumentsJson
                            }
                        });
                    }
                    assistant["tool_calls"] = tcList;
                }
                messagesList.Add(assistant);
            }
            else if (msg.Images is { Count: > 0 } images && msg.Role == PureAgentRole.User)
            {
                var parts = new List<object>();
                if (text.Length > 0) parts.Add(new { type = "text", text });
                var missing = 0;
                foreach (var img in images)
                {
                    // 外置引用按路径回取；文件已不在时跳过该图，不让整轮请求失败。
                    var data = SessionImageStore.Resolve(img);
                    if (string.IsNullOrEmpty(data))
                    {
                        missing++;
                        continue;
                    }
                    parts.Add(new
                    {
                        type = "image_url",
                        image_url = new { url = $"data:{img.MimeType};base64,{data}" }
                    });
                }
                if (missing > 0)
                    parts.Add(new { type = "text", text = $"[有 {missing} 张历史附件的本地文件已不可读，未随本次请求发送]" });
                messagesList.Add(new
                {
                    role = "user",
                    content = parts
                });
            }
            else
            {
                messagesList.Add(new
                {
                    role = roleStr,
                    content = text
                });
            }
        }
        FlushPendingToolImages();

        // 同名定义只保留第一条，避免插件与内置工具重名时 ToDictionary 直接抛异常。
        var definitionsMap = (request.ToolDefinitions ?? Array.Empty<PureToolDefinition>())
            .GroupBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var builtinMap = BuiltinDefinitionMap;

        var toolsList = new List<object>();
        foreach (var tool in request.ToolNames.Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal))
        {
            toolsList.Add(new
            {
                type = "function",
                function = ResolveFunctionTool(tool, definitionsMap, builtinMap)
            });
        }
        if (request.NativeWebSearch && includeNativeWebSearch && !SseModelClientBase.HasClientWebSearch(request.ToolNames))
        {
            toolsList.Add(new { type = string.IsNullOrWhiteSpace(nativeWebSearchToolType) ? "web_search" : nativeWebSearchToolType });
        }

        var requestBody = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = streaming
        };

        // 采样温度只在调用方显式指定时发送。此前固定 0.2 是一个没有依据的"更稳"猜测：
        // 推理型模型会直接拒绝非默认 temperature，其它端点也会因此偏离自己的调优默认值。
        if (request.Temperature is { } temperature)
            requestBody["temperature"] = temperature;

        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort) &&
            !string.Equals(request.ReasoningEffort, "off", StringComparison.OrdinalIgnoreCase))
        {
            // OpenAI 兼容网关的通用推理强度字段；不支持的网关通常会忽略未知字段。
            requestBody["reasoning_effort"] = request.ReasoningEffort;
        }

        if (toolsList.Count > 0)
        {
            requestBody["tools"] = toolsList;
            requestBody["tool_choice"] = "auto";
        }

        // 流式请求默认不返回 usage；显式索取后网关会在最后一帧给出真实 token 数。
        // 这是用量统计与长程上下文预算的唯一可信来源，缺失时只能估算。
        // 极少数旧网关不认 stream_options：收到明确拒绝后自动降级，不让整个会话失败。
        if (streaming && includeStreamUsage)
        {
            requestBody["stream_options"] = new { include_usage = true };
        }

        // 唯一增长的数组放在最后；历史之前的实际 HTTP 字节包含固定的工具及其属性顺序。
        requestBody["messages"] = messagesList;
        return requestBody;
    }

    private static object ResolveFunctionTool(
        string toolName,
        IReadOnlyDictionary<string, PureToolDefinition> definitions,
        IReadOnlyDictionary<string, PureToolDefinition> builtins)
    {
        if (definitions.TryGetValue(toolName, out var def) || builtins.TryGetValue(toolName, out def))
        {
            return new
            {
                name = def.Name,
                description = def.Description,
                parameters = ParseToolSchema(def.Name, def.ParametersJsonSchema)
            };
        }

        return new
        {
            name = toolName,
            description = $"自定义工具 {toolName}",
            parameters = new { type = "object" }
        };
    }

    private static Dictionary<string, PureToolDefinition> CreateBuiltinDefinitionMap() =>
        ProductionToolDispatcher.GetBuiltinToolDefinitions()
            .GroupBy(d => d.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, PureToolDefinition> BuiltinDefinitionMap =
        CreateBuiltinDefinitionMap();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonElement> SchemaCache =
        new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InvalidSchemaWarned =
        new(StringComparer.Ordinal);

    /// <summary>宽松参数 Schema：`{ "type": "object" }`。解析失败或无 Schema 时使用。</summary>
    private static readonly JsonElement LooseSchema = CreateLooseSchema();

    private static JsonElement CreateLooseSchema()
    {
        using var document = JsonDocument.Parse("""{"type":"object"}""");
        return document.RootElement.Clone();
    }

    /// <summary>
    /// 解析并缓存工具参数 Schema。工具声明每个回合都会重新组装，
    /// 重复 JsonDocument.Parse 既拖慢请求构建，也会制造大量短命 JsonElement。
    /// 缓存按 Schema 文本去重；解析失败时保留可调度性但发出一次诊断，不再静默无迹。
    /// </summary>
    public static JsonElement ParseToolSchema(string toolName, string schemaText)
    {
        if (string.IsNullOrWhiteSpace(schemaText)) return LooseSchema;
        if (SchemaCache.TryGetValue(schemaText, out var cached)) return cached;

        JsonElement parsed;
        try
        {
            using var document = JsonDocument.Parse(schemaText);
            parsed = document.RootElement.Clone();
        }
        catch (JsonException error)
        {
            if (InvalidSchemaWarned.TryAdd(toolName, 0))
                System.Diagnostics.Trace.TraceWarning(
                    "Tool '{0}' 的参数 Schema 不是合法 JSON，已回退为宽松对象：{1}", toolName, error.Message);
            return LooseSchema;
        }

        // 插件可能动态生成 Schema；给缓存一个上限，避免长期运行会话无限增长。
        if (SchemaCache.Count > 1024) SchemaCache.Clear();
        return SchemaCache.GetOrAdd(schemaText, parsed);
    }
}
