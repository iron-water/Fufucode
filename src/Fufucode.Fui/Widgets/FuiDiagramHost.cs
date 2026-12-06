using System.Text;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal enum DiagramHostStatus
{
    NotApplicable,
    Rendered,
    RenderFailed
}

internal sealed record DiagramHostPayload(
    string ExtensionId,
    string MediaType,
    byte[] Data,
    string? SvgText = null);

internal sealed record DiagramHostResult(
    DiagramHostStatus Status,
    string? ExtensionId,
    string? Notice,
    ImageRaster? Raster,
    DiagramHostPayload? Payload)
{
    internal static DiagramHostResult NotApplicable { get; } =
        new(DiagramHostStatus.NotApplicable, null, null, null, null);
}

/// <summary>
/// FUI 图表渲染宿主：直接读取 <see cref="ExtensionRuntime.Diagrams"/> 挂载点中已激活扩展贡献的
/// <see cref="DiagramRenderer"/>，不再自建加载上下文、不再写死具体扩展 ID。
/// </summary>
internal sealed class FuiDiagramHost : IDisposable
{
    internal static FuiDiagramHost Default { get; } = new();

    private readonly object _gate = new();
    private ExtensionRuntime? _attached;
    private readonly bool _ownsRuntime;
    private long _generation;

    internal long Generation => Volatile.Read(ref _generation);

    internal FuiDiagramHost() { }

    internal FuiDiagramHost(ExtensionRuntime runtime, bool ownsRuntime = false)
    {
        _attached = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _ownsRuntime = ownsRuntime;
        _attached.Changed += OnRuntimeChanged;
        Interlocked.Increment(ref _generation);
    }

    private void OnRuntimeChanged() => Interlocked.Increment(ref _generation);

    internal void Attach(ExtensionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        lock (_gate)
        {
            if (ReferenceEquals(_attached, runtime))
            {
                Interlocked.Increment(ref _generation);
                return;
            }
            if (_attached is not null) _attached.Changed -= OnRuntimeChanged;
            _attached = runtime;
            _attached.Changed += OnRuntimeChanged;
            Interlocked.Increment(ref _generation);
        }
    }

    internal void Detach(ExtensionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        lock (_gate)
        {
            if (ReferenceEquals(_attached, runtime))
            {
                _attached.Changed -= OnRuntimeChanged;
                _attached = null;
                Interlocked.Increment(ref _generation);
            }
        }
    }

    private IReadOnlyList<(string ExtensionId, DiagramRenderer Renderer)> ActiveRenderers()
    {
        ExtensionRuntime? runtime;
        lock (_gate) runtime = _attached;
        return runtime?.Diagrams.Entries ?? [];
    }

    internal static bool IsDarkBackground(int rgb)
    {
        var r = (rgb >> 16) & 255;
        var g = (rgb >> 8) & 255;
        var b = rgb & 255;
        return (0.299 * r + 0.587 * g + 0.114 * b) < 128.0;
    }

    internal bool HasActiveRenderers => ActiveRenderers().Count > 0;

    internal string GetActiveRendererSummary()
    {
        var entries = ActiveRenderers();
        if (entries.Count == 0) return "0 个（未加载图表渲染扩展）";
        var langs = entries
            .SelectMany(e => e.Renderer.Fences)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
        return langs.Length == 0
            ? $"{entries.Count} 个扩展渲染器"
            : $"{entries.Count} 个扩展渲染器（{string.Join(", ", langs)}）";
    }

    internal bool CanHandleLanguage(string? language) =>
        FindForLanguage(NormalizeLanguage(language)) is not null;

    internal bool CanHandleFile(string? pathOrFileName) =>
        !string.IsNullOrWhiteSpace(pathOrFileName) && FindForFile(pathOrFileName, out _) is not null;

