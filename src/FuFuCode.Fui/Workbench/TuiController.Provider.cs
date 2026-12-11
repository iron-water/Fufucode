using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private FuiProviderSetupState? _providerSetup;
    private FuiChoice? _pendingModelEffort;
    private string? _previewedEffortModel;
    private string? _previewedEffortLevel;
    private double _lastEffortClickMs = double.NegativeInfinity;
    private string? _lastEffortClickModel;
    private string? _lastEffortClickLevel;
    private const double EffortDoubleClickWindowMs = 650.0;

    private void ClearModelEffortPreview()
    {
        _previewedEffortModel = null;
        _previewedEffortLevel = null;
        _lastEffortClickMs = double.NegativeInfinity;
        _lastEffortClickModel = null;
        _lastEffortClickLevel = null;
    }

    private bool HandleModelEffortDetailClick(string rawEffort, double? timestampMs = null)
    {
        if (_picker is null || _pickerAction != "model" || _picker.Current is not { } model)
            return false;
        var levels = FuiThinkingLevels.OrderWithOff(model.Efforts);
        var effort = FuiThinkingLevels.Normalize(rawEffort);
        if (!levels.Contains(effort, StringComparer.OrdinalIgnoreCase))
            return false;

        var nowMs = timestampMs ?? _clock();
        var isDoubleClick = string.Equals(_lastEffortClickModel, model.Value, StringComparison.Ordinal) &&
            string.Equals(_lastEffortClickLevel, effort, StringComparison.OrdinalIgnoreCase) &&
            nowMs >= _lastEffortClickMs &&
            nowMs - _lastEffortClickMs <= EffortDoubleClickWindowMs;

        if (isDoubleClick)
        {
            ClosePicker();
            ApplyModelAndEffortDirect(model, effort);
            return true;
        }

        _previewedEffortModel = model.Value;
        _previewedEffortLevel = effort;
        _lastEffortClickModel = model.Value;
        _lastEffortClickLevel = effort;
        _lastEffortClickMs = nowMs;
        _status = $"已选 {model.Label} · {FuiThinkingLevels.Format(effort)}（双击或按 Enter 确认）";
        Dirty = true;
        return true;
    }

    private bool CycleModelEffortPreview(int direction)
    {
        if (_picker is null || _pickerAction != "model" || _picker.Current is not { } model)
            return false;
        var levels = FuiThinkingLevels.OrderWithOff(model.Efforts);
        if (levels.Count == 0) return false;
        var current = string.Equals(_previewedEffortModel, model.Value, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(_previewedEffortLevel)
            ? _previewedEffortLevel!
            : string.IsNullOrWhiteSpace(model.CurrentEffort) ? levels[0] : FuiThinkingLevels.Normalize(model.CurrentEffort);
        var idx = -1;
        for (var i = 0; i < levels.Count; i++)
        {
            if (string.Equals(levels[i], current, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0) idx = 0;
        var nextIdx = (idx + Math.Sign(direction) + levels.Count) % levels.Count;
        var nextEffort = levels[nextIdx];
        _previewedEffortModel = model.Value;
        _previewedEffortLevel = nextEffort;
        _lastEffortClickModel = null;
        _lastEffortClickLevel = null;
        _lastEffortClickMs = double.NegativeInfinity;
        _status = $"已选 {model.Label} · {FuiThinkingLevels.Format(nextEffort)}（Enter 确认）";
        Dirty = true;
        return true;
    }

    private void ApplyModelAndEffortDirect(FuiChoice model, string effort)
    {
        _pendingModelEffort = null;
        var normalized = FuiThinkingLevels.Normalize(effort);
        if (_active is not IFuiWorkbenchSession backend)
        {
            Error("当前会话没有模型工作台。");
            return;
        }
        Begin("model-effort", async ct =>
            new Result(Action: await backend.ExecuteAsync("model-effort", model.Value + "\n" + normalized, ct)));
    }

    private void BeginModelEffort(FuiChoice model)
    {
        _pendingModelEffort = model;
        var levels = FuiThinkingLevels.OrderWithOff(model.Efforts);
        var current = string.IsNullOrWhiteSpace(model.CurrentEffort)
            ? levels[0]
            : levels.Contains(model.CurrentEffort, StringComparer.OrdinalIgnoreCase)
                ? FuiThinkingLevels.Normalize(model.CurrentEffort)
                : levels[0];
        var choices = levels.Select(level => new FuiChoice(
            level,
            (level == "off" ? "○ " : "◆ ") + FuiThinkingLevels.Format(level) +
            (string.Equals(level, current, StringComparison.OrdinalIgnoreCase) ? " · 当前" : ""),
            string.Equals(level, current, StringComparison.OrdinalIgnoreCase)
                ? "沿用当前思考等级"
                : level == "off" ? "不请求额外推理" : $"请求 {FuiThinkingLevels.ChineseLabel(level)} ({level}) 推理强度",
            SearchText: level + " " + FuiThinkingLevels.ChineseLabel(level))).ToArray();
        OpenPicker("model-effort", "选择 effort · " + model.Label, choices,
            options: new(PreserveOrder: true, Detail: choice => choice.Detail,
                Footer: "↑↓ 选择 · Enter 应用模型与 effort · Esc 返回草稿"));
    }

    private void ApplyModelEffort(FuiChoice effort)
    {
        var model = _pendingModelEffort;
        if (model is null)
        {
            Error("模型选择已失效，请重新执行 /model。");
            return;
        }
        _pendingModelEffort = null;
        if (_active is not IFuiWorkbenchSession backend)
        {
            Error("当前会话没有模型工作台。");
            return;
        }
        Begin("model-effort", async ct =>
            new Result(Action: await backend.ExecuteAsync("model-effort", model.Value + "\n" + effort.Value, ct)));
    }

    private void Connect(string argument)
    {
        if (_busy || _send is not null || _stop is not null || _reply is not null || _job is not null)
        {
            Error("请在当前回合和工作台操作结束后再切换模型提供商。");
            return;
        }
        if (_providerSetup is not null)
        {
            Error("已有连接向导未完成；按 Esc 取消后再试。");
            return;
        }
        if (!string.IsNullOrWhiteSpace(argument))
        {
            if (argument.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                BeginProviderPreset(FuiProviderPreset.Custom);
                _composer.Replace(argument);
                _composer.SelectAll();
                return;
            }
            if (FuiProviderPreset.Find(argument) is { } preset)
            {
                BeginProviderPreset(preset);
                return;
            }
            Error($"未知提供商：{argument}。可用：{string.Join("、", FuiProviderPreset.Manual.Select(item => item.Id))} 或直接粘贴 HTTP(S) 地址。");
            return;
        }

        var choices = FuiProviderPreset.Manual.Select(preset => new FuiChoice(
            preset.Id,
            (preset.Id == "magpie" ? "◆ " : "") + preset.Label +
            (preset.Api.Length == 0 ? " · 自动识别协议" : " · " + FuiProviderSetup.ApiLabel(preset.Api)),
            preset.Detail)).ToArray();
        OpenPicker("connect", "连接模型提供商", choices,
            options: new(PreserveOrder: true, Detail: choice => choice.Detail,
                Footer: "Enter 配置 · Esc 关闭 · 支持 /v1 与完整操作地址"));
    }

    private void ConnectChoice(FuiChoice choice)
    {
        if (_providerSetup is { } setup)
        {
            if (setup.Step == FuiProviderStep.Protocol)
            {
                var api = FuiProviderSetup.ApiFromChoice(choice.Value);
                if (api is null)
                {
                    Error("该协议选项已失效，请重新选择。");
                    return;
                }
                setup.Api = api;
                BeginProviderCredential(setup);
                return;
            }
            if (setup.Step == FuiProviderStep.Model)
            {
                if (choice.Value == FuiProviderSetup.ManualModelChoice)
                {
                    setup.CatalogIssue = setup.Models.Count == 0
                        ? choice.Detail ?? "模型目录未返回模型。"
                        : null;
                    setup.Step = FuiProviderStep.Model;
                    _status = "连接 · 模型";
                    _composer.Clear();
                    Info($"{FuiProviderSetup.ApiLabel(setup.Api)} · {setup.BaseUrl}\n" +
                         "输入模型 ID；目录不可用或未列出时仍会保留该值。");
                    Dirty = true;
                    return;
                }
                if (FuiProviderSetup.ModelFromChoice(choice.Value) is { Length: > 0 } modelId)
                {
                    setup.ModelId = modelId;
                    BeginProviderConfirm(setup);
                    return;
                }
                Error("该模型选项已失效，请重新读取目录或手动输入模型 ID。");
                return;
            }
        }

        if (FuiProviderPreset.Find(choice.Value) is { } preset)
        {
            BeginProviderPreset(preset);
            return;
        }
        Error("该提供商选项已失效。");
    }

    private void BeginProviderPreset(FuiProviderPreset preset)
    {
        _providerSetup = new FuiProviderSetupState(preset, _composer.Text, _composer.Cursor);
        _status = "连接 · 地址";
        Info($"连接 {preset.Label}\n粘贴 Base URL 或完整 /chat/completions、/responses、/messages 地址；Enter 继续，Esc 恢复草稿。");
        _composer.Replace(preset.BaseUrl);
        if (preset.BaseUrl.Length != 0) _composer.SelectAll();
        Dirty = true;
    }

    private void SubmitProviderSetup(string text)
    {
        if (_providerSetup is not { } setup) return;
        switch (setup.Step)
        {
            case FuiProviderStep.Address:
                SubmitProviderAddress(setup, text);
                return;

            case FuiProviderStep.Protocol:
                OpenProviderProtocolPicker(setup, setup.Api);
                return;

            case FuiProviderStep.Credential:
                SubmitProviderCredential(setup, text);
                return;

            case FuiProviderStep.Model:
                SubmitProviderModel(setup, text);
                return;

            case FuiProviderStep.Confirm:
                ApplyManualProvider(setup);
                return;
        }
    }

    private void SubmitProviderAddress(FuiProviderSetupState setup, string text)
    {
        if (!FuiProviderSetup.TryNormalizeEndpoint(text, out var endpoint, out var error))
        {
            Error(error + " 地址未改变。");
            return;
        }

        setup.BaseUrl = endpoint.BaseUrl;
        setup.ProviderName = endpoint.ProviderName;
        setup.EnvironmentVariable = string.IsNullOrWhiteSpace(setup.Preset.ApiKeyEnvironmentVariable)
            ? FuiProviderSetup.EnvironmentNameFor(setup.ProviderName)
            : setup.Preset.ApiKeyEnvironmentVariable;
        setup.Inference = endpoint.Inference;

        if (endpoint.InferredApi is { } inferred)
        {
            if (setup.Preset.Api.Length == 0)
            {
                setup.Api = inferred;
                BeginProviderCredential(setup);
                return;
            }
            if (!string.Equals(setup.Preset.Api, inferred, StringComparison.OrdinalIgnoreCase))
            {
                OpenProviderProtocolPicker(setup, inferred);
                return;
            }
            setup.Api = inferred;
            BeginProviderCredential(setup);
            return;
        }

        if (setup.Preset.Api.Length == 0)
        {
            OpenProviderProtocolPicker(setup, null);
            return;
        }
        setup.Api = setup.Preset.Api;
        BeginProviderCredential(setup);
    }

    private void OpenProviderProtocolPicker(FuiProviderSetupState setup, string? suggestedApi)
    {
        if (!string.IsNullOrWhiteSpace(suggestedApi)) setup.Api = ModelApi.Normalize(suggestedApi);
        setup.Step = FuiProviderStep.Protocol;
        _status = "连接 · 协议";
        _composer.Clear();
        OpenPicker("connect", "模型协议", FuiProviderSetup.ProtocolChoices(
                string.IsNullOrWhiteSpace(setup.Api) ? null : setup.Api),
            options: new(PreserveOrder: true, Detail: choice => choice.Detail,
                Footer: "Enter 选择协议 · Esc 关闭后按 Enter 重开"));
        Dirty = true;
    }

    private void BeginProviderCredential(FuiProviderSetupState setup)
    {
        if (ModelApi.Find(setup.Api) is null)
        {
            Error("协议无效，请重新选择。");
            OpenProviderProtocolPicker(setup, null);
            return;
        }
        setup.Step = FuiProviderStep.Credential;
        _status = "连接 · 凭据";
        var inference = string.IsNullOrWhiteSpace(setup.Inference) ? "" : setup.Inference + "\n";
        Info(inference + $"输入 API Key，或 env:NAME 引用环境变量。Enter 使用 {setup.EnvironmentVariable}；直接粘贴 Key 会写入 Windows 凭据库。");
        _composer.Replace("env:" + setup.EnvironmentVariable);
        _composer.SelectAll();
        Dirty = true;
    }

    private void SubmitProviderCredential(FuiProviderSetupState setup, string text)
    {
        var credential = text.Trim();
        if (credential.Length == 0)
        {
            setup.SecretStored = false;
        }
        else if (FuiProviderSetup.IsEnvironmentReference(credential, out var environmentName))
        {
            setup.EnvironmentVariable = environmentName;
            setup.SecretStored = false;
        }
        else if (credential.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            Error("环境变量引用格式无效。请使用 env:NAME，NAME 只能包含 ASCII 字母、数字和下划线。");
            return;
        }
        else
        {
            if (!OperatingSystem.IsWindows())
            {
                Error("当前平台没有 FUI 凭据库。请输入 env:NAME，由环境变量提供密钥。");
                return;
            }
            try
            {
                var credentials = new WindowsPasswordVaultCredentialResolver();
                credentials.Save(setup.EnvironmentVariable, credential);
                setup.SecretStored = true;
            }
            catch (Exception credentialError)
            {
                Error("API Key 未保存：" + FuiProviderSetup.BoundedMessage(credentialError));
                return;
            }
        }

        BeginProviderModelDiscovery(setup);
    }

    private void BeginProviderModelDiscovery(FuiProviderSetupState setup)
    {
        setup.Step = FuiProviderStep.Model;
        setup.Models = [];
        setup.CatalogIssue = null;
        _status = "连接 · 模型";
        _composer.Clear();
        Info($"读取 {FuiProviderSetup.ApiLabel(setup.Api)} 模型目录：{setup.BaseUrl}");
        var providerName = setup.ProviderName;
        var baseUrl = setup.BaseUrl;
        var api = setup.Api;
        var environmentVariable = setup.EnvironmentVariable;
        Begin("connect", async ct =>
        {
            string? key;
            try
            {
                key = await LocalMagpieCredentialResolver.ResolveForEndpointAsync(
                    providerName, baseUrl, environmentVariable, cancellationToken: ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return ModelDiscoveryResult(baseUrl, api,
                    "凭据读取失败：" + FuiProviderSetup.BoundedMessage(error));
            }

            var discovery = await FuiProviderSetup.DiscoverModelsAsync(baseUrl, key, api, ct);
            return new Result(
                Choices: FuiProviderSetup.ModelChoices(discovery.Models, discovery.Error),
                ProviderModels: discovery.Models,
                Title: discovery.Error is null
                    ? FuiProviderSetup.ApiLabel(api) + " 模型"
                    : "模型目录不可用 · 手动输入",
                Footer: "Enter 使用模型或手动输入 · 输入搜索 · Esc 取消连接");
        }, cancellable: true);
        Dirty = true;
    }

    private static Result ModelDiscoveryResult(string baseUrl, string api, string error) =>
        new(Choices: FuiProviderSetup.ModelChoices([], error),
            Title: "模型目录不可用 · 手动输入",
            Footer: "Enter 手动输入模型 ID · 地址 " + baseUrl + " · " + FuiProviderSetup.ApiLabel(api));

    private void OpenProviderModelPicker(FuiProviderSetupState setup)
    {
        _status = "连接 · 模型";
        OpenPicker("connect", FuiProviderSetup.ApiLabel(setup.Api) + " 模型",
            FuiProviderSetup.ModelChoices(setup.Models, null),
            options: new(PreserveOrder: true, Detail: choice => choice.Detail,
                Footer: "Enter 使用模型 · 输入搜索 · Esc 后按 Enter 返回列表"));
        Dirty = true;
    }

    private void SubmitProviderModel(FuiProviderSetupState setup, string text)
    {
        if (_job is { Id: "connect", Cancellable: true } discovery) discovery.Lifetime.Cancel();
        var modelId = text.Trim();
        if (modelId.Length == 0)
        {
            if (setup.Models.Count != 0)
            {
                OpenProviderModelPicker(setup);
                return;
            }
            Error("模型 ID 不能为空；也可从模型目录选择。");
            return;
        }
        setup.ModelId = modelId;
        setup.CatalogIssue ??= setup.Models.Count == 0 ? "模型目录未返回模型；已保留手动 ID。" : null;
        BeginProviderConfirm(setup);
    }

    private void BeginProviderConfirm(FuiProviderSetupState setup)
    {
        if (string.IsNullOrWhiteSpace(setup.ModelId))
        {
            setup.Step = FuiProviderStep.Model;
            Error("模型 ID 不能为空。");
            return;
        }
        setup.Step = FuiProviderStep.Confirm;
        _status = "连接 · 确认";
        _composer.Clear();
        Info(FuiProviderSetup.Confirmation(setup));
        Dirty = true;
    }

    private void ApplyManualProvider(FuiProviderSetupState setup)
    {
        if (_active is not IFuiProviderSession providerSession)
        {
            Error("当前会话没有模型路由重连入口。");
            return;
        }

        var models = FuiProviderSetup.MergeManualModel(setup.Models, setup.ModelId);
        var endpoint = new CompatibleEndpoint(
            setup.ProviderName,
            setup.BaseUrl,
            setup.ModelId,
            setup.EnvironmentVariable,
            models.Select(model => model.Id).ToArray(),
            setup.Api);
        var catalogIssue = setup.CatalogIssue;
        var notice = $"已连接 {setup.ProviderName} · {FuiProviderSetup.ApiLabel(setup.Api)} · {setup.ModelId}";
        if (!string.IsNullOrWhiteSpace(catalogIssue))
            notice += "\n模型目录：" + catalogIssue;

        _providerSetup = null;
        _composer.Clear();
        Begin("connect", async ct =>
        {
            ITuiSession replacement;
            try
            {
                replacement = await providerSession.ReconnectWithEndpointAsync(endpoint, ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    "连接失败：" + FuiProviderSetup.BoundedMessage(error) +
                    "\n请检查地址、协议、凭据与模型 ID。");
            }
            return new Result(Action: new(notice, replacement));
        });
        Dirty = true;
    }

    private void CancelProviderSetup()
    {
        if (_providerSetup is not { } setup) return;
        if (_job is { Id: "connect", Cancellable: true } discovery) discovery.Lifetime.Cancel();
        _providerSetup = null;
        _composer.Replace(setup.SavedDraft, setup.SavedCursor);
        _status = "就绪";
        Info("模型连接已取消，原草稿已恢复。");
        Dirty = true;
    }
}
