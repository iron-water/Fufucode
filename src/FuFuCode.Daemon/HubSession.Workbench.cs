using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>工作台操作：命名、压缩、内核指令、检查、自动标题、子代理控制与历史读取。</summary>
internal sealed partial class HubSession
{
    /// <summary>命名不要求空闲（自动标题在回合刚落定时发起），只与其他工作台操作串行。</summary>
    public async Task RenameAsync(string name, bool userSet, CancellationToken cancellationToken,
        bool clearUserSet = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Session.RenameAsync(name.Trim(), cancellationToken).ConfigureAwait(false);
            if (userSet)
            {
                var metadata = _services.Manager.Metadata;
                var presentation = SessionPresentation.Load(metadata, Info.Id);
                SessionPresentation.Save(metadata, Info.Id, presentation with { NameUserSet = true, NameAutoAttempted = true });
            }
            else if (clearUserSet)
            {
                var metadata = _services.Manager.Metadata;
                var presentation = SessionPresentation.Load(metadata, Info.Id);
                if (presentation.NameUserSet || !presentation.NameAutoAttempted)
                    SessionPresentation.Save(metadata, Info.Id, presentation with { NameUserSet = false, NameAutoAttempted = true });
            }
            Info = Describe(Session);
        }
        finally
        {
            _operations.Release();
            RefreshState();
        }
    }

    public Task<string> CompactAsync(bool aggressive, CancellationToken cancellationToken) =>
        MaintainAsync(() => Native("手动上下文压缩").CompactContextAsync(aggressive, cancellationToken), cancellationToken);

    /// <summary>内核种子层指令（在一切 Hook 前拦截）：reload 换代，rollback 回退。</summary>
    public Task KernelAsync(string command, CancellationToken cancellationToken)
    {
        var text = command.Trim().ToLowerInvariant() switch
        {
            "" or "reload" => "/reload",
            "rollback" => "/kernel rollback",
            _ => throw new ArgumentException($"未知内核指令：{command}。可选：reload、rollback。"),
        };
        return MaintainAsync(() => Native("内核指令").SendAsync(text, cancellationToken), cancellationToken);
    }

    public async Task<HostInspection> InspectAsync(CancellationToken cancellationToken)
    {
        var native = Session.Chat as NativeCSharpChatSession;
        var attachments = native?.GetHistoryMessages().Sum(m => m.Images?.Count ?? 0) ?? 0;
        string? thinking = null;
        try { thinking = (await ThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).CurrentLevel; }
        catch (Exception e) when (e is not OperationCanceledException) { }

        long? window = null;
        string? source = null;
        string? unknown = null;
        if (Session.Chat.CurrentModel is { Length: > 0 } model)
        {
            try
            {
                var entry = (await ModelsAsync(cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase));
                if (entry?.ContextLength is > 0)
                {
                    window = entry.ContextLength;
                    source = "端点模型目录";
                }
                else unknown = entry is null ? "端点模型目录未包含当前模型" : "端点模型目录未报告上下文窗口";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                unknown = "端点模型目录不可用：" + e.GetBaseException().Message;
            }
        }
        else unknown = "未选择模型";
        return new(thinking, attachments, window, source, unknown, native?.InspectContext());
    }

    /// <summary>用当前端点为会话起一个标题；返回模型原文，规整由客户端按自己的显示规则做。拿不到端点或模型时返回 null。</summary>
    public async Task<string?> GenerateTitleAsync(HostTitleArgs args, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(args.UserPrompt)) return null;
        CompatibleEndpoint? endpoint;
        lock (_imageGate) endpoint = _endpoint;
        endpoint ??= _services.Manager.Settings.Current.Endpoint;
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.BaseUrl)) return null;
        var model = !string.IsNullOrWhiteSpace(args.PreferredModel) ? args.PreferredModel.Trim()
            : !string.IsNullOrWhiteSpace(Session.Chat.CurrentModel) ? Session.Chat.CurrentModel
            : endpoint.ModelId;
        if (string.IsNullOrWhiteSpace(model)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var key = await _services.Credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, timeout.Token).ConfigureAwait(false);
        var client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, key, model);
        try
        {
            var prompt = Clip(args.UserPrompt, 1200);
            var reply = Clip(args.AssistantReply, 900);
            var system = new PureAgentMessage(PureAgentRole.System,
                "为以下技术对话总结一个简洁准确的会话标题（概括当前核心主题）。要求：使用与用户相同的语言，4到16个汉字（或2到6个英文词），只输出标题本身，不要引号、标点、编号或解释。");
            var user = new PureAgentMessage(PureAgentRole.User, string.IsNullOrWhiteSpace(reply)
                ? $"对话内容：\n{prompt}"
                : $"用户内容：\n{prompt}\n\n最新助手回复：\n{reply}");
            var response = await client.GenerateAsync(new PureModelRequest([system, user], [], ModelId: model), timeout.Token)
                .ConfigureAwait(false);
            return response.Text;
        }
        finally { (client as IDisposable)?.Dispose(); }

        static string Clip(string text, int max)
        {
            var trimmed = text.Trim();
            return trimmed.Length <= max ? trimmed : trimmed[..max];
        }
    }

    public async Task<NativeSubagentControlResult> StopSubagentAsync(string jobId, CancellationToken cancellationToken)
    {
        if (Session.Chat is not NativeCSharpChatSession native) return new(false, "当前会话不支持子代理控制。", jobId);
        try { return await native.StopSubagentAsync(jobId, cancellationToken).ConfigureAwait(false); }
        finally { RefreshState(); }
    }

    public async Task<NativeSubagentControlResult> ResumeSubagentAsync(string jobId, string? prompt,
        CancellationToken cancellationToken)
    {
        if (Session.Chat is not NativeCSharpChatSession native) return new(false, "当前会话不支持子代理控制。", jobId);
        try { return await native.ResumeSubagentAsync(jobId, prompt, background: true, cancellationToken).ConfigureAwait(false); }
        finally { RefreshState(); }
    }

    public Task<HostHistory> HistoryAsync(CancellationToken cancellationToken) => ReadHistoryAsync(cancellationToken);

    public Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(CancellationToken cancellationToken) =>
        MaintainAsync(() => SessionForks.PointsAsync(Session, cancellationToken), cancellationToken);

    /// <summary>分叉出的子会话沿用本会话的工具环境与思考 / 权限承接规则；返回已打开的子会话，由中枢接管。</summary>
    public Task<SessionForkResult> ForkAsync(string entryId, CancellationToken cancellationToken) =>
        MaintainAsync(async () =>
        {
            SessionForkResult? fork = null;
            try
            {
                using (_services.Launches.Use(_services.Launches.Of(Info.Id)))
                    fork = await _services.Manager.ForkAsync(Session, entryId, cancellationToken).ConfigureAwait(false);
                await SessionForks.CarryOverAsync(Session, fork.Session, cancellationToken).ConfigureAwait(false);
                return fork;
            }
            catch
            {
                if (fork is not null) await fork.Session.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }, cancellationToken);

    /// <summary>移动到另一个项目；返回按新位置重新打开的同一会话，本实例随后由中枢卸载。</summary>
    public Task<SessionMoveResult> MoveAsync(HostMoveArgs args, CancellationToken cancellationToken) =>
        MaintainAsync(async () =>
        {
            try
            {
                return await _services.Manager.MoveSessionAsync(Session, args.TargetProjectId, args.TargetPath,
                    args.CreateDirectory, cancellationToken).ConfigureAwait(false);
            }
            catch (ProjectTrustDecisionRequiredException e)
            {
                throw new InvalidOperationException($"目标项目尚未确认信任，请先以该项目启动或信任：{e.Status.ProjectPath}", e);
            }
        }, cancellationToken);

    /// <summary>能力目录与诊断用的运行时事实：本轮声明的工具、扩展、技能、MCP、子代理、项目信任与诊断日志位置。</summary>
    public async Task<HostRuntimeFacts> RuntimeFactsAsync(CancellationToken cancellationToken)
    {
        var native = Session.Chat as NativeCSharpChatSession;
        var dynamicCapabilities = native is null ? null : await native.ListDynamicAsync(cancellationToken).ConfigureAwait(false);
        var extensions = _services.Extensions;
        var mcp = native?.Mcp;
        HostMcp? mcpFacts = null;
        if (mcp is not null)
        {
            mcpFacts = new(mcp.TrustProjectConfig, mcp.ListStatuses().Select(status =>
            {
                var server = status.Config;
                return new HostMcpServer(server.Name, server.Transport, HostMcpTargets.Describe(server), server.Auth?.Type,
                    server.Enabled, status.Connected, status.InFlight);
            }).ToArray(), mcp.ConfigErrors);
        }
        var subagents = native?.Subagents is { IsActive: true } runtime ? runtime.Agents : [];
        return new(
            native?.DeclaredTools.Select(d => d.Name).ToArray(),
            extensions.Tools.ByExtension.Select(item => new HostExtensionTool(item.ExtensionId,
                item.Capability.Descriptor.Definition.Name, item.Capability.Descriptor.Definition.Description)).ToArray(),
            native?.Skills?.All.Select(skill => new HostSkill(skill.Name, skill.Description, skill.DisableModelInvocation)).ToArray() ?? [],
            mcpFacts,
            native?.Subagents is { IsActive: true },
            subagents,
            HostExtension.From(extensions),
            extensions.Catalog.Errors,
            _services.Manager.GetProjectTrustStatus(Session.Project.Path),
            Session.Coordinator.Snapshot.LastResult.ToString(),
            Session.DiagnosticFilePath,
            dynamicCapabilities);
    }

    public Task<string> ManageDynamicAsync(HostManageDynamicArgs args, CancellationToken cancellationToken) =>
        MaintainAsync(() => Native("动态能力管理").ManageDynamicAsync(args.Kind, args.Action, args.Name, args.Scope,
            cancellationToken), cancellationToken);

    public Task<ProjectTrustStatus> SetProjectTrustAsync(ProjectTrustDecision decision, CancellationToken cancellationToken) =>
        MaintainAsync(() => Task.FromResult(_services.Manager.SetProjectTrustDecision(Session.Project.Path, decision)), cancellationToken);

    /// <summary>后端无关的回合摘要：原生 FUMO 从内核事件读取，第三方后端从时间线与会话用量汇总。</summary>
    public HostRunSummary RunSummary()
    {
        if (Session.Chat is NativeCSharpChatSession native)
        {
            var events = native.KernelEvents.Read();
            var output = events.LastOrDefault(e => e.Message?.Role == PureAgentRole.Assistant)?.Message?.Content ?? "";
            var noSideEffects = !events.Any(e => e.Kind == "dispatched" &&
                (e.ExternalEffects || ((e.Effects ?? ToolEffect.Unknown) & ~(ToolEffect.Read | ToolEffect.Session)) != 0));
            var model = events.LastOrDefault(e => e.Frame is not null)?.Frame?.Model ?? Session.Chat.CurrentModel;
            var inputTokens = events.Sum(e => e.Usage?.InputTokens ?? 0);
            var outputTokens = events.Sum(e => e.Usage?.OutputTokens ?? 0);
            return new(output, noSideEffects, model, inputTokens, outputTokens);
        }

        string? lastText = null;
        var anyTool = false;
        lock (_gate)
        {
            foreach (var entry in _timeline.Timeline)
            {
                if (entry.Message is not { Role: FuFuCode.App.Abstractions.MessageRole.Assistant } msg) continue;
                var text = string.Concat(msg.Blocks.OfType<FuFuCode.App.Abstractions.TextBlock>().Select(b => b.Text));
                if (!string.IsNullOrEmpty(text)) lastText = text;
                if (msg.Blocks.OfType<FuFuCode.App.Abstractions.ToolCallBlock>().Any()) anyTool = true;
            }
        }
        var usage = _usage ?? CountUsage();
        return new(
            lastText ?? "",
            !anyTool,
            Session.Chat.CurrentModel,
            usage?.Input.Value ?? 0,
            usage?.Output.Value ?? 0);
    }

    private static readonly HashSet<string> CheckpointKinds =
        ["baseline", "before", "checkpoint", "round-checkpoint", "restore-point", "restored", "replayed"];

    /// <summary>内核的代与工作区检查点，均从本会话事件日志读出。</summary>
    public HostKernelTimeline KernelTimeline()
    {
        var native = Native("内核时间线");
        var events = native.KernelEvents.Read();
        var generations = new List<HostGenerationInfo>();
        foreach (var group in events.GroupBy(e => e.Generation))
        {
            var start = group.First();
            var marker = group.FirstOrDefault(e => e.Kind == "generation");
            generations.Add(new(group.Key, start.Sequence, marker?.Detail ?? (generations.Count == 0 ? "start" : "generation"),
                group.FirstOrDefault(e => e.Frame is not null)?.Frame?.Model));
        }
        var checkpoints = events
            .Where(e => e.Checkpoint is not null && CheckpointKinds.Contains(e.Kind))
            .Select(e => new HostCheckpointInfo(e.Checkpoint!, e.Sequence, e.Generation, e.Kind, e.Call?.Name))
            .ToArray();
        var timeline = native.WorkspaceTimeline;
        return new(events.LastOrDefault()?.Generation ?? 1, generations, checkpoints,
            timeline?.IsAvailable == true, timeline is null ? "当前会话没有工作区时间线。" : timeline.UnavailableReason);
    }

    /// <summary>空闲时还原工作区并告知模型文件已变；撤销点一并返回。</summary>
    public Task<HostCheckpointRestore> RestoreCheckpointAsync(string checkpointId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointId);
        return MaintainAsync(async () =>
        {
            var native = Native("工作区还原");
            var timeline = native.WorkspaceTimeline ?? throw new NotSupportedException("当前会话没有工作区时间线。");
            var undo = await timeline.RestoreToAsync(checkpointId.Trim(), cancellationToken).ConfigureAwait(false);
            native.AddUserContextNote(
                $"用户已把工作区还原到检查点 {Short(checkpointId)}（还原前现场为 {Short(undo)}）。此前读到的文件内容可能已过期，编辑前请重新读取。");
            return new HostCheckpointRestore(undo, ShadowGitHistory.RestoreNotice);
        }, cancellationToken);

        static string Short(string id) => id.Length > 10 ? id[..10] : id;
    }

    private NativeCSharpChatSession Native(string what) =>
        Session.Chat as NativeCSharpChatSession ?? throw new NotSupportedException($"当前会话不支持{what}。");
}
