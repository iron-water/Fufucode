using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Backend.Tests;

/// <summary>
/// 扩展原地发现、多根优先级、真实程序集加载（Subagents）、无效清单报错与 RescanAsync 版本热重载验证。
/// </summary>
internal static class PluginDistributionInstallTests
{
    private const string ExtensionId = "workspace.subagents";

    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-dist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestSubagentInPlaceAssemblyLoadAsync(checks, root);
            await TestMultiRootPrecedenceAndInvalidManifestAsync(checks, root);
            await TestRescanReloadsVersionChangeAsync(checks, root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task TestSubagentInPlaceAssemblyLoadAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "ext");
        var dataRoot = Path.Combine(root, "data");
        var subagentDir = Path.Combine(extRoot, "subagents");
        Directory.CreateDirectory(subagentDir);

        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fufucode.Extensions.Subagents.dll"),
            Path.Combine(subagentDir, "Fufucode.Extensions.Subagents.dll"), overwrite: true);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "subagent-manifest.json"),
            Path.Combine(subagentDir, "manifest.json"), overwrite: true);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            WatchState = false,
        });
        await runtime.StartAsync(root);

        var pkg = runtime.Catalog.Find(ExtensionId);
        checks.Check(pkg is not null && pkg.Manifest.Fumo == "Fufucode.Extensions.Subagents.dll",
            "从扩展根直接原地发现 Subagent 清单与程序集（无需二次拷贝）");
        checks.Check(runtime.Services.Get<INativeSubagentFactory>() is null,
            "默认停用时不加载子代理程序集、不注册工厂");

        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Check(runtime.IsActive(ExtensionId), "启用后通过 ExtensionLoadContext 真正激活 Subagent 程序集");
        checks.Check(runtime.Services.Get<INativeSubagentFactory>() is not null,
            "激活后 INativeSubagentFactory 发布到运行时服务表");

        // 停用再启用幂等
        await runtime.SetEnabledAsync(ExtensionId, false);
        checks.Check(runtime.Services.Get<INativeSubagentFactory>() is null,
            "停用后 INativeSubagentFactory 从服务表撤回");
        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Check(runtime.Services.Get<INativeSubagentFactory>() is not null,
            "重新启用后 INativeSubagentFactory 再次上线");
    }

    private static Task TestMultiRootPrecedenceAndInvalidManifestAsync(Checks checks, string root)
    {
        var primaryRoot = Path.Combine(root, "root-primary");
        var secondaryRoot = Path.Combine(root, "root-secondary");
        Directory.CreateDirectory(Path.Combine(primaryRoot, "dup"));
        Directory.CreateDirectory(Path.Combine(secondaryRoot, "dup"));
        Directory.CreateDirectory(Path.Combine(secondaryRoot, "bad-sdk"));

        File.WriteAllText(Path.Combine(primaryRoot, "dup", "manifest.json"),
            """{"sdk":2,"id":"test.dup","version":"2.0.0","name":"Primary","fumo":"A.dll"}""");
        File.WriteAllText(Path.Combine(secondaryRoot, "dup", "manifest.json"),
            """{"sdk":2,"id":"test.dup","version":"1.0.0","name":"Secondary","fumo":"A.dll"}""");
        File.WriteAllText(Path.Combine(secondaryRoot, "bad-sdk", "manifest.json"),
            """{"sdk":1,"id":"test.old","version":"1.0.0","name":"Old","fumo":"Old.dll"}""");

        var catalog = ExtensionCatalog.Scan([primaryRoot, secondaryRoot]);
        checks.Equal("2.0.0", catalog.Find("test.dup")?.Manifest.Version,
            "多根目录扫描同 id 先到先得（主根覆盖次根）");
        checks.Check(catalog.Find("test.old") is null && catalog.Errors.Any(e => e.Error.Contains("sdk")),
            "非 sdk 2 清单如实记入 Errors，不静默加载或丢弃");

        var prev = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        try
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, primaryRoot + ";" + secondaryRoot);
            var defaults = ExtensionCatalog.DefaultRoots(root);
            checks.Equal(2, defaults.Count, "FUFUCODE_EXTENSION_ROOT 分号分隔覆盖默认扫描根");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, prev);
        }
        return Task.CompletedTask;
    }

    private static async Task TestRescanReloadsVersionChangeAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "rescan-ext");
        var dataRoot = Path.Combine(root, "rescan-data");
        var dir = Path.Combine(extRoot, "reloadable");
        Directory.CreateDirectory(dir);
        var manifestPath = Path.Combine(dir, "manifest.json");
        File.WriteAllText(manifestPath,
            """{"sdk":2,"id":"test.reloadable","version":"1.0.0","name":"Reloadable","fumo":"R.dll","enabledByDefault":true}""");

        var activations = 0;
        var disposals = 0;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["test.reloadable"] = () => [new VersionProbeExtension(() => activations++, () => disposals++)],
            },
        });
        await runtime.StartAsync(root);
        checks.Equal(1, activations, "首次启动激活一次");

        // 版本不变时 RescanAsync 不重启
        await runtime.RescanAsync();
        checks.Equal(1, activations, "版本未变时 RescanAsync 保持运行不重启");

        // 清单版本升级后 RescanAsync 先卸载旧代再激活新代
        File.WriteAllText(manifestPath,
            """{"sdk":2,"id":"test.reloadable","version":"1.1.0","name":"Reloadable","fumo":"R.dll","enabledByDefault":true}""");
        await runtime.RescanAsync();
        checks.Equal(1, disposals, "版本变化后旧实例被回收");
        checks.Equal(2, activations, "版本变化后新实例重新激活");
        checks.Equal("1.1.0", runtime.Status("test.reloadable")?.Manifest.Version, "目录元数据刷新为新版本");
    }

    private sealed class VersionProbeExtension(Action onStart, Action onStop) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            onStart();
            scope.OnDispose(onStop);
            return Task.CompletedTask;
        }
    }
}
