using System.Diagnostics;
using System.Globalization;
using System.Text;
using SkiaSharp;
using Svg.Skia;

namespace Fufucode.Fui;

// First-class Typst engine (T3 + Typst Math syntax):
// - Auto-detects `typst` in PATH (and ~/.cargo/bin fallback) without failing hard when absent.
// - Compiles full ```typst documents (tables, equations, CeTZ, layouts) with dark/light transparent page preamble.
// - Compiles Typst math (`$ sum_(i=1)^n i^2 $` / bare Typst math) via `typst compile --format svg` -> Svg.Skia 2x SSAA
//   with an in-memory LRU cache so repeated frames render instantaneously.
// - Falls back gracefully to UnicodeMath.FormatTypstFallback(...) whenever `typst` is not installed.
internal static class TypstRaster
{
    internal const int TimeoutMs = 15_000;
    private const int MaxSvgCacheEntries = 128;
    private const int MaxRasterCacheEntries = 96;
    private const int MaxStitchedPages = 4;

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, byte[][]?> SvgCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> SvgCacheOrder = [];
    private static readonly Dictionary<string, FormulaRaster> RasterCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> RasterCacheOrder = [];

    private static string? _detectedBinary;
    private static bool _hasProbed;

    // Optional test hook: set to "" to simulate missing typst binary, or explicit path to test a specific binary.
    internal static string? BinaryOverrideForTests { get; set; }

