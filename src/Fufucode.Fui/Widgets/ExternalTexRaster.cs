using System.Diagnostics;
using System.Text;

namespace Fufucode.Fui;

// Optional T2 external TeX engine: auto-detects tectonic or xelatex/pdflatex + dvisvgm in PATH,
// compiles TikZ or standalone LaTeX in a sandboxed temp directory with strict 15s timeout and
// NO --shell-escape, and rasterizes the resulting SVG at 2x SSAA via Svg.Skia -> SIXEL / half-block.
// Never throws or fails hard when TeX tools are absent; always reports a clear diagnostic reason.
internal static class ExternalTexRaster
{
    internal const int TimeoutMs = 15_000;
    private const int MaxCacheEntries = 32;

    internal readonly record struct TexToolchain(string? CompilerKind, string? CompilerPath, string? SvgConverterKind, string? SvgConverterPath)
    {
        internal bool IsAvailable => CompilerPath is not null && SvgConverterPath is not null;
    }

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, byte[]?> SvgCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> CacheOrder = [];
    private static TexToolchain? _cachedToolchain;

    internal static TexToolchain DetectToolchain(bool forceRefresh = false)
    {
        if (!forceRefresh && _cachedToolchain is { } cached) return cached;

        var tectonic = FindExecutable("tectonic");
        var xelatex = FindExecutable("xelatex");
        var pdflatex = FindExecutable("pdflatex");
        var dvisvgm = FindExecutable("dvisvgm");
        var pdf2svg = FindExecutable("pdf2svg");

        TexToolchain detected;
        if (tectonic is not null && dvisvgm is not null)
            detected = new("tectonic", tectonic, "dvisvgm", dvisvgm);
        else if (xelatex is not null && dvisvgm is not null)
            detected = new("xelatex", xelatex, "dvisvgm", dvisvgm);
        else if (pdflatex is not null && dvisvgm is not null)
            detected = new("pdflatex", pdflatex, "dvisvgm", dvisvgm);
        else if (tectonic is not null && pdf2svg is not null)
            detected = new("tectonic-pdf", tectonic, "pdf2svg", pdf2svg);
        else
            detected = new(tectonic is not null ? "tectonic" : xelatex is not null ? "xelatex" : pdflatex is not null ? "pdflatex" : null,
                tectonic ?? xelatex ?? pdflatex, dvisvgm is not null ? "dvisvgm" : pdf2svg is not null ? "pdf2svg" : null,
                dvisvgm ?? pdf2svg);

        _cachedToolchain = detected;
        return detected;
    }

    internal static string GetDiagnosticSummary()
    {
        var tc = DetectToolchain();
        if (tc.IsAvailable)
            return $"available ({tc.CompilerKind} + {tc.SvgConverterKind})";
        if (tc.CompilerPath is null && tc.SvgConverterPath is null)
            return "未检测到本地 TeX 引擎（PATH 中缺少 tectonic/xelatex/pdflatex 与 dvisvgm）";
        if (tc.CompilerPath is null)
            return "PATH 中缺少 TeX 编译器（tectonic / xelatex / pdflatex）";
        return $"检测到 {tc.CompilerKind}，但 PATH 中缺少 SVG 转换器（dvisvgm）";
    }

    internal static FormulaRaster? RenderTikz(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options, out string diagnostic)
    {
        var opt = FormulaRaster.ResolveOptions(cell, options);
        var wrapped = WrapTikzDocument(tikz, opt.IsDark);
        return RenderStandaloneLatex(wrapped, availableColumns, cell, opt, out diagnostic);
    }

    internal static FormulaRaster? RenderStandaloneLatex(string latexSource, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options, out string diagnostic)
    {
        diagnostic = "";
        if (string.IsNullOrWhiteSpace(latexSource) || availableColumns < 2)
        {
            diagnostic = "输入内容为空或终端宽度不足";
            return null;
        }
        if (ContainsUnsafeTexPrimitive(latexSource))
        {
            diagnostic = "安全策略已拦截危险 TeX 原语（禁止 \\write18 / 文件读写 / \\catcode）";
            return null;
        }

        var opt = FormulaRaster.ResolveOptions(cell, options);
        var tc = DetectToolchain();
        if (!tc.IsAvailable)
        {
            diagnostic = GetDiagnosticSummary();
            return null;
        }

        var fullDoc = EnsureStandaloneWrapper(latexSource, opt.IsDark);
        var cacheKey = $"{tc.CompilerKind}|{tc.SvgConverterKind}|{fullDoc}";

        byte[]? svgBytes;
        lock (CacheGate)
        {
            if (SvgCache.TryGetValue(cacheKey, out var cachedSvg))
            {
                svgBytes = cachedSvg;
                if (svgBytes is null)
                {
                    diagnostic = "TeX 编译失败（已缓存）";
                    return null;
                }
                return FormulaRaster.RasterizeSvg(svgBytes, availableColumns, cell, opt, contentScale: 1.35f, applyAlphaLift: true, maxHalfBlockRows: 24);
            }
        }

        svgBytes = CompileToSvg(tc, fullDoc, out diagnostic);
        lock (CacheGate)
        {
            if (SvgCache.Count >= MaxCacheEntries && CacheOrder.First is { } oldest)
            {
                SvgCache.Remove(oldest.Value);
                CacheOrder.RemoveFirst();
            }
            SvgCache[cacheKey] = svgBytes;
            CacheOrder.AddLast(cacheKey);
        }

        if (svgBytes is null) return null;
        var raster = FormulaRaster.RasterizeSvg(svgBytes, availableColumns, cell, opt, contentScale: 1.35f, applyAlphaLift: true, maxHalfBlockRows: 24);
        if (raster is null) diagnostic = "SVG 栅格化失败";
        return raster;
    }

