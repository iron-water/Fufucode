using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;

namespace FuFuCode.App;

public partial class MainWindow
{
    private async Task ShowKernelTimelineAsync()
    {
        var remote = _host?.Current.Remote ?? throw new System.InvalidOperationException("Mock 会话没有内核事件日志");
        var model = new KernelTimelineViewModel(KernelTimelineSource.From(remote));
        await model.RefreshAsync();
        var close = new Button { Content = "关闭", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(20), RowSpacing = 12 };
        grid.Children.Add(new KernelTimelineView { DataContext = model });
        Grid.SetRow(close, 1);
        grid.Children.Add(close);
        var dialog = new Window
        {
            Title = "内核时间线", Width = 640, Height = 600, Content = grid,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        close.Click += (_, _) => dialog.Close();
        await SkinDialog.ShowAsync(dialog, this);
    }
}