    internal bool MayContainRegisteredSuffix(string line)
    {
        if (string.IsNullOrEmpty(line) || !line.Contains('.')) return false;
        foreach (var (_, renderer) in ActiveRenderers())
        {
            foreach (var suffix in renderer.FileSuffixes)
            {
                if (!string.IsNullOrEmpty(suffix) &&
                    line.Contains(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal DiagramHostResult RenderFence(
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

    internal DiagramHostResult RenderFile(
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

    internal DiagramHostResult RenderFileBytes(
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

    internal DiagramHostResult RenderFencePayload(
        string language,
        string source,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        var norm = NormalizeLanguage(language);
        if (norm.Length == 0) return DiagramHostResult.NotApplicable;
        var match = FindForLanguage(norm);
        if (match is null) return DiagramHostResult.NotApplicable;
        return Invoke(match.Value.ExtensionId, match.Value.Renderer,
            new(norm, source ?? "", null, null, isDark, ClampW(maxWidthPx), ClampH(maxHeightPx)));
    }

    internal DiagramHostResult RenderFilePayload(
        string filePath,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return DiagramHostResult.NotApplicable;
        var match = FindForFile(filePath, out var matchedExt);
        if (match is null) return DiagramHostResult.NotApplicable;

        if (!File.Exists(filePath))
            return new(DiagramHostStatus.RenderFailed, match.Value.ExtensionId, $"图表文件不存在：{filePath}", null, null);

        byte[] rawBytes;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > ProjectFiles.MaxAttachmentBytes)
                return new(DiagramHostStatus.RenderFailed, match.Value.ExtensionId, $"图表文件过大：{Path.GetFileName(filePath)}", null, null);
            rawBytes = File.ReadAllBytes(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(DiagramHostStatus.RenderFailed, match.Value.ExtensionId, $"无法读取图表文件：{ex.Message}", null, null);
        }

        var isBinaryPng = matchedExt.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || LooksLikePng(rawBytes);
        var sourceText = isBinaryPng ? null : Encoding.UTF8.GetString(rawBytes);
        return Invoke(match.Value.ExtensionId, match.Value.Renderer,
            new(matchedExt, sourceText, rawBytes, filePath, isDark, ClampW(maxWidthPx), ClampH(maxHeightPx)));
    }

    internal DiagramHostResult RenderFileBytesPayload(
        ReadOnlySpan<byte> bytes,
        string fileNameOrPath,
        bool isDark = true,
        int maxWidthPx = 960,
        int maxHeightPx = 640)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath)) return DiagramHostResult.NotApplicable;
        var match = FindForFile(fileNameOrPath, out var matchedExt);
        if (match is null) return DiagramHostResult.NotApplicable;

        if (bytes.IsEmpty)
            return new(DiagramHostStatus.RenderFailed, match.Value.ExtensionId, "图表内容为空。", null, null);

        var rawBytes = bytes.ToArray();
        var isBinaryPng = matchedExt.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || LooksLikePng(rawBytes);
        var sourceText = isBinaryPng ? null : Encoding.UTF8.GetString(rawBytes);
        return Invoke(match.Value.ExtensionId, match.Value.Renderer,
            new(matchedExt, sourceText, rawBytes, fileNameOrPath, isDark, ClampW(maxWidthPx), ClampH(maxHeightPx)));
    }

    private (string ExtensionId, DiagramRenderer Renderer)? FindForLanguage(string norm)
    {
        if (norm.Length == 0) return null;
        foreach (var entry in ActiveRenderers())
        {
            if (entry.Renderer.Fences.Any(l => string.Equals(l, norm, StringComparison.OrdinalIgnoreCase)))
                return entry;
        }
        return null;
    }

    private (string ExtensionId, DiagramRenderer Renderer)? FindForFile(string path, out string matchedSuffix)
    {
        matchedSuffix = "";
        (string ExtensionId, DiagramRenderer Renderer)? best = null;
        var trimmed = path.Trim();
        foreach (var entry in ActiveRenderers())
        {
            foreach (var rawSuffix in entry.Renderer.FileSuffixes)
            {
                if (string.IsNullOrWhiteSpace(rawSuffix)) continue;
                var suffix = rawSuffix.StartsWith('.') ? rawSuffix : "." + rawSuffix;
                if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && suffix.Length > matchedSuffix.Length)
                {
                    matchedSuffix = suffix.ToLowerInvariant();
                    best = entry;
                }
            }
        }
        return best;
    }

    private static DiagramHostResult Invoke(string extensionId, DiagramRenderer renderer, DiagramRenderRequest request)
    {
        try
        {
            var outcome = renderer.Render(request);
            if (!outcome.Ok || outcome.Data.Length == 0)
            {
                var err = string.IsNullOrWhiteSpace(outcome.Error)
                    ? $"扩展 {extensionId} 渲染失败。"
                    : outcome.Error.Trim();
                return new(DiagramHostStatus.RenderFailed, extensionId, err, null, null);
            }

            var mediaType = NormalizeMediaType(outcome.MediaType, outcome.Data);
            if (mediaType is null)
                return new(DiagramHostStatus.RenderFailed, extensionId,
                    $"扩展 {extensionId} 返回了不支持的图像格式：{outcome.MediaType}", null, null);

            string? svgText = string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase)
                ? Encoding.UTF8.GetString(outcome.Data)
                : null;
            var payload = new DiagramHostPayload(extensionId, mediaType, outcome.Data, svgText);
            return new(DiagramHostStatus.Rendered, extensionId, null, null, payload);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(DiagramHostStatus.RenderFailed, extensionId,
                $"扩展 {extensionId} 执行异常：{ex.Message}", null, null);
        }
    }

    private static DiagramHostResult RasterizeOutcome(
        DiagramHostResult payloadResult,
        int availableColumns,
        ImageCells? cell,
        bool isDark,
        int maxRows)
    {
        if (payloadResult.Status != DiagramHostStatus.Rendered || payloadResult.Payload is not { } payload)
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
                DiagramHostStatus.RenderFailed,
                payload.ExtensionId,
                $"扩展 {payload.ExtensionId} 输出的图像无法解码或未通过 SVG 安全校验。",
                null,
                payload);
        }

        return payloadResult with { Raster = raster };
    }

    private static (int MaxW, int MaxH) ComputeTargetPixels(int availableColumns, ImageCells? cell, int maxRows)
    {
        var cols = Math.Max(16, availableColumns);
        var rows = Math.Max(4, maxRows);
        var cw = cell is { } c && c.Width > 0 ? c.Width : 9;
        var ch = cell is { } c2 && c2.Height > 0 ? c2.Height : 18;
        return (ClampW(cols * cw), ClampH(rows * ch));
    }

    private static int ClampW(int value) => Math.Clamp(value, 120, 4096);
    private static int ClampH(int value) => Math.Clamp(value, 80, 4096);

    private static string NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? "" : language.Trim().TrimStart('`').ToLowerInvariant();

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

    public void Dispose()
    {
        ExtensionRuntime? toDispose = null;
        lock (_gate)
        {
            if (_attached is not null)
                _attached.Changed -= OnRuntimeChanged;
            if (_ownsRuntime)
                toDispose = _attached;
            _attached = null;
            Interlocked.Increment(ref _generation);
        }
        toDispose?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
