using System;
using System.IO;
using Fufucode.Core;
using Fufucode.Core.Plugins;

namespace Fufucode.App.SelfTest;

/// <summary>自测专用：把可选页面插件从开发输出装进隔离数据根；生产启动不安装。</summary>
internal static class SelfTestOptionalPlugins
{
    private static readonly (string Id, string Dll, string Slug)[] Plugins =
    [
        ("workspace.browser", "Fufucode.Extensions.Browser.dll", "browser"),
        ("workspace.library", "Fufucode.Extensions.Library.dll", "library"),
        ("workspace.local-review", "Fufucode.Extensions.LocalReview.dll", "local-review"),
    ];

    public static void EnsureInstalled(string dataRoot)
    {
        foreach (var plugin in Plugins)
        {
            var target = Path.Combine(dataRoot, "plugins", plugin.Id);
            if (File.Exists(Path.Combine(target, "manifest.json")) &&
                File.Exists(Path.Combine(target, plugin.Dll))) continue;
            var dll = LocatePayload(dataRoot, plugin.Id, plugin.Slug, plugin.Dll);
            if (dll is null) continue;
            Directory.CreateDirectory(target);
            File.Copy(dll, Path.Combine(target, plugin.Dll), true);
            var manifest = Path.Combine(Path.GetDirectoryName(dll)!, "manifest.json");
            if (File.Exists(manifest)) File.Copy(manifest, Path.Combine(target, "manifest.json"), true);
            try { new PluginStateStore(new AppDataLayout(dataRoot)).Install(plugin.Id); }
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }
    }

    private static string? LocatePayload(string dataRoot, string id, string slug, string dllName)
    {
        // A published app must exercise its own plugin, not a nearby developer checkout.
        var located = PluginPayloadLocator.FindPayload(id, dataRoot);
        if (located is not null)
        {
            var packaged = Path.Combine(located, dllName);
            if (File.Exists(packaged)) return packaged;
        }
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var dev = Path.Combine(directory.FullName, "ext", slug, "bin", "Debug", "net11.0", dllName);
            if (File.Exists(dev)) return dev;
            directory = directory.Parent;
        }
        return null;
    }
}