    internal static string WrapTikzDocument(string tikz, bool isDark)
    {
        var trimmed = tikz.Trim();
        if (trimmed.Contains(@"\documentclass", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        var body = trimmed.Contains(@"\begin{tikzpicture}", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "\\begin{tikzpicture}\n" + trimmed + "\n\\end{tikzpicture}";
        return BuildStandaloneTemplate(body, isDark, includeTikz: true);
    }

    internal static string EnsureStandaloneWrapper(string source, bool isDark)
    {
        var trimmed = source.Trim();
        if (trimmed.Contains(@"\documentclass", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        var needsTikz = trimmed.Contains(@"\begin{tikzpicture}", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Contains(@"\draw", StringComparison.Ordinal);
        return BuildStandaloneTemplate(trimmed, isDark, includeTikz: needsTikz);
    }

    internal static bool ContainsUnsafeTexPrimitive(string src) =>
        src.Contains(@"\write18", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\immediate\write", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\openout", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\openin", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\catcode", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\input{/", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\input{\", StringComparison.OrdinalIgnoreCase) ||
        src.Contains(@"\include{/", StringComparison.OrdinalIgnoreCase);

    private static string BuildStandaloneTemplate(string body, bool isDark, bool includeTikz)
    {
        var fgHex = isDark ? "F4F8FF" : "0F172A";
        var sb = new StringBuilder(body.Length + 384);
        sb.AppendLine(@"\documentclass[border=4pt]{standalone}");
        sb.AppendLine(@"\usepackage{amsmath,amssymb,xcolor}");
        if (includeTikz)
        {
            sb.AppendLine(@"\usepackage{tikz}");
            sb.AppendLine(@"\usetikzlibrary{arrows.meta,calc,positioning,shapes.geometric}");
        }
        sb.AppendLine($@"\definecolor{{fuifg}}{{HTML}}{{{fgHex}}}");
        sb.AppendLine(@"\begin{document}");
        sb.AppendLine(@"\color{fuifg}");
        sb.AppendLine(body);
        sb.AppendLine(@"\end{document}");
        return sb.ToString();
    }

    private static byte[]? CompileToSvg(TexToolchain tc, string texDoc, out string diagnostic)
    {
        diagnostic = "";
        var sandbox = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fui-tex-" + Guid.NewGuid().ToString("N")));
        try
        {
            var texPath = Path.Combine(sandbox.FullName, "doc.tex");
            var svgPath = Path.Combine(sandbox.FullName, "doc.svg");
            File.WriteAllText(texPath, texDoc, new UTF8Encoding(false));

            // Step 1: Compile TeX -> XDV / DVI / PDF (STRICTLY NO --shell-escape)
            string[] compilerArgs = tc.CompilerKind switch
            {
                "tectonic" => ["--outfmt=xdv", "--outdir", sandbox.FullName, texPath],
                "tectonic-pdf" => ["--outdir", sandbox.FullName, texPath],
                "xelatex" => ["-no-shell-escape", "-no-pdf", "-interaction=nonstopmode", "-halt-on-error", "-output-directory=" + sandbox.FullName, texPath],
                _ => ["-no-shell-escape", "-output-format=dvi", "-interaction=nonstopmode", "-halt-on-error", "-output-directory=" + sandbox.FullName, texPath]
            };

            if (!RunSandboxedProcess(tc.CompilerPath!, compilerArgs, sandbox.FullName, out var compileErr))
            {
                diagnostic = $"{tc.CompilerKind} 编译失败: {compileErr}";
                return null;
            }

            // Step 2: Convert XDV / DVI / PDF -> SVG
            var intermediate = tc.CompilerKind switch
            {
                "tectonic" or "xelatex" => Path.Combine(sandbox.FullName, "doc.xdv"),
                "tectonic-pdf" => Path.Combine(sandbox.FullName, "doc.pdf"),
                _ => Path.Combine(sandbox.FullName, "doc.dvi")
            };
            if (!File.Exists(intermediate))
            {
                diagnostic = $"{tc.CompilerKind} 未生成中间输出文件";
                return null;
            }

            string[] svgArgs = tc.SvgConverterKind == "pdf2svg"
                ? [intermediate, svgPath]
                : ["--no-fonts", "--exact-bbox", "-o", svgPath, intermediate];

            if (!RunSandboxedProcess(tc.SvgConverterPath!, svgArgs, sandbox.FullName, out var svgErr))
            {
                diagnostic = $"{tc.SvgConverterKind} 转换失败: {svgErr}";
                return null;
            }

            if (!File.Exists(svgPath))
            {
                diagnostic = "未生成目标 SVG 文件";
                return null;
            }

            return File.ReadAllBytes(svgPath);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            diagnostic = "外部 TeX 执行异常: " + ex.Message;
            return null;
        }
        finally
        {
            try { sandbox.Delete(recursive: true); } catch { }
        }
    }

    private static bool RunSandboxedProcess(string exePath, string[] args, string workingDir, out string errorSummary)
    {
        errorSummary = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null) { errorSummary = "无法启动进程"; return false; }
            proc.StandardInput.Close();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(TimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                errorSummary = $"执行超时（>{TimeoutMs / 1000}s）";
                return false;
            }

            var stderr = stderrTask.GetAwaiter().GetResult();
            var stdout = stdoutTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                errorSummary = TrimDiagnostic(detail);
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            errorSummary = ex.Message;
            return false;
        }
    }

    internal static string? FindExecutable(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    private static string TrimDiagnostic(string text)
    {
        var firstLine = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim() ?? "exit code non-zero";
        return firstLine.Length > 140 ? firstLine[..140] + "…" : firstLine;
    }
}
