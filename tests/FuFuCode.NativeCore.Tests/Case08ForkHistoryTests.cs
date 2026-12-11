using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>Case 08: cache-sharing full-prefix fork keeps parent System + all complete groups and locks parent model/effort/tools.</summary>
internal static class Case08ForkHistoryTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("08");
        var userHome = Path.Combine(root, "user-home");
        Directory.CreateDirectory(userHome);
        var agents = AgentRegistry.Discover(root, userHome);
        var dispatcher = new NoopDispatcher();
        try
        {
            var parentToolCall = new PureToolCall("sub_parent_live", "subagent",
                "{\"agent\":\"explore\",\"prompt\":\"仍在跑\"}");
            var doneCall = new PureToolCall("done_1", "read_file", "{\"path\":\"a.txt\"}");
            var history = new List<PureAgentMessage>
            {
                new(PureAgentRole.System, "父系统提示-完整前缀"),
                new(PureAgentRole.User, "父用户问题"),
                new(PureAgentRole.Assistant, string.Empty, ToolCalls: [doneCall]),
                new(PureAgentRole.Tool, "a.txt 内容", doneCall.Id),
                new(PureAgentRole.Assistant, "父助手结论"),
                new(PureAgentRole.Assistant, string.Empty, ToolCalls: [parentToolCall]),
            };
            var snapshot = history.ToArray();
            var parentTools = new[]
            {
                new PureToolDefinition("read_file", "read", "{}"),
                new PureToolDefinition("write_file", "write", "{}"),
                new PureToolDefinition("subagent", "sub", "{}"),
            };
            var parentFrame = new GenerationFrame("parent-model", "high", ["read_file", "write_file", "subagent"], parentTools);

            var client = new CapturingClient("子代理完成");
            using var runner = new SubagentRunner(agents, client, dispatcher, "parent-model", root, projectRoot: root, userHome: userHome)
            {
                HistoryProvider = () => history,
                ParentFrameProvider = () => parentFrame,
            };
            // 传入覆盖 model/effort：fork 模式必须忽略并锁定父帧以命中前缀缓存。
            var result = await runner.RunAsync(new SubagentTaskSpec(
                "继续分析", Agent: "explore", Fork: true, Model: "other-fast-model", Effort: "low"), CancellationToken.None);

            checks.Check(result.Success, "fork 子代理运行成功");
            var first = client.Requests.Single();
            var messages = first.Messages;
            var firstToolIndex = -1;
            for (var i = 0; i < messages.Count; i++)
                if (messages[i].Role == PureAgentRole.Tool) { firstToolIndex = i; break; }

            checks.Check(!messages.Any(m => m.ToolCalls?.Any(c => c.Id == parentToolCall.Id) == true),
                "未完成的父 subagent tool_call 不进入子请求");
            checks.Check(!messages.Any(m => m.ToolCallId == parentToolCall.Id),
                "子请求中没有父 subagent 调用的孤儿/伪造 result");
            checks.Check(firstToolIndex < 0 || messages[firstToolIndex].ToolCallId == doneCall.Id,
                "子请求中 tool 组以完整配对开始");
            checks.Check(messages[0].Role == PureAgentRole.System && messages[0].Content == "父系统提示-完整前缀",
                "fork 字节级原样保留父 System 提示词以命中前缀缓存");
            checks.Check(messages.Any(m => m.Content == "a.txt 内容") && messages.Any(m => m.Content == "父助手结论"),
                "全部已完成历史组均完整保留");
            checks.Check(messages[^1].Role == PureAgentRole.User && messages[^1].Content.Contains("继续分析"),
                "子代理任务说明追加在请求尾部");
            checks.Equal(5 + 1, first.Messages.Count, "首次请求消息数 = 父完整前缀(5) + 子任务尾部 User(1)");
            checks.Equal("parent-model", first.ModelId, "fork 锁定父模型，忽略调用时 model 覆写");
            checks.Equal("high", first.ReasoningEffort, "fork 锁定父推理档，忽略调用时 effort 覆写");
            checks.Check(first.ToolNames.SequenceEqual(parentFrame.Names),
                "fork 复用父工具帧以维持缓存前缀一致");
            checks.Check(history.Count == snapshot.Length &&
                         history.Select((m, i) => ReferenceEquals(m, snapshot[i])).All(x => x),
                "父历史列表未被修改");

            // 不完整组仍被过滤，不留下半组。
            var twoCalls = new[]
            {
                new PureToolCall("pair_a", "read_file", "{\"path\":\"a.txt\"}"),
                new PureToolCall("pair_b", "read_file", "{\"path\":\"b.txt\"}"),
            };
            var partialHistory = new List<PureAgentMessage>
            {
                new(PureAgentRole.System, "sys"),
                new(PureAgentRole.User, "旧问题"),
                new(PureAgentRole.Assistant, "旧结论"),
                new(PureAgentRole.Assistant, string.Empty, ToolCalls: twoCalls),
                new(PureAgentRole.Tool, "只有 a 的结果", "pair_a"),
            };
            var partialClient = new CapturingClient("ok");
            using (var partialRunner = new SubagentRunner(agents, partialClient, dispatcher, "m", root, projectRoot: root, userHome: userHome)
                   { HistoryProvider = () => partialHistory })
            {
                await partialRunner.RunAsync(new SubagentTaskSpec("检查", Agent: "explore", Fork: true), CancellationToken.None);
            }
            var partialMessages = partialClient.Requests.Single().Messages;
            checks.Check(!partialMessages.Any(m => m.ToolCallId == "pair_a") &&
                         !partialMessages.Any(m => m.ToolCalls?.Any(c => c.Id == "pair_b") == true) &&
                         partialMessages.Any(m => m.Content == "旧结论"),
                "不完整组整体被跳过，之前的完整前缀仍保持原样");

            // 超过旧版 30 条 / 100K 字符时绝不截尾切片（保留完整前缀以命中 KV Cache）。
            var many = new List<PureAgentMessage> { new(PureAgentRole.System, "stable-sys") };
            for (var i = 0; i < 40; i++) many.Add(new PureAgentMessage(PureAgentRole.User, "m" + i));
            var manyClient = new CapturingClient("ok");
            using (var manyRunner = new SubagentRunner(agents, manyClient, dispatcher, "m", root, projectRoot: root, userHome: userHome)
                   { HistoryProvider = () => many })
            {
                await manyRunner.RunAsync(new SubagentTaskSpec("x", Agent: "explore", Fork: true), CancellationToken.None);
            }
            var manyMsgs = manyClient.Requests.Single().Messages;
            checks.Check(manyMsgs.Count == 42 && manyMsgs[0].Content == "stable-sys" &&
                         manyMsgs[1].Content == "m0" && manyMsgs[40].Content == "m39",
                "fork 保留完整前缀（不按 30 条截尾切片破坏缓存）");
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private sealed class CapturingClient(string text) : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = new();

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(new PureModelRequest(request.Messages.ToArray(), request.ToolNames.ToArray(),
                request.ModelId, request.ToolDefinitions, request.ReasoningEffort));
            return Task.FromResult(PureModelResponse.FromText(text));
        }
    }

    private sealed class NoopDispatcher : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, "noop"));
    }
}
