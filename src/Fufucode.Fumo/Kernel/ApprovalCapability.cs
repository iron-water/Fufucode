using System.Text.Json;

namespace Fufucode.Core.Backend;

public static class ApprovalCapability
{
    public static Capability For(IKernelPermissions permissions) => new(CapabilityDescriptor.Meta(new("approval_tighten", "收紧本会话的审批；不能放宽。",
        """{"type":"object","required":["level"],"properties":{"level":{"type":"string","enum":["Automatic","Rules","Human"]}}}"""), ToolEffect.Session) with { MaxResultChars = 2 * 1024 },
        (call, token) =>
        {
            token.ThrowIfCancellationRequested();
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            if (args.RootElement.ValueKind != JsonValueKind.Object)
                return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));
            if (!args.RootElement.TryGetProperty("level", out var value) || value.ValueKind != JsonValueKind.String ||
                !Enum.TryParse<ApprovalLevel>(value.GetString(), out var level) || !Enum.IsDefined(level))
                return Task.FromResult(new PureToolResult(call.Id, false, "参数 'level' 必须是 Automatic、Rules 或 Human。"));
            var ok = permissions.Tighten(level);
            return Task.FromResult(new PureToolResult(call.Id, ok, ok ? $"当前审批强度：{permissions.Level}" : "模型不能放宽审批。"));
        });
}
