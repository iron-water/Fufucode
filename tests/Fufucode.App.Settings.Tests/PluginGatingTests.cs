using System;
using System.IO;
using System.Threading.Tasks;
using Fufucode.App.Features.Plugins;
using Fufucode.App.Infrastructure;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Settings.Tests;

/// <summary>
/// 设置页的扩展能力门禁定向测试：
/// 默认停用时显示停用提示且禁止打开 CDP 开关；
/// 启用后解锁；停用或恢复默认后回到停用态；
/// 使用真实临时数据根 + 真实 extensions.json + 隔离扩展目录，不伪造状态。
/// </summary>
internal static class PluginGatingTests
{
    public static int Run(Action<bool, string> check)
    {
        var passed = 0;
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-gating-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var prevExtRoot = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        try
        {
            void Check(bool condition, string name) { check(condition, name); passed++; }
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "appdata")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            SeedExtension(extRoot, "browser-use", PluginAccess.BrowserUsePluginId, "Browser Use", ExtensionCategories.Agent);
            SeedExtension(extRoot, "computer-use", PluginAccess.ComputerUsePluginId, "Computer Use", ExtensionCategories.Agent);
            SeedExtension(extRoot, "reverse-lab", "tool.seep-reverse-lab", "Seep 逆向工程工作台", ExtensionCategories.Tool);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);

            var customization = new WorkbenchCustomizationViewModel(new WorkbenchAppearanceStore(dataRoot));

            // ── 默认停用 ──
            Check(!PluginAccess.AdvancedControlEnabled(customization), "默认停用时浏览器高级控制不可用");
            Check(PluginAccess.Status(customization).Contains("已停用", StringComparison.Ordinal),
                "默认停用时状态文案如实说明已停用");
            Check(PluginAccess.Status(customization).Contains("扩展管理", StringComparison.Ordinal),
                "停用文案给出扩展管理入口指向");
            Check(!PluginAccess.ComputerControlEnabled(customization), "默认停用时电脑操控不可用");

            // ── 启用后解锁 ──
            using var state = new ExtensionStateStore(dataRoot, watch: false);
            state.SetEnabled(PluginAccess.BrowserUsePluginId, true);
            Check(PluginAccess.AdvancedControlEnabled(customization), "启用后浏览器高级控制解锁");
            Check(PluginAccess.Status(customization).StartsWith("已启用", StringComparison.Ordinal),
                "解锁后显示已启用状态");
            Check(!PluginAccess.ComputerControlEnabled(customization), "仅启用浏览器控制不影响电脑操控门禁");

            // ── 停用后重新锁定 ──
            state.SetEnabled(PluginAccess.BrowserUsePluginId, false);
            Check(!PluginAccess.AdvancedControlEnabled(customization), "停用后浏览器高级控制重新不可用");
            Check(PluginAccess.Status(customization).Contains("停用", StringComparison.Ordinal),
                "停用文案如实说明已停用");

            // ── 电脑操控独立解锁 ──
            state.SetEnabled(PluginAccess.ComputerUsePluginId, true);
            Check(PluginAccess.ComputerControlEnabled(customization), "启用电脑操控扩展后该能力解锁");
            Check(!PluginAccess.AdvancedControlEnabled(customization), "电脑操控解锁不影响 Browser Use 门禁");

            // ── 设置页 VM：未接线数据根时不假装解锁 ──
            var settings = new SettingsPageViewModel();
            settings.AttachNavPreference(dataRoot);
            Check(!settings.IsBrowserUseInstalled, "未接线数据根时浏览器控制按未启用处理");
            Check(!settings.IsCdpActive && !settings.BrowserUseAdvancedEnabled,
                "未接线数据根时不渲染可用的 CDP 开关");
            Check(settings.BrowserUseUnavailableMessage == PluginAccess.BrowserUseNotInstalledMessage,
                "未接线数据根时显示未启用提示");

            // ── 接线数据根后的真实状态投影与启停切换 ──
            settings.Attach(BuildContext(dataRoot));
            var browserItem = Find(settings, PluginAccess.BrowserUsePluginId);
            Check(!browserItem.IsEnabled && !settings.IsCdpActive, "接线后 Browser Use 保持停用态");
            settings.TogglePluginEnabled(browserItem);
            Check(browserItem.IsEnabled && settings.IsCdpActive && settings.BrowserUseAdvancedEnabled,
                "设置页启用 Browser Use 后门禁立即解锁");
            settings.TogglePluginEnabled(browserItem);
            Check(!browserItem.IsEnabled && !settings.IsCdpActive,
                "设置页停用 Browser Use 后门禁立即关闭");

            var seep = Find(settings, "tool.seep-reverse-lab");
            Check(seep.CategoryName == "工具扩展" && !seep.IsEnabled, "Seep 工作台归类为工具扩展且默认停用");
            settings.TogglePluginEnabled(seep);
            Check(seep.IsEnabled && seep.ExplicitChoice, "设置页启用 Seep 后标记显式选择");
            settings.ResetOrRetryPlugin(seep);
            Check(!seep.IsEnabled && !seep.ExplicitChoice, "恢复默认后 Seep 回到默认停用态");

            return passed;
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, prevExtRoot);
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    internal static void SeedExtension(string extRoot, string slug, string id, string name, string category)
    {
        var directory = Path.Combine(extRoot, slug);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.json"),
            $$"""{"sdk":2,"id":"{{id}}","name":"{{name}}","version":"1.0.0","category":"{{category}}","enabledByDefault":false,"fumo":"fixture.dll"}""");
    }

    private static PluginItemViewModel Find(SettingsPageViewModel settings, string id)
    {
        foreach (var item in settings.MarketplacePlugins)
            if (item.Id == id) return item;
        throw new InvalidOperationException("扩展条目缺失：" + id);
    }

    internal static SettingsPageViewModel.Context BuildContext(string dataRoot) =>
        new(
            Store: new AppSettingsStore(new AppDataLayout(dataRoot)),
            IsMock: false,
            CurrentModel: () => null,
            QueryModels: null,
            AgentDirectory: null,
            DataRoot: dataRoot,
            LogsDirectory: null,
            ApprovalText: () => null,
            ApprovalDiagnostic: () => null,
            ActiveExtensionPaths: () => Array.Empty<string>(),
            LastStartupFailure: () => null,
            ProjectPath: () => "(test)",
            OpenFolder: _ => Task.CompletedTask,
            CopyText: _ => Task.CompletedTask,
            PiVersion: () => "(test)",
            NodeVersion: () => "(test)");
}
