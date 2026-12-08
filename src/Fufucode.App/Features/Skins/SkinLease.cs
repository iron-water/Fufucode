using System;
using Avalonia.Controls;
using Avalonia.Styling;

namespace Fufucode.App.Features.Skins;

/// <summary>
/// 一次皮肤应用租约。Fluent 基线不追加资源或样式；顶层窗口接管/恢复 RequestedThemeVariant，
/// 非顶层 Control 不伪造主题作用域，按宿主实际变体解析。
/// </summary>
public sealed class SkinLease : IDisposable
{
    private readonly Control _target;
    private readonly ThemeVariant? _previousVariant;
    private bool _disposed;

    private SkinLease(Control target, SkinResolution resolution, ThemeVariant requestedVariant,
        bool ownsVariantScope, ThemeVariant? previousVariant, bool variantApplied, string variantNote)
    {
        _target = target;
        _previousVariant = previousVariant;
        Resolution = resolution;
        RequestedVariant = requestedVariant;
        OwnsVariantScope = ownsVariantScope;
        VariantApplied = variantApplied;
        VariantNote = variantNote;
    }

    public SkinResolution Resolution { get; }

    public SkinId Skin => Resolution.Skin;

    public ThemeVariant RequestedVariant { get; }

    /// <summary>是否接管了目标自身的 RequestedThemeVariant（仅 TopLevel 目标为 true）。</summary>
    public bool OwnsVariantScope { get; }

    /// <summary>请求的变体是否按请求生效；Control 目标在宿主变体不一致时为 false，不假装成功。</summary>
    public bool VariantApplied { get; }

    public string VariantNote { get; }

    public Control Target => _target;

    public bool IsActive => !_disposed;

    public static SkinLease Apply(Control target, SkinResolution resolution, ThemeVariant? variant = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var requestedVariant = variant ?? ThemeVariant.Default;
        if (requestedVariant == ThemeVariant.Default)
            return new SkinLease(target, resolution, requestedVariant, false, null, false,
                "未指定主题变体：沿用宿主当前变体。");

        if (target is TopLevel topLevel)
        {
            var previous = topLevel.RequestedThemeVariant;
            topLevel.RequestedThemeVariant = requestedVariant;
            return new SkinLease(target, resolution, requestedVariant, true, previous, true,
                $"顶层目标接管 RequestedThemeVariant（原值 {DescribeVariant(previous)}，释放时恢复）。");
        }

        var actual = target.ActualThemeVariant;
        var applied = actual == requestedVariant;
        return new SkinLease(target, resolution, requestedVariant, false, null, applied, applied
            ? $"Control 目标不拥有主题作用域：宿主实际变体 {actual} 与请求一致。"
            : $"Control 目标不拥有主题作用域：宿主实际变体 {actual} 与请求 {requestedVariant} 不一致（不伪造主题、不隐藏差异）。");
    }

    /// <summary>幂等释放：恢复本租约改过的变体。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (OwnsVariantScope && _target is TopLevel topLevel)
            topLevel.RequestedThemeVariant = _previousVariant;
    }

    private static string DescribeVariant(ThemeVariant? variant) =>
        variant is null || variant == ThemeVariant.Default ? "Default" : variant.Key?.ToString() ?? variant.ToString();
}
