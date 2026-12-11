using System;
using System.IO;
using System.Text.Json;
using FuFuCode.Core.BrowserRelay;

namespace FuFuCode.App.Features.ExternalBrowser;

/// <summary>
/// 把仓库/安装目录里的 MV3 扩展复制到应用数据根，并写入当前端口与 PIN。
/// 同时复用 <see cref="BrowserRelayInstaller"/> 的源目录发现逻辑。
/// </summary>
public static class ExternalBrowserExtensionInstaller
{
    public const string FolderName = "external-browser-extension";

    public static string Ensure(string dataRoot, int port, string pin)
    {
        var destination = Path.Combine(dataRoot, FolderName);
        var source = FindSource();
        if (source is not null)
        {
            CopyDirectory(source, destination);
            WriteConfig(destination, port, pin);
        }
        else if (!Directory.Exists(destination))
        {
            Directory.CreateDirectory(destination);
        }
        return destination;
    }

    public static void WriteConfig(string extensionDirectory, int port, string pin)
    {
        try
        {
            Directory.CreateDirectory(extensionDirectory);
            var json = JsonSerializer.Serialize(new
            {
                host = "http://127.0.0.1:" + (port > 0 ? port : 54321),
                pin = string.IsNullOrWhiteSpace(pin) ? null : pin,
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(extensionDirectory, "config.json"), json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string? FindSource() => BrowserRelayInstaller.FindExtensionSource();

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                var info = new FileInfo(file);
                var existing = new FileInfo(target);
                if (existing.Exists && existing.Length == info.Length &&
                    existing.LastWriteTimeUtc >= info.LastWriteTimeUtc) continue;
                File.Copy(file, target, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
