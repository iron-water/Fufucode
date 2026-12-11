using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.Core;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 网络与端点：代理配置、草稿脏状态追踪与待重启会话通知。</summary>
public sealed partial class SettingsPageViewModel
{
    private sealed record EndpointDraft(string? Provider, string? Url, string? Model, int KeyMode, string? EnvironmentName, int Api = 0);

    private EndpointDraft? _endpointDraftBaseline;
    private bool _hasEndpointKeyDraft;
    private bool _suppressDraftTracking;

    [ObservableProperty] private string _proxySummary = "未设置";
    [ObservableProperty] private string? _proxyInput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProxyError))]
    private string? _proxyError;

    public bool HasProxyError => ProxyError is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRestartNotice))]
    private string? _restartNoticeText;

    public bool HasRestartNotice => RestartNoticeText is not null;

    public bool HasProxyDraft => _context is not null && NormalizeDraft(ProxyInput) != _context.Store.Current.ProxyUrl;
    public bool HasEndpointDraft => _hasEndpointKeyDraft || (_endpointDraftBaseline is not null && CaptureEndpointDraft() != _endpointDraftBaseline);
    public bool HasUnsavedChanges => HasProxyDraft || HasEndpointDraft;
    public string UnsavedChangesText => string.Join("、", new[] { HasProxyDraft ? "代理草稿" : null, HasEndpointDraft ? "端点草稿" : null }.Where(x => x is not null));
    public bool ShowDraftBanner =>
        (IsModelsCategory && HasEndpointDraft) || (SelectedCategory?.Id == "network" && HasProxyDraft);

    partial void OnProxyInputChanged(string? value) => NotifyDraftState();

    public void SetEndpointKeyDraftPresence(bool hasDraft)
    {
        _hasEndpointKeyDraft = hasDraft;
        NotifyDraftState();
    }

    private static string? NormalizeDraft(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private EndpointDraft CaptureEndpointDraft() => new(
        NormalizeDraft(EndpointProviderName),
        NormalizeDraft(EndpointBaseUrl),
        NormalizeDraft(EndpointModelId),
        EndpointKeyModeIndex,
        NormalizeDraft(EndpointEnvName),
        EndpointApiIndex);

    private void NotifyDraftState()
    {
        if (_suppressDraftTracking) return;
        OnPropertyChanged(nameof(HasProxyDraft));
        OnPropertyChanged(nameof(HasEndpointDraft));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(UnsavedChangesText));
        OnPropertyChanged(nameof(ShowDraftBanner));
    }

    private void AttachNetworkAndProviders(AppSettings current)
    {
        ProxySummary = current.ProxyUrl is { } proxy ? $"已设置（{proxy}）" : "未设置";
        ProxyInput = current.ProxyUrl;
        ProxyError = null;
        EndpointSummary = current.Endpoint is { } ep ? $"{ep.ProviderName}/{ep.ModelId}" : "未设置";
        ResetEndpointDraft();
        HasEndpoint = current.Endpoint is not null;
        LoadProvidersFromSettings(current.Endpoint);
        EndpointError = null;
        EndpointInfo = null;
        UpdateKeyTargetText();
        RestartNoticeText = null;
        NetworkState = SettingSaveState.Unchanged;
        NetworkStateText = null;
    }

    public void DiscardUnsavedChanges()
    {
        _suppressDraftTracking = true;
        ProxyInput = _context?.Store.Current.ProxyUrl;
        ResetEndpointDraft();
        ProxyError = null;
        EndpointError = null;
        _suppressDraftTracking = false;
        DraftsDiscarded?.Invoke(this, EventArgs.Empty);
        NotifyDraftState();
    }

    [RelayCommand]
    private void SaveProxy()
    {
        if (_context is null) return;

        var value = string.IsNullOrWhiteSpace(ProxyInput) ? null : ProxyInput.Trim();
        if (!TryUpdateStore(s => s with { ProxyUrl = value }, out var error))
        {
            ProxyError = $"代理保存失败：{error}";
            NetworkState = SettingSaveState.Failed;
            NetworkStateText = "失败回退 · 已保存的代理未改变";
            NotifyDraftState();
            return;
        }

        ProxyError = null;
        ProxySummary = value is null ? "未设置" : $"已设置（{value}）";
        RestartNoticeText = "代理已保存，重启会话后生效";
        NetworkState = SettingSaveState.RestartRequired;
        NetworkStateText = "已保存 · 等待重启会话";
        NotifyDraftState();
    }

    [RelayCommand]
    private void ClearProxy()
    {
        ProxyInput = null;
        SaveProxy();
    }

    [RelayCommand]
    private async Task RestartNowAsync()
    {
        if (_context?.RestartSession is not { } restart) return;
        try { await restart(); }
        catch (Exception error)
        {
            NetworkState = SettingSaveState.Failed;
            NetworkStateText = "重启失败 · 已保存的配置保留，尚未应用";
            RestartNoticeText = "重启未完成：" + error.GetBaseException().Message;
        }
    }
}
