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
using Fufucode.Core.Plugins;

namespace Fufucode.Core.Backend;

/// <summary>将原生引擎的流式文本、工具及轮次边界映射到既有桌面会话事件。</summary>
public sealed class NativeCSharpChatSession : IChatSession, IQueuedChatSession, IBackendChatSession, IExecutionModeSession,
    IChatAttachments, IResumableChatSession, IPromptHandledSession, IExtensionUiSession, IPresentationProfiled, IAsyncDisposable, IDisposable
{
    private readonly IPureCSharpAgentEngine _engine;
    private readonly IPluginSystemPromptProvider? _systemPromptProvider;
    private readonly IPluginToolCatalog? _pluginTools;
    private readonly SkillRegistry? _skills;
    private readonly McpManager? _mcp;
    private readonly INativeSubagentRuntime? _subagents;
    private readonly string? _workspaceRoot;
    private readonly object _gate = new();
    private readonly object _persistGate = new();
    private long _lastPersistTimestamp;
    /// <summary>长回合中途落盘的最小间隔：崩溃/强杀最多丢失最近几秒的工具结果。</summary>
    private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(5);

    // 人工确认的超时。60 秒对"看一眼大 diff 再决定"太短，超时即拒绝会让用户
    // 在思考时被静默驳回；放宽到 5 分钟，仍保留超时拒绝的安全语义。
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(5);
    private readonly List<(string Text, IReadOnlyList<PureImageAttachment>? Images)> _queue = [];
    private readonly List<(string Text, IReadOnlyList<PureImageAttachment>? Images)> _steerQueue = [];
    private TaskCompletionSource<bool> _steerSignal = CreateSteerSignal();
    private CancellationTokenSource _backgroundToolsCts = new();
    private readonly List<BackgroundCommandInfo> _backgroundCommands = [];
    private readonly List<string> _pendingContextNotes = [];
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
    public string ExecutionMode { get; private set; } = "manual";
    public event Action<string>? ExecutionModeChanged;
    private volatile bool _supportsImages;
    public bool CanSendImages => _supportsImages;

    /// <summary>图片能力探测在后台完成后回写；不影响已建立会话的历史。</summary>
    internal void SetSupportsImages(bool value) => _supportsImages = value;
    public event Action? PromptHandled;

    // ── 会话内工具审批（复用扩展 UI 请求通道，无外部审批桥） ──
    private readonly Dictionary<string, TaskCompletionSource<(bool Approved, bool ForSession)>> _pendingApprovals =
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
        TaskCompletionSource<(bool Approved, bool ForSession)>? waiter;
        lock (_gate) _pendingApprovals.TryGetValue(request.Id, out waiter);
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
    private async Task<bool> RequestApprovalAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        var mode = ExecutionMode;
        var securityRequired = Security.SecurityToolDispatcher.SecurityApprovalRequired;
        if (mode == "full") return true;
        if (!securityRequired && mode == "auto" && !string.Equals(call.Name, "run_command", StringComparison.Ordinal)) return true;

        var directory = Security.SecurityToolDispatcher.PendingDirectoryApproval;
        var arguments = Security.SecurityContentScanner.Redact(call.ArgumentsJson);
        var payload = directory is null
            ? JsonSerializer.SerializeToElement(new
            {
                securityRequired,
                title = securityRequired ? "安全中心确认" : "工具执行确认",
                message = $"是否允许执行工具 {call.Name}？\n{arguments}",
                toolName = call.Name,
                arguments
            })
            : JsonSerializer.SerializeToElement(new
            {
                securityRequired,
                title = "在工作区外启动命令",
                message = DirectoryApprovalMessage(directory),
                toolName = call.Name,
                arguments,
                directory = directory.Directory,
                shell = directory.Shell,
                command = Security.SecurityContentScanner.Redact(directory.Command),
                // 应答值 "session"：批准这次调用，并允许本会话之后在该目录树内启动命令。
                allowSession = true
            });
        var answer = await DispatchConfirmAsync(payload, !securityRequired, cancellationToken).ConfigureAwait(false);
        if (answer is { Approved: true, ForSession: true }) directory?.RequestSessionGrant();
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
                if (_pendingApprovals.Count == 0 && _steerQueue.Count > 0 && !_stopRequested)
                    pendingSteer = _steerSignal;
            }
            pendingSteer?.TrySetResult(true);
            ExtensionUiRequestClosed?.Invoke(request);
        }
    }

    /// <summary>首行是实际目录（链接解析后），其后是 shell 与原始命令（已脱敏）。</summary>
    private static string DirectoryApprovalMessage(Security.CommandDirectoryApproval directory)
    {
        var message = new StringBuilder().Append("工作区外目录：").Append(directory.Directory);
        if (!string.Equals(directory.RequestedDirectory, directory.Directory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            message.Append("\n请求路径：").Append(directory.RequestedDirectory);
        return message.Append("\nShell：").Append(directory.Shell)
            .Append("\n命令：").Append(Security.SecurityContentScanner.Redact(directory.Command)).ToString();
    }

    public Task SetExecutionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        RestoreExecutionMode(mode);
        PersistHistory(persistEmpty: true);
        ExecutionModeChanged?.Invoke(mode);
        return Task.CompletedTask;
    }

    internal void RestoreExecutionMode(string mode)
    {
        if (mode is not ("manual" or "auto" or "full" or "plan"))
            throw new ArgumentException($"未知执行模式：'{mode}'。", nameof(mode));

        lock (_gate)
        {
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
    /// restart 入口用：最后一条真实用户消息。
    /// 从引擎历史倒着找，所以应用重启、回合被中断后依然可重发；
    /// 内核自己注入的预算提示也是 User 角色，必须按前缀排除，否则 restart 会重发提示词。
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
        IPluginSystemPromptProvider? systemPromptProvider = null,
        IPluginToolCatalog? pluginTools = null,
        string? persistFilePath = null,
        bool supportsImages = true,
        SkillRegistry? skills = null,
        McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        string? workspaceRoot = null,
        IDisposable? ownedResource = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _ownedResource = ownedResource;
        _supportsImages = supportsImages;
        _skills = skills;
        _mcp = mcp;
        _subagents = subagents;
        _workspaceRoot = workspaceRoot;
        _systemPromptProvider = systemPromptProvider;
        _pluginTools = pluginTools;
        _persistFilePath = persistFilePath;
        SessionId = sessionId ?? Guid.NewGuid().ToString("N");
        _modelId = modelId ?? engine.GetState().ModelId;

        if (engine is PureCSharpAgentEngine pureEngine)
        {
            pureEngine.ApprovalGate = RequestApprovalAsync;
            pureEngine.TakeSteering = TakeSteeringMessage;
            pureEngine.TakeSteeringMessage = TakeSteeringAgentMessage;
            pureEngine.WaitForSteeringAsync = WaitForSteeringSignalAsync;
            pureEngine.ToolCancellationProvider = GetToolCancellationToken;
            pureEngine.OnToolDetachedToBackground = HandleToolDetachedToBackground;
            if (_subagents is not null)
            {
                _subagents.ApprovalGate = pureEngine.ApprovalGate;
                _subagents.ParentMode = () => pureEngine.Mode;
                _subagents.HistoryProvider = () => pureEngine.GetState().History ?? [];
                _subagents.Progress = progress => Emit(new SessionEvent.SubagentUpdated(
                    progress.JobId, progress.Agent, progress.Kind, progress.Detail));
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
        IPluginSystemPromptProvider? systemPromptProvider = null,
        IPluginToolCatalog? pluginTools = null,
        string? persistFilePath = null,
        bool supportsImages = true,
        SkillRegistry? skills = null,
        McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        string? workspaceRoot = null)
        : this(new PureCSharpAgentEngine(toolDispatcher, modelClient, maxIterations), sessionId, modelId,
            systemPromptProvider, pluginTools, persistFilePath, supportsImages, skills, mcp, subagents, workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(modelClient);
    }

    /// <summary>当前会话使用的插件人格提供方；未接线时为 null（不注入任何插件人格）。</summary>
    public IPluginSystemPromptProvider? SystemPromptProvider => _systemPromptProvider;

    /// <summary>插件工具注册表；未接线时为 null（只声明内置文件/目录/命令工具）。</summary>
    public IPluginToolCatalog? PluginTools => _pluginTools;

    /// <summary>技能注册表；未接线时为 null（不声明 skill 工具）。</summary>
    public SkillRegistry? Skills => _skills;

    /// <summary>MCP 服务器管理器；未配置服务器时为 null 或不含服务器。</summary>
    public McpManager? Mcp => _mcp;

    /// <summary>子代理运行器；未接线时为 null（不声明 subagent 工具）。</summary>
    public INativeSubagentRuntime? Subagents => _subagents;

    /// <summary>内置工具集合：读取、写入、精确定位编辑、目录列表、正则检索、通配发现、命令执行与任务计划。</summary>
    private static readonly string[] BuiltInToolNames =
        ["read_file", "write_file", "edit_file", "list_dir", "grep_search", "glob_files", "run_command", "update_plan"];

    /// <summary>
    /// 每次请求重新计算可声明工具：内置工具 + 当前门禁放行的插件工具。
    /// 插件停用/卸载后 <see cref="PluginToolRegistry.ActiveToolNames"/> 立即为空，
    /// 下一次请求不再向模型声明这些工具（不留幽灵工具）。
    /// Plan 模式只声明明确只读的内置工具与 update_plan：声明一个必然被拒绝的写工具，
    /// 既浪费输入 Token，也会诱发模型反复尝试无效调用。
    /// </summary>
    public Func<string, bool>? HostToolAllowed { get; set; }

    private IReadOnlyList<string> BuildToolNames()
    {
        var planOnly = IsPlanMode();
        var merged = new List<string>(BuiltInToolNames.Length);
        foreach (var name in BuiltInToolNames)
        {
            if (HostToolAllowed?.Invoke(name) == false) continue;
            if (planOnly && !ProductionToolDispatcher.IsPlanSafeTool(name)) continue;
            merged.Add(name);
        }

        if (!planOnly)
        {
            if (_skills?.HasModelInvocableSkills == true) merged.Add(SkillRegistry.ToolName);
            if (_mcp?.HasServers == true) merged.Add(McpGatewayDispatcher.ToolName);
            if (_subagents is { IsActive: true }) merged.Add(NativeSubagentContract.ToolName);
        }

        // Plan 模式不声明插件工具：第三方工具无法静态证明只读，调度器必然拒绝，
        // 声明它们只会制造无效调用。
        if (planOnly || _pluginTools is not { } pluginTools) return HostToolAllowed is null ? merged : merged.Where(HostToolAllowed).ToList();
        foreach (var name in pluginTools.ActiveToolNames)
        {
            if (HostToolAllowed?.Invoke(name) != false && !merged.Contains(name, StringComparer.Ordinal)) merged.Add(name);
        }
        return HostToolAllowed is null ? merged : merged.Where(HostToolAllowed).ToList();
    }

    /// <summary>当前会话是否处于只读 Plan 模式（非 FUMO 引擎时按 false 处理）。</summary>
    private bool IsPlanMode() =>
        _engine is PureCSharpAgentEngine { Mode: PermissionMode.Plan };

    /// <summary>构建完整的工具动作契约清单（内置 + 技能 + 插件工具的 JSON Schema）。</summary>
    private IReadOnlyList<PureToolDefinition> BuildToolDefinitions()
    {
        var planOnly = IsPlanMode();
        var list = new List<PureToolDefinition>();
        foreach (var definition in ProductionToolDispatcher.GetBuiltinToolDefinitions())
        {
            if (HostToolAllowed?.Invoke(definition.Name) == false) continue;
            if (planOnly && !ProductionToolDispatcher.IsPlanSafeTool(definition.Name)) continue;
            list.Add(definition);
        }

        if (!planOnly)
        {
            if (_mcp?.HasServers == true) list.Add(McpGatewayDispatcher.Definition);
            if (_subagents is { IsActive: true } runtime) list.Add(runtime.ToolDefinition);
            if (_skills?.HasModelInvocableSkills == true) list.Add(SkillRegistry.Definition);
        }

        if (!planOnly && _pluginTools is { } pt)
        {
            foreach (var reg in pt.ActiveRegistrations)
            {
                list.Add(new PureToolDefinition(reg.Name, reg.Description, reg.ParametersJsonSchema));
            }
        }
        return HostToolAllowed is null ? list : list.Where(definition => HostToolAllowed(definition.Name)).ToList();
    }

    /// <summary>
    /// 组装本轮发往模型的消息：包含基础环境规范，并追加插件人格、规划、技能与 MCP 信息。
    /// </summary>
    private IReadOnlyList<PureAgentMessage> BuildTurnMessages(string text, IReadOnlyList<PureImageAttachment>? images = null)
    {
        var basePrompt = BuildBaseSystemPrompt();
        var fragment = _systemPromptProvider?.Current;
        var planSnippet = GetCurrentPlanSnippet();
        var skillsSection = _skills?.BuildPromptSection();
        var systemContent = string.IsNullOrWhiteSpace(fragment) ? basePrompt : $"{basePrompt}\n\n{fragment}";
        // 项目约定（AGENTS.md / CLAUDE.md）是仓库级事实，五个参考后端都会自动带入；
        // 让模型用工具先找一遍只是浪费轮次。
        var projectInstructions = BuildProjectInstructionsSection();

        void AppendSection(string? section)
        {
            if (string.IsNullOrWhiteSpace(section)) return;
            systemContent = string.IsNullOrWhiteSpace(systemContent) ? section : $"{systemContent}\n\n{section}";
        }

        if (_engine is PureCSharpAgentEngine { ToolDispatcher: Security.SecurityToolDispatcher guarded })
        {
            try
            {
                var security = guarded.Evaluator.Store.Current;
                if (security.Enabled && security.ReviewInstructions.Count > 0)
                    AppendSection("安全中心补充建议（用户提供的咨询性指令，不替代工具安全规则）：\n" +
                        string.Join("\n", security.ReviewInstructions));
            }
            catch (Security.SecurityPolicyException) { }
        }
        // Immutable prefix first (Base -> Plugins -> Security -> Project AGENTS.md -> Skills -> MCP -> Subagents),
        // volatile turn state (Plan snapshot) last, so prompt caches stay warm across turns and FUI/App handoffs.
        AppendSection(projectInstructions);
        AppendSection(skillsSection);
        AppendSection(_mcp?.BuildPromptSection());
        AppendSection(_subagents is { IsActive: true } ? _subagents.BuildPromptSection() : null);
        AppendSection(planSnippet);

        // 用户显式 /skill:name：把技能正文注入本轮用户消息。
        var effectiveText = _skills?.ExpandUserInvocation(text) ?? text;
        string[]? contextNotes = null;
        lock (_gate)
        {
            if (_pendingContextNotes.Count > 0)
            {
                contextNotes = _pendingContextNotes.ToArray();
                _pendingContextNotes.Clear();
            }
        }
        if (contextNotes is { Length: > 0 })
        {
            var prefix = string.Join("\n\n", contextNotes);
            effectiveText = string.IsNullOrEmpty(effectiveText) ? prefix : $"{prefix}\n\n{effectiveText}";
        }
        var userMsg = new PureAgentMessage(PureAgentRole.User, effectiveText, Images: images);
        if (string.IsNullOrWhiteSpace(systemContent))
            return [userMsg];
        return
        [
            new PureAgentMessage(PureAgentRole.System, systemContent),
            userMsg,
        ];
    }

    private string BuildBaseSystemPrompt()
    {
        if (!string.IsNullOrWhiteSpace(BaseSystemPromptOverride))
            return BaseSystemPromptOverride.TrimEnd();

        var isWindows = OperatingSystem.IsWindows();
        var osName = isWindows ? "Windows" : (OperatingSystem.IsMacOS() ? "macOS" : "Linux");
        // 每轮按设置重新解析：设置页切换默认 shell 后，下一轮提示与实际执行保持一致。
        var shell = Shell.FumoRuntimeSettings.ResolveDefaultShell(out var shellError);
        var shellName = Shell.CommandShellPrompt.DescribeShell(shell, shellError);

        var sb = new StringBuilder();
        sb.AppendLine("你是运行在 Fufucode 原生内核（FUMO）中的自主编码 Agent。");
        sb.AppendLine($"当前运行环境：{osName}，命令行解释器为 {shellName}。");
        if (!string.IsNullOrWhiteSpace(_workspaceRoot))
            sb.AppendLine($"当前工作区根目录：{_workspaceRoot}");

        sb.AppendLine();
        sb.AppendLine("## 工具使用与工程原则");
        sb.AppendLine("1. 优先使用内置文件工具（read_file、write_file、edit_file、list_dir、grep_search、glob_files）进行文件查阅与编辑，比外部 shell 命令更高效稳定。");
        sb.Append(Shell.CommandShellPrompt.BuildGuidance(shell));
        sb.AppendLine("3. 目标是实际完成代码开发与落地，不只给出空泛方案。");
        sb.AppendLine("4. 当遇到环境缺少某 SDK/工具链（如未安装对应语言编译器）时，不要陷入无限探测循环；应依据任务书规范自主完成核心架构设计、源代码编写、种子数据准备与必要单元测试，并在最终回复中如实说明环境限制与未验证项。");
        sb.AppendLine("5. 验证命令要克制：同一处改动后不要重复运行同一个耗时检查；先跑与改动直接相关的测试，最后再跑一次全量。");
        sb.AppendLine("6. 修改共享模块后，必须重跑覆盖它的既有测试；不要只验证新增路径，旧行为退化要自己发现。");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 自动加载仓库根的 AGENTS.md / CLAUDE.md。项目约定是仓库级事实，
    /// 每个参考后端都会在系统上下文里直接提供；让模型先花工具轮次去找是纯浪费。
    /// 只读根目录第一个存在的文件，限长 32k 字符，避免把超大文档塞满窗口。
    /// </summary>
    private string? BuildProjectInstructionsSection()
    {
        if (string.IsNullOrWhiteSpace(_workspaceRoot)) return null;
        foreach (var name in new[] { "AGENTS.md", "CLAUDE.md" })
        {
            var path = Path.Combine(_workspaceRoot, name);
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path);
                if (text.Length > 32_000)
                {
                    text = text[..24_000] + "\n\n…[项目约定过长，已截断中间部分]…\n\n" +
                           text[^8_000..];
                }
                return $"## 项目约定（自动加载自 {name}）\n{text.Trim()}";
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    private string? GetCurrentPlanSnippet() => (_engine as PureCSharpAgentEngine)?.CurrentPlanSnippet;

    public bool IsStreaming => _engine is IObservablePureCSharpAgentEngine { StreamingEnabled: true };
    public string SessionId { get; }
    public string BackendId => "fumo";
    public string BackendName => "FUMO";
    public BackendPresentationProfile Presentation => BackendPresentationProfile.Fumo;
    public SessionConnection Connection { get { lock (_gate) return _disposed ? SessionConnection.Stopped : SessionConnection.Connected; } }
    public SessionActivity Activity { get { lock (_gate) return _activity; } }
    public SessionOutcome? LastOutcome { get { lock (_gate) return _lastOutcome; } }
    public string? CurrentModel => _modelId;
    public bool CanSend { get { lock (_gate) return !_disposed && _activity != SessionActivity.Cancelling; } }
    public bool CanStop { get { lock (_gate) return _activity is SessionActivity.Running or SessionActivity.Cancelling || _queue.Count > 0 || _steerQueue.Count > 0; } }
    public int QueuedCount { get { lock (_gate) return _queue.Count + _steerQueue.Count; } }
    public SessionEvent.QueueChanged PendingQueue
    {
        get
        {
            lock (_gate)
            {
                var texts = _steerQueue.Concat(_queue).Select(entry => entry.Text).ToArray();
                return new SessionEvent.QueueChanged(texts.Length, texts)
                {
                    Steering = Enumerable.Repeat(true, _steerQueue.Count)
                        .Concat(Enumerable.Repeat(false, _queue.Count)).ToArray()
                };
            }
        }
    }

    private void EmitQueueChanged() => Emit(PendingQueue);
    public event EventHandler<SessionEvent>? Event;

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
        if (string.Equals(call.Name, "run_command", StringComparison.Ordinal))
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
        var command = ExtractCommandPreview(call.ArgumentsJson);
        var info = new BackgroundCommandInfo(call.Id, command, DateTimeOffset.UtcNow);
        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            _backgroundCommands.Add(info);
            snapshot = _backgroundCommands.ToArray();
        }
        NotifyBackgroundCommandsChanged(snapshot, $"命令已转入后台继续运行：{command}");
        _ = ObserveDetachedBackgroundCommandAsync(info, task);
    }

    private async Task ObserveDetachedBackgroundCommandAsync(BackgroundCommandInfo info, Task<PureToolResult> task)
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
        if (error is not null)
        {
            notice = $"$ {info.Command} [后台{error}]";
        }
        else
        {
            var body = result!.Content ?? "";
            if (body.Length > 12_000) body = body[..12_000] + "\n… [后台输出已截断]";
            var state = result.Success ? "完成" : "失败";
            try
            {
                AddUserContextNote(
                    $"<background_command_completed command=\"{info.Command}\" success=\"{(result.Success ? "true" : "false")}\">\n{body}\n</background_command_completed>");
            }
            catch (ObjectDisposedException) { }
            notice = $"$ {info.Command} [后台已{state} · 输出已加入上下文]";
        }
        NotifyBackgroundCommandsChanged(snapshot, notice);
    }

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

    private static string ExtractCommandPreview(string argumentsJson)
    {
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(argumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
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
        return "run_command";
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
        (string Text, IReadOnlyList<PureImageAttachment>? Images) pending;
        lock (_gate)
        {
            if (_steerQueue.Count == 0 || _stopRequested) return null;
            pending = _steerQueue[0];
            _steerQueue.RemoveAt(0);
            if (_steerQueue.Count == 0 && _steerSignal.Task.IsCompleted)
                _steerSignal = CreateSteerSignal();
        }
        EmitQueueChanged();
        return new PureAgentMessage(PureAgentRole.User, pending.Text, Images: pending.Images);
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
            ReplayMessage(MessageRole.User, text);
            // 会话构建请求时动态读取当前启用插件的人格片段（停用插件后下一次请求立即不再携带）。
            PureModelRequest request;
            using (var buildSpan = PerfTracer.Step("context.build"))
            {
                var messages = BuildTurnMessages(text, images);
                var toolDefinitions = BuildToolDefinitions();
                request = new PureModelRequest(
                    messages,
                    BuildToolNames(),
                    _modelId,
                    toolDefinitions,
                    _thinkingLevel == "off" ? null : _thinkingLevel);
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
                        OnRestart = recorder.OnStreamRestart,
                    },
                    OnMessageAppended = message =>
                    {
                        recorder.OnMessageAppended(message);
                        // 工具轮结束后立即尝试落盘（内部有 5 秒节流）：
                        // 长回合被强杀时，已完成的工具结果不应整段丢失。
                        if (message.Role == PureAgentRole.Tool ||
                            (message.Role == PureAgentRole.Assistant && message.ToolCalls is { Count: > 0 }))
                            PersistThrottled();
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
                    { ReasoningContent = result.Response.ReasoningContent });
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
                }
                cts.Dispose();
            }
            if (queueAdvanced) EmitQueueChanged();
        }
    }

    /// <summary>长回合中途的节流落盘；不改变回合终态的完整落盘。</summary>
    private void PersistThrottled()
    {
        if (string.IsNullOrEmpty(_persistFilePath)) return;
        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _lastPersistTimestamp);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < PersistInterval) return;
        Interlocked.Exchange(ref _lastPersistTimestamp, now);
        PersistHistory();
    }

    /// <summary>
    /// 落盘形态：已外置的图片只写引用。内存中的历史保持原样，
    /// 因此本轮请求不必回读磁盘，恢复的会话才按需加载。
    /// </summary>
    private static IReadOnlyList<PureAgentMessage> WithoutInlineImages(IReadOnlyList<PureAgentMessage> history)
    {
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Images is { Count: > 0 } images &&
                images.Any(image => image.FilePath is { Length: > 0 } && image.Base64Data.Length > 0))
            {
                var copy = new List<PureAgentMessage>(history.Count);
                for (var j = 0; j < history.Count; j++)
                {
                    var message = history[j];
                    if (message.Images is { Count: > 0 } imgs)
                    {
                        message = message with
                        {
                            Images = imgs.Select(image => image.FilePath is { Length: > 0 }
                                ? image with { Base64Data = string.Empty }
                                : image).ToArray()
                        };
                    }
                    copy.Add(message);
                }
                return copy;
            }
        }
        return history;
    }

    private void PersistHistory(bool persistEmpty = false)
    {
        if (string.IsNullOrEmpty(_persistFilePath)) return;
        var history = _engine.GetState().History;
        if (!persistEmpty && history is not { Count: > 0 }) return;
        history ??= Array.Empty<PureAgentMessage>();

        var modelId = _modelId;
        var thinkingLevel = _thinkingLevel;
        using var span = PerfTracer.Step("persist.history", "messages", PerfTracer.Invariant(history.Count));
        try
        {
            lock (_persistGate)
            {
                var executionMode = ExecutionMode;
                AtomicJsonFile.Write(_persistFilePath, writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 2);
                    writer.WritePropertyName("messages");
                    // 图片走引用：已外置的消息不再写 base64（恢复时按 FilePath 回取）。
                    JsonSerializer.Serialize(writer, WithoutInlineImages(history));
                    if (modelId is null) writer.WriteNull("modelId");
                    else writer.WriteString("modelId", modelId);
                    writer.WriteString("thinkingLevel", thinkingLevel);
                    writer.WriteString("executionMode", executionMode);
                    writer.WriteString("updatedAtUtc", DateTimeOffset.UtcNow.ToString("O"));
                    writer.WriteEndObject();
                });
                var info = new System.IO.FileInfo(_persistFilePath);
                if (info.Exists)
                {
                    _lastDiskWriteUtc = info.LastWriteTimeUtc;
                    _lastDiskLength = info.Length;
                    if (span.TraceId != 0) span.Tag("bytes", info.Length);
                }
            }
        }
        catch (Exception ex)
        {
            span.Fail(ex.GetType().Name);
            System.Diagnostics.Trace.TraceWarning("Failed to persist FUMO session: {0}", ex);
        }
    }

    internal void ConfigureSharedTurnLock(string? sessionDirectory, string clientName = "fumo")
    {
        _turnLockDirectory = sessionDirectory;
        if (!string.IsNullOrWhiteSpace(clientName)) _turnLockClientName = clientName;
    }

    internal void SyncDiskWatermark()
    {
        if (string.IsNullOrEmpty(_persistFilePath)) return;
        lock (_persistGate)
        {
            try
            {
                var info = new FileInfo(_persistFilePath);
                if (info.Exists)
                {
                    _lastDiskWriteUtc = info.LastWriteTimeUtc;
                    _lastDiskLength = info.Length;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Shared session live sync: when idle, checks whether another client (App or FUI) has updated
    /// the persisted FUMO session file and hot-reloads messages, model, thinking level, and execution mode.
    /// </summary>
    public bool TrySyncFromDiskIfNewer(out IReadOnlyList<PureAgentMessage>? updatedMessages)
    {
        updatedMessages = null;
        if (string.IsNullOrEmpty(_persistFilePath)) return false;
        lock (_gate)
        {
            if (_disposed) return false;
        }
        lock (_persistGate)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(_persistFilePath);
                if (!info.Exists) return false;
                if (info.LastWriteTimeUtc == _lastDiskWriteUtc && info.Length == _lastDiskLength)
                    return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }

            var saved = PersistentSessionManager.LoadNativeMessages(_persistFilePath);
            if (saved is null) return false;

            _engine.RestoreHistory(saved.Messages);
            if (!string.IsNullOrWhiteSpace(saved.ModelId)) SetModel(saved.ModelId);
            if (!string.IsNullOrWhiteSpace(saved.ThinkingLevel)) SetThinkingLevel(saved.ThinkingLevel);
            if (saved.ExecutionMode is "manual" or "auto" or "full" or "plan" &&
                !string.Equals(ExecutionMode, saved.ExecutionMode, StringComparison.Ordinal))
            {
                lock (_gate) ExecutionMode = saved.ExecutionMode;
                if (_engine is PureCSharpAgentEngine pureEngine)
                {
                    pureEngine.Mode = saved.ExecutionMode switch
                    {
                        "plan" => PermissionMode.Plan,
                        "auto" => PermissionMode.AcceptEdits,
                        "full" => PermissionMode.BypassPermissions,
                        _ => PermissionMode.Default,
                    };
                }
                ExecutionModeChanged?.Invoke(saved.ExecutionMode);
            }
            _lastDiskWriteUtc = info.LastWriteTimeUtc;
            _lastDiskLength = info.Length;
            updatedMessages = saved.Messages;
            return true;
        }
    }

    /// <summary>
    /// 从持久化历史恢复引擎上下文。桌面时间线由 <see cref="PersistentSessionManager"/> 生成的
    /// SessionHistory 回放，这里不再发出重复事件（恢复发生在 UI 订阅之前）。
    /// </summary>
    public void RestoreHistory(IReadOnlyList<PureAgentMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        _engine.RestoreHistory(messages);
    }

    /// <summary>当前引擎中的完整历史快照（用于会话条目查询与分叉）。</summary>
    public IReadOnlyList<PureAgentMessage> GetHistoryMessages() =>
        _engine.GetState().History ?? Array.Empty<PureAgentMessage>();

    private void ReplayMessage(MessageRole role, string text)
    {
        var id = Guid.NewGuid().ToString("N");
        Emit(new SessionEvent.MessageStarted(id, role, role == MessageRole.Assistant ? CurrentModel : null, 1));
        Emit(new SessionEvent.BlockStarted(id, 0, MessageBlockKind.Text, null, null));
        Emit(new SessionEvent.TextAppended(id, 0, text));
        Emit(new SessionEvent.BlockFinished(id, 0, new TextBlock(text)));
        Emit(new SessionEvent.MessageFinished(id, new ChatMessage(id, role, null, [new TextBlock(text)], null, true), null));
    }

    // 订阅者异常不应被模型客户端当作运输错误，更不能打断工具或阻止其他订阅者收到终态。
    // 派发前复制订阅者列表，避免在回调期间持有会话锁。
    private void Emit(SessionEvent value)
    {
        EventHandler<SessionEvent>? handlers;
        lock (_gate) handlers = Event;
        if (handlers is null) return;

        foreach (EventHandler<SessionEvent> handler in handlers.GetInvocationList())
        {
            try { handler(this, value); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Native session subscriber: {0}", error); }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task turn;
        CancellationTokenSource? cts;
        string[] cleared;
        lock (_gate)
        {
            if (_disposed) return;
            turn = _activeTurn;
            _stopRequested = true;
            cleared = _steerQueue.Concat(_queue).Select(entry => entry.Text).ToArray();
            _queue.Clear();
            _steerQueue.Clear();
            cts = _activeCts;
            if (cts is not null && _activity != SessionActivity.Cancelling)
                _activity = SessionActivity.Cancelling;
            var oldBg = _backgroundToolsCts;
            _backgroundToolsCts = new CancellationTokenSource();
            try { oldBg.Cancel(); oldBg.Dispose(); } catch (ObjectDisposedException) { }
        }
        if (cleared.Length > 0)
        {
            Emit(new SessionEvent.QueueCleared(cleared));
            Emit(new SessionEvent.QueueChanged(0, []));
        }
        if (cts is not null)
        {
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Cancelling));
            // The owning turn can finish and dispose its CTS after we release _gate.
            // In that case cancellation is already unnecessary; still await the captured task.
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _activeCts?.Cancel();
            try { _backgroundToolsCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task turn;
        lock (_gate) turn = _activeTurn;
        await turn.ConfigureAwait(false);
        if (_mcp is not null)
            await _mcp.DisposeAsync().ConfigureAwait(false);
        // 回合已结束再释放模型客户端，避免关闭请求中途拆掉仍被使用的连接池。
        var owned = Interlocked.Exchange(ref _ownedResource, null);
        owned?.Dispose();
        List<IDisposable> retired;
        lock (_gate)
        {
            retired = [.. _retiredResources];
            _retiredResources.Clear();
        }
        foreach (var resource in retired) resource.Dispose();
    }

    /// <summary>每个模型轮次独立建消息，工具调用通过轮次内索引关联，执行结果通过真实调用 ID 关联。</summary>
    private sealed class RoundRecorder(NativeCSharpChatSession session)
    {
        private string? _messageId;
        private readonly List<MessageBlock> _blocks = new();
        private int? _textIndex;
        private readonly StringBuilder _text = new();
        private int? _thinkingIndex;
        private readonly StringBuilder _thinking = new();
        private readonly Dictionary<int, ToolState> _toolsByIndex = new();
        private readonly Dictionary<string, ToolState> _toolsById = new(StringComparer.Ordinal);
        private UsageInfo? _usage;
        private bool _assistantAppended;

        /// <summary>流被瞬时故障丢弃后重启：关闭半成品消息，下一次增量从新消息开始。</summary>
        public void OnStreamRestart()
        {
            if (_messageId is null) return;
            OnTextDelta("\n\n[流式连接中断，正在重试…]\n\n");
            CloseMessage();
        }

        public void OnUsage(PureUsage usage) => _usage = new UsageInfo
        {
            InputTokens = (int?)usage.InputTokens,
            OutputTokens = (int?)usage.OutputTokens,
            CacheReadTokens = (int?)usage.CacheReadTokens,
            CacheWriteTokens = (int?)usage.CacheWriteTokens,
        };

        public void OnThinkingDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            EnsureMessage();
            if (_thinkingIndex is null)
            {
                _thinkingIndex = _blocks.Count;
                _blocks.Add(new ThinkingBlock(""));
                session.Emit(new SessionEvent.BlockStarted(_messageId!, _thinkingIndex.Value, MessageBlockKind.Thinking, null, null));
            }
            _thinking.Append(delta);
            // 最终文本只在 CloseMessage 物化，增量事件不复制累计内容。
            session.Emit(new SessionEvent.ThinkingAppended(_messageId!, _thinkingIndex.Value, delta));
        }

        public void OnTextDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            EnsureMessage();
            if (_textIndex is null)
            {
                _textIndex = _blocks.Count;
                _blocks.Add(new TextBlock(""));
                session.Emit(new SessionEvent.BlockStarted(_messageId!, _textIndex.Value, MessageBlockKind.Text, null, null));
            }
            _text.Append(delta);
            // 累计文本在消息结束时生成一次快照。
            session.Emit(new SessionEvent.TextAppended(_messageId!, _textIndex.Value, delta));
        }

        public void OnToolCallChunk(int index, string? id, string? name, string argumentsFragment)
        {
            EnsureMessage();
            if (!_toolsByIndex.TryGetValue(index, out var tool))
            {
                tool = new ToolState(_blocks.Count, id ?? $"call_{index}", name ?? "");
                _toolsByIndex.Add(index, tool);
                // 占位只保留块顺序；参数仅在 CloseMessage 物化。
                _blocks.Add(new ToolCallBlock(tool.Id, tool.Name, "", ToolCallStatus.Pending, null, null, false));
                session.Emit(new SessionEvent.BlockStarted(
                    _messageId!, tool.ContentIndex, MessageBlockKind.ToolCall, tool.Id, tool.Name));
            }
            if (!string.IsNullOrEmpty(id) && !tool.HasExplicitId)
            {
                tool.Id = id;
                tool.HasExplicitId = true;
            }
            if (!string.IsNullOrEmpty(name) && tool.Name.Length == 0) tool.Name = name;
            tool.Arguments.Append(argumentsFragment);
            session.Emit(new SessionEvent.ToolCallAppended(_messageId!, tool.ContentIndex, tool.Id, argumentsFragment));
        }

        public void OnMessageAppended(PureAgentMessage message)
        {
            if (message.Role == PureAgentRole.User)
            {
                // 初始输入由 RunTurnAsync 回放；循环追加的 User 则是真实插话。
                CloseMessage();
                session.ReplayMessage(MessageRole.User, message.Content);
                session.PersistHistory();
                return;
            }
            if (message.Role != PureAgentRole.Assistant) return;
            EnsureMessage();
            // 非流式客户端未必产生 delta：仅在缺失时补真实聚合内容。
            if (_thinkingIndex is null && !string.IsNullOrEmpty(message.ReasoningContent))
                OnThinkingDelta(message.ReasoningContent);
            if (_textIndex is null && message.Content.Length > 0) OnTextDelta(message.Content);
            if (message.ToolCalls is { } calls)
            {
                var streamedTools = _toolsByIndex.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
                for (var i = 0; i < calls.Count; i++)
                {
                    var call = calls[i];
                    ToolState tool;
                    if (i < streamedTools.Length)
                    {
                        tool = streamedTools[i];
                    }
                    else
                    {
                        var index = _toolsByIndex.Count == 0 ? 0 : _toolsByIndex.Keys.Max() + 1;
                        OnToolCallChunk(index, call.Id, call.Name, call.ArgumentsJson);
                        tool = _toolsByIndex[index];
                    }
                    tool.Id = call.Id;
                    tool.Name = call.Name;
                    tool.Arguments.Clear().Append(call.ArgumentsJson);
                    // 兜底起点：即使派发回调没到，也能算出真实耗时（派发时 OnToolStarting 仍会补写）。
                    tool.StartedTicks ??= Stopwatch.GetTimestamp();
                    _toolsById[call.Id] = tool;
                }
            }
            _assistantAppended = true;
            // 工具轮等所有真实工具结果到齐后关闭，最终文本轮立即关闭。
            if (_toolsByIndex.Count == 0) CloseMessage();
        }

        public void OnToolStarting(PureToolCall call)
        {
            if (!_toolsById.TryGetValue(call.Id, out var tool)) return;
            tool.Status = ToolCallStatus.Running;
            tool.StartedTicks ??= Stopwatch.GetTimestamp();
            session.Emit(new SessionEvent.ToolCallStatusChanged(
                _messageId!, tool.ContentIndex, tool.Id, ToolCallStatus.Running, null));
        }

        public void OnToolCompleted(PureToolCall call, PureToolResult result)
        {
            if (_toolsById.TryGetValue(call.Id, out var tool)) CompleteTool(tool, result);
        }

        public void OnLegacyToolCompleted(PureToolResult result)
        {
            if (_toolsById.TryGetValue(result.Id, out var tool)) CompleteTool(tool, result);
        }

        private void CompleteTool(ToolState tool, PureToolResult result)
        {
            tool.Status = result.Success ? ToolCallStatus.Completed : ToolCallStatus.Failed;
            tool.Output = result.Content;
            tool.DurationMs = tool.StartedTicks is { } started
                ? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                : null;
            session.Emit(new SessionEvent.ToolCallStatusChanged(
                _messageId!, tool.ContentIndex, tool.Id, tool.Status, result.Content, tool.DurationMs));
            if (_toolsByIndex.Values.All(t => t.Status is ToolCallStatus.Completed or ToolCallStatus.Failed))
                CloseMessage();
        }

        public void Finish(SessionOutcome outcome)
        {
            if (_messageId is null) return;
            foreach (var tool in _toolsByIndex.Values)
            {
                if (tool.Status is not (ToolCallStatus.Pending or ToolCallStatus.Running)) continue;
                tool.Status = outcome == SessionOutcome.Interrupted ? ToolCallStatus.Cancelled : ToolCallStatus.Failed;
                tool.DurationMs = tool.StartedTicks is { } started
                    ? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                    : null;
                session.Emit(new SessionEvent.ToolCallStatusChanged(
                    _messageId, tool.ContentIndex, tool.Id, tool.Status, null, tool.DurationMs));
            }
            CloseMessage();
        }

        private void EnsureMessage()
        {
            if (_messageId is not null && _assistantAppended) CloseMessage();
            if (_messageId is not null) return;
            _messageId = Guid.NewGuid().ToString("N");
            session.Emit(new SessionEvent.MessageStarted(_messageId, MessageRole.Assistant, session.CurrentModel, 0));
        }

        private void CloseMessage()
        {
            if (_messageId is null) return;
            if (_textIndex is { } textIndex) _blocks[textIndex] = new TextBlock(_text.ToString());
            if (_thinkingIndex is { } thinkingIndex) _blocks[thinkingIndex] = new ThinkingBlock(_thinking.ToString());
            foreach (var tool in _toolsByIndex.Values) _blocks[tool.ContentIndex] = tool.Block;
            for (var index = 0; index < _blocks.Count; index++)
                session.Emit(new SessionEvent.BlockFinished(_messageId, index, _blocks[index]));
            session.Emit(new SessionEvent.MessageFinished(_messageId,
                new ChatMessage(_messageId, MessageRole.Assistant, session.CurrentModel, _blocks.ToArray(), _usage, true), _usage));
            _messageId = null;
            _usage = null;
            _blocks.Clear();
            _toolsByIndex.Clear();
            _toolsById.Clear();
            _text.Clear();
            _textIndex = null;
            _thinking.Clear();
            _thinkingIndex = null;
            _assistantAppended = false;
        }

        private sealed class ToolState(int contentIndex, string id, string name)
        {
            public int ContentIndex { get; } = contentIndex;
            public string Id { get; set; } = id;
            public bool HasExplicitId { get; set; }
            public string Name { get; set; } = name;
            public StringBuilder Arguments { get; } = new();
            public ToolCallStatus Status { get; set; } = ToolCallStatus.Pending;
            public string? Output { get; set; }
            /// <summary>实际派发时刻（Stopwatch 时间戳）；尚未开始执行时为 null。</summary>
            public long? StartedTicks { get; set; }
            /// <summary>进入终态时计算的耗时；未执行或旧路径没有起点时为 null。</summary>
            public long? DurationMs { get; set; }
            public ToolCallBlock Block => new(Id, Name, Arguments.Length == 0 ? "{}" : Arguments.ToString(),
                Status, null, Output, Status == ToolCallStatus.Failed, DurationMs);
        }
    }
}
