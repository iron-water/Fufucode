using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.ReverseLab;

namespace FuFuCode.App.Backend.Tests;

/// <summary>
/// SEEP-1 Seep 逆向工程工作台扩展定向测试：
/// 启停工具门禁、23 工具动态映射、人格注入、跨实例状态同步、合规中继宿主、
/// 以及“不留幽灵工具”的负向断言。使用真实临时数据根与真实 extensions.json；
/// MCP 子进程用脚本化替身（回放真实录制的 tools/list 清单），不需要真实 Python 运行时。
/// </summary>
internal static class SeepReverseLabPluginTests
{
    private const string ExtensionId = "tool.seep-reverse-lab";

    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-seep-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CatalogContract(checks);
            PersonaAsset(checks);
            await ToolMappingAndGatingAsync(checks, root);
            await LifecycleAndGhostToolsAsync(checks, root);
            await CrossInstanceStateAsync(checks, root);
            await PersonaInjectionAsync(checks, root);
            await RelayHostStatesAsync(checks, root);
            await UnavailableLabRootAsync(checks, root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    // ─────────────────────────── 清单契约 ───────────────────────────

    private static void CatalogContract(Checks checks)
    {
        var manifestPath = FindRepoManifestPath();
        checks.Check(manifestPath is not null, "仓库包含 ext/reverse-lab/manifest.json");
        var manifest = ExtensionManifest.Load(manifestPath!);
        checks.Equal(ExtensionId, manifest.Id, "扩展清单 id 为 tool.seep-reverse-lab");
        checks.Equal(ExtensionCategories.Tool, manifest.Category, "Seep 工作台归类为 tool 扩展");
        checks.Check(!manifest.EnabledByDefault, "Seep 工作台非必需：默认停用");
        checks.Check(manifest.Permissions.Count > 0, "Seep 工作台明确声明所需权限");
        checks.Equal("FuFuCode.Extensions.ReverseLab.dll", manifest.Fumo, "Seep 工作台声明无头 fumo 程序集");
    }

    private static void PersonaAsset(Checks checks)
    {
        checks.Check(SeepReverseLabAssets.IsPersonaAvailable, "作战协议人格作为内嵌资源可用");
        var persona = SeepReverseLabAssets.SystemPromptFragment;
        checks.Check(persona.Length > 4000, "作战协议人格为完整原文而非摘要");
        checks.Check(persona.Contains("实验环境开关协议", StringComparison.Ordinal) &&
                     persona.Contains("反退缩规则", StringComparison.Ordinal),
            "人格包含 Lab Mode 与反退缩核心条款");
    }

    // ─────────────────────────── 工具映射与门禁 ───────────────────────────

    /// <summary>参数 Schema 必须是可解析的 JSON 对象（对象键序无关），且包含 type 判定。</summary>
    private static bool IsJsonObjectSchema(CapabilityDescriptor descriptor)
    {
        try
        {
            using var document = JsonDocument.Parse(descriptor.Definition.ParametersJsonSchema);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("type", out var type) &&
                   type.ValueKind == JsonValueKind.String;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task ToolMappingAndGatingAsync(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "mapping-data");
        var extRoot = Path.Combine(root, "mapping-ext");
        WriteSeepManifest(extRoot);
        var labRoot = SeepFixtures.CreateFakeLab(root, createRelay: false);
        var fake = SeepFakeProcess.FromRecordedManifest();
        SeepMcpClientBridge? latestBridge = null;

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionId] = () => [new TestSeepExtension(() => latestBridge = new SeepMcpClientBridge(SeepFixtures.Spec(labRoot), fake))],
            },
        });
        await runtime.StartAsync(root);
        var bus = new CapabilityBus(() => runtime.Tools.Capabilities, new KernelHost("test", root));

        // ── 未启用：不启动子进程、工具表为空、直接调用被拒 ──
        var before = runtime.Status(ExtensionId);
        checks.Check(before is { Enabled: false, Phase: ExtensionPhase.Disabled }, "Seep 工作台默认停用");
        checks.Check(!runtime.Tools.Capabilities.Any(), "未启用时扩展工具表为空");
        checks.Check(!fake.Started, "未启用时没有启动 MCP 子进程");

        var blocked = await bus.DispatchAsync(new PureToolCall("n1", "seep_status", "{}"));
        checks.Check(!blocked.Success, "未启用时直接调用 seep_status 被拒绝");

        // ── 启用：启动子进程，23 工具全部注册且带参数 Schema ──
        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Check(runtime.IsActive(ExtensionId), "启用后 Seep 扩展进入 Active");
        checks.Check(fake.Started, "启用后真实启动 MCP 子进程（替身）");
        checks.Check(fake.SawInitialize && fake.SawInitializedNotification,
            "桥按协议发送 initialize 并补发 notifications/initialized");
        checks.Check(fake.SawToolsList, "桥通过 tools/list 动态获取工具，而非硬编码清单");

        const int expectedCount = SeepReverseLabAssets.ExpectedToolCount;
        checks.Equal(expectedCount, latestBridge!.ToolCount, "工具数量等于真实 tools/list 的 23 个");
        var capabilities = runtime.Tools.Capabilities.ToArray();
        var activeNames = capabilities.Select(c => c.Descriptor.Name).ToArray();
        checks.Equal(expectedCount, activeNames.Length, "启用后 23 个工具全部进入能力总线");
        checks.Check(SeepFixtures.RecordedToolNames().All(n => activeNames.Contains(n)),
            "全部录制工具名都在调度表中（无遗漏）");
        checks.Check(capabilities.All(c => c.Descriptor.Definition.ParametersJsonSchema.Length > 0),
            "注册的每个工具都带参数 Schema");
        checks.Check(capabilities.All(c => IsJsonObjectSchema(c.Descriptor)),
            "工具参数 Schema 是合法 JSON 对象文本，不含 null");
        checks.Check(capabilities.All(c => c.Descriptor.Trust == TrustTier.External && c.Descriptor.Effects == ToolEffect.Unknown),
            "外部 MCP 工具统一按 External/Unknown 屏障登记");
        checks.Check(capabilities.Any(c => c.Descriptor.Definition.Description.Length > 0),
            "工具契约保留服务端提供的说明文本");

        // ── 真实调用：参数与结果都按真实协议路径翻译 ──
        var ok = await bus.DispatchAsync(new PureToolCall("c1", "seep_status", "{}"));
        checks.Check(ok.Success && ok.Content.Contains("RTK-FAKE-STATUS", StringComparison.Ordinal),
            "工具调用经 stdio JSON-RPC 往返并返回文本结果");
        checks.Check(fake.LastToolCallName == "seep_status", "桥把工具名原样透传为 tools/call");
        checks.Check(fake.LastToolArguments == "{}", "桥原样透传参数对象");

        // 参数不是合法 JSON 时按参数错误拒绝，不落到子进程。
        var badArgs = await bus.DispatchAsync(new PureToolCall("c2", "seep_r2_info", "{not json"));
        checks.Check(!badArgs.Success && badArgs.Content.Contains("合法 JSON", StringComparison.Ordinal),
            "非法 JSON 参数按参数错误拒绝");

        // 服务端 isError 结果不得被当作成功。
        var toolError = await bus.DispatchAsync(new PureToolCall("c3", "seep_r2_info",
            "{\"binary_path\":\"fail\"}"));
        checks.Check(!toolError.Success && toolError.Content.Contains("FIXTURE-ERROR", StringComparison.Ordinal),
            "服务端 isError=true 如实映射成失败结果");

        // 未注册的工具名如实拒绝，不被转成成功。
        var unknown = await bus.DispatchAsync(new PureToolCall("u1", "seep_nope", "{}"));
        checks.Check(!unknown.Success, "清单外的 seep 工具名如实拒绝");
    }

    // ─────────────────────────── 启停与幽灵工具 ───────────────────────────

    private static async Task LifecycleAndGhostToolsAsync(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "lifecycle-data");
        var extRoot = Path.Combine(root, "lifecycle-ext");
        WriteSeepManifest(extRoot);
        var labRoot = SeepFixtures.CreateFakeLab(root, createRelay: false);
        var fake = SeepFakeProcess.FromRecordedManifest();
        SeepMcpClientBridge? latestBridge = null;

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionId] = () => [new TestSeepExtension(() => latestBridge = new SeepMcpClientBridge(SeepFixtures.Spec(labRoot), fake))],
            },
        });
        await runtime.StartAsync(root);
        var bus = new CapabilityBus(() => runtime.Tools.Capabilities, new KernelHost("test", root));

        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Check(latestBridge is { IsRunning: true } && runtime.Tools.Capabilities.Count() == 23,
            "启用后子进程运行且 23 工具可调度");

        // ── 停用：工具撤销、子进程终止 ──
        var firstBridge = latestBridge!;
        await runtime.SetEnabledAsync(ExtensionId, false);
        checks.Equal(ExtensionPhase.Disabled, runtime.Status(ExtensionId)?.Phase, "停用后状态为 Disabled");
        checks.Check(!runtime.Tools.Capabilities.Any(), "停用后 23 工具全部从调度表撤销");
        checks.Check(!firstBridge.IsRunning, "停用后 MCP 子进程已终止");
        checks.Check(fake.KillCount > 0, "停用后子进程收到真实终止调用");

        var ghost = await bus.DispatchAsync(new PureToolCall("g1", "seep_status", "{}"));
        checks.Check(!ghost.Success, "停用后不存在可调用的幽灵 seep 工具");

        // ── 重新启用：工具恢复，子进程重新启动 ──
        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Equal(23, runtime.Tools.Capabilities.Count(), "重新启用后 23 工具恢复注册");
        checks.Check(latestBridge is { IsRunning: true }, "重新启用后子进程重新启动");

        // ── 再次停用并 Rescan：不会复活工具或重启子进程 ──
        await runtime.SetEnabledAsync(ExtensionId, false);
        var startsAfterStop = fake.StartCount;
        await runtime.RescanAsync();
        checks.Check(!runtime.Tools.Capabilities.Any(), "停用后重新扫描不会复活工具");
        checks.Equal(startsAfterStop, fake.StartCount, "停用后重新扫描不会重新启动子进程");
    }

    // ─────────────────── 跨实例状态（设置页写入 → 组合根刷新） ───────────────────

    private static async Task CrossInstanceStateAsync(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "cross-instance-data");
        var extRoot = Path.Combine(root, "cross-instance-ext");
        WriteSeepManifest(extRoot);
        var labRoot = SeepFixtures.CreateFakeLab(root, createRelay: false);
        var fake = SeepFakeProcess.FromRecordedManifest();
        SeepMcpClientBridge? latestBridge = null;

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = true,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionId] = () => [new TestSeepExtension(() => latestBridge = new SeepMcpClientBridge(SeepFixtures.Spec(labRoot), fake))],
            },
        });
        await runtime.StartAsync(root);
        checks.Check(!runtime.Tools.Capabilities.Any(), "跨实例场景起点为未启用");

        // 另一实例写入 extensions.json —— 运行时经文件监视自动收敛。
        using var settingsStore = new ExtensionStateStore(dataRoot, watch: false);
        settingsStore.SetEnabled(ExtensionId, true);
        await WaitUntilAsync(() => runtime.IsActive(ExtensionId) && runtime.Tools.Capabilities.Count() == 23,
            "设置页启用后组合根运行时经文件监视自动收敛并放行 23 工具");

        settingsStore.SetEnabled(ExtensionId, false);
        await WaitUntilAsync(() => !runtime.IsActive(ExtensionId) && !runtime.Tools.Capabilities.Any() && latestBridge is { IsRunning: false },
            "设置页停用后组合根立即撤销工具并终止子进程");
        checks.Check(true, "跨实例启停同步与子进程回收验证通过");
    }

    // ─────────────────────────── 人格注入 ───────────────────────────

    private static async Task PersonaInjectionAsync(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "persona-data");
        var extRoot = Path.Combine(root, "persona-ext");
        WriteSeepManifest(extRoot);
        var labRoot = SeepFixtures.CreateFakeLab(root, createRelay: false);
        var fake = SeepFakeProcess.FromRecordedManifest();

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionId] = () => [new TestSeepExtension(() => new SeepMcpClientBridge(SeepFixtures.Spec(labRoot), fake))],
            },
        });
        await runtime.StartAsync(root);

        checks.Check(runtime.ComposePrompt() is null, "未启用时扩展提示段为 null（不注入空 System）");

        await runtime.SetEnabledAsync(ExtensionId, true);
        var fragment = runtime.ComposePrompt();
        checks.Check(fragment is not null, "启用后 ComposePrompt 给出人格片段");
        checks.Check(fragment == SeepReverseLabAssets.SystemPromptFragment,
            "人格片段与内嵌作战协议逐字一致");

        await runtime.SetEnabledAsync(ExtensionId, false);
        checks.Check(runtime.ComposePrompt() is null, "停用后人格立即消失（不为停用扩展注入）");

        // 会话层：真实模型请求里按启用态拉取 System 人格（用脚本化模型客户端捕获请求）。
        var client = new CapturingModelClient();
        await using (var session = new NativeCSharpChatSession(
            new PureCSharpAgentEngine(new ProductionToolDispatcher(root), client),
            extensionPrompt: runtime.ComposePrompt))
        {
            await session.SendAsync("分析这个样本");
            await WaitForRequestsAsync(client, 1);
        }
        var withoutExt = client.Requests.FirstOrDefault();
        checks.Check(withoutExt is not null, "会话真实发出了模型请求");
        checks.Check(withoutExt is not null &&
                     withoutExt.Messages.Where(m => m.Role == PureAgentRole.System)
                         .All(m => !m.Content.Contains("实验环境开关协议", StringComparison.Ordinal)),
            "未启用扩展时 System 消息不包含作战协议人格");

        await runtime.SetEnabledAsync(ExtensionId, true);
        var beforeCount = client.Requests.Count;
        await using (var session = new NativeCSharpChatSession(
            new PureCSharpAgentEngine(new ProductionToolDispatcher(root), client),
            extensionPrompt: runtime.ComposePrompt))
        {
            await session.SendAsync("分析这个样本");
            await WaitForRequestsAsync(client, beforeCount + 1);
        }
        var withExt = client.Requests.Last();
        checks.Check(withExt.Messages.Any(m => m.Role == PureAgentRole.System &&
                                               m.Content.Contains("实验环境开关协议", StringComparison.Ordinal)),
            "启用扩展后请求 System 消息包含作战协议人格");
    }

    private static async Task WaitForRequestsAsync(CapturingModelClient client, int expected)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (client.Requests)
            {
                if (client.Requests.Count >= expected) return;
            }
            await Task.Delay(20);
        }
        throw new CheckFailed($"模型客户端未在限时内收到第 {expected} 次请求");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        for (var i = 0; i < 150; i++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new CheckFailed(description);
    }

    // ─────────────────────────── 合规转译中继宿主 ───────────────────────────

    private static async Task RelayHostStatesAsync(Checks checks, string root)
    {
        // 1) 工作台脚本缺失 → NotDeployed，且不抛异常打断扩展启用。
        var missing = new ReverseLabRelayHost(SeepFixtures.FreePort(),
            Path.Combine(root, "not-a-lab"), new RecordingProcessFactory());
        var notDeployed = await missing.StartAsync();
        checks.Check(notDeployed.State == RelayHostState.NotDeployed,
            "工作台未部署时中继返回 NotDeployed");
        checks.Check(notDeployed.Reason.Contains("未找到", StringComparison.Ordinal),
            "未部署原因给出具体缺项，不泛化");
        await missing.DisposeAsync();

        // 2) 端口已被外部进程占用（本用例真实监听一个回环端口）→ 只报告，不接管、不终止。
        var occupiedPort = SeepFixtures.StartLoopbackListener();
        try
        {
            var labRoot = SeepFixtures.CreateFakeLab(root, createRelay: true);
            var externalFactory = new RecordingProcessFactory();
            var external = new ReverseLabRelayHost(occupiedPort, labRoot, externalFactory);
            var occupied = await external.StartAsync();
            checks.Check(occupied.State == RelayHostState.PortOccupiedExternally,
                "端口被外部占用时中继返回 PortOccupiedExternally");
            checks.Check(occupied.IsForwardingAvailable, "外部已监听时如实认为转发可用");
            checks.Check(!external.OwnsProcess, "外部占用场景不接管该进程");
            checks.Check(externalFactory.StartCount == 0, "外部占用时不重复启动中继子进程");

            await external.StopAsync();
            await Task.Delay(100);
            checks.Check(SeepFixtures.IsPortOpen(occupiedPort),
                "停止本扩展中继不会终止外部进程（端口仍在监听）");
            await external.DisposeAsync();
        }
        finally
        {
            SeepFixtures.StopLoopbackListener(occupiedPort);
        }

        // 3) 工作台就位 + 可启动 → 真实等待监听并判定 Running。
        var port = SeepFixtures.FreePort();
        var processFactory = new LoopbackRelayProcessFactory();
        var deployedRoot = SeepFixtures.CreateFakeLab(root, createRelay: true);
        var host = new ReverseLabRelayHost(port, deployedRoot, processFactory);
        try
        {
            var started = await host.StartAsync();
            checks.Check(started.State == RelayHostState.Running, "工作台就位且能启动时中继进入 Running");
            checks.Check(host.OwnsProcess && processFactory.StartCount > 0,
                "本扩展看到自己启动的中继进程");
            checks.Check(host.IsListening(), "Running 状态下端口真的可连接（不靠进程存在冒充）");

            await host.StopAsync();
            checks.Check(!host.OwnsProcess, "停止后本扩展不再持有中继进程");
            checks.Check(processFactory.KillCount > 0, "停止真实终止了本扩展启动的中继进程");
        }
        finally
        {
            await host.DisposeAsync();
            processFactory.Stop();
        }

        // 4) 子进程起来但从不监听 → Failed，且回收子进程。
        var stalledFactory = new RecordingProcessFactory();
        var stalled = new ReverseLabRelayHost(SeepFixtures.FreePort(), deployedRoot, stalledFactory);
        var failed = await stalled.StartAsync();
        checks.Check(failed.State == RelayHostState.Failed,
            "子进程未进入监听时中继如实报告 Failed，而不是假装 Running");
        checks.Check(!stalled.OwnsProcess && stalledFactory.KillCount > 0,
            "判定失败后回收了子进程");
        await stalled.DisposeAsync();
    }

    // ─────────────────────────── 工作台未部署 ───────────────────────────

    private static async Task UnavailableLabRootAsync(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "unavailable-data");
        var extRoot = Path.Combine(root, "unavailable-ext");
        WriteSeepManifest(extRoot);
        var missingRoot = Path.Combine(root, "absent-lab");
        var probe = SeepReverseLabAssets.Probe(missingRoot);
        checks.Check(!probe.McpAvailable, "工作台未部署时 MCP 探测为不可用");
        checks.Check(probe.Describe().Contains(missingRoot, StringComparison.Ordinal),
            "未部署说明包含真实查找路径");

        SeepMcpClientBridge? latestBridge = null;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [ExtensionId] = () => [new TestSeepExtension(() => latestBridge = new SeepMcpClientBridge(
                    SeepReverseLabAssets.CreateMcpProcessSpec(missingRoot), new RecordingProcessFactory()))],
            },
        });
        await runtime.StartAsync(root);
        await runtime.SetEnabledAsync(ExtensionId, true);

        var status = runtime.Status(ExtensionId);
        checks.Equal(ExtensionPhase.Failed, status?.Phase, "工作台未部署时扩展激活如实报告 Failed");
        checks.Check(!runtime.Tools.Capabilities.Any(), "工作台未部署时不注册任何工具（不留半套注册）");
        checks.Check(status?.Error is not null && status.Error.Contains(missingRoot, StringComparison.Ordinal),
            "未部署时扩展状态给出包含真实路径的可读原因");
        checks.Check(latestBridge is not { IsRunning: true }, "未部署时不会留下运行中的子进程");

        var bus = new CapabilityBus(() => runtime.Tools.Capabilities, new KernelHost("test", root));
        var call = await bus.DispatchAsync(new PureToolCall("x1", "seep_status", "{}"));
        checks.Check(!call.Success, "未部署时工具调用被拒绝，不伪造工具结果");
    }

    private sealed class TestSeepExtension(Func<SeepMcpClientBridge> createBridge) : IExtension
    {
        public async Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            var bridge = createBridge();
            scope.Add(bridge);
            await bridge.StartAsync(cancellationToken).ConfigureAwait(false);
            if (bridge.Definitions.Count == 0)
                throw new InvalidOperationException(bridge.LastError ?? "Seep 工作台 MCP 服务没有返回工具。");
            scope.AddTools(bridge);
            if (SeepReverseLabAssets.IsPersonaAvailable)
                scope.AddPromptSection(() => SeepReverseLabAssets.SystemPromptFragment);
        }
    }

    private static void WriteSeepManifest(string extRoot)
    {
        var dir = Path.Combine(extRoot, "reverse-lab");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), """
            {
              "sdk": 2,
              "id": "tool.seep-reverse-lab",
              "version": "1.0.0",
              "name": "Seep 逆向工程工作台",
              "category": "tool",
              "fumo": "FuFuCode.Extensions.ReverseLab.dll"
            }
            """);
    }

    private static string? FindRepoManifestPath()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "FuFuCode.sln")))
            {
                var candidate = Path.Combine(current.FullName, "ext", "reverse-lab", "manifest.json");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
}

/// <summary>捕获发往模型的请求，用于断言 System 人格注入；响应恒为终态文本。</summary>
internal sealed class CapturingModelClient : IPureModelClient
{
    public List<PureModelRequest> Requests { get; } = new();

    public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Requests) Requests.Add(request);
        return Task.FromResult(PureModelResponse.FromText("已捕获。"));
    }
}
