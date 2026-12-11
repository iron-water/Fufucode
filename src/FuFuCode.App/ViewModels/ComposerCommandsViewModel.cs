using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.App.Integration;

namespace FuFuCode.App.ViewModels;

/// <summary>输入区「命令与技能」浮层：当前会话的 get_commands 目录与过滤词。</summary>
public sealed class ComposerCommandsViewModel : ViewModelBase
{
    private IReadOnlyList<CommandEntry> _allCommands = [];
    private Action<CommandEntry>? _fill;
    private string _filter = string.Empty;
    private bool _isAttached;
    private int _generation;

    public ObservableCollection<CommandItemViewModel> Commands { get; } = new();

    public string Filter
    {
        get => _filter;
        set
        {
            if (SetProperty(ref _filter, value)) Refill();
        }
    }

    public bool CanUseCommands
    {
        get => _isAttached;
        private set => SetProperty(ref _isAttached, value);
    }

    /// <summary>真实会话接线：查询一次命令目录；catalog 为 null 时只清空。</summary>
    public void Attach(CommandCatalog? catalog, Action<CommandEntry> fill, CancellationToken cancellationToken = default)
    {
        _fill = fill;
        Apply([]);
        CanUseCommands = catalog is not null;
        if (catalog is not null) _ = QueryAsync(catalog, ++_generation, cancellationToken);
    }

    /// <summary>mock 或未打开会话：没有命令目录。</summary>
    public void Detach()
    {
        _generation++;
        CanUseCommands = false;
        Apply([]);
    }

    /// <summary>直接呈现一组命令（测试与截图夹具）。</summary>
    public void Apply(IReadOnlyList<CommandEntry> commands)
    {
        _allCommands = commands;
        Refill();
    }

    private async Task QueryAsync(CommandCatalog catalog, int generation, CancellationToken cancellationToken)
    {
        try
        {
            var commands = await catalog.QueryAsync(cancellationToken);
            if (generation == _generation) Apply(commands);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Refill()
    {
        Commands.Clear();
        var filter = _filter.Trim();
        foreach (var command in _allCommands)
        {
            if (filter.Length > 0 &&
                !command.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !command.Invocation.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !(command.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;
            Commands.Add(new CommandItemViewModel(command, _fill));
        }
    }
}

/// <summary>命令/技能行。</summary>
public sealed class CommandItemViewModel : ViewModelBase
{
    public CommandItemViewModel(CommandEntry entry, Action<CommandEntry>? fill)
    {
        Entry = entry;
        Invocation = entry.Invocation;
        Description = entry.Description ?? string.Empty;
        SourceBadgeText = entry.Source switch
        {
            "extension" => "扩展",
            "prompt" => "提示词",
            "skill" => "技能",
            _ => entry.Source,
        };
        if (fill is not null) FillCommand = new RelayCommand(() => fill(entry));
    }

    public CommandEntry Entry { get; }
    public string Invocation { get; }
    public string Description { get; }
    public string SourceBadgeText { get; }
    public IRelayCommand? FillCommand { get; }
}
