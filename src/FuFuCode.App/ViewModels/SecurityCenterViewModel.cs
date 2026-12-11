using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.App.Integration;
using FuFuCode.Core.Security;

namespace FuFuCode.App.ViewModels;

/// <summary>安全中心视图模型；与高级页、FUI、CLI 共享同一个 security.json 与 approval-rules.json 真源。</summary>
public sealed class SecurityCenterViewModel : ObservableObject
{
    private SecurityPolicyStore? _store;
    private SecurityAuditStore? _audit;
    private string? _dataRoot;
    private SecuritySettings _settings = new();
    private string _status = "";
    private bool _hasError;

    public SecuritySettings Settings { get => _settings; private set => SetProperty(ref _settings, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public bool IsAvailable => _store is not null;
    public string? DataRoot => _dataRoot;
    public Action<string>? Navigate { get; set; }
    public Action<string>? OpenFolder { get; set; }

    public void Attach(string? dataRoot, Action<string>? openFolder = null)
    {
        _dataRoot = dataRoot;
        OpenFolder = openFolder;
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            _store = null;
            _audit = null;
            HasError = true;
            Status = "安全策略存储不可用";
        }
        else
        {
            try
            {
                _store = new SecurityPolicyStore(dataRoot);
                _audit = new SecurityAuditStore(dataRoot);
                Settings = _store.Current;
                HasError = false;
                Status = "";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or SecurityPolicyException)
            {
                _store = null;
                _audit = null;
                HasError = true;
                Status = "无法读取安全策略：" + error.Message;
            }
        }
        OnPropertyChanged(nameof(IsAvailable));
    }

    public bool Save(Func<SecuritySettings, SecuritySettings> change)
    {
        if (_store is null) { Fail("安全策略存储不可用"); return false; }
        try
        {
            Settings = _store.Update(change);
            HasError = false;
            Status = "";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or SecurityPolicyException)
        {
            Fail("保存失败：" + error.Message);
            return false;
        }
    }

    /// <summary>仅重置安全中心字段（保留高级页的写入隔离、模型授权与子代理策略）。</summary>
    public bool ResetSecurityRules()
    {
        if (_dataRoot is null) return false;
        try
        {
            _store ??= new SecurityPolicyStore(_dataRoot);
            var defaults = new SecuritySettings();
            Settings = _store.Update(s => s with
            {
                Enabled = defaults.Enabled,
                BehaviorReviewEnabled = defaults.BehaviorReviewEnabled,
                InjectionProtectionEnabled = defaults.InjectionProtectionEnabled,
                SensitiveDataProtectionEnabled = defaults.SensitiveDataProtectionEnabled,
                AuditEnabled = defaults.AuditEnabled,
                RemoteHttpAction = defaults.RemoteHttpAction,
                LocalHttpAction = defaults.LocalHttpAction,
                FileRules = defaults.FileRules,
                CommandRules = defaults.CommandRules,
                NetworkRules = defaults.NetworkRules,
                BlockedPrograms = defaults.BlockedPrograms,
                ReviewInstructions = defaults.ReviewInstructions,
                SecretRules = defaults.SecretRules
            });
            _audit ??= new SecurityAuditStore(_dataRoot);
            HasError = false;
            Status = "";
            OnPropertyChanged(nameof(IsAvailable));
            return true;
        }
        catch (Exception error) { Fail("恢复默认失败：" + error.Message); return false; }
    }

    public bool Reset()
    {
        if (_dataRoot is null) return false;
        try
        {
            _store ??= new SecurityPolicyStore(_dataRoot);
            Settings = _store.Update(_ => new SecuritySettings());
            _audit ??= new SecurityAuditStore(_dataRoot);
            HasError = false;
            Status = "";
            OnPropertyChanged(nameof(IsAvailable));
            return true;
        }
        catch (Exception error) { Fail("恢复默认失败：" + error.Message); return false; }
    }

    public bool LoadSensitiveFilePresets() => Save(s =>
    {
        var existing = new HashSet<string>(s.FileRules.Select(r => r.Pattern), StringComparer.OrdinalIgnoreCase);
        var added = SecuritySettings.SensitiveFileRulePresets.Where(r => !existing.Contains(r.Pattern)).ToArray();
        return added.Length == 0 ? s : s with { FileRules = s.FileRules.Concat(added).ToArray() };
    });

    public IReadOnlyList<ApprovalRuleStore.Rule> ApprovalRules() =>
        string.IsNullOrWhiteSpace(_dataRoot) ? [] : ApprovalPolicy.ListRules(_dataRoot);

    public bool RemoveApprovalRule(string project, string tool)
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return false;
        if (ApprovalPolicy.RemoveRule(project, tool, _dataRoot))
        {
            HasError = false;
            Status = "";
            return true;
        }
        Fail("移除放行规则失败");
        return false;
    }

    public bool ClearApprovalRules()
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return false;
        if (ApprovalPolicy.ClearRules(_dataRoot))
        {
            HasError = false;
            Status = "";
            return true;
        }
        Fail("清空放行表失败");
        return false;
    }

    public void Refresh()
    {
        if (_store is null) return;
        try { Settings = _store.Current; HasError = false; Status = ""; }
        catch (Exception error) { Fail("读取失败：" + error.Message); }
    }

    public IReadOnlyList<string> AuditLines()
    {
        try
        {
            return _audit?.ReadRecent(100).Select(entry =>
                $"{entry.At.ToLocalTime():MM-dd HH:mm:ss}  [{entry.Category}] {entry.Action}  {entry.Summary}").ToArray() ?? [];
        }
        catch (Exception error) { Fail("读取审计失败：" + error.Message); return []; }
    }

    public void ExportAudit(string path)
    {
        try
        {
            if (_audit is null) throw new InvalidOperationException("审计存储不可用");
            _audit.Export(path);
            HasError = false;
            Status = "已导出到 " + path;
        }
        catch (Exception error) { Fail("导出失败：" + error.Message); }
    }

    public void ClearAudit()
    {
        try
        {
            if (_audit is null) throw new InvalidOperationException("审计存储不可用");
            _audit.Clear();
            HasError = false;
            Status = "";
        }
        catch (Exception error) { Fail("清空失败：" + error.Message); }
    }

    public void Complete(string message) { HasError = false; Status = message; }
    public void Fail(string message) { HasError = true; Status = message; }
}
