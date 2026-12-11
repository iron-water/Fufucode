namespace FuFuCode.Fui;

internal static class FuiPermissionModes
{
    internal const string RequestEdit = "manual";
    internal const string AutoApprove = "auto";
    internal const string FullAccess = "full";
    internal const string Plan = "plan";

    internal static readonly string[] Cycle = [RequestEdit, AutoApprove, FullAccess];

    internal static string Next(string? current)
    {
        var index = Array.FindIndex(Cycle, mode => string.Equals(mode, current, StringComparison.OrdinalIgnoreCase));
        return Cycle[(index + 1 + Cycle.Length) % Cycle.Length];
    }

    internal static string Label(string? mode) => mode?.ToLowerInvariant() switch
    {
        RequestEdit => "请求编辑",
        AutoApprove => "自动批准",
        FullAccess => "完全访问",
        Plan => "只读规划",
        { Length: > 0 } value => value,
        _ => "未知"
    };
}
