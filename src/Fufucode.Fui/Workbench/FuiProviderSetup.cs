using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal enum FuiProviderStep
{
    Address,
    Protocol,
    Credential,
    Model,
    Confirm
}

internal sealed record FuiProviderPreset(
    string Id,
    string Label,
    string Api,
    string BaseUrl,
    string ApiKeyEnvironmentVariable,
    string Detail)
{
    internal static readonly FuiProviderPreset Custom = new(
        "custom", "自定义端点", "", "", "", "粘贴 Base URL 或完整 /chat/completions、/responses、/messages、/v1beta 地址");

    internal static readonly FuiProviderPreset[] Manual =
    [
        new("magpie", "Magpie 网关", ModelApi.OpenAiCompletions,
            "http://127.0.0.1:3425/v1", "MAGPIE_API_KEY", "由 Magpie 路由、账户、配额和实时模型目录接管"),
        new("openai-chat", "OpenAI Chat Completions", ModelApi.OpenAiCompletions,
            "https://api.openai.com/v1", "OPENAI_API_KEY", "POST /v1/chat/completions"),
        new("openai-responses", "OpenAI Responses", ModelApi.OpenAiResponses,
            "https://api.openai.com/v1", "OPENAI_API_KEY", "POST /v1/responses"),
        new("anthropic", "Anthropic Messages", ModelApi.AnthropicMessages,
            "https://api.anthropic.com/v1", "ANTHROPIC_API_KEY", "POST /v1/messages"),
        new("google", "Google Gemini", ModelApi.GoogleGenerativeAi,
            "https://generativelanguage.googleapis.com/v1beta", "GEMINI_API_KEY", "POST /v1beta/models/{model}:streamGenerateContent"),
        Custom
    ];

    internal static FuiProviderPreset? Find(string id)
    {
        var preset = Manual.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (preset is not null) return preset;
        return id.ToLowerInvariant() switch
        {
            "custom-chat" => Custom with
            {
                Id = "custom-chat", Label = "自定义 · Chat Completions", Api = ModelApi.OpenAiCompletions
            },
            "custom-responses" => Custom with
            {
                Id = "custom-responses", Label = "自定义 · Responses", Api = ModelApi.OpenAiResponses
            },
            "custom-anthropic" => Custom with
            {
                Id = "custom-anthropic", Label = "自定义 · Anthropic Messages", Api = ModelApi.AnthropicMessages
            },
            "custom-gemini" => Custom with
            {
                Id = "custom-gemini", Label = "自定义 · Google Gemini", Api = ModelApi.GoogleGenerativeAi
            },
            _ => null
        };
    }
}

internal sealed record FuiProviderEndpoint(
    string BaseUrl,
    string ProviderName,
    string? InferredApi,
    string Inference);

internal sealed record FuiModelDiscovery(
    IReadOnlyList<FuiProviderModel> Models,
    string? Error);

internal sealed record FuiProviderModel(
    string Id,
    string DisplayName,
    long? ContextWindow = null,
    IReadOnlyList<string>? ReasoningLevels = null,
    bool? SupportsImages = null,
    string? OwnedBy = null);

internal sealed class FuiProviderSetupState
{
    internal FuiProviderSetupState(FuiProviderPreset preset, string savedDraft, int savedCursor)
    {
        Preset = preset;
        SavedDraft = savedDraft;
        SavedCursor = savedCursor;
        Api = preset.Api;
        BaseUrl = preset.BaseUrl;
        EnvironmentVariable = preset.ApiKeyEnvironmentVariable;
    }

    internal FuiProviderPreset Preset { get; }
    internal string SavedDraft { get; }
    internal int SavedCursor { get; }
    internal string Api { get; set; }
    internal string BaseUrl { get; set; }
    internal string EnvironmentVariable { get; set; }
    internal string ProviderName { get; set; } = "";
    internal string Inference { get; set; } = "";
    internal string ModelId { get; set; } = "";
    internal string? CatalogIssue { get; set; }
    internal FuiProviderStep Step { get; set; } = FuiProviderStep.Address;
    internal IReadOnlyList<FuiProviderModel> Models { get; set; } = [];
    internal bool SecretStored { get; set; }
}

internal static class FuiProviderSetup
{
    internal const string ApiChoicePrefix = "api:";
    internal const string ModelChoicePrefix = "model:";
    internal const string ManualModelChoice = "manual-model";

    private static readonly (string Suffix, string Api)[] OperationSuffixes =
    [
        ("/chat/completions", ModelApi.OpenAiCompletions),
        ("/responses", ModelApi.OpenAiResponses),
        ("/messages", ModelApi.AnthropicMessages)
    ];

