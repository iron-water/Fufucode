using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Fufucode.App.Features.Extensions;
using Fufucode.Extensions.Terminal.Infrastructure;
using Fufucode.Extensions.Terminal.ViewModels;
using Fufucode.Extensions.Terminal.Views;

namespace Fufucode.Extensions.Terminal;

/// <summary>
/// 扩展对宿主的唯一页面入口：把现有终端视图包装成 <see cref="IWorkspacePage"/>，
/// 并按项目路径保留各自的终端页签状态。宿主不引用本程序集的任何类型。
/// </summary>
public sealed class TerminalDockPage : IWorkspacePage
{
    private readonly TerminalDockView _view = new();
    private readonly Dictionary<string, TerminalDockViewModel> _projects = new(StringComparer.OrdinalIgnoreCase);
    private TerminalDockViewModel? _current;
    private string? _projectPath;
    private bool _useMock;
    private bool _disposed;

    private readonly TerminalSettingsStore? _settingsStore;
    private TerminalSettings _settings = TerminalSettings.Default;

    /// <summary>页面由宿主创建；设置文件位于扩展自己的数据目录。</summary>
    public TerminalDockPage(string? dataDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            _settingsStore = new TerminalSettingsStore(dataDirectory);
            _settings = _settingsStore.Load();
        }
        _view.ApplyDisplaySettings(_settings);
        _view.SettingsChanged += ApplySettings;
    }

    /// <summary>当前设置；页面据此构造新会话并应用显示选项。</summary>
    public TerminalSettings Settings => _settings;

    /// <summary>替换设置并持久化；显示/交互项即时生效，shell 配置对新标签生效。</summary>
    public void ApplySettings(TerminalSettings settings)
    {
        if (_disposed) return;
        _settings = settings.Normalize();
        _settingsStore?.Save(_settings);
        foreach (var project in _projects.Values) project.ConfigureNewTabs(_settings);
        _view.ApplyDisplaySettings(_settings);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public string PageId => "terminal";
    public Control View => _view;
    public event EventHandler? StateChanged;

    public bool IsVisible => _current?.IsVisible == true;
    public bool HasTabs => _current?.HasTabs == true;
    public bool HasRunningTab => _current?.HasRunningTab == true;
    public bool HasOutputSelection => _current?.HasOutputSelection == true;
    public Control? CommandInput => _view.CommandInputControl;

    public Func<string, KeyEventArgs, bool>? ShortcutMatches
    {
        get => _view.ShortcutMatches;
        set => _view.ShortcutMatches = value;
    }

    public void SetProject(string? projectPath, bool useMock)
    {
        if (_disposed) return;
        var key = string.IsNullOrWhiteSpace(projectPath) ? string.Empty : Path.GetFullPath(projectPath);
        if (string.Equals(key, _projectPath, StringComparison.OrdinalIgnoreCase) && _current is not null) return;
        var wasVisible = _current?.IsVisible == true;
        if (_current is not null) _current.PropertyChanged -= OnCurrentChanged;
        if (!_projects.TryGetValue(key, out var next))
        {
            next = new TerminalDockViewModel(useMock, string.IsNullOrEmpty(key) ? null : key, settings: _settings);
            _projects[key] = next;
        }
        _current = next;
        _projectPath = key;
        _useMock = useMock;
        _view.DataContext = next;
        next.PropertyChanged += OnCurrentChanged;
        if (wasVisible) next.IsVisible = true; else next.Hide();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Show()
    {
        if (_disposed) return;
        if (_current is null) SetProject(Environment.CurrentDirectory, _useMock);
        _current?.Show();
    }

    public void Hide() => _current?.Hide();

    public void UpdateShortcutLabels(Func<string, string> binding) => _view.UpdateShortcutLabels(binding);

    public Task CopySelectionAsync() => _view.CopySelectionAsync();
    public Task PasteToDraftAsync() => _view.PasteToDraftAsync();
    public void FindOutput() => _view.FindOutput();
    public void ReturnToBottom() => _view.ReturnToBottom();
    public Task CopyOrInterruptAsync() => _view.CopyOrInterruptAsync();
    public void Interrupt() => _current?.SelectedTab?.Interrupt();
    public void CreateTerminal() => _current?.CreateTerminalCommand.Execute(null);
    public Task CloseSelectedAsync() => _view.CloseSelectedAsync();

    private void OnCurrentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalDockViewModel.IsVisible)
            or nameof(TerminalDockViewModel.SelectedTab)
            or nameof(TerminalDockViewModel.HasRunningTab)
            or nameof(TerminalDockViewModel.HasOutputSelection))
            StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_current is not null) _current.PropertyChanged -= OnCurrentChanged;
        _current = null;
        _view.SettingsChanged -= ApplySettings;
        _view.DataContext = null;
        foreach (var project in _projects.Values) project.Dispose();
        _projects.Clear();
    }
}
