using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;
using Fufucode.Core.Reading;

namespace Fufucode.Daemon;

/// <summary>
/// 发送、停止与队列。回合不绑任何连接的取消令牌：只随显式停止或宿主退出结束。
/// 立即发送要求会话空闲；插话与后续消息要求有回合在跑，避免一条插话在回合交接时悄悄变成后续消息。
/// </summary>
internal sealed partial class HubSession
{
    public async Task SendAsync(string client, HostSendArgs args)
    {
        var images = args.Images ?? [];
        if (string.IsNullOrWhiteSpace(args.Text) && images.Count == 0) throw new ArgumentException("消息不能为空。");
        if (images.Any(image => !ImageFormats.IsNativeModelMime(image.MimeType)))
        {
            (images, var hashes) = NormalizeImages(images, args.ImageHashes);
            args = args with { Images = images, ImageHashes = hashes };
        }
        long? expectedRevision = null;
        (string Model, bool? Declared)? probedImages = null;
        if (images.Count > 0)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                expectedRevision = _turnRevision;
            }
            probedImages = await ProbeImagesAsync().ConfigureAwait(false);
        }
        // 刚落定的回合还没放手时，先等它，免得立即发送被误判为忙。
        IDisposable? acquiredSlot = null;
        if (args.Delivery == HostDelivery.Immediate)
        {
            await _settling.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                RequireIdleLocked();
            }
            acquiredSlot = await _services.Resources.AcquireTurnSlotAsync(_lifetime.Token).ConfigureAwait(false);
        }

        Task submitted;
        Origin origin;
        try
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                if (expectedRevision is { } expected &&
                    (_turnRevision != expected || (probedImages is { } p && Session.Chat.CurrentModel != p.Model)))
                    throw new InvalidOperationException("模型或回合已切换；请重新发送。");
                if (probedImages is { } checkedImages)
                    VerifyImagesAllowed(checkedImages.Model, checkedImages.Declared);
                if (args.Delivery == HostDelivery.Immediate) RequireIdleLocked();
                else RequireRunningLocked();
                _turnRevision++;
                origin = new(client, args.Text.Trim(), args.Delivery);
                _origins.Add(origin);
                var wasPending = _workerPending;
                _workerPending = true;
                try { submitted = Submit(args, images); }
                catch
                {
                    _origins.Remove(origin);
                    _workerPending = wasPending;
                    throw;
                }
                if (acquiredSlot is not null)
                {
                    ReplaceTurnSlot(acquiredSlot);
                    acquiredSlot = null;
                }
            }
        }
        catch
        {
            acquiredSlot?.Dispose();
            throw;
        }
        try { await submitted.ConfigureAwait(false); }
        catch
        {
            var released = false;
            lock (_gate)
            {
                _origins.Remove(origin);
                if (_activity == SessionActivity.Idle && _queue.Count == 0)
                {
                    _workerPending = false;
                    released = true;
                }
            }
            if (released) ReleaseTurnSlot();
            RefreshState();
            throw;
        }
        try
        {
            var metadata = _services.Manager.Metadata;
            SessionPresence.MarkEstablished(metadata, Info.Id);
            metadata.TouchSession(Info.Id);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        Publish(HostProtocol.Frames.Sent, HostProtocol.ToElement(new HostSent(client, args.Text, args.Delivery, images.Count)));
        RefreshState();
    }

    /// <summary>
    /// 附件图片里模型不收的格式（BMP、TIFF、HEIC 等）在宿主转成 PNG，超限的顺带缩小；
    /// 原生格式原样不动，保住客户端算好的内容哈希。转过的图没有客户端哈希。
    /// </summary>
    internal static (IReadOnlyList<ChatImage> Images, IReadOnlyList<string?>? Hashes) NormalizeImages(
        IReadOnlyList<ChatImage> images, IReadOnlyList<string?>? hashes)
    {
        var result = images.ToArray();
        var resultHashes = hashes?.ToArray();
        for (var i = 0; i < result.Length; i++)
        {
            if (ImageFormats.IsNativeModelMime(result[i].MimeType)) continue;
            try
            {
                var normalized = Fufucode.Imaging.ModelImage.Normalize(Convert.FromBase64String(result[i].Data), result[i].MimeType);
                result[i] = new(Convert.ToBase64String(normalized.Bytes), normalized.MimeType);
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or IOException)
            {
                throw new InvalidOperationException($"第 {i + 1} 张图片（{result[i].MimeType}）无法转码：{error.Message}", error);
            }
            if (resultHashes is not null && i < resultHashes.Length) resultHashes[i] = null;
        }
        return (result, resultHashes);
    }

    /// <summary>持锁调用，只做同步校验与提交；返回的任务在锁外等待。</summary>
    private Task Submit(HostSendArgs args, IReadOnlyList<ChatImage> images)
    {
        var chat = Session.Chat;
        var token = CancellationToken.None;
        if (chat is NativeCSharpChatSession native)
        {
            if (args.Delivery == HostDelivery.Immediate && images.Count > 0 && args.ImageHashes is { } hashes)
                return native.SendStructuredAsync(new ChatPromptPayload(args.Text, images,
                    images.Select((image, i) => new ChatInputPart(ChatInputPartKind.Image, Image: image, MimeType: image.MimeType,
                        ContentHash: i < hashes.Count ? hashes[i] : null)).ToArray()), token);
            return (args.Delivery, images.Count > 0) switch
            {
                (HostDelivery.Steer, true) => native.SteerWithImagesAsync(args.Text, images, token),
                (HostDelivery.Steer, false) => native.SteerAsync(args.Text, token),
                (_, true) => native.SendWithImagesAsync(args.Text, images, token),
                _ => native.SendAsync(args.Text, token),
            };
        }
        if (images.Count > 0)
        {
            if (chat is not IChatAttachments attachments || !attachments.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (args.Delivery != HostDelivery.Immediate) throw new NotSupportedException("该后端不支持带图片的插话或排队。");
            return attachments.SendWithImagesAsync(args.Text, images, token);
        }
        return chat.SendAsync(args.Text, token);
    }

    private void RequireIdleLocked()
    {
        if (Session.Coordinator.IsInIdleMaintenance || _maintenance > 0) throw new InvalidOperationException("会话正在进行工作台操作。");
        if (_workerPending || _activity != SessionActivity.Idle || _queue.Count != 0)
            throw new InvalidOperationException("busy");
    }

    private void RequireRunningLocked()
    {
        if (!_workerPending || !_settling.IsCompleted ||
            _activity is not (SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying))
            throw new InvalidOperationException("仅能向运行中的会话插话或排队。");
    }

    public async Task StopAsync()
    {
        lock (_gate) _turnRevision++;
        await Session.Coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
        Task settling;
        lock (_gate)
        {
            // 停止可能清掉了一条刚提升、还没开工的后续消息：不会再有第二条终态事件，
            // 仍需等工作线程把 Activity 放回 Idle 再宣布空闲。
            if (_settling.IsCompleted && _workerPending && _queue.Count == 0)
                _settling = SettleAsync();
            settling = _settling;
        }
        await settling.ConfigureAwait(false);
        RefreshState();
    }

    public HostDequeued? DequeueLast()
    {
        if (Session.Chat is not NativeCSharpChatSession native ||
            !native.TryDequeueLast(out var text, out var wasSteering, out var stored))
            return null;
        List<ChatImage>? images = null;
        if (stored is { Count: > 0 })
        {
            images = new(stored.Count);
            foreach (var image in stored)
                if (SessionImageStore.Resolve(image) is { Length: > 0 } data) images.Add(new(data, image.MimeType));
        }
        RefreshState();
        return new(text, wasSteering, images);
    }

    public void AddContextNote(string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        if (Session.Chat is not NativeCSharpChatSession native) throw new NotSupportedException("当前会话不支持上下文备注。");
        native.AddUserContextNote(note);
    }

    /// <summary>重发当前分支最后一条有文字的用户消息；历史不改。</summary>
    public async Task<string> RetryLastAsync(string client)
    {
        if (Session.Chat is not NativeCSharpChatSession native)
            throw new InvalidOperationException("当前会话没有 FUMO 原生发送接口，无法重试。");
        var previous = native.GetHistoryMessages()
            .LastOrDefault(m => m.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(m.Content))
            ?? throw new InvalidOperationException("当前分支没有可重发的用户文本消息，历史未修改。");
        await SendAsync(client, new HostSendArgs(Info.Id, previous.Content)).ConfigureAwait(false);
        return previous.Content;
    }
}
