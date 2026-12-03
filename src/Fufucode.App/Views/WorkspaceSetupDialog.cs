using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.App.Views;

internal static class WorkspaceSetupDialog
{
    internal static async Task Show(Window owner, AppDataLayout layout)
    {
        var pool = WorkspacePool.For(layout.Root); var dialog = new Window { Title = "工作区", SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var status = new TextBlock { Text = pool.Status + (pool.SymbolicLinkIssue is { } issue ? "\n" + issue : ""), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var root = new TextBox { Text = pool.Root, MinWidth = 330 }; var save = new Button { Content = "使用此 Dev Drive" };
        var create = new Button { Content = "创建 50 GiB Dev Drive（需要管理员权限）", IsVisible = !pool.Support.Supported && OperatingSystem.IsWindows() };
        var decline = new Button { Content = pool.Support.Supported ? "关闭" : "使用 git worktree" };
        save.Click += (_, _) => { try { WorkspacePool.Configure(layout.Root, pool.Options with { Root = root.Text?.Trim() ?? throw new ArgumentException("请输入目录。") }); dialog.Close(); } catch (Exception e) { status.Text = e.Message; } };
        create.Click += async (_, _) => { create.IsEnabled = save.IsEnabled = decline.IsEnabled = false; try { await DevDriveSetup.CreateAsync(layout); dialog.Close(); } catch (Exception e) { status.Text = e.Message; create.IsEnabled = save.IsEnabled = decline.IsEnabled = true; } };
        decline.Click += (_, _) => { if (!pool.Support.Supported) WorkspacePool.Configure(layout.Root, pool.Options with { DeclinedDevDrive = true }); dialog.Close(); };
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 8, Children = { status, root, save, create, decline } };
        await SkinDialog.ShowAsync<object?>(dialog, owner);
    }
}
