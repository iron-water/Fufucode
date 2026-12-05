using System;
using System.IO;
using Fufucode.Core;
using Fufucode.Core.Plugins;

namespace Fufucode.App.SelfTest;

/// <summary>
/// 自测专用：终端已是可选插件，界面自测需要真实载荷。只在 <c>--selftest</c> 且能找到开发构建的插件时，
/// 把载荷安装进隔离的数据根；生产路径不受影响，也不会把插件打进 App 包。
/// </summary>
internal static class SelfTestTerminalPlugin
{
    public static void EnsureInstalled(string dataRoot)
    {
        var target = Path.Combine(dataRoot, "plugins", "workspace.terminal");
        if (File.Exists(Path.Combine(target, "manifest.json")) &&
            File.Exists(Path.Combine(target, "Fufucode.Extensions.Terminal.dll"))) return;
        var dll = LocatePayload(dataRoot);
        if (dll is null) return;
        Directory.CreateDirectory(target);
        File.Copy(dll, Path.Combine(target, Path.GetFileName(dll)), true);
        var manifest = Path.Combine(Path.GetDirectoryName(dll)!, "manifest.json");
        if (File.Exists(manifest)) File.Copy(manifest, Path.Combine(target, "manifest.json"), true);
        try { new PluginStateStore(new AppDataLayout(dataRoot)).Install("workspace.terminal"); }
        catch (InvalidOperationException) { }
        catch (IOException) { }
    }

    private static string? LocatePayload(string dataRoot)
    {
        var located = PluginPayloadLocator.FindPayload("workspace.terminal", dataRoot);
        if (located is not null)
        {
            var packaged = Path.Combine(located, "Fufucode.Extensions.Terminal.dll");
            if (File.Exists(packaged)) return packaged;
        }
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var dev = Path.Combine(directory.FullName, "ext", "terminal", "bin", "Debug", "net11.0",
                "Fufucode.Extensions.Terminal.dll");
            if (File.Exists(dev)) return dev;
            directory = directory.Parent;
        }
        return null;
    }
}
