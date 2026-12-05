using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;

namespace Fufucode.Core;

/// <summary>
/// FUMO 原生内核（纯 C# 实现）的会话工厂：
/// 不启动任何外部进程，直接从应用设置中的端点配置构建模型客户端并返回原生会话。
/// 这是默认后端的持久化路径——会话记录由桌面元数据保存，历史由原生引擎维护。
/// </summary>
public static class NativeSessionFactory
{
    /// <summary>
    /// 依据设置创建会话。端点未配置时返回一个可启动但会在发送时报凭据错误的会话，
    /// 由 UI 的设置页引导用户配置；此处不伪造成功。
    /// </summary>
    public static IChatSession Create(AppSettingsStore settings, string? sessionId, string? workspaceRoot,
        IPureToolDispatcher? toolRegistry = null, IPluginSystemPromptProvider? systemPromptProvider = null,
        string? persistFilePath = null, string? apiKey = null,
        Func<IReadOnlyList<IPureToolDispatcher>>? pluginProviders = null,
        bool supportsImages = true, SkillRegistry? skills = null, McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        KernelHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // run_command 的默认 shell、超时等高级设置按存储实时读取（含子代理自建的调度器）。
        Shell.FumoRuntimeSettings.Use(() => settings.Current.Fumo);
        var current = settings.Current;
        IPureModelClient? client = null;
        string? modelId = null;
        if (current.Endpoint is { } endpoint)
        {
            var key = apiKey ?? Environment.GetEnvironmentVariable(endpoint.ApiKeyEnvironmentVariable);
            // 线协议由端点配置决定；未知协议直接报错，不悄悄退回 Chat Completions。
            client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, key, endpoint.ModelId);
            // 端点模型为空时使用设置页当前选择的模型；空字符串不能覆盖 SelectedModel。
            modelId = string.IsNullOrWhiteSpace(endpoint.ModelId) ? current.SelectedModel : endpoint.ModelId;
        }
        else
        {
            modelId = current.SelectedModel;
        }

