using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession
{
    public async Task<ITuiSession> ReconnectWithEndpointAsync(CompatibleEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _operations.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var idle = ReserveIdle();
            if (_session.Chat is not NativeCSharpChatSession chat)
                throw new InvalidOperationException("当前会话不是可热切换的 FUMO 原生会话。");
            var previous = _project.Manager.Settings.Current;
            IPureModelClient? client = null;
            try
            {
                var key = OperatingSystem.IsWindows()
                    ? await new WindowsPasswordVaultCredentialResolver()
                        .ResolveAsync(endpoint.ApiKeyEnvironmentVariable, ct)
                    : await new EnvironmentCredentialResolver()
                        .ResolveAsync(endpoint.ApiKeyEnvironmentVariable, ct);
                client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, key, endpoint.ModelId);
                _project.Manager.Settings.Update(settings => settings with
                {
                    Endpoint = endpoint,
                    SelectedModel = endpoint.ModelId
                });
                async Task<long?> ContextLength(string? requestedModel, CancellationToken token)
                {
                    var target = string.IsNullOrWhiteSpace(requestedModel)
                        ? endpoint.ModelId : requestedModel;
                    using var catalog = new ModelCatalogClient();
                    var entries = await catalog.ListAsync(endpoint.BaseUrl, key, token, endpoint.Api)
                        .ConfigureAwait(false);
                    return entries.FirstOrDefault(entry =>
                        string.Equals(entry.Id, target, StringComparison.OrdinalIgnoreCase))?.ContextLength;
                }

                await chat.ReplaceModelClientAsync(client, endpoint.ModelId, ContextLength,
                    supportsImages: true, ct).ConfigureAwait(false);
                client = null;
                _imageEndpoint = endpoint;
                _nativeProbeModel = endpoint.ModelId;
                _imageModel = null;
                _imageProbe = null;
                _imageProbeTime = default;
                _statusContextWindow = -1;
                _statusContextTokens = -1;
                return this;
            }
            catch
            {
                (client as IDisposable)?.Dispose();
                _project.Manager.Settings.Update(_ => previous);
                throw;
            }
        }
        finally { _operations.Release(); }
    }
}
