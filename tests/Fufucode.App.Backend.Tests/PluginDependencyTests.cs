using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Backend.Tests;

/// <summary>
/// 扩展依赖拓扑、服务协作、失败回滚与循环依赖防护测试：
/// 1. 清单 requires 决定启动顺序（先被依赖方，后依赖方）与停止顺序（先依赖方，后被依赖方）；
/// 2. KernelServices 强依赖（Requires）在提供方启停时自动级联；
/// 3. 激活中途抛错 fail-closed：部分登记的工具/提示全部回滚，RetryAsync 在条件修复后恢复；
/// 4. 循环依赖不死循环、不崩溃，两者都不启动。
/// </summary>
internal static class PluginDependencyTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-dep-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestManifestDependencyOrderAndCascadeAsync(checks, root);
            await TestServiceProvidesAndRequiresCascadeAsync(checks, root);
            await TestActivationFailureRollsBackAndRetriesAsync(checks, root);
            await TestDependencyCycleRefusesBothAsync(checks, root);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }

    private static async Task TestManifestDependencyOrderAndCascadeAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "manifest-deps-ext");
        var dataRoot = Path.Combine(root, "manifest-deps-data");
        WriteManifest(extRoot, "base", """
            {"sdk":2,"id":"ext.base","version":"1.0.0","name":"Base","fumo":"Base.dll"}
            """);
        WriteManifest(extRoot, "consumer", """
            {"sdk":2,"id":"ext.consumer","version":"1.0.0","name":"Consumer","fumo":"Consumer.dll","requires":["ext.base"]}
            """);

        var events = new List<string>();
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ext.base"] = () => [new RecordingExtension("base", events)],
                ["ext.consumer"] = () => [new RecordingExtension("consumer", events)],
            },
        });
        await runtime.StartAsync(root);

        // 只启用依赖方：被依赖方未启用，依赖方停在 Waiting 不激活
        await runtime.SetEnabledAsync("ext.consumer", true);
        checks.Equal(ExtensionPhase.Waiting, runtime.Status("ext.consumer")?.Phase,
            "缺少前置扩展时依赖方保持 Waiting");
        checks.Check(events.Count == 0, "依赖未满足时不触发激活");

        // 启用被依赖方：按 base -> consumer 顺序激活
        await runtime.SetEnabledAsync("ext.base", true);
        checks.Check(runtime.IsActive("ext.base") && runtime.IsActive("ext.consumer"),
            "前置扩展启用后两者都进入 Active");
        checks.Check(events.SequenceEqual(["start:base", "start:consumer"]),
            "激活顺序严格遵循先前置后依赖方");

        // 停用被依赖方：按 consumer -> base 逆序级联停止
        events.Clear();
        await runtime.SetEnabledAsync("ext.base", false);
        checks.Check(!runtime.IsActive("ext.base") && !runtime.IsActive("ext.consumer"),
            "停用前置扩展后依赖方级联停用");
        checks.Check(events.SequenceEqual(["stop:consumer", "stop:base"]),
            "停用顺序严格遵循先依赖方后前置");
    }

    private static async Task TestServiceProvidesAndRequiresCascadeAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "svc-deps-ext");
        var dataRoot = Path.Combine(root, "svc-deps-data");
        WriteManifest(extRoot, "provider", """
            {"sdk":2,"id":"ext.provider","version":"1.0.0","name":"Provider","fumo":"Provider.dll"}
            """);
        WriteManifest(extRoot, "client", """
            {"sdk":2,"id":"ext.client","version":"1.0.0","name":"Client","fumo":"Client.dll"}
            """);

        string? observedToken = null;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ext.provider"] = () => [new ServiceProviderExtension("shared-token")],
                ["ext.client"] = () => [new ServiceClientExtension(token => observedToken = token)],
            },
        });
        await runtime.StartAsync(root);

        await runtime.SetEnabledAsync("ext.client", true);
        checks.Check(!runtime.IsActive("ext.client") && observedToken is null,
            "服务提供方未就绪时强依赖服务的扩展等待而不报错");

        await runtime.SetEnabledAsync("ext.provider", true);
        checks.Check(runtime.IsActive("ext.provider") && runtime.IsActive("ext.client"),
            "服务提供方激活后依赖服务的扩展自动激活");
        checks.Equal("shared-token", observedToken, "依赖方拿到提供方发布的真实服务实例");

        await runtime.SetEnabledAsync("ext.provider", false);
        checks.Check(!runtime.IsActive("ext.client"),
            "服务提供方停用撤回服务后依赖方自动退回等待态");
    }

    private static async Task TestActivationFailureRollsBackAndRetriesAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "rollback-ext");
        var dataRoot = Path.Combine(root, "rollback-data");
        WriteManifest(extRoot, "flaky", """
            {"sdk":2,"id":"ext.flaky","version":"1.0.0","name":"Flaky","fumo":"Flaky.dll"}
            """);

        var shouldFail = true;
        var disposed = false;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ext.flaky"] = () => [new FlakyExtension(() => shouldFail, () => disposed = true)],
            },
        });
        await runtime.StartAsync(root);

        await runtime.SetEnabledAsync("ext.flaky", true);
        var failedStatus = runtime.Status("ext.flaky");
        checks.Equal(ExtensionPhase.Failed, failedStatus?.Phase, "激活抛错的扩展进入 Failed 状态");
        checks.Check(failedStatus?.Error?.Contains("模拟故障", StringComparison.Ordinal) == true,
            "失败原因如实记录");
        checks.Check(disposed, "失败前登记的清理句柄已回滚执行");
        checks.Check(!runtime.Tools.Capabilities.Any(), "激活失败后部分登记的工具已彻底回滚");
        checks.Check(runtime.ComposePrompt() is null, "激活失败后部分登记的提示段已彻底回滚");

        shouldFail = false;
        await runtime.RetryAsync("ext.flaky");
        checks.Equal(ExtensionPhase.Active, runtime.Status("ext.flaky")?.Phase,
            "故障解除后 RetryAsync 使扩展恢复 Active");
        checks.Check(runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == "flaky_tool"),
            "重试成功后工具正常上线");
    }

    private static async Task TestDependencyCycleRefusesBothAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "cycle-ext");
        var dataRoot = Path.Combine(root, "cycle-data");
        WriteManifest(extRoot, "a", """
            {"sdk":2,"id":"ext.cycle.a","version":"1.0.0","name":"Cycle A","fumo":"A.dll","requires":["ext.cycle.b"],"enabledByDefault":true}
            """);
        WriteManifest(extRoot, "b", """
            {"sdk":2,"id":"ext.cycle.b","version":"1.0.0","name":"Cycle B","fumo":"B.dll","requires":["ext.cycle.a"],"enabledByDefault":true}
            """);

        var started = 0;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ext.cycle.a"] = () => [new CountingExtension(() => Interlocked.Increment(ref started))],
                ["ext.cycle.b"] = () => [new CountingExtension(() => Interlocked.Increment(ref started))],
            },
        });
        await runtime.StartAsync(root);
        checks.Equal(0, started, "循环依赖双方都不启动，不死循环");
        checks.Check(!runtime.IsActive("ext.cycle.a") && !runtime.IsActive("ext.cycle.b"),
            "循环依赖扩展均不处于 Active");
    }

    private sealed record SharedService(string Token);

    private sealed class RecordingExtension(string label, List<string> events) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            events.Add("start:" + label);
            scope.OnDispose(() => events.Add("stop:" + label));
            return Task.CompletedTask;
        }
    }

    private sealed class ServiceProviderExtension(string token) : IExtension
    {
        public IReadOnlyList<Type> Provides => [typeof(SharedService)];
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.Provide(new SharedService(token));
            return Task.CompletedTask;
        }
    }

    private sealed class ServiceClientExtension(Action<string> onToken) : IExtension
    {
        public IReadOnlyList<Type> Requires => [typeof(SharedService)];
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            onToken(scope.Require<SharedService>().Token);
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyExtension(Func<bool> shouldFail, Action onDisposed) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.OnDispose(onDisposed);
            scope.AddTools(ExtensionToolScopeExtensions.Tool("flaky_tool", "test", "{\"type\":\"object\"}",
                (c, _) => Task.FromResult(new PureToolResult(c.Id, true, "ok"))));
            scope.AddPromptSection(() => "flaky prompt");
            if (shouldFail()) throw new InvalidOperationException("模拟故障：外部依赖不可达");
            return Task.CompletedTask;
        }
    }

    private sealed class CountingExtension(Action onStart) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            onStart();
            return Task.CompletedTask;
        }
    }

    private static void WriteManifest(string root, string folder, string json)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }
}
