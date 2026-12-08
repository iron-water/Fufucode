using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;

namespace Fufucode.Daemon;

/// <summary>
/// 模型、思考级别、执行模式、端点热切换与图片能力。改动都先在内存生效、再确认写入会话文件；
/// 任何一步失败就回滚到改动前，不留下「内存变了、磁盘没变」的会话。
/// </summary>
internal sealed partial class HubSession
{
    internal static readonly string[] ExecutionModes = ["plan", "manual", "auto", "full"];

    private readonly Lock _imageGate = new();
    private readonly Dictionary<string, long> _contextWindows = new(StringComparer.OrdinalIgnoreCase);
    private CompatibleEndpoint? _endpoint;
    private string? _nativeProbeModel;
    private string? _probeModel;
    private Task<bool?>? _probe;
    private DateTimeOffset _probeTime;

    public async Task<IReadOnlyList<HostModel>> ModelsAsync(CancellationToken cancellationToken)
    {
        var response = await Session.Coordinator.QueryAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
        Require(response);
        if (response.Data is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("端点未返回模型目录。");
        var parsed = models.EnumerateArray().Select(row =>
        {
            var id = row.GetProperty("id").GetString() ?? throw new InvalidDataException("端点目录包含无 ID 的模型。");
            var name = row.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString() : null;
            var levels = row.TryGetProperty("reasoningLevels", out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray()
                : [];
            var defaultLevel = row.TryGetProperty("defaultReasoningLevel", out var def) && def.ValueKind == JsonValueKind.String
                ? def.GetString()
                : null;
            long? context = row.TryGetProperty("contextLength", out var length) && length.ValueKind == JsonValueKind.Number &&
                            length.TryGetInt64(out var value) && value > 0
                ? value
                : null;
            return new HostModel(id, name ?? id, levels, context, defaultLevel);
        }).ToArray();
        lock (_imageGate)
            foreach (var model in parsed)
                if (model.ContextLength is { } context) _contextWindows[model.Id] = context;
        RefreshState();
        return parsed;
    }

    public Task<ThinkingLevelAvailability> ThinkingLevelsAsync(CancellationToken cancellationToken) =>
        Session.Coordinator.QueryThinkingLevelsAsync(cancellationToken);

    public void SetMaxIterations(int? maxIterations)
    {
        if (Session.Chat is NativeCSharpChatSession native)
            native.MaxIterations = maxIterations is > 0 ? maxIterations : null;
    }

    /// <summary>换模型，可同时换思考级别；任一步失败就恢复原模型与原级别。</summary>
    public Task SetModelAsync(string model, string? thinking, CancellationToken cancellationToken) =>
        MaintainAsync(async () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(model);
            var isNative = Session.Session.Backend == BackendId.NativeCSharp;
            if (isNative && (await ModelsAsync(cancellationToken).ConfigureAwait(false)).All(m => m.Id != model))
                throw new ArgumentException($"端点目录没有模型：{model}");
            var previousModel = Session.Chat.CurrentModel;
            var previousLevel = (await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).CurrentLevel;
            var (provider, modelId) = ParseBackendModel(isNative, model);
            try
            {
                Require(await Session.Coordinator.SetModelAsync(provider, modelId, cancellationToken).ConfigureAwait(false));
                if (isNative && Session.Chat.CurrentModel != model) throw new InvalidOperationException("FUMO 未确认模型变更。");
                if (thinking is not null) await ApplyThinkingAsync(thinking, cancellationToken).ConfigureAwait(false);
                if (Session.Chat is IExecutionModeSession) await SaveSettingsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(previousModel))
                {
                    var (prevProvider, prevId) = ParseBackendModel(isNative, previousModel);
                    try { await Session.Coordinator.SetModelAsync(prevProvider, prevId, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception e) { _services.Log.Write($"restore model {Info.Id} failed: {e.Message}"); }
                }
                if (!string.IsNullOrWhiteSpace(previousLevel))
                    try { await Session.Coordinator.SetThinkingLevelAsync(previousLevel, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception e) { _services.Log.Write($"restore thinking {Info.Id} failed: {e.Message}"); }
                throw;
            }
        }, cancellationToken);

    private static (string Provider, string ModelId) ParseBackendModel(bool isNative, string model)
    {
        if (isNative) return ("fumo", model);
        var slash = model.IndexOf('/');
        return slash > 0 && slash < model.Length - 1 ? (model[..slash], model[(slash + 1)..]) : (string.Empty, model);
    }

    public Task SetThinkingAsync(string level, CancellationToken cancellationToken) =>
        MaintainAsync(async () =>
        {
            await ApplyThinkingAsync(level, cancellationToken).ConfigureAwait(false);
            await SaveSettingsAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task SetModeAsync(string mode, CancellationToken cancellationToken) =>
        MaintainAsync(async () =>
        {
            mode = mode.Trim().ToLowerInvariant();
            if (!ExecutionModes.Contains(mode)) throw new ArgumentException($"未知执行模式：{mode}");
            if (Session.Chat is not IExecutionModeSession modes) throw new InvalidOperationException("当前会话不支持执行模式。");
            await modes.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
            if (modes.ExecutionMode != mode) throw new InvalidOperationException("FUMO 未确认执行模式变更。");
            await SaveSettingsAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// 新建会话的初始设置，在交给客户端之前完成并落盘。模型必须被接受；思考级别是沿用的默认值，
    /// 新模型不接受时保留会话自己的级别（状态里如实可见）。
    /// </summary>
    public Task ConfigureAsync(string? model, string? thinking, string? mode, CancellationToken cancellationToken,
        int? maxIterations = null, string? restoreCheckpointId = null) =>
        MaintainAsync(async () =>
        {
            if (maxIterations is > 0) SetMaxIterations(maxIterations);
            if (!string.IsNullOrWhiteSpace(restoreCheckpointId) &&
                Session.Chat is NativeCSharpChatSession nativeWithTimeline &&
                nativeWithTimeline.WorkspaceTimeline is { } timeline)
            {
                await timeline.History.RestoreAsync(restoreCheckpointId, cancellationToken).ConfigureAwait(false);
            }
            var changed = false;
            var isNative = Session.Session.Backend == BackendId.NativeCSharp;
            if (!string.IsNullOrWhiteSpace(model) && Session.Chat.CurrentModel != model)
            {
                var (provider, modelId) = ParseBackendModel(isNative, model);
                Require(await Session.Coordinator.SetModelAsync(provider, modelId, cancellationToken).ConfigureAwait(false));
                if (isNative && Session.Chat.CurrentModel != model) throw new InvalidOperationException("FUMO 未确认模型变更。");
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(thinking))
            {
                var level = thinking.Trim().ToLowerInvariant();
                if ((await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).CurrentLevel != level &&
                    (await Session.Coordinator.SetThinkingLevelAsync(level, cancellationToken).ConfigureAwait(false)).Success)
                    changed = true;
            }
            if (Session.Chat is not IExecutionModeSession modes)
            {
                if (mode is not null) throw new InvalidOperationException("当前会话不支持执行模式。");
                return;
            }
            if (mode is not null)
            {
                mode = mode.Trim().ToLowerInvariant();
                if (!ExecutionModes.Contains(mode)) throw new ArgumentException($"未知执行模式：{mode}");
                await modes.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
                if (modes.ExecutionMode != mode) throw new InvalidOperationException("FUMO 未确认执行模式变更。");
            }
            else if (changed) await modes.SetExecutionModeAsync(modes.ExecutionMode, cancellationToken).ConfigureAwait(false);
            if (mode is not null && Session.Session.FilePath is { Length: > 0 } file && !File.Exists(file))
                throw new IOException("未能保存新的会话。");
        }, cancellationToken);

    /// <summary>只允许端点目录为当前模型声明过的级别（未声明时 FUMO 的全部级别都可请求）。</summary>
    private async Task ApplyThinkingAsync(string level, CancellationToken cancellationToken)
    {
        level = level.Trim().ToLowerInvariant();
        var available = await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false);
        var current = (await ModelsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(m => m.Id == Session.Chat.CurrentModel)
            ?? throw new InvalidOperationException("当前模型不在端点目录中，无法核对思考等级。");
        var allowed = available.Levels.Where(l => l == "off" || current.Reasoning.Count == 0 ||
                                                  current.Reasoning.Contains(l, StringComparer.OrdinalIgnoreCase));
        if (!allowed.Contains(level, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"此模型不可选的思考等级：{level}");
        Require(await Session.Coordinator.SetThinkingLevelAsync(level, cancellationToken).ConfigureAwait(false));
        if ((await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).CurrentLevel != level)
            throw new InvalidOperationException("FUMO 未确认思考等级变更。");
    }

    /// <summary>原生会话的模型与级别只在内存里变；借一次同值的模式写入把它们落盘，再读回核对。</summary>
    private async Task SaveSettingsAsync(CancellationToken cancellationToken)
    {
        if (Session.Chat is not IExecutionModeSession modes) throw new InvalidOperationException("无法保存原生会话设置。");
        await modes.SetExecutionModeAsync(modes.ExecutionMode, cancellationToken).ConfigureAwait(false);
        if (Session.Session.FilePath is not { Length: > 0 } file) return;
        await using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var saved = PersistentSessionManager.ParseNativeMessages(input);
        var level = (await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).CurrentLevel;
        if (saved is null || saved.ModelId != Session.Chat.CurrentModel || saved.ThinkingLevel != level)
            throw new IOException("会话设置已在内存变更，但未能确认写入历史文件。");
    }

    /// <summary>换端点：新的模型客户端在会话空闲时热切换，失败恢复原设置。</summary>
    public Task ReconnectAsync(CompatibleEndpoint endpoint, CancellationToken cancellationToken) =>
        MaintainAsync(() => SwapModelClientAsync(endpoint, persistSettings: true, cancellationToken), cancellationToken);

    internal bool NeedsEndpointSync(CompatibleEndpoint configured)
    {
        lock (_imageGate) return _endpoint != configured;
    }

    /// <summary>
    /// 磁盘 settings.json 被外部进程（CLI / Magpie / 其他端）更新后，在会话空闲且无订阅者（或原无端点）时同步模型客户端。
    /// 正在运行或已有活跃订阅者且已配置端点时不打扰，确保并发安全。
    /// </summary>
    internal async Task SyncEndpointIfIdleAsync(CompatibleEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl) || string.IsNullOrWhiteSpace(endpoint.ModelId)) return;
        if (Session.Chat is not NativeCSharpChatSession) return;
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_closed || _workerPending || _activity != SessionActivity.Idle || _queue.Count != 0) return;
                if (_subscribers.Count > 0 && _endpoint is not null) return;
            }
            lock (_imageGate)
                if (_endpoint == endpoint) return;
            using (ReserveIdle())
                await SwapModelClientAsync(endpoint, persistSettings: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _services.Log.Write($"sync endpoint {Info.Id} failed: {e.Message}");
        }
        finally
        {
            _operations.Release();
            RefreshState();
        }
    }

    private async Task SwapModelClientAsync(CompatibleEndpoint endpoint, bool persistSettings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Session.Chat is not NativeCSharpChatSession chat)
            throw new InvalidOperationException("当前会话不是可热切换的 FUMO 原生会话。");
        var settings = _services.Manager.Settings;
        var previous = settings.Current;
        IPureModelClient? client = null;
        try
        {
            var key = await _services.Credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken)
                .ConfigureAwait(false);
            client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, key, endpoint.ModelId);
            if (persistSettings)
                settings.Update(s => s with { Endpoint = endpoint, SelectedModel = endpoint.ModelId });

            async Task<long?> ContextLength(string? requested, CancellationToken token)
            {
                var target = string.IsNullOrWhiteSpace(requested) ? endpoint.ModelId : requested;
                using var catalog = new ModelCatalogClient();
                var entries = await catalog.ListAsync(endpoint.BaseUrl, key, token, endpoint.Api).ConfigureAwait(false);
                return entries.FirstOrDefault(e => string.Equals(e.Id, target, StringComparison.OrdinalIgnoreCase))?.ContextLength;
            }

            await chat.ReplaceModelClientAsync(client, endpoint.ModelId, ContextLength, supportsImages: true, cancellationToken)
                .ConfigureAwait(false);
            client = null;
            lock (_imageGate)
            {
                _endpoint = endpoint;
                _nativeProbeModel = endpoint.ModelId;
                _probeModel = null;
                _probe = null;
                _contextWindows.Clear();
            }
        }
        catch
        {
            (client as IDisposable)?.Dispose();
            if (persistSettings) settings.Update(_ => previous);
            throw;
        }
    }

