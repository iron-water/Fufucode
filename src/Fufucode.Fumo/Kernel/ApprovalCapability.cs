using System.Text.Json;

namespace Fufucode.Core.Backend;

public static class ApprovalCapability
{
    public static Capability For(IKernelPermissions permissions) => new(new(new("approval_tighten", "收紧本会话的审批；不能放宽。",
        """{"type":"object","required":["level"],"properties":{"level":{"type":"string","enum":["Automatic","Rules","Human"]}}}"""), ToolEffect.Session),
        (call, token) =>
        {
            token.ThrowIfCancellationRequested();
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var ok = args.RootElement.TryGetProperty("level", out var value) && value.ValueKind == JsonValueKind.String &&
                Enum.TryParse<ApprovalLevel>(value.GetString(), out var level) && permissions.Tighten(level);
            return Task.FromResult(new PureToolResult(call.Id, ok, ok ? $"当前审批强度：{permissions.Level}" : "模型不能放宽审批。"));
        });
}
