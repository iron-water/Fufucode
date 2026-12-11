using System.Threading.Channels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui.Tests;

internal static class ProviderSetupTests
{
    internal static async Task RunAsync()
    {
        NormalizeAndInferUrls();
        await ManualProtocolsAsync();
        await ProtocolPickerAsync();
        await EscapeRestoresDraftAsync();
        await MagpiePresetAsync();
    }

    private static void NormalizeAndInferUrls()
    {
        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "https://API.OpenAI.com/v1/chat/completions/", out var chat, out var chatError), chatError);
        Eq("https://api.openai.com/v1", chat.BaseUrl, "chat URL is normalized to its API base");
        Eq(ModelApi.OpenAiCompletions, chat.InferredApi, "chat URL infers Chat Completions");
        Eq("openai", chat.ProviderName, "OpenAI provider id is stable");

        Check(!FuiProviderSetup.TryNormalizeEndpoint(
            "https://gateway.example/openai/v1/responses?trace=1", out _, out var queryError),
            "query strings must not be accepted");
        Check(queryError.Contains("查询", StringComparison.Ordinal), "query strings are rejected with a useful reason");

        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "https://gateway.example/openai/v1/responses", out var responses, out var responsesError), responsesError);
        Eq("https://gateway.example/openai/v1", responses.BaseUrl, "Responses URL keeps the custom API prefix");
        Eq(ModelApi.OpenAiResponses, responses.InferredApi, "Responses URL infers Responses");

        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "https://api.anthropic.com/v1/messages", out var anthropic, out var anthropicError), anthropicError);
        Eq("https://api.anthropic.com/v1", anthropic.BaseUrl, "Anthropic Messages URL normalizes to /v1");
        Eq(ModelApi.AnthropicMessages, anthropic.InferredApi, "Messages URL infers Anthropic Messages");

        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent", out var gemini, out var geminiError), geminiError);
        Eq("https://generativelanguage.googleapis.com/v1beta", gemini.BaseUrl, "Gemini URL normalizes to /v1beta");
        Eq(ModelApi.GoogleGenerativeAi, gemini.InferredApi, "Gemini URL infers Google Gemini");
        Eq("google", gemini.ProviderName, "Google Gemini provider id is stable");

        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "https://gateway.example/v1", out var ambiguous, out var ambiguousError), ambiguousError);
        Check(ambiguous.InferredApi is null && ambiguous.BaseUrl == "https://gateway.example/v1",
            "/v1 remains a valid but ambiguous base URL");
        Check(FuiProviderSetup.TryNormalizeEndpoint(
            "http://127.0.0.1:3425/v1", out var magpie, out var magpieError), magpieError);
        Eq("magpie", magpie.ProviderName, "the default loopback gateway is identified as Magpie");
        Check(FuiProviderSetup.IsEnvironmentReference("env:FUI_TEST_KEY", out var environment) &&
              environment == "FUI_TEST_KEY", "env references are parsed without a secret value");
        Check(!FuiProviderSetup.IsEnvironmentReference("env:BAD-NAME", out _), "invalid environment names are rejected");
        Eq("OPENAI_API_KEY", FuiProviderSetup.EnvironmentNameFor("openai"),
            "the first-party OpenAI preset keeps its standard environment name");
        Eq("ANTHROPIC_API_KEY", FuiProviderSetup.EnvironmentNameFor("anthropic"),
            "the first-party Anthropic preset keeps its standard environment name");
        Eq("GEMINI_API_KEY", FuiProviderSetup.EnvironmentNameFor("google"),
            "the first-party Google Gemini preset keeps its standard environment name");

        var discovered = new[] { new FuiProviderModel("catalog/model", "Catalog") };
        var merged = FuiProviderSetup.MergeManualModel(discovered, "manual/model");
        Check(merged.Count == 2 && merged[0].Id == "manual/model" && merged[1].Id == "catalog/model",
            "a manual model id is retained when the live catalog does not list it");
        var catalogChoices = FuiProviderSetup.ModelChoices(discovered, null);
        Check(catalogChoices[0].Value == "model:catalog/model" &&
              catalogChoices[^1].Value == FuiProviderSetup.ManualModelChoice,
            "a live catalog defaults to real models while manual entry remains available");
    }

    private static async Task ManualProtocolsAsync()
    {
        var state = new ProviderState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ui = new TuiController(new ProviderSession(state), timeout.Token);
        try
        {
            await RunManualAsync(ui, state, "http://127.0.0.1:9/v1/chat/completions",
                ModelApi.OpenAiCompletions, "manual/chat-model");
            await RunManualAsync(ui, state, "http://127.0.0.1:9/v1/responses",
                ModelApi.OpenAiResponses, "manual/responses-model");
            await RunManualAsync(ui, state, "http://127.0.0.1:9/v1/messages",
                ModelApi.AnthropicMessages, "manual/anthropic-model");
            await RunManualAsync(ui, state, "http://127.0.0.1:9/v1beta/models/gemini-2.5-pro:generateContent",
                ModelApi.GoogleGenerativeAi, "manual/gemini-model", "http://127.0.0.1:9/v1beta");
        }
        finally { await ui.FinishAsync(); }
    }

    private static async Task RunManualAsync(TuiController ui, ProviderState state, string url,
        string expectedApi, string modelId, string expectedBaseUrl = "http://127.0.0.1:9/v1")
    {
        state.Endpoint = null;
        Type(ui, "/connect custom");
        Press(ui, ConsoleKey.Enter, ctrl: true);
        Check(ui.View().Status == "连接 · 地址", "custom setup starts at the address step");
        Replace(ui, url);
        Press(ui, ConsoleKey.Enter);
        Check(ui.View().Status == "连接 · 凭据" && ui.View().Draft.StartsWith("env:", StringComparison.Ordinal),
            "a complete operation URL advances to a safe environment reference");

        Replace(ui, "env:FUI_TEST_KEY");
        Press(ui, ConsoleKey.Enter);
        await Until(ui, () => ui.View().Overlay?.Title.Contains("模型目录不可用", StringComparison.Ordinal) == true);
        var fallback = ui.View().Overlay!;
        Eq(FuiProviderSetup.ManualModelChoice, fallback.Items[0].Value, "catalog failure offers manual model entry");
        Check(fallback.Items[0].Detail?.Contains("模型目录不可用", StringComparison.Ordinal) == true,
            "catalog failure keeps the actionable discovery error");

        Press(ui, ConsoleKey.Enter);
        Type(ui, modelId);
        Press(ui, ConsoleKey.Enter);
        var confirmation = string.Join("\n", ui.View().Lines.Where(line => line.Kind == "info").Select(line => line.Text));
        Check(ui.View().Status == "连接 · 确认", "manual model opens a confirmation step");
        Check(confirmation.Contains("协议  " + FuiProviderSetup.ApiLabel(expectedApi), StringComparison.Ordinal) &&
              confirmation.Contains("地址  " + expectedBaseUrl, StringComparison.Ordinal) &&
              confirmation.Contains("凭据  env:FUI_TEST_KEY", StringComparison.Ordinal) &&
              confirmation.Contains("模型  " + modelId, StringComparison.Ordinal),
            "confirmation shows protocol, normalized address, credential and model");

        Press(ui, ConsoleKey.Enter);
        await Until(ui, () => state.Endpoint is not null && !ui.View().Status.Contains("连接模型提供商", StringComparison.Ordinal));
        var endpoint = state.Endpoint!;
        Eq(expectedApi, endpoint.EffectiveApi, "the selected protocol reaches the runtime endpoint");
        Eq(expectedBaseUrl, endpoint.BaseUrl, "the operation path is removed before reconnect");
        Eq("FUI_TEST_KEY", endpoint.ApiKeyEnvironmentVariable, "environment references reach the runtime unchanged");
        Eq(modelId, endpoint.ModelId, "the manual model id survives catalog failure");
        Check(endpoint.AvailableModels.Contains(modelId), "catalog fallback preserves the manual model in the endpoint list");
    }

    private static async Task ProtocolPickerAsync()
    {
        var state = new ProviderState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ui = new TuiController(new ProviderSession(state), timeout.Token);
        try
        {
            Type(ui, "/connect custom");
            Press(ui, ConsoleKey.Enter, ctrl: true);
            Replace(ui, "http://127.0.0.1:9/v1");
            Press(ui, ConsoleKey.Enter);
            await Until(ui, () => ui.View().Overlay?.Title == "模型协议");
            Type(ui, "responses");
            Press(ui, ConsoleKey.Enter);
            Eq("连接 · 凭据", ui.View().Status, "an explicit protocol choice advances the wizard");
            Check(ui.View().Draft.StartsWith("env:", StringComparison.Ordinal), "credential step is safe by default");
            Replace(ui, "env:BAD-NAME");
            Press(ui, ConsoleKey.Enter);
            Check(ui.View().Status == "连接 · 凭据" &&
                  ui.View().Lines.Any(line => line.Kind == "error" && line.Text.Contains("环境变量引用格式无效", StringComparison.Ordinal)),
                "malformed environment references are rejected instead of being saved as secrets");
            Press(ui, ConsoleKey.Escape);
            Eq("", ui.View().Draft, "Esc restores the pre-wizard draft");
        }
        finally { await ui.FinishAsync(); }
    }

    private static async Task EscapeRestoresDraftAsync()
    {
        var state = new ProviderState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ui = new TuiController(new ProviderSession(state), timeout.Token);
        try
        {
            Type(ui, "draft text");
            Press(ui, ConsoleKey.P, ctrl: true);
            await Until(ui, () => ui.View().Overlay?.Title == "命令");
            Type(ui, "connect");
            Press(ui, ConsoleKey.Enter);
            await Until(ui, () => ui.View().Overlay?.Title == "连接模型提供商");
            Type(ui, "openai-chat");
            Press(ui, ConsoleKey.Enter);
            Check(ui.View().Draft == "https://api.openai.com/v1", "preset address is selected for immediate replacement");
            Press(ui, ConsoleKey.Escape);
            Eq("draft text", ui.View().Draft, "Esc restores the original draft after the wizard replaces it");
        }
        finally { await ui.FinishAsync(); }
    }

    private static async Task MagpiePresetAsync()
    {
        var preset = FuiProviderPreset.Find("magpie") ??
                     throw new InvalidOperationException("Magpie preset missing");
        Check(preset is
        {
            BaseUrl: "http://127.0.0.1:3425/v1",
            ApiKeyEnvironmentVariable: "MAGPIE_API_KEY",
            Api: ModelApi.OpenAiCompletions
        }, "Magpie is a built-in gateway preset, not a FUI plugin");
        var state = new ProviderState();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ui = new TuiController(new ProviderSession(state), timeout.Token);
        try
        {
            Type(ui, "/connect magpie");
            Press(ui, ConsoleKey.Enter, ctrl: true);
            Check(ui.View().Status == "连接 · 地址" &&
                  ui.View().Draft == "http://127.0.0.1:3425/v1",
                "Magpie opens the same address, credential and model wizard as other gateways");
            Press(ui, ConsoleKey.Enter);
            Check(ui.View().Status == "连接 · 凭据" &&
                  ui.View().Draft == "env:MAGPIE_API_KEY",
                "the Magpie preset keeps its stable credential slot");
        }
        finally { await ui.FinishAsync(); }
    }

    private static void Replace(TuiController ui, string text)
    {
        Press(ui, ConsoleKey.A, ctrl: true);
        Type(ui, text);
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 30, 60);
    }

    private static void Press(TuiController ui, ConsoleKey key, bool ctrl = false) =>
        ui.Key(new('\0', key, false, false, ctrl), 30, 60);

    private static async Task Until(TuiController ui, Func<bool> condition)
    {
        for (var i = 0; i < 1200; i++)
        {
            ui.Update();
            if (condition()) return;
            await Task.Delay(20);
        }
        var view = ui.View();
        var tail = string.Join(" | ", view.Lines.TakeLast(4).Select(line => line.Kind + ": " + line.Text));
        throw new TimeoutException(
            $"provider flow did not settle; status=[{view.Status}] draft=[{view.Draft}] " +
            $"overlay=[{view.Overlay?.Title ?? "none"}] tail=[{tail}]");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class ProviderState
    {
        public CompatibleEndpoint? Endpoint { get; set; }
    }

    private sealed class ProviderSession(ProviderState state) : ITuiSession, IFuiProviderSession
    {
        public string Project => "C:/provider-fixture";
        public string Id => "provider-session";
        public string? Model => state.Endpoint?.ModelId ?? "model-a";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events { get; } = Channel.CreateUnbounded<TuiEvent>().Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task<ITuiSession> ReconnectWithEndpointAsync(CompatibleEndpoint endpoint, CancellationToken ct)
        {
            state.Endpoint = endpoint;
            return Task.FromResult<ITuiSession>(new ProviderSession(state));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
