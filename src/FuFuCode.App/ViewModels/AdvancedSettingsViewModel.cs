using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 高级：FUMO 内核运行参数、写入隔离、模型授权与子代理策略。</summary>
public sealed partial class AdvancedSettingsViewModel : ObservableObject
{
    public sealed record ShellOption(string Id, string Label, bool Installed)
    {
        public override string ToString() => Label;
    }

    public sealed record CheckpointOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private AppSettingsStore? _store;
    private SecurityCenterViewModel? _security;

    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _hasError;

    public IReadOnlyList<ShellOption> ShellOptions { get; private set; } = [];
    public IReadOnlyList<CheckpointOption> CheckpointOptions { get; } =
    [
        new(FumoSettings.CheckpointsAuto, "自动"),
        new(FumoSettings.CheckpointsOn, "开启"),
        new(FumoSettings.CheckpointsOff, "关闭")
    ];

    public void Attach(AppSettingsStore store, SecurityCenterViewModel? security = null)
    {
        if (_security is not null) _security.PropertyChanged -= OnSecurityChanged;
        _store = store;
        _security = security;
        if (_security is not null) _security.PropertyChanged += OnSecurityChanged;
        IsAvailable = true;
        Refresh();
    }

    private void OnSecurityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SecurityCenterViewModel.Settings) or nameof(SecurityCenterViewModel.IsAvailable))
        {
            OnPropertyChanged(nameof(Policy));
            OnPropertyChanged(nameof(IsPolicyAvailable));
        }
    }

    /// <summary>重新探测本机解释器与内核策略。</summary>
    public void Refresh()
    {
        ShellOptions = CommandShells.All
            .Select(kind =>
            {
                var installed = CommandShells.FindExecutable(kind.Id) is not null;
                return new ShellOption(kind.Id, installed ? kind.DisplayName : kind.DisplayName + "（未安装）", installed);
            })
            .ToArray();
        _security?.Refresh();
        OnPropertyChanged(nameof(ShellOptions));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Policy));
        OnPropertyChanged(nameof(IsPolicyAvailable));
        OnPropertyChanged(nameof(EffectiveShellText));
    }

    public FumoSettings Current => _store?.Current.Fumo ?? new FumoSettings();
    public SecuritySettings Policy => _security?.Settings ?? new SecuritySettings();
    public bool IsPolicyAvailable => _security?.IsAvailable == true;

    public string SelectedShellId => Current.Shell ?? CommandShells.DefaultId;
    public string SelectedCheckpointsMode => Current.EffectiveCheckpoints;

    public string EffectiveShellText
    {
        get
        {
            var resolved = CommandShells.Resolve(Current.Shell, out var error);
            if (resolved is null) return error ?? "不可用";
            return resolved.IsFallback
                ? $"{CommandShells.Find(CommandShells.DefaultId)?.DisplayName} 未安装，正在使用 {resolved.Kind.DisplayName} · {resolved.Executable}"
                : resolved.Executable;
        }
    }

    public void SetShell(string id)
    {
        if (string.Equals(id, SelectedShellId, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Shell = CommandShells.Find(id)?.Id ?? id });
    }

    public void SetLoadProfile(bool value) => Save(current => current with { LoadShellProfile = value });

    public void SetCommandTimeout(int seconds) =>
        Save(current => current with { CommandTimeoutSeconds = Math.Clamp(seconds, 1, FumoSettings.MaxCommandTimeoutSeconds) });

    public void SetNativeWebSearch(bool value) => Save(current => current with { NativeWebSearch = value });

    public void SetProjectDocMaxChars(int chars) =>
        Save(current => current with { ProjectDocMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxProjectDocMaxChars) });

    public void SetRulesMaxChars(int chars) =>
        Save(current => current with { RulesMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxRulesMaxChars) });

    public void SetCheckpoints(string mode)
    {
        var normalized = FumoSettings.NormalizeCheckpointsMode(mode);
        if (string.Equals(normalized, SelectedCheckpointsMode, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Checkpoints = normalized });
    }

    public void Reset() => Save(_ => new FumoSettings(), clear: true);

    public bool SavePolicy(Func<SecuritySettings, SecuritySettings> change)
    {
        if (_security is null) return false;
        var ok = _security.Save(change);
        HasError = !ok && _security.HasError;
        Status = HasError ? _security.Status : null;
        OnPropertyChanged(nameof(Policy));
        return ok;
    }

    public bool AddWritableRoot(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { SetError("请输入完整目录路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { SetError("可写目录必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { SetError("路径无效：" + ex.Message); return false; }
        return SavePolicy(s =>
        {
            if (s.WritableRoots.Any(p => string.Equals(p, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                return s;
            return s with { WritableRoots = [.. s.WritableRoots, full] };
        });
    }

    public bool RemoveWritableRoot(string path) => SavePolicy(s =>
        s with { WritableRoots = s.WritableRoots.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToArray() });

    public bool AddProjectModelGrant(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { SetError("请输入项目完整路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { SetError("项目路径必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { SetError("路径无效：" + ex.Message); return false; }
        return SavePolicy(s =>
        {
            var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!map.ContainsKey(full)) map[full] = s.ModelGrants;
            return s with { ProjectModelGrants = map };
        });
    }

    public bool UpdateProjectModelGrant(string projectPath, ModelGrant flag, bool enabled) => SavePolicy(s =>
    {
        var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!map.TryGetValue(projectPath, out var current)) current = s.ModelGrants;
        map[projectPath] = enabled ? current | flag : current & ~flag;
        return s with { ProjectModelGrants = map };
    });

    public bool RemoveProjectModelGrant(string projectPath) => SavePolicy(s =>
    {
        var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        map.Remove(projectPath);
        return s with { ProjectModelGrants = map };
    });

    public bool ResetKernelPolicies() => SavePolicy(s => s with
    {
        WriteIsolation = false,
        DisableIsolationInFullMode = false,
        WritableRoots = [],
        ModelGrants = ModelGrant.Defaults,
        ProjectModelGrants = new Dictionary<string, ModelGrant>(),
        Subagents = new SubagentPolicy()
    });

    private void SetError(string message)
    {
        HasError = true;
        Status = message;
    }

    private void Save(Func<FumoSettings, FumoSettings> change, bool clear = false)
    {
        if (_store is null) return;
        try
        {
            _store.Update(settings =>
            {
                var next = change(settings.Fumo ?? new FumoSettings());
                return settings with { Fumo = clear || next == new FumoSettings() ? null : next };
            });
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            HasError = true;
            Status = "保存失败：" + error.GetBaseException().Message;
        }
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(EffectiveShellText));
    }
}
