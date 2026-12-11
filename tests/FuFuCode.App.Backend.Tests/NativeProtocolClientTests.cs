using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Backend.Tests;

/// <summary>
/// FUMO 原生 Anthropic Messages / OpenAI Responses 协议：请求体形状、SSE 解析、
/// 签名思考与加密推理的跨轮回传、网关拒绝可选字段后的降级，以及完整工具回合。
/// 全部离线：脚本化 HttpMessageHandler 捕获真实请求体并返回真实 SSE 字节流。
/// </summary>
internal static class NativeProtocolClientTests
{
    public static async Task RunAsync(Checks checks)
    {
        Catalog(checks);
        await AnthropicRequestShape(checks);
        await AnthropicStreamAndReplay(checks);
        await AnthropicRecoveries(checks);
        await AnthropicNonStreamingAndErrors(checks);
        await ResponsesRequestShape(checks);
        await ResponsesStreamAndReplay(checks);
        await ResponsesRecoveriesAndFailures(checks);
        await GoogleGeminiProtocol(checks);
        await NativeWebSearchProtocols(checks);
        await EngineRoundTrip(checks);
    }

    // ───────────────────────── 夹具 ─────────────────────────

    private sealed class Scripted : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();
        public List<(string Url, Dictionary<string, string> Headers, JsonDocument Body)> Requests { get; } = new();

