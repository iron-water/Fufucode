namespace Fufucode.Core.Extensions;

/// <summary>一个已发现的扩展：清单 + 只读载荷目录（原地加载，不拷贝）。</summary>
public sealed record ExtensionPackage(ExtensionManifest Manifest, string Directory)
{
    public string Id => Manifest.Id;

    /// <summary>清单 <c>bin</c> 声明的独立宿主程序完整路径；Windows 上未写 .exe 时自动补上。未声明时为 null。</summary>
    public string? BinaryPath => Manifest.Bin is { } bin
        ? Path.Combine(Directory, OperatingSystem.IsWindows() && !bin.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? bin + ".exe" : bin)
        : null;
}

/// <summary>清单无法解析的目录；市场如实显示错误，不静默丢弃。</summary>
public sealed record ExtensionScanError(string Directory, string Error);

/// <summary>
/// 扫描扩展根目录下的 <c>*/manifest.json</c>。根目录按顺序优先：同 id 先到先得。
/// 默认根：环境变量 <c>FUFUCODE_EXTENSION_ROOT</c>（分号分隔），否则从程序目录向上找第一个含扩展的
/// <c>ext</c>（安装布局 <c>&lt;InstallRoot&gt;/ext</c>），再找开发期构建输出 <c>out/ext</c>。
/// </summary>
public sealed class ExtensionCatalog
{
    public const string RootVariable = "FUFUCODE_EXTENSION_ROOT";

    private ExtensionCatalog(IReadOnlyList<string> roots, IReadOnlyList<ExtensionPackage> packages, IReadOnlyList<ExtensionScanError> errors)
    {
        Roots = roots;
        All = packages;
        Errors = errors;
    }

    public IReadOnlyList<string> Roots { get; }
    public IReadOnlyList<ExtensionPackage> All { get; }
    public IReadOnlyList<ExtensionScanError> Errors { get; }

    /// <summary>声明承担某个 CLI 子命令的包（清单 <c>command</c>）；多个时按 id 序取第一个。</summary>
    public ExtensionPackage? FindCommand(string command) =>
        All.FirstOrDefault(p => string.Equals(p.Manifest.Command, command, StringComparison.OrdinalIgnoreCase));

    public ExtensionPackage? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ExtensionCatalog Scan(IEnumerable<string> roots)
    {
        var rootList = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var packages = new List<ExtensionPackage>();
        var errors = new List<ExtensionScanError>();
        foreach (var root in rootList.Where(Directory.Exists))
        {
            foreach (var directory in Directory.GetDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
            {
                var manifestPath = Path.Combine(directory, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                try
                {
                    ExtensionPathGuard.RejectLinks(directory);
                    var manifest = ExtensionManifest.Load(manifestPath);
                    if (packages.Any(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))) continue;
                    packages.Add(new(manifest, directory));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    errors.Add(new(directory, error.Message));
                }
            }
        }
        return new(rootList, packages.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray(), errors);
    }

    public static ExtensionCatalog ScanDefault() => Scan(DefaultRoots(AppContext.BaseDirectory));

    public static IReadOnlyList<string> DefaultRoots(string baseDirectory)
    {
        if (Environment.GetEnvironmentVariable(RootVariable) is { Length: > 0 } configured)
            return configured.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // 源码树根（有 Fufucode.sln）里的 ext/ 是源码不是载荷，只认它的构建输出 out/ext。
        var roots = new List<string>();
        if (FindUpward(baseDirectory, "ext", 5, sourceTree: false) is { } installed) roots.Add(installed);
        if (FindUpward(baseDirectory, Path.Combine("out", "ext"), 8, sourceTree: true) is { } built) roots.Add(built);
        return roots;
    }

    private static string? FindUpward(string start, string relative, int depth, bool sourceTree)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(start)); current is not null && depth-- >= 0; current = current.Parent)
        {
            if (!sourceTree && File.Exists(Path.Combine(current.FullName, "Fufucode.sln"))) continue;
            var candidate = Path.Combine(current.FullName, relative);
            if (Directory.Exists(candidate) &&
                Directory.EnumerateDirectories(candidate).Any(d => File.Exists(Path.Combine(d, "manifest.json"))))
                return candidate;
        }
        return null;
    }
}
