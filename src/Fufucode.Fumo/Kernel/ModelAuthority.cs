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

    internal PureToolResult ApplyConfigure(string callId, JsonElement args, Func<PureCSharpAgentEngine> engine)
    {
        if (!args.TryGetProperty("setting", out var settingElem) || settingElem.ValueKind != JsonValueKind.String)
            return new PureToolResult(callId, false, "configure 需要必需字符串参数 'setting'（timeout / skip_writes_after_failure / compaction_threshold / renderer）。");
        if (!args.TryGetProperty("value", out var value))
            return new PureToolResult(callId, false, "configure 需要必需参数 'value'。");

        switch (settingElem.GetString())
        {
            case "timeout":
                Demand(ModelGrant.Timeout);
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds is < 1 or > 3600)
                    return new PureToolResult(callId, false, "timeout 的 value 必须是 1–3600 的整数秒。");
                if (!args.TryGetProperty("id", out var idElem) || idElem.ValueKind != JsonValueKind.String || idElem.GetString() is not { Length: > 0 } callIdArg)
                    return new PureToolResult(callId, false, "timeout 需要非空字符串参数 'id'。");
                if (!engine().Scheduler.ResetTimeout(callIdArg, TimeSpan.FromSeconds(seconds)))
                    return new PureToolResult(callId, false, "没有对应的在途调用。");
                break;
            case "skip_writes_after_failure":
                Demand(ModelGrant.Scheduling);
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return new PureToolResult(callId, false, "skip_writes_after_failure 的 value 必须是布尔值。");
                var scheduler = engine().Scheduler;
                scheduler.Rules = scheduler.Rules with { SkipWritesAfterFailure = value.GetBoolean() };
                break;
            case "compaction_threshold":
                Demand(ModelGrant.Parameters);
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var fraction) || !(fraction > 0 && fraction <= 1))
                    return new PureToolResult(callId, false, "compaction_threshold 的 value 必须在 (0, 1] 范围内。");
                engine().CompactionThreshold = fraction;
                break;
            case "renderer":
                Demand(ModelGrant.Renderer);
                if (value.ValueKind != JsonValueKind.String)
                    return new PureToolResult(callId, false, "renderer 的 value 必须是 default 或 provided。");
                var e = engine();
                e.Rendering.Stage(value.GetString() switch
                {
                    "default" => null,
                    "provided" => e.Host?.ApplicationServices?.Get<IContextRenderer>() ?? throw new InvalidOperationException("没有已注册的候选渲染器。"),
                    _ => throw new ArgumentException("渲染策略须为 default 或 provided。")
                });
                break;
            default:
                return new PureToolResult(callId, false, "不是可由模型修改的策略。");
        }
        return new PureToolResult(callId, true, "已按授权更新。");
    }
}
