using System;
using System.Collections.Generic;
using System.IO;
using Fufucode.Core;
using Fufucode.Core.Plugins;

namespace Fufucode.App.Integration;

/// <summary>
/// 启动期把默认安装的插件从分发载荷部署到 `<c>&lt;dataRoot&gt;/plugins/&lt;id&gt;/</c>`。
/// `PluginStateStore` 只按磁盘载荷判断“已安装”，没有载荷的默认安装项会被当成未安装，
/// 因此每次启动都做一次幂等同步：已存在则跳过，不存在则从统一 `ext/` 载荷复制。
/// </summary>
public static class PluginBootstrapper
{
    /// <summary>本进程需要默认随包的插件；其它可选插件不在这里分发。</summary>
    private static readonly string[] BundledPluginIds = ["performance.monitor"];

    /// <summary>把默认随包的插件部署到数据根；返回每个插件的状态与原因。</summary>
    public static IReadOnlyList<(string Id, bool Ready, string? Reason)> EnsureBundled(AppDataLayout layout)
    {
        var results = new List<(string, bool, string?)>(BundledPluginIds.Length);
        var stateStore = new PluginStateStore(layout);
        foreach (var id in BundledPluginIds)
        {
            try
            {
                // 用户明确卸载过：不重新部署载荷，尊重卸载决定。
                if (stateStore.TryGetStoredState(id, out var stored) && !stored.IsInstalled)
                {
                    results.Add((id, false, "用户已卸载"));
                    continue;
                }

                var target = Path.Combine(layout.PluginsDirectory, id);
                var manifest = Path.Combine(target, "manifest.json");
                var source = ResolveSource(id, layout.Root);
                if (source is null)
                {
                    // 已有安装但当前分发载荷缺失：保留现有版本，不把用户插件删掉。
                    if (File.Exists(manifest)) { results.Add((id, true, null)); continue; }
                    results.Add((id, false, "分发载荷缺失：未找到 ext/" + id + " 或开发构建输出"));
                    continue;
                }

                // 随包插件每次启动都从分发载荷同步：旧逻辑看到 manifest 就跳过，
                // 升级后的新 DLL 永远进不到已有数据根，用户一直看到旧页面。
                Directory.CreateDirectory(target);
                SyncPayload(source, target);
                var companion = ResolveDevAdapterSource(id, source);
                if (companion is not null)
                    SyncPayload(companion, target);
                results.Add((id, File.Exists(manifest), File.Exists(manifest) ? null : "复制后 manifest 缺失"));
            }
            catch (IOException error)
            {
                results.Add((id, false, "部署失败：" + error.Message));
            }
            catch (UnauthorizedAccessException error)
            {
                results.Add((id, false, "部署失败：" + error.Message));
            }
        }
        return results;
    }

    /// <summary>默认插件的开发/打包载荷目录；生产优先统一 ext 定位器，开发再回溯项目输出。</summary>
    private static string? ResolveSource(string pluginId, string dataRoot)
    {
        var located = PluginPayloadLocator.FindPayload(pluginId, dataRoot);
        if (located is not null) return located;

        var slug = pluginId switch
        {
            "performance.monitor" => "performance-monitor",
            _ => null,
        };
        if (slug is null) return null;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var built = Path.Combine(directory.FullName, "ext", slug, "Core", "bin", configuration, "net10.0");
                if (File.Exists(Path.Combine(built, "manifest.json"))) return built;
            }
        }
        return null;
    }

    private static string? ResolveDevAdapterSource(string pluginId, string coreSource)
    {
        if (!string.Equals(pluginId, "performance.monitor", StringComparison.OrdinalIgnoreCase)) return null;
        var netDir = new DirectoryInfo(coreSource);
        var configDir = netDir.Parent;
        var binDir = configDir?.Parent;
        var projectDir = binDir?.Parent;
        if (!string.Equals(projectDir?.Name, "Core", StringComparison.OrdinalIgnoreCase)) return null;
        var avalonia = Path.Combine(projectDir!.Parent!.FullName, "Avalonia", "bin", configDir!.Name, netDir.Name);
        return Directory.Exists(avalonia) ? avalonia : null;
    }

    /// <summary>把分发载荷同步到插件目录；内容未变的文件不重写。</summary>
    internal static void SyncPayload(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            // 宿主已加载的共享程序集不复制进插件目录：PackageLoadContext 先解析宿主程序集，
            // 复制进来只会在升级后留下过期副本。
            if (IsHostAssembly(name)) continue;
            var destination = Path.Combine(target, name);
            // 内容未变就不重写：每次启动覆盖 DLL 会让杀毒软件在加载前重新扫描整个插件（实测约 0.5 秒），
            // 也平白产生磁盘写入。File.Copy 保留修改时间，升级后的新载荷大小或时间必然不同，仍会同步。
            if (IsSameFile(file, destination)) continue;
            File.Copy(file, destination, overwrite: true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (string.Equals(name, "runtimes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ".shared-packages", StringComparison.OrdinalIgnoreCase)) continue;
            SyncPayload(directory, Path.Combine(target, name));
        }
    }

    private static bool IsSameFile(string source, string destination)
    {
        var target = new FileInfo(destination);
        if (!target.Exists) return false;
        var origin = new FileInfo(source);
        return origin.Length == target.Length && origin.LastWriteTimeUtc == target.LastWriteTimeUtc;
    }

    private static bool IsHostAssembly(string name) =>
        name.StartsWith("Fufucode.Core", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Fufucode.Fumo", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Fufucode.App", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Fufucode.Cli", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("CommunityToolkit", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("SQLitePCLRaw", StringComparison.OrdinalIgnoreCase);
}
