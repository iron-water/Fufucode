using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using Fufucode.Extensions.BrowserUse;
using Fufucode.Extensions.ComputerUse;

namespace Fufucode.App.Backend.Tests;

/// <summary>
/// 扩展能力的动态启停、服务重激活与权限门禁定向测试：
/// 未启用不注入工具、启用后解锁、停用后立即撤销（不留幽灵工具）、
/// 宿主桥提供/撤回自动触发扩展重激活、Win32 截图/输入用可注入替身。
/// </summary>
internal static class PluginCapabilityTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-capability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await BrowserUseLifecycle(checks, root);
            await ComputerUseLifecycle(checks, root);
            await ComputerObservationTests.RunAsync(checks);
            await RetiredAutoDevIsolation(checks, root);
            await ContributionLifecycle(checks, root);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task BrowserUseLifecycle(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "browser-ext");
        var dataRoot = Path.Combine(root, "browser-data");
        WriteManifest(extRoot, "browser-use", """
            {
              "sdk": 2,
              "id": "agent.browser-use",
              "version": "1.0.0",
              "name": "Browser Use 浏览器控制",
              "category": "agent",
              "fumo": "Fufucode.Extensions.BrowserUse.dll"
            }
            """);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["agent.browser-use"] = () => [new BrowserUseExtension()],
            },
        });
        await runtime.StartAsync(root);
        var bus = new CapabilityBus(() => runtime.Tools.Capabilities, new KernelHost("test", root));
        var cdpCall = new PureToolCall("c1", BrowserUseTools.CdpTool, "{\"method\":\"Runtime.evaluate\"}");

        // 1. 默认停用：不注入工具，调用被拒绝
        checks.Check(!runtime.IsActive("agent.browser-use"), "Browser Use 默认未启用");
        checks.Check(!runtime.Tools.Capabilities.Any(), "停用时扩展工具集为空");
        var blocked = await bus.DispatchAsync(cdpCall);
        checks.Check(!blocked.Success, "未启用时直接调用 CDP 被能力总线拒绝");

        // 2. 提供宿主桥并启用：解锁 CDP / evaluate / navigate
        var bridge = new FakeBridge();
        var bridgeLease = await runtime.ProvideAsync<BrowserUseBridge>(bridge);
        await runtime.SetEnabledAsync("agent.browser-use", true);
        checks.Check(runtime.IsActive("agent.browser-use"), "启用后 Browser Use 扩展进入 Active");

        var activeNames = runtime.Tools.Capabilities.Select(c => c.Descriptor.Name).ToArray();
        checks.Check(activeNames.Contains(BrowserUseTools.CdpTool) &&
                     activeNames.Contains(BrowserUseTools.EvaluateTool) &&
                     activeNames.Contains(BrowserUseTools.NavigateTool),
            "启用后 CDP / evaluate / navigate 动作契约全部注册");
        checks.Check(runtime.Tools.Capabilities.All(c => c.Descriptor.Definition.ParametersJsonSchema.Length > 0),
            "注册的动作契约都带有参数 Schema");

        var executed = await bus.DispatchAsync(cdpCall);
        checks.Check(executed.Success && executed.Content.Contains("Runtime.evaluate", StringComparison.Ordinal),
            "启用后 CDP 调用转发到宿主桥并返回结果");

        // 3. 撤回宿主桥：BrowserUseExtension 监听 Optional 服务，自动重激活并撤回内置浏览器工具
        await bridgeLease.DisposeAsync();
        checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == BrowserUseTools.CdpTool),
            "撤回宿主浏览器桥后扩展自动重激活并撤回 CDP 工具");

        // 重新提供桥后恢复
        await using var bridgeLease2 = await runtime.ProvideAsync<BrowserUseBridge>(bridge);
        checks.Check(runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == BrowserUseTools.CdpTool),
            "重新提供宿主桥后 CDP 工具自动恢复");

        // 4. 停用：立即撤销工具，不留幽灵工具
        await runtime.SetEnabledAsync("agent.browser-use", false);
        checks.Check(!runtime.IsActive("agent.browser-use"), "停用后状态退出 Active");
        checks.Check(!runtime.Tools.Capabilities.Any(), "停用后 CDP 工具全部撤销");
        var ghost = await bus.DispatchAsync(cdpCall);
        checks.Check(!ghost.Success, "停用后不存在可调用的幽灵 CDP 工具");

        // 5. 未接线桥时直接调用工具类如实报告未接线
        var unwired = new BrowserUseTools(null, null);
        var unwiredResult = await unwired.ExecuteAsync(new PureToolCall("u1", BrowserUseTools.CdpTool, "{\"method\":\"X\"}"),
            CancellationToken.None);
        checks.Check(!unwiredResult.Success && unwiredResult.Content.Contains("尚未接线", StringComparison.Ordinal),
            "未接线宿主桥时 CDP 调用如实报告未接线");
    }

    private static async Task ComputerUseLifecycle(Checks checks, string root)
    {
        // A. ExtensionRuntime 启停生命周期验证（动态注册与撤销，不留幽灵工具）
        var extRoot = Path.Combine(root, "computer-ext");
        var dataRoot = Path.Combine(root, "computer-data");
        WriteManifest(extRoot, "computer-use", """
            {
              "sdk": 2,
              "id": "agent.computer-use",
              "version": "1.3.0",
              "name": "Computer Use 电脑操控",
              "category": "agent",
              "fumo": "Fufucode.Extensions.ComputerUse.dll"
            }
            """);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["agent.computer-use"] = () => [new ComputerUseExtension()],
            },
        });
        await runtime.StartAsync(root);
        checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == ComputerUseTools.ScreenshotTool),
            "Computer Use 未启用时屏幕截图工具不注入");

        await runtime.SetEnabledAsync("agent.computer-use", true);
        var active = runtime.Tools.Capabilities.Select(c => c.Descriptor.Name).ToArray();
        checks.Check(active.Contains(ComputerUseTools.ScreenshotTool) &&
                     active.Contains(ComputerUseTools.MouseTool) &&
                     active.Contains(ComputerUseTools.KeyboardTool),
            "启用后截图/鼠标/键盘工具全部注册");
        checks.Check(runtime.Panels.For("agent.computer-use").Any(p => p.PanelId == "computer-use"),
            "启用后注册电脑操控状态面板");

        await runtime.SetEnabledAsync("agent.computer-use", false);
        checks.Check(!runtime.Tools.Capabilities.Any(), "停用后电脑操控工具全部撤销");
        checks.Check(!runtime.Panels.For("agent.computer-use").Any(), "停用后状态面板同步撤销");

        // B. 工具行为与路由规则（可注入替身，不触碰真实桌面）
        var shotsDir = Path.Combine(root, "shots");
        var computer = new ComputerUseTools(outputDirectory: shotsDir,
            backends: [new Win32ComputerUseBackend(new FakeScreenCapture(), new FakeInput())]);
        var bus = new CapabilityBus(() => computer.Capabilities, new KernelHost("test", root));

        if (!OperatingSystem.IsWindows())
        {
            var refused = await bus.DispatchAsync(new PureToolCall("s1", ComputerUseTools.ScreenshotTool,
                "{\"deliveryMode\":\"foreground\"}"));
            checks.Check(!refused.Success && refused.Content.Contains("仅支持 Windows", StringComparison.Ordinal),
                "非 Windows 平台的 Win32 截图如实报告不可用");
            Console.WriteLine("SKIP Win32 截图/鼠标/键盘替身执行：仅 Windows");
        }
        else
        {
            var shot = await bus.DispatchAsync(new PureToolCall("s1", ComputerUseTools.ScreenshotTool,
                "{\"deliveryMode\":\"foreground\"}"));
            checks.Check(shot.Success && shot.Content.Contains("屏幕截图成功", StringComparison.Ordinal), "截图工具经替身成功执行");
            var files = Directory.Exists(shotsDir) ? Directory.GetFiles(shotsDir, "*.png") : Array.Empty<string>();
            checks.Check(files.Length == 1, "截图按真实路径落盘到输出目录");

            var region = await bus.DispatchAsync(new PureToolCall("s2", ComputerUseTools.ScreenshotTool,
                "{\"left\":10,\"top\":20,\"width\":200,\"height\":100,\"deliveryMode\":\"foreground\"}"));
            checks.Check(region.Success, "带区域的截图同样成功");
        }

        // 参数校验：错误参数不得被当作成功。
        var bad = await bus.DispatchAsync(new PureToolCall("s3", ComputerUseTools.MouseTool, "{\"action\":\"move\"}"));
        checks.Check(!bad.Success && bad.Content.Contains("参数错误", StringComparison.Ordinal),
            "缺少坐标的鼠标动作按参数错误拒绝");

        if (OperatingSystem.IsWindows())
        {
            var click = await bus.DispatchAsync(new PureToolCall("s4", ComputerUseTools.MouseTool,
                "{\"action\":\"click\",\"x\":12,\"y\":34,\"deliveryMode\":\"foreground\"}"));
            checks.Check(click.Success, "合法鼠标点击执行成功");

            var backgroundClick = await bus.DispatchAsync(new PureToolCall("s4b", ComputerUseTools.MouseTool,
                "{\"action\":\"click\",\"x\":12,\"y\":34}"));
            checks.Check(!backgroundClick.Success && backgroundClick.Content.Contains("后台鼠标动作需要", StringComparison.Ordinal),
                "后台鼠标没有窗口目标时拒绝，不触碰真实鼠标");

            var hotkey = await bus.DispatchAsync(new PureToolCall("s5", ComputerUseTools.KeyboardTool,
                "{\"action\":\"hotkey\",\"keys\":[\"Ctrl\",\"S\"],\"deliveryMode\":\"foreground\"}"));
            checks.Check(hotkey.Success, "组合键执行成功");

            var capabilities = await bus.DispatchAsync(new PureToolCall("s6", ComputerUseTools.CapabilitiesTool, "{}"));
            checks.Check(capabilities.Success && capabilities.Content.Contains("后台", StringComparison.Ordinal),
                "能力查询报告后台与前台通道");
        }

        // 注入式后台后端：验证窗口身份和 deliveryMode 会沿调用链传递
        var backgroundBackend = new FakeComputerBackend();
        var routed = new ComputerUseTools(backends: [backgroundBackend]);
        var routedResult = await routed.ExecuteAsync(new PureToolCall("s7", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":4,\"y\":5,\"processId\":42,\"windowId\":99,\"deliveryMode\":\"background\"}"),
            CancellationToken.None);
        checks.Check(routedResult.Success && backgroundBackend.LastMouse?.Context.DeliveryMode == ComputerUseDeliveryMode.Background &&
                     backgroundBackend.LastMouse.Context.Target?.ProcessId == 42 &&
                     backgroundBackend.LastMouse.Context.Target.WindowId == 99,
            "后台后端收到精确窗口目标且保持后台投递模式");

        // 混合路由：后台默认优先 CUA，前台/可见优先 Sky；显式 route 是固定而不是偏好。
        var cua = new FakeComputerBackend(ComputerUseBackendKind.CuaDriver);
        var sky = new FakeComputerBackend(ComputerUseBackendKind.Sky);
        var hybrid = new ComputerUseTools(backends: new IComputerUseBackend[] { sky, cua });
        await hybrid.ExecuteAsync(new PureToolCall("r1", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":1,\"y\":2,\"processId\":7,\"windowId\":8,\"deliveryMode\":\"background\"}"),
            CancellationToken.None);
        checks.Check(cua.LastMouse?.Context is not null && cua.MouseCalls == 1 && sky.MouseCalls == 0,
            "后台动作优先 CUA 后端");
        await hybrid.ExecuteAsync(new PureToolCall("r2", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":1,\"y\":2,\"deliveryMode\":\"foreground\"}"),
            CancellationToken.None);
        checks.Check(sky.MouseCalls == 1 && cua.MouseCalls == 1,
            "前台动作优先 Sky 后端");
        await hybrid.ExecuteAsync(new PureToolCall("r3", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":1,\"y\":2,\"processId\":7,\"windowId\":8,\"deliveryMode\":\"background\",\"route\":\"sky\"}"),
            CancellationToken.None);
        checks.Check(sky.MouseCalls == 2 && cua.MouseCalls == 1,
            "显式 route=sky 固定使用 Sky，不静默切到 CUA");

        var lostReply = new FakeComputerBackend { MouseResult = new(false, "lost reply", ErrorCode: "process_failed") };
        var spare = new FakeComputerBackend(ComputerUseBackendKind.Sky);
        var safe = new ComputerUseTools(backends: [lostReply, spare]);
        var uncertain = await safe.ExecuteAsync(new("uncertain", ComputerUseTools.MouseTool,
            """{"action":"click","processId":7,"windowId":8,"x":2,"y":3}"""), CancellationToken.None);
        checks.Check(!uncertain.Success && lostReply.MouseCalls == 1 && spare.MouseCalls == 0,
            "已尝试的点击即使遗失回执也不会转给第二个后端重放");

        var desk = new FakeScreenCapture();
        var physical = new FakeInput();
        var onlyDesktop = new ComputerUseTools(backends: [new Win32ComputerUseBackend(desk, physical)]);
        var shotTarget = await onlyDesktop.ExecuteAsync(new("scopedShot", ComputerUseTools.ScreenshotTool,
            """{"deliveryMode":"foreground","processId":7,"windowId":8}"""), CancellationToken.None);
        var keyTarget = await onlyDesktop.ExecuteAsync(new("scopedKey", ComputerUseTools.KeyboardTool,
            """{"deliveryMode":"foreground","action":"key","key":"A","processId":7,"windowId":8}"""), CancellationToken.None);
        checks.Check(!shotTarget.Success && !keyTarget.Success && desk.Calls.Count == 0 && physical.Calls.Count == 0,
            "绑定窗口的截图与输入都不得悄悄落到全桌面");

        // 虚拟光标：成功鼠标动作更新注册表；纯状态层不产生系统输入。
        var cursors = new ComputerUseVirtualCursorRegistry();
        var cursorPlugin = new ComputerUseTools(backends: [new FakeComputerBackend(ComputerUseBackendKind.CuaDriver)],
            cursorRegistry: cursors);
        await cursorPlugin.ExecuteAsync(new PureToolCall("r4", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":11,\"y\":22,\"processId\":7,\"windowId\":8,\"agentId\":\"agent-a\"}"),
            CancellationToken.None);
        var cursor = cursors.Snapshot.Single();
        checks.Check(cursor.AgentId == "agent-a" && Math.Abs(cursor.X - 11) < 0.001 && Math.Abs(cursor.Y - 22) < 0.001 &&
                     !cursor.IsPressed && cursor.TargetWindow == "7:8",
            "成功动作同步虚拟光标位置、释放态与目标窗口");

        // 按下态必须在动作执行期间可见
        var slowCursors = new ComputerUseVirtualCursorRegistry();
        var slowBackend = new FakeComputerBackend(ComputerUseBackendKind.CuaDriver) { MouseDelay = TimeSpan.FromMilliseconds(150) };
        var slowPlugin = new ComputerUseTools(backends: [slowBackend], cursorRegistry: slowCursors);
        var slowTask = slowPlugin.ExecuteAsync(new PureToolCall("r5", ComputerUseTools.MouseTool,
            "{\"action\":\"click\",\"x\":3,\"y\":4,\"processId\":7,\"windowId\":8,\"agentId\":\"agent-b\"}"),
            CancellationToken.None);
        await Task.Delay(40);
        checks.Check(slowCursors.Snapshot.Single().IsPressed,
            "点击执行期间虚拟光标显示按下态");
        await slowTask;
        checks.Check(!slowCursors.Snapshot.Single().IsPressed,
            "点击完成后虚拟光标恢复释放态");

        // 权限开关：关闭后如实拒绝，而不是伪装成功。
        var locked = new ComputerUseTools(new FakeScreenCapture(), new FakeInput())
        {
            ScreenCaptureEnabled = false, InputSimulationEnabled = false,
        };
        var lockedShot = await locked.ExecuteAsync(new PureToolCall("l1", ComputerUseTools.ScreenshotTool, "{}"),
            CancellationToken.None);
        checks.Check(!lockedShot.Success && lockedShot.Content.Contains("已关闭", StringComparison.Ordinal),
            "截图开关关闭时如实报告不可执行");
        var lockedKey = await locked.ExecuteAsync(new PureToolCall("l2", ComputerUseTools.KeyboardTool,
            "{\"action\":\"key\",\"key\":\"A\"}"), CancellationToken.None);
        checks.Check(!lockedKey.Success, "输入开关关闭时拒绝键盘模拟");

        var gate = new ComputerUseOperationGate();
        await using var first = await gate.EnterAsync("test-input");
        var waiting = gate.EnterAsync("test-input").AsTask();
        checks.Check(!waiting.IsCompleted, "相同输入资源的并发调用会等待前一个动作释放");
        await first.DisposeAsync();
        await using var second = await waiting;
        checks.Check(second is not null, "输入资源释放后下一调用获得独占权");
    }

    private static async Task RetiredAutoDevIsolation(Checks checks, string root)
    {
        var dataRoot = Path.Combine(root, "legacy-autodev");
        var extRoot = Path.Combine(root, "legacy-autodev-ext");
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(extRoot);
        // 旧版 plugins.json 不得自动变成 extensions.json 中的启用状态
        File.WriteAllText(Path.Combine(dataRoot, "plugins.json"), """
            {"version":1,"states":{"automation.auto-dev":{"id":"automation.auto-dev","isInstalled":true,"isEnabled":true}}}
            """);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
        });
        await runtime.StartAsync(root);
        checks.Check(runtime.Status("automation.auto-dev") is null && !runtime.IsActive("automation.auto-dev"),
            "内建 AutoDev 不进入扩展运行时，旧 plugins.json 不制造第二执行所有者");
        checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "autodev_status"),
            "旧状态文件不会向扩展工具总线注入 AutoDev 工具");
    }

    /// <summary>自定义端挂载点贡献生命周期：停用/启用可逆回收。</summary>
    private static async Task ContributionLifecycle(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "contrib-ext");
        var dataRoot = Path.Combine(root, "contrib-data");
        WriteManifest(extRoot, "sketch", """
            {
              "sdk": 2,
              "id": "tool.sketch",
              "version": "1.0.0",
              "name": "草图",
              "faces": { "app": "Sketch.dll" }
            }
            """);

        var composerRegistry = new Contributions<string>();
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["tool.sketch"] = () => [new ComposerOnlyExtension()],
            },
        });
        runtime.Register(composerRegistry);
        await runtime.StartAsync(root);

        checks.Check(!composerRegistry.For("tool.sketch").Any(), "未启用时端挂载点没有草图入口");

        await runtime.SetEnabledAsync("tool.sketch", true);
        checks.Equal("绘制草图", composerRegistry.For("tool.sketch").Single(), "启用后输入栏出现草图入口");

        await runtime.SetEnabledAsync("tool.sketch", false);
        checks.Check(!composerRegistry.For("tool.sketch").Any(), "停用后草图入口自动撤回");

        await runtime.SetEnabledAsync("tool.sketch", true);
        checks.Equal("绘制草图", composerRegistry.For("tool.sketch").Single(), "重新启用后草图入口恢复");
    }

    private sealed class ComposerOnlyExtension : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.Add(scope.Require<Contributions<string>>().Add(scope.Context.Id, "绘制草图"));
            return Task.CompletedTask;
        }
    }

    private static void WriteManifest(string root, string folder, string json)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }

    /// <summary>可控的截图替身：返回固定 PNG 负载，不访问真实桌面。</summary>
    private sealed class FakeScreenCapture : IComputerScreenCapture
    {
        public List<ScreenRect> Calls { get; } = new();

        public Task<ScreenCaptureResult> CaptureAsync(ScreenRect bounds, CancellationToken cancellationToken = default)
        {
            Calls.Add(bounds);
            byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
            var width = bounds.Width ?? 640;
            var height = bounds.Height ?? 480;
            return Task.FromResult(new ScreenCaptureResult(true, png, width, height, null));
        }
    }

    /// <summary>可控的输入替身：记录调用，不触碰真实鼠标键盘。</summary>
    private sealed class FakeInput : IComputerInput
    {
        public List<string> Calls { get; } = new();

        public bool Move(int x, int y) { Calls.Add($"move:{x},{y}"); return true; }
        public bool Click(int x, int y, MouseButton button) { Calls.Add($"click:{button}:{x},{y}"); return true; }
        public bool DoubleClick(int x, int y) { Calls.Add($"double:{x},{y}"); return true; }
        public bool Scroll(int delta) { Calls.Add($"scroll:{delta}"); return true; }
        public bool TypeText(string text) { Calls.Add("type:" + text.Length); return true; }
        public bool PressKey(string key) { Calls.Add("key:" + key); return true; }
        public bool Hotkey(IReadOnlyList<string> keys) { Calls.Add("hotkey:" + string.Join("+", keys)); return true; }
    }

    /// <summary>可控的后台电脑后端替身：记录精确窗口目标，不驱动真实桌面。</summary>
    private sealed class FakeComputerBackend : IComputerUseBackend
    {
        public FakeComputerBackend(ComputerUseBackendKind kind = ComputerUseBackendKind.CuaDriver) => Kind = kind;

        public ComputerUseBackendKind Kind { get; }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool SupportsBackground => Kind != ComputerUseBackendKind.Win32;
        public bool SupportsForeground => true;
        public ComputerUseMouseRequest? LastMouse { get; private set; }
        public int MouseCalls { get; private set; }
        public TimeSpan MouseDelay { get; init; }
        public ComputerUseBackendResult MouseResult { get; init; } = new(true, "fake mouse");

        public Task<ComputerUseBackendResult> CaptureAsync(ComputerUseCaptureRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ComputerUseBackendResult(true, "fake capture", [0x89, (byte)'P', (byte)'N', (byte)'G'], 1, 1));

        public async Task<ComputerUseBackendResult> MouseAsync(ComputerUseMouseRequest request,
            CancellationToken cancellationToken = default)
        {
            LastMouse = request;
            MouseCalls++;
            if (MouseDelay > TimeSpan.Zero) await Task.Delay(MouseDelay, cancellationToken);
            return MouseResult;
        }

        public Task<ComputerUseBackendResult> KeyboardAsync(ComputerUseKeyboardRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ComputerUseBackendResult(true, "fake keyboard"));
    }

    /// <summary>可控的浏览器桥替身：回显方法名，不驱动真实浏览器。</summary>
    private sealed class FakeBridge : BrowserUseBridge
    {
        public List<string> Calls { get; } = new();

        public override Task<string?> CallCdpAsync(string method, string parametersJson,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("cdp:" + method);
            return Task.FromResult<string?>($"{{\"method\":\"{method}\"}}");
        }

        public override Task<string?> EvaluateAsync(string javaScript, CancellationToken cancellationToken = default)
        {
            Calls.Add("eval");
            return Task.FromResult<string?>("null");
        }

        public override Task<bool> NavigateAsync(string url, CancellationToken cancellationToken = default)
        {
            Calls.Add("nav:" + url);
            return Task.FromResult(true);
        }
    }
}
