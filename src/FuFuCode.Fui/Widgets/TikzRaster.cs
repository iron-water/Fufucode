using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace FuFuCode.Fui;

// Pure-C# TikZ T1 vector engine using SkiaSharp + CSharpMath (zero external binaries required).
// Also orchestrates the T1 (builtin) / T2 (ExternalTexRaster) / T3 (TypstRaster) fallback pipeline.
internal static partial class TikzRaster
{
    private const float BasePixelsPerCm = 36f;

    internal static bool IsTikzSource(string source) =>
        !string.IsNullOrWhiteSpace(source) &&
        (source.Contains(@"\begin{tikzpicture}", StringComparison.OrdinalIgnoreCase) ||
         source.Contains(@"\draw", StringComparison.Ordinal) ||
         source.Contains(@"\filldraw", StringComparison.Ordinal) ||
         source.Contains(@"\foreach", StringComparison.Ordinal) && source.Contains(@"\node", StringComparison.Ordinal));

    // Unified TikZ entry point honoring options.TikzMode:
    //   "builtin" (default) = T1 pure C#
    //   "tex"               = T2 local TeX engine, fallback to T1 if unavailable
    //   "auto"              = T1 builtin, fallback to T2 if T1 fails
    //   "typst"             = T3 Typst engine, fallback to T1 if unavailable
    internal static FormulaRaster? RenderWithFallback(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null) =>
        RenderWithFallback(tikz, availableColumns, cell, options, out _);

    internal static FormulaRaster? RenderWithFallback(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options, out string engineUsed)
    {
        engineUsed = "none";
        if (string.IsNullOrWhiteSpace(tikz) || availableColumns < 2) return null;
        var opt = FormulaRaster.ResolveOptions(cell, options);
        var mode = (opt.TikzMode ?? "builtin").Trim().ToLowerInvariant();

        switch (mode)
        {
            case "tex" or "t2" or "external":
            {
                var t2 = ExternalTexRaster.RenderTikz(tikz, availableColumns, cell, opt, out var diag);
                if (t2 is not null) { engineUsed = "t2-tex"; return t2; }
                var fallback = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (fallback is not null) { engineUsed = "t1-builtin (fallback: " + diag + ")"; return fallback; }
                engineUsed = "failed: " + diag;
                return null;
            }
            case "typst" or "t3":
            {
                var t3 = TypstRaster.RenderDocument(tikz, availableColumns, cell, opt, out var diag);
                if (t3 is not null) { engineUsed = "t3-typst"; return t3; }
                var fallback = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (fallback is not null) { engineUsed = "t1-builtin (fallback: " + diag + ")"; return fallback; }
                engineUsed = "failed: " + diag;
                return null;
            }
            case "auto":
            {
                var t1 = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (t1 is not null) { engineUsed = "t1-builtin"; return t1; }
                var t2 = ExternalTexRaster.RenderTikz(tikz, availableColumns, cell, opt, out var diag);
                if (t2 is not null) { engineUsed = "t2-tex"; return t2; }
                engineUsed = "failed: " + diag;
                return null;
            }
            default: // "builtin" / "t1"
            {
                var t1 = RenderBuiltin(tikz, availableColumns, cell, opt);
                if (t1 is not null) { engineUsed = "t1-builtin"; return t1; }
                return null;
            }
        }
    }

    internal static FormulaRaster? RenderBuiltin(string tikz, int availableColumns, ImageCells? cell,
        FormulaRenderOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(tikz) || tikz.Length > 32768 || availableColumns < 2) return null;
        var opt = FormulaRaster.ResolveOptions(cell, options);

