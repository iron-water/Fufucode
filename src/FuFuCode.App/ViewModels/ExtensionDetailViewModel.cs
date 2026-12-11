using System;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.App.Integration;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 扩展 → 某扩展：清单信息 + 扩展自带的设置分区与状态面板。</summary>
public sealed partial class ExtensionDetailViewModel : ObservableObject
{
    private readonly Func<ExtensionDetailSource> _source;
    private int _generation;

    public ExtensionDetailViewModel(PluginItemViewModel item, Func<ExtensionDetailSource> source)
    {
        Item = item;
        _source = source;
    }

    public PluginItemViewModel Item { get; }
    public ExtensionManifest Manifest => Item.Manifest;

    [ObservableProperty] private ExtensionDetail? _detail;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _statusIsError;

    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        try
        {
            var detail = await _source().LoadAsync(Item.Id, hostSide: Manifest.Fumo is not null).ConfigureAwait(true);
            if (generation == _generation) Detail = detail;
        }
        catch (Exception error)
        {
            if (generation == _generation) Report(error.Message, isError: true);
        }
    }

    public async Task WriteAsync(ExtensionDetailField field, string value)
    {
        try
        {
            await _source().WriteAsync(Item.Id, field, value).ConfigureAwait(true);
            Status = null;
        }
        catch (Exception error)
        {
            Report(error.GetBaseException().Message, isError: true);
        }
        await RefreshAsync().ConfigureAwait(true);
    }

    public async Task RunAsync(ExtensionDetailAction action)
    {
        try
        {
            var result = await _source().RunAsync(Item.Id, action).ConfigureAwait(true);
            Report(string.IsNullOrWhiteSpace(result) ? null : result, isError: false);
        }
        catch (Exception error)
        {
            Report(error.GetBaseException().Message, isError: true);
        }
        await RefreshAsync().ConfigureAwait(true);
    }

    private void Report(string? text, bool isError)
    {
        StatusIsError = isError;
        Status = text;
    }

    public static bool IsTruthy(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);

    public static string FormatNumber(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);
}