        host ??= new("chat", Path.GetFullPath(workspaceRoot ?? Environment.CurrentDirectory));
        workspaceRoot = Path.GetFullPath(host.Workspace);
        var workspaces = new WorkspaceService(settings.DataRoot, host.ApplicationServices);
        var identity = host.WorkspaceIdentity ?? workspaces.Lookup(workspaceRoot)?.Identity ?? new(workspaceRoot,null,null,null,workspaceRoot);
        var projectRoot = identity.ProjectPath;
        host = host with { WorkspaceIdentity = identity };
        var log = new KernelEventLog();
        log.Bind(persistFilePath);
        var timeline = new WorkspaceTimeline(new(workspaceRoot, settings.DataRoot, workspaces), log, host.CheckpointPerRound,host.RoundCheckpoint);
        var parameters = KernelParameters.Load(projectRoot);
        var prefixGrants = new Security.CommandPrefixGrants();
        var evaluator = new Security.SecurityPolicyEvaluator(new(settings.DataRoot), workspaceRoot)
            { ManagedWorkspaceRoot = workspaceRoot, CommandPrefixes = prefixGrants };
        log.RulesStamp = () => $"1:{host.Allowed}:{host.Permissions.Level}:{evaluator.Store.Revision}";
        var audit = new Security.SecurityAuditStore(settings.DataRoot);
        var authority = new ModelAuthority(() => evaluator.Store.Current.GrantsFor(projectRoot), host.GrantCeiling);
        var scripts = new ScriptCatalog(projectRoot, settings.DataRoot, authority, log, () => host.Permissions);
        PureCSharpAgentEngine? activeEngine = null;
        var configure = authority.Configure(() => activeEngine ?? throw new InvalidOperationException("会话尚未启动。"));
        var contextRemaining = ContextBudgetCapability.For(log, () => activeEngine?.CompactionThreshold ?? parameters.CompactionThreshold);
        var builtin = new ProductionToolDispatcher(workspaceRoot) { SecurityEvaluator = evaluator, CommandServices = host.ApplicationServices,
            EnforceReadBeforeEdit = true,
            WriteIsolation = call =>
            {
                var policy = evaluator.Store.Current;
                if (!policy.WriteIsolation || policy.DisableIsolationInFullMode && host.Permissions.Level == ApprovalLevel.Full) return null;
                using var args = JsonDocument.Parse(call.ArgumentsJson);
                if (Security.CommandPrefixGrants.IsEscalateRequested(args.RootElement))
                {
                    var cmd = args.RootElement.TryGetProperty("command", out var cmdElem) && cmdElem.ValueKind == JsonValueKind.String
                        ? cmdElem.GetString() ?? string.Empty
                        : string.Empty;
                    if (prefixGrants.Permits(call, cmd)) return null;
                }
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("当前平台不支持 Windows 写入隔离。");
                return new WindowsWriteSandbox(workspaceRoot, settings.DataRoot, policy.WritableRoots);
            } };
        builtin.HostExecutionAudit = (call, state, pid) => log.Append(new(state, Call: call, ProcessId: pid,
            ExternalEffects: ProductionToolDispatcher.Describe(call.Name).ExternalEffects));
        var plugins = new NativeToolComposite(builtin, pluginProviders);
        var catalog = toolRegistry as IPluginToolCatalog ?? plugins;
        bool discoverSkills = skills is null, discoverMcp = mcp is null;
        skills ??= SkillRegistry.DiscoverLive(projectRoot, authority: authority,
            onChanged: (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}")));
        skills.Authority ??= authority;
        skills.OnChanged ??= (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}"));
        mcp ??= McpManager.LoadLive(projectRoot, executionRoot: workspaceRoot);
        var gateway = new McpGatewayDispatcher(builtin, mcp)
        {
            Authority = authority,
            OnChanged = (action, name, scope) => log.Append(new("mcp-changed", Detail: $"{action}:{scope}:{name}"))
        };
        IEnumerable<Capability> BaseRoutes()
        {
            foreach (var managed in scripts.ManagementTools()) yield return managed;
            foreach (var script in scripts.Capabilities) yield return script;
            foreach (var c in builtin.Capabilities) yield return c;
            foreach (var tool in timeline.Tools()) yield return tool;
            yield return ApprovalCapability.For(host.Permissions);
            yield return configure;
            yield return contextRemaining;
            foreach (var c in catalog.ActiveRegistrations)
                yield return new(CapabilityDescriptor.External(new(c.Name, c.Description, c.ParametersJsonSchema), ToolSource.Extension, $"plugin:{c.Capability}"),
                    (toolRegistry ?? plugins).DispatchAsync);
            yield return new(CapabilityDescriptor.External(SkillRegistry.Definition, ToolSource.Meta, "gateway:skill") with
            {
                MaxResultChars = 48 * 1024,
                IsReadOnlyCall = SkillRegistry.IsReadOnlyCall
            }, skills.DispatchAsync);
            yield return new(CapabilityDescriptor.External(McpGatewayDispatcher.Definition, ToolSource.Meta, "gateway:mcp") with
            {
                Pools = [new("mcp", 4)],
                MaxResultChars = 48 * 1024,
                IsReadOnlyCall = McpGatewayDispatcher.IsReadOnlyCall
            }, gateway.DispatchAsync);
        }
        var childBus = new CapabilityBus(BaseRoutes, host) { Observe = entry => log.Append(entry) };
        var childTools = new Security.SecurityToolDispatcher(childBus, evaluator, audit);
        if (subagents is null && client is not null && NativeSubagentRegistry.Factory is { } factory)
            subagents = factory.Create(client, childTools, modelId, workspaceRoot,
                childBus.Catalog().Select(c => c.Definition).ToArray());
        var subagentTool = subagents?.Wrap(childBus);
        IEnumerable<Capability> Routes()
        {
            foreach (var c in BaseRoutes()) yield return c;
            if (subagents is { IsActive: true } && subagentTool is not null)
                yield return new(CapabilityDescriptor.External(subagents.ToolDefinition, ToolSource.Meta, "gateway:subagent") with { Pools = [new("subagents", 4)], MaxResultChars = 48 * 1024 }, subagentTool.DispatchAsync);
        }
        var bus = new CapabilityBus(() => Routes().Select(timeline.Track), host)
        {
            Observe = entry =>
            {
                log.Append(entry);
                if (entry.Kind == "executed") builtin.ObserveToolResult(entry.Call, entry.Result);
            }
        };
        evaluator.Describe = name => bus.Find(name) ?? ProductionToolDispatcher.Describe(name);
        var dispatcher = new Security.SecurityToolDispatcher(bus, evaluator, audit);
        var engine = activeEngine = new PureCSharpAgentEngine(dispatcher, client, host.Budget.Rounds)
            { Host = host, Bus = bus, Primitives = builtin, Events = log, Workspace = timeline, Parameters = parameters, CompactionThreshold = parameters.CompactionThreshold };

        // 上下文压缩阈值来自模型目录声明的真实窗口，而不是写死的字符数。
        // 目录不可用时返回 null，引擎退回物理内存保护。
        if (client is not null && current.Endpoint is { } contextEndpoint &&
            !string.IsNullOrWhiteSpace(contextEndpoint.BaseUrl))
        {
            var baseUrl = contextEndpoint.BaseUrl;
            var api = contextEndpoint.Api;
            var key = apiKey ?? Environment.GetEnvironmentVariable(contextEndpoint.ApiKeyEnvironmentVariable);
            var fallbackModel = modelId;
            engine.ContextLengthResolver = async (requestedModel, cancellationToken) =>
            {
                var target = string.IsNullOrWhiteSpace(requestedModel) ? fallbackModel : requestedModel;
                if (string.IsNullOrWhiteSpace(target)) return null;
                using var catalog = new ModelCatalogClient();
                var entries = await catalog.ListAsync(baseUrl, key, cancellationToken, api).ConfigureAwait(false);
                return entries.FirstOrDefault(entry =>
                    string.Equals(entry.Id, target, StringComparison.OrdinalIgnoreCase))?.ContextLength;
            };
        }
        var chat = new NativeCSharpChatSession(
            engine, sessionId, modelId,
            systemPromptProvider: systemPromptProvider,
            pluginTools: catalog,
            persistFilePath: persistFilePath,
            supportsImages: supportsImages,
            skills: skills,
            mcp: mcp,
            subagents: subagents,
            workspaceRoot: workspaceRoot,
            ownedResource: client as IDisposable, scripts: scripts);

        chat.RefreshSources = async token =>
        {
            token.ThrowIfCancellationRequested();
            if (discoverSkills) skills.SyncIfChanged();
            if (discoverMcp) await mcp.SyncFromDiskIfChangedAsync(token).ConfigureAwait(false);
            chat.UpdateSources(skills, mcp);
        };

        if (!string.IsNullOrWhiteSpace(current.ThinkingLevel) && current.ThinkingLevel != "off")
            chat.SetThinkingLevel(current.ThinkingLevel);

        return chat;
    }

    /// <summary>FUMO 会话的持久化文件相对路径（按项目与会话 id 存放）。</summary>
    public static string SessionFilePath(AppDataLayout layout, string projectId, string sessionId) =>
        Path.Combine(layout.ProjectSessionsDirectory(projectId), "fumo", sessionId + ".jsonl");
}
