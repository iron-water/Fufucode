using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

public partial class SettingsModelsView : UserControl
{
    private SettingsPageViewModel? _viewModel;

    public SettingsModelsView()
    {
        InitializeComponent();
        EndpointKeyBox.TextChanged += (_, _) =>
            _viewModel?.SetEndpointKeyDraftPresence(!string.IsNullOrEmpty(EndpointKeyBox.Text));
        DataContextChanged += (_, _) => AttachViewModel();
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_viewModel, DataContext)) return;
        if (_viewModel is not null) _viewModel.DraftsDiscarded -= OnDraftsDiscarded;
        _viewModel = DataContext as SettingsPageViewModel;
        EndpointKeyBox.Text = string.Empty;
        if (_viewModel is not null) _viewModel.DraftsDiscarded += OnDraftsDiscarded;
    }

    private void OnDraftsDiscarded(object? sender, EventArgs args) => EndpointKeyBox.Text = string.Empty;

    internal void OnOpenProvidersPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel vm) return;
        if (!e.GetCurrentPoint(sender as Control).Properties.IsLeftButtonPressed) return;
        vm.OpenProviderListCommand.Execute(null);
    }

    internal void OnPresetPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel vm) return;
        if (!e.GetCurrentPoint(sender as Control).Properties.IsLeftButtonPressed) return;
        if (sender is not Control { Tag: ProviderPreset preset }) return;
        vm.ChoosePresetCommand.Execute(preset);
    }

    internal void OnEditProviderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel vm) return;
        if (!e.GetCurrentPoint(sender as Control).Properties.IsLeftButtonPressed) return;
        if (e.Source is Button || (e.Source is Visual v && v.GetVisualAncestors().Any(a => a is Button))) return;
        if (sender is not Control { Tag: EndpointProviderItem provider }) return;
        vm.EditProviderCommand.Execute(provider);
    }

    internal async void OnSaveEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsPageViewModel vm) return;
        var key = EndpointKeyBox.Text;
        EndpointKeyBox.Text = string.Empty;
        await vm.SaveEndpointAsync(key);
    }
}
