using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.ReverseLab;

namespace FuFuCode.App.Backend.Tests;

/// <summary>
/// 可选的真实联调探针（不进默认套件，需要本机真实部署 Seep 工作台与 Python）：
///   dotnet run --project tests/FuFuCode.App.Backend.Tests -- --seep-live [labRoot]
///
/// 真实启动 <c>Tool/mcp/seep_mcp_server.py</c> 子进程，验证 C# 桥的
/// initialize / tools/list / tools/call 全程与真实服务端互通，并核对 23 工具。
/// 探针失败即非零退出，不使用替身，不掩盖真实差异。
/// </summary>
internal static class SeepRealMcpProbe
{
    private const string ExtensionId = "tool.seep-reverse-lab";

    public static async Task<int> RunAsync(string? labRoot)
    {
        var probe = SeepReverseLabAssets.Probe(labRoot);
        Console.WriteLine($"[live] labRoot={probe.LabRoot}");
        Console.WriteLine($"[live] rootExists={probe.LabRootExists} mcp={probe.McpServerExists} relay={probe.RelayScriptExists}");
        if (!probe.McpAvailable)
        {
            Console.WriteLine("[live] SKIP 未部署或缺少 " + probe.McpServerPath);
            return 2;
        }

        var root = Path.Combine(Path.GetTempPath(), "seep-live-" + Guid.NewGuid().ToString("N"));
        var dataRoot = Path.Combine(root, "appdata");
        var extRoot = Path.Combine(root, "ext");
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(Path.Combine(extRoot, "reverse-lab"));
        File.WriteAllText(Path.Combine(extRoot, "reverse-lab", "manifest.json"), """
            {
              "sdk": 2,
              "id": "tool.seep-reverse-lab",
              "version": "1.0.0",
              "name": "Seep 逆向工程工作台",
              "category": "tool",
              "fumo": "FuFuCode.Extensions.ReverseLab.dll"
            }
            """);

        var failures = 0;
        void Check(bool condition, string name)
        {
            Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
            if (!condition) failures++;
        }

        try
        {
            SeepMcpClientBridge? latestBridge = null;
            await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
            {
                DataRoot = dataRoot,
                Roots = [extRoot],
                WatchState = false,
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    [ExtensionId] = () => [new LiveSeepExtension(labRoot, b => latestBridge = b)],
                },
            });
            await runtime.StartAsync(root);
            await runtime.SetEnabledAsync(ExtensionId, true);

            var bridge = latestBridge;
            Check(bridge is { IsRunning: true }, "真实启动 MCP 子进程");
            var childPid = bridge?.ProcessId;
            Console.WriteLine("[live] mcpChildPid=" + (childPid?.ToString() ?? "(none)"));
            Check(childPid is > 0, "拿到真实 MCP 子进程 PID");
            Console.WriteLine($"[live] serverInfo={bridge?.ServerInfo} toolCount={bridge?.ToolCount}");
            Check(bridge?.ToolCount == SeepReverseLabAssets.ExpectedToolCount,
                $"真实 tools/list 返回 {SeepReverseLabAssets.ExpectedToolCount} 个工具");

            var caps = runtime.Tools.Capabilities.ToArray();
            Check(caps.Length == bridge?.ToolCount, "全部真实工具进入能力总线");
            Check(caps.All(c => c.Descriptor.Definition.ParametersJsonSchema.Length > 0),
                "真实工具契约都带参数 Schema");

            var bus = new CapabilityBus(() => runtime.Tools.Capabilities, new KernelHost("live", root));
            var status = await bus.DispatchAsync(new PureToolCall("live1", "seep_status", "{}"));
            Console.WriteLine("[live] seep_status => " + Trim(status.Content, 600));
            Check(status.Success, "真实调用 seep_status 成功");
            Check(status.Content.Contains("seep", StringComparison.OrdinalIgnoreCase) ||
                  status.Content.Contains("radare", StringComparison.OrdinalIgnoreCase),
                "seep_status 返回真实工具链信息");

            var missing = await bus.DispatchAsync(new PureToolCall("live2", "seep_r2_info",
                "{\"binary_path\":\"Z:/definitely-missing-fixture.bin\"}"));
            Console.WriteLine("[live] seep_r2_info(missing) isErrorFlag=" + (!missing.Success)
                + " => " + Trim(missing.Content, 200));
            Check(missing.Content.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                  missing.Content.Contains("ERROR", StringComparison.Ordinal),
                "真实服务端对缺失目标的报错原文被完整转述（未被吞掉或改写）");

            await runtime.SetEnabledAsync(ExtensionId, false);
            Check(!runtime.Tools.Capabilities.Any(), "真实停用后工具全部撤销");
            Check(bridge is { IsRunning: false }, "真实停用后子进程终止");
            Check(childPid is { } pid && !ProcessExists(pid), "停用后原 MCP 子进程 PID 已退出（无残留）");

            Console.WriteLine(failures == 0 ? "[live] ALL PASS" : $"[live] FAILURES={failures}");
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[live] 异常：" + error);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class LiveSeepExtension(string? labRoot, Action<SeepMcpClientBridge> capture) : IExtension
    {
        public async Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            var bridge = new SeepMcpClientBridge(labRoot: labRoot);
            capture(bridge);
            scope.Add(bridge);
            await bridge.StartAsync(cancellationToken).ConfigureAwait(false);
            if (bridge.Definitions.Count == 0)
                throw new InvalidOperationException(bridge.LastError ?? "Seep 工作台 MCP 服务没有返回工具。");
            scope.AddTools(bridge);
        }
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text.Replace('\n', ' ') : text[..max].Replace('\n', ' ') + "…";

    /// <summary>指定 PID 是否仍然存活；只读探测，不终止任何进程。</summary>
    private static bool ProcessExists(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
