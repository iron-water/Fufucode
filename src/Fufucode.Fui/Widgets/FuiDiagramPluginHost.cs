using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Fufucode.Core;

namespace Fufucode.Fui;

internal enum DiagramPluginStatus
{
    NotApplicable,
    Rendered,
    PluginMissing,
    PluginDisabled,
    RenderFailed
}

internal sealed record DiagramPluginPayload(
    string PluginId,
    string MediaType,
    byte[] Data,
    string? SvgText = null);

internal sealed record DiagramPluginResult(
    DiagramPluginStatus Status,
    string? PluginId,
    string? Notice,
    ImageRaster? Raster,
    DiagramPluginPayload? Payload)
{
    internal static DiagramPluginResult NotApplicable { get; } =
        new(DiagramPluginStatus.NotApplicable, null, null, null, null);
}

internal sealed record DiagramPluginDescriptor(
    string Id,
    string Name,
    string Version,
    string Directory,
    string EntryAssemblyPath,
    string? RendererType,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> Extensions,
    bool FromOverride,
    bool IsEnabled);

/// <summary>
/// Optional diagram plugin host for FUI: dynamically discovers installed diagram plugins from
/// <c>&lt;dataRoot&gt;/plugins/&lt;id&gt;/manifest.json</c> (plus optional <c>FUFUCODE_PLUGIN_DIRS</c> override),
/// loads plugin assemblies in isolated collectible <see cref="AssemblyLoadContext"/> instances without
/// locking files on disk, and rasterizes returned SVG/PNG payloads through FUI's existing
/// <see cref="ImageRaster"/> pipeline (SIXEL or TrueColor half-block).
/// Zero static or compile-time references to PlantUML, Draw.io, or any concrete diagram plugin.
/// </summary>
internal sealed class FuiDiagramPluginHost : IDisposable
{
    internal const string PluginDirsEnvironmentVariable = "FUFUCODE_PLUGIN_DIRS";

    internal static FuiDiagramPluginHost Default { get; } = new();

    private sealed record KnownOptionalDiagram(
        string PluginId,
        string DisplayName,
        string[] Languages,
        string[] Extensions,
        string MissingNotice);

    // Pure metadata table for honest "missing plugin" notices — zero assembly or type references.
    private static readonly KnownOptionalDiagram[] KnownOptionalDiagrams =
    [
        new(
            "diagram.plantuml",
            "PlantUML",
            ["plantuml", "puml", "uml"],
            [".puml", ".plantuml", ".pu"],
            "PlantUML 渲染需要安装可选插件 diagram.plantuml"),
        new(
            "diagram.drawio",
            "Draw.io",
            ["drawio", "mxgraph", "diagrams.net"],
            [".drawio", ".drawio.xml", ".drawio.svg", ".drawio.png"],
            "Draw.io 渲染需要安装可选插件 diagram.drawio")
    ];

    private sealed record StoredPluginState(bool IsInstalled, bool IsEnabled);

    private sealed record LoadedPlugin(
        string EntryAssemblyPath,
        long LastWriteTicksUtc,
        DiagramPluginLoadContext LoadContext,
        Func<string, string?, byte[]?, string?, bool, int, int, InvokeOutcome> Invoker);

    private sealed record InvokeOutcome(bool Ok, string MediaType, byte[] Data, string? Error);

    private readonly string? _explicitDataRoot;
    private readonly IReadOnlyList<string>? _extraPluginDirectories;
    private readonly bool _readEnvironmentOverride;
    private readonly object _gate = new();
    private readonly Dictionary<string, LoadedPlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal FuiDiagramPluginHost(
        string? dataRoot = null,
        IReadOnlyList<string>? extraPluginDirectories = null,
        bool readEnvironmentOverride = true)
    {
        _explicitDataRoot = string.IsNullOrWhiteSpace(dataRoot) ? null : Path.GetFullPath(dataRoot);
        _extraPluginDirectories = extraPluginDirectories;
        _readEnvironmentOverride = readEnvironmentOverride;
    }