        try
        {
            var body = ExtractTikzBody(tikz, out var globalOptText);
            if (string.IsNullOrWhiteSpace(body)) return null;

            var fg = FormulaRaster.ResolveForeground(cell, opt.IsDark);
            var ctx = new TikzScene(opt.IsDark, fg, Math.Clamp(opt.Scale, 0.35f, 2.5f));
            if (!string.IsNullOrWhiteSpace(globalOptText))
                ctx.ApplyGlobalOptions(globalOptText);

            var expanded = ExpandForeachLoops(StripComments(body), depth: 0);
            var statements = SplitStatements(expanded);
            foreach (var stmt in statements)
                ctx.ExecuteStatement(stmt);

            if (ctx.Commands.Count == 0 && ctx.Nodes.Count == 0) return null;

            return ctx.Rasterize(availableColumns, cell, opt);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            return null;
        }
    }

    // ─── TikZ Scene State & Drawing Primitives ───────────────────────────────

    private sealed class TikzStyle
    {
        public bool Draw;
        public bool Fill;
        public SKColor? DrawColor;
        public SKColor? FillColor;
        public SKColor? TextColor;
        public float LineWidth = 1.4f;
        public float Opacity = 1.0f;
        public float DrawOpacity = 1.0f;
        public float FillOpacity = 1.0f;
        public float[]? DashPattern;
        public bool ArrowStart;
        public bool ArrowEnd;
        public string ArrowTip = "stealth";
        public float RoundedCorners;
        public float GridStep = 1.0f;
        public string Shape = "none"; // none, circle, rectangle, ellipse, diamond
        public string? AnchorPosition; // above, below, left, right, above left, etc.
        public float? PathPos; // midway = 0.5 or pos=t
        public float MinimumSize;
        public float InnerSep = 5f;
        public float FontScale = 1.0f;
        public bool Bold;
        public float? BendAngle; // positive = bend left, negative = bend right

        public TikzStyle Clone() => (TikzStyle)MemberwiseClone();
    }

    private sealed record NamedNode(string Name, float X, float Y, float HalfW, float HalfH);

    private abstract record DrawOp;
    private sealed record PathOp(List<PathSegment> Segments, TikzStyle Style) : DrawOp;
    private sealed record NodeOp(float X, float Y, string Label, TikzStyle Style, string? Name) : DrawOp;

    private abstract record PathSegment;
    private sealed record MoveToSeg(float X, float Y) : PathSegment;
    private sealed record LineToSeg(float X, float Y) : PathSegment;
    private sealed record QuadToSeg(float Cx, float Cy, float X, float Y) : PathSegment;
    private sealed record CubicToSeg(float C1x, float C1y, float C2x, float C2y, float X, float Y) : PathSegment;
    private sealed record CircleSeg(float Cx, float Cy, float Rx, float Ry) : PathSegment;
    private sealed record RectSeg(float X1, float Y1, float X2, float Y2) : PathSegment;
    private sealed record ArcSeg(float StartX, float StartY, float StartDeg, float EndDeg, float Rx, float Ry) : PathSegment;
    private sealed record GridSeg(float X1, float Y1, float X2, float Y2, float Step) : PathSegment;
    private sealed record CycleSeg : PathSegment;

    private sealed class TikzScene(bool isDark, SKColor defaultFg, float userScale)
    {
        public List<DrawOp> Commands { get; } = [];
        public Dictionary<string, NamedNode> Nodes { get; } = new(StringComparer.Ordinal);
        private float _scaleX = 1.0f;
        private float _scaleY = 1.0f;
        private readonly TikzStyle _globalStyle = new() { DrawColor = defaultFg, TextColor = defaultFg };

        public void ApplyGlobalOptions(string opts)
        {
            foreach (var part in SplitOptions(opts))
            {
                var kv = SplitKeyVal(part);
                if (kv.Key.Equals("scale", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(kv.Val, out var sc))
                {
                    _scaleX *= sc; _scaleY *= sc;
                }
                else if (kv.Key.Equals("xscale", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(kv.Val, out var xs))
                    _scaleX *= xs;
                else if (kv.Key.Equals("yscale", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(kv.Val, out var ys))
                    _scaleY *= ys;
                else if (kv.Key.Equals("x", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(kv.Val, out var xcm))
                    _scaleX = xcm;
                else if (kv.Key.Equals("y", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(kv.Val, out var ycm))
                    _scaleY = ycm;
                else
                    ApplySingleOption(_globalStyle, part, isDark, defaultFg);
            }
        }

        public void ExecuteStatement(string stmt)
        {
            var s = stmt.Trim();
            if (s.Length == 0 || s[0] != '\\') return;

            var pos = 1;
            var cmdStart = pos;
            while (pos < s.Length && char.IsAsciiLetter(s[pos])) pos++;
            var cmd = s[cmdStart..pos];

            if (cmd is "tikzset" or "usetikzlibrary" or "pgfplotsset") return;

            var style = _globalStyle.Clone();
            style.Draw = cmd is "draw" or "filldraw";
            style.Fill = cmd is "fill" or "filldraw" or "shade";
            if (cmd == "node") { style.Draw = false; style.Fill = false; }

            SkipWs(s, ref pos);
            var optStr = TryReadBracket(s, ref pos);
            if (optStr is not null)
                ApplyOptions(style, optStr, isDark, defaultFg);

            if (cmd == "coordinate")
            {
                ParseCoordinateDecl(s, ref pos);
                return;
            }
            if (cmd == "node")
            {
                ParseStandaloneNode(s, ref pos, style);
                return;
            }
            if (cmd is "draw" or "fill" or "filldraw" or "path" or "shade")
            {
                ParsePathCommand(s, ref pos, style);
            }
        }

        private void ParseCoordinateDecl(string s, ref int pos)
        {
            SkipWs(s, ref pos);
            string? name = null;
            if (pos < s.Length && s[pos] == '(')
                name = TryReadParenContent(s, ref pos)?.Trim();
            SkipWs(s, ref pos);
            if (MatchWord(s, ref pos, "at"))
            {
                SkipWs(s, ref pos);
                if (TryParsePoint(s, ref pos, 0f, 0f, out var x, out var y, out _))
                {
                    if (!string.IsNullOrEmpty(name))
                        Nodes[name] = new NamedNode(name, x, y, 0f, 0f);
                }
            }
        }

        private void ParseStandaloneNode(string s, ref int pos, TikzStyle style)
        {
            string? name = null;
            float x = 0f, y = 0f;
            var hasPos = false;

            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (pos >= s.Length) break;
                if (s[pos] == '[')
                {
                    var opt = TryReadBracket(s, ref pos);
                    if (opt is not null) ApplyOptions(style, opt, isDark, defaultFg);
                    continue;
                }
                if (s[pos] == '(' && name is null)
                {
                    name = TryReadParenContent(s, ref pos)?.Trim();
                    continue;
                }
                if (MatchWord(s, ref pos, "at"))
                {
                    SkipWs(s, ref pos);
                    if (TryParsePoint(s, ref pos, 0f, 0f, out x, out y, out _)) hasPos = true;
                    continue;
                }
                if (s[pos] == '{')
                {
                    var label = TryReadBrace(s, ref pos) ?? "";
                    if (!hasPos && name is not null && Nodes.TryGetValue(name, out var existing))
                    {
                        x = existing.X; y = existing.Y;
                    }
                    RegisterNode(x, y, label, style, name);
                    return;
                }
                pos++;
            }
        }

        private void RegisterNode(float x, float y, string label, TikzStyle style, string? name)
        {
            // Estimate bounding half-size in world cm units for anchor references (A.north, A.east, etc.)
            var minCm = style.MinimumSize > 0 ? style.MinimumSize / BasePixelsPerCm : 0.45f;
            var plain = label.Replace("$", "");
            var halfW = MathF.Max(minCm * 0.5f, MathF.Min(2.5f, plain.Length * 0.11f + 0.22f));
            var halfH = style.Shape == "circle" ? halfW : MathF.Max(minCm * 0.5f, 0.30f);
            if (!string.IsNullOrEmpty(name))
                Nodes[name] = new NamedNode(name, x, y, halfW, halfH);
            Commands.Add(new NodeOp(x, y, label, style, name));
        }

        private void ParsePathCommand(string s, ref int pos, TikzStyle style)
        {
            var segments = new List<PathSegment>();
            float curX = 0f, curY = 0f;
            float subStartX = 0f, subStartY = 0f;
            var hasCur = false;

            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (pos >= s.Length) break;

                // Inline node: node[opts] (name) {label}
                if (MatchWord(s, ref pos, "node"))
                {
                    var nodeStyle = style.Clone();
                    nodeStyle.Draw = false;
                    nodeStyle.Fill = false;
                    nodeStyle.ArrowStart = false;
                    nodeStyle.ArrowEnd = false;
                    ParseInlineNode(s, ref pos, curX, curY, curX, curY, nodeStyle);
                    continue;
                }

                // Inline coordinate: coordinate (name)
                if (MatchWord(s, ref pos, "coordinate"))
                {
                    SkipWs(s, ref pos);
                    _ = TryReadBracket(s, ref pos);
                    SkipWs(s, ref pos);
                    var cname = TryReadParenContent(s, ref pos)?.Trim();
                    if (!string.IsNullOrEmpty(cname))
                        Nodes[cname] = new NamedNode(cname, curX, curY, 0f, 0f);
                    continue;
                }

                // -- polyline (with optional inline nodes before target coordinate!)
                if (MatchLiteral(s, ref pos, "--"))
                {
                    var segNodes = ReadInlineEdgeNodes(s, ref pos, style);
                    SkipWs(s, ref pos);
                    if (MatchWord(s, ref pos, "cycle"))
                    {
                        segments.Add(new CycleSeg());
                        EmitEdgeNodes(segNodes, curX, curY, subStartX, subStartY);
                        curX = subStartX; curY = subStartY;
                        continue;
                    }
                    if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                    {
                        segments.Add(new LineToSeg(nx, ny));
                        EmitEdgeNodes(segNodes, curX, curY, nx, ny);
                        if (!keepCur) { curX = nx; curY = ny; }
                    }
                    continue;
                }

                // -| (horizontal then vertical) or |- (vertical then horizontal)
                if (MatchLiteral(s, ref pos, "-|") || MatchLiteral(s, ref pos, "|-"))
                {
                    var horizFirst = s[pos - 2] == '-';
                    var segNodes = ReadInlineEdgeNodes(s, ref pos, style);
                    SkipWs(s, ref pos);
                    if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                    {
                        var mx = horizFirst ? nx : curX;
                        var my = horizFirst ? curY : ny;
                        segments.Add(new LineToSeg(mx, my));
                        segments.Add(new LineToSeg(nx, ny));
                        EmitEdgeNodes(segNodes, curX, curY, nx, ny);
                        if (!keepCur) { curX = nx; curY = ny; }
                    }
                    continue;
                }

                // .. controls (c1) [and (c2)] .. (p2)
                if (MatchLiteral(s, ref pos, ".."))
                {
                    SkipWs(s, ref pos);
                    if (MatchWord(s, ref pos, "controls"))
                    {
                        SkipWs(s, ref pos);
                        if (TryParsePoint(s, ref pos, curX, curY, out var c1x, out var c1y, out _))
                        {
                            SkipWs(s, ref pos);
                            var hasC2 = false;
                            float c2x = c1x, c2y = c1y;
                            if (MatchWord(s, ref pos, "and"))
                            {
                                SkipWs(s, ref pos);
                                hasC2 = TryParsePoint(s, ref pos, curX, curY, out c2x, out c2y, out _);
                            }
                            SkipWs(s, ref pos);
                            MatchLiteral(s, ref pos, "..");
                            var segNodes = ReadInlineEdgeNodes(s, ref pos, style);
                            SkipWs(s, ref pos);
                            if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                            {
                                if (hasC2) segments.Add(new CubicToSeg(c1x, c1y, c2x, c2y, nx, ny));
                                else segments.Add(new QuadToSeg(c1x, c1y, nx, ny));
                                EmitEdgeNodes(segNodes, curX, curY, nx, ny);
                                if (!keepCur) { curX = nx; curY = ny; }
                            }
                        }
                    }
                    continue;
                }

                // to[bend left=...] (p2)
                if (MatchWord(s, ref pos, "to"))
                {
                    var toStyle = style.Clone();
                    SkipWs(s, ref pos);
                    var toOpt = TryReadBracket(s, ref pos);
                    if (toOpt is not null) ApplyOptions(toStyle, toOpt, isDark, defaultFg);
                    var segNodes = ReadInlineEdgeNodes(s, ref pos, style);
                    SkipWs(s, ref pos);
                    if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                    {
                        if (toStyle.BendAngle is { } bend && MathF.Abs(bend) > 0.01f)
                        {
                            var midX = (curX + nx) * 0.5f;
                            var midY = (curY + ny) * 0.5f;
                            var dx = nx - curX;
                            var dy = ny - curY;
                            var len = MathF.Sqrt(dx * dx + dy * dy);
                            var offset = len * MathF.Tan(bend * MathF.PI / 180f) * 0.5f;
                            var px = len > 1e-4f ? -dy / len : 0f;
                            var py = len > 1e-4f ? dx / len : 1f;
                            var cx = midX + px * offset;
                            var cy = midY + py * offset;
                            segments.Add(new QuadToSeg(cx, cy, nx, ny));
                            EmitEdgeNodes(segNodes, (curX + 2 * cx + nx) * 0.25f, (curY + 2 * cy + ny) * 0.25f,
                                (curX + 2 * cx + nx) * 0.25f, (curY + 2 * cy + ny) * 0.25f);
                        }
                        else
                        {
                            segments.Add(new LineToSeg(nx, ny));
                            EmitEdgeNodes(segNodes, curX, curY, nx, ny);
                        }
                        if (!keepCur) { curX = nx; curY = ny; }
                    }
                    continue;
                }

                // circle (r) or circle [radius=r]
                if (MatchWord(s, ref pos, "circle"))
                {
                    SkipWs(s, ref pos);
                    if (TryParseRadius(s, ref pos, out var rx, out var ry))
                        segments.Add(new CircleSeg(curX, curY, rx, ry));
                    continue;
                }

                // ellipse (rx and ry) or ellipse [x radius=..., y radius=...]
                if (MatchWord(s, ref pos, "ellipse"))
                {
                    SkipWs(s, ref pos);
                    if (TryParseRadius(s, ref pos, out var rx, out var ry))
                        segments.Add(new CircleSeg(curX, curY, rx, ry));
                    continue;
                }

                // rectangle (x2, y2)
                if (MatchWord(s, ref pos, "rectangle"))
                {
                    SkipWs(s, ref pos);
                    if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                    {
                        segments.Add(new RectSeg(curX, curY, nx, ny));
                        if (!keepCur) { curX = nx; curY = ny; }
                    }
                    continue;
                }

                // arc (start:end:r) or arc [start angle=..., end angle=..., radius=...]
                if (MatchWord(s, ref pos, "arc"))
                {
                    SkipWs(s, ref pos);
                    if (TryParseArc(s, ref pos, out var startDeg, out var endDeg, out var rx, out var ry))
                    {
                        segments.Add(new ArcSeg(curX, curY, startDeg, endDeg, rx, ry));
                        var cx = curX - rx * MathF.Cos(startDeg * MathF.PI / 180f);
                        var cy = curY - ry * MathF.Sin(startDeg * MathF.PI / 180f);
                        curX = cx + rx * MathF.Cos(endDeg * MathF.PI / 180f);
                        curY = cy + ry * MathF.Sin(endDeg * MathF.PI / 180f);
                    }
                    continue;
                }

                // grid [step=...] (x2, y2)
                if (MatchWord(s, ref pos, "grid"))
                {
                    var gridStyle = style.Clone();
                    SkipWs(s, ref pos);
                    var gOpt = TryReadBracket(s, ref pos);
                    if (gOpt is not null) ApplyOptions(gridStyle, gOpt, isDark, defaultFg);
                    SkipWs(s, ref pos);
                    if (TryParsePoint(s, ref pos, curX, curY, out var nx, out var ny, out var keepCur))
                    {
                        segments.Add(new GridSeg(curX, curY, nx, ny, MathF.Max(0.1f, gridStyle.GridStep)));
                        if (!keepCur) { curX = nx; curY = ny; }
                    }
                    continue;
                }

                // cycle
                if (MatchWord(s, ref pos, "cycle"))
                {
                    segments.Add(new CycleSeg());
                    curX = subStartX; curY = subStartY;
                    continue;
                }

                // Starting / move-to coordinate
                if (s[pos] is '(' or '+')
                {
                    if (TryParsePoint(s, ref pos, hasCur ? curX : 0f, hasCur ? curY : 0f, out var mx, out var my, out var keepCur))
                    {
                        segments.Add(new MoveToSeg(mx, my));
                        if (!keepCur || !hasCur)
                        {
                            curX = mx; curY = my;
                            subStartX = mx; subStartY = my;
                            hasCur = true;
                        }
                        continue;
                    }
                }

                pos++;
            }

            if (segments.Count > 0)
                Commands.Add(new PathOp(segments, style));
        }

        private List<(string? Name, string Label, TikzStyle Style)> ReadInlineEdgeNodes(string s, ref int pos, TikzStyle pathStyle)
        {
            var list = new List<(string?, string, TikzStyle)>();
            while (true)
            {
                var save = pos;
                SkipWs(s, ref pos);
                if (!MatchWord(s, ref pos, "node")) { pos = save; break; }
                var ns = pathStyle.Clone();
                ns.Draw = false; ns.Fill = false; ns.ArrowStart = false; ns.ArrowEnd = false;
                ns.PathPos = 0.5f; // default midway for inline edge nodes
                string? name = null;
                SkipWs(s, ref pos);
                var opt = TryReadBracket(s, ref pos);
                if (opt is not null) ApplyOptions(ns, opt, isDark, defaultFg);
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == '(')
                    name = TryReadParenContent(s, ref pos)?.Trim();
                SkipWs(s, ref pos);
                var label = TryReadBrace(s, ref pos) ?? "";
                list.Add((name, label, ns));
            }
            return list;
        }

        private void EmitEdgeNodes(List<(string? Name, string Label, TikzStyle Style)> nodes, float x1, float y1, float x2, float y2)
        {
            foreach (var (name, label, ns) in nodes)
            {
                var t = Math.Clamp(ns.PathPos ?? 0.5f, 0f, 1f);
                var nx = x1 + (x2 - x1) * t;
                var ny = y1 + (y2 - y1) * t;
                RegisterNode(nx, ny, label, ns, name);
            }
        }

        private void ParseInlineNode(string s, ref int pos, float x1, float y1, float x2, float y2, TikzStyle ns)
        {
            string? name = null;
            SkipWs(s, ref pos);
            var opt = TryReadBracket(s, ref pos);
            if (opt is not null) ApplyOptions(ns, opt, isDark, defaultFg);
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '(')
                name = TryReadParenContent(s, ref pos)?.Trim();
            SkipWs(s, ref pos);
            if (MatchWord(s, ref pos, "at"))
            {
                SkipWs(s, ref pos);
                if (TryParsePoint(s, ref pos, x1, y1, out var ax, out var ay, out _)) { x1 = x2 = ax; y1 = y2 = ay; }
            }
            SkipWs(s, ref pos);
            var label = TryReadBrace(s, ref pos) ?? "";
            var t = Math.Clamp(ns.PathPos ?? 1.0f, 0f, 1f);
            RegisterNode(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t, label, ns, name);
        }

        private bool TryParsePoint(string s, ref int pos, float refX, float refY, out float x, out float y, out bool relativeHold)
        {
            x = refX; y = refY; relativeHold = false;
            var save = pos;
            var isRelMove = false;
            if (MatchLiteral(s, ref pos, "++")) isRelMove = true;
            else if (MatchLiteral(s, ref pos, "+")) relativeHold = true;

            SkipWs(s, ref pos);
            if (pos >= s.Length || s[pos] != '(') { pos = save; return false; }
            var inner = TryReadParenContent(s, ref pos);
            if (inner is null) { pos = save; return false; }
            inner = inner.Trim();

            // Polar coordinate: (angle:radius)
            var colon = FindTopLevelChar(inner, ':');
            if (colon > 0 && FindTopLevelChar(inner, ',') < 0)
            {
                if (TryEvalFloat(inner[..colon], out var deg) && TryEvalFloat(inner[(colon + 1)..], out var r))
                {
                    var rad = deg * MathF.PI / 180f;
                    var dx = r * MathF.Cos(rad);
                    var dy = r * MathF.Sin(rad);
                    x = (isRelMove || relativeHold) ? refX + dx : dx;
                    y = (isRelMove || relativeHold) ? refY + dy : dy;
                    return true;
                }
            }

            // Cartesian coordinate: (x, y)
            var comma = FindTopLevelChar(inner, ',');
            if (comma > 0)
            {
                if (TryParseLengthCm(inner[..comma], out var dx) && TryParseLengthCm(inner[(comma + 1)..], out var dy))
                {
                    x = (isRelMove || relativeHold) ? refX + dx : dx;
                    y = (isRelMove || relativeHold) ? refY + dy : dy;
                    return true;
                }
            }

            // Named node or node.anchor reference: (A) or (A.north east)
            var dot = inner.IndexOf('.');
            var nodeName = dot > 0 ? inner[..dot].Trim() : inner;
            var anchor = dot > 0 ? inner[(dot + 1)..].Trim().ToLowerInvariant() : "center";
            if (Nodes.TryGetValue(nodeName, out var node))
            {
                x = node.X + anchor switch
                {
                    "east" or "north east" or "south east" => node.HalfW,
                    "west" or "north west" or "south west" => -node.HalfW,
                    _ => 0f
                };
                y = node.Y + anchor switch
                {
                    "north" or "north east" or "north west" => node.HalfH,
                    "south" or "south east" or "south west" => -node.HalfH,
                    _ => 0f
                };
                return true;
            }

            pos = save;
            return false;
        }

        private bool TryParseRadius(string s, ref int pos, out float rx, out float ry)
        {
            rx = ry = 0f;
            if (pos < s.Length && s[pos] == '[')
            {
                var opt = TryReadBracket(s, ref pos);
                if (opt is null) return false;
                foreach (var item in SplitOptions(opt))
                {
                    var (k, v) = SplitKeyVal(item);
                    if (k.Equals("radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var r)) rx = ry = r;
                    else if (k.Equals("x radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var xr)) rx = xr;
                    else if (k.Equals("y radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var yr)) ry = yr;
                }
                return rx > 0 && ry > 0;
            }
            if (pos < s.Length && s[pos] == '(')
            {
                var inner = TryReadParenContent(s, ref pos);
                if (inner is null) return false;
                var andIdx = inner.IndexOf(" and ", StringComparison.OrdinalIgnoreCase);
                if (andIdx > 0)
                {
                    return TryParseLengthCm(inner[..andIdx], out rx) && TryParseLengthCm(inner[(andIdx + 5)..], out ry);
                }
                if (TryParseLengthCm(inner, out var r)) { rx = ry = r; return true; }
            }
            return false;
        }

        private bool TryParseArc(string s, ref int pos, out float startDeg, out float endDeg, out float rx, out float ry)
        {
            startDeg = 0; endDeg = 90; rx = ry = 1;
            if (pos < s.Length && s[pos] == '[')
            {
                var opt = TryReadBracket(s, ref pos);
                if (opt is null) return false;
                foreach (var item in SplitOptions(opt))
                {
                    var (k, v) = SplitKeyVal(item);
                    if (k.Equals("start angle", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(v, out var sa)) startDeg = sa;
                    else if (k.Equals("end angle", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(v, out var ea)) endDeg = ea;
                    else if (k.Equals("delta angle", StringComparison.OrdinalIgnoreCase) && TryEvalFloat(v, out var da)) endDeg = startDeg + da;
                    else if (k.Equals("radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var r)) rx = ry = r;
                    else if (k.Equals("x radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var xr)) rx = xr;
                    else if (k.Equals("y radius", StringComparison.OrdinalIgnoreCase) && TryParseLengthCm(v, out var yr)) ry = yr;
                }
                return rx > 0 && ry > 0;
            }
            if (pos < s.Length && s[pos] == '(')
            {
                var inner = TryReadParenContent(s, ref pos);
                if (inner is null) return false;
                var parts = inner.Split(':');
                if (parts.Length == 3 &&
                    TryEvalFloat(parts[0], out startDeg) &&
                    TryEvalFloat(parts[1], out endDeg))
                {
                    var andIdx = parts[2].IndexOf(" and ", StringComparison.OrdinalIgnoreCase);
                    if (andIdx > 0)
                        return TryParseLengthCm(parts[2][..andIdx], out rx) && TryParseLengthCm(parts[2][(andIdx + 5)..], out ry);
                    if (TryParseLengthCm(parts[2], out var r)) { rx = ry = r; return true; }
                }
            }
            return false;
        }

        // ─── Measure Bounds & Rasterize at 2x SSAA ───────────────────────────

        public FormulaRaster? Rasterize(int availableColumns, ImageCells? cell, FormulaRenderOptions opt)
        {
            var ppmX = BasePixelsPerCm * _scaleX * userScale;
            var ppmY = BasePixelsPerCm * _scaleY * userScale;
            if (!(ppmX > 1f && ppmY > 1f && float.IsFinite(ppmX) && float.IsFinite(ppmY))) return null;

            // Compute world bounding box in pixel space (note: world Y up -> screen Y = -worldY * ppmY)
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;

            void Expand(float sx, float sy, float pad = 4f)
            {
                if (!float.IsFinite(sx) || !float.IsFinite(sy)) return;
                if (sx - pad < minX) minX = sx - pad;
                if (sx + pad > maxX) maxX = sx + pad;
                if (sy - pad < minY) minY = sy - pad;
                if (sy + pad > maxY) maxY = sy + pad;
            }

            float ToX(float wx) => wx * ppmX;
            float ToY(float wy) => -wy * ppmY;

            // Pre-measure nodes so bounding box never clips node labels or shapes.
            var measuredNodes = new Dictionary<NodeOp, MeasuredNode>();
            foreach (var op in Commands)
            {
                switch (op)
                {
                    case PathOp p:
                        foreach (var seg in p.Segments)
                        {
                            var pad = MathF.Max(8f, p.Style.LineWidth * 4f);
                            switch (seg)
                            {
                                case MoveToSeg m: Expand(ToX(m.X), ToY(m.Y), pad); break;
                                case LineToSeg l: Expand(ToX(l.X), ToY(l.Y), pad); break;
                                case QuadToSeg q:
                                    Expand(ToX(q.Cx), ToY(q.Cy), pad);
                                    Expand(ToX(q.X), ToY(q.Y), pad);
                                    break;
                                case CubicToSeg c:
                                    Expand(ToX(c.C1x), ToY(c.C1y), pad);
                                    Expand(ToX(c.C2x), ToY(c.C2y), pad);
                                    Expand(ToX(c.X), ToY(c.Y), pad);
                                    break;
                                case CircleSeg ci:
                                    Expand(ToX(ci.Cx - ci.Rx), ToY(ci.Cy - ci.Ry), pad);
                                    Expand(ToX(ci.Cx + ci.Rx), ToY(ci.Cy + ci.Ry), pad);
                                    break;
                                case RectSeg r:
                                    Expand(ToX(r.X1), ToY(r.Y1), pad);
                                    Expand(ToX(r.X2), ToY(r.Y2), pad);
                                    break;
                                case ArcSeg a:
                                {
                                    var cx = a.StartX - a.Rx * MathF.Cos(a.StartDeg * MathF.PI / 180f);
                                    var cy = a.StartY - a.Ry * MathF.Sin(a.StartDeg * MathF.PI / 180f);
                                    for (var step = 0; step <= 8; step++)
                                    {
                                        var deg = a.StartDeg + (a.EndDeg - a.StartDeg) * (step / 8f);
                                        var rad = deg * MathF.PI / 180f;
                                        Expand(ToX(cx + a.Rx * MathF.Cos(rad)), ToY(cy + a.Ry * MathF.Sin(rad)), pad);
                                    }
                                    break;
                                }
                                case GridSeg g:
                                    Expand(ToX(g.X1), ToY(g.Y1), pad);
                                    Expand(ToX(g.X2), ToY(g.Y2), pad);
                                    break;
                            }
                        }
                        break;
                    case NodeOp n:
                    {
                        var mn = MeasureNode(n, ToX(n.X), ToY(n.Y), isDark, defaultFg, userScale);
                        measuredNodes[n] = mn;
                        Expand(mn.Box.Left, mn.Box.Top, 6f);
                        Expand(mn.Box.Right, mn.Box.Bottom, 6f);
                        break;
                    }
                }
            }

            if (!float.IsFinite(minX) || !float.IsFinite(maxX) || maxX <= minX || maxY <= minY)
                return null;

            const float margin = 10f;
            var rawW = (maxX - minX) + margin * 2;
            var rawH = (maxY - minY) + margin * 2;
            var cellW = cell?.Width ?? 10;
            var maxW = Math.Min(FormulaRaster.MaxWidthPx, availableColumns * cellW);
            if (opt.MaxWidthPxOverride > 0)
                maxW = Math.Clamp(opt.MaxWidthPxOverride, 16, maxW);
            var maxH = opt.MaxHeightPxOverride > 0
                ? Math.Clamp(opt.MaxHeightPxOverride, 12, FormulaRaster.MaxHeightPx)
                : FormulaRaster.MaxHeightPx;
            var explicitBounds = opt.MaxWidthPxOverride > 0 || opt.MaxHeightPxOverride > 0;
            var fitScale = MathF.Min(1f, MathF.Min(Math.Max(8f, maxW - 4f) / rawW, Math.Max(6f, maxH - 4f) / rawH));
            var minFitScale = explicitBounds ? 0.12f : 0.20f;
            if (fitScale < minFitScale) fitScale = minFitScale;

            var targetW = Math.Clamp((int)MathF.Ceiling(rawW * fitScale), 8, FormulaRaster.MaxWidthPx);
            var targetH = Math.Clamp((int)MathF.Ceiling(rawH * fitScale), 8, FormulaRaster.MaxHeightPx);
            var ssaaFactor = FormulaRaster.GetSsaaFactor(targetW, targetH);

            using var ssaa = new SKBitmap(new SKImageInfo(targetW * ssaaFactor, targetH * ssaaFactor, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(ssaa))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Scale(ssaaFactor);
                canvas.Scale(fitScale);
                canvas.Translate(margin - minX, margin - minY);

                foreach (var op in Commands)
                {
                    if (op is PathOp pathOp)
                        DrawPath(canvas, pathOp, ToX, ToY, ppmX, ppmY);
                    else if (op is NodeOp nodeOp && measuredNodes.TryGetValue(nodeOp, out var mn))
                        DrawNode(canvas, nodeOp, mn);
                }
                canvas.Flush();
            }

            return FormulaRaster.EncodeSsaaBitmap(ssaa, targetW, targetH, availableColumns, cell, opt,
                applyAlphaLift: true, maxHalfBlockRows: 24);
        }

        private void DrawPath(SKCanvas canvas, PathOp op, Func<float, float> toX, Func<float, float> toY, float ppmX, float ppmY)
        {
            var st = op.Style;
            var strokeColor = ApplyAlpha(st.DrawColor ?? defaultFg, st.Opacity * st.DrawOpacity);
            var fillColor = ApplyAlpha(st.FillColor ?? st.DrawColor ?? defaultFg, st.Opacity * st.FillOpacity);

            using var path = new SKPath();
            float curX = 0f, curY = 0f;
            float firstX = 0f, firstY = 0f, prevX = 0f, prevY = 0f;
            var hasFirstSeg = false;
            float firstSegEndX = 0f, firstSegEndY = 0f;

            foreach (var seg in op.Segments)
            {
                switch (seg)
                {
                    case MoveToSeg m:
                        curX = toX(m.X); curY = toY(m.Y);
                        path.MoveTo(curX, curY);
                        if (!hasFirstSeg) { firstX = curX; firstY = curY; }
                        break;
                    case LineToSeg l:
                    {
                        var nx = toX(l.X); var ny = toY(l.Y);
                        if (!hasFirstSeg) { firstSegEndX = nx; firstSegEndY = ny; hasFirstSeg = true; }
                        prevX = curX; prevY = curY;
                        curX = nx; curY = ny;
                        path.LineTo(nx, ny);
                        break;
                    }
                    case QuadToSeg q:
                    {
                        var cx = toX(q.Cx); var cy = toY(q.Cy);
                        var nx = toX(q.X); var ny = toY(q.Y);
                        if (!hasFirstSeg) { firstSegEndX = cx; firstSegEndY = cy; hasFirstSeg = true; }
                        prevX = cx; prevY = cy;
                        curX = nx; curY = ny;
                        path.QuadTo(cx, cy, nx, ny);
                        break;
                    }
                    case CubicToSeg c:
                    {
                        var c1x = toX(c.C1x); var c1y = toY(c.C1y);
                        var c2x = toX(c.C2x); var c2y = toY(c.C2y);
                        var nx = toX(c.X); var ny = toY(c.Y);
                        if (!hasFirstSeg) { firstSegEndX = c1x; firstSegEndY = c1y; hasFirstSeg = true; }
                        prevX = c2x; prevY = c2y;
                        curX = nx; curY = ny;
                        path.CubicTo(c1x, c1y, c2x, c2y, nx, ny);
                        break;
                    }
                    case CircleSeg ci:
                    {
                        var cx = toX(ci.Cx); var cy = toY(ci.Cy);
                        var rx = MathF.Abs(ci.Rx * ppmX); var ry = MathF.Abs(ci.Ry * ppmY);
                        path.AddOval(new SKRect(cx - rx, cy - ry, cx + rx, cy + ry));
                        break;
                    }
                    case RectSeg r:
                    {
                        var x1 = toX(r.X1); var y1 = toY(r.Y1);
                        var x2 = toX(r.X2); var y2 = toY(r.Y2);
                        var rect = new SKRect(MathF.Min(x1, x2), MathF.Min(y1, y2), MathF.Max(x1, x2), MathF.Max(y1, y2));
                        if (st.RoundedCorners > 0.5f)
                            path.AddRoundRect(rect, st.RoundedCorners, st.RoundedCorners);
                        else
                            path.AddRect(rect);
                        curX = x2; curY = y2;
                        break;
                    }
                    case ArcSeg a:
                    {
                        var wCx = a.StartX - a.Rx * MathF.Cos(a.StartDeg * MathF.PI / 180f);
                        var wCy = a.StartY - a.Ry * MathF.Sin(a.StartDeg * MathF.PI / 180f);
                        var cx = toX(wCx); var cy = toY(wCy);
                        var rx = MathF.Abs(a.Rx * ppmX); var ry = MathF.Abs(a.Ry * ppmY);
                        // Flip angles for screen-Y-down coordinates
                        var startScreen = -a.StartDeg;
                        var sweepScreen = -(a.EndDeg - a.StartDeg);
                        path.ArcTo(new SKRect(cx - rx, cy - ry, cx + rx, cy + ry), startScreen, sweepScreen, false);
                        var endRad = a.EndDeg * MathF.PI / 180f;
                        curX = toX(wCx + a.Rx * MathF.Cos(endRad));
                        curY = toY(wCy + a.Ry * MathF.Sin(endRad));
                        break;
                    }
                    case GridSeg g:
                    {
                        var gx1 = MathF.Min(g.X1, g.X2); var gx2 = MathF.Max(g.X1, g.X2);
                        var gy1 = MathF.Min(g.Y1, g.Y2); var gy2 = MathF.Max(g.Y1, g.Y2);
                        var step = MathF.Max(0.1f, g.Step);
                        for (var x = MathF.Ceiling(gx1 / step - 1e-4f) * step; x <= gx2 + 1e-4f; x += step)
                        {
                            path.MoveTo(toX(x), toY(gy1));
                            path.LineTo(toX(x), toY(gy2));
                        }
                        for (var y = MathF.Ceiling(gy1 / step - 1e-4f) * step; y <= gy2 + 1e-4f; y += step)
                        {
                            path.MoveTo(toX(gx1), toY(y));
                            path.LineTo(toX(gx2), toY(y));
                        }
                        break;
                    }
                    case CycleSeg:
                        path.Close();
                        break;
                }
            }

            if (st.Fill)
            {
                using var fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = fillColor };
                canvas.DrawPath(path, fillPaint);
            }

            if (st.Draw)
            {
                using var strokePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = st.LineWidth,
                    StrokeCap = SKStrokeCap.Round,
                    StrokeJoin = SKStrokeJoin.Round,
                    Color = strokeColor
                };
                if (st.DashPattern is { Length: >= 2 })
                    strokePaint.PathEffect = SKPathEffect.CreateDash(st.DashPattern, 0);
                if (st.RoundedCorners > 0.5f)
                {
                    var cornerEffect = SKPathEffect.CreateCorner(st.RoundedCorners);
                    strokePaint.PathEffect = strokePaint.PathEffect is not null
                        ? SKPathEffect.CreateCompose(strokePaint.PathEffect, cornerEffect)
                        : cornerEffect;
                }
                canvas.DrawPath(path, strokePaint);

                if (hasFirstSeg && st.ArrowEnd)
                    DrawArrowHead(canvas, prevX, prevY, curX, curY, st.LineWidth, strokeColor, st.ArrowTip);
                if (hasFirstSeg && st.ArrowStart)
                    DrawArrowHead(canvas, firstSegEndX, firstSegEndY, firstX, firstY, st.LineWidth, strokeColor, st.ArrowTip);
            }
        }

        private static void DrawArrowHead(SKCanvas canvas, float fromX, float fromY, float tipX, float tipY,
            float lineWidth, SKColor color, string tipStyle)
        {
            var dx = tipX - fromX;
            var dy = tipY - fromY;
            var len = MathF.Sqrt(dx * dx + dy * dy);
            if (len < 1e-3f) return;
            var ux = dx / len;
            var uy = dy / len;
            var px = -uy;
            var py = ux;

            var headLen = MathF.Max(8.5f, lineWidth * 5.2f);
            var headHalfW = headLen * 0.40f;
            var bx = tipX - ux * headLen;
            var by = tipY - uy * headLen;

            using var path = new SKPath();
            path.MoveTo(tipX, tipY);
            path.LineTo(bx + px * headHalfW, by + py * headHalfW);
            if (tipStyle is "stealth" or "latex")
                path.LineTo(tipX - ux * (headLen * 0.72f), tipY - uy * (headLen * 0.72f));
            path.LineTo(bx - px * headHalfW, by - py * headHalfW);
            path.Close();

            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = color };
            canvas.DrawPath(path, paint);
        }

        private sealed record MeasuredLabelPiece(float Width, float Ascent, float Descent, Action<SKCanvas, float, float> Draw);
        private sealed record MeasuredNode(SKRect Box, float ContentW, float ContentAsc, float ContentDesc,
            float CenterX, float CenterY, List<MeasuredLabelPiece> Pieces);

        private static MeasuredNode MeasureNode(NodeOp node, float anchorX, float anchorY, bool isDark, SKColor defaultFg, float userScale)
        {
            var st = node.Style;
            var textColor = ApplyAlpha(st.TextColor ?? defaultFg, st.Opacity);
            var fontSize = 16.5f * st.FontScale * userScale;
            var pieces = MeasureLabelPieces(node.Label, fontSize, textColor, isDark, st.Bold);

            float contentW = 0f, maxAsc = fontSize * 0.65f, maxDesc = fontSize * 0.22f;
            foreach (var p in pieces)
            {
                contentW += p.Width;
                if (p.Ascent > maxAsc) maxAsc = p.Ascent;
                if (p.Descent > maxDesc) maxDesc = p.Descent;
            }
            if (pieces.Count == 0) { contentW = 0f; maxAsc = 0f; maxDesc = 0f; }

            var sep = st.Shape == "none" && !st.Draw && !st.Fill ? 2f : st.InnerSep;
            var boxW = MathF.Max(st.MinimumSize, contentW + sep * 2);
            var boxH = MathF.Max(st.MinimumSize, (maxAsc + maxDesc) + sep * 2);
            if (st.Shape == "circle")
            {
                var diam = MathF.Max(st.MinimumSize, MathF.Sqrt(contentW * contentW + (maxAsc + maxDesc) * (maxAsc + maxDesc)) + sep * 2);
                boxW = boxH = MathF.Max(diam, 10f);
            }

            // Apply above/below/left/right anchor displacement
            var offsetGap = 6f;
            float cx = anchorX, cy = anchorY;
            var anchor = st.AnchorPosition?.ToLowerInvariant() ?? "";
            if (anchor.Contains("above", StringComparison.Ordinal)) cy -= boxH * 0.5f + offsetGap;
            if (anchor.Contains("below", StringComparison.Ordinal)) cy += boxH * 0.5f + offsetGap;
            if (anchor.Contains("left", StringComparison.Ordinal)) cx -= boxW * 0.5f + offsetGap;
            if (anchor.Contains("right", StringComparison.Ordinal)) cx += boxW * 0.5f + offsetGap;

            var rect = new SKRect(cx - boxW * 0.5f, cy - boxH * 0.5f, cx + boxW * 0.5f, cy + boxH * 0.5f);
            return new MeasuredNode(rect, contentW, maxAsc, maxDesc, cx, cy, pieces);
        }

        private void DrawNode(SKCanvas canvas, NodeOp node, MeasuredNode mn)
        {
            var st = node.Style;
            var strokeColor = ApplyAlpha(st.DrawColor ?? defaultFg, st.Opacity * st.DrawOpacity);
            var fillColor = ApplyAlpha(st.FillColor ?? st.DrawColor ?? defaultFg, st.Opacity * st.FillOpacity);

            if (st.Fill || st.Draw)
            {
                using var shapePath = new SKPath();
                switch (st.Shape)
                {
                    case "circle":
                    case "ellipse":
                        shapePath.AddOval(mn.Box);
                        break;
                    case "diamond":
                        shapePath.MoveTo(mn.CenterX, mn.Box.Top);
                        shapePath.LineTo(mn.Box.Right, mn.CenterY);
                        shapePath.LineTo(mn.CenterX, mn.Box.Bottom);
                        shapePath.LineTo(mn.Box.Left, mn.CenterY);
                        shapePath.Close();
                        break;
                    default:
                        if (st.RoundedCorners > 0.5f)
                            shapePath.AddRoundRect(mn.Box, st.RoundedCorners, st.RoundedCorners);
                        else
                            shapePath.AddRect(mn.Box);
                        break;
                }

                if (st.Fill)
                {
                    using var fp = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = fillColor };
                    canvas.DrawPath(shapePath, fp);
                }
                if (st.Draw)
                {
                    using var sp = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = st.LineWidth,
                        Color = strokeColor
                    };
                    if (st.DashPattern is { Length: >= 2 })
                        sp.PathEffect = SKPathEffect.CreateDash(st.DashPattern, 0);
                    canvas.DrawPath(shapePath, sp);
                }
            }

            if (mn.Pieces.Count == 0) return;
            var startX = mn.CenterX - mn.ContentW * 0.5f;
            var baselineY = mn.CenterY + (mn.ContentAsc - mn.ContentDesc) * 0.5f;
            var curX = startX;
            foreach (var piece in mn.Pieces)
            {
                piece.Draw(canvas, curX, baselineY);
                curX += piece.Width;
            }
        }

        private static List<MeasuredLabelPiece> MeasureLabelPieces(string label, float fontSize, SKColor color, bool isDark, bool bold)
        {
            var pieces = new List<MeasuredLabelPiece>();
            if (string.IsNullOrEmpty(label)) return pieces;

            // Split label into alternating plain text and $...$ math runs
            var i = 0;
            while (i < label.Length)
            {
                var dollar = label.IndexOf('$', i);
                if (dollar < 0)
                {
                    AddTextPiece(pieces, label[i..], fontSize, color, bold);
                    break;
                }
                if (dollar > i)
                    AddTextPiece(pieces, label[i..dollar], fontSize, color, bold);

                var isDouble = dollar + 1 < label.Length && label[dollar + 1] == '$';
                var delimLen = isDouble ? 2 : 1;
                var close = label.IndexOf(isDouble ? "$$" : "$", dollar + delimLen, StringComparison.Ordinal);
                if (close < 0)
                {
                    AddTextPiece(pieces, label[dollar..], fontSize, color, bold);
                    break;
                }

                var mathSrc = label[(dollar + delimLen)..close];
                if (FormulaRaster.TryMeasureMathFragment(mathSrc, fontSize, isDouble, color, isDark,
                    out var mw, out var masc, out var mdesc, out var drawFn) && drawFn is not null)
                {
                    pieces.Add(new MeasuredLabelPiece(mw, masc, mdesc, drawFn));
                }
                else
                {
                    AddTextPiece(pieces, UnicodeMath.Format(mathSrc, isDark), fontSize, color, bold);
                }
                i = close + delimLen;
            }
            return pieces;
        }

        private static void AddTextPiece(List<MeasuredLabelPiece> pieces, string text, float fontSize, SKColor color, bool bold)
        {
            var cleaned = text.Replace(@"\\", " ", StringComparison.Ordinal);
            if (cleaned.Length == 0) return;

            var typeface = bold
                ? SKTypeface.FromFamilyName(null, SKFontStyle.Bold) ?? SKTypeface.Default
                : SKTypeface.Default;
            using var measurePaint = new SKPaint { IsAntialias = true, TextSize = fontSize, Typeface = typeface };
            var w = measurePaint.MeasureText(cleaned);
            var fm = measurePaint.FontMetrics;
            var asc = MathF.Max(fontSize * 0.65f, -fm.Ascent);
            var desc = MathF.Max(fontSize * 0.2f, fm.Descent);

            pieces.Add(new MeasuredLabelPiece(w, asc, desc, (canvas, x, baselineY) =>
            {
                using var drawPaint = new SKPaint
                {
                    IsAntialias = true,
                    SubpixelText = true,
                    TextSize = fontSize,
                    Typeface = typeface,
                    Color = color
                };
                canvas.DrawText(cleaned, x, baselineY, drawPaint);
            }));
        }
    }

    // ─── Option Parsing ──────────────────────────────────────────────────────

    private static void ApplyOptions(TikzStyle style, string optStr, bool isDark, SKColor defaultFg)
    {
        foreach (var part in SplitOptions(optStr))
            ApplySingleOption(style, part, isDark, defaultFg);
    }

    private static void ApplySingleOption(TikzStyle style, string raw, bool isDark, SKColor defaultFg)
    {
        var part = raw.Trim();
        if (part.Length == 0) return;

        // Arrows
        if (part is "->" or "-stealth" or "-latex" or "-to")
        {
            style.ArrowEnd = true;
            if (part.Contains("stealth", StringComparison.Ordinal)) style.ArrowTip = "stealth";
            return;
        }
        if (part is "<-" or "stealth-" or "latex-")
        {
            style.ArrowStart = true;
            return;
        }
        if (part is "<->" or "stealth-stealth" or "latex-latex")
        {
            style.ArrowStart = true; style.ArrowEnd = true;
            return;
        }

        var (key, val) = SplitKeyVal(part);
        var k = key.ToLowerInvariant();
        var v = val.Trim();

        switch (k)
        {
            case ">":
                style.ArrowTip = v.ToLowerInvariant();
                return;
            case "draw":
                style.Draw = v != "none";
                if (v.Length > 0 && v != "none" && LatexPreprocessor.ResolveColorRgb(v, null, isDark) is { } dc)
                    style.DrawColor = new SKColor(0xFF000000u | (uint)dc);
                return;
            case "fill":
                style.Fill = v != "none";
                if (v.Length > 0 && v != "none" && LatexPreprocessor.ResolveColorRgb(v, null, isDark, isBackground: true) is { } fc)
                    style.FillColor = new SKColor(0xFF000000u | (uint)fc);
                return;
            case "text":
                if (LatexPreprocessor.ResolveColorRgb(v, null, isDark) is { } tc)
                    style.TextColor = new SKColor(0xFF000000u | (uint)tc);
                return;
            case "color":
                if (LatexPreprocessor.ResolveColorRgb(v, null, isDark) is { } cc)
                {
                    var sk = new SKColor(0xFF000000u | (uint)cc);
                    style.DrawColor = sk; style.FillColor = sk; style.TextColor = sk;
                }
                return;
            case "ultra thin": style.LineWidth = 0.6f; return;
            case "very thin": style.LineWidth = 0.9f; return;
            case "thin": style.LineWidth = 1.2f; return;
            case "semithick": style.LineWidth = 1.6f; return;
            case "thick": style.LineWidth = 2.2f; return;
            case "very thick": style.LineWidth = 3.0f; return;
            case "ultra thick": style.LineWidth = 4.0f; return;
            case "line width":
                if (TryParseLengthPx(v, out var lw)) style.LineWidth = Math.Clamp(lw, 0.4f, 16f);
                return;
            case "dashed": style.DashPattern = [7f, 5f]; return;
            case "densely dashed": style.DashPattern = [5f, 3f]; return;
            case "loosely dashed": style.DashPattern = [7f, 9f]; return;
            case "dotted": style.DashPattern = [2f, 4f]; return;
            case "densely dotted": style.DashPattern = [2f, 2.5f]; return;
            case "loosely dotted": style.DashPattern = [2f, 7f]; return;
            case "dash dot" or "dashdotted": style.DashPattern = [7f, 3f, 2f, 3f]; return;
            case "solid": style.DashPattern = null; return;
            case "opacity":
                if (TryEvalFloat(v, out var op)) style.Opacity = Math.Clamp(op, 0f, 1f);
                return;
            case "fill opacity":
                if (TryEvalFloat(v, out var fo)) style.FillOpacity = Math.Clamp(fo, 0f, 1f);
                return;
            case "draw opacity":
                if (TryEvalFloat(v, out var doVal)) style.DrawOpacity = Math.Clamp(doVal, 0f, 1f);
                return;
            case "rounded corners":
                style.RoundedCorners = v.Length == 0 ? 5f : (TryParseLengthPx(v, out var rc) ? rc : 5f);
                return;
            case "step":
                if (TryParseLengthCm(v, out var stp)) style.GridStep = stp;
                return;
            case "circle" or "rectangle" or "ellipse" or "diamond":
                style.Shape = k;
                return;
            case "above" or "below" or "left" or "right" or "above left" or "above right" or "below left" or "below right":
                style.AnchorPosition = k;
                return;
            case "midway": style.PathPos = 0.5f; return;
            case "near start": style.PathPos = 0.25f; return;
            case "near end": style.PathPos = 0.75f; return;
            case "at start": style.PathPos = 0.0f; return;
            case "at end": style.PathPos = 1.0f; return;
            case "pos":
                if (TryEvalFloat(v, out var pv)) style.PathPos = Math.Clamp(pv, 0f, 1f);
                return;
            case "minimum size" or "minimum width":
                if (TryParseLengthPx(v, out var ms)) style.MinimumSize = ms;
                return;
            case "inner sep":
                if (TryParseLengthPx(v, out var isep)) style.InnerSep = isep;
                return;
            case "bend left":
                style.BendAngle = v.Length == 0 ? 30f : (TryEvalFloat(v, out var bl) ? bl : 30f);
                return;
            case "bend right":
                style.BendAngle = v.Length == 0 ? -30f : (TryEvalFloat(v, out var br) ? -br : -30f);
                return;
            case "font":
                if (v.Contains("small", StringComparison.Ordinal)) style.FontScale = 0.85f;
                else if (v.Contains("footnotesize", StringComparison.Ordinal) || v.Contains("tiny", StringComparison.Ordinal)) style.FontScale = 0.72f;
                else if (v.Contains("large", StringComparison.OrdinalIgnoreCase)) style.FontScale = 1.25f;
                if (v.Contains("bfseries", StringComparison.Ordinal) || v.Contains("bf", StringComparison.Ordinal)) style.Bold = true;
                return;
        }

        // Standalone named/mixed color option (e.g. \draw[red!70!blue, thick] ...)
        if (val.Length == 0 && LatexPreprocessor.ResolveColorRgb(part, null, isDark) is { } bareColor)
        {
            var sk = new SKColor(0xFF000000u | (uint)bareColor);
            style.DrawColor = sk;
            if (style.Fill && style.FillColor is null)
                style.FillColor = new SKColor(0xFF000000u | (uint)(LatexPreprocessor.ResolveColorRgb(part, null, isDark, isBackground: true) ?? bareColor));
            if (style.TextColor == defaultFg)
                style.TextColor = sk;
        }
    }

    private static SKColor ApplyAlpha(SKColor c, float opacity) =>
        c.WithAlpha((byte)Math.Clamp((int)MathF.Round(c.Alpha * Math.Clamp(opacity, 0f, 1f)), 0, 255));

    // ─── \foreach Expansion & Preprocessing ──────────────────────────────────

    [GeneratedRegex(@"\\begin\{tikzpicture\}(?:\[([^\]]*)\])?(.*?)\\end\{tikzpicture\}", RegexOptions.Singleline)]
    private static partial Regex TikzPictureRegex();

    private static string ExtractTikzBody(string src, out string? options)
    {
        options = null;
        var m = TikzPictureRegex().Match(src);
        if (m.Success)
        {
            options = m.Groups[1].Success ? m.Groups[1].Value : null;
            return m.Groups[2].Value;
        }
        return src;
    }

    private static string StripComments(string src)
    {
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            if (src[i] == '\\' && i + 1 < src.Length && src[i + 1] == '%')
            {
                sb.Append(@"\%");
                i += 2;
                continue;
            }
            if (src[i] == '%')
            {
                while (i < src.Length && src[i] != '\n') i++;
                continue;
            }
            sb.Append(src[i++]);
        }
        return sb.ToString();
    }

    private static string ExpandForeachLoops(string src, int depth)
    {
        if (depth > 4 || !src.Contains(@"\foreach", StringComparison.Ordinal)) return src;
        var sb = new StringBuilder(src.Length);
        var i = 0;
        while (i < src.Length)
        {
            var idx = src.IndexOf(@"\foreach", i, StringComparison.Ordinal);
            if (idx < 0) { sb.Append(src, i, src.Length - i); break; }
            sb.Append(src, i, idx - i);
            var pos = idx + @"\foreach".Length;
            SkipWs(src, ref pos);

            // Parse variable list: \x or \x/\y
            var vars = new List<string>();
            while (pos < src.Length && src[pos] == '\\')
            {
                var vStart = pos;
                pos++;
                while (pos < src.Length && char.IsAsciiLetter(src[pos])) pos++;
                vars.Add(src[vStart..pos]);
                SkipWs(src, ref pos);
                if (pos < src.Length && src[pos] == '/') { pos++; SkipWs(src, ref pos); }
                else break;
            }

            if (vars.Count == 0 || !MatchWord(src, ref pos, "in"))
            {
                sb.Append(@"\foreach");
                i = idx + @"\foreach".Length;
                continue;
            }

            SkipWs(src, ref pos);
            var listStr = TryReadBrace(src, ref pos);
            if (listStr is null) { i = pos; continue; }

            SkipWs(src, ref pos);
            string body;
            if (pos < src.Length && src[pos] == '{')
            {
                body = TryReadBrace(src, ref pos) ?? "";
            }
            else
            {
                // Single-statement loop ending at ';'
                var semi = FindNextStatementEnd(src, pos);
                body = semi >= 0 ? src[pos..(semi + 1)] : src[pos..];
                pos = semi >= 0 ? semi + 1 : src.Length;
            }

            var items = ExpandForeachList(listStr);
            foreach (var item in items.Take(64))
            {
                var values = vars.Count > 1 ? item.Split('/') : [item];
                var iterBody = body;
                for (var v = 0; v < vars.Count && v < values.Length; v++)
                    iterBody = ReplaceLoopVar(iterBody, vars[v], values[v].Trim());
                sb.Append(ExpandForeachLoops(iterBody, depth + 1)).Append('\n');
            }
            i = pos;
        }
        return sb.ToString();
    }

    private static List<string> ExpandForeachList(string listStr)
    {
        var raw = SplitOptions(listStr);
        var result = new List<string>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (raw[i].Trim() == "..." && result.Count > 0 && i + 1 < raw.Count &&
                TryEvalFloat(result[^1], out var prev) && TryEvalFloat(raw[i + 1], out var end))
            {
                var step = result.Count >= 2 && TryEvalFloat(result[^2], out var prev2)
                    ? prev - prev2
                    : (end >= prev ? 1f : -1f);
                if (MathF.Abs(step) > 1e-4f)
                {
                    var cur = prev + step;
                    var guard = 0;
                    while (((step > 0 && cur <= end + 1e-4f) || (step < 0 && cur >= end - 1e-4f)) && guard++ < 64)
                    {
                        result.Add(cur.ToString("G6", CultureInfo.InvariantCulture));
                        cur += step;
                    }
                    i++; // skip end token already appended
                    continue;
                }
            }
            result.Add(raw[i].Trim());
        }
        return result;
    }

    private static string ReplaceLoopVar(string body, string varName, string value)
    {
        var sb = new StringBuilder(body.Length);
        var i = 0;
        while (i < body.Length)
        {
            var found = body.IndexOf(varName, i, StringComparison.Ordinal);
            if (found < 0) { sb.Append(body, i, body.Length - i); break; }
            var after = found + varName.Length;
            if (after < body.Length && char.IsAsciiLetter(body[after]))
            {
                sb.Append(body, i, after - i);
                i = after;
                continue;
            }
            sb.Append(body, i, found - i);
            sb.Append(value);
            i = after;
        }
        return sb.ToString();
    }

    private static List<string> SplitStatements(string body)
    {
        var list = new List<string>();
        var braceDepth = 0;
        var bracketDepth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var ch = body[i];
            if (ch == '\\') { i++; continue; }
            if (ch == '{') braceDepth++;
            else if (ch == '}') braceDepth = Math.Max(0, braceDepth - 1);
            else if (ch == '[') bracketDepth++;
            else if (ch == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (ch == ';' && braceDepth == 0 && bracketDepth == 0)
            {
                var stmt = body[start..i].Trim();
                if (stmt.Length > 0) list.Add(stmt);
                start = i + 1;
            }
        }
        var tail = body[start..].Trim();
        if (tail.Length > 0) list.Add(tail);
        return list;
    }

    private static int FindNextStatementEnd(string s, int start)
    {
        var brace = 0;
        for (var i = start; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') brace++;
            else if (s[i] == '}') brace = Math.Max(0, brace - 1);
            else if (s[i] == ';' && brace == 0) return i;
        }
        return -1;
    }

    // ─── Mini Math Expression & Unit Evaluators ──────────────────────────────

    private static bool TryParseLengthCm(string text, out float cm)
    {
        cm = 0f;
        var s = text.Trim();
        if (s.Length == 0) return false;
        var factor = 1.0f;
        if (s.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 1.0f; }
        else if (s.EndsWith("mm", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 0.1f; }
        else if (s.EndsWith("pt", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 1f / 28.45274f; }
        else if (s.EndsWith("in", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 2.54f; }
        else if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 1f / BasePixelsPerCm; }
        if (!TryEvalFloat(s, out var val)) return false;
        cm = val * factor;
        return float.IsFinite(cm);
    }

    private static bool TryParseLengthPx(string text, out float px)
    {
        px = 0f;
        var s = text.Trim();
        if (s.Length == 0) return false;
        var factor = 1.333f; // default pt -> px
        if (s.EndsWith("pt", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 1.333f; }
        else if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = 1.0f; }
        else if (s.EndsWith("mm", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = BasePixelsPerCm * 0.1f; }
        else if (s.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; factor = BasePixelsPerCm; }
        if (!TryEvalFloat(s, out var val)) return false;
        px = val * factor;
        return float.IsFinite(px);
    }

    internal static bool TryEvalFloat(string expr, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(expr)) return false;
        var s = expr.Trim();
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct))
        {
            value = direct;
            return float.IsFinite(value);
        }
        var pos = 0;
        if (!TryParseAddSub(s, ref pos, out var d)) return false;
        SkipWs(s, ref pos);
        if (pos != s.Length || !double.IsFinite(d)) return false;
        value = (float)d;
        return float.IsFinite(value);
    }

    private static bool TryParseAddSub(string s, ref int pos, out double val)
    {
        if (!TryParseMulDiv(s, ref pos, out val)) return false;
        while (true)
        {
            SkipWs(s, ref pos);
            if (pos >= s.Length) break;
            var op = s[pos];
            if (op is not ('+' or '-')) break;
            pos++;
            if (!TryParseMulDiv(s, ref pos, out var rhs)) return false;
            val = op == '+' ? val + rhs : val - rhs;
        }
        return true;
    }

    private static bool TryParseMulDiv(string s, ref int pos, out double val)
    {
        if (!TryParsePow(s, ref pos, out val)) return false;
        while (true)
        {
            SkipWs(s, ref pos);
            if (pos >= s.Length) break;
            var op = s[pos];
            if (op is not ('*' or '/')) break;
            pos++;
            if (!TryParsePow(s, ref pos, out var rhs)) return false;
            if (op == '/' && Math.Abs(rhs) < 1e-12) return false;
            val = op == '*' ? val * rhs : val / rhs;
        }
        return true;
    }

    private static bool TryParsePow(string s, ref int pos, out double val)
    {
        if (!TryParseUnary(s, ref pos, out val)) return false;
        SkipWs(s, ref pos);
        if (pos < s.Length && s[pos] == '^')
        {
            pos++;
            if (!TryParsePow(s, ref pos, out var exp)) return false;
            val = Math.Pow(val, exp);
        }
        return true;
    }

    private static bool TryParseUnary(string s, ref int pos, out double val)
    {
        SkipWs(s, ref pos);
        if (pos < s.Length && s[pos] == '+') { pos++; return TryParseUnary(s, ref pos, out val); }
        if (pos < s.Length && s[pos] == '-')
        {
            pos++;
            if (!TryParseUnary(s, ref pos, out val)) return false;
            val = -val;
            return true;
        }
        return TryParsePrimary(s, ref pos, out val);
    }

    private static bool TryParsePrimary(string s, ref int pos, out double val)
    {
        val = 0;
        SkipWs(s, ref pos);
        if (pos >= s.Length) return false;

        if (s[pos] == '(')
        {
            pos++;
            if (!TryParseAddSub(s, ref pos, out val)) return false;
            SkipWs(s, ref pos);
            if (pos >= s.Length || s[pos] != ')') return false;
            pos++;
            return true;
        }

        if (char.IsAsciiLetter(s[pos]))
        {
            var start = pos;
            while (pos < s.Length && char.IsAsciiLetter(s[pos])) pos++;
            var id = s[start..pos].ToLowerInvariant();
            if (id == "pi") { val = Math.PI; return true; }
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '(')
            {
                pos++;
                if (!TryParseAddSub(s, ref pos, out var arg)) return false;
                SkipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != ')') return false;
                pos++;
                val = id switch
                {
                    "sin" => Math.Sin(arg * Math.PI / 180.0), // TikZ trig uses degrees by default
                    "cos" => Math.Cos(arg * Math.PI / 180.0),
                    "tan" => Math.Tan(arg * Math.PI / 180.0),
                    "sqrt" => arg >= 0 ? Math.Sqrt(arg) : double.NaN,
                    "abs" => Math.Abs(arg),
                    _ => double.NaN
                };
                return double.IsFinite(val);
            }
            return false;
        }

        var numStart = pos;
        while (pos < s.Length && (char.IsAsciiDigit(s[pos]) || s[pos] == '.')) pos++;
        if (pos == numStart) return false;
        return double.TryParse(s[numStart..pos], NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }

    // ─── String Parsing Helpers ──────────────────────────────────────────────

    private static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }

    private static bool MatchLiteral(string s, ref int pos, string literal)
    {
        if (pos + literal.Length <= s.Length && s.AsSpan(pos, literal.Length).SequenceEqual(literal))
        {
            pos += literal.Length;
            return true;
        }
        return false;
    }

    private static bool MatchWord(string s, ref int pos, string word)
    {
        if (pos + word.Length <= s.Length &&
            s.AsSpan(pos, word.Length).Equals(word.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
            (pos + word.Length == s.Length || !char.IsAsciiLetter(s[pos + word.Length])))
        {
            pos += word.Length;
            return true;
        }
        return false;
    }

    private static string? TryReadBracket(string s, ref int pos)
    {
        if (pos >= s.Length || s[pos] != '[') return null;
        var depth = 0;
        for (var i = pos; i < s.Length; i++)
        {
            if (s[i] == '{')
            {
                var end = UnicodeMath.FindMatchingBrace(s, i);
                if (end > i) { i = end; continue; }
            }
            if (s[i] == '[') depth++;
            else if (s[i] == ']' && --depth == 0)
            {
                var content = s[(pos + 1)..i];
                pos = i + 1;
                return content;
            }
        }
        return null;
    }

    private static string? TryReadBrace(string s, ref int pos)
    {
        if (pos >= s.Length || s[pos] != '{') return null;
        var end = UnicodeMath.FindMatchingBrace(s, pos);
        if (end < 0) return null;
        var content = s[(pos + 1)..end];
        pos = end + 1;
        return content;
    }

    private static string? TryReadParenContent(string s, ref int pos)
    {
        if (pos >= s.Length || s[pos] != '(') return null;
        var depth = 0;
        for (var i = pos; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0)
            {
                var content = s[(pos + 1)..i];
                pos = i + 1;
                return content;
            }
        }
        return null;
    }

    private static List<string> SplitOptions(string s)
    {
        var list = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch is '{' or '[' or '(') depth++;
            else if (ch is '}' or ']' or ')') depth = Math.Max(0, depth - 1);
            else if (ch == ',' && depth == 0)
            {
                list.Add(s[start..i].Trim());
                start = i + 1;
            }
        }
        var tail = s[start..].Trim();
        if (tail.Length > 0) list.Add(tail);
        return list;
    }

    private static (string Key, string Val) SplitKeyVal(string opt)
    {
        var eq = opt.IndexOf('=');
        return eq < 0 ? (opt.Trim(), "") : (opt[..eq].Trim(), opt[(eq + 1)..].Trim());
    }

    private static int FindTopLevelChar(string s, char target)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '(' or '[' or '{') depth++;
            else if (s[i] is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (s[i] == target && depth == 0) return i;
        }
        return -1;
    }
}