        public Scripted Then(int status, string body, string contentType = "application/json")
        {
            _responses.Enqueue(() => new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(body, Encoding.UTF8, contentType) });
            return this;
        }

        public Scripted ThenSse(params string[] frames) =>
            Then(200, string.Concat(frames.Select(frame => "data: " + frame + "\n\n")), "text/event-stream");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            var text = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.RequestUri!.ToString(), headers, JsonDocument.Parse(text)));
            if (_responses.Count == 0) throw new InvalidOperationException("没有更多脚本化响应。");
            return _responses.Dequeue()();
        }
    }

    private static PureModelRequest Request(IReadOnlyList<PureAgentMessage> messages, string model,
        string? effort = "high", params string[] tools) =>
        new(messages, tools, model, ReasoningEffort: effort);

    private static readonly PureAgentMessage[] Conversation =
    [
        new(PureAgentRole.System, "你是 FUMO。"),
        new(PureAgentRole.User, "读两个文件"),
        new(PureAgentRole.Assistant, "好的", ToolCalls:
        [
            new PureToolCall("toolu_1", "read_file", "{\"path\":\"a.txt\"}"),
            new PureToolCall("toolu_2", "read_file", "{\"path\":\"b.txt\"}"),
        ]),
        new(PureAgentRole.Tool, "AAA", ToolCallId: "toolu_1"),
        new(PureAgentRole.Tool, "BBB", ToolCallId: "toolu_2"),
        new(PureAgentRole.User, "继续"),
    ];

    private static void Catalog(Checks checks)
    {
        checks.Equal(ModelApi.OpenAiCompletions, ModelApi.Normalize(null), "未设置协议时按 Chat Completions，旧配置不变");
        checks.Check(ModelApi.CreateClient("anthropic-messages", "https://api.anthropic.com", "k", "m") is AnthropicMessagesModelClient &&
                     ModelApi.CreateClient("openai-responses", "https://api.openai.com/v1", "k", "m") is OpenAiResponsesModelClient &&
                     ModelApi.CreateClient("google-generative-ai", "https://generativelanguage.googleapis.com/v1beta", "k", "m") is GoogleGeminiModelClient &&
                     ModelApi.CreateClient(null, "https://x/v1", "k", "m") is OpenAiCompatibleModelClient,
            "协议工厂按配置创建对应原生客户端");
        checks.Throws<ArgumentException>(() => ModelApi.CreateClient("grpc", "https://x", null, "m"), "未知协议直接报错，不退回 Chat Completions");

        var root = Path.Combine(Path.GetTempPath(), "fufucode-api-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AppSettingsStore(new AppDataLayout(root));
            store.Update(s => s with { Endpoint = new CompatibleEndpoint("anthropic", "https://api.anthropic.com/v1", "claude-opus-5-5", "ANTHROPIC_API_KEY", Api: ModelApi.AnthropicMessages) });
            checks.Equal(ModelApi.AnthropicMessages, new AppSettingsStore(new AppDataLayout(root)).Current.Endpoint?.Api, "端点协议写盘后可读回");
            checks.Check(store.BuildPiModelsJson()!.Contains("\"api\":\"anthropic-messages\""), "导出给 Pi 的 models.json 使用同名协议");
            checks.Throws<ArgumentException>(() => store.Update(s => s with { Endpoint = s.Endpoint! with { Api = "bogus" } }), "设置拒绝未知协议");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }

        checks.Equal("https://api.anthropic.com/v1/messages", new AnthropicMessagesModelClient("https://api.anthropic.com").Endpoint, "Anthropic 根地址补全 /v1/messages");
        checks.Equal("https://gw.example/v1/messages", new AnthropicMessagesModelClient("https://gw.example/v1/").Endpoint, "Anthropic …/v1 地址补全 /messages");
        checks.Equal("https://api.openai.com/v1/responses", new OpenAiResponsesModelClient("https://api.openai.com/v1").Endpoint, "Responses 地址补全 /responses");
        checks.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:generateContent",
            new GoogleGeminiModelClient("https://generativelanguage.googleapis.com", defaultModelId: "gemini-2.5-pro").Endpoint,
            "Gemini 根地址补全 /v1beta/models/{model}:generateContent");
    }

    // ───────────────────────── Anthropic ─────────────────────────

    private const string AnthropicFinal =
        """{"type":"message_start","message":{"model":"claude-opus-5-5","usage":{"input_tokens":5,"output_tokens":1}}}""";

    private static string[] AnthropicText(string text) =>
    [
        AnthropicFinal,
        """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
        "{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":" + JsonSerializer.Serialize(text) + "}}",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}""",
        """{"type":"message_stop"}""",
    ];

    private static async Task AnthropicRequestShape(Checks checks)
    {
        var handler = new Scripted().ThenSse(AnthropicText("ok")).ThenSse(AnthropicText("ok"));
        using var client = new AnthropicMessagesModelClient("https://api.anthropic.com", "sk-test", "claude-opus-5-5", new HttpClient(handler));
        await client.GenerateStreamingAsync(Request(Conversation, "claude-opus-5-5", "max", "read_file"));
        var (url, headers, body) = handler.Requests[0];
        var root = body.RootElement;
        checks.Check(url == "https://api.anthropic.com/v1/messages" && headers.GetValueOrDefault("x-api-key") == "sk-test" &&
                     headers.GetValueOrDefault("anthropic-version") == "2023-06-01" && !headers.ContainsKey("authorization"),
            "官方端点用 x-api-key + anthropic-version，不发 Bearer");
        checks.Check(root.GetProperty("system").GetString() == "你是 FUMO。" &&
                     root.GetProperty("messages").EnumerateArray().All(m => m.GetProperty("role").GetString() is "user" or "assistant"),
            "系统提示进顶层 system，messages 只有 user/assistant");
        var messages = root.GetProperty("messages").EnumerateArray().ToArray();
        checks.Equal(3, messages.Length, "消息按角色交替合并");
        var toolTurn = messages[2].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(toolTurn.Length == 3 && toolTurn[0].GetProperty("type").GetString() == "tool_result" &&
                     toolTurn[1].GetProperty("tool_use_id").GetString() == "toolu_2" && toolTurn[2].GetProperty("text").GetString() == "继续",
            "并行工具结果合并进同一条 user 消息，结果在前、正文在后");
        var assistant = messages[1].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(assistant[1].GetProperty("type").GetString() == "tool_use" &&
                     assistant[1].GetProperty("input").GetProperty("path").GetString() == "a.txt",
            "工具调用以 tool_use 回放，input 是对象而不是 JSON 字符串");
        checks.Check(root.GetProperty("thinking").GetProperty("type").GetString() == "adaptive" &&
                     root.GetProperty("thinking").GetProperty("display").GetString() == "summarized" &&
                     root.GetProperty("output_config").GetProperty("effort").GetString() == "max",
            "Claude 5.x 用自适应思考 + output_config.effort，显示摘要");
        checks.Check(!root.TryGetProperty("temperature", out _) && root.GetProperty("cache_control").GetProperty("type").GetString() == "ephemeral",
            "不发送 temperature，开启顶层提示缓存");
        var tool = root.GetProperty("tools")[0];
        checks.Check(tool.GetProperty("name").GetString() == "read_file" && tool.GetProperty("input_schema").GetProperty("type").GetString() == "object" &&
                     tool.GetProperty("eager_input_streaming").GetBoolean() && root.GetProperty("max_tokens").GetInt32() == 64000,
            "工具声明 input_schema；官方端点流式开启 eager_input_streaming；max_tokens 64000");

        using var legacy = new AnthropicMessagesModelClient("https://gw.example/v1", "sk-gw", "claude-sonnet-4-5", new HttpClient(handler));
        await legacy.GenerateStreamingAsync(Request(Conversation, "claude-sonnet-4-5", "low", "read_file"));
        var legacyRequest = handler.Requests[1];
        var legacyRoot = legacyRequest.Body.RootElement;
        checks.Check(legacyRoot.GetProperty("thinking").GetProperty("type").GetString() == "enabled" &&
                     legacyRoot.GetProperty("thinking").GetProperty("budget_tokens").GetInt32() == 4096 &&
                     !legacyRoot.TryGetProperty("output_config", out _),
            "Claude 4.5 及更早用 budget_tokens，不发 effort");
        checks.Check(legacyRequest.Headers.GetValueOrDefault("authorization") == "Bearer sk-gw" &&
                     !legacyRoot.GetProperty("tools")[0].TryGetProperty("eager_input_streaming", out _),
            "第三方网关同时带 Bearer，且不发官方专属字段");
    }

    private static readonly string[] AnthropicToolStream =
    [
        """{"type":"message_start","message":{"model":"claude-opus-5-5","usage":{"input_tokens":10,"cache_read_input_tokens":90,"cache_creation_input_tokens":20,"output_tokens":1}}}""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"先读"}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"文件"}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"SIG-abc"}}""",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}""",
        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"我来读。"}}""",
        """{"type":"content_block_stop","index":1}""",
        """{"type":"ping"}""",
        """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_9","name":"read_file","input":{}}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"pa"}}""",
        """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"th\":\"x.txt\"}"}}""",
        """{"type":"content_block_stop","index":2}""",
        """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":42}}""",
        """{"type":"message_stop"}""",
    ];

    private static async Task AnthropicStreamAndReplay(Checks checks)
    {
        var handler = new Scripted().ThenSse(AnthropicToolStream).ThenSse(AnthropicText("done"));
        using var client = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-opus-5-5", new HttpClient(handler));
        var thinking = new StringBuilder();
        var text = new StringBuilder();
        var fragments = 0;
        var response = await client.GenerateStreamingAsync(Request([new(PureAgentRole.User, "读 x")], "claude-opus-5-5", "high", "read_file"),
            new ModelStreamCallbacks
            {
                OnThinkingDelta = d => thinking.Append(d),
                OnTextDelta = d => text.Append(d),
                OnToolCallChunkIndexed = (_, _, _, _) => fragments++,
            });
        checks.Check(thinking.ToString() == "先读文件" && text.ToString() == "我来读。" && response.ReasoningContent == "先读文件",
            "思考与正文增量分别派发");
        checks.Check(response.ToolCalls.Single() is { Id: "toolu_9", Name: "read_file", ArgumentsJson: "{\"path\":\"x.txt\"}" } && fragments == 3,
            "tool_use 参数按 input_json_delta 分片拼接");
        checks.Check(response.FinishReason == "tool_calls" && response.Usage is { InputTokens: 120, OutputTokens: 42, CacheReadTokens: 90, CacheWriteTokens: 20 },
            "stop_reason 映射为 tool_calls；输入用量含缓存读写");
        checks.Check(response.ProviderState is { } state && state.Contains("SIG-abc") && state.Contains("\"anthropic-messages\""),
            "签名思考块进入 ProviderState");

        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "读 x"),
            new(PureAgentRole.Assistant, response.Text ?? "", ToolCalls: response.ToolCalls) { ProviderState = response.ProviderState },
            new(PureAgentRole.Tool, "XXX", ToolCallId: "toolu_9"),
        };
        await client.GenerateStreamingAsync(Request(history, "claude-opus-5-5", "high", "read_file"));
        var replayed = handler.Requests[1].Body.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(replayed.Length == 3 && replayed[0].GetProperty("type").GetString() == "thinking" &&
                     replayed[0].GetProperty("signature").GetString() == "SIG-abc" && replayed[0].GetProperty("thinking").GetString() == "先读文件" &&
                     replayed[2].GetProperty("input").GetProperty("path").GetString() == "x.txt",
            "下一轮按原顺序逐字节回放签名思考块、正文与工具调用");

        var edited = history[1] with { Content = "被压缩改写的正文" };
        handler.ThenSse(AnthropicText("ok"));
        await client.GenerateStreamingAsync(Request([history[0], edited, history[2]], "claude-opus-5-5", "high", "read_file"));
        var rebuilt = handler.Requests[2].Body.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(rebuilt.All(block => block.GetProperty("type").GetString() != "thinking"),
            "消息被改写后不再回放旧思考块（签名已不匹配）");
    }

    private static async Task AnthropicRecoveries(Checks checks)
    {
        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "hi"),
            new(PureAgentRole.Assistant, "我来读。", ToolCalls: [new PureToolCall("toolu_9", "read_file", "{\"path\":\"x.txt\"}")])
            {
                ProviderState = """{"api":"anthropic-messages","content":[{"type":"thinking","thinking":"t","signature":"S"},{"type":"text","text":"我来读。"},{"type":"tool_use","id":"toolu_9","name":"read_file","input":{"path":"x.txt"}}]}""",
            },
            new(PureAgentRole.Tool, "X", ToolCallId: "toolu_9"),
        };
        const string signatureError = """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1.content.0: Invalid `signature` in `thinking` block. The block is bound to a different conversation."}}""";
        var handler = new Scripted()
            .Then(400, signatureError)
            .ThenSse(AnthropicText("ok"));
        using var client = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-opus-5-5", new HttpClient(handler)) { MaxAttempts = 1 };
        var result = await client.GenerateStreamingAsync(Request(history, "claude-opus-5-5"));
        var second = handler.Requests[1];
        checks.Check(result.Text == "ok" && second.Headers.GetValueOrDefault("anthropic-beta") == "thinking-binding-controls-2026-08-01" &&
                     second.Body.RootElement.GetProperty("thinking").GetProperty("block_binding").GetProperty("prefix_mismatch_behavior").GetString() == "drop_block",
            "思考签名失效：改用 drop_block 让服务端丢弃失效块后重发");

        var gateway = new Scripted()
            .Then(400, signatureError)
            .Then(400, """{"type":"error","error":{"type":"invalid_request_error","message":"Unexpected value(s) for the `anthropic-beta` header"}}""")
            .ThenSse(AnthropicText("ok"));
        using var gatewayClient = new AnthropicMessagesModelClient("https://gw.example/v1", "k", "claude-opus-5-5", new HttpClient(gateway)) { MaxAttempts = 1 };
        await gatewayClient.GenerateStreamingAsync(Request(history, "claude-opus-5-5"));
        var stripped = gateway.Requests[2].Body.RootElement;
        checks.Check(!gateway.Requests[2].Headers.ContainsKey("anthropic-beta") &&
                     stripped.GetProperty("messages")[1].GetProperty("content").EnumerateArray().All(b => b.GetProperty("type").GetString() != "thinking"),
            "网关不认 beta：剥离回放的思考块后重发");

        var limits = new Scripted()
            .Then(400, """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: 64000 > 32000, which is the maximum allowed number of output tokens for claude-x"}}""")
            .Then(400, """{"type":"error","error":{"type":"invalid_request_error","message":"cache_control: Extra inputs are not permitted"}}""")
            .ThenSse(AnthropicText("ok"));
        using var limited = new AnthropicMessagesModelClient("https://gw.example", "k", "claude-x", new HttpClient(limits)) { MaxAttempts = 1 };
        await limited.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "claude-x", null));
        var final = limits.Requests[2].Body.RootElement;
        checks.Check(final.GetProperty("max_tokens").GetInt32() == 32000 && !final.TryGetProperty("cache_control", out _) &&
                     !final.TryGetProperty("thinking", out _),
            "按错误给出的上限收紧 max_tokens；网关不认 cache_control 时去掉；思考关闭时不发 thinking");

        var reject = new Scripted().Then(400, """{"type":"error","error":{"type":"invalid_request_error","message":"messages: roles must alternate"}}""");
        using var rejecting = new AnthropicMessagesModelClient("https://gw.example", "k", "m", new HttpClient(reject)) { MaxAttempts = 1 };
        await checks.ThrowsAsync<ModelClientException>(() => rejecting.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "m")),
            "与可选字段无关的 400 不重发，如实失败");
        checks.Equal(1, reject.Requests.Count, "不可恢复的 400 只请求一次");
    }

    private static async Task AnthropicNonStreamingAndErrors(Checks checks)
    {
        var handler = new Scripted().Then(200, """
            {"type":"message","model":"claude-haiku-5-5","stop_reason":"tool_use",
             "content":[{"type":"text","text":"看看"},{"type":"tool_use","id":"t1","name":"list_dir","input":{"path":"."}}],
             "usage":{"input_tokens":7,"output_tokens":3}}
            """);
        using var client = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-haiku-5-5", new HttpClient(handler));
        var response = await client.GenerateAsync(Request([new(PureAgentRole.User, "hi")], "claude-haiku-5-5", null, "list_dir"));
        checks.Check(response.Text == "看看" && response.ToolCalls.Single().ArgumentsJson == "{\"path\":\".\"}" &&
                     response.FinishReason == "tool_calls" && handler.Requests[0].Body.RootElement.GetProperty("max_tokens").GetInt32() == 16000,
            "一次性响应解析正文与工具调用；非流式 max_tokens 16000");

        var overloaded = new Scripted()
            .ThenSse(AnthropicFinal, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""")
            .ThenSse(AnthropicText("恢复"));
        var restarts = 0;
        using var retrying = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "m", new HttpClient(overloaded)) { MaxAttempts = 2 };
        var retried = await retrying.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "m", null),
            new ModelStreamCallbacks { OnRestart = () => restarts++ });
        checks.Check(retried.Text == "恢复" && overloaded.Requests.Count == 2, "流内 overloaded_error 按可重试处理");

        var cut = new Scripted().ThenSse(AnthropicToolStream.Take(12).ToArray());
        using var cutClient = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "m", new HttpClient(cut)) { MaxAttempts = 1 };
        await checks.ThrowsAsync<ModelClientException>(() => cutClient.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "m")),
            "流在 message_stop 前断开时报错，不执行半截工具调用");

        var truncated = new Scripted().ThenSse(AnthropicToolStream.Take(12)
            .Append("""{"type":"message_delta","delta":{"stop_reason":"max_tokens"},"usage":{"output_tokens":9}}""")
            .Append("""{"type":"message_stop"}""").ToArray());
        using var truncatedClient = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "m", new HttpClient(truncated)) { MaxAttempts = 1 };
        await checks.ThrowsAsync<ModelClientException>(() => truncatedClient.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "m")),
            "max_tokens 截断了工具参数时报错，不执行");
    }

    // ───────────────────────── OpenAI Responses ─────────────────────────

    private static string[] ResponsesText(string text) =>
    [
        """{"type":"response.created","response":{"model":"gpt-5.5"}}""",
        "{\"type\":\"response.output_text.delta\",\"output_index\":0,\"delta\":" + JsonSerializer.Serialize(text) + "}",
        """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":4,"output_tokens":2,"total_tokens":6}}}""",
    ];

    private static async Task ResponsesRequestShape(Checks checks)
    {
        var handler = new Scripted().ThenSse(ResponsesText("ok"));
        using var client = new OpenAiResponsesModelClient("https://api.openai.com/v1", "sk-o", "gpt-5.5", new HttpClient(handler));
        await client.GenerateStreamingAsync(Request(Conversation, "gpt-5.5", "max", "read_file"));
        var (url, headers, body) = handler.Requests[0];
        var root = body.RootElement;
        checks.Check(url == "https://api.openai.com/v1/responses" && headers.GetValueOrDefault("authorization") == "Bearer sk-o",
            "Responses 请求 /responses，Bearer 鉴权");
        checks.Check(root.GetProperty("instructions").GetString() == "你是 FUMO。" && root.GetProperty("store").GetBoolean() == false &&
                     root.GetProperty("include")[0].GetString() == "reasoning.encrypted_content",
            "系统提示进 instructions；store=false 无状态并索取加密推理");
        var input = root.GetProperty("input").EnumerateArray().ToArray();
        checks.Check(input[0].GetProperty("content")[0].GetProperty("type").GetString() == "input_text" &&
                     input[2].GetProperty("type").GetString() == "function_call" && input[2].GetProperty("call_id").GetString() == "toolu_1" &&
                     input[2].GetProperty("arguments").GetString() == "{\"path\":\"a.txt\"}" &&
                     input[4].GetProperty("type").GetString() == "function_call_output" && input[5].GetProperty("output").GetString() == "BBB",
            "历史转为 input 项：function_call 与 function_call_output 按 call_id 对应");
        var tool = root.GetProperty("tools")[0];
        checks.Check(tool.GetProperty("type").GetString() == "function" && tool.GetProperty("name").GetString() == "read_file" &&
                     tool.GetProperty("strict").GetBoolean() == false && tool.GetProperty("parameters").GetProperty("type").GetString() == "object",
            "函数工具扁平声明且显式 strict=false");
        checks.Check(root.GetProperty("reasoning").GetProperty("effort").GetString() == "xhigh" &&
                     root.GetProperty("reasoning").GetProperty("summary").GetString() == "auto",
            "max 档映射为 xhigh，并请求推理摘要");
    }

    private static readonly string[] ResponsesToolStream =
    [
        """{"type":"response.created","response":{"model":"gpt-5.5"}}""",
        """{"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1"}}""",
        """{"type":"response.reasoning_summary_text.delta","output_index":0,"summary_index":0,"delta":"计划"}""",
        """{"type":"response.reasoning_summary_text.delta","output_index":0,"summary_index":1,"delta":"第二段"}""",
        """{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","status":"completed","summary":[{"type":"summary_text","text":"计划"}],"encrypted_content":"ENC-xyz"}}""",
        """{"type":"response.output_item.added","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_A","name":"read_file","arguments":""}}""",
        """{"type":"response.function_call_arguments.delta","output_index":1,"item_id":"fc_1","delta":"{\"path\":"}""",
        """{"type":"response.function_call_arguments.delta","output_index":1,"item_id":"fc_1","delta":"\"y.txt\"}"}""",
        """{"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_A","name":"read_file","arguments":"{\"path\":\"y.txt\"}"}}""",
        """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":100,"input_tokens_details":{"cached_tokens":64},"output_tokens":30,"total_tokens":130}}}""",
    ];

    private static async Task ResponsesStreamAndReplay(Checks checks)
    {
        var handler = new Scripted().ThenSse(ResponsesToolStream).ThenSse(ResponsesText("done"));
        using var client = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5.5", new HttpClient(handler));
        var thinking = new StringBuilder();
        var response = await client.GenerateStreamingAsync(Request([new(PureAgentRole.User, "读 y")], "gpt-5.5", "high", "read_file"),
            new ModelStreamCallbacks { OnThinkingDelta = d => thinking.Append(d) });
        checks.Check(thinking.ToString() == "计划\n\n第二段", "推理摘要流入思考区，多段之间空行分隔");
        checks.Check(response.ToolCalls.Single() is { Id: "call_A", Name: "read_file", ArgumentsJson: "{\"path\":\"y.txt\"}" } &&
                     response.FinishReason == "tool_calls", "函数调用按 call_id 聚合参数增量，完成项不重复拼接");
        checks.Check(response.Usage is { InputTokens: 100, OutputTokens: 30, CacheReadTokens: 64 }, "用量含缓存命中");
        checks.Check(response.ProviderState is { } state && state.Contains("ENC-xyz") && !state.Contains("\"status\""),
            "加密推理项进入 ProviderState（去掉只读的 status）");

        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "读 y"),
            new(PureAgentRole.Assistant, "", ToolCalls: response.ToolCalls) { ProviderState = response.ProviderState },
            new(PureAgentRole.Tool, "YYY", ToolCallId: "call_A"),
        };
        await client.GenerateStreamingAsync(Request(history, "gpt-5.5", "high", "read_file"));
        var input = handler.Requests[1].Body.RootElement.GetProperty("input").EnumerateArray().ToArray();
        checks.Check(input.Length == 4 && input[1].GetProperty("type").GetString() == "reasoning" &&
                     input[1].GetProperty("encrypted_content").GetString() == "ENC-xyz" &&
                     input[2].GetProperty("type").GetString() == "function_call" && input[3].GetProperty("call_id").GetString() == "call_A",
            "下一轮先回传推理项，再回传函数调用与结果");
    }

    private static async Task ResponsesRecoveriesAndFailures(Checks checks)
    {
        var handler = new Scripted()
            .Then(400, """{"error":{"message":"Unsupported value: 'xhigh' is not supported with this model.","type":"invalid_request_error","param":"reasoning.effort"}}""")
            .ThenSse(ResponsesText("ok"));
        using var client = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5", new HttpClient(handler)) { MaxAttempts = 1 };
        await client.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "gpt-5", "max"));
        checks.Equal("high", handler.Requests[1].Body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(),
            "模型不支持 xhigh 时降到 high 重发");

        var noReasoning = new Scripted()
            .Then(400, """{"error":{"message":"Encrypted content is not supported with this model.","param":"include"}}""")
            .Then(400, """{"error":{"message":"Unsupported parameter: 'reasoning.effort' is not supported with this model."}}""")
            .ThenSse(ResponsesText("ok"));
        using var plain = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-4.1", new HttpClient(noReasoning)) { MaxAttempts = 1 };
        await plain.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "gpt-4.1", "high"));
        var final = noReasoning.Requests[2].Body.RootElement;
        checks.Check(!final.TryGetProperty("include", out _) && !final.TryGetProperty("reasoning", out _) && final.GetProperty("store").GetBoolean() == false,
            "非推理模型拒绝 include / reasoning 时去掉后重发，仍保持 store=false");

        var failed = new Scripted().ThenSse(
            """{"type":"response.created","response":{"model":"gpt-5.5"}}""",
            """{"type":"response.failed","response":{"status":"failed","error":{"code":"invalid_prompt","message":"bad prompt"}}}""");
        using var failing = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5.5", new HttpClient(failed)) { MaxAttempts = 1 };
        ModelClientException? error = null;
        try { await failing.GenerateStreamingAsync(Request([new(PureAgentRole.User, "hi")], "gpt-5.5")); }
        catch (ModelClientException caught) { error = caught; }
        checks.Check(error?.Message.Contains("bad prompt") == true, "response.failed 以结构化错误抛出并保留服务端原因");

        var nonStreaming = new Scripted().Then(200, """
            {"id":"resp_1","model":"gpt-5.5","status":"completed",
             "output":[{"type":"reasoning","id":"rs_2","summary":[{"type":"summary_text","text":"想"}],"encrypted_content":"E2"},
                       {"type":"message","role":"assistant","content":[{"type":"output_text","text":"你好"}]}],
             "usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}}
            """);
        using var once = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5.5", new HttpClient(nonStreaming));
        var single = await once.GenerateAsync(Request([new(PureAgentRole.User, "hi")], "gpt-5.5"));
        checks.Check(single.Text == "你好" && single.ReasoningContent == "想" && single.FinishReason == "stop" &&
                     single.ProviderState!.Contains("E2"), "一次性 Responses 响应解析正文、推理摘要与加密推理");
    }

    // ───────────────────────── 原生联网搜索（三协议） ─────────────────────────

    private static async Task NativeWebSearchProtocols(Checks checks)
    {
        // 1. Anthropic Messages：注入 web_search_20250305、SSE/非流式解析 server_tool_use/result/citations、ProviderState 回放与降级。
        string[] anthropicSearchStream =
        [
            AnthropicFinal,
            """{"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\".NET 11 release\"}"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[{"type":"web_search_result","url":"https://dotnet.microsoft.com/policy","title":"Policy","snippet":"Official support table","encrypted_content":"ENC-WS-1","page_age":null},{"type":"web_search_result","url":"https://dotnet.microsoft.com/alt","title":"Alt","encrypted_content":"ENC-WS-2","page_age":null}]}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"citations_delta","citation":{"type":"web_search_result_location","url":"https://dotnet.microsoft.com/alt","title":"Alt","cited_text":"Released Nov 10, 2026","encrypted_index":"IDX-1"}}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"Nov 10, 2026"}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":12}}""",
            """{"type":"message_stop"}""",
        ];
        var anthHandler = new Scripted()
            .ThenSse(anthropicSearchStream)
            .ThenSse(AnthropicText("follow-up"))
            .Then(400, """{"error":{"type":"invalid_request_error","message":"encrypted_content in web_search_tool_result cannot be decrypted"}}""")
            .ThenSse(AnthropicText("stripped-ok"));
        using var anthClient = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-opus-5-5", new HttpClient(anthHandler)) { MaxAttempts = 1 };
        var anthEvents = new List<PureWebSearchEvent>();
        var anthResp = await anthClient.GenerateStreamingAsync(
            new PureModelRequest([new(PureAgentRole.User, "release?")], Array.Empty<string>(), "claude-opus-5-5", NativeWebSearch: true),
            new ModelStreamCallbacks { OnWebSearch = anthEvents.Add });
        var anthTools = anthHandler.Requests[0].Body.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        checks.Check(anthTools.Length == 1 && anthTools[0].GetProperty("type").GetString() == "web_search_20250305" &&
                     anthTools[0].GetProperty("name").GetString() == "web_search",
            "Anthropic NativeWebSearch=true 在无客户端工具时也能注入 web_search_20250305");
        checks.Check(anthEvents.Any(e => !e.Completed && e.Query == ".NET 11 release") &&
                     anthEvents.Any(e => e.Completed && e.Sources?.First().Url == "https://dotnet.microsoft.com/policy" &&
                                         e.Sources.First().Snippet == "Official support table"),
            "Anthropic SSE 实时派发服务端搜索开始与结果事件（含 DeepSeek/Anthropic snippet）");
        checks.Check(anthResp.ToolCalls.Count == 0 &&
                     anthResp.WebSearches?.Single().Sources?[0].Snippet == "Official support table" &&
                     anthResp.WebSearches?.Single().Sources?[1].Snippet == "Released Nov 10, 2026",
            "Anthropic 服务端搜索不进入 ToolCalls，同时保留结果 snippet 与 citations_delta 摘录");
        checks.Check(anthResp.ProviderState is { } anthState &&
                     anthState.Contains("ENC-WS-1") && anthState.Contains(".NET 11 release") && anthState.Contains("IDX-1"),
            "Anthropic ProviderState 保留 server_tool_use 输入、encrypted_content 与 citations");

        // 下一轮逐字节回放服务端搜索块；网关拒绝时自动剥离重发。
        var anthHistory = new PureAgentMessage[]
        {
            new(PureAgentRole.User, "release?"),
            new(PureAgentRole.Assistant, anthResp.Text ?? "") { ProviderState = anthResp.ProviderState },
            new(PureAgentRole.User, "details?"),
        };
        await anthClient.GenerateStreamingAsync(new PureModelRequest(anthHistory, Array.Empty<string>(), "claude-opus-5-5", NativeWebSearch: true));
        var replayedBlocks = anthHandler.Requests[1].Body.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(replayedBlocks.Any(b => b.GetProperty("type").GetString() == "web_search_tool_result" &&
                                             b.GetProperty("content")[0].GetProperty("encrypted_content").GetString() == "ENC-WS-1"),
            "Anthropic 续轮逐字节回放 web_search_tool_result（含 encrypted_content）");

        await anthClient.GenerateStreamingAsync(new PureModelRequest(anthHistory, Array.Empty<string>(), "claude-opus-5-5", NativeWebSearch: true));
        var strippedBlocks = anthHandler.Requests[3].Body.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
        checks.Check(strippedBlocks.All(b => b.GetProperty("type").GetString() is not ("server_tool_use" or "web_search_tool_result")) &&
                     !strippedBlocks[0].TryGetProperty("citations", out _),
            "Anthropic 网关拒绝回放搜索块时自动剥离并重发成功");

        // 客户端显式声明同名 web_search 工具时跳过注入；网关拒绝 web_search_20250305 时自动降级。
        var anthCollide = new Scripted()
            .ThenSse(AnthropicText("custom"))
            .Then(400, """{"error":{"type":"invalid_request_error","message":"Unsupported tool type: web_search_20250305"}}""")
            .ThenSse(AnthropicText("degraded"));
        using var anthDeg = new AnthropicMessagesModelClient("https://gw.example", "k", "m", new HttpClient(anthCollide)) { MaxAttempts = 1 };
        await anthDeg.GenerateStreamingAsync(new PureModelRequest([new(PureAgentRole.User, "q")], ["web_search"], "m", NativeWebSearch: true));
        checks.Equal(1, anthCollide.Requests[0].Body.RootElement.GetProperty("tools").GetArrayLength(),
            "Anthropic 客户端已声明同名 web_search 时不重复注入服务端工具");
        await anthDeg.GenerateStreamingAsync(new PureModelRequest([new(PureAgentRole.User, "q")], Array.Empty<string>(), "m", NativeWebSearch: true));
        checks.Check(!anthCollide.Requests[2].Body.RootElement.TryGetProperty("tools", out _),
            "Anthropic 网关拒绝 web_search_20250305 时自动降级去掉后重发成功");

        // 2. OpenAI Responses：注入 web_search + include sources、SSE 解析与去重、url_citation 补标题、逐项降级。
        string[] responsesSearchStream =
        [
            """{"type":"response.created","response":{"model":"gpt-6.2-astra"}}""",
            """{"type":"response.output_text.delta","output_index":0,"delta":"Checking."}""",
            """{"type":"response.output_item.added","output_index":1,"item":{"type":"web_search_call","id":"ws_1","status":"in_progress","action":{"type":"search","query":".NET 11"}}}""",
            """{"type":"response.output_item.done","output_index":1,"item":{"type":"web_search_call","id":"ws_1","status":"completed","action":{"type":"search","query":".NET 11","sources":[{"type":"url","url":"https://dotnet.microsoft.com/policy"}]}}}""",
            """{"type":"response.output_text.delta","output_index":2,"delta":"Nov 10, 2026"}""",
            """{"type":"response.output_item.done","output_index":2,"item":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Nov 10, 2026","annotations":[{"type":"url_citation","url":"https://dotnet.microsoft.com/policy","title":"Microsoft .NET Policy"}]}]}}""",
            """{"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}}""",
        ];
        var respHandler = new Scripted()
            .ThenSse(responsesSearchStream)
            .Then(400, """{"error":{"message":"Unsupported include value: web_search_call.action.sources","param":"include"}}""")
            .Then(400, """{"error":{"message":"Tool type 'web_search' is not supported for this model"}}""")
            .ThenSse(ResponsesText("fallback-ok"));
        using var respClient = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-6.2-astra", new HttpClient(respHandler)) { MaxAttempts = 1 };
        var respEvents = new List<PureWebSearchEvent>();
        var respOut = await respClient.GenerateStreamingAsync(
            new PureModelRequest([new(PureAgentRole.User, "release?")], Array.Empty<string>(), "gpt-6.2-astra", NativeWebSearch: true),
            new ModelStreamCallbacks { OnWebSearch = respEvents.Add });
        var respReq0 = respHandler.Requests[0].Body.RootElement;
        checks.Check(respReq0.GetProperty("tools")[0].GetProperty("type").GetString() == "web_search" &&
                     respReq0.GetProperty("include").EnumerateArray().Any(e => e.GetString() == "web_search_call.action.sources"),
            "Responses NativeWebSearch=true 注入 web_search 工具与 sources include");
        checks.Check(respOut.ToolCalls.Count == 0 &&
                     respOut.Text == "Checking.\n\nNov 10, 2026" &&
                     respOut.WebSearches?.Single().Sources?.Single().Title == "Microsoft .NET Policy" &&
                     respEvents.Count(e => !e.Completed) == 1,
            "Responses SSE 聚合 web_search_call、分段隔离 commentary/final_answer 并用 url_citation 补全标题");

        await respClient.GenerateStreamingAsync(
            new PureModelRequest([new(PureAgentRole.User, "hi")], Array.Empty<string>(), "gpt-4.1-mini", NativeWebSearch: true));
        var respReqFinal = respHandler.Requests[3].Body.RootElement;
        checks.Check(!respReqFinal.TryGetProperty("tools", out _) &&
                     respReqFinal.GetProperty("include").EnumerateArray().All(e => e.GetString() != "web_search_call.action.sources"),
            "Responses 网关拒绝 sources include 或 web_search 工具时自动逐项降级并保留其余字段");

        // 3. OpenAI Chat Completions：注入 web_search、400 自动降级（流式与非流式）、annotations 解析。
        var chatHandler = new Scripted()
            .Then(400, """{"error":{"message":"Invalid value: 'web_search'. Supported values are: 'function'.","param":"tools[0].type"}}""")
            .Then(200, """{"choices":[{"message":{"role":"assistant","content":"ok","annotations":[{"type":"url_citation","url_citation":{"url":"https://example.com/a","title":"Example A"}}]},"finish_reason":"stop"}]}""");
        using var chatClient = new OpenAiCompatibleModelClient("https://gw.example/v1", "k", "deepseek", new HttpClient(chatHandler)) { MaxAttempts = 1 };
        var chatResp = await chatClient.GenerateAsync(
            new PureModelRequest([new(PureAgentRole.User, "hi")], Array.Empty<string>(), "deepseek", NativeWebSearch: true));
        checks.Check(chatHandler.Requests[0].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString() == "web_search" &&
                     !chatHandler.Requests[1].Body.RootElement.TryGetProperty("tools", out _) &&
                     chatResp.WebSearches?.Single().Sources?.Single().Title == "Example A",
            "Chat Completions 拒绝 web_search 时自动降级重发，并能解析 url_citation annotations");

        // 4. 官方 DeepSeek Chat Completions：优先 deepseek_web_search、流式/非流式 server_tool_calls 解析、被拒时退回 web_search 再关闭；
        //    第三方 DeepSeek（如 opencode-zen/deepseek-*）继续发标准 web_search 以支持 Magpie 网关代搜。
        string[] dsChatStream =
        [
            """{"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"role":"assistant","content":null}}]}""",
            """{"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":".NET 11 released Nov 10, 2026."}}]}""",
            """{"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":"","server_tool_calls":[{"index":0,"calls":[{"index":0,"id":"srvtoolu_ds_00","type":"deepseek_web_search","action":{"type":"search","queries":[".NET 11 release date"]},"status":"completed","sources":[{"type":"url","url":"https://dotnet.microsoft.com/11","title":".NET 11 Release","snippet":"Released November 10, 2026."}]}]}]},"finish_reason":"stop"}]}""",
        ];
        var dsChatHandler = new Scripted()
            .ThenSse(dsChatStream)
            .Then(400, """{"error":{"message":"DeepSeek: deepseek_web_search is unavailable for model deepseek-v4-pro."}}""")
            .Then(200, """{"choices":[{"message":{"role":"assistant","content":"ok","server_tool_calls":[{"index":0,"calls":[{"id":"srvtoolu_ds_01","type":"deepseek_web_search","action":{"type":"search","queries":["q2"]},"status":"completed","sources":[{"url":"https://example.com/ds","title":"DS","snippet":"ds-snippet"}]}]}]},"finish_reason":"stop"}]}""");
        using var dsChatClient = new OpenAiCompatibleModelClient("http://127.0.0.1:3425/v1", "k", "deepseek/deepseek-flash", new HttpClient(dsChatHandler)) { MaxAttempts = 1 };
        var dsChatEvents = new List<PureWebSearchEvent>();
        var dsChatOut = await dsChatClient.GenerateStreamingAsync(
            new PureModelRequest([new(PureAgentRole.User, "release?")], Array.Empty<string>(), "deepseek/deepseek-flash", ReasoningEffort: "low", NativeWebSearch: true),
            new ModelStreamCallbacks { OnWebSearch = dsChatEvents.Add });
        checks.Check(dsChatHandler.Requests[0].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString() == "deepseek_web_search" &&
                     dsChatOut.WebSearches?.Single().Query == ".NET 11 release date" &&
                     dsChatOut.WebSearches?.Single().Sources?.Single().Snippet == "Released November 10, 2026." &&
                     dsChatEvents.Count == 1,
            "官方 DeepSeek Chat Completions 发送 deepseek_web_search 并解析流式 server_tool_calls 卡片");

        var dsV4Out = await dsChatClient.GenerateAsync(
            new PureModelRequest([new(PureAgentRole.User, "q")], Array.Empty<string>(), "deepseek/deepseek-v4-pro", NativeWebSearch: true));
        checks.Check(dsChatHandler.Requests[1].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString() == "deepseek_web_search" &&
                     dsChatHandler.Requests[2].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString() == "web_search" &&
                     dsV4Out.WebSearches?.Single().Sources?.Single().Snippet == "ds-snippet",
            "官方 DeepSeek 拒绝 deepseek_web_search 时先退回标准 web_search（保留 Magpie 代搜机会）并解析非流式 server_tool_calls");

        var thirdPartyHandler = new Scripted()
            .Then(200, """{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""");
        using var thirdPartyClient = new OpenAiCompatibleModelClient("http://127.0.0.1:3425/v1", "k", "opencode-zen/deepseek-v4.1-flash-free", new HttpClient(thirdPartyHandler)) { MaxAttempts = 1 };
        await thirdPartyClient.GenerateAsync(
            new PureModelRequest([new(PureAgentRole.User, "q")], Array.Empty<string>(), "opencode-zen/deepseek-v4.1-flash-free", NativeWebSearch: true));
        checks.Equal("web_search", thirdPartyHandler.Requests[0].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString(),
            "第三方托管 DeepSeek（opencode-zen/deepseek-*）仍发标准 web_search，不干扰 Magpie 代搜");

        // 5. 官方 DeepSeek Responses + Anthropic deepseek_web_search 兼容：
        var dsRespHandler = new Scripted()
            .Then(200, """{"status":"completed","output":[{"type":"web_search_call","id":"srvtoolu_ds_r1","status":"completed","action":{"queries":[".NET 11"],"sources":[{"type":"url","url":"https://dotnet.microsoft.com","title":".NET","snippet":"Nov 10 2026"}]}},{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Nov 10 2026"}]}]}""");
        using var dsRespClient = new OpenAiResponsesModelClient("https://api.deepseek.com/v1", "k", "deepseek-flash", new HttpClient(dsRespHandler)) { MaxAttempts = 1 };
        var dsRespOut = await dsRespClient.GenerateAsync(
            new PureModelRequest([new(PureAgentRole.User, "q")], Array.Empty<string>(), "deepseek-flash", NativeWebSearch: true));
        checks.Check(dsRespHandler.Requests[0].Body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString() == "deepseek_web_search" &&
                     dsRespOut.WebSearches?.Single().Sources?.Single().Snippet == "Nov 10 2026",
            "官方 DeepSeek Responses 发送 deepseek_web_search 并提取 sources[].snippet");

        var dsAnthHandler = new Scripted()
            .Then(200, """{"type":"message","role":"assistant","content":[{"type":"server_tool_use","id":"srvtoolu_ds_a1","name":"deepseek_web_search","input":{"queries":["q-arr-1","q-arr-2"]}},{"type":"web_search_tool_result","tool_use_id":"srvtoolu_ds_a1","content":[{"type":"web_search_result","url":"https://example.com","title":"T","snippet":"S"}]},{"type":"text","text":"ok"}],"stop_reason":"end_turn"}""");
        using var dsAnthClient = new AnthropicMessagesModelClient("https://api.deepseek.com/anthropic", "k", "deepseek-flash", new HttpClient(dsAnthHandler)) { MaxAttempts = 1 };
        var dsAnthOut = await dsAnthClient.GenerateAsync(
            new PureModelRequest([new(PureAgentRole.User, "q")], Array.Empty<string>(), "deepseek-flash", NativeWebSearch: true));
        checks.Check(dsAnthOut.WebSearches?.Single().Query == "q-arr-1" &&
                     dsAnthOut.WebSearches?.Single().Sources?.Single().Snippet == "S",
            "Anthropic 协议解析 deepseek_web_search 块与 input.queries 数组及 snippet");
    }

    // ───────────────────────── Google Gemini ─────────────────────────

    private static async Task GoogleGeminiProtocol(Checks checks)
    {
        string[] geminiSearchStream =
        [
            """{"modelVersion":"gemini-2.5-pro","candidates":[{"content":{"role":"model","parts":[{"thought":true,"text":"Checking release date...","thoughtSignature":"SIG-GEM-1"}]}}]}""",
            """{"modelVersion":"gemini-2.5-pro","candidates":[{"content":{"role":"model","parts":[{"text":".NET 11 was released on November 10, 2026."}]},"finishReason":"STOP","groundingMetadata":{"webSearchQueries":[".NET 11 release date"],"groundingChunks":[{"web":{"uri":"https://dotnet.microsoft.com/11","title":"Microsoft .NET 11"}}],"groundingSupports":[{"segment":{"text":".NET 11 was released on November 10, 2026."},"groundingChunkIndices":[0]}]}}],"usageMetadata":{"promptTokenCount":120,"candidatesTokenCount":25,"thoughtsTokenCount":15,"totalTokenCount":160,"cachedContentTokenCount":80}}""",
        ];

        var handler = new Scripted()
            .ThenSse(geminiSearchStream)
            .Then(200, """{"modelVersion":"gemini-2.5-pro","candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"read_file","args":{"path":"a.txt"}}}]},"finishReason":"STOP"}]}""")
            .Then(400, """{"error":{"code":400,"message":"Tool google_search is unsupported with this model","status":"INVALID_ARGUMENT"}}""")
            .Then(400, """{"error":{"code":400,"message":"Invalid field thinkingConfig","status":"INVALID_ARGUMENT"}}""")
            .Then(200, """{"candidates":[{"content":{"role":"model","parts":[{"text":"recovered"}]},"finishReason":"STOP"}]}""");

        using var client = new GoogleGeminiModelClient("https://generativelanguage.googleapis.com/v1beta", "gk-secret", "gemini-2.5-pro", new HttpClient(handler)) { MaxAttempts = 1 };

        var thinking = new StringBuilder();
        var text = new StringBuilder();
        var searches = new List<PureWebSearchEvent>();
        var first = await client.GenerateStreamingAsync(
            new PureModelRequest(Conversation, ["read_file"], "gemini-2.5-pro", ReasoningEffort: "medium", NativeWebSearch: true),
            new ModelStreamCallbacks
            {
                OnThinkingDelta = d => thinking.Append(d),
                OnTextDelta = d => text.Append(d),
                OnWebSearch = searches.Add,
            });

        var req0 = handler.Requests[0];
        var body0 = req0.Body.RootElement;
        checks.Check(req0.Url == "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent?alt=sse" &&
                     req0.Headers.GetValueOrDefault("x-goog-api-key") == "gk-secret" &&
                     !req0.Headers.ContainsKey("authorization"),
            "Gemini 官方端点走 :streamGenerateContent?alt=sse 与 x-goog-api-key（不附带 Bearer）");
        var tools0 = body0.GetProperty("tools").EnumerateArray().ToArray();
        var contents0 = body0.GetProperty("contents").EnumerateArray().ToArray();
        checks.Check(body0.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString() == "你是 FUMO。" &&
                     tools0.Length == 2 &&
                     tools0[0].GetProperty("functionDeclarations")[0].GetProperty("name").GetString() == "read_file" &&
                     tools0[1].TryGetProperty("google_search", out _) &&
                     body0.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("includeThoughts").GetBoolean() &&
                     contents0[2].GetProperty("parts").GetArrayLength() == 2 &&
                     contents0[2].GetProperty("parts")[0].GetProperty("functionResponse").GetProperty("name").GetString() == "read_file",
            "Gemini 请求体正确拼装 systemInstruction、functionDeclarations + google_search、thinkingConfig 与合并后的 functionResponse");
        checks.Check(thinking.ToString() == "Checking release date..." &&
                     text.ToString() == ".NET 11 was released on November 10, 2026." &&
                     first.ProviderState?.Contains("SIG-GEM-1") == true &&
                     first.Usage?.InputTokens == 120 && first.Usage?.OutputTokens == 40 && first.Usage?.CacheReadTokens == 80 &&
                     searches.Count == 1 &&
                     first.WebSearches?.Single().Query == ".NET 11 release date" &&
                     first.WebSearches?.Single().Sources?.Single().Title == "Microsoft .NET 11" &&
                     first.WebSearches?.Single().Sources?.Single().Snippet == ".NET 11 was released on November 10, 2026.",
            "Gemini SSE 解析思考与 thoughtSignature、groundingMetadata（query/chunk/snippet）与用量（含 thoughtsTokenCount）");

        // Turn 2 回放 ProviderState（含 thoughtSignature）并解析非流式 functionCall。
        var second = await client.GenerateAsync(new PureModelRequest(
        [
            new(PureAgentRole.User, "release?"),
            new PureAgentMessage(PureAgentRole.Assistant, first.Text ?? "") { ProviderState = first.ProviderState },
            new(PureAgentRole.User, "read a.txt"),
        ], ["read_file"], "gemini-2.5-pro", ReasoningEffort: "off"));
        var req1 = handler.Requests[1];
        var replayedParts = req1.Body.RootElement.GetProperty("contents")[1].GetProperty("parts");
        checks.Check(req1.Url.EndsWith(":generateContent", StringComparison.Ordinal) &&
                     replayedParts[0].GetProperty("thoughtSignature").GetString() == "SIG-GEM-1" &&
                     second.ToolCalls.Count == 1 && second.ToolCalls[0].Name == "read_file" &&
                     second.FinishReason == "tool_calls",
            "Gemini 多轮续轮原样回放 thoughtSignature，非流式正确解析 functionCall 与 finish_reason=tool_calls");

        // 网关拒绝 google_search 与 thinkingConfig 时自动剥离重发。
        var recovered = await client.GenerateAsync(new PureModelRequest(
            [new(PureAgentRole.User, "hi")], Array.Empty<string>(), "gemini-2.5-pro", ReasoningEffort: "high", NativeWebSearch: true));
        var finalBody = handler.Requests[4].Body.RootElement;
        checks.Check(recovered.Text == "recovered" &&
                     !finalBody.TryGetProperty("tools", out _) &&
                     !finalBody.TryGetProperty("generationConfig", out _),
            "Gemini 网关拒绝 google_search 或 thinkingConfig 时自动逐项降级并重发成功");
    }

    // ───────────────────────── 完整回合 ─────────────────────────

    private static async Task EngineRoundTrip(Checks checks)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "fufucode-protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workspace, "x.txt"), "FILE-CONTENT-7");
            var handler = new Scripted().ThenSse(AnthropicToolStream).ThenSse(AnthropicText("内容是 FILE-CONTENT-7"));
            var client = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-opus-5-5", new HttpClient(handler));
            var engine = new PureCSharpAgentEngine(new ProductionToolDispatcher(workspace), client);
            var result = await engine.RunTurnAsync(new PureModelRequest(
                [new PureAgentMessage(PureAgentRole.User, "读 x.txt")], ["read_file"], "claude-opus-5-5", ReasoningEffort: "high"));
            checks.Check(result.Response.Text?.Contains("FILE-CONTENT-7") == true, "FUMO 引擎经 Anthropic 协议完成一次真实工具回合");
            var messages = handler.Requests[1].Body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var assistant = messages[1].GetProperty("content").EnumerateArray().ToArray();
            var toolResult = messages[2].GetProperty("content")[0];
            checks.Check(assistant[0].GetProperty("signature").GetString() == "SIG-abc" &&
                         toolResult.GetProperty("type").GetString() == "tool_result" &&
                         toolResult.GetProperty("content").GetString()!.Contains("FILE-CONTENT-7"),
                "引擎历史保留 ProviderState：工具续轮回放签名思考块并附带真实工具结果");
            var saved = engine.GetState().History!.Single(m => m.Role == PureAgentRole.Assistant && m.ToolCalls is { Count: > 0 });
            var json = JsonSerializer.Serialize(saved);
            checks.Check(json.Contains("ProviderState") && JsonSerializer.Deserialize<PureAgentMessage>(json)!.ProviderState == saved.ProviderState,
                "ProviderState 随会话序列化往返");
        }
        finally { try { Directory.Delete(workspace, true); } catch (IOException) { } }
    }
}
