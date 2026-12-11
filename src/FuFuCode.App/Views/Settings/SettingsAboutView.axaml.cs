using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

public partial class SettingsAboutView : UserControl
{
    public SettingsAboutView() => InitializeComponent();

    internal void SetNarrowRows(bool narrow) =>
        AboutActions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;

    private async void WorkspaceSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsPageViewModel { DataRoot: { } root } vm &&
            TopLevel.GetTopLevel(this) is Window window)
        {
            await WorkspaceSetupDialog.Show(window, new(root));
            vm.RefreshWorkspaceStatus();
        }
    }

    private async void OnExportDiagnostics(object? sender, RoutedEventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window)
            await window.ExecuteWorkbenchActionAsync("diagnostics.export");
    }
}
