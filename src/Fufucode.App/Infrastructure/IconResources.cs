using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Fufucode.App.Infrastructure;

/// <summary>
/// 静态图标几何解析：图标表（Icons.axaml）不随主题变化，直接从应用资源一次性取出
/// <see cref="Geometry"/> 赋给 <see cref="PathIcon.Data"/>，避免为每个图标挂
/// <see cref="DynamicResourceExtension"/> 订阅；仅在资源尚未加载（极少数独立单测）时回退动态绑定。
/// </summary>
internal static class IconResources
{
    public static Geometry? Resolve(string key) =>
        Application.Current is { } app &&
        app.TryGetResource(key, app.ActualThemeVariant, out var value) &&
        value is Geometry geometry
            ? geometry
            : null;

    public static IDisposable? Apply(PathIcon icon, string key, string? fallbackKey = null)
    {
        if (Resolve(key) is { } geometry)
        {
            icon.Data = geometry;
            return null;
        }
        if (fallbackKey is not null && Resolve(fallbackKey) is { } fallback)
        {
            icon.Data = fallback;
            return null;
        }
        return icon.Bind(PathIcon.DataProperty, new DynamicResourceExtension(fallbackKey ?? key));
    }
}
