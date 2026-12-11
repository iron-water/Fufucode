using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Backend.Tests;

/// <summary>
/// 真实端点探针（花真实额度，默认不跑）：
///   dotnet run --project tests/FuFuCode.App.Backend.Tests -- --live-protocol &lt;api&gt; &lt;baseUrl&gt; &lt;model&gt; [apiKey]
/// 让 FUMO 引擎经指定协议读一个文件并原样回答，检查流式增量、工具回合与 ProviderState 回传。
/// </summary>
internal static class LiveProtocolProbe
{
    public static async Task<int> RunAsync(string api, string baseUrl, string model, string? apiKey)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "fufucode-live-protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            const string marker = "LIVE-PROTOCOL-5521";
            await File.WriteAllTextAsync(Path.Combine(workspace, "marker.txt"), marker);
            var client = ModelApi.CreateClient(api, baseUrl, apiKey, model);
            var engine = new PureCSharpAgentEngine(new ProductionToolDispatcher(workspace), client, maxIterations: 4);
            var text = new StringBuilder();
            var thinking = new StringBuilder();
            var callbacks = new NativeAgentCallbacks
            {
                Stream = new ModelStreamCallbacks
                {
                    OnTextDelta = delta => text.Append(delta),
                    OnThinkingDelta = delta => thinking.Append(delta),
                },
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await engine.RunObservedTurnAsync(new PureModelRequest(
                [new PureAgentMessage(PureAgentRole.User,
                    "Call read_file with path \"marker.txt\", then reply with exactly the file content and nothing else.")],
                ["read_file"], model, ReasoningEffort: Environment.GetEnvironmentVariable("FUFUCODE_LIVE_EFFORT") ?? "low"), callbacks, timeout.Token);
            var history = engine.GetState().History ?? [];
            var toolTurn = history.FirstOrDefault(m => m.Role == PureAgentRole.Assistant && m.ToolCalls is { Count: > 0 });
            Console.WriteLine($"[{api}] {model} status={result.Status} {watch.ElapsedMilliseconds}ms usage=in:{result.Usage?.InputTokens} out:{result.Usage?.OutputTokens} cached:{result.Usage?.CacheReadTokens}");
            Console.WriteLine($"[{api}] reply={result.Response.Text?.Trim()}");
            Console.WriteLine($"[{api}] streamedText={text.Length} chars, thinking={thinking.Length} chars, toolCall={toolTurn?.ToolCalls?[0].Name}, providerState={(toolTurn?.ProviderState is null ? "none" : toolTurn.ProviderState.Length + " chars")}");
            var ok = result.Response.Text?.Contains(marker) == true && toolTurn is not null && text.Length > 0;
            Console.WriteLine((ok ? "PASS" : "FAIL") + $" [{api}] 真实端点完成工具回合并返回文件内容");
            return ok ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.WriteLine($"FAIL [{api}] {error.GetType().Name}: {error.Message}");
            return 1;
        }
        finally { try { Directory.Delete(workspace, true); } catch (IOException) { } }
    }

    public static async Task<int> RunWebSearchAsync(string api, string baseUrl, string model, string? apiKey)
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            IPureModelClient client = api switch
            {
                ModelApi.OpenAiCompletions => new OpenAiCompatibleModelClient(baseUrl, apiKey, model, http),
                ModelApi.OpenAiResponses => new OpenAiResponsesModelClient(baseUrl, apiKey, model, http),
                ModelApi.AnthropicMessages => new AnthropicMessagesModelClient(baseUrl, apiKey, model, http),
                ModelApi.GoogleGenerativeAi => new GoogleGeminiModelClient(baseUrl, apiKey, model, http),
                _ => throw new ArgumentException($"Unsupported api: {api}")
            };
            using var disposable = client as IDisposable;
            var engine = new PureCSharpAgentEngine(modelClient: client, maxIterations: 2);
            var text = new StringBuilder();
            var searches = new System.Collections.Generic.List<PureWebSearchEvent>();
            var callbacks = new NativeAgentCallbacks
            {
                Stream = new ModelStreamCallbacks
                {
                    OnTextDelta = d => text.Append(d),
                    OnWebSearch = s => searches.Add(s),
                },
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await engine.RunObservedTurnAsync(new PureModelRequest(
                [new PureAgentMessage(PureAgentRole.User,
                    "What is the official release date of .NET 11? Reply in 1 short sentence with source URL.")],
                Array.Empty<string>(), model, ReasoningEffort: "low", NativeWebSearch: true), callbacks, timeout.Token);
            var completed = result.Response.WebSearches ?? Array.Empty<PureWebSearchEvent>();
            var sourcesCount = completed.Sum(s => s.Sources?.Count ?? 0);
            Console.WriteLine($"[{api}] {model} status={result.Status} {watch.ElapsedMilliseconds}ms usage=in:{result.Usage?.InputTokens} out:{result.Usage?.OutputTokens} events={searches.Count} searches={completed.Count} sources={sourcesCount} providerState={(result.Response.ProviderState is null ? "none" : result.Response.ProviderState.Length + "B")}");
            Console.WriteLine($"[{api}] reply={result.Response.Text?.Trim()}");
            foreach (var s in completed)
            {
                var firstSnippetLen = s.Sources?.FirstOrDefault()?.Snippet?.Length ?? 0;
                Console.WriteLine($"[{api}] search id={s.Id} query={s.Query} sources={s.Sources?.Count ?? 0} firstSnippetChars={firstSnippetLen} err={s.Error}");
            }
            var turn2Ok = true;
            if (result.Status == PureAgentTurnStatus.Completed && result.Response.ProviderState is not null)
            {
                var followUp = await engine.RunObservedTurnAsync(new PureModelRequest(
                    [new PureAgentMessage(PureAgentRole.User, "Based on your previous answer, reply with just the release year (4 digits).")],
                    Array.Empty<string>(), model, ReasoningEffort: "low", NativeWebSearch: true), callbacks, timeout.Token);
                turn2Ok = followUp.Status == PureAgentTurnStatus.Completed &&
                          followUp.Response.Text?.Contains("2026", StringComparison.Ordinal) == true;
                Console.WriteLine($"[{api}] turn2 (ProviderState replay) status={followUp.Status} reply={followUp.Response.Text?.Trim()}");
            }
            var ok = result.Status == PureAgentTurnStatus.Completed && text.Length > 0 &&
                     result.Response.Text?.Contains("2026", StringComparison.Ordinal) == true && turn2Ok;
            Console.WriteLine((ok ? "PASS" : "FAIL") + $" [{api}] FUMO 原生联网搜索流式回合完成");
            return ok ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.WriteLine($"FAIL [{api}] {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }
}
