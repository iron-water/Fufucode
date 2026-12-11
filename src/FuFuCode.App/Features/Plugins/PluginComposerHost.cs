using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;

namespace FuFuCode.App.Features.Plugins;

/// <summary>宿主给可选扩展提供输入栏工具的受控接缝。</summary>
public sealed class PluginComposerHost
{
    private readonly MainWindow _window;

    public PluginComposerHost(MainWindow window) => _window = window;

    public void Populate(MenuFlyout menu, MainViewModel vm)
    {
        var host = _window.ExtensionHost;
        if (host is null) return;
        foreach (var contribution in host.Composers.Items)
        {
            var item = new MenuItem { Header = contribution.MenuText };
            item.Click += async (_, _) =>
            {
                var context = new ExtensionComposerContext(
                    _window,
                    vm.Input.SupportsImages,
                    path => _window.ChatPageForPlugins.AttachFilesAsync([path]),
                    ShowDialogAsync,
                    message => _window.ChatPageForPlugins.ReportActionError(message));
                await contribution.ExecuteAsync(context);
            };
            menu.Items.Add(item);
        }
    }

    private async Task<bool> ShowDialogAsync(object dialog)
    {
        if (dialog is not Window window) return false;
        return await SkinDialog.ShowAsync<bool>(window, _window);
    }
}