    internal static bool TryNormalizeEndpoint(string text, out FuiProviderEndpoint endpoint, out string error)
    {
        endpoint = null!;
        error = "";
        text = text.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            error = "请输入不含空白的 HTTP(S) 地址。";
            return false;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            error = "请输入不含凭据、查询或片段的 HTTP(S) 地址。";
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        string? inferredApi = null;
        var inference = "";
        foreach (var (suffix, api) in OperationSuffixes)
        {
            if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            path = path[..^suffix.Length].TrimEnd('/');
            inferredApi = api;
            inference = $"{suffix} → {ApiLabel(api)}";
            break;
        }
        if (inferredApi is null)
        {
            var modelsIdx = path.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
            if (modelsIdx >= 0 && (path.EndsWith(":generateContent", StringComparison.OrdinalIgnoreCase) ||
                                   path.EndsWith(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)))
            {
                path = path[..modelsIdx].TrimEnd('/');
                inferredApi = ModelApi.GoogleGenerativeAi;
                inference = ":generateContent → " + ApiLabel(ModelApi.GoogleGenerativeAi);
            }
            else if (uri.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) &&
                     !path.EndsWith("/openai", StringComparison.OrdinalIgnoreCase))
            {
                inferredApi = ModelApi.GoogleGenerativeAi;
                inference = uri.Host + " → " + ApiLabel(ModelApi.GoogleGenerativeAi);
            }
        }
        if (inferredApi is null && path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/models".Length].TrimEnd('/');

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Path = path,
            Query = "",
            Fragment = ""
        };
        var baseUrl = builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            error = "地址规范化失败，请检查主机和路径。";
            return false;
        }

        endpoint = new(baseUrl, ProviderNameFor(baseUri), inferredApi,
            inferredApi is null ? "" : "已按完整路径识别协议：" + inference);
        return true;
    }

    internal static string ProviderNameFor(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (uri.IsLoopback && uri.Port == 3425) return "magpie";
        return host switch
        {
            "api.openai.com" => "openai",
            "api.anthropic.com" => "anthropic",
            "generativelanguage.googleapis.com" => "google",
            _ => Sanitize(host.StartsWith("api.", StringComparison.Ordinal) ? host[4..] :
                host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host)
        };
    }

    internal static string EnvironmentNameFor(string providerName)
    {
        if (string.Equals(providerName, "openai", StringComparison.OrdinalIgnoreCase))
            return "OPENAI_API_KEY";
        if (string.Equals(providerName, "anthropic", StringComparison.OrdinalIgnoreCase))
            return "ANTHROPIC_API_KEY";
        if (string.Equals(providerName, "google", StringComparison.OrdinalIgnoreCase))
            return "GEMINI_API_KEY";
        var sanitized = new string(providerName.Select(ch =>
            char.IsAsciiLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_').ToArray()).Trim('_');
        if (sanitized.Length == 0) sanitized = "CUSTOM";
        var value = "FUFUCODE_ENDPOINT_" + sanitized;
        return value.Length <= 64 ? value : value[..64].TrimEnd('_');
    }

    internal static bool IsEnvironmentReference(string text, out string name)
    {
        name = "";
        if (!text.StartsWith("env:", StringComparison.OrdinalIgnoreCase)) return false;
        name = text[4..].Trim();
        return name.Length is > 0 and <= 64 &&
            (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
            name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    }

    internal static IReadOnlyList<FuiChoice> ProtocolChoices(string? suggestedApi)
    {
        suggestedApi = string.IsNullOrWhiteSpace(suggestedApi) ? null : ModelApi.Normalize(suggestedApi);
        var ordered = suggestedApi is null
            ? ModelApi.All
            : ModelApi.All.Where(kind => string.Equals(kind.Id, suggestedApi, StringComparison.OrdinalIgnoreCase))
                .Concat(ModelApi.All.Where(kind => !string.Equals(kind.Id, suggestedApi, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        return ordered.Select(kind => new FuiChoice(
            ApiChoicePrefix + kind.Id,
            kind.DisplayName,
            EndpointHint(kind.Id) +
            (string.Equals(kind.Id, suggestedApi, StringComparison.OrdinalIgnoreCase) ? " · 地址推断" : ""),
            SearchText: kind.Id)).ToArray();
    }

    internal static string? ApiFromChoice(string value) =>
        value.StartsWith(ApiChoicePrefix, StringComparison.Ordinal)
            ? ModelApi.Find(value[ApiChoicePrefix.Length..])?.Id
            : null;

    internal static string? ModelFromChoice(string value) =>
        value.StartsWith(ModelChoicePrefix, StringComparison.Ordinal)
            ? value[ModelChoicePrefix.Length..]
            : null;

    internal static IReadOnlyList<FuiChoice> ModelChoices(
        IReadOnlyList<FuiProviderModel> models,
        string? error)
    {
        var detail = error is null
            ? models.Count == 0 ? "模型目录没有返回模型；任意模型 ID 仍可连接" : "保留任意模型 ID，目录未列出的也可连接"
            : "模型目录不可用：" + error;
        var choices = new List<FuiChoice>(models.Count + 1);
        choices.AddRange(models.Select(model => new FuiChoice(
            ModelChoicePrefix + model.Id,
            ModelLabel(model),
            string.Join(" · ", new[]
            {
                model.Id,
                model.ContextWindow is > 0 ? CompactTokens(model.ContextWindow.Value) + " context" : null,
                model.ReasoningLevels is { Count: > 0 } ? "effort " + string.Join('/', model.ReasoningLevels) : null,
                model.SupportsImages == true ? "图片输入" : null
            }.Where(item => item is not null)),
            SearchText: model.Id)));
        choices.Add(new(ManualModelChoice, "手动输入模型 ID", detail));
        return choices;
    }

    internal static IReadOnlyList<FuiProviderModel> MergeManualModel(
        IReadOnlyList<FuiProviderModel> models,
        string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) ||
            models.Any(model => string.Equals(model.Id, modelId, StringComparison.Ordinal)))
            return models;
        return [new(modelId, modelId), .. models];
    }

    internal static bool ContainsModel(IReadOnlyList<FuiProviderModel> models, string modelId) =>
        models.Any(model => string.Equals(model.Id, modelId, StringComparison.Ordinal));

    internal static string Confirmation(FuiProviderSetupState setup)
    {
        var lines = new List<string>
        {
            "连接确认",
            "协议  " + ApiLabel(setup.Api),
            "地址  " + setup.BaseUrl,
            "凭据  " + (setup.SecretStored
                ? setup.EnvironmentVariable + " · Windows 凭据库"
                : "env:" + setup.EnvironmentVariable),
            "模型  " + setup.ModelId
        };
        if (setup.Models.Count != 0) lines.Add($"目录  {setup.Models.Count} 个模型");
        if (!string.IsNullOrWhiteSpace(setup.CatalogIssue)) lines.Add("目录  " + setup.CatalogIssue);
        if (setup.Models.Count != 0 && !ContainsModel(setup.Models, setup.ModelId))
            lines.Add("提示  模型 ID 不在目录中，将保留手动输入值");
        lines.Add("Enter 连接 · Esc 取消并恢复草稿");
        return string.Join("\n", lines);
    }

    internal static async Task<FuiModelDiscovery> DiscoverModelsAsync(
        string baseUrl,
        string? apiKey,
        string api,
        CancellationToken cancellationToken)
    {
        try
        {
            using var catalog = new ModelCatalogClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var entries = await catalog.ListAsync(baseUrl, apiKey, timeout.Token, api);
            var models = entries.Select(entry => new FuiProviderModel(
                entry.Id,
                entry.DisplayName,
                entry.ContextLength,
                entry.ReasoningEfforts,
                entry.SupportsImages,
                entry.Provider)).ToArray();
            return models.Length == 0
                ? new([], "端点没有返回模型。")
                : new(models, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new([], "模型目录请求超时（8 秒）。");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new([], BoundedMessage(error));
        }
    }

    internal static string BoundedMessage(Exception error) =>
        BoundedMessage(error.GetBaseException().Message);

    internal static string BoundedMessage(string message)
    {
        var value = string.Join(" ", message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value.Length <= 240 ? value : value[..240].TrimEnd() + "…";
    }

    internal static string ModelLabel(FuiProviderModel model)
    {
        var details = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(model.OwnedBy)) details.Add(model.OwnedBy!);
        if (model.ContextWindow is > 0) details.Add(CompactTokens(model.ContextWindow.Value));
        if (model.ReasoningLevels is { Count: > 0 }) details.Add("reasoning " + string.Join('/', model.ReasoningLevels));
        if (model.SupportsImages == true) details.Add("image");
        return details.Count == 0
            ? $"{model.DisplayName} · {model.Id}"
            : $"{model.DisplayName} · {string.Join(" · ", details)}";
    }

    internal static string ApiLabel(string api) => ModelApi.Normalize(api) switch
    {
        ModelApi.OpenAiResponses => "OpenAI Responses",
        ModelApi.AnthropicMessages => "Anthropic Messages",
        ModelApi.GoogleGenerativeAi => "Google Gemini",
        _ => "OpenAI Chat Completions"
    };

    internal static string EndpointHint(string api) => ModelApi.Normalize(api) switch
    {
        ModelApi.OpenAiResponses => "POST /responses",
        ModelApi.AnthropicMessages => "POST /messages",
        ModelApi.GoogleGenerativeAi => "POST /v1beta/models/{model}:streamGenerateContent",
        _ => "POST /chat/completions"
    };

    internal static string CompactTokens(long value) => value switch
    {
        >= 1_000_000 when value % 1_000_000 == 0 => $"{value / 1_000_000}M",
        >= 1_000 when value % 1_000 == 0 => $"{value / 1_000}K",
        _ => value.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };

    private static string Sanitize(string value)
    {
        var output = new string(value.Select(ch =>
            char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-').ToArray()).Trim('-', '.', '_');
        return output.Length == 0 ? "custom" : output[..Math.Min(output.Length, 48)];
    }
}
