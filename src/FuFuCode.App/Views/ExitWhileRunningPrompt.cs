using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.Core;

namespace FuFuCode.App.Views;

internal static class ExitWhileRunningPrompt
{
    /// <summary>有任务在跑时关窗：按退出策略直接决定，未设策略时问一次并记住选择。返回 true 停止任务，false 后台继续，null 取消关闭。</summary>
    public static async Task<bool?> ResolveAsync(AppSettingsStore store, Window owner)
    {
        var policy = (store.Current.Background ?? new BackgroundSettings()).EffectiveExitWhileRunning;
        if (policy == "background") return false;
        if (policy == "stop") return true;

        var dialog = new Window
        {
            Title = "运行中任务",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var bgBtn = new Button { Content = "后台继续" };
        var stopBtn = new Button { Content = "停止任务" };
        var cancelBtn = new Button { Content = "取消", IsCancel = true };
        bgBtn.Click += (_, _) => dialog.Close("background");
        stopBtn.Click += (_, _) => dialog.Close("stop");
        cancelBtn.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Avalonia.Thickness(16),
            Children = { cancelBtn, stopBtn, bgBtn }
        };
        var picked = await SkinDialog.ShowAsync<string?>(dialog, owner);
        if (picked is not ("background" or "stop")) return null;
        store.Update(s => s with
        {
            Background = (s.Background ?? new BackgroundSettings()) with { ExitWhileRunning = picked }
        });
        return picked == "stop";
    }
}
