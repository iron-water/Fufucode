using System;
using System.IO;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Backend.Tests;

/// <summary>扩展目录（manifest.json sdk 2）扫描、端可见性过滤与用户显式状态持久化。</summary>
internal static class PluginMarketplaceTests
{
    public static void Run(Checks checks)
    {
        CatalogDefaults(checks);
        LifecycleAndPersistence(checks);
        FaceOfferFiltering(checks);
    }

    /// <summary>按端过滤：只有无头 fumo 部件或声明当前端 faces 的扩展才在该端列出。</summary>
    private static void FaceOfferFiltering(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-face-offer-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteManifest(root, "app-only", """
                {
                  "sdk": 2,
                  "id": "ui.app-only",
                  "version": "1.0.0",
                  "name": "仅桌面扩展",
                  "faces": { "app": "AppOnly.dll" }
                }
                """);
            WriteManifest(root, "headless", """
                {
                  "sdk": 2,
                  "id": "tool.headless",
                  "version": "1.0.0",
                  "name": "全端无头扩展",
                  "fumo": "Headless.dll",
                  "enabledByDefault": true
                }
                """);

            var catalog = ExtensionCatalog.Scan([root]);
            checks.Equal(0, catalog.Errors.Count, "合法 sdk 2 清单扫描无错误");
            var appOnly = catalog.Find("ui.app-only");
            var headless = catalog.Find("tool.headless");
            checks.Check(appOnly is not null && headless is not null, "两个扩展都被发现");

            checks.Check(appOnly!.Manifest.IsOfferedOn(ExtensionFaces.App), "仅声明 app 端的扩展在桌面端可见");
            checks.Check(!appOnly.Manifest.IsOfferedOn(ExtensionFaces.Fui), "仅声明 app 端的扩展在 FUI 端不可用");
            checks.Check(!appOnly.Manifest.IsOfferedOn(ExtensionFaces.Cli), "仅声明 app 端的扩展在 CLI 端不可用");
            checks.Check(!appOnly.Manifest.IsOfferedOn(null), "仅声明 app 端的扩展在无头宿主不可用");

            checks.Check(headless!.Manifest.IsOfferedOn(ExtensionFaces.App) &&
                         headless.Manifest.IsOfferedOn(ExtensionFaces.Fui) &&
                         headless.Manifest.IsOfferedOn(ExtensionFaces.Cli) &&
                         headless.Manifest.IsOfferedOn(null),
                "声明 fumo 部件的扩展在全部端都可用");
            checks.Check(headless.Manifest.EnabledByDefault, "清单正确解析 enabledByDefault=true");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void CatalogDefaults(Checks checks)
    {
        var repoExt = FindRepoExtDirectory();
        checks.Check(repoExt is not null, "定位到仓库顶层 ext/ 源码清单目录");

        ExtensionManifest LoadRepoManifest(string slug) =>
            ExtensionManifest.Load(Path.Combine(repoExt!, slug, "manifest.json"));

        var pi = LoadRepoManifest("backend-pi");
        var omp = LoadRepoManifest("backend-omp");
        var codex = LoadRepoManifest("backend-codex");
        var dsh = LoadRepoManifest("backend-dsh");
        var claude = LoadRepoManifest("backend-claude");
        checks.Check(pi.Id == "backend.pi" && !pi.EnabledByDefault && pi.Category == ExtensionCategories.Backend,
            "Pi 后端扩展默认关闭且分类为 backend");
        checks.Check(omp.Id == "backend.omp" && !omp.EnabledByDefault && omp.Category == ExtensionCategories.Backend,
            "OMP 后端扩展默认关闭且分类为 backend");
        checks.Check(codex.Id == "backend.codex" && !codex.EnabledByDefault && codex.Category == ExtensionCategories.Backend,
            "Codex 后端扩展默认关闭且分类为 backend");
        checks.Check(dsh.Id == "backend.dsh" && !dsh.EnabledByDefault && dsh.Category == ExtensionCategories.Backend,
            "DSH 后端扩展默认关闭且分类为 backend");
        checks.Check(claude.Id == "backend.claude" && !claude.EnabledByDefault && claude.Category == ExtensionCategories.Backend,
            "Claude 后端扩展默认关闭且分类为 backend");

        var browserUse = LoadRepoManifest("browser-use");
        var computerUse = LoadRepoManifest("computer-use");
        checks.Check(browserUse.Id == "agent.browser-use" && !browserUse.EnabledByDefault && browserUse.Permissions.Count > 0,
            "Browser Use 扩展默认关闭并声明权限");
        checks.Check(computerUse.Id == "agent.computer-use" && !computerUse.EnabledByDefault && computerUse.Permissions.Count > 0,
            "Computer Use 扩展默认关闭并声明权限");

        var defaultCatalog = ExtensionCatalog.ScanDefault();
        checks.Check(defaultCatalog.Find("core.csharp") is null, "FUMO 原生内核内建，不作为扩展目录条目");
        checks.Check(defaultCatalog.Find("automation.auto-dev") is null, "AutoDev 已内建，不进入扩展目录");
    }

    private static void LifecycleAndPersistence(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-state-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var browserManifest = new ExtensionManifest
            {
                Id = "agent.browser-use",
                Version = "1.0.0",
                Name = "Browser Use",
                EnabledByDefault = false,
                Fumo = "Fufucode.Extensions.BrowserUse.dll",
            };

            using var store = new ExtensionStateStore(root, watch: false);

            // 1. 默认状态来自清单，无显式覆盖
            checks.Check(store.Explicit("agent.browser-use") is null, "首次查询无显式用户选择");
            checks.Check(!store.IsEnabled(browserManifest), "无显式选择时沿用清单默认值（默认停用）");

            // 2. 非法扩展标识拒绝写入
            checks.Throws<InvalidDataException>(() => store.SetEnabled("../escape", true), "路径穿越扩展标识被拒绝");
            checks.Throws<InvalidDataException>(() => store.SetEnabled("CON", true), "保留设备名扩展标识被拒绝");

            // 3. 启用触发 Changed 并落盘 extensions.json
            var changed = 0;
            store.Changed += () => changed++;
            store.SetEnabled("agent.browser-use", true);
            checks.Check(store.Explicit("agent.browser-use") == true && store.IsEnabled(browserManifest),
                "显式启用后 Browser Use 转为已启用");
            checks.Equal(1, changed, "启用触发 Changed 事件");
            store.SetEnabled("agent.browser-use", true);
            checks.Equal(1, changed, "重复写入相同状态幂等不重复触发 Changed");

            // 4. 持久化落盘与跨实例恢复
            var jsonFile = Path.Combine(root, "extensions.json");
            checks.Check(File.Exists(jsonFile), "扩展配置 extensions.json 已真实落盘");
            using (var reopened = new ExtensionStateStore(root, watch: false))
            {
                checks.Check(reopened.Explicit("agent.browser-use") == true && reopened.IsEnabled(browserManifest),
                    "新实例恢复已启用的 Browser Use 状态");
            }

            // 5. 显式停用
            store.SetEnabled("agent.browser-use", false);
            checks.Check(store.Explicit("agent.browser-use") == false && !store.IsEnabled(browserManifest),
                "显式停用后状态为 false");

            // 6. Reset 撤销显式选择，回到清单默认值
            store.Reset("agent.browser-use");
            checks.Check(store.Explicit("agent.browser-use") is null, "Reset 清除显式选择");
            var enabledByDefaultManifest = browserManifest with { EnabledByDefault = true };
            checks.Check(store.IsEnabled(enabledByDefaultManifest), "清除显式选择后回到清单默认值");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteManifest(string root, string folder, string json)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), json);
    }

    private static string? FindRepoExtDirectory()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "Fufucode.sln")))
            {
                var ext = Path.Combine(current.FullName, "ext");
                if (Directory.Exists(ext)) return ext;
            }
        }
        return null;
    }
}
