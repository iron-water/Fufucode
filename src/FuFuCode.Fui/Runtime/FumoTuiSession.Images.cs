using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>图片随消息发给宿主；模型是否接受图片由宿主按端点目录与原生会话能力判定（状态里的 <c>CanSendImages</c>）。</summary>
internal sealed partial class FumoTuiSession
{
    public Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        return images.Count == 0
            ? SendAsync(text, cancellationToken)
            : SubmitAsync(text, HostDelivery.Immediate, images, null, ToDisplayImages(images), cancellationToken);
    }

    public Task SendStructuredAsync(ChatPromptPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Images.Count == 0) return SubmitAsync(payload.Text, HostDelivery.Immediate, null, null, null, cancellationToken);
        var hashes = payload.Parts.Where(p => p.Kind == ChatInputPartKind.Image).Select(p => p.ContentHash).ToArray();
        return SubmitAsync(payload.Text, HostDelivery.Immediate, payload.Images, hashes, ToDisplayImages(payload.Images),
            cancellationToken);
    }

    public Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct) =>
        images.Count == 0 ? SteerAsync(text, ct) : SubmitAsync(text, HostDelivery.Steer, images, null, null, ct);

    public Task QueueWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct) =>
        images.Count == 0 ? QueueAsync(text, ct) : SubmitAsync(text, HostDelivery.FollowUp, images, null, null, ct);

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
}
