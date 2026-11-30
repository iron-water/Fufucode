using System;
using System.IO;
using Fufucode.App.Integration;

namespace Fufucode.App.Settings.Tests;

/// <summary>
/// 随包插件启动同步：内容未变的文件不重写（重写会让杀毒软件在加载前重新扫描插件程序集），
/// 升级后的新载荷仍会同步进已有数据根，宿主共享程序集不复制。
/// </summary>
internal static class PluginBootstrapperSyncTests
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-bootstrap-sync-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "dist");
        var target = Path.Combine(root, "plugins", "performance.monitor");
        Directory.CreateDirectory(source);
        try
        {
            var payload = Path.Combine(source, "Plugin.dll");
            File.WriteAllText(payload, "v1");
            File.WriteAllText(Path.Combine(source, "Avalonia.Base.dll"), "host");
            PluginBootstrapper.SyncPayload(source, target);
            var deployed = Path.Combine(target, "Plugin.dll");
            check(File.ReadAllText(deployed) == "v1", "首次同步：载荷部署到插件目录");
            check(!File.Exists(Path.Combine(target, "Avalonia.Base.dll")), "首次同步：宿主共享程序集不复制");

            // 内容未变：再次同步不能重写目标（用一个远古写入时间作为“未被触碰”的标记）。
            var marker = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(payload, marker);
            File.SetLastWriteTimeUtc(deployed, marker);
            File.SetAttributes(deployed, FileAttributes.ReadOnly);
            try
            {
                PluginBootstrapper.SyncPayload(source, target);
                check(true, "内容未变：再次同步不重写已部署文件（只读目标未触发覆盖异常）");
            }
            catch (UnauthorizedAccessException)
            {
                check(false, "内容未变：再次同步不重写已部署文件（只读目标未触发覆盖异常）");
            }
            finally
            {
                File.SetAttributes(deployed, FileAttributes.Normal);
            }

            // 升级：新载荷大小与时间都变化，必须覆盖进已有数据根。
            File.WriteAllText(payload, "v2-upgraded");
            PluginBootstrapper.SyncPayload(source, target);
            check(File.ReadAllText(deployed) == "v2-upgraded", "载荷升级：新内容同步进已有数据根");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
