using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession : IFuiSessionTitleSession
{
    public string? SessionTitle => _session.Session.Name;

    public async Task RenameSessionAsync(string title, CancellationToken ct)
    {
        var clean = FuiTerminalTitle.NormalizeSessionTitle(title)
            ?? throw new ArgumentException("会话标题不能为空。");
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _operations.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            await _session.RenameAsync(clean, ct);
        }
        finally { _operations.Release(); }
    }

    public async Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply,
        string? preferredModel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userPrompt)) return null;
        CompatibleEndpoint? endpoint;
        string? activeModel;
        lock (_lifecycle)
        {
            if (_closing) return null;
            endpoint = _imageEndpoint ?? _project.Manager.Settings.Current.Endpoint;
            activeModel = Model;
        }
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.BaseUrl)) return null;
        var targetModel = !string.IsNullOrWhiteSpace(preferredModel)
            ? preferredModel.Trim()
            : !string.IsNullOrWhiteSpace(activeModel)
                ? activeModel
                : endpoint.ModelId;
        if (string.IsNullOrWhiteSpace(targetModel)) return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _workbenchLifetime.Token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        var apiKey = await _project.Credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, timeoutCts.Token)
            .ConfigureAwait(false);
        var client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, apiKey, targetModel);
        try
        {
            var promptSnippet = ClipForTitle(userPrompt, 1200);
            var replySnippet = ClipForTitle(assistantReply, 900);
            var systemMsg = new PureAgentMessage(
                PureAgentRole.System,
                "为以下技术对话总结一个简洁准确的会话标题（概括当前核心主题）。要求：使用与用户相同的语言，4到16个汉字（或2到6个英文词），只输出标题本身，不要引号、标点、编号或解释。");
            var userMsg = new PureAgentMessage(
                PureAgentRole.User,
                string.IsNullOrWhiteSpace(replySnippet)
                    ? $"对话内容：\n{promptSnippet}"
                    : $"用户内容：\n{promptSnippet}\n\n最新助手回复：\n{replySnippet}");
            var request = new PureModelRequest([systemMsg, userMsg], Array.Empty<string>(), ModelId: targetModel);
            var response = await client.GenerateAsync(request, timeoutCts.Token).ConfigureAwait(false);
            return FuiTerminalTitle.NormalizeSessionTitle(response.Text);
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    private static string ClipForTitle(string text, int maxChars)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars];
    }
}
