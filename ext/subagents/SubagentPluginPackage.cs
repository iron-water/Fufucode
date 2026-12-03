using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.Subagents;

/// <summary>可选 Subagent 插件：install 后提供单一、默认开启的子代理能力，无档位选择。</summary>
public sealed class SubagentPluginPackage : IPluginPackage
{
    public const string PluginId = "workspace.subagents";

    public string Id => PluginId;
    public string Version => "1.1.0";

    /// <summary>
    /// 在激活作用域内登记子代理工厂与目录面板；停用或卸载时先注销工厂并取消在途调用，
    /// 等待执行 lease 退出后再释放取消源。
    /// </summary>
    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var generation = new SubagentGeneration();
        var factory = new SubagentFactory(generation, new WorkspaceService(scope.Context.DataRoot ?? Fufucode.Core.FumoDataRoot.Default(),scope.Context.Services));
        NativeSubagentRegistry.Register(factory);
        scope.OnDisposeAsync(async () =>
        {
            NativeSubagentRegistry.Unregister(factory);
            generation.Revoke();
            await generation.DrainAsync(CancellationToken.None).ConfigureAwait(false);
        });
        scope.AddDataPanel(new PluginDataPanel(
            Id,
            "subagents",
            "子代理",
            () => BuildSnapshot(scope.Context.ProjectPath, generation)));
        return Task.CompletedTask;
    }

    private static PluginDataPanelSnapshot BuildSnapshot(string? projectPath, SubagentGeneration generation)
    {
        var registry = AgentRegistry.Discover(projectPath);
        var agents = registry.All;
        var rows = agents
            .Select(agent => $"{agent.Name} [{(agent.Mode == SubagentMode.Patch ? "patch" : "read")}] {agent.Description}")
            .ToArray();
        return new PluginDataPanelSnapshot(
            "子代理",
            [
                new("状态", generation.IsActive ? "已激活" : "已停用"),
                new("代理数", agents.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ],
            rows,
            [
                new PluginPanelAction(
                    "refresh",
                    "刷新目录",
                    _ =>
                    {
                        var latest = AgentRegistry.Discover(projectPath);
                        return ValueTask.FromResult($"已发现 {latest.All.Count} 个子代理");
                    }),
            ]);
    }

    private sealed class SubagentFactory(SubagentGeneration generation,WorkspaceService workspaces) : INativeSubagentFactory
    {
        public INativeSubagentRuntime Create(IPureModelClient modelClient, IPureToolDispatcher capabilities,
            string? defaultModelId, string? workspaceRoot,
            IReadOnlyList<PureToolDefinition> capabilityDefinitions) =>
            new SubagentRuntime(generation, workspaces, modelClient, capabilities, defaultModelId, workspaceRoot,
                capabilityDefinitions);
    }

    private sealed class SubagentRuntime : INativeSubagentRuntime, INativeSubagentDispatcher
    {
        private readonly SubagentGeneration _generation;
        private readonly IPureModelClient _modelClient;
        private readonly IPureToolDispatcher _capabilities;
        private readonly string? _defaultModelId;
        private readonly string? _workspaceRoot;
        private readonly IReadOnlyList<PureToolDefinition> _capabilityDefinitions;
        private SubagentRunner _runner;

        private readonly WorkspaceService _workspaces;
        public SubagentRuntime(SubagentGeneration generation, WorkspaceService workspaces, IPureModelClient modelClient,
            IPureToolDispatcher capabilities, string? defaultModelId, string? workspaceRoot,
            IReadOnlyList<PureToolDefinition> capabilityDefinitions)
        {
            _generation = generation; _workspaces=workspaces;
            _modelClient = modelClient;
            _capabilities = capabilities;
            _defaultModelId = defaultModelId;
            _workspaceRoot = workspaceRoot;
            _capabilityDefinitions = capabilityDefinitions;
            _runner = CreateRunner();
        }

        public IPureToolDispatcher Inner => _capabilities;

        /// <summary>Shutdown 撤销后立即为 false；旧会话的声明与执行都读取这同一状态。</summary>
        public bool IsActive => _generation.IsActive;
        public PureToolDefinition ToolDefinition => SubagentDispatcher.Definition;

        public Func<PureToolCall, CancellationToken, Task<bool>>? ApprovalGate
        {
            get => _runner.ApprovalGate;
            set => _runner.ApprovalGate = value;
        }
        public Func<IReadOnlyList<PureAgentMessage>>? HistoryProvider
        {
            get => _runner.HistoryProvider;
            set => _runner.HistoryProvider = value;
        }
        public Func<PermissionMode>? ParentMode
        {
            get => _runner.ParentMode;
            set => _runner.ParentMode = value;
        }
        public Action<NativeSubagentProgress>? Progress
        {
            get => _progress;
            set => _progress = value;
        }
        private Action<NativeSubagentProgress>? _progress;

        public IPureToolDispatcher Wrap(IPureToolDispatcher inner) =>
            new SubagentDispatcher(inner, _runner) { ActiveProvider = () => IsActive };

        public IReadOnlyList<NativeSubagentDescriptor> Agents =>
            _runner.Agents.Select(agent => new NativeSubagentDescriptor(
                agent.Name, agent.Description, agent.Mode.ToString().ToLowerInvariant())).ToArray();

        /// <summary>撤销后旧会话即使仍拼装提示词，也不再注入子代理目录。</summary>
        public string BuildPromptSection() => IsActive ? _runner.BuildPromptSection() : string.Empty;

        /// <summary>只读 utility 任务：使用内置 explore 代理，失败时返回 null 由调用方回退。</summary>
        public async Task<string?> RunUtilityAsync(string prompt, CancellationToken cancellationToken)
        {
            if (!IsActive || string.IsNullOrWhiteSpace(prompt)) return null;
            try
            {
                var result = await _runner.RunAsync("explore", prompt, null, cancellationToken).ConfigureAwait(false);
                return result.Success ? result.Content?.Trim() : null;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        private SubagentRunner CreateRunner()
        {
            var runner = new SubagentRunner(AgentRegistry.Discover(_workspaceRoot is null ? null : _workspaces.Lookup(_workspaceRoot)?.Identity.ProjectPath ?? _workspaceRoot), _modelClient,
                _capabilities, _defaultModelId, _workspaceRoot, _capabilityDefinitions)
            {
                Lifetime = _generation, Workspaces=_workspaces
            };
            runner.Progress = progress => _progress?.Invoke(new NativeSubagentProgress(
                progress.JobId, progress.Agent, progress.Kind, progress.Detail));
            return runner;
        }
    }
}
