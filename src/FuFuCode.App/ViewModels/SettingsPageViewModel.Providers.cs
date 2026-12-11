using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuFuCode.App.Integration;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 模型与思考 → 提供商：预设选择、端点编辑、模型拉取与保存/移除。</summary>
public sealed partial class SettingsPageViewModel
{
    private const string MagpieBaseUrl = "http://127.0.0.1:3425/v1";
    private const string MagpieProviderName = "magpie";
    private const string MagpieEnvName = "MAGPIE_API_KEY";

    [ObservableProperty] private string _endpointSummary = "未设置";
    [ObservableProperty] private string? _endpointProviderName;
    [ObservableProperty] private string? _endpointBaseUrl;
    [ObservableProperty] private string? _endpointModelId;
    [ObservableProperty] private string? _endpointEnvName;
    [ObservableProperty] private bool _endpointFormOpen;
    [ObservableProperty] private bool _hasEndpoint;

    /// <summary>0=输入 API Key（写凭据管理器） 1=使用已有环境变量。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointKeyModeIsKey))]
    private int _endpointKeyModeIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEndpointError))]
    private string? _endpointError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEndpointInfo))]
    private string? _endpointInfo;

    [ObservableProperty] private string? _endpointKeyTargetText;

    public bool HasEndpointError => EndpointError is not null;
    public bool HasEndpointInfo => EndpointInfo is not null;
    public bool EndpointKeyModeIsKey => EndpointKeyModeIndex == 0;

    public ObservableCollection<EndpointProviderItem> EndpointProviders { get; } = new();
    [ObservableProperty] private string _providerFilter = string.Empty;
    public ObservableCollection<EndpointProviderItem> FilteredEndpointProviders { get; } = new();
    public bool HasFilteredEndpointProviders => FilteredEndpointProviders.Count > 0;
    public bool ShowNoProviderMatch => EndpointProviders.Count > 0 && FilteredEndpointProviders.Count == 0;

    partial void OnProviderFilterChanged(string value) => RebuildFilteredProviders();

    [ObservableProperty] private EndpointProviderItem? _selectedEndpointProvider;
    [ObservableProperty] private bool _isLoadingEndpointModels;
    [ObservableProperty] private string? _endpointModelsError;

    public bool HasSelectedEndpointProvider => SelectedEndpointProvider is not null;
    public bool HasEndpointProviders => EndpointProviders.Count > 0;
    private readonly ObservableCollection<EndpointModelOption> _emptyModels = new();
    public ObservableCollection<EndpointModelOption> AvailableEndpointModels =>
        SelectedEndpointProvider?.Models ?? _emptyModels;
    public bool HasAvailableEndpointModels => SelectedEndpointProvider?.HasModels == true;
    public string EndpointSelectedCountText => SelectedEndpointProvider?.SelectedCountText ?? "已选 0 / 0";

    public string ProviderSummary => EndpointProviders.Count == 0
        ? "未配置"
        : $"{EndpointProviders.Count} 个提供商：" + string.Join("、", EndpointProviders.Select(p => p.DisplayName));

    [ObservableProperty] private string _presetFilter = string.Empty;
    public ObservableCollection<ProviderPreset> FilteredPresets { get; } = new();
    public bool HasFilteredPresets => FilteredPresets.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsApiKeyRequired))]
    [NotifyPropertyChangedFor(nameof(IsBaseUrlEditable))]
    private ProviderPreset? _selectedPreset;

    public bool IsApiKeyRequired => SelectedPreset?.RequiresKey == true;
    public bool IsBaseUrlEditable => SelectedPreset is null || SelectedPreset.Id == "custom";

    partial void OnEndpointProviderNameChanged(string? value) { UpdateKeyTargetText(); NotifyDraftState(); }
    partial void OnEndpointKeyModeIndexChanged(int value) { UpdateKeyTargetText(); NotifyDraftState(); }
    partial void OnEndpointBaseUrlChanged(string? value) => NotifyDraftState();
    partial void OnEndpointModelIdChanged(string? value) => NotifyDraftState();
    partial void OnEndpointEnvNameChanged(string? value) => NotifyDraftState();
    partial void OnPresetFilterChanged(string value) => RebuildFilteredPresets();

    partial void OnEndpointFormOpenChanged(bool value)
    {
        NotifyDraftState();
        OnPropertyChanged(nameof(ShowEndpointForm));
        if (value) _ = LoadEndpointModelsAsync();
    }

    partial void OnSelectedEndpointProviderChanged(EndpointProviderItem? value)
    {
        if (value is not null)
        {
            EndpointProviderName = value.Name;
            EndpointBaseUrl = value.BaseUrl;
            EndpointEnvName = value.ApiKeyEnvironmentVariable;
            EndpointModelId = value.PrimaryModelId();
            EndpointKeyModeIndex = 1;
            EndpointApiIndex = ApiIndex(value.Api);
        }
        NotifyProviderSelectionChanged();
    }

    private void RebuildFilteredProviders()
    {
        var filter = ProviderFilter.Trim();
        FilteredEndpointProviders.Clear();
        foreach (var provider in EndpointProviders)
        {
            if (filter.Length > 0 &&
                !provider.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !provider.BaseUrl.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredEndpointProviders.Add(provider);
        }
        OnPropertyChanged(nameof(HasFilteredEndpointProviders));
        OnPropertyChanged(nameof(ShowNoProviderMatch));
    }

    private void NotifyProviderSelectionChanged()
    {
        OnPropertyChanged(nameof(HasSelectedEndpointProvider));
        OnPropertyChanged(nameof(AvailableEndpointModels));
        OnPropertyChanged(nameof(HasAvailableEndpointModels));
        OnPropertyChanged(nameof(EndpointSelectedCountText));
    }

    private void NotifyModelSelectionChanged()
    {
        SelectedEndpointProvider?.NotifyModelsChanged();
        OnPropertyChanged(nameof(EndpointSelectedCountText));
    }

    private void LoadProvidersFromSettings(CompatibleEndpoint? endpoint)
    {
        EndpointProviders.Clear();
        if (endpoint is not null)
        {
            var provider = new EndpointProviderItem(
                endpoint.ProviderName, endpoint.BaseUrl, endpoint.ApiKeyEnvironmentVariable) { Api = endpoint.Api };
            foreach (var id in endpoint.AvailableModels)
            {
                var option = new EndpointModelOption(id, id,
                    string.Equals(id, endpoint.ModelId, StringComparison.Ordinal) ||
                    endpoint.Models is { Count: > 1 });
                option.SelectionChanged = NotifyModelSelectionChanged;
                provider.Models.Add(option);
            }
            provider.NotifyModelsChanged();
            EndpointProviders.Add(provider);
        }
        RebuildFilteredProviders();
        OnPropertyChanged(nameof(HasEndpointProviders));
        OnPropertyChanged(nameof(ProviderSummary));
    }

    private void ResetEndpointDraft()
    {
        var endpoint = _context?.Store.Current.Endpoint;
        EndpointProviderName = endpoint?.ProviderName ?? MagpieProviderName;
        EndpointBaseUrl = endpoint?.BaseUrl ?? MagpieBaseUrl;
        EndpointModelId = endpoint?.ModelId;
        EndpointKeyModeIndex = 1;
        EndpointEnvName = endpoint?.ApiKeyEnvironmentVariable ?? MagpieEnvName;
        EndpointApiIndex = ApiIndex(endpoint?.Api);
        _hasEndpointKeyDraft = false;
        _endpointDraftBaseline = CaptureEndpointDraft();
    }

    [RelayCommand]
    private void OpenProviderList() => OpenPage("models.providers");

    /// <summary>从「网络与端点」页跳转到提供商配置页。</summary>
    [RelayCommand]
    private void OpenEndpointProviders() => NavigateTo("models.providers");

    [RelayCommand]
    private void ToggleEndpointForm() => EndpointFormOpen = !EndpointFormOpen;

    [RelayCommand]
    private void BeginAddProvider()
    {
        PresetFilter = string.Empty;
        RebuildFilteredPresets();
        OpenPage("models.providers.add");
    }

    private void RebuildFilteredPresets()
    {
        var filter = PresetFilter.Trim();
        FilteredPresets.Clear();
        foreach (var preset in ProviderPreset.All)
        {
            if (filter.Length > 0 &&
                !preset.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !preset.Description.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !preset.BaseUrl.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredPresets.Add(preset);
        }
        OnPropertyChanged(nameof(HasFilteredPresets));
    }

    [RelayCommand]
    private void ChoosePreset(ProviderPreset? preset)
    {
        if (preset is null) return;
        var provider = new EndpointProviderItem(preset.Name, preset.BaseUrl,
            preset.ApiKeyEnvironmentVariable) { Api = preset.Api };
        EndpointProviders.Add(provider);
        RebuildFilteredProviders();
        OnPropertyChanged(nameof(HasEndpointProviders));
        OnPropertyChanged(nameof(ProviderSummary));

        EndpointKeyModeIndex = preset.RequiresKey ? 0 : 1;
        SelectedPreset = preset;
        EnterProviderEditor(provider);
    }

    [RelayCommand]
    private void EditProvider(EndpointProviderItem? provider)
    {
        if (provider is null) return;
        EnterProviderEditor(provider);
    }

    private void EnterProviderEditor(EndpointProviderItem provider)
    {
        SelectedEndpointProvider = provider;
        EndpointError = null;
        EndpointInfo = null;
        OpenPage("models.providers.edit");
        if (!provider.HasModels) _ = LoadEndpointModelsAsync();
    }

    [RelayCommand]
    private void CancelEditProvider()
    {
        if (CurrentPageId == "models.providers.add" && SelectedEndpointProvider is { HasModels: false } empty)
        {
            EndpointProviders.Remove(empty);
            SelectedEndpointProvider = null;
            RebuildFilteredProviders();
            OnPropertyChanged(nameof(HasEndpointProviders));
        }
        SelectedEndpointProvider = null;
        OpenPage("models.providers");
    }

    [RelayCommand]
    private void RemoveProvider(EndpointProviderItem? provider)
    {
        if (provider is null) return;
        EndpointProviders.Remove(provider);
        if (ReferenceEquals(SelectedEndpointProvider, provider)) SelectedEndpointProvider = null;
        RebuildFilteredProviders();
        OnPropertyChanged(nameof(HasEndpointProviders));
        OnPropertyChanged(nameof(ProviderSummary));
        NotifyProviderSelectionChanged();
    }

    [RelayCommand]
    private async Task LoadEndpointModelsAsync()
    {
        if (IsLoadingEndpointModels || SelectedEndpointProvider is not { } provider) return;
        var baseUrl = provider.BaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            EndpointModelsError = "请先填写 Base URL。";
            return;
        }

        IsLoadingEndpointModels = true;
        EndpointModelsError = null;
        try
        {
            using var catalog = new ModelCatalogClient();
            string? apiKey = null;
            if (!string.IsNullOrWhiteSpace(provider.ApiKeyEnvironmentVariable))
            {
                if (_context?.ResolveCredential is { } resolve)
                    apiKey = await resolve(provider.ApiKeyEnvironmentVariable);
                if (string.IsNullOrWhiteSpace(apiKey))
                    apiKey = await LocalMagpieCredentialResolver.ResolveForEndpointAsync(
                        provider.Name, baseUrl, provider.ApiKeyEnvironmentVariable);
            }
            var models = await catalog.ListAsync(baseUrl, apiKey, default, SelectedEndpointApi);

            var previous = provider.Models.ToDictionary(o => o.Id, o => o.IsSelected, StringComparer.Ordinal);
            provider.Models.Clear();
            foreach (var model in models)
            {
                var option = new EndpointModelOption(model.Id, model.DisplayName,
                    previous.TryGetValue(model.Id, out var selected) ? selected : true);
                option.SelectionChanged = NotifyModelSelectionChanged;
                provider.Models.Add(option);
            }
            provider.NotifyModelsChanged();
            NotifyProviderSelectionChanged();

            if (provider.Models.Count == 0)
            {
                EndpointModelsError = "端点返回了空模型列表。";
                return;
            }
            EndpointModelId = provider.PrimaryModelId();
        }
        catch (Exception error)
        {
            provider.Models.Clear();
            provider.NotifyModelsChanged();
            NotifyProviderSelectionChanged();
            EndpointModelsError = "获取模型列表失败：" + error.GetBaseException().Message;
        }
        finally
        {
            IsLoadingEndpointModels = false;
        }
    }

    [RelayCommand]
    private void SelectAllEndpointModels()
    {
        if (SelectedEndpointProvider is not { } provider) return;
        foreach (var option in provider.Models) option.SetSelectedSilently(true);
        provider.NotifyModelsChanged();
        OnPropertyChanged(nameof(EndpointSelectedCountText));
        EndpointModelId = provider.PrimaryModelId();
    }

    [RelayCommand]
    private void ClearEndpointModels()
    {
        if (SelectedEndpointProvider is not { } provider) return;
        foreach (var option in provider.Models) option.SetSelectedSilently(false);
        provider.NotifyModelsChanged();
        OnPropertyChanged(nameof(EndpointSelectedCountText));
    }

    private void UpdateKeyTargetText()
    {
        if (EndpointKeyModeIndex == 0)
        {
            var derived = DeriveEnvName(EndpointProviderName);
            EndpointKeyTargetText = derived is null
                ? "Windows 凭据管理器"
                : $"Windows 凭据管理器（{derived}）";
        }
        else
        {
            EndpointKeyTargetText = string.IsNullOrWhiteSpace(EndpointEnvName)
                ? null
                : $"环境变量 {EndpointEnvName.Trim()}";
        }
    }

    internal static string? DeriveEnvName(string? providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return null;
        var chars = providerName.Trim().ToUpperInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray();
        return "FUFUCODE_" + new string(chars) + "_API_KEY";
    }

    private bool TryValidateEndpointFields(string provider, string baseUrl, string modelId,
        string envName, out string? error)
    {
        if (string.IsNullOrWhiteSpace(provider) ||
            !provider.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            error = "提供方名称只能包含字母、数字、- _ .";
            return false;
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0)
        {
            error = "Base URL 必须是 http/https 绝对地址（不含用户名密码与查询串）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(modelId) && !AvailableEndpointModels.Any(o => o.IsSelected))
        {
            error = "请至少选择一个模型";
            return false;
        }

        if (string.IsNullOrWhiteSpace(envName) ||
            !(char.IsAsciiLetter(envName[0]) || envName[0] == '_') ||
            !envName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            error = "环境变量名不合法（字母或 _ 开头，仅字母/数字/_）";
            return false;
        }

        error = null;
        return true;
    }

    internal async Task SaveEndpointAsync(string? apiKey)
    {
        if (IsEndpointSaving) return;
        IsEndpointSaving = true;
        try { await SaveEndpointCoreAsync(apiKey); }
        finally { IsEndpointSaving = false; }
    }

    private async Task SaveEndpointCoreAsync(string? apiKey)
    {
        if (_context is not { } ctx) return;
        var generation = _attachmentGeneration;

        EndpointError = null;
        EndpointInfo = null;
        NetworkState = SettingSaveState.Failed;
        NetworkStateText = "未保存 · 当前端点配置保持原值";
        if (SelectedEndpointProvider is { } current)
        {
            current.Name = EndpointProviderName?.Trim() ?? current.Name;
            current.BaseUrl = EndpointBaseUrl?.Trim() ?? current.BaseUrl;
            current.Api = SelectedEndpointApi;
            if (EndpointKeyModeIndex == 1 && !string.IsNullOrWhiteSpace(EndpointEnvName))
                current.ApiKeyEnvironmentVariable = EndpointEnvName.Trim();
        }

        var provider = EndpointProviderName?.Trim() ?? string.Empty;
        var baseUrl = EndpointBaseUrl?.Trim() ?? string.Empty;
        var modelId = EndpointModelId?.Trim() ?? string.Empty;
        var envName = EndpointKeyModeIndex == 0
            ? DeriveEnvName(provider) ?? string.Empty
            : EndpointEnvName?.Trim() ?? string.Empty;
        var credentialWritten = false;

        if (!TryValidateEndpointFields(provider, baseUrl, modelId, envName, out var error))
        {
            EndpointError = error;
            return;
        }

        if (EndpointKeyModeIndex == 0)
        {
            if (string.IsNullOrEmpty(apiKey))
            {
                EndpointError = "请输入 API Key";
                return;
            }
            if (ctx.SaveCredential is null)
            {
                EndpointError = "当前环境不支持写入凭据";
                return;
            }
            try
            {
                ctx.SaveCredential(envName, apiKey);
                credentialWritten = true;
            }
            catch (Exception ex)
            {
                EndpointError = "凭据写入失败：" + ex.GetBaseException().Message;
                return;
            }
        }

        var isLoopbackEndpoint = Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpointUri) && endpointUri.IsLoopback;
        if (!isLoopbackEndpoint)
        {
            try
            {
                if (ctx.ResolveCredential is not null && await ctx.ResolveCredential(envName) is null)
                {
                    EndpointError = EndpointKeyModeIndex == 0
                        ? "凭据写入后仍无法解析，未保存端点"
                        : $"环境变量 {envName} 当前不可解析，未保存端点";
                    return;
                }
            }
            catch (Exception resolutionError)
            {
                EndpointError = "凭据解析失败：" + resolutionError.GetBaseException().Message;
                return;
            }
        }

        if (generation != _attachmentGeneration) return;

        var selectedModels = SelectedEndpointProvider?.SelectedModelIds() ?? [];
        var primaryModel = selectedModels.FirstOrDefault() ?? modelId;
        var endpoint = new CompatibleEndpoint(provider, baseUrl,
            primaryModel, envName,
            selectedModels.Length > 0 ? selectedModels : null, SelectedEndpointApi);
        var selectedModel = ctx.UsesEndpointModelIds ? primaryModel : $"{provider}/{primaryModel}";
        if (!TryUpdateStore(s => s with { Endpoint = endpoint, SelectedModel = selectedModel }, out var saveError))
        {
            EndpointError = saveError;
            NetworkStateText = credentialWritten ? "配置保存失败 · 凭据已写入，未做凭据回退" : "失败回退 · 已保存的端点配置未改变";
            return;
        }

        EndpointSummary = $"{provider}/{primaryModel}";
        HasEndpoint = true;
        EndpointInfo = $"已保存：{provider}（{selectedModels.Length} 个模型）";
        RestartNoticeText = "提供商已保存，重启会话后生效";
        OnPropertyChanged(nameof(ProviderSummary));
        NetworkState = SettingSaveState.RestartRequired;
        NetworkStateText = "已保存 · 等待重启会话";
        _hasEndpointKeyDraft = false;
        _endpointDraftBaseline = CaptureEndpointDraft();
        NotifyDraftState();
        SyncModelSelection();
        _ = RefreshModelsAsync();
        SelectedEndpointProvider = null;
        OnPropertyChanged(nameof(ProviderSummary));
        OpenPage("models.providers");
    }

    [RelayCommand]
    private void RemoveEndpoint()
    {
        if (_context is not { } ctx) return;

        EndpointError = null;
        var previous = ctx.Store.Current.Endpoint;
        if (!TryUpdateStore(s => s with
            {
                Endpoint = null,
                SelectedModel = previous is { } ep &&
                    s.SelectedModel == $"{ep.ProviderName}/{ep.ModelId}" ? null : s.SelectedModel,
            }, out var saveError))
        {
            EndpointError = saveError;
            NetworkState = SettingSaveState.Failed;
            NetworkStateText = "失败回退 · 已保存的端点配置未改变";
            return;
        }

        EndpointSummary = "未设置";
        HasEndpoint = false;
        EndpointInfo = "已移除端点";
        RestartNoticeText = "端点已移除，重启会话后生效";
        NetworkState = SettingSaveState.RestartRequired;
        NetworkStateText = "已保存 · 等待重启会话";
        ResetEndpointDraft();
        DraftsDiscarded?.Invoke(this, EventArgs.Empty);
        NotifyDraftState();
        SyncModelSelection();
    }
}
