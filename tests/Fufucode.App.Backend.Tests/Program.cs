namespace Fufucode.App.Backend.Tests;

/// <summary>
/// P1-BACKEND 独立测试入口（不注册到共享 SelfTestRunner）：
///   dotnet run --project tests/Fufucode.App.Backend.Tests
/// 覆盖四后端引擎注册与解析、运行时探测、全局默认后端存取、
/// 会话后端徽标映射、平滑切换、纯 C# 内核契约完整性，
/// CS-2 原生 SSE 流式模型客户端与流式 Agent Loop 调度，
/// 以及 CS-3 会话层实时流式事件接线（NativeCSharpChatSession）。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["call", var tool, "-", "--socket", ComputerObservationTests.FixtureSocket])
            return ComputerObservationTests.Reply(tool, await Console.In.ReadToEndAsync());
        // 测试用假 MCP 服务器（stdio）：测试进程以该参数启动自身。
        if (args.Length >= 1 && args[0] == "--fake-mcp-stdio")
            return await FakeMcpServer.RunStdioAsync();

        // 可选的真实端点探针：不进默认套件（需要网络与凭据）。
        if (args.Length >= 2 && args[0] == "--live-sse")
        {
            var model = args.Length >= 3 ? args[2] : "devin/swe-2";
            var apiKey = args.Length >= 4 ? args[3] : null;
            return await LiveSseProbe.RunAsync(args[1], model, apiKey);
        }

        // 可选的真实端点协议探针：--live-protocol <api> <baseUrl> <model> [apiKey]（花真实额度）。
        if (args.Length >= 4 && args[0] == "--live-protocol")
            return await LiveProtocolProbe.RunAsync(args[1], args[2], args[3], args.Length >= 5 ? args[4] : null);

        // 可选的真实端点原生联网搜索探针：--live-web-search <api> <baseUrl> <model> [apiKey]（花真实额度）。
        if (args.Length >= 4 && args[0] == "--live-web-search")
            return await LiveProtocolProbe.RunWebSearchAsync(args[1], args[2], args[3], args.Length >= 5 ? args[4] : null);

        // 可选的真实端点 Agent Loop 探针：验证 FUMO 在本机网关上完成多轮工具循环。
        if (args.Length >= 3 && args[0] == "--live-agent-loop")
        {
            // 参数：--live-agent-loop <baseUrl> <model> [apiKey]
            var liveModel = args.Length >= 3 ? args[2] : "group/auto-glm-5-3-flash";
            var liveKey = args.Length >= 4 ? args[3] : null;
            return await LiveAgentLoopProbe.RunAsync(args[1], liveModel, liveKey);
        }

        // 可选的真实端点会话层探针：验证 NativeCSharpChatSession 的实时事件序列。
        if (args.Length >= 2 && args[0] == "--live-session")
        {
            var model = args.Length >= 3 ? args[2] : "devin/swe-2";
            var apiKey = args.Length >= 4 ? args[3] : null;
            return await NativeChatSessionStreamingTests.RunLiveAsync(args[1], model, apiKey);
        }

        // 可选的真实联调探针：真实启动 seep MCP 子进程（需本机部署工作台 + Python）。
        if (args.Length >= 1 && args[0] == "--seep-live")
        {
            return await SeepRealMcpProbe.RunAsync(args.Length >= 2 ? args[1] : null);
        }

        // 可选的真实联调探针：真实启动 compliance-relay 中继（需本机部署工作台 + Python）。
        if (args.Length >= 1 && args[0] == "--seep-relay-live")
        {
            return await SeepRealRelayProbe.RunAsync(args.Length >= 2 ? args[1] : null);
        }

        var checks = new Checks();
        try
        {
            if (args.Length == 1 && args[0] == "--plugin-capability-only")
            {
                await PluginCapabilityTests.RunAsync(checks);
                Console.WriteLine("插件能力门禁：" + checks.Passed + " 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--plugin-dist-only")
            {
                await PluginDistributionInstallTests.RunAsync(checks);
                Console.WriteLine("扩展分发与加载：" + checks.Passed + " 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--updates-only")
            {
                await AppUpdateServiceTests.RunAsync(checks);
                await UpdateDiscoveryTests.RunAsync(checks);
                await SelfUpdateTests.RunAsync(checks);
                Console.WriteLine("\n部署与更新通道通过：" + checks.Passed + " 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--session-only")
            {
                await NativeChatSessionStreamingTests.RunAsync(checks);
                Console.WriteLine($"\n会话层通过：{checks.Passed} 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--protocols-only")
            {
                await NativeProtocolClientTests.RunAsync(checks);
                Console.WriteLine($"\n原生协议通过：{checks.Passed} 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--shell-only")
            {
                await CommandShellTests.RunAsync(checks);
                Console.WriteLine($"\n命令解释器通过：{checks.Passed} 项断言");
                return 0;
            }
            if (args.Length == 1 && args[0] == "--long-horizon-only")
            {
                await LongHorizonTests.RunAsync(checks);
                Console.WriteLine($"\n长程能力通过：{checks.Passed} 项断言");
                return 0;
            }
            BackendContractTests.Run(checks);
            SessionPdfExportTests.Run(checks);
            DefaultBackendTests.Run(checks);
            SessionBadgeTests.Run(checks);
            SessionSwitchTests.Run(checks);
            await PureCSharpContractTests.RunAsync(checks);
            await CommandShellTests.RunAsync(checks);
            await NativeProtocolClientTests.RunAsync(checks);
            PluginMarketplaceTests.Run(checks);
            await PluginCapabilityTests.RunAsync(checks);
            await PluginDistributionInstallTests.RunAsync(checks);
            await PluginDependencyTests.RunAsync(checks);
            await AppUpdateServiceTests.RunAsync(checks);
            await UpdateDiscoveryTests.RunAsync(checks);
            await SelfUpdateTests.RunAsync(checks);
            await ModelCatalogTests.RunAsync(checks);
            await SeepReverseLabPluginTests.RunAsync(checks);
            await SseProtocolTests.RunAsync(checks);
            await ModelClientStreamingTests.RunAsync(checks);
            await StreamingLoopTests.RunAsync(checks);
            await LongHorizonTests.RunAsync(checks);
            await NativeChatSessionStreamingTests.RunAsync(checks);
            Console.WriteLine($"\n全部通过：{checks.Passed} 项断言");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
