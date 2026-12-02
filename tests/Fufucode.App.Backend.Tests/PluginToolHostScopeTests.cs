using System;
using System.IO;
using System.Linq;
using Fufucode.Core;
using Fufucode.Core.Plugins;

namespace Fufucode.App.Backend.Tests;

/// <summary>
/// 只承载工具的插件管理器（桌面端浏览器/工具注册表）不激活纯界面插件：
/// 纯界面插件没有工具处理器，由工作区页面宿主独占激活；重复激活会在启动路径上多加载一份程序集。
/// 判据用一个只声明 WorkspacePage、却没有程序集的载荷：普通管理器会尝试激活并记录加载错误，
/// 工具宿主管理器根本不碰它。
/// </summary>
internal static class PluginToolHostScopeTests
{
    private const string UiOnlyPluginId = "performance.monitor";

    public static void Run(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-plugin-toolhost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var layout = new AppDataLayout(root);
            var directory = Path.Combine(layout.PluginsDirectory, UiOnlyPluginId);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "manifest.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = UiOnlyPluginId,
                    version = "1.0.0",
                    adapters = new { avalonia = "Missing.Plugin.dll" }
                }));
            File.WriteAllText(Path.Combine(layout.Root, "plugins.json"), $$"""
                {"version":1,"states":{"{{UiOnlyPluginId}}":{"id":"{{UiOnlyPluginId}}",
                "isInstalled":true,"isEnabled":true,"lastUpdatedUtc":"2026-12-01T00:00:00Z"} } }
                """);

            var pageHost = CreateManager(layout, toolHostOnly: false);
            pageHost.InitializeInstalledPlugins(projectPath: null, seedDefaults: false);
            checks.Check(pageHost.LoadErrors.ContainsKey(UiOnlyPluginId),
                "页面宿主管理器照常激活纯界面插件（缺程序集时如实记录加载错误）");

            var toolHost = CreateManager(layout, toolHostOnly: true);
            toolHost.InitializeInstalledPlugins(projectPath: null, seedDefaults: false);
            checks.Check(!toolHost.LoadErrors.ContainsKey(UiOnlyPluginId) &&
                         !toolHost.GetActivePluginIds().Contains(UiOnlyPluginId),
                "工具宿主管理器不激活纯界面插件");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static PluginPackageManager CreateManager(AppDataLayout layout, bool toolHostOnly)
    {
        var store = new PluginStateStore(layout);
        return new PluginPackageManager(layout, new PluginToolRegistry(new PluginCapabilityGateway(store)), store,
            toolHostOnly: toolHostOnly);
    }
}
