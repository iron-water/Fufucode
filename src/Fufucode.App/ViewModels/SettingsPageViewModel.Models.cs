using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fufucode.Core;

namespace Fufucode.App.ViewModels;

/// <summary>设置 → 模型与思考：模型/思考等级应用链路、模型选择器筛选与置顶。</summary>
public sealed partial class SettingsPageViewModel
{
    public sealed record ModelChoice(string? Value, string Label);
    public sealed record ThinkingChoice(string? Value, string Label, bool IsSupported = true);

    private static readonly ThinkingChoice[] FallbackThinkingChoices =
    [
        new(null, "默认"),
        new("off", "off"),
        new("minimal", "minimal"),
        new("low", "low"),
        new("medium", "medium"),
        new("high", "high"),
        new("xhigh", "xhigh"),
        new("max", "max"),
    ];

    private static readonly string[] ThinkingLevelOrder =
        ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "auto"];

    private static readonly string[] BuiltInKeywords =
    [
        "claude", "gpt", "gemini", "glm",
        "deepseek", "grok", "qwen", "free",
        "opus", "sonnet", "flash", "reasoning",
    ];

    private ThinkingChoice[] _thinkingChoices = FallbackThinkingChoices;
    private bool _suppressApply;
    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _thinkingCts;

    [ObservableProperty] private string _currentModelText = "—";
    [ObservableProperty] private string? _confirmedModel;
    partial void OnConfirmedModelChanged(string? value) => RebuildFilteredModels();

    public ObservableCollection<string> ModelRows { get; } = new();
    public ObservableCollection<ModelChoice> ModelChoices { get; } = new();
    public IReadOnlyList<ThinkingChoice> ThinkingChoices => _thinkingChoices;

    [ObservableProperty] private ModelChoice? _selectedModel;
    [ObservableProperty] private ThinkingChoice? _selectedThinking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelsError))]
    private string? _modelsError;

    [ObservableProperty] private bool _isModelsLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasModelsInfo))]
    private string? _modelsInfo;

    public bool HasModelsError => ModelsError is not null;
    public bool HasModelsInfo => ModelsInfo is not null;
    public bool HasModelRows => ModelRows.Count > 0;
    public bool ModelSectionAvailable => !IsMock;

    [ObservableProperty] private string _modelPickerFilter = string.Empty;
    public ObservableCollection<ModelPickerItem> FilteredModelChoices { get; } = new();
    public ObservableCollection<ModelKeywordItem> ModelSearchKeywords { get; } = new();
    public bool HasVisibleKeywords => ModelSearchKeywords.Count > 0;
    public bool HasDismissedKeywords => _context?.Store.Current.DismissedModelKeywords is { Count: > 0 };
    public bool HasFilteredModelChoices => FilteredModelChoices.Count > 0;
    public string ModelPickerSummary =>
        $"{FilteredModelChoices.Count} / {ModelChoices.Count(choice => choice.Value is not null)} 个模型";
    public string ModelPickerProviderLabel => _context?.Store.Current.Endpoint is { } endpoint
        ? $"提供商：{endpoint.ProviderName}"
        : "未配置提供商";

    partial void OnModelPickerFilterChanged(string value) => RebuildFilteredModels();

    private void AttachModelsState(Context context, AppSettings current)
    {
        RepairSelectedModel(current);
        ModelsError = null;
        ModelsInfo = null;
        ModelsState = SettingSaveState.Unchanged;
        ModelsStateText = null;
        IsModelApplying = false;
        SetThinkingChoices(null, current.ThinkingLevel);
        SyncModelSelection();
        CurrentModelText = context.IsMock
            ? "mock 模式无真实模型信息"
            : context.CurrentModel() ?? "未知";
    }

    partial void OnSelectedModelChanged(ModelChoice? value)
    {
        if (_suppressApply || value is null) return;
        _ = ApplyModelAsync(value.Value);
    }

    partial void OnSelectedThinkingChanged(ThinkingChoice? value)
    {
        if (value is { IsSupported: false })
        {
            ModelsError = "当前引擎不支持 " + value.Value + "，未发送或保存此档位";
            return;
        }
        if (_suppressApply || value is null) return;
        _ = ApplyThinkingAsync(value.Value);
    }

    private async Task ApplyModelAsync(string? value)
    {
        if (_context is not { } ctx || IsModelApplying) return;

        ModelsError = null;
        ModelsInfo = null;
        ModelsStateText = null;
        if (ctx.IsTurnActive?.Invoke() == true || value is null || ctx.SetModel is null)
        {
            if (TryUpdateStore(s => s with
                {
                    SelectedModel = value,
                    Endpoint = ctx.UsesEndpointModelIds && value is not null && s.Endpoint is { } endpoint
                        ? endpoint with { ModelId = value } : s.Endpoint,
                }, out var saveError))
            {
                ModelsInfo = value is null
                    ? "已保存：新建会话将使用默认模型"
                    : ctx.SetModel is null && ctx.IsTurnActive?.Invoke() != true
                        ? "已保存，将用于新建会话"
                        : "已保存，将用于新建会话；当前会话未切换";
                ModelsState = SettingSaveState.Saved;
                ModelsStateText = "已保存 · 当前会话未切换";
            }
            else
            {
                ModelsError = saveError;
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = "失败回退 · 沿用已保存的默认模型";
                RevertModelSelection(ctx.Store.Current.SelectedModel);
            }
            return;
        }

        var separator = value.IndexOf('/');
        if (!ctx.UsesEndpointModelIds && (separator <= 0 || separator == value.Length - 1))
        {
            ModelsError = "模型缺少提供方身份，无法切换。";
            ModelsState = SettingSaveState.Failed;
            ModelsStateText = "失败回退 · 当前会话未切换";
            RevertModelSelection(ctx.Store.Current.SelectedModel);
            return;
        }

        var provider = ctx.UsesEndpointModelIds ? ctx.Store.Current.Endpoint?.ProviderName ?? "fumo" : value[..separator];
        var modelId = ctx.UsesEndpointModelIds ? value : value[(separator + 1)..];
        var generation = _attachmentGeneration;
        IsModelApplying = true;
        var previousRuntime = await QueryCurrentModelAsync(ctx) ?? ctx.CurrentModel();
        try
        {
            if (generation != _attachmentGeneration) return;
            var response = await ctx.SetModel(provider, modelId, CancellationToken.None);
            if (generation != _attachmentGeneration) return;
            if (!response.Success)
            {
                ModelsError = response.Error ?? "set_model 失败";
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = "失败回退 · 当前会话未切换";
                RevertModelSelection(ctx.Store.Current.SelectedModel);
                return;
            }

            var applied = ctx.QueryState is null ? ctx.CurrentModel() : await QueryCurrentModelAsync(ctx);
            if (generation != _attachmentGeneration) return;
            if (applied is null || !string.Equals(applied, value, StringComparison.Ordinal))
            {
                ConfirmedModel = applied;
                if (applied is not null)
                {
                    CurrentModelText = applied;
                    ctx.ModelApplied?.Invoke(applied);
                }
                ModelsError = applied is null ? "无法确认当前模型，未保存此次选择。" : $"模型未切换：后端仍在使用 {applied}";
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = "切换未确认 · 默认模型未改写";
                RevertModelSelection(ctx.Store.Current.SelectedModel);
                return;
            }

            if (!TryUpdateStore(s => s with
                {
                    SelectedModel = value,
                    Endpoint = ctx.UsesEndpointModelIds && s.Endpoint is { } endpoint ? endpoint with { ModelId = value } : s.Endpoint,
                }, out var saveError))
            {
                ModelsError = saveError;
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = await RestoreRuntimeModelAsync(ctx, previousRuntime);
                RevertModelSelection(ctx.Store.Current.SelectedModel);
                return;
            }

            CurrentModelText = applied;
            ConfirmedModel = applied;
            ctx.ModelApplied?.Invoke(applied);
            ModelsState = SettingSaveState.Applied;
            ModelsStateText = "已保存 · 当前已应用：" + applied;
        }
        catch (Exception ex)
        {
            if (generation != _attachmentGeneration) return;
            ModelsError = ex.GetBaseException().Message;
            ModelsState = SettingSaveState.Failed;
            ModelsStateText = "应用失败 · 沿用已保存的默认值；运行状态需核对";
            RevertModelSelection(ctx.Store.Current.SelectedModel);
        }
        finally { if (generation == _attachmentGeneration) IsModelApplying = false; }
    }

    private async Task ApplyThinkingAsync(string? level)
    {
        if (_context is not { } ctx) return;

        ModelsError = null;
        ModelsInfo = null;
        ModelsStateText = null;
        if (ctx.IsTurnActive?.Invoke() == true || level is null || ctx.SetThinkingLevel is null)
        {
            if (TryUpdateStore(s => s with { ThinkingLevel = level }, out var saveError))
            {
                ModelsInfo = level is null
                    ? "已保存：新建会话将使用默认思考等级"
                    : ctx.SetThinkingLevel is null && ctx.IsTurnActive?.Invoke() != true
                        ? "已保存，将用于新建会话"
                        : "已保存，将用于新建会话；当前会话未切换";
                ModelsState = SettingSaveState.Saved;
                ModelsStateText = "已保存 · 当前会话未切换";
            }
            else
            {
                ModelsError = saveError;
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = "失败回退 · 沿用已保存的默认思考等级";
                RevertThinkingSelection(ctx.Store.Current.ThinkingLevel);
            }
            return;
        }

        var generation = _attachmentGeneration;
        IsModelApplying = true;
        var previousRuntime = await QueryThinkingLevelAsync(ctx);
        try
        {
            var response = await ctx.SetThinkingLevel(level, CancellationToken.None);
            if (generation != _attachmentGeneration) return;
            if (!response.Success)
            {
                ModelsError = response.Error ?? "set_thinking_level 失败";
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = "失败回退 · 当前会话未切换";
                RevertThinkingSelection(ctx.Store.Current.ThinkingLevel);
                return;
            }

            if (!TryUpdateStore(s => s with { ThinkingLevel = level }, out var saveError))
            {
                ModelsError = saveError;
                ModelsState = SettingSaveState.Failed;
                ModelsStateText = await RestoreThinkingLevelAsync(ctx, previousRuntime);
                RevertThinkingSelection(ctx.Store.Current.ThinkingLevel);
            }
            else
            {
                ModelsState = SettingSaveState.Applied;
                ModelsStateText = "已保存 · 当前已应用";
            }
        }
        catch (Exception ex)
        {
            if (generation != _attachmentGeneration) return;
            ModelsError = ex.GetBaseException().Message;
            ModelsState = SettingSaveState.Failed;
            ModelsStateText = "应用失败 · 沿用已保存的默认值；运行状态需核对";
            RevertThinkingSelection(ctx.Store.Current.ThinkingLevel);
        }
        finally { if (generation == _attachmentGeneration) IsModelApplying = false; }
    }

    private async Task<string> RestoreRuntimeModelAsync(Context ctx, string? previous)
    {
        var generation = _attachmentGeneration;
        ConfirmedModel = null;
        var separator = previous?.IndexOf('/') ?? -1;
        if (previous is null || (!ctx.UsesEndpointModelIds && (separator <= 0 || separator == previous.Length - 1)) || ctx.SetModel is null)
            return "保存失败 · 当前模型已改变，旧运行值不可用，未执行回退";
        try
        {
            var provider = ctx.UsesEndpointModelIds ? ctx.Store.Current.Endpoint?.ProviderName ?? "fumo" : previous[..separator];
            var id = ctx.UsesEndpointModelIds ? previous : previous[(separator + 1)..];
            var restored = await ctx.SetModel(provider, id, CancellationToken.None);
            if (!restored.Success) return "保存失败 · 当前模型已改变，运行值回退失败";
            var actual = await QueryCurrentModelAsync(ctx);
            if (generation != _attachmentGeneration || actual != previous) return "保存失败 · 已请求回退，当前运行值未核实";
            CurrentModelText = actual;
            ConfirmedModel = actual;
            ctx.ModelApplied?.Invoke(actual);
            return "失败回退 · 当前模型已恢复，默认值未改写";
        }
        catch (Exception) { return "保存失败 · 当前模型已改变，运行值回退失败"; }
    }

    private static async Task<string?> QueryThinkingLevelAsync(Context ctx)
    {
        if (ctx.QueryState is null) return null;
        try
        {
            var state = await ctx.QueryState(CancellationToken.None);
            return state.Success && state.Data is { } data ? ReadString(data, "thinkingLevel") : null;
        }
        catch (Exception) { return null; }
    }

    private static async Task<string> RestoreThinkingLevelAsync(Context ctx, string? previous)
    {
        if (previous is null || ctx.SetThinkingLevel is null) return "保存失败 · 思考等级已改变，旧运行值不可用，未执行回退";
        try
        {
            var restored = await ctx.SetThinkingLevel(previous, CancellationToken.None);
            if (!restored.Success) return "保存失败 · 思考等级运行值回退失败";
            return await QueryThinkingLevelAsync(ctx) == previous
                ? "失败回退 · 思考等级已恢复，默认值未改写"
                : "保存失败 · 已请求回退，当前运行值未核实";
        }
        catch (Exception) { return "保存失败 · 思考等级运行值回退失败"; }
    }

    private static async Task<string?> QueryCurrentModelAsync(Context ctx)
    {
        if (ctx.QueryState is null) return null;
        try
        {
            var state = await ctx.QueryState(CancellationToken.None);
            if (!state.Success || state.Data is not { } data ||
                !data.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.Object)
                return null;

            var provider = ReadString(model, "provider");
            var id = ReadString(model, "id");
            return id is null ? null : ctx.UsesEndpointModelIds || provider is null ? id : $"{provider}/{id}";
        }
        catch (Exception) { return null; }
    }

    private void RevertModelSelection(string? saved)
    {
        _suppressApply = true;
        var choice = ModelChoices.FirstOrDefault(c => c.Value == saved);
        if (choice is null && saved is not null)
        {
            choice = new ModelChoice(saved, saved);
            ModelChoices.Add(choice);
        }
        SelectedModel = choice ?? ModelChoices.FirstOrDefault(c => c.Value is null);
        _suppressApply = false;
    }

    private void RevertThinkingSelection(string? saved)
    {
        _suppressApply = true;
        SelectedThinking = ThinkingChoices.FirstOrDefault(c => c.Value == saved) ?? ThinkingChoices[0];
        _suppressApply = false;
    }

    private void SetThinkingChoices(IReadOnlyList<string>? reported, string? selectedValue)
    {
        var choices = new List<ThinkingChoice> { new(null, "默认") };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string value, bool supported)
        {
            if (string.IsNullOrWhiteSpace(value) || !seen.Add(value)) return;
            choices.Add(new ThinkingChoice(value, supported ? value : $"{value}（当前引擎不支持）", supported));
        }

        if (reported is { Count: > 0 })
        {
            foreach (var level in ThinkingLevelOrder)
                if (reported.Contains(level, StringComparer.OrdinalIgnoreCase)) Add(level, true);
            foreach (var level in reported) Add(level, true);
        }
        else
        {
            foreach (var choice in FallbackThinkingChoices)
                if (choice.Value is { } value) Add(value, true);
        }

        if (selectedValue is { Length: > 0 } && !seen.Contains(selectedValue)) Add(selectedValue, false);

        var previous = SelectedThinking?.Value;
        _thinkingChoices = choices.ToArray();
        OnPropertyChanged(nameof(ThinkingChoices));

        _suppressApply = true;
        SelectedThinking = choices.FirstOrDefault(c => c.Value == selectedValue)
            ?? choices.FirstOrDefault(c => c.Value == previous)
            ?? choices[0];
        _suppressApply = false;
    }

    private async Task RefreshThinkingLevelsAsync()
    {
        if (_context is not { QueryThinkingLevels: { } query } ctx) return;

        _thinkingCts?.Cancel();
        _thinkingCts?.Dispose();
        _thinkingCts = new CancellationTokenSource();
        var generation = _attachmentGeneration;
        try
        {
            var availability = await query(_thinkingCts.Token);
            if (generation != _attachmentGeneration) return;
            SetThinkingChoices(availability.Levels, ctx.Store.Current.ThinkingLevel);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (generation == _attachmentGeneration)
                SetThinkingChoices(null, ctx.Store.Current.ThinkingLevel);
        }
    }

    internal void ApplySavedModelIfIdle()
    {
        if (_context is not { } ctx || ctx.IsMock || ctx.SetModel is null) return;
        var saved = ctx.Store.Current.SelectedModel;
        if (saved is null || saved == ctx.CurrentModel() || ctx.IsTurnActive?.Invoke() == true) return;
        _ = ApplyModelAsync(saved);
    }

    private void RepairSelectedModel(AppSettings current)
    {
        if (_context is null || current.Endpoint is not { } endpoint) return;
        var saved = current.SelectedModel;
        if (string.IsNullOrWhiteSpace(saved)) return;

        var models = endpoint.AvailableModels;
        if (models.Count == 0 || models.Contains(saved, StringComparer.Ordinal)) return;

        var prefix = endpoint.ProviderName + "/";
        if (saved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var stripped = saved[prefix.Length..];
            if (models.Contains(stripped, StringComparer.Ordinal))
            {
                TryUpdateStore(s => s with { SelectedModel = stripped }, out _);
                return;
            }
        }

        TryUpdateStore(s => s with { SelectedModel = endpoint.ModelId }, out _);
    }

    private void SyncModelSelection()
    {
        _suppressApply = true;
        var saved = _context?.Store.Current.SelectedModel;
        var choice = ModelChoices.FirstOrDefault(c => c.Value == saved);
        if (choice is null && saved is not null)
        {
            choice = new ModelChoice(saved, saved);
            ModelChoices.Add(choice);
        }
        SelectedModel = choice ?? ModelChoices.FirstOrDefault(c => c.Value is null);
        _suppressApply = false;
    }

    [RelayCommand]
    private async Task RefreshModelsAsync()
    {
        if (_context is not { QueryModels: { } query })
        {
            IsModelsLoading = false;
            return;
        }

        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = new CancellationTokenSource();
        var cancellation = _queryCts.Token;
        var generation = _attachmentGeneration;
        IsModelsLoading = true;
        ModelsError = null;
        try
        {
            var response = await query(cancellation);
            if (generation != _attachmentGeneration || cancellation.IsCancellationRequested) return;
            if (!response.Success || response.Data is not { } data)
            {
                ModelsError = response.Error ?? "get_available_models 未返回数据";
                return;
            }

            ModelRows.Clear();
            ModelChoices.Clear();
            ModelChoices.Add(new ModelChoice(null, "跟随默认"));
            if (data.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in models.EnumerateArray())
                {
                    var provider = ReadString(model, "provider");
                    var id = ReadString(model, "id") ?? ReadString(model, "name");
                    var name = ReadString(model, "name");
                    if (id is null) continue;

                    var value = provider is null ? id : $"{provider}/{id}";
                    var label = value + (name is not null && name != id ? $"（{name}）" : string.Empty);
                    ModelRows.Add(label);
                    ModelChoices.Add(new ModelChoice(value, label));
                }
            }

            RebuildFilteredModels();
            SyncModelSelection();
            ModelsError = ModelRows.Count == 0 ? "模型列表为空或形状不符" : null;
            OnPropertyChanged(nameof(HasModelRows));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == _attachmentGeneration) ModelsError = ex.GetBaseException().Message;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (generation == _attachmentGeneration) IsModelsLoading = false;
        }
    }

    private void RebuildSearchKeywords()
    {
        var dismissed = _context?.Store.Current.DismissedModelKeywords ?? [];
        ModelSearchKeywords.Clear();
        foreach (var keyword in BuiltInKeywords)
        {
            if (dismissed.Contains(keyword, StringComparer.OrdinalIgnoreCase)) continue;
            ModelSearchKeywords.Add(new ModelKeywordItem(keyword, isDismissed: false));
        }
        OnPropertyChanged(nameof(HasVisibleKeywords));
        OnPropertyChanged(nameof(HasDismissedKeywords));
    }

    [RelayCommand]
    private void DismissSearchKeyword(ModelKeywordItem? item)
    {
        if (item is null || _context is not { } ctx) return;
        var dismissed = (ctx.Store.Current.DismissedModelKeywords ?? []).ToList();
        if (!dismissed.Contains(item.Keyword, StringComparer.OrdinalIgnoreCase))
            dismissed.Add(item.Keyword);
        if (TryUpdateStore(s => s with { DismissedModelKeywords = dismissed.ToArray() }, out _))
            RebuildSearchKeywords();
    }

    [RelayCommand]
    private void RestoreSearchKeywords()
    {
        if (_context is null) return;
        if (TryUpdateStore(s => s with { DismissedModelKeywords = null }, out _))
            RebuildSearchKeywords();
    }

    private void RebuildFilteredModels()
    {
        var pinned = _context?.Store.Current.PinnedModels ?? [];
        var filter = ModelPickerFilter.Trim();
        var items = new List<ModelPickerItem>();
        foreach (var choice in ModelChoices)
        {
            if (choice.Value is null) continue;
            if (filter.Length > 0 && choice.Value != ConfirmedModel &&
                !pinned.Contains(choice.Value, StringComparer.Ordinal) &&
                !choice.Label.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !choice.Value.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            items.Add(new ModelPickerItem(choice.Value, choice.Label,
                pinned.Contains(choice.Value, StringComparer.Ordinal)) { IsConfirmed = choice.Value == ConfirmedModel });
        }

        if (!string.IsNullOrWhiteSpace(ConfirmedModel) && !items.Any(item => item.Value == ConfirmedModel))
            items.Add(new ModelPickerItem(ConfirmedModel, ConfirmedModel,
                pinned.Contains(ConfirmedModel, StringComparer.Ordinal)) { IsConfirmed = true });
        FilteredModelChoices.Clear();
        foreach (var item in items
                     .OrderByDescending(item => item.IsPinned)
                     .ThenByDescending(item => item.IsConfirmed)
                     .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase))
            FilteredModelChoices.Add(item);

        OnPropertyChanged(nameof(HasFilteredModelChoices));
        OnPropertyChanged(nameof(ModelPickerSummary));
    }

    [RelayCommand]
    private void ChooseModel(ModelPickerItem? item)
    {
        if (item is null || IsModelApplying) return;
        var choice = ModelChoices.FirstOrDefault(c => string.Equals(c.Value, item.Value, StringComparison.Ordinal));
        if (choice is null) return;
        if (Equals(SelectedModel, choice)) _ = ApplyModelAsync(choice.Value);
        else SelectedModel = choice;
    }

    [RelayCommand]
    private void ApplySearchKeyword(string? keyword) =>
        ModelPickerFilter = string.IsNullOrWhiteSpace(keyword) ? string.Empty : keyword;

    [RelayCommand]
    private void ToggleModelPin(ModelPickerItem? item)
    {
        if (item is null || _context is not { } ctx) return;
        var current = (ctx.Store.Current.PinnedModels ?? []).ToList();
        var index = current.FindIndex(value => string.Equals(value, item.Value, StringComparison.Ordinal));
        if (index >= 0) current.RemoveAt(index);
        else current.Insert(0, item.Value);

        if (TryUpdateStore(s => s with { PinnedModels = current.ToArray() }, out var error))
        {
            EndpointError = null;
            RebuildFilteredModels();
        }
        else
        {
            EndpointError = "置顶保存失败：" + error;
        }
    }
}
