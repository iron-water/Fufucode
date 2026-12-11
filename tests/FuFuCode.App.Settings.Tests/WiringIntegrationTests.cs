using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Settings.Tests;

/// <summary>
/// 设置 → 扩展运行时 → 页面/工具的三层接线测试。
/// 设置页经 ExtensionRuntimeAccessor 操作共享运行时，验证启停即时收敛并同步挂载/撤销页面与工具。
/// </summary>
internal static class WiringIntegrationTests
{
    private const string ExtensionId = "agent.browser-use";
    private const string PageId = "wiring-test-page";
    private const string ToolName = "wiring_test_tool";

    public static int Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-wiring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        void Check(bool condition, string name) { check(condition, name); passed++; }
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            PluginGatingTests.SeedExtension(extRoot, "browser-use", ExtensionId, "Browser Use", ExtensionCategories.Agent);

            var pages = new Contributions<ExtensionPage>();
            var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.App,
                Roots = [extRoot],
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    [ExtensionId] = () => [new FakeExtension()],
                },
                WatchState = false,
            });
            runtime.Register(pages);
            try
            {
                runtime.StartAsync(projectPath: null).GetAwaiter().GetResult();

                var settings = new SettingsPageViewModel
                {
                    ExtensionRuntimeAccessor = () => runtime,
                };
                settings.Attach(PluginGatingTests.BuildContext(dataRoot));
                var item = Find(settings, ExtensionId);
                Check(!item.IsEnabled && !settings.IsCdpActive, "初始状态：设置页与运行时均未启用");

                settings.TogglePluginEnabledAsync(item).GetAwaiter().GetResult();
                Check(item.IsEnabled && settings.IsCdpActive, "设置页启用后自身能力门禁解锁");
                Check(pages.For(ExtensionId).Any(p => p.PageId == PageId),
                    "运行时同步挂载扩展页面贡献");
                Check(runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == ToolName),
                    "运行时同步注册扩展工具");

                settings.TogglePluginEnabledAsync(item).GetAwaiter().GetResult();
                Check(!item.IsEnabled && !settings.IsCdpActive,
                    "设置页停用后能力门禁关闭");
                Check(pages.For(ExtensionId).Count == 0,
                    "停用同步移除运行时页面贡献");
                Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == ToolName),
                    "停用同步撤销运行时工具");

                settings.TogglePluginEnabledAsync(item).GetAwaiter().GetResult();
                Check(pages.For(ExtensionId).Any(p => p.PageId == PageId) &&
                      runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == ToolName),
                    "重新启用后页面与工具同时恢复");
            }
            finally
            {
                runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        return passed;
    }

    private static PluginItemViewModel Find(SettingsPageViewModel settings, string id)
    {
        foreach (var item in settings.MarketplacePlugins)
            if (item.Id == id) return item;
        throw new InvalidOperationException("扩展条目缺失：" + id);
    }

    private sealed class FakeExtension : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddTools(ExtensionToolScopeExtensions.Tool(
                ToolName, "接线测试工具", "{\"type\":\"object\"}",
                (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok"))));
            scope.AddPage(new ExtensionPage(PageId, "接线测试页", "Globe", () => new object()));
            return Task.CompletedTask;
        }
    }
}
