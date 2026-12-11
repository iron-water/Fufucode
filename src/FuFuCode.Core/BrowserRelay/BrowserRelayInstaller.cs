using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace FuFuCode.Core.BrowserRelay;

public sealed record BrowserRelayInstallOptions(
    string? ExtensionSourcePath = null,
    string? CliExecutablePath = null,
    IReadOnlyList<string>? AdditionalExtensionIds = null,
    bool CopyExtension = true,
    bool RegisterSystemBrowsers = true);

public sealed record BrowserRelayInstallResult(
    string DataRoot,
    string ExtensionDirectory,
    string? ExtensionSourceDirectory,
    string NativeHostScriptPath,
    string NativeHostManifestPath,
    string InstallsJsonPath,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> RegisteredBrowsers,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 同步/安装 FuFuCode MV3 浏览器扩展与 Chrome Native Messaging Host：
/// 生成 launcher、sh.fufucode.browser.json 与 installs.json，并登记 Chrome / Edge / Brave / Chromium。
/// </summary>
public static class BrowserRelayInstaller
{
    public const string HostName = "sh.fufucode.browser";
    public const string DefaultExtensionId = "lpcjnbacienfhnhbkbnjhhnglhedofgm";
    public static string DefaultExtensionOrigin => $"chrome-extension://{DefaultExtensionId}/";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string RelayRoot(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Path.Combine(layout.Root, "browser-relay");
    }

    public static string InstallsJsonPath(AppDataLayout layout) =>
        Path.Combine(RelayRoot(layout), "installs.json");

    public static string NativeHostManifestPath(AppDataLayout layout) =>
        Path.Combine(RelayRoot(layout), $"{HostName}.json");

    public static string InstalledExtensionDirectory(AppDataLayout layout) =>
        Path.Combine(RelayRoot(layout), "extension");

    public static BrowserRelayInstallResult InstallOrSync(
        AppDataLayout layout,
        BrowserRelayInstallOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        options ??= new BrowserRelayInstallOptions();

        var warnings = new List<string>();
        var relayRoot = RelayRoot(layout);
        Directory.CreateDirectory(relayRoot);

        var sourceDir = FindExtensionSource(options.ExtensionSourcePath);
        var extTarget = InstalledExtensionDirectory(layout);
        if (options.CopyExtension)
        {
            if (sourceDir is not null)
                CopyDirectoryClean(sourceDir, extTarget);
            else
                warnings.Add("未找到扩展源码/构建目录 ext/browser-extension-mv3，跳过扩展文件同步。");
        }

        var launcherPath = WriteNativeHostLauncher(layout, relayRoot, options.CliExecutablePath, warnings);
        var origins = BuildAllowedOrigins(layout, options.AdditionalExtensionIds);
        var manifestPath = NativeHostManifestPath(layout);

        var manifestPayload = new
        {
            name = HostName,
            description = "FuFuCode Browser Relay Native Messaging Host",
            path = launcherPath,
            type = "stdio",
            allowed_origins = origins
        };
        WriteAtomicUtf8(manifestPath, JsonSerializer.Serialize(manifestPayload, JsonOptions));

        var registered = options.RegisterSystemBrowsers
            ? RegisterNativeMessagingBrowsers(manifestPath, warnings)
            : new List<string>();

        var installsPath = InstallsJsonPath(layout);
        var extVersion = ReadManifestVersion(sourceDir ?? extTarget);
        var installsPayload = new
        {
            hostName = HostName,
            dataRoot = layout.Root,
            extensionId = DefaultExtensionId,
            extensionVersion = extVersion,
            extensionDirectory = Directory.Exists(extTarget) ? extTarget : (sourceDir ?? extTarget),
            nativeHostScriptPath = launcherPath,
            nativeHostManifestPath = manifestPath,
            allowedOrigins = origins,
            registeredBrowsers = registered,
            updatedAtUtc = DateTimeOffset.UtcNow
        };
        WriteAtomicUtf8(installsPath, JsonSerializer.Serialize(installsPayload, JsonOptions));

        return new BrowserRelayInstallResult(
            layout.Root,
            Directory.Exists(extTarget) ? extTarget : (sourceDir ?? extTarget),
            sourceDir,
            launcherPath,
            manifestPath,
            installsPath,
            origins,
            registered,
            warnings);
    }

    public static string? FindExtensionSource(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
            candidates.Add(explicitPath);

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "extensions", "browser-extension-mv3"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "ext", "browser-extension-mv3"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "FuFuCode", "ext", "browser-extension-mv3"));

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            candidates.Add(Path.Combine(dir.FullName, "ext", "browser-extension-mv3"));

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(Path.Combine(full, "manifest.json")))
                    return full;
            }
            catch { }
        }
        return null;
    }

    public static string? FindCliExecutableOrDll(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var candidates = new List<string>();
        var baseDir = AppContext.BaseDirectory;
        var exeNames = OperatingSystem.IsWindows()
            ? new[] { "ffc.exe", "fufucode.exe", "FuFuCode.Cli.exe", "FuFuCode.Cli.dll" }
            : new[] { "ffc", "fufucode", "FuFuCode.Cli", "FuFuCode.Cli.dll" };

        foreach (var name in exeNames)
            candidates.Add(Path.Combine(baseDir, name));

        if (Environment.ProcessPath is { Length: > 0 } proc &&
            Path.GetFileName(proc).Contains("Cli", StringComparison.OrdinalIgnoreCase))
            candidates.Insert(0, proc);

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var cliBin = Path.Combine(dir.FullName, "src", "FuFuCode.Cli", "bin");
            if (Directory.Exists(cliBin))
            {
                foreach (var name in exeNames)
                {
                    candidates.Add(Path.Combine(cliBin, "Release", "net11.0", name));
                    candidates.Add(Path.Combine(cliBin, "Debug", "net11.0", name));
                }
            }
        }

        foreach (var c in candidates)
        {
            try
            {
                var full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    private static string WriteNativeHostLauncher(
        AppDataLayout layout,
        string relayRoot,
        string? explicitCliPath,
        List<string> warnings)
    {
        var cliTarget = FindCliExecutableOrDll(explicitCliPath);
        if (cliTarget is null)
            warnings.Add("未定位到 FuFuCode.Cli 可执行文件，已回退通过 PATH 中的 fufucode 命令启动 Native Host。");

        if (OperatingSystem.IsWindows())
        {
            var cmdPath = Path.Combine(relayRoot, "native-host.cmd");
            var invoke = cliTarget is null
                ? $"fufucode browser-relay native-host --data-root \"{layout.Root}\""
                : cliTarget.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? $"dotnet \"{cliTarget}\" browser-relay native-host --data-root \"{layout.Root}\""
                    : $"\"{cliTarget}\" browser-relay native-host --data-root \"{layout.Root}\"";
            var content = $"@echo off\r\nsetlocal\r\n{invoke} %*\r\n";
            File.WriteAllText(cmdPath, content, new UTF8Encoding(false));
            return cmdPath;
        }
        else
        {
            var shPath = Path.Combine(relayRoot, "native-host.sh");
            var invoke = cliTarget is null
                ? $"exec fufucode browser-relay native-host --data-root \"{EscapeShell(layout.Root)}\" \"$@\""
                : cliTarget.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? $"exec dotnet \"{EscapeShell(cliTarget)}\" browser-relay native-host --data-root \"{EscapeShell(layout.Root)}\" \"$@\""
                    : $"exec \"{EscapeShell(cliTarget)}\" browser-relay native-host --data-root \"{EscapeShell(layout.Root)}\" \"$@\"";
            var content = $"#!/usr/bin/env sh\n{invoke}\n";
            File.WriteAllText(shPath, content, new UTF8Encoding(false));
            TryChmodExecutable(shPath);
            return shPath;
        }
    }

    private static List<string> BuildAllowedOrigins(AppDataLayout layout, IReadOnlyList<string>? extraIds)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DefaultExtensionOrigin };

        var installsPath = InstallsJsonPath(layout);
        if (File.Exists(installsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(installsPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("allowedOrigins", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                        if (item.GetString() is { Length: > 0 } existing)
                            set.Add(NormalizeOrigin(existing));
                }
            }
            catch { }
        }

        if (extraIds is not null)
        {
            foreach (var raw in extraIds)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    set.Add(NormalizeOrigin(raw));
            }
        }

        return set.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static string NormalizeOrigin(string idOrOrigin)
    {
        var trimmed = idOrOrigin.Trim();
        if (trimmed.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
        return $"chrome-extension://{trimmed.Trim('/')}/";
    }

    private static List<string> RegisterNativeMessagingBrowsers(string manifestPath, List<string> warnings)
    {
        var registered = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var targets = new (string Browser, string SubKey)[]
            {
                ("Chrome", $@"Software\Google\Chrome\NativeMessagingHosts\{HostName}"),
                ("Edge", $@"Software\Microsoft\Edge\NativeMessagingHosts\{HostName}"),
                ("Brave", $@"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\{HostName}"),
                ("Chromium", $@"Software\Chromium\NativeMessagingHosts\{HostName}")
            };
            foreach (var (browser, subKey) in targets)
            {
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
                    key?.SetValue(null, manifestPath, RegistryValueKind.String);
                    registered.Add(browser);
                }
                catch (Exception ex)
                {
                    warnings.Add($"{browser} 注册表写入失败：{ex.Message}");
                }
            }
            return registered;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return registered;

        var dirs = OperatingSystem.IsMacOS()
            ? new (string Browser, string Dir)[]
            {
                ("Chrome", Path.Combine(home, "Library", "Application Support", "Google", "Chrome", "NativeMessagingHosts")),
                ("Edge", Path.Combine(home, "Library", "Application Support", "Microsoft Edge", "NativeMessagingHosts")),
                ("Chromium", Path.Combine(home, "Library", "Application Support", "Chromium", "NativeMessagingHosts"))
            }
            : new (string Browser, string Dir)[]
            {
                ("Chrome", Path.Combine(home, ".config", "google-chrome", "NativeMessagingHosts")),
                ("Edge", Path.Combine(home, ".config", "microsoft-edge", "NativeMessagingHosts")),
                ("Brave", Path.Combine(home, ".config", "BraveSoftware", "Brave-Browser", "NativeMessagingHosts")),
                ("Chromium", Path.Combine(home, ".config", "chromium", "NativeMessagingHosts"))
            };

        var manifestJson = File.ReadAllText(manifestPath, Encoding.UTF8);
        foreach (var (browser, dir) in dirs)
        {
            try
            {
                Directory.CreateDirectory(dir);
                WriteAtomicUtf8(Path.Combine(dir, $"{HostName}.json"), manifestJson);
                registered.Add(browser);
            }
            catch (Exception ex)
            {
                warnings.Add($"{browser} 清单写入失败：{ex.Message}");
            }
        }
        return registered;
    }

    private static void CopyDirectoryClean(string sourceDir, string targetDir)
    {
        if (Directory.Exists(targetDir))
        {
            foreach (var oldFile in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(oldFile); } catch { }
            }
        }
        Directory.CreateDirectory(targetDir);
        foreach (var srcFile in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            if (rel.StartsWith(".git", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase))
                continue;
            var dstFile = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(srcFile, dstFile, overwrite: true);
        }
    }

    private static string? ReadManifestVersion(string? extDir)
    {
        if (string.IsNullOrWhiteSpace(extDir)) return null;
        var manifest = Path.Combine(extDir, "manifest.json");
        if (!File.Exists(manifest)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest, Encoding.UTF8));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAtomicUtf8(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp.{Guid.NewGuid():N}");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static string EscapeShell(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static void TryChmodExecutable(string path)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("chmod", $"+x \"{path}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(1500);
        }
        catch { }
    }
}