    internal static bool IsDarkBackground(int rgb)
    {
        var r = (rgb >> 16) & 255;
        var g = (rgb >> 8) & 255;
        var b = rgb & 255;
        return (0.299 * r + 0.587 * g + 0.114 * b) < 128.0;
    }

    internal static bool IsKnownOptionalLanguage(string? language) =>
        FindKnownByLanguage(NormalizeLanguage(language)) is not null;

    internal static bool IsKnownOptionalExtension(string? pathOrExtension) =>
        FindKnownByExtension(pathOrExtension) is not null;

    internal bool CanHandleLanguage(string? language)
    {
        var norm = NormalizeLanguage(language);
        if (norm.Length == 0) return false;
        if (FindKnownByLanguage(norm) is not null) return true;
        foreach (var plugin in DiscoverPlugins())
        {
            if (plugin.Languages.Any(l => string.Equals(l, norm, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    internal bool CanHandleFile(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return false;
        if (FindKnownByExtension(pathOrFileName) is not null) return true;
        foreach (var plugin in DiscoverPlugins())
        {
            if (MatchesAnyExtension(pathOrFileName, plugin.Extensions))
                return true;
        }
        return false;
    }

    internal IReadOnlyList<DiagramPluginDescriptor> DiscoverPlugins()
    {
        var dataRoot = ResolveDataRoot();
        var states = ReadPluginStates(dataRoot);
        var discovered = new Dictionary<string, DiagramPluginDescriptor>(StringComparer.OrdinalIgnoreCase);

        // 1. Dev / test override directories take highest precedence.
        foreach (var root in EnumerateOverrideRoots())
            ScanRootForPlugins(root, fromOverride: true, states, discovered);

        // 2. Installed user plugins under <dataRoot>/plugins/<id>/manifest.json.
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var pluginsDir = Path.Combine(dataRoot, "plugins");
            if (Directory.Exists(pluginsDir))
                ScanRootForPlugins(pluginsDir, fromOverride: false, states, discovered);
        }

        return discovered.Values
            .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal DiagramPluginResult RenderFence(
        string language,
        string source,
        int availableColumns,
        ImageCells? cell,
        bool? isDark = null,
        int maxRows = 18)
    {
        var effectiveDark = isDark ?? (cell is { } c ? IsDarkBackground(c.Background) : true);
        var (maxW, maxH) = ComputeTargetPixels(availableColumns, cell, maxRows);
        var payloadResult = RenderFencePayload(language, source, effectiveDark, maxW, maxH);
        return RasterizeOutcome(payloadResult, availableColumns, cell, effectiveDark, maxRows);
    }

    internal DiagramPluginResult RenderFile(
        string filePath,
        int availableColumns,
        ImageCells? cell,
        bool? isDark = null,
        int maxRows = 18)
    {
        var effectiveDark = isDark ?? (cell is { } c ? IsDarkBackground(c.Background) : true);
        var (maxW, maxH) = ComputeTargetPixels(availableColumns, cell, maxRows);
        var payloadResult = RenderFilePayload(filePath, effectiveDark, maxW, maxH);
        return RasterizeOutcome(payloadResult, availableColumns, cell, effectiveDark, maxRows);
    }

    internal DiagramPluginResult RenderFileBytes(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        int availableColumns,
        ImageCells? cell,
        bool? isDark = null,
        int maxRows = 18)
    {
        var effectiveDark = isDark ?? (cell is { } c ? IsDarkBackground(c.Background) : true);
        var (maxW, maxH) = ComputeTargetPixels(availableColumns, cell, maxRows);
        var payloadResult = RenderFileBytesPayload(bytes, fileNameOrPath, effectiveDark, maxW, maxH);
        return RasterizeOutcome(payloadResult, availableColumns, cell, effectiveDark, maxRows);
    }

    internal DiagramPluginResult RenderFencePayload(
        string language,
        string source,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        var norm = NormalizeLanguage(language);
        if (norm.Length == 0) return DiagramPluginResult.NotApplicable;

        var plugins = DiscoverPlugins();
        var match = plugins.FirstOrDefault(p =>
            p.Languages.Any(l => string.Equals(l, norm, StringComparison.OrdinalIgnoreCase)));

        if (match is null)
        {
            var known = FindKnownByLanguage(norm);
            return known is not null
                ? new(DiagramPluginStatus.PluginMissing, known.PluginId, known.MissingNotice, null, null)
                : DiagramPluginResult.NotApplicable;
        }

        if (!match.IsEnabled)
            return DisabledResult(match);

        return InvokePlugin(match, norm, source ?? "", null, null, isDark, maxWidthPx, maxHeightPx);
    }

    internal DiagramPluginResult RenderFilePayload(
        string filePath,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return DiagramPluginResult.NotApplicable;

        var plugins = DiscoverPlugins();
        var match = FindBestPluginForFile(plugins, filePath, out var matchedExt);
        if (match is null)
        {
            var known = FindKnownByExtension(filePath);
            return known is not null
                ? new(DiagramPluginStatus.PluginMissing, known.PluginId, known.MissingNotice, null, null)
                : DiagramPluginResult.NotApplicable;
        }

        if (!match.IsEnabled)
            return DisabledResult(match);

        if (!File.Exists(filePath))
            return new(DiagramPluginStatus.RenderFailed, match.Id, $"图表文件不存在：{filePath}", null, null);

        byte[] rawBytes;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > ProjectFiles.MaxAttachmentBytes)
                return new(DiagramPluginStatus.RenderFailed, match.Id, $"图表文件过大：{Path.GetFileName(filePath)}", null, null);
            rawBytes = File.ReadAllBytes(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(DiagramPluginStatus.RenderFailed, match.Id, $"无法读取图表文件：{ex.Message}", null, null);
        }

        var isBinaryPng = matchedExt.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || LooksLikePng(rawBytes);
        var sourceText = isBinaryPng ? null : Encoding.UTF8.GetString(rawBytes);
        return InvokePlugin(match, matchedExt, sourceText, rawBytes, filePath, isDark, maxWidthPx, maxHeightPx);
    }

    internal DiagramPluginResult RenderFileBytesPayload(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath)) return DiagramPluginResult.NotApplicable;

        var plugins = DiscoverPlugins();
        var match = FindBestPluginForFile(plugins, fileNameOrPath, out var matchedExt);
        if (match is null)
        {
            var known = FindKnownByExtension(fileNameOrPath);
            return known is not null
                ? new(DiagramPluginStatus.PluginMissing, known.PluginId, known.MissingNotice, null, null)
                : DiagramPluginResult.NotApplicable;
        }

        if (!match.IsEnabled)
            return DisabledResult(match);

        if (bytes.IsEmpty)
            return new(DiagramPluginStatus.RenderFailed, match.Id, "图表内容为空。", null, null);

        var rawBytes = bytes.ToArray();
        var isBinaryPng = matchedExt.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || LooksLikePng(rawBytes);
        var sourceText = isBinaryPng ? null : Encoding.UTF8.GetString(rawBytes);
        return InvokePlugin(match, matchedExt, sourceText, rawBytes, fileNameOrPath, isDark, maxWidthPx, maxHeightPx);
    }

    internal void InvalidateCache()
    {
        lock (_gate)
        {
            foreach (var entry in _loaded.Values)
                entry.LoadContext.Unload();
            _loaded.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _loaded.Values)
                entry.LoadContext.Unload();
            _loaded.Clear();
        }
    }

    private DiagramPluginResult InvokePlugin(
        DiagramPluginDescriptor plugin,
        string format,
        string? sourceText,
        byte[]? sourceBytes,
        string? filePath,
        bool isDark,
        int maxWidthPx,
        int maxHeightPx)
    {
        try
        {
            var loaded = GetOrLoadPlugin(plugin);
            var outcome = loaded.Invoker(format, sourceText, sourceBytes, filePath, isDark,
                Math.Clamp(maxWidthPx, 120, 4096), Math.Clamp(maxHeightPx, 80, 4096));

            if (!outcome.Ok || outcome.Data.Length == 0)
            {
                var err = string.IsNullOrWhiteSpace(outcome.Error)
                    ? $"插件 {plugin.Id} 渲染失败。"
                    : outcome.Error.Trim();
                return new(DiagramPluginStatus.RenderFailed, plugin.Id, err, null, null);
            }

            var mediaType = NormalizeMediaType(outcome.MediaType, outcome.Data);
            if (mediaType is null)
                return new(DiagramPluginStatus.RenderFailed, plugin.Id,
                    $"插件 {plugin.Id} 返回了不支持的图像格式：{outcome.MediaType}", null, null);

            string? svgText = string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase)
                ? Encoding.UTF8.GetString(outcome.Data)
                : null;

            var payload = new DiagramPluginPayload(plugin.Id, mediaType, outcome.Data, svgText);
            return new(DiagramPluginStatus.Rendered, plugin.Id, null, null, payload);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException is not null
                ? tie.InnerException
                : ex;
            return new(DiagramPluginStatus.RenderFailed, plugin.Id,
                $"插件 {plugin.Id} 执行异常：{inner.Message}", null, null);
        }
    }

