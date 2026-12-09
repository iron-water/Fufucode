using System;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fufucode.App.Integration;
using Fufucode.Core;

namespace Fufucode.App.ViewModels;

/// <summary>设置 → 关于 / 性能与内存 / 后台与托盘。</summary>
public sealed partial class SettingsPageViewModel
{
    // ── 关于 ──
    [ObservableProperty] private string _appVersion = "—";
    [ObservableProperty] private string _dotNetVersion = "—";
    [ObservableProperty] private string _avaloniaVersion = "—";
    public ObservableCollection<KeyValueRow> VersionRows { get; } = new();

    [ObservableProperty] private string _dataRootText = "—";
    [ObservableProperty] private string _agentDirectoryText = "—";
    [ObservableProperty] private string _logsDirectoryText = "—";
    [ObservableProperty] private string? _settingsLoadError;
    [ObservableProperty] private bool _hasSettingsLoadError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopyStatus))]
    private string? _copyStatus;

    [ObservableProperty] private string? _appVersionTooltip;

    public bool HasCopyStatus => CopyStatus is not null;
    public bool CanOpenFolders => _context?.OpenFolder is not null && !IsMock;

    // ── 性能与内存（默认全部关闭 = 高性能模式） ──
    [ObservableProperty] private bool _softwareRendering;
    [ObservableProperty] private bool _disableVisualEffects;
    [ObservableProperty] private bool _reduceTerminalScrollback;
    [ObservableProperty] private bool _reduceBackgroundBrowserMemory;
    [ObservableProperty] private SettingSaveState _performanceState;
    [ObservableProperty] private string? _performanceStateText;
    private bool _suppressPerformanceSave;

    // ── 后台与托盘 ──
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private string? _backgroundSaveError;
    public bool HasBackgroundSaveError => BackgroundSaveError is not null;
    private bool _suppressBackgroundApply;

    private void AttachBackgroundAndPerformance(AppSettings current)
    {
        _suppressBackgroundApply = true;
        CloseToTray = current.Background?.CloseToTray ?? false;
        _suppressBackgroundApply = false;
        BackgroundSaveError = null;

        var performance = current.Performance ?? new PerformanceSettings();
        _suppressPerformanceSave = true;
        SoftwareRendering = performance.SoftwareRendering;
        DisableVisualEffects = performance.DisableVisualEffects;
        ReduceTerminalScrollback = performance.ReduceTerminalScrollback;
        ReduceBackgroundBrowserMemory = performance.ReduceBackgroundBrowserMemory;
        _suppressPerformanceSave = false;
        MemoryProfile.Apply(performance);
        PerformanceState = SettingSaveState.Unchanged;
        PerformanceStateText = null;
    }

    private void AttachAboutState(Context context)
    {
        SettingsLoadError = context.Store.LastLoadError;
        HasSettingsLoadError = SettingsLoadError is not null;
        RefreshBuildChannel();
        AppVersionTooltip = DiagnosticsSummary.AppVersion();
        AppVersion = ShortVersion(AppVersionTooltip);
        DotNetVersion = RuntimeInformation.FrameworkDescription;
        AvaloniaVersion = DiagnosticsSummary.AvaloniaVersion();
        DataRootText = context.DataRoot ?? "不可用";
        RefreshWorkspaceStatus();
        AgentDirectoryText = context.AgentDirectory ?? "不可用";
        LogsDirectoryText = context.LogsDirectory ?? "不可用";
        VersionRows.Clear();
        VersionRows.Add(new KeyValueRow(".NET 运行时", DotNetVersion));
        VersionRows.Add(new KeyValueRow("Avalonia", AvaloniaVersion));
    }

    internal static string ShortVersion(string informational)
    {
        var plus = informational.IndexOf('+');
        if (plus < 0) return informational;
        var version = informational[..plus];
        var hash = informational[(plus + 1)..];
        return hash.Length > 7 ? $"{version} ({hash[..7]})" : $"{version} ({hash})";
    }

    [RelayCommand]
    private async Task OpenFolderAsync(string? path)
    {
        if (path is not null && _context?.OpenFolder is { } open)
            await open(path);
    }

    [RelayCommand]
    private async Task CopyDiagnosticsAsync()
    {
        if (_context is not { } ctx || ctx.CopyText is null) return;
        var summary = DiagnosticsSummary.Build(new DiagnosticsSummary.Input(
            ProjectPath: ctx.ProjectPath(),
            ModeText: ctx.IsMock ? "mock 数据演示" : "FUMO 会话",
            ApprovalText: ctx.ApprovalText?.Invoke(),
            ApprovalDiagnostic: ctx.ApprovalDiagnostic?.Invoke(),
            LastStartupFailure: ctx.LastStartupFailure?.Invoke(),
            AgentDirectory: ctx.AgentDirectory,
            DataRoot: ctx.DataRoot,
            LogsDirectory: ctx.LogsDirectory,
            Settings: ctx.Store.Current,
            SettingsLoadError: ctx.Store.LastLoadError));
        await ctx.CopyText(summary);
        CopyStatus = "已复制到剪贴板";
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        if (_suppressBackgroundApply || _context is null) return;
        try
        {
            _context.Store.Update(settings => settings with
            {
                Background = (settings.Background ?? new BackgroundSettings()) with { CloseToTray = value },
            });
            BackgroundSaveError = null;
        }
        catch (Exception error)
        {
            BackgroundSaveError = "保存失败：" + error.GetBaseException().Message;
            _suppressBackgroundApply = true;
            CloseToTray = !value;
            _suppressBackgroundApply = false;
        }
    }

    partial void OnBackgroundSaveErrorChanged(string? value) => OnPropertyChanged(nameof(HasBackgroundSaveError));

    partial void OnSoftwareRenderingChanged(bool value) => SavePerformance(restartRequired: true);
    partial void OnDisableVisualEffectsChanged(bool value) => SavePerformance();
    partial void OnReduceTerminalScrollbackChanged(bool value) => SavePerformance();
    partial void OnReduceBackgroundBrowserMemoryChanged(bool value) => SavePerformance();

    private void SavePerformance(bool restartRequired = false)
    {
        if (_suppressPerformanceSave || _context is null) return;
        try
        {
            var next = _context.Store.Update(current => current with
            {
                Performance = new PerformanceSettings(
                    SoftwareRendering, DisableVisualEffects, ReduceTerminalScrollback,
                    ReduceBackgroundBrowserMemory),
            });
            MemoryProfile.Apply(next.Performance);
            PerformanceState = restartRequired ? SettingSaveState.RestartRequired : SettingSaveState.Applied;
            PerformanceStateText = restartRequired ? "已保存 · 重启后生效" : "已保存 · 已应用";
        }
        catch (Exception ex)
        {
            PerformanceState = SettingSaveState.Failed;
            PerformanceStateText = "保存失败：" + ex.GetBaseException().Message;
        }
    }

    [RelayCommand]
    private void ApplyLowMemoryPreset()
    {
        _suppressPerformanceSave = true;
        SoftwareRendering = true;
        DisableVisualEffects = true;
        ReduceTerminalScrollback = true;
        ReduceBackgroundBrowserMemory = true;
        _suppressPerformanceSave = false;
        SavePerformance(restartRequired: true);
    }

    [RelayCommand]
    private void ApplyHighPerformancePreset()
    {
        _suppressPerformanceSave = true;
        SoftwareRendering = false;
        DisableVisualEffects = false;
        ReduceTerminalScrollback = false;
        ReduceBackgroundBrowserMemory = false;
        _suppressPerformanceSave = false;
        SavePerformance(restartRequired: true);
    }
}
