using System.Text.Json;

namespace Fufucode.Core.Backend;

[Flags]
public enum ModelGrant
{
    None = 0, SessionScripts = 1, SessionCSharp = 2, SaveProject = 4, SaveGlobal = 8,
    Parameters = 16, Scheduling = 32, Timeout = 64, Renderer = 128, Model = 256,
    Defaults = SessionScripts | SessionCSharp, All = 511
}

/// <summary>只有组合根能构造授权来源。交给模型的能力仅检查权利，没有写权限表或修改沙箱的入口。</summary>
public sealed class ModelAuthority(Func<ModelGrant> grantedByUser, ModelGrant hostCeiling)
{
    public ModelGrant Effective => grantedByUser() & hostCeiling & ModelGrant.All;
    public void Demand(ModelGrant right)
    {
        if (right == ModelGrant.None || (Effective & right) != right)
            throw new UnauthorizedAccessException("该操作需要用户授权：" + right);
    }
    public static readonly IReadOnlyDictionary<ModelGrant, string> Labels = new Dictionary<ModelGrant, string>
    {
        [ModelGrant.SessionScripts] = "会话脚本工具", [ModelGrant.SessionCSharp] = "会话 C# 工具",
        [ModelGrant.SaveProject] = "保存到项目", [ModelGrant.SaveGlobal] = "保存到全局", [ModelGrant.Parameters] = "修改内核参数",
        [ModelGrant.Scheduling] = "修改调度规则", [ModelGrant.Timeout] = "重设调用超时", [ModelGrant.Renderer] = "替换渲染策略", [ModelGrant.Model] = "调整模型与重试策略"
    }.AsReadOnly();

    public Capability Configure(Func<PureCSharpAgentEngine> engine) => new(CapabilityDescriptor.Meta(new("kernel_configure", "在用户授权内修改调度、超时、压缩门槛或下代渲染策略。",
        """{"type":"object","required":["action","value"],"properties":{"action":{"type":"string","enum":["timeout","skip_writes_after_failure","compaction_threshold","renderer"]},"id":{"type":"string"},"value":{}}}"""), ToolEffect.Session) with { MaxResultChars = 2 * 1024 },
        (call, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(call.ArgumentsJson); var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));
            if (!args.TryGetProperty("action", out var actionElem) || actionElem.ValueKind != JsonValueKind.String)
                return Task.FromResult(new PureToolResult(call.Id, false, "缺少必需字符串参数 'action'。"));
            if (!args.TryGetProperty("value", out var value))
                return Task.FromResult(new PureToolResult(call.Id, false, "缺少必需参数 'value'。"));
            switch (actionElem.GetString())
            {
                case "timeout":
                    Demand(ModelGrant.Timeout);
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds is < 1 or > 3600)
                        return Task.FromResult(new PureToolResult(call.Id, false, "timeout 的 value 必须是 1–3600 的整数秒。"));
                    if (!args.TryGetProperty("id", out var idElem) || idElem.ValueKind != JsonValueKind.String || idElem.GetString() is not { Length: > 0 } callId)
                        return Task.FromResult(new PureToolResult(call.Id, false, "timeout 需要非空字符串参数 'id'。"));
                    if (!engine().Scheduler.ResetTimeout(callId, TimeSpan.FromSeconds(seconds)))
                        return Task.FromResult(new PureToolResult(call.Id, false, "没有对应的在途调用。"));
                    break;
                case "skip_writes_after_failure":
                    Demand(ModelGrant.Scheduling);
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Task.FromResult(new PureToolResult(call.Id, false, "skip_writes_after_failure 的 value 必须是布尔值。"));
                    var scheduler = engine().Scheduler;
                    scheduler.Rules = scheduler.Rules with { SkipWritesAfterFailure = value.GetBoolean() }; break;
                case "compaction_threshold":
                    Demand(ModelGrant.Parameters);
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var fraction) || !(fraction > 0 && fraction <= 1))
                        return Task.FromResult(new PureToolResult(call.Id, false, "compaction_threshold 的 value 必须在 (0, 1] 范围内。"));
                    engine().CompactionThreshold = fraction; break;
                case "renderer":
                    Demand(ModelGrant.Renderer);
                    if (value.ValueKind != JsonValueKind.String)
                        return Task.FromResult(new PureToolResult(call.Id, false, "renderer 的 value 必须是 default 或 provided。"));
                    var e = engine();
                    e.Rendering.Stage(value.GetString() switch
                    {
                        "default" => null,
                        "provided" => e.Host?.ApplicationServices?.Get<IContextRenderer>() ?? throw new InvalidOperationException("没有已注册的候选渲染器。"),
                        _ => throw new ArgumentException("渲染策略须为 default 或 provided。")
                    });
                    break;
                default: return Task.FromResult(new PureToolResult(call.Id, false, "不是可由模型修改的策略。"));
            }
            return Task.FromResult(new PureToolResult(call.Id, true, "已按授权更新。"));
        });
}