    internal static string? DetectBinary(bool forceRefresh = false)
    {
        if (BinaryOverrideForTests is not null)
            return BinaryOverrideForTests.Length == 0 ? null : BinaryOverrideForTests;

        if (!forceRefresh && _hasProbed) return _detectedBinary;

        var found = ExternalTexRaster.FindExecutable("typst");
        if (found is null)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                var cargoCandidate = Path.Combine(home, ".cargo", "bin", OperatingSystem.IsWindows() ? "typst.exe" : "typst");
                if (File.Exists(cargoCandidate)) found = cargoCandidate;
            }
        }
        _detectedBinary = found;
        _hasProbed = true;
        return found;
    }

    internal static bool IsAvailable => DetectBinary() is not null;

    internal static void ClearCache()
    {
        lock (CacheGate)
        {
            SvgCache.Clear();
            SvgCacheOrder.Clear();
            RasterCache.Clear();
            RasterCacheOrder.Clear();
        }
    }

    // Full ```typst block renderer (documents, tables, CeTZ diagrams, formatted layouts, equations).
    internal static FormulaRaster? RenderDocument(string typstSource, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null) =>
        RenderDocument(typstSource, availableColumns, cell, options, out _);

    internal static FormulaRaster? RenderDocument(string typstSource, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options, out string diagnostic)
    {
        diagnostic = "";
        if (string.IsNullOrWhiteSpace(typstSource) || availableColumns < 2)
        {
            diagnostic = "Typst 源码为空或终端宽度不足";
            return null;
        }

        var opt = FormulaRaster.ResolveOptions(cell, options);
        var binary = DetectBinary();
        if (binary is null)
        {
            diagnostic = "未检测到 typst 可执行文件（请安装 Typst 并加入 PATH）";
            return null;
        }

        var fullSource = BuildDocumentSource(typstSource, opt.IsDark);
        var rasterKey = MakeRasterCacheKey("doc", fullSource, availableColumns, cell, opt);
        if (TryGetCachedRaster(rasterKey, out var cachedRaster))
            return cachedRaster;

        var pages = CompileSvgPagesCached(binary, fullSource, out diagnostic);
        if (pages is null || pages.Length == 0) return null;

        var raster = pages.Length == 1
            ? FormulaRaster.RasterizeSvg(pages[0], availableColumns, cell, opt, contentScale: 1.05f, applyAlphaLift: true, maxHalfBlockRows: 28)
            : RasterizeMultiPageSvg(pages, availableColumns, cell, opt, contentScale: 1.05f, maxHalfBlockRows: 28);

        if (raster is null)
        {
            diagnostic = "Typst SVG 栅格化失败";
            return null;
        }
        PutCachedRaster(rasterKey, raster);
        return raster;
    }

    // First-class Typst Math syntax renderer: wraps `$ ... $` (display) or `$...$` (inline),
    // compiles via typst -> SVG -> Svg.Skia 2x SSAA with LRU cache, and gracefully falls back to
    // UnicodeMath.FormatTypstFallback(...) when `typst` is unavailable.
    internal static FormulaRaster? RenderMath(string typstMath, bool display, int columns, ImageCells? cell,
        FormulaRenderOptions? options = null)
    {
        TryRenderMath(typstMath, display, columns, cell, options, out var raster, out _, out _);
        return raster;
    }

    internal static bool TryRenderMath(string typstMath, bool display, int columns, ImageCells? cell,
        FormulaRenderOptions? options, out FormulaRaster? raster, out string unicodeFallback, out string diagnostic)
    {
        raster = null;
        diagnostic = "";
        unicodeFallback = UnicodeMath.FormatTypstFallback(typstMath);
        if (string.IsNullOrWhiteSpace(typstMath) || columns < 1)
        {
            diagnostic = "Typst 公式为空或列宽不足";
            return false;
        }

        var opt = FormulaRaster.ResolveOptions(cell, options);
        var binary = DetectBinary();
        if (binary is null)
        {
            diagnostic = "未检测到 typst，已回退为 Unicode 数学排版";
            if (unicodeFallback.Length > 0)
            {
                raster = new FormulaRaster([], Math.Max(1, TerminalText.Width(unicodeFallback)),
                    isHalfBlock: false, unicodeFallback: unicodeFallback);
            }
            return false;
        }

        var cellH = cell?.Height ?? 20;
        var ptSize = Math.Clamp(cellH * (display ? 0.62f : 0.50f), 8.5f, 32f);
        var fullSource = BuildMathSource(typstMath, display, opt.IsDark, ptSize);
        var rasterKey = MakeRasterCacheKey(display ? "math-d" : "math-i", fullSource, columns, cell, opt);
        if (TryGetCachedRaster(rasterKey, out var cachedRaster))
        {
            raster = cachedRaster;
            return true;
        }

        var pages = CompileSvgPagesCached(binary, fullSource, out diagnostic);
        if (pages is null || pages.Length == 0)
        {
            if (unicodeFallback.Length > 0)
            {
                raster = new FormulaRaster([], Math.Max(1, TerminalText.Width(unicodeFallback)),
                    isHalfBlock: false, unicodeFallback: unicodeFallback);
            }
            return false;
        }

        var compiled = FormulaRaster.RasterizeSvg(pages[0], columns, cell, opt, contentScale: 1.05f, applyAlphaLift: true, maxHalfBlockRows: 16);
        if (compiled is null)
        {
            diagnostic = "Typst 数学 SVG 栅格化失败";
            if (unicodeFallback.Length > 0)
            {
                raster = new FormulaRaster([], Math.Max(1, TerminalText.Width(unicodeFallback)),
                    isHalfBlock: false, unicodeFallback: unicodeFallback);
            }
            return false;
        }

        raster = new FormulaRaster([.. compiled.Strips], compiled.Columns, compiled.IsHalfBlock, unicodeFallback);
        PutCachedRaster(rasterKey, raster);
        return true;
    }

    // ─── Preamble Builders ───────────────────────────────────────────────────

    internal static string BuildDocumentSource(string userSource, bool isDark)
    {
        var trimmed = userSource.Trim();
        var fgHex = isDark ? "#F4F8FF" : "#0F172A";
        var ruleHex = isDark ? "#64748B" : "#475569";
        var hasPageSet = trimmed.Contains("#set page", StringComparison.Ordinal);

        var sb = new StringBuilder(trimmed.Length + 200);
        if (!hasPageSet)
            sb.AppendLine("#set page(width: auto, height: auto, margin: 10pt, fill: none)");
        sb.Append("#set text(fill: rgb(\"").Append(fgHex).AppendLine("\"))");
        sb.Append("#set line(stroke: 0.75pt + rgb(\"").Append(ruleHex).AppendLine("\"))");
        sb.Append("#set table(stroke: 0.6pt + rgb(\"").Append(ruleHex).AppendLine("\"))");
        sb.AppendLine(trimmed);
        return sb.ToString();
    }

    internal static string BuildMathSource(string typstMath, bool display, bool isDark, float fontSizePt)
    {
        var body = typstMath.Trim();
        if (body.Length >= 2 && body[0] == '$' && body[^1] == '$')
            body = body[1..^1].Trim();

        var fgHex = isDark ? "#F4F8FF" : "#0F172A";
        var sizeStr = fontSizePt.ToString("0.##", CultureInfo.InvariantCulture);
        var wrapped = display ? $"$ {body} $" : $"${body}$";
        return $"#set page(width: auto, height: auto, margin: 3pt, fill: none)\n" +
               $"#set text(size: {sizeStr}pt, fill: rgb(\"{fgHex}\"))\n" +
               wrapped + "\n";
    }

    // ─── Sandboxed Compilation + LRU Cache ───────────────────────────────────

    private static byte[][]? CompileSvgPagesCached(string binaryPath, string typstSource, out string diagnostic)
    {
        diagnostic = "";
        var key = binaryPath + "\0" + typstSource;
        lock (CacheGate)
        {
            if (SvgCache.TryGetValue(key, out var cached))
            {
                if (cached is null) diagnostic = "Typst 编译失败（已缓存）";
                return cached;
            }
        }

        var pages = CompileToSvgPages(binaryPath, typstSource, out diagnostic);
        lock (CacheGate)
        {
            if (SvgCache.Count >= MaxSvgCacheEntries && SvgCacheOrder.First is { } oldest)
            {
                SvgCache.Remove(oldest.Value);
                SvgCacheOrder.RemoveFirst();
            }
            SvgCache[key] = pages;
            SvgCacheOrder.AddLast(key);
        }
        return pages;
    }

    private static byte[][]? CompileToSvgPages(string binaryPath, string typstSource, out string diagnostic)
    {
        diagnostic = "";
        var sandbox = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fui-typst-" + Guid.NewGuid().ToString("N")));
        try
        {
            var inPath = Path.Combine(sandbox.FullName, "input.typ");
            var outTemplate = Path.Combine(sandbox.FullName, "page-{p}.svg");
            File.WriteAllText(inPath, typstSource, new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = binaryPath,
                WorkingDirectory = sandbox.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            psi.ArgumentList.Add("compile");
            psi.ArgumentList.Add("--format");
            psi.ArgumentList.Add("svg");
            psi.ArgumentList.Add("--root");
            psi.ArgumentList.Add(sandbox.FullName);
            psi.ArgumentList.Add(inPath);
            psi.ArgumentList.Add(outTemplate);

            using var proc = Process.Start(psi);
            if (proc is null) { diagnostic = "无法启动 typst 进程"; return null; }
            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(TimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                diagnostic = $"typst 编译超时（>{TimeoutMs / 1000}s）";
                return null;
            }

            var stderr = stderrTask.GetAwaiter().GetResult();
            _ = stdoutTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var firstLine = stderr.Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault()?.Trim() ?? "typst compile failed";
                diagnostic = firstLine.Length > 160 ? firstLine[..160] + "…" : firstLine;
                return null;
            }

            var svgFiles = Directory.GetFiles(sandbox.FullName, "page-*.svg")
                .OrderBy(ExtractPageNumber)
                .Take(MaxStitchedPages)
                .ToArray();
            if (svgFiles.Length == 0)
            {
                diagnostic = "typst 未生成 SVG 页面";
                return null;
            }

            var pages = new byte[svgFiles.Length][];
            for (var i = 0; i < svgFiles.Length; i++)
                pages[i] = File.ReadAllBytes(svgFiles[i]);
            return pages;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            diagnostic = "typst 调用异常: " + ex.Message;
            return null;
        }
        finally
        {
            try { sandbox.Delete(recursive: true); } catch { }
        }
    }

    private static FormulaRaster? RasterizeMultiPageSvg(byte[][] pages, int availableColumns, ImageCells? cell,
        FormulaRenderOptions opt, float contentScale, int maxHalfBlockRows)
    {
        var loaded = new List<(SKSvg Svg, SKPicture Pic, SKRect Rect)>();
        try
        {
            foreach (var raw in pages)
            {
                var audited = ImageDecoder.UnpackAndAuditSvg(raw);
                if (audited is null) continue;
                var svg = new SKSvg();
                using var ms = new MemoryStream(audited, writable: false);
                var pic = svg.Load(ms);
                if (pic is null || !(pic.CullRect.Width > 0 && pic.CullRect.Height > 0)) { svg.Dispose(); continue; }
                loaded.Add((svg, pic, pic.CullRect));
            }
            if (loaded.Count == 0) return null;

            const float pageGap = 8f;
            var maxPicW = loaded.Max(p => p.Rect.Width);
            var totalPicH = loaded.Sum(p => p.Rect.Height) + pageGap * (loaded.Count - 1);

            var cellW = cell?.Width ?? 10;
            var maxW = Math.Min(FormulaRaster.MaxWidthPx, availableColumns * cellW);
            if (opt.MaxWidthPxOverride > 0)
                maxW = Math.Clamp(opt.MaxWidthPxOverride, 16, maxW);
            var maxH = opt.MaxHeightPxOverride > 0
                ? Math.Clamp(opt.MaxHeightPxOverride, 12, FormulaRaster.MaxHeightPx)
                : FormulaRaster.MaxHeightPx;
            var desiredScale = Math.Clamp(contentScale * Math.Clamp(opt.Scale, 0.35f, 2.5f), 0.20f, 4.0f);
            var fitScale = Math.Min(Math.Max(8f, maxW - 8f) / maxPicW, Math.Max(6f, maxH - 8f) / totalPicH);
            var scale = MathF.Min(desiredScale, fitScale);
            if (!(scale > 0 && float.IsFinite(scale))) return null;

            const int margin = 3;
            var targetW = Math.Clamp((int)MathF.Ceiling(maxPicW * scale) + margin * 2, 2, FormulaRaster.MaxWidthPx);
            var targetH = Math.Clamp((int)MathF.Ceiling(totalPicH * scale) + margin * 2, 2, FormulaRaster.MaxHeightPx);
            var ssaaFactor = FormulaRaster.GetSsaaFactor(targetW, targetH);

            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Translate(margin, margin);
                canvas.Scale(scale);
                float y = 0f;
                foreach (var (_, pic, rect) in loaded)
                {
                    canvas.Save();
                    canvas.Translate(-rect.Left, y - rect.Top);
                    canvas.DrawPicture(pic);
                    canvas.Restore();
                    y += rect.Height + pageGap;
                }
                canvas.Flush();
            }

            return FormulaRaster.EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, opt,
                applyAlphaLift: true, maxHalfBlockRows: maxHalfBlockRows);
        }
        finally
        {
            foreach (var item in loaded) item.Svg.Dispose();
        }
    }

    private static string MakeRasterCacheKey(string kind, string fullSource, int cols, ImageCells? cell, FormulaRenderOptions opt) =>
        $"{kind}|{cols}|{cell?.Width ?? 0}x{cell?.Height ?? 0}:{cell?.Background ?? -1}|{opt.Scale:F2}|{opt.Brightness:F2}|{opt.IsDark}|{opt.MaxWidthPxOverride}x{opt.MaxHeightPxOverride}|{fullSource}";

    private static bool TryGetCachedRaster(string key, out FormulaRaster raster)
    {
        lock (CacheGate)
        {
            return RasterCache.TryGetValue(key, out raster!);
        }
    }

    private static void PutCachedRaster(string key, FormulaRaster raster)
    {
        lock (CacheGate)
        {
            if (RasterCache.ContainsKey(key)) return;
            if (RasterCache.Count >= MaxRasterCacheEntries && RasterCacheOrder.First is { } oldest)
            {
                RasterCache.Remove(oldest.Value);
                RasterCacheOrder.RemoveFirst();
            }
            RasterCache[key] = raster;
            RasterCacheOrder.AddLast(key);
        }
    }

    private static int ExtractPageNumber(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var dash = name.LastIndexOf('-');
        return dash >= 0 && int.TryParse(name[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0;
    }
}
