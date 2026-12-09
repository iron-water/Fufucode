using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Diagnostics;

namespace Fufucode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    /// <summary>
    /// 接受后返回，运行终态通过 TurnSettled 通知。运行中再次发送会进入队列，
    /// 当前回合结束后自动执行（与 Pi/OMP 的 FollowUp 语义一致）。
    /// </summary>
    public Task SendAsync(string text, CancellationToken cancellationToken = default) =>
        SendCoreAsync(text, null, cancellationToken);

    /// <summary>运行中插队纠偏：在下一轮模型请求之前注入一条用户消息。空闲时退化为普通发送。</summary>
    public Task SteerAsync(string text, CancellationToken cancellationToken = default) =>
        SteerCoreAsync(text, null, cancellationToken);

    /// <summary>运行中带图插队纠偏；空闲时退化为普通带图发送。</summary>
    public Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        if (string.IsNullOrWhiteSpace(text) && images.Count == 0)
            throw new ArgumentException("插话内容和图片不能同时为空。", nameof(text));
        var attachments = images.Count == 0
            ? null
            : images.Select(i => new PureImageAttachment(i.Data, i.MimeType).Externalize(_persistFilePath)).ToArray();
        return SteerCoreAsync(text, attachments, cancellationToken);
    }

    private Task SteerCoreAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationToken cancellationToken)
    {
        if (text.Trim() is "/reload" or "/kernel rollback") return SendCoreAsync(text, images, cancellationToken);
        if (images is not { Count: > 0 }) ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellationToken.ThrowIfCancellationRequested();
        bool running;
        TaskCompletionSource<bool>? signal = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            running = _activity is SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying;
            if (running)
            {
                _steerQueue.Add((text, images));
                if (_pendingApprovals.Count == 0 && !_stopRequested)
                    signal = _steerSignal;
            }
        }
        if (!running) return SendCoreAsync(text, images, cancellationToken);

        signal?.TrySetResult(true);
        EmitQueueChanged();
        return Task.CompletedTask;
    }

    private static TaskCompletionSource<bool> CreateSteerSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WaitForSteeringSignalAsync(CancellationToken cancellationToken)
    {
        Task<bool> waitTask;
        lock (_gate)
        {
            if (_steerQueue.Count > 0 && _pendingApprovals.Count == 0 && !_stopRequested)
                return Task.CompletedTask;
            if (_steerSignal.Task.IsCompleted)
                _steerSignal = CreateSteerSignal();
            waitTask = _steerSignal.Task;
        }
        return waitTask.WaitAsync(cancellationToken);
    }

    private CancellationToken GetToolCancellationToken(PureToolCall call)
    {
        if ((_engine as PureCSharpAgentEngine)?.Describe(call.Name).Detachable == true)
        {
            lock (_gate) return _backgroundToolsCts.Token;
        }
        lock (_gate) return _activeCts?.Token ?? CancellationToken.None;
    }

    public sealed record BackgroundCommandInfo(string Id, string Command, DateTimeOffset StartedAt);

    public IReadOnlyList<BackgroundCommandInfo> BackgroundCommands
    {
        get { lock (_gate) return _backgroundCommands.ToArray(); }
    }

    public event Action<IReadOnlyList<BackgroundCommandInfo>, string?>? BackgroundCommandsChanged;

    private void HandleToolDetachedToBackground(PureToolCall call, Task<PureToolResult> task)
    {
        var isSubagent = string.Equals(call.Name, NativeSubagentContract.ToolName, StringComparison.Ordinal);
        var label = ExtractBackgroundPreview(call);
        var info = new BackgroundCommandInfo(call.Id, label, DateTimeOffset.UtcNow);
        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            _backgroundCommands.Add(info);
            snapshot = _backgroundCommands.ToArray();
        }
        var prefix = isSubagent ? "子代理已转入后台继续运行：" : "命令已转入后台继续运行：";
        NotifyBackgroundCommandsChanged(snapshot, $"{prefix}{label}");
        _ = ObserveDetachedBackgroundCommandAsync(info, isSubagent, task);
    }

    private async Task ObserveDetachedBackgroundCommandAsync(BackgroundCommandInfo info, bool isSubagent, Task<PureToolResult> task)
    {
        PureToolResult? result = null;
        string? error = null;
        try
        {
            result = await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            error = "已取消";
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
        }

        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            _backgroundCommands.RemoveAll(item => string.Equals(item.Id, info.Id, StringComparison.Ordinal));
            snapshot = _backgroundCommands.ToArray();
        }

        string notice;
        var sigil = isSubagent ? "▸ " : "$ ";
        if (error is not null)
        {
            notice = $"{sigil}{info.Command} [后台{error}]";
        }
        else
        {
            var body = result!.Content ?? "";
            if (body.Length > 16_000) body = body[..16_000] + "\n… [后台输出已截断]";
            var state = result.Success ? "完成" : "失败";
            try
            {
                var note = isSubagent
                    ? $"<subagent_notification label=\"{info.Command}\" success=\"{(result.Success ? "true" : "false")}\">\n{body}\n</subagent_notification>"
                    : $"<background_command_completed command=\"{info.Command}\" success=\"{(result.Success ? "true" : "false")}\">\n{body}\n</background_command_completed>";
                AddUserContextNote(note);
            }
            catch (ObjectDisposedException) { }
            notice = $"{sigil}{info.Command} [后台已{state} · 输出已加入上下文]";
        }
        NotifyBackgroundCommandsChanged(snapshot, notice);
    }

    private void HandleSubagentBackgroundStateChanged(string jobId, string label, bool isRunning)
    {
        var key = "subagent:" + jobId;
        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            _backgroundCommands.RemoveAll(item => string.Equals(item.Id, key, StringComparison.Ordinal));
            if (isRunning)
                _backgroundCommands.Add(new BackgroundCommandInfo(key, label, DateTimeOffset.UtcNow));
            snapshot = _backgroundCommands.ToArray();
        }
        NotifyBackgroundCommandsChanged(snapshot, isRunning ? $"▸ 后台子代理已启动：{label}" : null);
    }

    private void HandleSubagentBackgroundCompleted(NativeSubagentNotification notification)
    {
        var body = notification.CardContent ?? string.Empty;
        var inlineLimit = _subagents?.InlineResultChars ?? SubagentPolicy.DefaultInlineResultChars;
        if (body.Length > inlineLimit)
            body = body[..inlineLimit] + $"\n… [通知输出已截断，用 action=\"read_result\" jobId=\"{notification.JobId}\" 续读]";
        var status = notification.Stopped ? "stopped" : notification.Success ? "completed" : "failed";
        var note = $"<subagent_notification jobId=\"{EscapeXmlAttr(notification.JobId)}\" agent=\"{EscapeXmlAttr(notification.Agent)}\" workspace=\"{EscapeXmlAttr(notification.Workspace)}\" turn=\"{notification.Turn}\" status=\"{status}\">\n{body}\n</subagent_notification>";

        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            snapshot = _backgroundCommands.ToArray();
            if (!_disposed && !_stopRequested && !notification.Stopped)
            {
                if (_activity == SessionActivity.Idle)
                {
                    StartTurnLocked(note, images: null, CancellationToken.None);
                }
                else
                {
                    // 不触发 _steerSignal，避免把正在执行的前台命令误剥离到后台；
                    // 会在父代理下一次模型请求前（TakeSteeringAgentMessage）或本回合结束时合并唤醒注入。
                    _subagentNotifications.Add(note);
                }
            }
        }
        var label = string.IsNullOrWhiteSpace(notification.Description)
            ? notification.Agent
            : $"{notification.Agent} · {notification.Description}";
        var stateText = notification.Stopped ? "停止" : notification.Success ? "完成" : "失败";
        NotifyBackgroundCommandsChanged(snapshot, $"▸ {label} [后台已{stateText}]");
    }

    public IReadOnlyList<NativeSubagentJobSnapshot> ListSubagentJobs() =>
        _subagents?.ListJobs() ?? [];

    public Task<NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (_subagents is null)
            return Task.FromResult(new NativeSubagentControlResult(false, "当前会话未启用子代理运行时。", jobId));
        return _subagents.StopJobAsync(jobId, cancellationToken);
    }

    public Task<NativeSubagentControlResult> ResumeSubagentAsync(
        string jobId,
        string? prompt = null,
        bool background = true,
        CancellationToken cancellationToken = default)
    {
        if (_subagents is null)
            return Task.FromResult(new NativeSubagentControlResult(false, "当前会话未启用子代理运行时。", jobId));
        lock (_gate)
        {
            if (_disposed)
                return Task.FromResult(new NativeSubagentControlResult(false, "当前会话已关闭。", jobId));
            // 用户显式恢复子代理时清除上一次 Esc 留下的停止标志，确保后台恢复完成后可正常自动唤醒主会话。
            _stopRequested = false;
        }
        return _subagents.ResumeJobAsync(jobId, prompt, background, cancellationToken);
    }

    private static string EscapeXmlAttr(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);

    private void NotifyBackgroundCommandsChanged(IReadOnlyList<BackgroundCommandInfo> snapshot, string? notice)
    {
        var handlers = BackgroundCommandsChanged;
        if (handlers is null) return;
        foreach (Action<IReadOnlyList<BackgroundCommandInfo>, string?> handler in handlers.GetInvocationList())
        {
            try { handler(snapshot, notice); }
            catch (Exception ex) { Trace.TraceError("Native background command subscriber: {0}", ex); }
        }
    }

    private static string ExtractBackgroundPreview(PureToolCall call)
    {
        if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (string.Equals(call.Name, NativeSubagentContract.ToolName, StringComparison.Ordinal))
                    {
                        if (doc.RootElement.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
                            return $"subagent 并行 {tasks.GetArrayLength()} 项";
                        foreach (var prop in new[] { "description", "name", "agent", "prompt" })
                        {
                            if (doc.RootElement.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String)
                            {
                                var text = value.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(text))
                                    return "subagent: " + (text.Length <= 64 ? text : text[..64] + "…");
                            }
                        }
                        return "subagent";
                    }
                    foreach (var prop in new[] { "command", "cmd", "CommandLine" })
                    {
                        if (doc.RootElement.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            var text = value.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(text))
                                return text.Length <= 80 ? text : text[..80] + "…";
                        }
                    }
                }
            }
            catch (JsonException) { }
        }
        return call.Name;
    }

    /// <summary>显式触发上下文压缩（供 /compact 命令使用）。</summary>
    public async Task<string> CompactContextAsync(bool aggressive = false, CancellationToken cancellationToken = default)
    {
        if (_engine is not PureCSharpAgentEngine pureEngine)
            throw new InvalidOperationException("当前 FUMO 引擎不支持手动上下文压缩。");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity != SessionActivity.Idle)
                throw new InvalidOperationException("请等待当前回合结束后再执行 /compact。");
        }
        SessionTurnLock? turnLock = null;
        if (!string.IsNullOrWhiteSpace(_turnLockDirectory) &&
            !SessionTurnLock.TryAcquire(_turnLockDirectory, SessionId, _turnLockClientName, out turnLock, out _))
        {
            throw new InvalidOperationException("该会话正在另一个客户端运行回合，暂不能执行 /compact。");
        }
        Emit(new SessionEvent.ActivityChanged(SessionActivity.Compacting));
        try
        {
            TrySyncFromDiskIfNewer(out _);
            var res = await pureEngine.CompactNowAsync(_modelId, aggressive, cancellationToken).ConfigureAwait(false);
            if (!res.Compacted)
                return $"当前上下文尚无需压缩（{res.BeforeMessages} 条消息 · {res.BeforeChars:N0} 字符）。";
            PersistHistory();
            return $"上下文已压缩：{res.BeforeMessages} → {res.AfterMessages} 条消息（{res.BeforeChars:N0} → {res.AfterChars:N0} 字符）。";
        }
        finally
        {
            turnLock?.Dispose();
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Idle));
        }
    }

    internal string? TakeSteeringMessage()
    {
        return TakeSteeringAgentMessage()?.Content;
    }

    internal PureAgentMessage? TakeSteeringAgentMessage()
    {
        string? steerText = null;
        IReadOnlyList<PureImageAttachment>? steerImages = null;
        string? coalescedNotice = null;
        lock (_gate)
        {
            if (_stopRequested) return null;
            if (_steerQueue.Count > 0)
            {
                var pending = _steerQueue[0];
                _steerQueue.RemoveAt(0);
                steerText = pending.Text;
                steerImages = pending.Images;
                if (_steerQueue.Count == 0 && _steerSignal.Task.IsCompleted)
                    _steerSignal = CreateSteerSignal();
            }
            else if (_subagentNotifications.Count > 0)
            {
                coalescedNotice = string.Join("\n\n", _subagentNotifications);
                _subagentNotifications.Clear();
            }
            else
            {
                return null;
            }
        }
        if (coalescedNotice is not null)
            return new PureAgentMessage(PureAgentRole.User, coalescedNotice);
        EmitQueueChanged();
        return new PureAgentMessage(PureAgentRole.User, steerText!, Images: steerImages);
    }

    /// <summary>将一条待发送排队/插话条目弹出回编辑器（优先最近插话，再最近排队）。</summary>
    public bool TryDequeueLast(out string text, out bool wasSteering, out IReadOnlyList<PureImageAttachment>? images)
    {
        text = "";
        wasSteering = false;
        images = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_steerQueue.Count > 0)
            {
                var entry = _steerQueue[^1];
                _steerQueue.RemoveAt(_steerQueue.Count - 1);
                text = entry.Text;
                images = entry.Images;
                wasSteering = true;
            }
            else if (_queue.Count > 0)
            {
                var entry = _queue[^1];
                _queue.RemoveAt(_queue.Count - 1);
                text = entry.Text;
                images = entry.Images;
                wasSteering = false;
            }
            else
            {
                return false;
            }
        }
        EmitQueueChanged();
        return true;
    }

    /// <summary>记录由宿主执行的本地上下文摘要（如 !cmd 输出），随下一次用户请求一并送入模型。</summary>
    public void AddUserContextNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pendingContextNotes.Add(note.Trim());
        }
    }

    private Task SendCoreAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        bool queued;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity == SessionActivity.Cancelling)
                throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
            queued = _activity != SessionActivity.Idle;
            if (queued)
            {
                _queue.Add((text, images));
            }
            else
            {
                StartTurnLocked(text, images, cancellationToken);
            }
        }

        if (queued) EmitQueueChanged();
        return Task.CompletedTask;
    }

    private void StartTurnLocked(string text, IReadOnlyList<PureImageAttachment>? images,
        CancellationToken cancellationToken)
    {
        _stopRequested = false;
        _activity = SessionActivity.Running;
        _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Host?.Budget.WallTime is { } time) _activeCts.CancelAfter(time);
        var cts = _activeCts;
        var queuedAt = Stopwatch.GetTimestamp();
        _activeTurn = Task.Run(() => RunTurnAsync(text, images, cts, queuedAt), CancellationToken.None);
    }

    private async Task RunTurnAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationTokenSource cts,
        long? queuedAt = null)
    {
        // 回合根 span：所有模型请求、工具、审批、持久化都挂在它下面（trace id 即回合 id）。
        using var turnSpan = PerfTracer.Step("turn", "model", _modelId);
        turnSpan.Tag("executionMode", ExecutionMode);
        turnSpan.Tag("promptChars", text.Length);
        turnSpan.Tag("images", images?.Count ?? 0);
        turnSpan.Tag("backend", "fumo");
        turnSpan.Tag("sessionId", SessionId);
        turnSpan.PublishProgress();
        if (queuedAt is { } start) turnSpan.Tag("queueMs", (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        var recorder = new RoundRecorder(this);
        var outcome = SessionOutcome.Failed;
        string? summary = null;
        SessionTurnLock? turnLock = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_turnLockDirectory) &&
                !SessionTurnLock.TryAcquire(_turnLockDirectory, SessionId, _turnLockClientName, out turnLock, out _))
            {
                outcome = SessionOutcome.Failed;
                summary = "该会话正在另一个客户端（App/FUI）中运行回合，请等待完成后再发送。";
                return;
            }
            // Shared App/FUI session sync: pick up any turns completed by another client before building our prompt.
            TrySyncFromDiskIfNewer(out _);
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Running));
            if (text.Trim() is "/kernel rollback" or "/reload" && _engine is PureCSharpAgentEngine kernel)
            {
                if (text.Trim() == "/reload")
                {
                    if (RefreshSources is not null) await RefreshSources(cts.Token).ConfigureAwait(false);
                    kernel.ReloadGeneration();
                    summary = $"已切换至第 {kernel.Events.CurrentGeneration} 代。";
                }
                else summary = kernel.RollbackGeneration();
                ReplayMessage(MessageRole.Assistant, summary);
                outcome = SessionOutcome.Completed;
                return;
            }
            if (_scripts is not null) await _scripts.RefreshAsync(cts.Token).ConfigureAwait(false);
            if (RefreshSources is not null) await RefreshSources(cts.Token).ConfigureAwait(false);
            ReplayMessage(MessageRole.User, text);
            // 会话构建请求时动态读取当前启用插件的人格片段（停用插件后下一次请求立即不再携带）。
            PureModelRequest request;
            using (var buildSpan = PerfTracer.Step("context.build"))
            {
                var messages = BuildTurnMessages(text, images);
                var toolDefinitions = BuildToolDefinitions();
                var nativeWebSearch = Shell.FumoRuntimeSettings.Current.NativeWebSearch &&
                                      (Host?.Allowed.HasFlag(ToolEffect.Network) ?? true);
                request = new PureModelRequest(
                    messages,
                    toolDefinitions.Select(d => d.Name).ToArray(),
                    _modelId,
                    toolDefinitions,
                    _thinkingLevel == "off" ? null : _thinkingLevel,
                    NativeWebSearch: nativeWebSearch);
                buildSpan.Tag("messages", messages.Count);
                buildSpan.Tag("toolDefinitions", toolDefinitions.Count);

            }
            PureAgentTurnResult result;
            if (_engine is IObservablePureCSharpAgentEngine observable)
            {
                result = await observable.RunObservedTurnAsync(request, new NativeAgentCallbacks
                {
                    Stream = new ModelStreamCallbacks
                    {
                        OnTextDelta = recorder.OnTextDelta,
                        OnThinkingDelta = recorder.OnThinkingDelta,
                        OnUsage = recorder.OnUsage,
                        OnToolCallChunkIndexed = recorder.OnToolCallChunk,
                        OnWebSearch = recorder.OnWebSearch,
                        OnRestart = recorder.OnStreamRestart,
                    },
                    OnMessageAppended = message =>
                    {
                        recorder.OnMessageAppended(message);
                    },
                    OnToolStarting = recorder.OnToolStarting,
                    OnToolCompleted = recorder.OnToolCompleted,
                }, cts.Token).ConfigureAwait(false);
            }
            else
            {
                result = await _engine.RunTurnAsync(request, cts.Token).ConfigureAwait(false);
                if (result.Usage is { } usage) recorder.OnUsage(usage);
                // 旧实现没有中间通知能力，按真实聚合结果生成完整块，避免发往不存在消息的状态事件。
                recorder.OnMessageAppended(new PureAgentMessage(
                    PureAgentRole.Assistant, result.Response.Text ?? "", ToolCalls: result.Response.ToolCalls)
                    { ReasoningContent = result.Response.ReasoningContent, WebSearches = result.Response.WebSearches });
                foreach (var toolResult in result.ToolResults)
                    recorder.OnLegacyToolCompleted(toolResult);
            }
            outcome = result.Status == PureAgentTurnStatus.Failed
                ? SessionOutcome.Failed
                : result.Truncated ? SessionOutcome.Truncated : SessionOutcome.Completed;
            summary = result.Error ?? (outcome switch
            {
                SessionOutcome.Completed => "已完成",
                SessionOutcome.Truncated => "外部任务预算耗尽，结果可能不完整。",
                _ => "模型请求失败。"
            });
            turnSpan.Tag("toolCalls", result.ToolResults.Count);
            if (outcome == SessionOutcome.Failed) turnSpan.Fail(result.Error ?? "model_failed");
            if (outcome == SessionOutcome.Truncated) turnSpan.Tag("truncated", true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = SessionOutcome.Interrupted;
            summary = "已中断";
            turnSpan.Cancel();
        }
        catch (Exception error)
        {
            summary = error.Message;
            turnSpan.Fail(error.GetType().Name);
        }
        finally
        {
            turnSpan.Tag("outcome", outcome.ToString());
            if (_engine is PureCSharpAgentEngine finished) finished.Events.Append(new("settled", Detail: $"{outcome}: {summary}"));
            recorder.Finish(outcome);
            if (turnLock is not null || string.IsNullOrWhiteSpace(_turnLockDirectory))
                PersistHistory();
            turnLock?.Dispose();

            bool ownsTurn;
            lock (_gate)
            {
                ownsTurn = ReferenceEquals(_activeCts, cts);
                if (ownsTurn) _lastOutcome = outcome;
                // 保持当前所有权直到终态事件派发完毕；同步重入 Send 只能追加队列。
            }

            // 事件在锁外派发：订阅者可以安全地再次调用会话方法，不会被持锁回调卡住。
            if (outcome == SessionOutcome.Failed)
                Emit(new SessionEvent.SessionError(SessionErrorKind.ModelFailed, summary ?? "模型请求失败。", null));
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Idle));
            Emit(new SessionEvent.TurnSettled(outcome, summary));
            var handled = PromptHandled;
            if (handled is not null)
            {
                foreach (Action handler in handled.GetInvocationList())
                {
                    try { handler(); }
                    catch (Exception error) { Trace.TraceError("Native prompt subscriber: {0}", error); }
                }
            }

            var queueAdvanced = false;
            lock (_gate)
            {
                if (ownsTurn && ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                    _activity = SessionActivity.Idle;
                    // 插话可能恰好在模型终态检查之后抵达；不能静默遗留到下次人工发送。
                    if (!_disposed && !_stopRequested && _steerQueue.Count > 0)
                    {
                        var pending = _steerQueue[0];
                        _steerQueue.RemoveAt(0);
                        queueAdvanced = true;
                        StartTurnLocked(pending.Text, pending.Images, CancellationToken.None);
                    }
                    else if (!_disposed && !_stopRequested && _queue.Count > 0)
                    {
                        var pending = _queue[0];
                        _queue.RemoveAt(0);
                        queueAdvanced = true;
                        StartTurnLocked(pending.Text, pending.Images, CancellationToken.None);
                    }
                    else if (!_disposed && !_stopRequested && _subagentNotifications.Count > 0)
                    {
                        var combined = string.Join("\n\n", _subagentNotifications);
                        _subagentNotifications.Clear();
                        StartTurnLocked(combined, images: null, CancellationToken.None);
                    }
                }
                cts.Dispose();
            }
            if (queueAdvanced) EmitQueueChanged();
        }
    }

    // 原始消息已在产生时逐条持久化；这里只追加会话选择的差量。
    private void PersistHistory(bool persistEmpty = false)
    {
        if (_engine is not PureCSharpAgentEngine kernel || _persistFilePath is null) return;
        lock (_persistGate)
        {
            var selection = new SessionSelection(_modelId, _thinkingLevel, ExecutionMode, Permissions.Level);
            if (kernel.Events.LastSelection != selection) kernel.Events.Append(new("selection") { Selection = selection });
            SyncDiskWatermark();
        }
    }
}
