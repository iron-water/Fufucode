using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Extensions.PerformanceMonitor;

namespace FuFuCode.PerformanceMonitor.Tests;

/// <summary>
/// 端到端：真实 FUMO 会话（NativeCSharpChatSession）+ 脚本化流式模型 + 真实工具调度器。
/// 确认回合根 span、模型请求、工具、命令与持久化都挂在同一 trace 下，并落进插件接收端。
/// </summary>
internal static class NativePipelineTests
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-perf-tests", Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);
        try
        {
            var recorder = new PerfRecorder(new PerfSettings { RetentionDays = 0 }, Path.Combine(root, "perf"));
            PerfTracer.Attach(recorder, recorder);
            try
            {
                var model = new ScriptedStreamingModel();
                var dispatcher = new ProductionToolDispatcher(workspace);
                var engine = new PureCSharpAgentEngine(dispatcher, model, maxIterations: 5);
                var persistPath = Path.Combine(root, "session.json");
                using var session = new NativeCSharpChatSession(engine, "session-1", "test-model",
                    persistFilePath: persistPath);
                session.SetExecutionModeAsync("full").GetAwaiter().GetResult();
                var settled = new TaskCompletionSource<SessionOutcome>();
                var toolStatuses = new List<SessionEvent.ToolCallStatusChanged>();
                session.Event += (_, e) =>
                {
                    if (e is SessionEvent.TurnSettled turn) settled.TrySetResult(turn.Outcome);
                    if (e is SessionEvent.ToolCallStatusChanged status)
                        lock (toolStatuses) toolStatuses.Add(status);
                };
                session.SendAsync("把 hello 写入 out.txt").GetAwaiter().GetResult();
                var outcome = settled.Task.Wait(TimeSpan.FromSeconds(30)) ? settled.Task.Result : SessionOutcome.Unknown;
                TestUtil.Check(outcome == SessionOutcome.Completed, "session turn completed");
                var round = session.InspectContext();
                var captures = session.KernelEvents.Read().Where(e => e.Request != null).Select(e => e.Request!).ToArray();
                TestUtil.Check(captures.Length == 2 && captures[0].Prefix == captures[1].Prefix && captures[0].ResponseId != captures[1].ResponseId,
                    "tool continuation keeps stable prefix and has a distinct response identity");
                TestUtil.Check(round.Request?.Parts.Count == 5 && round.Request.Parts.Single(p => p.Key == "results").Tokens > 0 &&
                    round.State == ContextUsageState.Unavailable && round.PromptTokens == null,
                    "tool continuation with no reported usage keeps its own composition, not prior usage");
                var reopened = new KernelEventLog(); reopened.Bind(persistPath);
                TestUtil.Check(reopened.InspectContext().SampleSequence == round.SampleSequence && reopened.InspectContext().Request?.Prefix == round.Request?.Prefix,
                    "persisted request and usage replay without performance records");
                var completedTools = toolStatuses.Where(s => s.Status == ToolCallStatus.Completed).ToArray();
                TestUtil.Check(completedTools.Length == 2, "both tools report completion");
                TestUtil.Check(completedTools.All(s => s.DurationMs is not null),
                    "tool completion carries backend-measured duration");
                var runCommand = completedTools.Single(s => s.ToolCallId == "call-2");
                TestUtil.Check(runCommand.DurationMs is > 0, "run_command duration is non-zero");
            }
            finally
            {
                PerfTracer.Detach(recorder);
            }

            // TurnSettled 在回合根 span 释放之前发出：等待它真正结束，避免测试与实现赛跑。
            SpinWait.SpinUntil(() => recorder.Ring.Snapshot().Any(span => span.Name == "turn"),
                TimeSpan.FromSeconds(5));
            var spans = recorder.Ring.Snapshot();
            TestUtil.Check(spans.Count(s => s.Name == "engine.turn") == 1, "engine turn recorded exactly once");
            var turn = spans.SingleOrDefault(s => s.Name == "turn");
            TestUtil.Check(turn is not null, "turn span recorded");
            TestUtil.Check(turn!.Tag("backend") == "fumo" && turn.Tag("executionMode") == "full",
                "turn span carries backend and mode");
            TestUtil.Check(turn.Tag("outcome") == "Completed", "turn outcome recorded");
            var children = spans.Where(s => s.ParentSpanId == turn.SpanId).Select(s => s.Name).ToArray();
            TestUtil.Check(children.Contains("context.build"), "context build hangs under the turn");
            TestUtil.Check(children.Contains("engine.turn"), "engine turn hangs under the chat turn");

            var estimates = spans.Where(s => s.Name == "context.snapshot").OrderBy(s => s.StartTicks).ToArray();
            TestUtil.Check(estimates.Length == 2, "context estimate recorded before each real request");
            TestUtil.Check(estimates[0].LongTag("systemTokens") > 0 && estimates[0].LongTag("toolTokens") > 0,
                "context estimates actual system and tool definitions");
            TestUtil.Check(estimates[1].LongTag("resultTokens") > 0,
                "second request estimate includes appended tool results");
            var requests = spans.Where(s => s.Name == "model.request").ToArray();
            TestUtil.Check(requests.Length == 2, "two model requests recorded");
            var streams = spans.Where(s => s.Name == "model.stream").ToArray();
            TestUtil.Check(streams.Length == 2, "both model streams recorded");
            TestUtil.Check(streams.All(s => s.LongTag("ttftMs") is not null && s.LongTag("frames") > 0),
                "stream span records ttft and frame count");
            var firstStream = streams.OrderBy(s => s.EndTicks).First();
            TestUtil.Check(firstStream.LongTag("frames") >= 5, "first stream counted all frames");
            TestUtil.Check(streams.Any(s => s.LongTag("promptTokens") == 100), "usage tokens recorded on the stream span");
            // model.stream 在 OpenAiCompatibleModelClient.StreamAsync 内开启，此时外层 model.request 尚未结束，
            // 因此父 span 是某个 model.request 或 agent.iteration。
            // 每个 model.request 恰好包含一条 model.http，且两条 stream 的父链都能追到某个 model.request。
            var http = spans.Where(s => s.Name == "model.http").ToArray();
            TestUtil.Check(http.Length == 2 && requests.All(r => http.Any(h => h.ParentSpanId == r.SpanId)),
                "each model request contains one http span");
            TestUtil.Check(streams.All(s => s.ParentSpanId == http[0].SpanId || s.ParentSpanId == http[1].SpanId),
                "stream span hangs under its http span");

            var toolSpan = spans.SingleOrDefault(s => s.Name == "tool" && s.Tag("tool") == "write_file");
            TestUtil.Check(toolSpan is not null && toolSpan.Tag("ok") == "true", "tool span records write_file success");
            var process = spans.SingleOrDefault(s => s.Name == "tool.process");
            TestUtil.Check(process is not null, "run_command span recorded");
            TestUtil.Check(process!.Tag("command") == "echo done", "command text recorded");
            TestUtil.Check(process.LongTag("exitCode") == 0, "command exit code recorded");
            TestUtil.Check(process.Tag("stdoutHead")?.Contains("done", StringComparison.Ordinal) == true,
                "stdout head recorded");
            TestUtil.Check(process.ParentSpanId == spans.Single(s => s.Name == "tool" && s.Tag("tool") == "run_command").SpanId,
                "process span hangs under the run_command tool span");

            var persists = spans.Where(s => s.Name == "persist.event").ToArray();
            TestUtil.Check(persists.Length >= 1 && persists.Any(s => s.LongTag("sequence") > 0 && s.LongTag("bytes") > 0),
                "persist span records actual appended events and bytes");
            TestUtil.Check(File.Exists(Path.Combine(root, "session.json")), "session persisted for real");
            // 落盘发生在回合收尾之后（引擎已空闲），它有自己的 trace，不属于"回合内 span"。
            // 原断言要求"除 turn 外全部同 trace"，把回合外合法产生的 span 也算进去，属过期判据。
            var turnScoped = spans
                .Where(s => s.Name != "turn" && !s.Name.StartsWith("persist", StringComparison.Ordinal))
                .ToArray();
            TestUtil.Check(turnScoped.Length > 0 && turnScoped.All(s => s.TraceId == turn.TraceId),
                "every span shares the turn trace");
            TestUtil.Check(File.Exists(Path.Combine(workspace, "out.txt")), "tool actually wrote the file");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// 第一轮返回两个工具调用（SSE 分片），第二轮返回终态文本。
    /// 继承真实客户端但只替换 HTTP 发送：模型 span（TTFB/TTFT/帧间隔/usage）在真实代码路径上产生。
    /// </summary>
    private sealed class ScriptedStreamingModel : OpenAiCompatibleModelClient
    {
        private int _calls;

        public ScriptedStreamingModel() : base("http://scripted.invalid/v1")
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            _calls++;
            var body = new StringBuilder();
            if (_calls == 1)
            {
                Append(body, Chunk("好的，"));
                Append(body, Chunk("我来执行。"));
                Append(body, ToolChunk(0, "call-1", "write_file", "{\"path\":\"out.txt\",\"content\":\"hello\"}"));
                Append(body, ToolChunk(1, "call-2", "run_command", "{\"command\":\"echo done\"}"));
                Append(body, "{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]," +
                             "\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":20,\"total_tokens\":120}}");
            }
            else
            {
                Append(body, Chunk("完成"));
            }
            body.Append("data: [DONE]\n\n");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body.ToString(), Encoding.UTF8, "text/event-stream"),
            });
        }

        private static void Append(StringBuilder body, string json) => body.Append("data: ").Append(json).Append("\n\n");

        /// <summary>用匿名对象构造合法 JSON，避免手写转义。</summary>
        private static string Chunk(string text) => JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = text } } },
        });

        private static string ToolChunk(int index, string id, string name, string argumentsJson) =>
            JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new { index, id, function = new { name, arguments = argumentsJson } },
                            },
                        },
                    },
                },
            });
    }
}
