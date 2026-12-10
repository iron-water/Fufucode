using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core.Backend;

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
        Func<IEnumerable<Capability>>? extensionTools = null, Func<string?>? extensionPrompt = null,
        string? persistFilePath = null, string? apiKey = null,
        bool supportsImages = true, SkillRegistry? skills = null, McpManager? mcp = null,
        INativeSubagentRuntime? subagents = null,
        KernelHost? host = null, Func<bool>? projectTrusted = null)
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
        var timeline = ShadowGitHistory.TryCreateConfigured(
                workspaceRoot, projectRoot, settings.DataRoot,
                current.Fumo?.Checkpoints, host.CheckpointsMode,
                out var shadowHistory, out var shadowReason, workspaces)
            ? new WorkspaceTimeline(shadowHistory!, log, host.CheckpointPerRound, host.RoundCheckpoint)
            : WorkspaceTimeline.Unavailable(log, shadowReason!, host.CheckpointPerRound, host.RoundCheckpoint);
        var parameters = KernelParameters.Load(projectRoot);
        var directoryGrants = host.ManagedWorkspace ? null : new Security.CommandDirectoryGrants();
        var prefixGrants = new Security.CommandPrefixGrants();
        var evaluator = new Security.SecurityPolicyEvaluator(new(settings.DataRoot), workspaceRoot)
        {
            ManagedWorkspaceRoot = host.ManagedWorkspace ? workspaceRoot : null,
            CommandDirectories = directoryGrants,
            CommandPrefixes = prefixGrants
        };
        log.RulesStamp = () => $"1:{host.Allowed}:{host.Permissions.Level}:{evaluator.Store.Revision}";
        var audit = new Security.SecurityAuditStore(settings.DataRoot);
        var authority = new ModelAuthority(() => evaluator.Store.Current.GrantsFor(projectRoot), host.GrantCeiling);
        var scripts = new ScriptCatalog(projectRoot, settings.DataRoot, authority, log, () => host.Permissions,
            projectTrusted: projectTrusted);
        PureCSharpAgentEngine? activeEngine = null;
        var kernelTool = KernelCapability.For(
            log,
            permissions: host.Permissions,
            authority: authority,
            engine: () => activeEngine ?? throw new InvalidOperationException("会话尚未启动。"),
            scripts: scripts,
            compactionThreshold: () => activeEngine?.CompactionThreshold ?? parameters.CompactionThreshold);
        var builtin = new ProductionToolDispatcher(workspaceRoot) { SecurityEvaluator = evaluator, CommandServices = host.ApplicationServices,
            ProcessEnvironment = host.ProcessEnvironment,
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
        builtin.HostExecutionAudit = (call, state, pid) =>
        {
            if (state is "process-started" or "process-exited" or "effects-unknown")
                log.Append(new(state, Call: call, ProcessId: pid,
                    ExternalEffects: ProductionToolDispatcher.Describe(call.Name).ExternalEffects));
        };
        bool discoverSkills = skills is null, discoverMcp = mcp is null;
        skills ??= SkillRegistry.DiscoverLive(projectRoot, authority: authority,
            onChanged: (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}")),
            projectTrusted: projectTrusted);
        skills.Authority ??= authority;
        skills.OnChanged ??= (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}"));
        mcp ??= McpManager.LoadLive(projectRoot, executionRoot: workspaceRoot, projectTrusted: projectTrusted);
        var gateway = new McpGatewayDispatcher(builtin, mcp)
        {
            Authority = authority,
            OnChanged = (action, name, scope) => log.Append(new("mcp-changed", Detail: $"{action}:{scope}:{name}"))
        };
        IEnumerable<Capability> BaseRoutes()
        {
            yield return kernelTool;
            yield return scripts.Tool();
            foreach (var script in scripts.Capabilities) yield return script;
            foreach (var c in builtin.Capabilities) yield return c;
            foreach (var tool in timeline.Tools()) yield return tool;
            // 纯 C# 宿主按会话注入的受管能力（如 Graph）：保留宿主声明的效应与资源锁，严禁覆盖内置原语或元工具。
            if (host.CapabilityProviders is { } hostProviders)
            {
                foreach (var provider in hostProviders())
                {
                    if (provider is null) continue;
                    foreach (var capability in provider.Capabilities)
                    {
                        if (ProductionToolDispatcher.IsBuiltinToolName(capability.Descriptor.Name))
                            throw new InvalidOperationException($"宿主能力 '{capability.Descriptor.Name}' 与 FUMO 内置保留工具同名。");
                        yield return capability;
                    }
                }
            }
            // 扩展自报效应不可信：一律按外部能力登记。
            foreach (var c in extensionTools?.Invoke() ?? [])
                yield return c with
                {
                    Descriptor = c.Descriptor with
                    {
                        Effects = ToolEffect.Unknown,
                        Trust = TrustTier.External,
                        Source = ToolSource.Extension,
                        Origin = c.Descriptor.Origin ?? "extension",
                    }
                };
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
        if (subagents is null)
        {
            var artifactDir = Path.Combine(settings.DataRoot, "subagent-artifacts",
                string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N")[..12] : sessionId);
            var hostSubagentCeiling = !host.Allowed.HasFlag(ToolEffect.Write)
                ? (host.Subagents ?? SubagentPolicy.Default) with
                {
                    AllowedWorkspaces = (host.Subagents ?? SubagentPolicy.Default).AllowedWorkspaces &
                                        ~(SubagentWorkspaceFlags.SharedRw | SubagentWorkspaceFlags.Worktree),
                    AllowedEffects = (host.Subagents ?? SubagentPolicy.Default).AllowedEffects & host.Allowed,
                }
                : host.Subagents is { } hs
                    ? hs with { AllowedEffects = hs.AllowedEffects & host.Allowed }
                    : new SubagentPolicy { AllowedEffects = host.Allowed };
            var hooks = new SubagentHostHooks
            {
                LiveCapabilities = () => BaseRoutes().Where(c => host.Allows(c.Descriptor)).ToArray(),
                TrackParentWrite = timeline.Track,
                RunParentWriteTracked = (call, action, ct) => timeline.RunTrackedAsync(call, action, externalEffects: false, ct),
                ProjectTrust = project =>
                {
                    var metadata = new DesktopMetadataStore(new AppDataLayout(workspaces.Pool.DataRoot));
                    var sourceId = metadata.TryGetProject(project)?.Id;
                    var trusted = sourceId is not null && metadata.GetPreference("project-trust:" + sourceId) == "trust";
                    return (sourceId, trusted);
                },
                GetImageNormalizer = () => builtin.ImageNormalizer,
                CommandServices = host.ApplicationServices,
                // 子代理拥有自己的局部执行周期；仅向父事件日志转发 OS 进程起停以便孤儿进程审计，
                // 不把子代理内部的 dispatching / completed / failed 写入父会话 KernelEventLog。
                HostExecutionAudit = (call, state, pid) =>
                {
                    if (state is "process-started" or "process-exited")
                        builtin.HostExecutionAudit?.Invoke(call, state, pid);
                },
                ProcessEnvironment = host.ProcessEnvironment,
            };
            subagents = new SubagentRuntime(
                client,
                childTools,
                modelId,
                workspaceRoot,
                projectRoot,
                workspaces,
                policyProvider: () => evaluator.Store.Current.Subagents.Intersect(hostSubagentCeiling),
                hooks: hooks,
                artifactDirectory: artifactDir,
                threadsFilePath: string.IsNullOrWhiteSpace(persistFilePath) ? null : persistFilePath + ".subagents.json");
        }
        IEnumerable<Capability> Routes()
        {
            foreach (var c in BaseRoutes()) yield return c;
            if (subagents is { IsActive: true })
                yield return new(subagents.BuildDescriptor(), subagents.DispatchAsync);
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
            extensionPrompt: extensionPrompt,
            extensionTools: extensionTools,
            persistFilePath: persistFilePath,
            supportsImages: supportsImages,
            skills: skills,
            mcp: mcp,
            subagents: subagents,
            workspaceRoot: workspaceRoot,
            ownedResource: client as IDisposable, scripts: scripts,
            globalInstructionsRoot: settings.DataRoot,
            projectInstructionsMaxChars: parameters.ProjectDocMaxChars
                ?? current.Fumo?.ProjectDocMaxChars ?? FumoSettings.DefaultProjectDocMaxChars,
            rulesMaxChars: parameters.RulesMaxChars
                ?? current.Fumo?.RulesMaxChars ?? FumoSettings.DefaultRulesMaxChars);

        chat.RefreshSources = async token =>
        {
            token.ThrowIfCancellationRequested();
            if (discoverSkills) skills.SyncIfChanged();
            if (discoverMcp) await mcp.SyncFromDiskIfChangedAsync(token).ConfigureAwait(false);
            chat.UpdateSources(skills, mcp);
            subagents?.RefreshIfChanged();
        };

        if (!string.IsNullOrWhiteSpace(current.ThinkingLevel) && current.ThinkingLevel != "off")
            chat.SetThinkingLevel(current.ThinkingLevel);

        return chat;
    }

    /// <summary>FUMO 会话的持久化文件相对路径（按项目与会话 id 存放）。</summary>
    public static string SessionFilePath(AppDataLayout layout, string projectId, string sessionId) =>
        Path.Combine(layout.ProjectSessionsDirectory(projectId), "fumo", sessionId + ".jsonl");
}