    private static DiagramPluginResult RasterizeOutcome(
        DiagramPluginResult payloadResult,
        int availableColumns,
        ImageCells? cell,
        bool isDark,
        int maxRows)
    {
        if (payloadResult.Status != DiagramPluginStatus.Rendered || payloadResult.Payload is not { } payload)
            return payloadResult;

        var raster = cell is { } pixels
            ? ImageRaster.Create(payload.Data, payload.MediaType, availableColumns, pixels, maxRows)
            : ImageRaster.CreateHalfBlock(
                payload.Data,
                payload.MediaType,
                availableColumns,
                Math.Min(maxRows, 16),
                backgroundRgb: isDark ? 0x12151C : 0xF8F9FA);

        if (raster is null)
        {
            return new(
                DiagramPluginStatus.RenderFailed,
                payload.PluginId,
                $"插件 {payload.PluginId} 输出的图像无法解码或未通过 SVG 安全校验。",
                null,
                payload);
        }

        return payloadResult with { Raster = raster };
    }

    private LoadedPlugin GetOrLoadPlugin(DiagramPluginDescriptor plugin)
    {
        if (!File.Exists(plugin.EntryAssemblyPath))
            throw new FileNotFoundException($"插件程序集不存在：{plugin.EntryAssemblyPath}", plugin.EntryAssemblyPath);

        var ticks = File.GetLastWriteTimeUtc(plugin.EntryAssemblyPath).Ticks;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loaded.TryGetValue(plugin.Id, out var cached))
            {
                if (string.Equals(cached.EntryAssemblyPath, plugin.EntryAssemblyPath, StringComparison.OrdinalIgnoreCase) &&
                    cached.LastWriteTicksUtc == ticks)
                {
                    return cached;
                }
                cached.LoadContext.Unload();
                _loaded.Remove(plugin.Id);
            }

