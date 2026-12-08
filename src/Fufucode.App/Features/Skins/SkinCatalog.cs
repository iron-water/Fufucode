using System;
using System.Collections.Generic;

namespace Fufucode.App.Features.Skins;

/// <summary>桌面端皮肤标识。只保留 Fluent 基线；亮/暗由 ThemeVariant 表达。</summary>
public enum SkinId
{
    Fluent = 0,
}

/// <summary>皮肤定义：稳定存储键与显示名。</summary>
public sealed record SkinDefinition(SkinId Id, string StorageKey, string DisplayName);

/// <summary>
/// 皮肤键解析结果。旧配置里的老皮肤键与未知键回退 fluent，但保留原始请求文本与原因，不改写持久化输入。
/// </summary>
public readonly record struct SkinResolution(SkinId Skin, string RequestedKey, bool FellBack, string Reason)
{
    public SkinDefinition Definition => SkinCatalog.Fluent;
}

/// <summary>皮肤目录：唯一真源，不读取/写入 ui.json。老皮肤源码存档于 ext/future/legacy-skins。</summary>
public static class SkinCatalog
{
    public const string DefaultStorageKey = "fluent";

    public static SkinDefinition Fluent { get; } = new(SkinId.Fluent, DefaultStorageKey, "Fluent");

    /// <summary>已移出 App 的老皮肤存储键（含历史别名）。</summary>
    private static readonly HashSet<string> RetiredKeys = new(StringComparer.Ordinal)
    {
        "metro", "material3", "material-3", "m3", "aero", "luna", "xp", "luna-blue",
        "liquidglass", "liquid-glass", "glass", "ios", "lg", "workbuddy", "work-buddy", "wb",
    };

    public static IReadOnlyList<SkinDefinition> All { get; } = [Fluent];

    /// <summary>是否为已移出 App 的老皮肤键。</summary>
    public static bool IsRetired(string? storageKey) =>
        storageKey is not null && RetiredKeys.Contains(storageKey.Trim().ToLowerInvariant());

    /// <summary>仅 fluent 返回 true。</summary>
    public static bool TryParse(string? storageKey, out SkinId id)
    {
        id = SkinId.Fluent;
        return string.Equals(storageKey?.Trim(), DefaultStorageKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析并给出可解释结果；空值、老皮肤与未知值均回退 fluent，原始请求原样保留。</summary>
    public static SkinResolution Resolve(string? storageKey)
    {
        var requested = storageKey ?? string.Empty;
        if (string.IsNullOrWhiteSpace(requested))
            return new SkinResolution(SkinId.Fluent, requested, true, "皮肤键为空，按默认回退 fluent。");
        if (TryParse(requested, out var id))
            return new SkinResolution(id, requested, false, string.Empty);
        return IsRetired(requested)
            ? new SkinResolution(SkinId.Fluent, requested, true,
                $"老皮肤 \"{requested}\" 已移出（当前仅保留 Fluent）：回退 fluent。请求值未被改写。")
            : new SkinResolution(SkinId.Fluent, requested, true,
                $"皮肤 \"{requested}\" 未知：回退 fluent。请求值未被改写。");
    }
}
