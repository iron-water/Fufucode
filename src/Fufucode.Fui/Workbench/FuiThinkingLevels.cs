namespace Fufucode.Fui;

internal static class FuiThinkingLevels
{
    internal static readonly string[] All = ["off", "low", "medium", "high", "xhigh", "max"];

    internal static string Normalize(string? value)
    {
        var raw = (value ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "" or "off" or "none" or "关" or "关闭" => "off",
            "low" or "低" => "low",
            "medium" or "med" or "中" => "medium",
            "high" or "高" => "high",
            "xhigh" or "very_high" or "very-high" or "很高" => "xhigh",
            "max" or "highest" or "最高" => "max",
            _ => raw
        };
    }

    internal static string ChineseLabel(string? value) => Normalize(value) switch
    {
        "off" => "关",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "很高",
        "max" => "最高",
        var other => other
    };

    internal static string Format(string? value)
    {
        var normalized = Normalize(value);
        var zh = ChineseLabel(normalized);
        return string.Equals(zh, normalized, StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{normalized} ({zh})";
    }

    internal static IReadOnlyList<string> OrderWithOff(IReadOnlyList<string>? providerLevels)
    {
        if (providerLevels is null || providerLevels.Count == 0) return All;
        var seen = new List<string> { "off" };
        foreach (var canonical in All)
        {
            if (canonical == "off") continue;
            if (providerLevels.Any(item => string.Equals(item.Trim(), canonical, StringComparison.OrdinalIgnoreCase)))
                seen.Add(canonical);
        }
        foreach (var raw in providerLevels)
        {
            var normalized = raw.Trim().ToLowerInvariant();
            if (normalized.Length > 0 && !seen.Contains(normalized, StringComparer.Ordinal))
                seen.Add(normalized);
        }
        return seen;
    }

    internal static string ResolveDefault(IReadOnlyList<string>? supportedLevels, string? explicitDefault = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDefault))
        {
            var normalized = Normalize(explicitDefault);
            if (All.Contains(normalized, StringComparer.Ordinal))
                return normalized;
        }
        if (supportedLevels is null || supportedLevels.Count == 0)
            return "off";

        string? firstSupported = null;
        foreach (var raw in supportedLevels)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var normalized = Normalize(raw);
            if (!All.Contains(normalized, StringComparer.Ordinal)) continue;
            if (normalized == "medium") return "medium";
            if (firstSupported is null && normalized != "off")
                firstSupported = normalized;
        }
        return firstSupported ?? "off";
    }
}