    /// <summary>工作台操作：串行执行，期间会话不接受新发送。</summary>
    private async Task MaintainAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using (ReserveIdle()) await operation().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
            RefreshState();
        }
    }

    private async Task<T> MaintainAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        T result = default!;
        // 语句体：表达式体的赋值有值，会被重载决议当成 Func<Task<T>> 而递归回本方法。
        await MaintainAsync(async () => { result = await operation().ConfigureAwait(false); }, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    private IDisposable ReserveIdle()
    {
        IDisposable reservation;
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            if (_workerPending || _activity != SessionActivity.Idle || _queue.Count != 0)
                throw new InvalidOperationException("会话仍在运行；请等待结束或先停止。");
            reservation = Session.Coordinator.BeginIdleMaintenance();
            _maintenance++;
        }
        return new Release(() =>
        {
            reservation.Dispose();
            lock (_gate) _maintenance--;
        });
    }

    private void AttachImageHooks(NativeCSharpChatSession native)
    {
        var settings = _services.Manager.Settings.Current;
        _endpoint = settings.Endpoint;
        _nativeProbeModel = string.IsNullOrWhiteSpace(_endpoint?.ModelId) ? settings.SelectedModel : _endpoint.ModelId;
        native.ConfigureImageCapabilityGate(requested => ImagesAllowed(requested ?? Session.Chat.CurrentModel, startProbe: true));
        // 图片转码 / 缩放器（FUI 的 ProjectImage，依赖 SkiaSharp 与 FUI 解码器）还不在宿主里：
        // read_file 仍可读 PNG / JPEG / WebP / GIF，其他格式由内核如实报错。见 fumohost-scope §12.5。
    }

    /// <summary>状态快照里只读已缓存的探测结果，不在切换模型或每次刷新状态时发额外的 /models 请求。</summary>
    private bool ImagesAllowed(string? model) => ImagesAllowed(model, startProbe: false) == true;

    /// <summary>端点声明不支持就是 false；还没探到结果是 null。探测完成后刷新一次状态。</summary>
    private bool? ImagesAllowed(string? model, bool startProbe)
    {
        if (model is not { Length: > 0 } || Session.Chat is not IChatAttachments media) return false;
        Task<bool?>? probe;
        lock (_imageGate)
        {
            if (_endpoint is null) return false;
            probe = startProbe
                ? ProbeLocked(model)
                : _probeModel == model && _probe is { IsFaulted: false, IsCanceled: false } &&
                  DateTimeOffset.UtcNow - _probeTime < TimeSpan.FromMinutes(5)
                    ? _probe
                    : null;
        }
        if (probe is null || !probe.IsCompletedSuccessfully) return null;
        return probe.Result != false && (model != _nativeProbeModel || media.CanSendImages);
    }

    private async Task<(string Model, bool? Declared)> ProbeImagesAsync()
    {
        var model = Session.Chat.CurrentModel ?? throw new InvalidOperationException("未选择模型，不能发送图片。");
        Task<bool?> probe;
        lock (_imageGate)
        {
            if (_endpoint is null) throw new InvalidOperationException("未配置图片输入所需的模型端点。");
            probe = ProbeLocked(model);
        }
        return (model, await probe.WaitAsync(_lifetime.Token).ConfigureAwait(false));
    }

    private void VerifyImagesAllowed(string model, bool? declared)
    {
        if (ImagesAllowed(model, startProbe: false) != true)
            throw new InvalidOperationException(declared == false
                ? $"模型 {model} 不支持图片输入。"
                : $"无法确认模型 {model} 的图片输入能力。");
    }

    private Task<bool?> ProbeLocked(string model)
    {
        if (_probeModel == model && _probe is { IsFaulted: false, IsCanceled: false } &&
            DateTimeOffset.UtcNow - _probeTime < TimeSpan.FromMinutes(5))
            return _probe;
        _probeModel = model;
        _probeTime = DateTimeOffset.UtcNow;
        var endpoint = _endpoint!;
        _probe = ProbeAsync(endpoint, model);
        _probe.ContinueWith(_ => RefreshState(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return _probe;
    }

    private async Task<bool?> ProbeAsync(CompatibleEndpoint endpoint, string model)
    {
        await Task.Yield();
        var key = await _services.Credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, _lifetime.Token).ConfigureAwait(false);
        return await ModelCapabilityProbe.SupportsImageInputAsync(endpoint.BaseUrl, key, model, _lifetime.Token, endpoint.Api)
            .ConfigureAwait(false);
    }

    private long? ContextWindowFor(string? model)
    {
        if (model is null) return null;
        lock (_imageGate) return _contextWindows.TryGetValue(model, out var value) ? value : null;
    }

    private static void Require(RpcResponse response)
    {
        if (!response.Success) throw new InvalidOperationException(response.Error ?? $"FUMO 拒绝了 {response.Command}。");
    }
}
