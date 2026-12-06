using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Fufucode.Core.Diagnostics;

namespace Fufucode.Core.Backend;

/// <summary>对实际即将发送的消息与工具定义做文本估算；不把估算计入模型报告的用量。</summary>
internal static class RequestContextCapture
{
    public static RequestContext Capture(PureModelRequest request, long? capacity)
    {
        long system = 0, chat = 0, results = 0, tools = 0, unknown = 0;
        foreach (var message in request.Messages)
        {
            var tokens = PerfTracer.TokensOf(message.Content) + PerfTracer.TokensOf(message.ReasoningContent);
            if (message.Role == PureAgentRole.System) system += tokens;
            else if (message.Role == PureAgentRole.Tool) results += tokens;
            else if (message.Role is PureAgentRole.User or PureAgentRole.Assistant) chat += tokens;
            else unknown += tokens;
            if (message.ToolCalls is not { } calls) continue;
            foreach (var call in calls)
                chat += PerfTracer.TokensOf(call.Name) + PerfTracer.TokensOf(call.ArgumentsJson);
        }
        var definitions = SseModelClientBase.ResolveTools(request);
        foreach (var definition in definitions)
        {
            tools += PerfTracer.TokensOf(definition.Name);
            tools += PerfTracer.TokensOf(definition.Description) + PerfTracer.TokensOf(definition.ParametersJsonSchema);
        }
        if (PerfTracer.Enabled)
        {
            using var span = PerfTracer.Step("context.snapshot", "model", request.ModelId);
            span.Tag("systemTokens", system);
            span.Tag("chatTokens", chat);
            span.Tag("resultTokens", results);
            span.Tag("toolTokens", tools);
            span.Tag("estimatedPromptTokens", system + chat + results + tools + unknown);
            span.Tag("source", "request-text-estimate");
        }
        var prefix = JsonSerializer.SerializeToUtf8Bytes(new { request.ModelId, request.ReasoningEffort, request.NativeWebSearch,
            System = request.Messages.TakeWhile(m => m.Role == PureAgentRole.System).Select(m => m.Content),
            Tools = definitions });
        return new(Guid.NewGuid().ToString("N"), Convert.ToHexString(SHA256.HashData(prefix))[..16], capacity is > 0 ? capacity : null,
            [new("system", "系统提示词", system), new("tools", "工具定义", tools), new("chat", "会话文本", chat),
             new("results", "工具结果", results), new("unknown", "未分类", unknown)]);
    }
}
