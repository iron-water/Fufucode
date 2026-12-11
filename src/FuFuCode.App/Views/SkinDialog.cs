using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using FuFuCode.App.Features.Skins;

namespace FuFuCode.App.Views;

/// <summary>Owned windows are separate resource scopes: inherit the owner's resources, font and theme variant.</summary>
internal static class SkinDialog
{
    internal static async Task<T> ShowAsync<T>(Window dialog, Window owner)
    {
        foreach (var resource in owner.Resources) dialog.Resources[resource.Key] = resource.Value;
        dialog.FontFamily = owner.FontFamily;
        using var lease = SkinLease.Apply(dialog, SkinCatalog.Resolve(SkinCatalog.DefaultStorageKey), owner.RequestedThemeVariant);
        // 代码构建的 Window 默认没有主题底色，深色下会显示成纯黑。
        // 所有经这里展示的对话框统一使用应用对话框底色；显式设过背景的保持原样。
        if (!dialog.IsSet(Window.BackgroundProperty))
            dialog.Bind(Window.BackgroundProperty, new DynamicResourceExtension("AppDialogBackground"));
        return await dialog.ShowDialog<T>(owner);
    }

    internal static async Task ShowAsync(Window dialog, Window owner) => await ShowAsync<object?>(dialog, owner);
}