            var alc = new DiagramPluginLoadContext(plugin.Directory);
            try
            {
                Assembly assembly;
                using (var stream = File.OpenRead(plugin.EntryAssemblyPath))
                    assembly = alc.LoadFromStream(stream);

                var invoker = BindRendererInvoker(assembly, plugin.RendererType);
                var entry = new LoadedPlugin(plugin.EntryAssemblyPath, ticks, alc, invoker);
                _loaded[plugin.Id] = entry;
                return entry;
            }
            catch
            {
                alc.Unload();
                throw;
            }
        }
    }

    private static Func<string, string?, byte[]?, string?, bool, int, int, InvokeOutcome> BindRendererInvoker(
        Assembly assembly,
        string? explicitTypeName)
    {
        Type? targetType = null;
        if (!string.IsNullOrWhiteSpace(explicitTypeName))
            targetType = assembly.GetType(explicitTypeName, throwOnError: false);

        if (targetType is not null)
        {
            var bound = TryBindType(targetType);
            if (bound is not null) return bound;
            throw new InvalidOperationException($"渲染类型 '{explicitTypeName}' 未提供兼容的 Render / RenderSvg 契约方法。");
        }

        foreach (var candidate in assembly.GetExportedTypes())
        {
            if (candidate.IsAbstract || candidate.IsInterface) continue;
            var bound = TryBindType(candidate);
            if (bound is not null) return bound;
        }

        throw new InvalidOperationException($"程序集 '{assembly.GetName().Name}' 中未找到兼容的图表渲染入口类型。");
    }

    private static Func<string, string?, byte[]?, string?, bool, int, int, InvokeOutcome>? TryBindType(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

        // 1. Primary 7-parameter contract:
        //    Render(string format, string? sourceText, byte[]? sourceBytes, string? filePath, bool isDark, int maxWidthPx, int maxHeightPx)
        var m7 = type.GetMethod("Render", flags, null,
            [typeof(string), typeof(string), typeof(byte[]), typeof(string), typeof(bool), typeof(int), typeof(int)], null);
        if (m7 is not null && TryPrepareInstance(type, m7, out var inst7))
        {
            return (format, text, bytes, path, dark, w, h) =>
                NormalizeInvokeResult(m7.Invoke(inst7, [format, text, bytes, path, dark, w, h]));
        }

        // 2. 6-parameter contract:
        //    Render(string format, string source, string? filePath, bool isDark, int maxWidthPx, int maxHeightPx)
        var m6 = type.GetMethod("Render", flags, null,
            [typeof(string), typeof(string), typeof(string), typeof(bool), typeof(int), typeof(int)], null);
        if (m6 is not null && TryPrepareInstance(type, m6, out var inst6))
        {
            return (format, text, _, path, dark, w, h) =>
                NormalizeInvokeResult(m6.Invoke(inst6, [format, text ?? "", path, dark, w, h]));
        }

        // 3. 5-parameter contract:
        //    Render(string format, string source, bool isDark, int maxWidthPx, int maxHeightPx)
        var m5 = type.GetMethod("Render", flags, null,
            [typeof(string), typeof(string), typeof(bool), typeof(int), typeof(int)], null);
        if (m5 is not null && TryPrepareInstance(type, m5, out var inst5))
        {
            return (format, text, _, _, dark, w, h) =>
                NormalizeInvokeResult(m5.Invoke(inst5, [format, text ?? "", dark, w, h]));
        }

        // 4. Minimal SVG-only contract:
        //    RenderSvg(string source, bool isDark) -> string
        var mSvg = type.GetMethod("RenderSvg", flags, null, [typeof(string), typeof(bool)], null);
        if (mSvg is not null && TryPrepareInstance(type, mSvg, out var instSvg))
        {
            return (_, text, _, _, dark, _, _) =>
                NormalizeInvokeResult(mSvg.Invoke(instSvg, [text ?? "", dark]));
        }

        return null;
    }

    private static bool TryPrepareInstance(Type type, MethodInfo method, out object? instance)
    {
        if (method.IsStatic)
        {
            instance = null;
            return true;
        }
        var ctor = type.GetConstructor(Type.EmptyTypes);
        if (ctor is null)
        {
            instance = null;
            return false;
        }
        instance = Activator.CreateInstance(type);
        return instance is not null;
    }

    private static InvokeOutcome NormalizeInvokeResult(object? raw)
    {
        if (raw is null)
            return new(false, "", [], "插件未返回渲染结果。");

        if (raw is ValueTuple<bool, string, byte[], string?> fullTuple)
            return new(fullTuple.Item1, fullTuple.Item2 ?? "", fullTuple.Item3 ?? [], fullTuple.Item4);

        if (raw is ValueTuple<bool, string, string?> svgTuple)
        {
            var bytes = string.IsNullOrEmpty(svgTuple.Item2) ? [] : Encoding.UTF8.GetBytes(svgTuple.Item2);
            return new(svgTuple.Item1, "image/svg+xml", bytes, svgTuple.Item3);
        }

        if (raw is string svg)
        {
            if (string.IsNullOrWhiteSpace(svg))
                return new(false, "", [], "插件返回了空的 SVG。");
            return new(true, "image/svg+xml", Encoding.UTF8.GetBytes(svg), null);
        }

        if (raw is byte[] bytesOnly)
        {
            if (bytesOnly.Length == 0)
                return new(false, "", [], "插件返回了空图像字节。");
            var sniffed = LooksLikePng(bytesOnly) ? "image/png" : "image/svg+xml";
            return new(true, sniffed, bytesOnly, null);
        }

        // Duck-typed record/class with Ok/MediaType/Data/Error or Svg properties.
        var t = raw.GetType();
        var okProp = t.GetProperty("Ok");
        if (okProp?.PropertyType == typeof(bool))
        {
            var ok = (bool)(okProp.GetValue(raw) ?? false);
            var err = t.GetProperty("Error")?.GetValue(raw) as string;
            var media = t.GetProperty("MediaType")?.GetValue(raw) as string ?? "";
            var data = t.GetProperty("Data")?.GetValue(raw) as byte[];
            if (data is null && t.GetProperty("Svg")?.GetValue(raw) is string s && s.Length > 0)
            {
                data = Encoding.UTF8.GetBytes(s);
                if (media.Length == 0) media = "image/svg+xml";
            }
            return new(ok, media, data ?? [], err);
        }

        return new(false, "", [], $"插件返回了无法识别的结果类型：{t.Name}");
    }

    private static string? NormalizeMediaType(string? hint, byte[] data)
    {
        var normalized = hint?.Trim().ToLowerInvariant() ?? "";
        if (normalized is "image/svg+xml" or "svg") return "image/svg+xml";
        if (normalized is "image/png" or "png") return "image/png";
        if (LooksLikePng(data)) return "image/png";
        if (ImageDecoder.LooksLikeSvg(data)) return "image/svg+xml";
        return null;
    }

    private static bool LooksLikePng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private string? ResolveDataRoot()
    {
        if (!string.IsNullOrWhiteSpace(_explicitDataRoot))
            return _explicitDataRoot;
        try
        {
            return AppDataLayout.DefaultRoot();
        }
        catch
        {
            return null;
        }
    }

    private IEnumerable<string> EnumerateOverrideRoots()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (_extraPluginDirectories is not null)
        {
            foreach (var raw in _extraPluginDirectories)
            {
                if (TryNormalizeDir(raw, out var dir) && seen.Add(dir))
                    yield return dir;
            }
        }

        if (_readEnvironmentOverride)
        {
            var env = Environment.GetEnvironmentVariable(PluginDirsEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(env))
            {
                foreach (var part in env.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cleaned = part.Trim('"');
                    if (TryNormalizeDir(cleaned, out var dir) && seen.Add(dir))
                        yield return dir;
                }
            }
        }
    }

    private static bool TryNormalizeDir(string? raw, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            var candidate = Path.GetFullPath(raw.Trim());
            if (!Directory.Exists(candidate)) return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ScanRootForPlugins(
        string rootDir,
        bool fromOverride,
        Dictionary<string, StoredPluginState> states,
        Dictionary<string, DiagramPluginDescriptor> discovered)
    {
        if (File.Exists(Path.Combine(rootDir, "manifest.json")))
        {
            TryRegisterPluginDirectory(rootDir, fromOverride, states, discovered);
            return;
        }

        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(rootDir);
        }
        catch
        {
            return;
        }

        foreach (var sub in subdirs)
        {
            var name = Path.GetFileName(sub);
            if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
            if (File.Exists(Path.Combine(sub, "manifest.json")))
                TryRegisterPluginDirectory(sub, fromOverride, states, discovered);
        }
    }

    private static void TryRegisterPluginDirectory(
        string pluginDir,
        bool fromOverride,
        Dictionary<string, StoredPluginState> states,
        Dictionary<string, DiagramPluginDescriptor> discovered)
    {
        if (HasReparsePointInPath(pluginDir)) return;

        var manifestPath = Path.Combine(pluginDir, "manifest.json");
        string json;
        try
        {
            json = File.ReadAllText(manifestPath);
        }
        catch
        {
            return;
        }

        DiagramManifestInfo? parsed;
        try
        {
            parsed = ParseDiagramManifest(json);
        }
        catch
        {
            return;
        }
        if (parsed is null) return;
        if (discovered.ContainsKey(parsed.Id)) return;

        if (!TryValidateSafeFileName(parsed.EntryAssembly, out var safeAssembly))
            return;

        var entryPath = Path.GetFullPath(Path.Combine(pluginDir, safeAssembly));
        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pluginDir)) + Path.DirectorySeparatorChar;
        if (!entryPath.StartsWith(normalizedDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;
        if (!File.Exists(entryPath) || HasReparsePointInPath(entryPath))
            return;

        var isEnabled = true;
        if (!fromOverride && states.TryGetValue(parsed.Id, out var stored))
        {
            if (!stored.IsInstalled) return;
            isEnabled = stored.IsEnabled;
        }

        discovered[parsed.Id] = new DiagramPluginDescriptor(
            parsed.Id,
            parsed.Name,
            parsed.Version,
            pluginDir,
            entryPath,
            parsed.RendererType,
            parsed.Languages,
            parsed.Extensions,
            fromOverride,
            isEnabled);
    }

    private sealed record DiagramManifestInfo(
        string Id,
        string Name,
        string Version,
        string EntryAssembly,
        string? RendererType,
        string[] Languages,
        string[] Extensions);

    private static DiagramManifestInfo? ParseDiagramManifest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        string? id = null;
        string? name = null;
        string? version = null;
        string? entryAssembly = null;
        string? rendererType = null;
        var hasDiagramCapability = false;
        var languages = new List<string>();
        var extensions = new List<string>();

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                id = prop.Value.GetString()?.Trim();
            else if (prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                name = prop.Value.GetString()?.Trim();
            else if (prop.Name.Equals("version", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                version = prop.Value.GetString()?.Trim();
            else if (prop.Name.Equals("entryAssembly", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                entryAssembly = prop.Value.GetString()?.Trim();
            else if (prop.Name.Equals("capabilities", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String &&
                        string.Equals(item.GetString()?.Trim(), "DiagramRenderer", StringComparison.OrdinalIgnoreCase))
                    {
                        hasDiagramCapability = true;
                    }
                }
            }
            else if (prop.Name.Equals("diagram", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object)
            {
                hasDiagramCapability = true;
                foreach (var dp in prop.Value.EnumerateObject())
                {
                    if (dp.Name.Equals("rendererType", StringComparison.OrdinalIgnoreCase) && dp.Value.ValueKind == JsonValueKind.String)
                        rendererType = dp.Value.GetString()?.Trim();
                    else if (dp.Name.Equals("languages", StringComparison.OrdinalIgnoreCase) && dp.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dp.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var lang = NormalizeLanguage(item.GetString());
                                if (lang.Length > 0 && !languages.Contains(lang, StringComparer.OrdinalIgnoreCase))
                                    languages.Add(lang);
                            }
                        }
                    }
                    else if (dp.Name.Equals("extensions", StringComparison.OrdinalIgnoreCase) && dp.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dp.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var ext = NormalizeExtension(item.GetString());
                                if (ext.Length > 0 && !extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                                    extensions.Add(ext);
                            }
                        }
                    }
                }
            }
        }

        if (!hasDiagramCapability) return null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(entryAssembly))
            return null;
        if (languages.Count == 0 && extensions.Count == 0)
            return null;

        return new DiagramManifestInfo(
            id,
            string.IsNullOrWhiteSpace(name) ? id : name,
            version,
            entryAssembly,
            string.IsNullOrWhiteSpace(rendererType) ? null : rendererType,
            languages.ToArray(),
            extensions.ToArray());
    }

    private static Dictionary<string, StoredPluginState> ReadPluginStates(string? dataRoot)
    {
        var result = new Dictionary<string, StoredPluginState>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dataRoot)) return result;

        var path = Path.Combine(dataRoot, "plugins.json");
        if (!File.Exists(path)) return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            if (!TryGetPropertyIgnoreCase(doc.RootElement, "states", out var statesEl) ||
                statesEl.ValueKind != JsonValueKind.Object)
                return result;

            foreach (var entry in statesEl.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                var isInstalled = TryGetBoolIgnoreCase(entry.Value, "isInstalled", out var inst) && inst;
                var isEnabled = TryGetBoolIgnoreCase(entry.Value, "isEnabled", out var en) && en;
                result[entry.Name] = new StoredPluginState(isInstalled, isEnabled);
            }
        }
        catch
        {
            // Malformed plugins.json degrades safely without crashing rendering.
        }
        return result;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryGetBoolIgnoreCase(JsonElement obj, string name, out bool value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var el) &&
            el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    private static DiagramPluginResult DisabledResult(DiagramPluginDescriptor plugin) =>
        new(DiagramPluginStatus.PluginDisabled, plugin.Id,
            $"{plugin.Name} 插件 {plugin.Id} 已停用，请在插件管理中启用。", null, null);

    private static KnownOptionalDiagram? FindKnownByLanguage(string normalizedLanguage)
    {
        if (normalizedLanguage.Length == 0) return null;
        foreach (var known in KnownOptionalDiagrams)
        {
            if (known.Languages.Any(l => string.Equals(l, normalizedLanguage, StringComparison.OrdinalIgnoreCase)))
                return known;
        }
        return null;
    }

    private static KnownOptionalDiagram? FindKnownByExtension(string? pathOrExt)
    {
        if (string.IsNullOrWhiteSpace(pathOrExt)) return null;
        foreach (var known in KnownOptionalDiagrams)
        {
            if (MatchesAnyExtension(pathOrExt, known.Extensions))
                return known;
        }
        return null;
    }

    private static DiagramPluginDescriptor? FindBestPluginForFile(
        IReadOnlyList<DiagramPluginDescriptor> plugins,
        string pathOrName,
        out string matchedExtension)
    {
        DiagramPluginDescriptor? best = null;
        var bestExt = "";
        var trimmed = pathOrName.Trim();
        foreach (var plugin in plugins)
        {
            foreach (var ext in plugin.Extensions)
            {
                if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && ext.Length > bestExt.Length)
                {
                    best = plugin;
                    bestExt = ext;
                }
            }
        }
        matchedExtension = bestExt;
        return best;
    }

    private static bool MatchesAnyExtension(string pathOrExt, IReadOnlyList<string> extensions)
    {
        var trimmed = pathOrExt.Trim();
        foreach (var ext in extensions)
        {
            if (trimmed.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "";
        var trimmed = language.Trim();
        var space = trimmed.IndexOfAny([' ', '\t', '{', ',']);
        if (space > 0) trimmed = trimmed[..space];
        return trimmed.ToLowerInvariant();
    }

    private static string NormalizeExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return "";
        var trimmed = ext.Trim().ToLowerInvariant();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private static (int WidthPx, int HeightPx) ComputeTargetPixels(int availableColumns, ImageCells? cell, int maxRows)
    {
        var colW = cell?.Width ?? 10;
        var rowH = cell?.Height ?? 20;
        var w = (int)Math.Clamp(availableColumns * (long)colW, 420, ImageRaster.MaxDisplayWidth);
        var h = (int)Math.Clamp(maxRows * (long)rowH, 280, Math.Max(ImageRaster.MaxDisplayHeight, 640));
        return (w, h);
    }

    private static bool TryValidateSafeFileName(string value, out string safe)
    {
        safe = "";
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Length > 180 || value.EndsWith('.'))
            return false;
        if (value.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            return false;
        safe = value;
        return true;
    }

    private static bool HasReparsePointInPath(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    private sealed class DiagramPluginLoadContext(string pluginDirectory) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly string _pluginDir = Path.GetFullPath(pluginDirectory);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.IsNullOrWhiteSpace(assemblyName.Name)) return null;

            var already = Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
            if (already is not null) return already;

            var host = Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
            if (host is not null) return host;

            var fileName = assemblyName.Name + ".dll";
            if (!TryValidateSafeFileName(fileName, out var safe)) return null;

            var localPath = Path.GetFullPath(Path.Combine(_pluginDir, safe));
            var prefix = Path.TrimEndingDirectorySeparator(_pluginDir) + Path.DirectorySeparatorChar;
            if (localPath.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                File.Exists(localPath) && !HasReparsePointInPath(localPath))
            {
                using var stream = File.OpenRead(localPath);
                return LoadFromStream(stream);
            }

            var hostCandidate = Path.Combine(AppContext.BaseDirectory, safe);
            if (File.Exists(hostCandidate))
                return Default.LoadFromAssemblyPath(hostCandidate);

            return null;
        }
    }
}
