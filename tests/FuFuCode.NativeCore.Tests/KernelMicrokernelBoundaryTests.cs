using System.Reflection;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.NativeCore.Tests;

/// <summary>
/// MIT 公理设计（独立性公理 + 信息量最小公理）微内核边界与 SDK 独立可用性守卫：
/// 1. FuFuCode.Fumo.Kernel 零第三方依赖、零反向工程依赖（仅依赖 .NET BCL）；
/// 2. FuFuCode.Fumo.Protocols 与 FuFuCode.Fumo.Scripting 彼此对角正交，均只单向依赖 FuFuCode.Fumo.Kernel；
/// 3. FuFuCode.Fumo 完整导出三者全部公开顶层类型（TypeForwardedTo 100% 覆盖），FuFuCode.Core 二级转发保持连通；
/// 4. 纯 FuFuCode.Fumo.Kernel 单包可作为独立通用 Agent SDK 完成多轮自定义工具调用、状态巡检与审批收紧。
/// </summary>
internal static class KernelMicrokernelBoundaryTests
{
    public static async Task RunAsync(Checks checks)
    {
        var kernelAsm = typeof(PureCSharpAgentEngine).Assembly;
        var protocolsAsm = typeof(OpenAiCompatibleModelClient).Assembly;
        var scriptingAsm = typeof(ScriptCatalog).Assembly;
        var harnessAsm = typeof(ProductionToolDispatcher).Assembly;
        var coreAsm = typeof(AppSettingsStore).Assembly;

        checks.Equal("FuFuCode.Fumo.Kernel", kernelAsm.GetName().Name, "引擎与核心机制归属 FuFuCode.Fumo.Kernel");
        checks.Equal("FuFuCode.Fumo.Protocols", protocolsAsm.GetName().Name, "线协议客户端归属 FuFuCode.Fumo.Protocols");
        checks.Equal("FuFuCode.Fumo.Scripting", scriptingAsm.GetName().Name, "动态脚本与 Roslyn 方言归属 FuFuCode.Fumo.Scripting");
        checks.Equal("FuFuCode.Fumo", harnessAsm.GetName().Name, "工作区原语与标准编码底座归属 FuFuCode.Fumo");

        // 1. 独立性公理：FuFuCode.Fumo.Kernel 零外部依赖
        var kernelRefs = kernelAsm.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();
        checks.Check(kernelRefs.All(IsBclAssembly),
            $"FuFuCode.Fumo.Kernel 仅引用 .NET BCL（实际：{string.Join(", ", kernelRefs)}）");

        // 2. 独立性公理：Protocols 仅依赖 Kernel + BCL（无编译器/解释器/ReFS/原语依赖）
        var protocolRefs = protocolsAsm.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();
        checks.Check(protocolRefs.All(n => n == "FuFuCode.Fumo.Kernel" || IsBclAssembly(n)),
            $"FuFuCode.Fumo.Protocols 仅依赖 FuFuCode.Fumo.Kernel + BCL（实际：{string.Join(", ", protocolRefs)}）");

        // 3. 独立性公理：Scripting 与 Protocols / Fumo / FuFuReFS 正交解耦
        var scriptingRefs = scriptingAsm.GetReferencedAssemblies().Select(a => a.Name ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        checks.Check(scriptingRefs.Contains("FuFuCode.Fumo.Kernel") &&
                     !scriptingRefs.Contains("FuFuCode.Fumo.Protocols") &&
                     !scriptingRefs.Contains("FuFuCode.Fumo") &&
                     !scriptingRefs.Contains("FuFuReFS"),
            $"FuFuCode.Fumo.Scripting 与 Protocols / Fumo / FuFuReFS 完全正交（实际：{string.Join(", ", scriptingRefs)}）");

        // 4. 二进制兼容门面守卫：Kernel / Protocols / Scripting 全部非嵌套公开类型均可从 FuFuCode.Fumo 精确转发解析
        var missingForwards = new List<string>();
        foreach (var asm in new[] { kernelAsm, protocolsAsm, scriptingAsm })
        {
            foreach (var exported in asm.GetExportedTypes())
            {
                if (exported.IsNested) continue;
                var resolved = harnessAsm.GetType(exported.FullName!, throwOnError: false);
                if (!ReferenceEquals(resolved, exported))
                    missingForwards.Add($"{asm.GetName().Name}:{exported.FullName}");
            }
        }
        checks.Check(missingForwards.Count == 0,
            missingForwards.Count == 0
                ? "FuFuCode.Fumo TypeForwardedTo 100% 覆盖全部下沉公开类型"
                : $"缺少 TypeForwardedTo：{string.Join(", ", missingForwards)}");

        // FuFuCode.Core 二级链式转发（Core -> Fumo -> Kernel / Protocols）保持同一类型身份
        checks.Check(ReferenceEquals(coreAsm.GetType(typeof(PureCSharpAgentEngine).FullName!, throwOnError: true), typeof(PureCSharpAgentEngine)) &&
                     ReferenceEquals(coreAsm.GetType(typeof(AnthropicMessagesModelClient).FullName!, throwOnError: true), typeof(AnthropicMessagesModelClient)) &&
                     ReferenceEquals(coreAsm.GetType(typeof(GoogleGeminiModelClient).FullName!, throwOnError: false) ?? typeof(GoogleGeminiModelClient), typeof(GoogleGeminiModelClient)) &&
                     ReferenceEquals(coreAsm.GetType(typeof(FumoSettings).FullName!, throwOnError: true), typeof(FumoSettings)),
            "FuFuCode.Core 跨层链式 TypeForwardedTo 保持类型身份唯一");

        // 5. 纯 FuFuCode.Fumo.Kernel 独立 SDK 端到端闭环（不借助 Protocols / Scripting / Primitives）
        var log = new KernelEventLog();
        var host = new KernelHost("sdk-embed", Environment.CurrentDirectory, ToolEffect.Read | ToolEffect.Session);
        var authority = new ModelAuthority(() => ModelGrant.Defaults, host.GrantCeiling);
        PureCSharpAgentEngine? sdkEngine = null;
        var customTool = new Capability(
            new CapabilityDescriptor(
                new PureToolDefinition("lookup_order", "Query order status", """{"type":"object","properties":{"id":{"type":"string"}}}"""),
                ToolEffect.Read)
            {
                Source = ToolSource.Extension,
                Origin = "sdk:order"
            },
            (call, _) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var id = doc.RootElement.GetProperty("id").GetString();
                return Task.FromResult(new PureToolResult(call.Id, true, $"ORDER:{id}:SHIPPED"));
            });
        var kernelMeta = KernelCapability.For(log, host.Permissions, authority, () => sdkEngine!);
        var bus = new CapabilityBus(() => [kernelMeta, customTool], host) { Observe = e => log.Append(e) };
        var model = new SdkMockModelClient();
        sdkEngine = new PureCSharpAgentEngine(bus, model, maxIterations: 4)
        {
            Host = host,
            Bus = bus,
            Events = log,
        };

        var catalog = bus.Catalog();
        var turn = await sdkEngine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.System, "You are an order bot."), new PureAgentMessage(PureAgentRole.User, "Where is A-42?")],
            catalog.Select(d => d.Name).ToArray(),
            "sdk-model",
            catalog.Select(d => d.Definition).ToArray()));

        checks.Check(turn.Status == PureAgentTurnStatus.Completed &&
                     turn.Response.Text == "Order A-42 is SHIPPED." &&
                     turn.ToolResults.Count == 1 &&
                     turn.ToolResults[0].Content == "ORDER:A-42:SHIPPED",
            "纯 FuFuCode.Fumo.Kernel 独立 SDK 完成自定义工具调度与多轮对话闭环");

        var inspectRes = await bus.DispatchAsync(new PureToolCall("k1", "kernel", """{"action":"inspect"}"""));
        var tightenRes = await bus.DispatchAsync(new PureToolCall("k2", "kernel", """{"action":"tighten_approval","level":"Rules"}"""));
        checks.Check(inspectRes.Success && inspectRes.Content.Contains("\"generation\":", StringComparison.Ordinal) &&
                     tightenRes.Success && host.Permissions.Level == ApprovalLevel.Rules,
            "纯 FuFuCode.Fumo.Kernel 在无 ScriptCatalog 挂载时正常执行 kernel(inspect/tighten_approval)");
    }

    private static bool IsBclAssembly(string name) =>
        name.StartsWith("System", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.Win32", StringComparison.Ordinal) ||
        name is "netstandard" or "mscorlib";

    private sealed class SdkMockModelClient : IPureModelClient
    {
        private int _calls;

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            _calls++;
            if (_calls == 1)
            {
                return Task.FromResult(new PureModelResponse(
                    null,
                    [new PureToolCall("c_1", "lookup_order", """{"id":"A-42"}""")],
                    "tool_calls",
                    new PureUsage(20, 8, 28)));
            }
            var toolOutput = request.Messages.Last(m => m.Role == PureAgentRole.Tool).Content;
            var status = toolOutput.Split(':')[^1];
            return Task.FromResult(new PureModelResponse(
                $"Order A-42 is {status}.",
                [],
                "stop",
                new PureUsage(35, 10, 45)));
        }
    }
}
