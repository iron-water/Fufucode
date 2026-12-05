using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession
{
    // Core's native bit follows the model configured on open, even after /model or restoring a different model.
    // Look up the actual model at the endpoint this chat's native HTTP client was constructed with.
    private CompatibleEndpoint? _imageEndpoint;
    private string? _nativeProbeModel;
    private string? _imageModel;
    private Task<bool?>? _imageProbe;
    private DateTimeOffset _imageProbeTime;

    public bool CanSendImages
    {
        get
        {
            lock (_lifecycle)
            {
                if (_closing || _imageEndpoint is null || _session.Chat is not IChatAttachments media ||
                    Model is not { Length: > 0 } model) return false;
                var probe = GetImageProbe(model);
                return probe.IsCompletedSuccessfully && AllowsImages(model, media, probe.Result);
            }
        }
    }

    public async Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0) { await SendAsync(text, cancellationToken); return; }

        string model;
        long revision;
        Task<bool?> probe;
        lock (_lifecycle)
        {
            EnsureIdleForPrompt(cancellationToken);
            if (_imageEndpoint is null || Model is not { Length: > 0 } selected)
                throw new InvalidOperationException("未配置图片输入所需的模型端点或模型。");
            model = selected;
            revision = _turnRevision;
            probe = GetImageProbe(model);
        }
        var declared = await probe.WaitAsync(cancellationToken);
        Task submitted;
        lock (_lifecycle)
        {
            EnsureIdleForPrompt(cancellationToken);
            if (Model != model || revision != _turnRevision) throw new InvalidOperationException("模型或回合已切换；请重新发送。");
            if (_session.Chat is not IChatAttachments media) throw new InvalidOperationException("此 FUMO 会话未提供图片发送接口。");
            if (!AllowsImages(model, media, declared))
                throw new InvalidOperationException(declared == false
                    ? $"模型 {model} 不支持图片输入。"
                    : $"无法确认模型 {model} 的图片输入能力。");
            var displayImages = ToDisplayImages(images);
            submitted = SubmitPrompt(() => media.SendWithImagesAsync(text, images, cancellationToken), displayImages);
        }
        await submitted;
    }

    public async Task SendStructuredAsync(ChatPromptPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Images.Count == 0)
        {
            Task submittedText;
            lock (_lifecycle)
            {
                EnsureIdleForPrompt(cancellationToken);
                submittedText = _session.Chat is IChatAttachments media
                    ? SubmitPrompt(() => media.SendStructuredAsync(payload, cancellationToken), null)
                    : SubmitPrompt(() => _session.Chat.SendAsync(payload.Text, cancellationToken), null);
            }
            await submittedText;
            return;
        }

        string model;
        long revision;
        Task<bool?> probe;
        lock (_lifecycle)
        {
            EnsureIdleForPrompt(cancellationToken);
            if (_imageEndpoint is null || Model is not { Length: > 0 } selected)
                throw new InvalidOperationException("未配置图片输入所需的模型端点或模型。");
            model = selected;
            revision = _turnRevision;
            probe = GetImageProbe(model);
        }
        var declared = await probe.WaitAsync(cancellationToken);
        Task submitted;
        lock (_lifecycle)
        {
            EnsureIdleForPrompt(cancellationToken);
            if (Model != model || revision != _turnRevision) throw new InvalidOperationException("模型或回合已切换；请重新发送。");
            if (_session.Chat is not IChatAttachments media) throw new InvalidOperationException("此 FUMO 会话未提供图片发送接口。");
            if (!AllowsImages(model, media, declared))
                throw new InvalidOperationException(declared == false
                    ? $"模型 {model} 不支持图片输入。"
                    : $"无法确认模型 {model} 的图片输入能力。");
            var displayImages = ToDisplayImages(payload.Images);
            submitted = SubmitPrompt(() => media.SendStructuredAsync(payload, cancellationToken), displayImages);
        }
        await submitted;
    }

    internal void AttachImageHooks()
    {
        if (_session.Chat is not NativeCSharpChatSession native) return;
        native.ConfigureImageCapabilityGate(requested =>
        {
            lock (_lifecycle)
            {
                if (_closing || _imageEndpoint is null || (requested ?? Model) is not { Length: > 0 } model)
                    return null;
                var probe = GetImageProbe(model);
                if (!probe.IsCompletedSuccessfully) return null;
                return AllowsImages(model, native, probe.Result);
            }
        });
        native.ConfigureImageNormalizer((sourceBytes, sourceMime) =>
        {
            ProjectImage.TryInspect(sourceBytes, sourceMime, out var origW, out var origH, out _, out var decoded);
            var (wireBytes, wireMime) = ProjectImage.PrepareModelImage(
                "read_file", sourceBytes, sourceMime, decoded, ProjectFiles.MaxAttachmentBytes);
            ProjectImage.TryInspect(wireBytes, wireMime, out var newW, out var newH, out _, out _);
            var resized = origW > 0 && origH > 0 && newW > 0 && newH > 0 && (origW != newW || origH != newH);
            return (wireBytes, wireMime, newW > 0 ? newW : origW, newH > 0 ? newH : origH,
                resized ? origW : null, resized ? origH : null);
        });
    }

    public Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct) =>
        SubmitBusyWithImagesAsync(steer: true, text, images, ct);

    public Task QueueWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct) =>
        SubmitBusyWithImagesAsync(steer: false, text, images, ct);

    private async Task SubmitBusyWithImagesAsync(bool steer, string text, IReadOnlyList<ChatImage> images, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
        {
            if (steer) await SteerAsync(text, ct);
            else await QueueAsync(text, ct);
            return;
        }

        string model;
        long revision;
        Task<bool?> probe;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (_imageEndpoint is null || Model is not { Length: > 0 } selected)
                throw new InvalidOperationException("未配置图片输入所需的模型端点或模型。");
            model = selected;
            revision = _turnRevision;
            probe = GetImageProbe(model);
        }
        var declared = await probe.WaitAsync(ct);
        Task submitted;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (Model != model || revision != _turnRevision)
                throw new InvalidOperationException("模型或回合已切换；请重新提交。");
            if (_session.Chat is not NativeCSharpChatSession native)
                throw new InvalidOperationException("FUMO 未提供原生排队和插话入口。");
            if (!_workerPending || !_settling.IsCompleted ||
                native.Activity is not (SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying))
                throw new InvalidOperationException("仅能向运行中的会话插话或排队。");
            if (!AllowsImages(model, native, declared))
                throw new InvalidOperationException(declared == false
                    ? $"模型 {model} 不支持图片输入。"
                    : $"无法确认模型 {model} 的图片输入能力。");
            submitted = steer ? native.SteerWithImagesAsync(text, images, ct) : native.SendWithImagesAsync(text, images, ct);
        }
        await submitted;
    }

    private static TuiImage[] ToDisplayImages(IReadOnlyList<ChatImage> images)
    {
        var list = new TuiImage[images.Count];
        for (var i = 0; i < images.Count; i++)
        {
            var img = images[i];
            list[i] = new TuiImage($"图片 {i + 1}", img.MimeType, LoadBytes: () =>
            {
                try { return Convert.FromBase64String(img.Data); }
                catch (FormatException) { return null; }
            }, MaxRows: 12);
        }
        return list;
    }

    private bool AllowsImages(string model, IChatAttachments media, bool? declared) =>
        declared != false && (model != _nativeProbeModel || media.CanSendImages);

    private Task<bool?> GetImageProbe(string model)
    {
        if (_imageModel == model && _imageProbe is { IsFaulted: false, IsCanceled: false } &&
            DateTimeOffset.UtcNow - _imageProbeTime < TimeSpan.FromMinutes(5))
            return _imageProbe;
        _imageModel = model;
        _imageProbeTime = DateTimeOffset.UtcNow;
        return _imageProbe = QueryImageSupportAsync(_project, _imageEndpoint!, model, _workbenchLifetime.Token);
    }

    private static async Task<bool?> QueryImageSupportAsync(FumoProjectRuntime project,
        CompatibleEndpoint endpoint, string model, CancellationToken ct)
    {
        var apiKey = await project.Credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, ct);
        return await ModelCapabilityProbe.SupportsImageInputAsync(endpoint.BaseUrl, apiKey, model, ct, endpoint.Api);
    }
}
