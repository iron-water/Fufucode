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

/// <summary>将原生引擎的流式文本、工具及轮次边界映射到既有桌面会话事件。</summary>
public sealed partial class NativeCSharpChatSession : IChatSession, IQueuedChatSession, IBackendChatSession, IExecutionModeSession,
    IChatAttachments, IResumableChatSession, IPromptHandledSession, IExtensionUiSession, IPresentationProfiled, IAsyncDisposable, IDisposable
{
    private readonly IPureCSharpAgentEngine _engine;
    private readonly Func<string?>? _extensionPrompt;
    private readonly Func<IEnumerable<Capability>>? _extensionTools;
    private SkillRegistry? _skills;
    private McpManager? _mcp;
    internal Func<CancellationToken, Task>? RefreshSources { get; set; }
    internal void UpdateSources(SkillRegistry skills, McpManager mcp) { _skills = skills; _mcp = mcp; }
    private readonly ScriptCatalog? _scripts;
    private readonly INativeSubagentRuntime? _subagents;
    private readonly string? _workspaceRoot;
    private readonly string? _globalInstructionsRoot;
    /// <summary>项目约定（含全局层与祖先链）的总字符预算。</summary>
    public int ProjectInstructionsMaxChars { get; init; } = 32_000;
    private readonly object _gate = new();
    private readonly object _persistGate = new();
    // 人工确认的超时。60 秒对"看一眼大 diff 再决定"太短，超时即拒绝会让用户
    // 在思考时被静默驳回；放宽到 5 分钟，仍保留超时拒绝的安全语义。
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InteractiveQuestionTimeout = TimeSpan.FromMinutes(10);
    private readonly List<(string Text, IReadOnlyList<PureImageAttachment>? Images)> _queue = [];
    private readonly List<(string Text, IReadOnlyList<PureImageAttachment>? Images)> _steerQueue = [];
    private readonly List<string> _subagentNotifications = [];
    private TaskCompletionSource<bool> _steerSignal = CreateSteerSignal();
    private CancellationTokenSource _backgroundToolsCts = new();
    private readonly List<BackgroundCommandInfo> _backgroundCommands = [];
    private readonly List<string> _pendingContextNotes = [];
    private string? _stablePrompt;
    private readonly Dictionary<string, string?> _contextSections = new(StringComparer.Ordinal);
    /// <summary>差量注记是否武装。恢复会话的首轮关闭一次，避免把已有段落当成新增重发。</summary>
    private bool _contextNotesArmed = true;
    private string? _modelId;
    private CancellationTokenSource? _activeCts;
    private Task _activeTurn = Task.CompletedTask;
    private SessionActivity _activity = SessionActivity.Idle;
    private SessionOutcome? _lastOutcome;
    private bool _stopRequested;
    private bool _disposed;

    private readonly string? _persistFilePath;
    private string? _turnLockDirectory;
    private string _turnLockClientName = "fumo";
    private DateTime _lastDiskWriteUtc;
    private long _lastDiskLength = -1;
    /// <summary>由本会话独占、需要随会话释放的资源（原生模型客户端及其 HttpClient）。</summary>
    private IDisposable? _ownedResource;
    private readonly List<IDisposable> _retiredResources = [];

    public bool SupportsExecutionModes => true;
    public string ExecutionMode { get; private set; } = "full";
    public event Action<string>? ExecutionModeChanged;
    private volatile bool _supportsImages;
    public bool CanSendImages => _supportsImages;

    /// <summary>图片能力探测在后台完成后回写；不影响已建立会话的历史。</summary>
    internal void SetSupportsImages(bool value) => _supportsImages = value;
    public event Action? PromptHandled;

    // ── 会话内工具审批与交互问答（复用扩展 UI 请求通道，无外部审批桥） ──
    private readonly Dictionary<string, TaskCompletionSource<(bool Approved, bool ForSession)>> _pendingApprovals =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<PiExtensionUiResponse>> _pendingInteractiveUi =
        new(StringComparer.Ordinal);
    private readonly List<ExtensionUiRequest> _pendingUi = [];

    public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests
    {
        get { lock (_gate) return _pendingUi.ToArray(); }
    }

    public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Unavailable;
    public string? ApprovalDiagnostic => "FUMO 使用会话内确认；安全规则要求确认时，无监听者、超时或取消均拒绝。";
    public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived;
    public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed;
    public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
    public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

    public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<PiExtensionUiResponse>? interactiveWaiter;
        TaskCompletionSource<(bool Approved, bool ForSession)>? waiter;
        lock (_gate)
        {
            _pendingInteractiveUi.TryGetValue(request.Id, out interactiveWaiter);
            _pendingApprovals.TryGetValue(request.Id, out waiter);
        }
        if (interactiveWaiter is not null)
        {
            interactiveWaiter.TrySetResult(response);
            return Task.CompletedTask;
        }
        if (waiter is null) throw new InvalidOperationException("审批请求已失效。");

        var approved = response.Kind switch
        {
            PiExtensionUiResponseKind.Confirmation => response.Confirmed == true,
            PiExtensionUiResponseKind.Value => true,
            _ => false
        };
        // 只有工作区外起始目录的确认会把它用作本会话授权；其它确认收到该值仍只批准这一次。
        var forSession = response.Kind == PiExtensionUiResponseKind.Value &&
                         response.Value == Security.CommandDirectoryApproval.SessionResponse;
        waiter.TrySetResult((approved, forSession));
        return Task.CompletedTask;
    }

    /// <summary>
    /// 工具执行前审批：manual 询问所有变更工具；auto 仅询问 Shell；
    /// full 不弹确认（工作区外起始目录也只批准这一次）；安全中心显式拒绝在调用此审批门之前处理。
    /// </summary>
    private void RestoreSelection(SessionSelection? saved)
    {
        if (saved is null) return;
        if (!string.IsNullOrWhiteSpace(saved.Model)) SetModel(saved.Model);
        SetThinkingLevel(saved.Thinking);
        RestoreExecutionMode(saved.Mode);
        Permissions.Tighten(saved.Approval);
    }
    private readonly KernelPermissions _localPermissions = new();
    private KernelPermissions Permissions => Host?.Permissions ?? _localPermissions;
    private IApprover? _approver;
    public bool TightenApproval(ApprovalLevel minimum) => Permissions.Tighten(minimum);
    private Task<bool> RequestApprovalAsync(PureToolCall call, CancellationToken token) =>
        (_approver ??= new SessionApprover(Permissions, c => (_engine as PureCSharpAgentEngine)?.Describe(c.Name)
            ?? ProductionToolDispatcher.Describe(c.Name), AskHumanAsync)).ApproveAsync(call, token);

    private async Task<bool> AskHumanAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        var securityRequired = Security.SecurityToolDispatcher.SecurityApprovalRequired;

        var directory = Security.SecurityToolDispatcher.PendingDirectoryApproval;
        var escalation = Security.SecurityToolDispatcher.PendingEscalationApproval;
        var arguments = Security.SecurityContentScanner.Redact(call.ArgumentsJson);
        var description = ReadCallDescription(call.ArgumentsJson);
        var redactedDescription = description is null ? null : Security.SecurityContentScanner.Redact(description);
        var redactedJustification = escalation?.Justification is null ? null : Security.SecurityContentScanner.Redact(escalation.Justification);
        var prefixRule = escalation?.FormattedPrefix;
        JsonElement payload;
        if (directory is not null)
        {
            payload = JsonSerializer.SerializeToElement(new
            {
                securityRequired,
                title = "在工作区外启动命令",
                message = DirectoryApprovalMessage(directory, redactedDescription, redactedJustification, prefixRule),
                toolName = call.Name,
                arguments,
                description = redactedDescription,
                justification = redactedJustification,
                prefixRule,
                directory = directory.Directory,
                shell = directory.Shell,
                command = Security.SecurityContentScanner.Redact(directory.Command),
                // 应答值 "session"：批准这次调用，并允许本会话之后在该目录树内（及提权前缀，若有）启动命令。
                allowSession = true
            });
        }
        else if (escalation is not null)
        {
            payload = JsonSerializer.SerializeToElement(new
            {
                securityRequired,
                title = "写入隔离外执行确认",
                message = EscalationApprovalMessage(escalation, redactedDescription, redactedJustification),
                toolName = call.Name,
                arguments,
                description = redactedDescription,
                justification = redactedJustification,
                prefixRule,
                command = Security.SecurityContentScanner.Redact(escalation.Command),
                allowSession = escalation.AllowsSession
            });
        }
        else
        {
            var body = redactedDescription is { Length: > 0 }
                ? $"是否允许执行工具 {call.Name}？\n意图：{redactedDescription}\n{arguments}"
                : $"是否允许执行工具 {call.Name}？\n{arguments}";
            payload = JsonSerializer.SerializeToElement(new
            {
                securityRequired,
                title = securityRequired ? "安全中心确认" : "工具执行确认",
                message = body,
                toolName = call.Name,
                arguments,
                description = redactedDescription
            });
        }
        var answer = await DispatchConfirmAsync(payload, defaultIfNoSubscriber: false, cancellationToken).ConfigureAwait(false);
        if (answer is { Approved: true, ForSession: true })
        {
            directory?.RequestSessionGrant();
            escalation?.RequestSessionGrant();
        }
        return answer.Approved;
    }

    public async Task<bool> ConfirmExternalActionAsync(
        string title,
        string message,
        string toolName,
        string arguments,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            securityRequired = false,
            title,
            message,
            toolName,
            arguments = Security.SecurityContentScanner.Redact(arguments)
        });
        var answer = await DispatchConfirmAsync(payload, defaultIfNoSubscriber: false, cancellationToken).ConfigureAwait(false);
        return answer.Approved;
    }

    private async Task<(bool Approved, bool ForSession)> DispatchConfirmAsync(
        JsonElement payload,
        bool defaultIfNoSubscriber,
        CancellationToken cancellationToken)
    {
        Action<ExtensionUiRequest>? notify;
        ExtensionUiRequest request;
        TaskCompletionSource<(bool Approved, bool ForSession)> waiter;
        lock (_gate)
        {
            notify = ExtensionUiRequestReceived;
            if (notify is null) return (defaultIfNoSubscriber, false);

            var id = Guid.NewGuid().ToString("N");
            request = new ExtensionUiRequest(Guid.NewGuid(), id, "confirm", payload,
                DateTimeOffset.UtcNow, ApprovalTimeout);
            waiter = new TaskCompletionSource<(bool Approved, bool ForSession)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingApprovals[id] = waiter;
            _pendingUi.Add(request);
        }

        notify(request);
        using var timeout = new CancellationTokenSource(ApprovalTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await waiter.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, false); // 超时或回合取消 = 拒绝
        }
        finally
        {
            TaskCompletionSource<bool>? pendingSteer = null;
            lock (_gate)
            {
                _pendingApprovals.Remove(request.Id);
                _pendingUi.Remove(request);
                if (_pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 && _steerQueue.Count > 0 && !_stopRequested)
                    pendingSteer = _steerSignal;
            }
            pendingSteer?.TrySetResult(true);
            ExtensionUiRequestClosed?.Invoke(request);
        }
    }

    private async Task<UserQuestionResponse> DispatchAskUserAsync(UserQuestionRequest questionRequest, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            title = questionRequest.Title,
            questions = questionRequest.Questions.Select(q => new
            {
                id = q.Id,
                header = q.Header,
                question = q.Question,
                multiSelect = q.MultiSelect,
                allowCustom = q.AllowCustom,
                options = q.Options.Select(o => new
                {
                    label = o.Label,
                    description = o.Description,
                    recommended = o.Recommended
                }).ToArray()
            }).ToArray()
        });

        var uiResponse = await DispatchInteractiveUiAsync(
            ProductionToolDispatcher.AskUserToolName,
            payload,
            InteractiveQuestionTimeout,
            cancellationToken).ConfigureAwait(false);

        if (uiResponse is null)
            throw new InvalidOperationException("当前运行环境没有交互式界面，无法弹出问答组件。");

        if (uiResponse.Kind == PiExtensionUiResponseKind.Cancelled)
            return new UserQuestionResponse(Cancelled: true, Answers: []);

        var rawJson = uiResponse.Value;
        if (string.IsNullOrWhiteSpace(rawJson))
            return new UserQuestionResponse(Cancelled: true, Answers: []);

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var cancelled = root.TryGetProperty("cancelled", out var cProp) && cProp.ValueKind == JsonValueKind.True;
            var note = root.TryGetProperty("note", out var nProp) && nProp.ValueKind == JsonValueKind.String ? nProp.GetString() : null;
            var answers = new List<UserQuestionAnswer>();
            if (root.TryGetProperty("answers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var qId = item.TryGetProperty("questionId", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString()
                        : item.TryGetProperty("id", out var idAlt) && idAlt.ValueKind == JsonValueKind.String
                            ? idAlt.GetString()
                            : null;
                    if (string.IsNullOrWhiteSpace(qId)) continue;
                    var selected = new List<string>();
                    if (item.TryGetProperty("selected", out var selProp) && selProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in selProp.EnumerateArray())
                            if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } str)
                                selected.Add(str);
                    }
                    var customText = item.TryGetProperty("customText", out var ctProp) && ctProp.ValueKind == JsonValueKind.String
                        ? ctProp.GetString()
                        : null;
                    answers.Add(new UserQuestionAnswer(qId, selected, customText));
                }
            }
            return new UserQuestionResponse(cancelled, answers, note);
        }
        catch (JsonException)
        {
            var firstId = questionRequest.Questions.FirstOrDefault()?.Id ?? "q1";
            return new UserQuestionResponse(false, [new UserQuestionAnswer(firstId, [], rawJson)]);
        }
    }

    private async Task<PiExtensionUiResponse?> DispatchInteractiveUiAsync(
        string method,
        JsonElement payload,
        TimeSpan timeoutDuration,
        CancellationToken cancellationToken)
    {
        Action<ExtensionUiRequest>? notify;
        ExtensionUiRequest request;
        TaskCompletionSource<PiExtensionUiResponse> waiter;
        lock (_gate)
        {
            notify = ExtensionUiRequestReceived;
            if (notify is null) return null;

            var id = Guid.NewGuid().ToString("N");
            request = new ExtensionUiRequest(Guid.NewGuid(), id, method, payload,
                DateTimeOffset.UtcNow, timeoutDuration);
            waiter = new TaskCompletionSource<PiExtensionUiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingInteractiveUi[id] = waiter;
            _pendingUi.Add(request);
        }

        notify(request);
        using var timeout = new CancellationTokenSource(timeoutDuration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await waiter.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return PiExtensionUiResponse.Cancel();
        }
        finally
        {
            TaskCompletionSource<bool>? pendingSteer = null;
            lock (_gate)
            {
                _pendingInteractiveUi.Remove(request.Id);
                _pendingUi.Remove(request);
                if (_pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 && _steerQueue.Count > 0 && !_stopRequested)
                    pendingSteer = _steerSignal;
            }
            pendingSteer?.TrySetResult(true);
            ExtensionUiRequestClosed?.Invoke(request);
        }
    }

    /// <summary>首行是实际目录（链接解析后），其后是 shell、可选意图/提权信息与原始命令（已脱敏）。</summary>
    private static string DirectoryApprovalMessage(Security.CommandDirectoryApproval directory,
        string? description = null, string? justification = null, string? prefixRule = null)
    {
        var message = new StringBuilder().Append("工作区外目录：").Append(directory.Directory);
        if (!string.Equals(directory.RequestedDirectory, directory.Directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            message.Append("\n请求路径：").Append(directory.RequestedDirectory);
        message.Append("\nShell：").Append(directory.Shell);
        if (!string.IsNullOrEmpty(description)) message.Append("\n意图：").Append(description);
        if (!string.IsNullOrEmpty(justification)) message.Append("\n提权理由：").Append(justification);
        if (!string.IsNullOrEmpty(prefixRule)) message.Append("\n可复用前缀：").Append(prefixRule);
        return message.Append("\n命令：").Append(Security.SecurityContentScanner.Redact(directory.Command)).ToString();
    }

    private static string EscalationApprovalMessage(Security.CommandEscalationApproval escalation,
        string? description, string? justification)
    {
        var message = new StringBuilder().Append("请求在写入隔离之外执行命令。");
        if (!string.IsNullOrEmpty(description)) message.Append("\n意图：").Append(description);
        if (!string.IsNullOrEmpty(justification)) message.Append("\n理由：").Append(justification);
        if (!string.IsNullOrEmpty(escalation.FormattedPrefix)) message.Append("\n可复用前缀：").Append(escalation.FormattedPrefix);
        return message.Append("\n命令：").Append(Security.SecurityContentScanner.Redact(escalation.Command)).ToString();
    }

    private static string? ReadCallDescription(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("description", out var elem) ||
                elem.ValueKind != JsonValueKind.String)
                return null;
            var text = elem.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (text.Length <= 300) return text;
            var end = char.IsHighSurrogate(text[299]) ? 299 : 300;
            return text[..end];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task SetExecutionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        var previous = ExecutionMode;
        RestoreExecutionMode(mode);
        // 基础规范里含权限/模式语义：模式真的变了才需要重建前缀——重复设同一模式不该换代。
        // 空闲时直接换代；运行中只置空缓存，等本轮结束后的换代（压缩或 /reload）生效。
        if (_engine is PureCSharpAgentEngine kernel && !string.Equals(previous, mode, StringComparison.Ordinal))
        {
            _stablePrompt = null;
            if (Activity is not (SessionActivity.Running or SessionActivity.Cancelling))
            {
                try { kernel.ReloadGeneration(); }
                catch (InvalidOperationException) { }
            }
        }
        PersistHistory(persistEmpty: true);
        ExecutionModeChanged?.Invoke(mode);
        return Task.CompletedTask;
    }

    internal void RestoreExecutionMode(string mode)
    {
        if (mode is not ("manual" or "rules" or "auto" or "full" or "plan"))
            throw new ArgumentException($"未知执行模式：'{mode}'。", nameof(mode));

        lock (_gate)
        {
            Permissions.SetByHost(mode switch { "full" => ApprovalLevel.Full, "auto" => ApprovalLevel.Automatic, "rules" => ApprovalLevel.Rules, _ => ApprovalLevel.Human });
            ExecutionMode = mode;
        }

        var permMode = mode switch
        {
            "plan" => PermissionMode.Plan,
            "auto" => PermissionMode.AcceptEdits,
            "full" => PermissionMode.BypassPermissions,
            _ => PermissionMode.Default,
        };

        if (_engine is PureCSharpAgentEngine pureEngine)
        {
            pureEngine.Mode = permMode;
        }
    }

    public Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken cancellationToken = default)
    {
        // 附件先落盘并记录引用：会话 JSON 里只存 base64 会让 20 MB 级的历史每 5 秒重写一次。
        // 内存里仍保留 base64，本轮请求不必回读磁盘。
        var attachments = images?.Select(i => new PureImageAttachment(i.Data, i.MimeType)
            .Externalize(_persistFilePath)).ToArray();
        return SendCoreAsync(text, attachments, cancellationToken);
    }

    /// <summary>
    /// 接收结构化多模态提交载荷（<see cref="ChatPromptPayload"/>）：提取图片并按内容寻址外置，
    /// 保留来自 <see cref="ChatInputPart"/> 的结构化哈希元数据。
    /// </summary>
    public Task SendStructuredAsync(ChatPromptPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var images = payload.Images;
        PureImageAttachment[]? attachments = null;
        if (images is { Count: > 0 })
        {
            var imageParts = payload.Parts?.Where(p => p.Kind == ChatInputPartKind.Image).ToArray();
            attachments = new PureImageAttachment[images.Count];
            for (var i = 0; i < images.Count; i++)
            {
                var img = images[i];
                var partHash = imageParts is not null && i < imageParts.Length ? imageParts[i].ContentHash : null;
                var att = new PureImageAttachment(img.Data, img.MimeType)
                {
                    AttachmentId = string.IsNullOrEmpty(partHash) ? null : $"sha256:{partHash}"
                };
                attachments[i] = att.Externalize(_persistFilePath);
            }
        }
        return SendCoreAsync(payload.Text, attachments, cancellationToken);
    }

    /// <summary>宿主（FUI / App）为 <c>read_file</c> 读图片注入转码与缩放器。</summary>
    public void ConfigureImageNormalizer(
        Func<byte[], string, (byte[] Bytes, string MimeType, int Width, int Height, int? OriginalWidth, int? OriginalHeight)>? normalizer)
    {
        if (_engine is PureCSharpAgentEngine { Primitives: ProductionToolDispatcher primitives })
            primitives.ImageNormalizer = normalizer;
    }

    /// <summary>
    /// 宿主按模型实时判断能否收图（如切换模型后探测）；false 时发送层把图片换成文字说明。
    /// null 恢复为会话声明的能力。
    /// </summary>
    public void ConfigureImageCapabilityGate(Func<string?, bool?>? gate)
    {
        if (_engine is PureCSharpAgentEngine engine)
            engine.ImageInput = gate ?? (_ => _supportsImages);
    }

    /// <summary>
    /// 识别由 <see cref="BuildTurnMessages"/> 注入的内核尾部差量注记（工作区路径、动态目录/计划更新）。
    /// 它们在发给模型的原始历史中以 User 角色保持前缀缓存稳定，但不是人类输入的消息。
    /// </summary>
    public static bool IsContextDeltaNote(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        return content.StartsWith("【工作区】\n", StringComparison.Ordinal) ||
               content.StartsWith("【计划已更新】\n", StringComparison.Ordinal) ||
               content.StartsWith("【技能目录已更新】\n", StringComparison.Ordinal) ||
               content.StartsWith("【MCP 服务已更新】\n", StringComparison.Ordinal) ||
               content.StartsWith("【子代理已更新】\n", StringComparison.Ordinal) ||
               content.StartsWith("【扩展提示已更新】\n", StringComparison.Ordinal) ||
               content.StartsWith("【系统提示约束已更新】\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// 识别内核自动注入的后台子代理完成或后台命令完成通知（以 User 角色进入模型上下文，但不是人类输入）。
    /// </summary>
    public static bool IsBackgroundNotificationNote(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        var trimmed = content.AsSpan().TrimStart();
        return trimmed.StartsWith("<subagent_notification", StringComparison.Ordinal) ||
               trimmed.StartsWith("<background_command_completed", StringComparison.Ordinal);
    }

    /// <summary>
    /// restart 入口用：最后一条真实用户消息。
    /// 从引擎历史倒着找，所以应用重启、回合被中断后依然可重发；
    /// 内核自己注入的预算提示与差量注记也是 User 角色，必须按前缀排除，否则 restart 会重发提示词。
    /// </summary>
    public string? LastUserPrompt
    {
        get
        {
            var history = _engine.GetState().History;
            if (history is not { Count: > 0 }) return null;
            for (var i = history.Count - 1; i >= 0; i--)
            {
                var message = history[i];
                if (message.Role != PureAgentRole.User) continue;
                if (string.IsNullOrWhiteSpace(message.Content)) continue;
                if (message.Content.StartsWith("[预算提示]", StringComparison.Ordinal)) continue;
                if (IsBackgroundNotificationNote(message.Content)) continue;
                if (IsContextDeltaNote(message.Content)) continue;
                return message.Content;
            }
            return null;
        }
    }

    public void SetModel(string modelId)
    {
        lock (_gate)
        {
            _modelId = modelId;
        }
        _subagents?.UpdateDefaultModel(modelId);
    }

    /// <summary>
    /// Replaces the HTTP/protocol client without releasing the session lease or
    /// rebuilding history. The caller resolves credentials and owns the new client
    /// until this method succeeds; retired clients remain alive until session close
    /// because optional subagent runtimes may still hold the previous client.
    /// </summary>
    public async Task ReplaceModelClientAsync(
        IPureModelClient modelClient,
        string modelId,
        Func<string?, CancellationToken, Task<long?>>? contextLengthResolver,
        bool supportsImages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (_engine is not PureCSharpAgentEngine engine)
            throw new InvalidOperationException("当前 FUMO 引擎不支持热切换模型端点。");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity != SessionActivity.Idle)
                throw new InvalidOperationException("会话仍在运行；不能切换模型端点。");
        }

        await engine.UpdateModelClientAsync(modelClient, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _modelId = modelId;
            _supportsImages = supportsImages;
        }
        engine.ContextLengthResolver = contextLengthResolver;
        if (_subagents is not null)
        {
            _subagents.UpdateModelClient(modelClient, modelId);
            _subagents.ContextLengthResolver = contextLengthResolver;
        }
        var retired = Interlocked.Exchange(ref _ownedResource, modelClient as IDisposable);
        if (retired is not null) lock (_gate) _retiredResources.Add(retired);
        PersistHistory();
    }

    private volatile string _thinkingLevel = "off";

    /// <summary>设置推理强度（off/low/medium/high/max）；下一轮请求生效。</summary>
    public void SetThinkingLevel(string level)
    {
        _thinkingLevel = string.IsNullOrWhiteSpace(level) ? "off" : level;
    }

    public string ThinkingLevel => _thinkingLevel;
    public string? WorkspaceRoot => _workspaceRoot;

    /// <summary>
    /// Optional host-owned base identity and execution instructions. Null preserves the
    /// coding-agent default. Security policy, project instructions, skills and MCP are
    /// appended independently and remain enforced by the existing dispatch pipeline.
    /// </summary>
    public string? BaseSystemPromptOverride { get; init; }

    /// <summary>
    /// Last structured plan produced by the native <c>update_plan</c> tool. The
    /// TUI uses this as a read-only projection; execution still belongs to the
    /// native engine and is never synthesized by a host.
    /// </summary>
    public string? CurrentPlanSnippet => GetCurrentPlanSnippet();

    /// <summary>可选的外部轮次预算；默认 null，由模型终态或取消结束。</summary>
    public int? MaxIterations
    {
        get => (_engine as PureCSharpAgentEngine)?.MaxIterations;
        set
        {
            if (_engine is PureCSharpAgentEngine pureEngine)
                pureEngine.MaxIterations = value;
        }
    }

    /// <summary>恢复会话时标记“上次运行被中断”，供 UI 提示。</summary>
    public void MarkInterrupted()
    {
        lock (_gate) _lastOutcome = SessionOutcome.Interrupted;
    }

    public NativeCSharpChatSession(
        IPureCSharpAgentEngine engine,
        string? sessionId = null,
        string? modelId = null,
        Func<string?>? extensionPrompt = null,
        Func<IEnumerable<Capability>>? extensionTools = null,
        string? persistFilePath = null,
        bool supportsImages = true,
        SkillRegistry? skills = null,
        McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        string? workspaceRoot = null,
        IDisposable? ownedResource = null, ScriptCatalog? scripts = null,
        string? globalInstructionsRoot = null, int projectInstructionsMaxChars = 32_000, int rulesMaxChars = 8_000)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _ownedResource = ownedResource;
        _scripts = scripts;
        _supportsImages = supportsImages;
        _skills = skills;
        _mcp = mcp;
        _subagents = subagents;
        if (_subagents is not null) _subagents.ProjectInstructionsProvider = BuildProjectInstructionsSection;
        _workspaceRoot = workspaceRoot;
        _globalInstructionsRoot = globalInstructionsRoot;
        ProjectInstructionsMaxChars = projectInstructionsMaxChars;
        RulesMaxChars = rulesMaxChars;
        _extensionPrompt = extensionPrompt;
        _extensionTools = extensionTools;
        _persistFilePath = persistFilePath;
        SessionId = sessionId ?? Guid.NewGuid().ToString("N");
        _modelId = modelId ?? engine.GetState().ModelId;
        RestoreExecutionMode(Permissions.Level switch { ApprovalLevel.Full => "full", ApprovalLevel.Automatic => "auto", ApprovalLevel.Rules => "rules", _ => "manual" });
        if (engine is PureCSharpAgentEngine bound)
        {
            bound.Events.Bind(persistFilePath);
            if (bound.Host?.ApplicationServices is { } services) _retiredResources.Add(bound.Events.Observe(services));
            bound.RefreshView();
            bound.GenerationPrefix = () => new(PureAgentRole.System, _stablePrompt = BuildGenerationPrompt());
            _stablePrompt = bound.GetState().History?.FirstOrDefault(m => m.Role == PureAgentRole.System)?.Content;
            RestoreSelection(bound.Events.LastSelection);
            SyncDiskWatermark();
        }

        if (engine is PureCSharpAgentEngine pureEngine)
        {
            if (pureEngine.Primitives is ProductionToolDispatcher primitives)
            {
                primitives.AskUserHandler = DispatchAskUserAsync;
                primitives.ReplayObservedEvents(pureEngine.Events.Read());
            }
            pureEngine.ApprovalGate = RequestApprovalAsync;
            pureEngine.ImageInput = _ => _supportsImages;
            pureEngine.TakeSteering = TakeSteeringMessage;
            pureEngine.TakeSteeringMessage = TakeSteeringAgentMessage;
            pureEngine.WaitForSteeringAsync = WaitForSteeringSignalAsync;
            pureEngine.ToolCancellationProvider = GetToolCancellationToken;
            pureEngine.OnToolDetachedToBackground = HandleToolDetachedToBackground;
            if (_subagents is not null)
            {
                _subagents.ApprovalGate = pureEngine.ApprovalGate;
                _subagents.ParentMode = () => pureEngine.Mode;
                _subagents.ParentApprovalLevel = () => Permissions.Level;
                _subagents.HistoryProvider = () => pureEngine.GetState().History ?? [];
                _subagents.ParentFrameProvider = () => pureEngine.Events.Frame;
                _subagents.ContextLengthResolver = pureEngine.ContextLengthResolver;
                _subagents.ImageInput = pureEngine.ImageInput;
                _subagents.Progress = progress => Emit(new SessionEvent.SubagentUpdated(
                    progress.JobId, progress.Agent, progress.Kind, progress.Detail, progress.ParentJobId));
                _subagents.OnBackgroundStateChanged = HandleSubagentBackgroundStateChanged;
                _subagents.OnBackgroundCompleted = HandleSubagentBackgroundCompleted;
            }
        }
    }

    /// <summary>便利构造；仍通过同一 PureCSharpAgentEngine 保存历史和驱动工具循环。</summary>
    public NativeCSharpChatSession(
        IPureModelClient modelClient,
        IPureToolDispatcher? toolDispatcher = null,
        int? maxIterations = null,
        string? sessionId = null,
        string? modelId = null,
        Func<string?>? extensionPrompt = null,
        Func<IEnumerable<Capability>>? extensionTools = null,
        string? persistFilePath = null,
        bool supportsImages = true,
        SkillRegistry? skills = null,
        McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        string? workspaceRoot = null,
        string? globalInstructionsRoot = null, int projectInstructionsMaxChars = 32_000, int rulesMaxChars = 8_000)
        : this(new PureCSharpAgentEngine(toolDispatcher, modelClient, maxIterations), sessionId, modelId,
            extensionPrompt, extensionTools, persistFilePath, supportsImages, skills, mcp, subagents, workspaceRoot,
            globalInstructionsRoot: globalInstructionsRoot, projectInstructionsMaxChars: projectInstructionsMaxChars,
            rulesMaxChars: rulesMaxChars)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
    }

    /// <summary>扩展 System 段；未接线时为 null。</summary>
    public Func<string?>? ExtensionPrompt => _extensionPrompt;

    /// <summary>扩展工具（外部能力）；未接线时为 null。</summary>
    public Func<IEnumerable<Capability>>? ExtensionTools => _extensionTools;

    /// <summary>技能注册表；未接线时为 null（不声明 skill 工具）。</summary>
    public SkillRegistry? Skills => _skills;

    /// <summary>MCP 服务器管理器；未配置服务器时为 null 或不含服务器。</summary>
    public McpManager? Mcp => _mcp;

    /// <summary>子代理运行器；未接线时为 null（不声明 subagent 工具）。</summary>
    public INativeSubagentRuntime? Subagents => _subagents;
}
