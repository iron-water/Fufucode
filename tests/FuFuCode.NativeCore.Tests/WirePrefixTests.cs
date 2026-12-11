using System.Net;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>在 HTTP 传输边界截取完整请求，不用重新序列化的对象替代线上字节。</summary>
internal static class WirePrefixTests
{
    public static async Task RunAsync(Checks checks)
    {
        const string url = "http://fixture.invalid/v1";
        foreach (var api in ModelApi.All)
        {
            foreach (var nativeWebSearch in new[] { false, true })
            {
                var capture = new Capture(api.Id);
                using var http = new HttpClient(capture);
                IPureModelClient driver = api.Id switch
                {
                    ModelApi.OpenAiCompletions => new OpenAiCompatibleModelClient(url, "fixture", "offline", http),
                    ModelApi.OpenAiResponses => new OpenAiResponsesModelClient(url, "fixture", "offline", http),
                    ModelApi.AnthropicMessages => new AnthropicMessagesModelClient(url, "fixture", "offline", http),
                    ModelApi.GoogleGenerativeAi => new GoogleGeminiModelClient(url, "fixture", "offline", http),
                    _ => throw new InvalidOperationException(api.Id)
                };
                using var client = (IDisposable)driver;
                var log = new KernelEventLog();
                var tools = ProductionToolDispatcher.GetBuiltinToolDefinitions();
                log.Append(new("message", Message: new(PureAgentRole.System, "稳定规范")));
                log.Append(new("message", Message: new(PureAgentRole.User, "first")));
                async Task Send()
                {
                    var request = new PureModelRequest(new ContextRenderer().Render(log.Read()), tools.Select(d => d.Name).ToArray(),
                        "offline", tools, NativeWebSearch: nativeWebSearch);
                    await driver.GenerateAsync(request);
                }
                await Send();
                log.Append(new("message", Message: new(PureAgentRole.Assistant, "done")));
                log.Append(new("message", Message: new(PureAgentRole.User, "【计划已更新】批准测试\n\n上下文备注")));
                await Send();
                var first = capture.Bodies[0]; var second = capture.Bodies[1];
                using var json = JsonDocument.Parse(first);
                var keys = json.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
                checks.Check(keys.Contains("tools") && keys[^1] is "messages" or "input" or "contents" &&
                    first.AsSpan().EndsWith("]}"u8) && second.Length > first.Length &&
                    first.AsSpan(0, first.Length - 2).SequenceEqual(second.AsSpan(0, first.Length - 2)),
                    $"{api.Id}（nativeWebSearch={nativeWebSearch}）：工具、属性与全部旧消息在 HTTP 上逐字节稳定");
            }
        }
    }
    private sealed class Capture(string api) : HttpMessageHandler
    {
        public List<byte[]> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsByteArrayAsync(ct));
            var response = api switch
            {
                ModelApi.OpenAiCompletions => """{"choices":[{"message":{"role":"assistant","content":"done"},"finish_reason":"stop"}]}""",
                ModelApi.OpenAiResponses => """{"status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}]}""",
                ModelApi.GoogleGenerativeAi => """{"candidates":[{"content":{"role":"model","parts":[{"text":"done"}]},"finishReason":"STOP"}]}""",
                _ => """{"type":"message","role":"assistant","content":[{"type":"text","text":"done"}],"stop_reason":"end_turn"}"""
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
