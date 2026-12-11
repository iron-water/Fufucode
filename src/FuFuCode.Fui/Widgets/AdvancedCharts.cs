using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace FuFuCode.Fui;

// Unified dispatcher for all rich FUI diagram fences: mindmap, plot/chart/vega-lite, wavedrom,
// relation/network, decision/decision-tree, venn, upset, and dot/graphviz.
internal static class FuiRichDiagramDispatcher
{
    internal static bool IsSupportedLanguage(string? lang) => Normalize(lang) is
        "mindmap" or "plot" or "vega-lite" or "wavedrom" or "relation" or "decision" or "venn" or "upset" or "dot";

    internal static bool TryRender(string lang, string source, int width, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string[]? textFallback, out string? error)
    {
        raster = null;
        textFallback = null;
        error = null;

        var normalized = Normalize(lang);
        if (normalized.Length == 0)
        {
            error = "不支持的富图表类型：" + lang;
            return false;
        }

        string err;
        switch (normalized)
        {
            case "mindmap":
                if (MindmapDiagram.TryRender(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && MindmapDiagram.TryRenderText(source, width, out var mmText, out _))
                {
                    textFallback = mmText;
                    return true;
                }
                error = err;
                return false;

            case "plot":
            case "vega-lite":
                if (PlotDiagram.TryRender(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && PlotDiagram.TryRenderText(source, width, out var plText, out _))
                {
                    textFallback = plText;
                    return true;
                }
                error = err;
                return false;

            case "wavedrom":
                if (WavedromDiagram.TryRender(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && WavedromDiagram.TryRenderText(source, width, out var wdText, out _))
                {
                    textFallback = wdText;
                    return true;
                }
                error = err;
                return false;

            case "relation":
                if (AdvancedCharts.TryRenderRelation(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && AdvancedCharts.TryRenderRelationText(source, width, out var relText, out _))
                {
                    textFallback = relText;
                    return true;
                }
                error = err;
                return false;

            case "decision":
                if (AdvancedCharts.TryRenderDecision(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && AdvancedCharts.TryRenderDecisionText(source, width, out var decText, out _))
                {
                    textFallback = decText;
                    return true;
                }
                error = err;
                return false;

            case "venn":
                if (AdvancedCharts.TryRenderVenn(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && AdvancedCharts.TryRenderVennText(source, width, out var vennText, out _))
                {
                    textFallback = vennText;
                    return true;
                }
                error = err;
                return false;

            case "upset":
                if (AdvancedCharts.TryRenderUpSet(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && AdvancedCharts.TryRenderUpSetText(source, width, out var upsetText, out _))
                {
                    textFallback = upsetText;
                    return true;
                }
                error = err;
                return false;

            case "dot":
                if (DotDiagram.TryRender(source, width, cell, isDark, out raster, out err)) return true;
                if (raster is null && DotDiagram.TryRenderText(source, width, out var dotText, out _))
                {
                    textFallback = dotText;
                    return true;
                }
                error = err;
                return false;

            default:
                error = "不支持的富图表类型：" + lang;
                return false;
        }
    }

    internal static bool TryRenderTextOnly(string lang, string source, int width, out string[]? textFallback, out string? error)
    {
        textFallback = null;
        error = null;
        var normalized = Normalize(lang);
        if (normalized.Length == 0)
        {
            error = "不支持的富图表类型：" + lang;
            return false;
        }

        string err;
        string[] rows;
        var ok = normalized switch
        {
            "mindmap" => MindmapDiagram.TryRenderText(source, width, out rows, out err),
            "plot" or "vega-lite" => PlotDiagram.TryRenderText(source, width, out rows, out err),
            "wavedrom" => WavedromDiagram.TryRenderText(source, width, out rows, out err),
            "relation" => AdvancedCharts.TryRenderRelationText(source, width, out rows, out err),
            "decision" => AdvancedCharts.TryRenderDecisionText(source, width, out rows, out err),
            "venn" => AdvancedCharts.TryRenderVennText(source, width, out rows, out err),
            "upset" => AdvancedCharts.TryRenderUpSetText(source, width, out rows, out err),
            "dot" => DotDiagram.TryRenderText(source, width, out rows, out err),
            _ => Fail(out rows, out err, "不支持的富图表类型：" + lang)
        };

        if (ok && rows.Length > 0)
        {
            textFallback = rows;
            return true;
        }
        error = err;
        return false;

        static bool Fail(out string[] r, out string e, string msg) { r = []; e = msg; return false; }
    }

    private static string Normalize(string? lang) => (lang ?? "").Trim().ToLowerInvariant() switch
    {
        "mindmap" or "markmap" => "mindmap",
        "plot" or "chart" or "flot" => "plot",
        "vega-lite" or "vegalite" => "vega-lite",
        "wavedrom" or "wave" => "wavedrom",
        "relation" or "network" or "graph-net" => "relation",
        "decision" or "decision-tree" or "decision-map" => "decision",
        "venn" => "venn",
        "upset" or "upset-plot" => "upset",
        "dot" or "graphviz" => "dot",
        _ => ""
    };
}

// Pure-C# high-DPI Skia visualizers for Relation/Network graphs, Decision Trees/Maps,
// 2/3-set Venn diagrams, and UpSet set-intersection matrix plots.
internal static partial class AdvancedCharts
{
    private const int MaxSourceLength = 24576;

    // ═════════════════════════ 1. RELATION / NETWORK GRAPH ═════════════════════════

    internal sealed class NetNode(string id)
    {
        internal string Id { get; } = id;
        internal string Label { get; set; } = id;
        internal string Group { get; set; } = "";
        internal SKColor? Color { get; set; }
    }

    internal sealed record NetEdge(string From, string To, string Label, double Weight, bool Directed, bool Bidirectional);

    internal sealed record NetGraph(string? Title, List<NetNode> Nodes, List<NetEdge> Edges);

    [GeneratedRegex(@"^(.+?)\s*(<-->|<->|-->|->|--)\s*(.+?)(?:\s*:\s*(.*))?$")]
    private static partial Regex RelationEdgeRegex();

    [GeneratedRegex(@"^(.+?)\s*\(\s*(\d+(?:\.\d+)?)\s*\)\s*$")]
    private static partial Regex TrailingWeightRegex();

    internal static bool TryRenderRelation(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParseRelation(source, out var graph, out error) || graph is null) return false;

        var (lw, lh) = graph.Nodes.Count <= 6 ? (680, 380) : (780, 440);
        raster = SkiaDiagramRaster.Render(lw, lh, availableColumns, cell, isDark, "RELATION",
            (canvas, palette, w, h) => DrawRelationGraph(canvas, palette, w, h, graph));
        if (raster is null) { error = "关系图位图栅格化失败"; return false; }
        return true;
    }

    internal static bool TryRenderRelationText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseRelation(source, out var graph, out error) || graph is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(graph.Title)) rows.Add("  ◆ " + graph.Title);
        var byId = graph.Nodes.ToDictionary(n => n.Id, n => n.Label, StringComparer.Ordinal);
        foreach (var e in graph.Edges)
        {
            var arrow = e.Bidirectional ? "◀──▶" : e.Directed ? "───▶" : "────";
            var lbl = string.IsNullOrWhiteSpace(e.Label) ? "" : $" [{e.Label}]";
            rows.Add($"  {byId.GetValueOrDefault(e.From, e.From)} {arrow} {byId.GetValueOrDefault(e.To, e.To)}{lbl}");
        }
        if (graph.Edges.Count == 0)
            foreach (var n in graph.Nodes) rows.Add("  ● " + n.Label);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryParseRelation(string source, out NetGraph? graph, out string error)
    {
        graph = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "关系图内容为空或超出限制";
            return false;
        }
        var trimmed = source.Trim();
        if (trimmed.StartsWith('{'))
            return TryParseRelationJson(trimmed, out graph, out error);

        string? title = null;
        var map = new Dictionary<string, NetNode>(StringComparer.Ordinal);
        var nodes = new List<NetNode>();
        var edges = new List<NetEdge>();

        NetNode Ensure(string rawToken)
        {
            var tok = rawToken.Trim();
            var label = tok;
            var id = tok;
            var paren = tok.IndexOf('(');
            if (paren > 0 && tok.EndsWith(')'))
            {
                id = tok[..paren].Trim();
                label = tok[(paren + 1)..^1].Trim().Trim('"');
            }
            id = id.Trim('"', '\'');
            label = string.IsNullOrWhiteSpace(label) ? id : label.Trim('"', '\'');
            if (!map.TryGetValue(id, out var node))
            {
                node = new NetNode(id) { Label = label };
                map[id] = node;
                nodes.Add(node);
            }
            else if (label != id) node.Label = label;
            return node;
        }

        foreach (var raw in trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (line.StartsWith("title:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim().Trim('"', '\'');
                continue;
            }

            var em = RelationEdgeRegex().Match(line);
            if (em.Success)
            {
                var from = Ensure(em.Groups[1].Value);
                var op = em.Groups[2].Value;
                var to = Ensure(em.Groups[3].Value);
                var label = em.Groups[4].Success ? em.Groups[4].Value.Trim() : "";
                var weight = 1.0;
                var wm = TrailingWeightRegex().Match(label);
                if (wm.Success && double.TryParse(wm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var wv))
                {
                    label = wm.Groups[1].Value.Trim();
                    weight = Math.Clamp(wv, 0.2, 10.0);
                }
                else if (double.TryParse(label, NumberStyles.Float, CultureInfo.InvariantCulture, out var pureW))
                {
                    weight = Math.Clamp(pureW, 0.2, 10.0);
                }

                edges.Add(new(from.Id, to.Id, label, weight,
                    Directed: op is "->" or "-->" or "<->" or "<-->",
                    Bidirectional: op is "<->" or "<-->"));
                continue;
            }

            // Node attributes: NodeId [group=Edge, label="API", color=#38bdf8]
            var brOpen = line.IndexOf('[');
            if (brOpen > 0 && line.EndsWith(']'))
            {
                var node = Ensure(line[..brOpen]);
                var attrStr = line[(brOpen + 1)..^1];
                foreach (var kv in attrStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = kv.IndexOfAny(['=', ':']);
                    if (eq <= 0) continue;
                    var k = kv[..eq].Trim().ToLowerInvariant();
                    var v = kv[(eq + 1)..].Trim().Trim('"', '\'');
                    if (k == "group") node.Group = v;
                    else if (k == "label" && v.Length > 0) node.Label = v;
                    else if (k == "color" && DiagramPalette.TryParseColor(v, out var col)) node.Color = col;
                }
            }
        }

        if (nodes.Count == 0)
        {
            error = "未解析到关系图节点或连线";
            return false;
        }
        if (nodes.Count > 40) { error = "关系图节点数超出上限"; return false; }

        graph = new(title, nodes, edges);
        return true;
    }

    private static bool TryParseRelationJson(string json, out NetGraph? graph, out string error)
    {
        graph = null;
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            var title = TryGetString(root, "title");
            var map = new Dictionary<string, NetNode>(StringComparer.Ordinal);
            var nodes = new List<NetNode>();
            var edges = new List<NetEdge>();

            NetNode Ensure(string id, string? lbl = null)
            {
                if (!map.TryGetValue(id, out var n))
                {
                    n = new NetNode(id) { Label = string.IsNullOrWhiteSpace(lbl) ? id : lbl };
                    map[id] = n;
                    nodes.Add(n);
                }
                else if (!string.IsNullOrWhiteSpace(lbl)) n.Label = lbl;
                return n;
            }

            if (TryGetProp(root, "nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in nodesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) Ensure(item.GetString() ?? "");
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var id = TryGetString(item, "id") ?? TryGetString(item, "name") ?? "";
                        if (id.Length == 0) continue;
                        var n = Ensure(id, TryGetString(item, "label"));
                        n.Group = TryGetString(item, "group") ?? "";
                        if (DiagramPalette.TryParseColor(TryGetString(item, "color"), out var col)) n.Color = col;
                    }
                }
            }
            if (TryGetProp(root, "edges", out var edgesEl) && edgesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in edgesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var f = TryGetString(item, "from") ?? TryGetString(item, "source") ?? "";
                    var t = TryGetString(item, "to") ?? TryGetString(item, "target") ?? "";
                    if (f.Length == 0 || t.Length == 0) continue;
                    Ensure(f); Ensure(t);
                    var lbl = TryGetString(item, "label") ?? "";
                    var w = TryGetDouble(item, "weight", out var wv) ? Math.Clamp(wv, 0.2, 10.0) : 1.0;
                    var dir = !TryGetBool(item, "directed", out var dFlag) || dFlag;
                    var bidir = TryGetBool(item, "bidirectional", out var bFlag) && bFlag;
                    edges.Add(new(f, t, lbl, w, dir || bidir, bidir));
                }
            }

            if (nodes.Count == 0) { error = "JSON 关系图缺少节点"; return false; }
            graph = new(title, nodes, edges);
            return true;
        }
        catch (JsonException ex)
        {
            error = "关系图 JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static void DrawRelationGraph(SKCanvas canvas, DiagramPalette p, float w, float h, NetGraph graph)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, graph.Title, out var contentTop);

        var distinctGroups = graph.Nodes.Select(n => n.Group).Where(g => g.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var groupColorIdx = distinctGroups.Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i, StringComparer.Ordinal);
        var legendH = distinctGroups.Count >= 2 ? 26f : 0f;

        var areaLeft = 56f;
        var areaRight = w - 56f;
        var areaTop = contentTop + 26f;
        var areaBottom = h - 28f - legendH;
        var areaW = MathF.Max(120f, areaRight - areaLeft);
        var areaH = MathF.Max(100f, areaBottom - areaTop);

        // Compute pill dimensions per node
        var nCount = graph.Nodes.Count;
        var nodeW = new float[nCount];
        var nodeH = new float[nCount];
        var displayLabels = new string[nCount];
        var idToIdx = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < nCount; i++)
        {
            idToIdx[graph.Nodes[i].Id] = i;
            displayLabels[i] = SkiaDiagramRaster.TruncateText(graph.Nodes[i].Label, 118f, 12f, bold: true);
            var tw = SkiaDiagramRaster.MeasureText(displayLabels[i], 12f, bold: true);
            nodeW[i] = Math.Clamp(tw + 26f, 56f, 136f);
            nodeH[i] = 30f;
        }

        // Deterministic Fruchterman-Reingold force-directed layout initialized on a clean ellipse
        var px = new float[nCount];
        var py = new float[nCount];
        var rx = areaW * 0.38f;
        var ry = areaH * 0.38f;
        var cx = areaLeft + areaW * 0.5f;
        var cy = areaTop + areaH * 0.5f;

        for (var i = 0; i < nCount; i++)
        {
            var angle = -MathF.PI * 0.5f + 2f * MathF.PI * i / Math.Max(1, nCount);
            px[i] = cx + rx * MathF.Cos(angle);
            py[i] = cy + ry * MathF.Sin(angle);
        }

        if (nCount >= 3)
        {
            var k = MathF.Sqrt(areaW * areaH / nCount) * 0.72f;
            var dispX = new float[nCount];
            var dispY = new float[nCount];
            const int iterations = 140;
            for (var iter = 0; iter < iterations; iter++)
            {
                Array.Clear(dispX);
                Array.Clear(dispY);

                for (var i = 0; i < nCount; i++)
                {
                    for (var j = i + 1; j < nCount; j++)
                    {
                        var dx = px[i] - px[j];
                        var dy = py[i] - py[j];
                        var dist = MathF.Sqrt(dx * dx + dy * dy);
                        if (dist < 0.01f) { dx = 0.5f; dy = 0.25f; dist = 0.56f; }
                        var rep = (k * k) / dist;
                        // Extra separation for pill width
                        var minSep = (nodeW[i] + nodeW[j]) * 0.55f;
                        if (dist < minSep) rep *= 2.4f;
                        var fx = dx / dist * rep;
                        var fy = dy / dist * rep;
                        dispX[i] += fx; dispY[i] += fy;
                        dispX[j] -= fx; dispY[j] -= fy;
                    }
                }

                foreach (var e in graph.Edges)
                {
                    if (!idToIdx.TryGetValue(e.From, out var u) || !idToIdx.TryGetValue(e.To, out var v) || u == v) continue;
                    var dx = px[u] - px[v];
                    var dy = py[u] - py[v];
                    var dist = MathF.Sqrt(dx * dx + dy * dy);
                    if (dist < 0.01f) continue;
                    var att = (dist * dist) / k * 0.55f;
                    var fx = dx / dist * att;
                    var fy = dy / dist * att;
                    dispX[u] -= fx; dispY[u] -= fy;
                    dispX[v] += fx; dispY[v] += fy;
                }

                // Gentle gravity toward center to keep disconnected components tidy
                for (var i = 0; i < nCount; i++)
                {
                    dispX[i] += (cx - px[i]) * 0.06f;
                    dispY[i] += (cy - py[i]) * 0.06f;
                }

                var temp = MathF.Max(1.5f, (1f - (float)iter / iterations) * MathF.Min(areaW, areaH) * 0.14f);
                for (var i = 0; i < nCount; i++)
                {
                    var d = MathF.Sqrt(dispX[i] * dispX[i] + dispY[i] * dispY[i]);
                    if (d > 0.001f)
                    {
                        var step = MathF.Min(d, temp);
                        px[i] += dispX[i] / d * step;
                        py[i] += dispY[i] / d * step;
                    }
                    px[i] = Math.Clamp(px[i], areaLeft + nodeW[i] * 0.5f, areaRight - nodeW[i] * 0.5f);
                    py[i] = Math.Clamp(py[i], areaTop + nodeH[i] * 0.5f, areaBottom - nodeH[i] * 0.5f);
                }
            }

            // Normalize layout to fill available area nicely
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            for (var i = 0; i < nCount; i++)
            {
                minX = MathF.Min(minX, px[i] - nodeW[i] * 0.5f);
                maxX = MathF.Max(maxX, px[i] + nodeW[i] * 0.5f);
                minY = MathF.Min(minY, py[i] - nodeH[i] * 0.5f);
                maxY = MathF.Max(maxY, py[i] + nodeH[i] * 0.5f);
            }
            var spanX = MathF.Max(1f, maxX - minX);
            var spanY = MathF.Max(1f, maxY - minY);
            var scaleX = MathF.Min(1.25f, areaW / spanX);
            var scaleY = MathF.Min(1.25f, areaH / spanY);
            var scale = MathF.Min(scaleX, scaleY);
            var midX = (minX + maxX) * 0.5f;
            var midY = (minY + maxY) * 0.5f;
            for (var i = 0; i < nCount; i++)
            {
                px[i] = Math.Clamp(cx + (px[i] - midX) * scale, areaLeft + nodeW[i] * 0.5f, areaRight - nodeW[i] * 0.5f);
                py[i] = Math.Clamp(cy + (py[i] - midY) * scale, areaTop + nodeH[i] * 0.5f, areaBottom - nodeH[i] * 0.5f);
            }
        }

        // Detect opposing pairs for clean curved separation
        var directedPairs = new HashSet<(int, int)>();
        foreach (var e in graph.Edges)
            if (idToIdx.TryGetValue(e.From, out var u) && idToIdx.TryGetValue(e.To, out var v))
                directedPairs.Add((u, v));

        var maxWeight = Math.Max(1.0, graph.Edges.Select(e => e.Weight).DefaultIfEmpty(1.0).Max());

        // Draw edges & label badges
        foreach (var e in graph.Edges)
        {
            if (!idToIdx.TryGetValue(e.From, out var u) || !idToIdx.TryGetValue(e.To, out var v)) continue;
            var strokeW = (float)(1.5 + 2.0 * (e.Weight / maxWeight));
            var edgeColor = DiagramPalette.WithAlpha(p.Muted, (byte)(p.IsDark ? 210 : 195));

            if (u == v)
            {
                // Self-loop arc above node
                var loopRect = new SKRect(px[u] - 16f, py[u] - nodeH[u] * 0.5f - 24f, px[u] + 16f, py[u] - nodeH[u] * 0.5f + 6f);
                using var lp = new SKPaint { Color = edgeColor, Style = SKPaintStyle.Stroke, StrokeWidth = strokeW, IsAntialias = true };
                canvas.DrawArc(loopRect, 170f, 200f, false, lp);
                continue;
            }

            var p0 = new SKPoint(px[u], py[u]);
            var p1 = new SKPoint(px[v], py[v]);
            var dx = p1.X - p0.X;
            var dy = p1.Y - p0.Y;
            var dist = MathF.Max(1f, MathF.Sqrt(dx * dx + dy * dy));
            var nx = -dy / dist;
            var ny = dx / dist;

            var hasOpposite = directedPairs.Contains((v, u));
            var curveOffset = hasOpposite ? 24f : (e.Directed ? 10f : 0f);
            var ctrl = new SKPoint((p0.X + p1.X) * 0.5f + nx * curveOffset, (p0.Y + p1.Y) * 0.5f + ny * curveOffset);

            // Clip endpoints to node pill boundaries cleanly
            var startPt = IntersectRectBoundary(p0, ctrl, nodeW[u] * 0.5f + 2f, nodeH[u] * 0.5f + 2f);
            var endPt = IntersectRectBoundary(p1, ctrl, nodeW[v] * 0.5f + 3f, nodeH[v] * 0.5f + 3f);

            using var path = new SKPath();
            path.MoveTo(startPt);
            path.QuadTo(ctrl, endPt);
            using var ep = new SKPaint { Color = edgeColor, Style = SKPaintStyle.Stroke, StrokeWidth = strokeW, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
            canvas.DrawPath(path, ep);

            if (e.Directed)
            {
                var angle = MathF.Atan2(endPt.Y - ctrl.Y, endPt.X - ctrl.X);
                SkiaDiagramRaster.DrawArrowHead(canvas, endPt, angle, 7.5f, p.Accent);
            }
            if (e.Bidirectional)
            {
                var angleBack = MathF.Atan2(startPt.Y - ctrl.Y, startPt.X - ctrl.X);
                SkiaDiagramRaster.DrawArrowHead(canvas, startPt, angleBack, 7.5f, p.Accent);
            }

            if (!string.IsNullOrWhiteSpace(e.Label))
            {
                // Quadratic Bezier midpoint at t=0.5
                var mx = 0.25f * startPt.X + 0.5f * ctrl.X + 0.25f * endPt.X;
                var my = 0.25f * startPt.Y + 0.5f * ctrl.Y + 0.25f * endPt.Y;
                var shown = SkiaDiagramRaster.TruncateText(e.Label, 84f, 10f);
                var lwBadge = SkiaDiagramRaster.MeasureText(shown, 10f) + 12f;
                var badgeRect = new SKRect(mx - lwBadge * 0.5f, my - 9f, mx + lwBadge * 0.5f, my + 9f);
                SkiaDiagramRaster.DrawPill(canvas, badgeRect, p.Background, p.Border, 1f, 6f);
                SkiaDiagramRaster.DrawTextCentered(canvas, shown, mx, my, 10f, p.Muted);
            }
        }

        // Draw node pills on top
        for (var i = 0; i < nCount; i++)
        {
            var node = graph.Nodes[i];
            var accent = node.Color ?? (node.Group.Length > 0 && groupColorIdx.TryGetValue(node.Group, out var gIdx)
                ? p.SeriesColor(gIdx)
                : p.SeriesColor(i));
            var rect = new SKRect(px[i] - nodeW[i] * 0.5f, py[i] - nodeH[i] * 0.5f, px[i] + nodeW[i] * 0.5f, py[i] + nodeH[i] * 0.5f);
            var halo = SKRect.Inflate(rect, 2.5f, 2.5f);
            SkiaDiagramRaster.DrawPill(canvas, halo, DiagramPalette.WithAlpha(accent, 36), SKColors.Transparent, 0f, halo.Height * 0.5f);
            var fill = DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.25f : 0.14f);
            SkiaDiagramRaster.DrawPill(canvas, rect, fill, accent, 1.9f, rect.Height * 0.5f);
            SkiaDiagramRaster.DrawTextCentered(canvas, displayLabels[i], px[i], py[i], 12f, p.Text, bold: true);
        }

        // Optional group legend along bottom
        if (distinctGroups.Count >= 2)
        {
            var lx = 22f;
            var ly = h - 16f;
            for (var i = 0; i < distinctGroups.Count; i++)
            {
                var g = distinctGroups[i];
                var col = p.SeriesColor(i);
                var itemW = 14f + SkiaDiagramRaster.MeasureText(g, 10.5f) + 14f;
                if (lx + itemW > w - 16f) break;
                using var dot = new SKPaint { Color = col, Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawCircle(lx + 4f, ly, 4f, dot);
                SkiaDiagramRaster.DrawTextAligned(canvas, g, lx + 12f, ly, 10.5f, p.Muted, SKTextAlign.Left);
                lx += itemW;
            }
        }
    }

    private static SKPoint IntersectRectBoundary(SKPoint center, SKPoint target, float halfW, float halfH)
    {
        var dx = target.X - center.X;
        var dy = target.Y - center.Y;
        if (MathF.Abs(dx) < 1e-4f && MathF.Abs(dy) < 1e-4f) return center;
        var tx = MathF.Abs(dx) > 1e-4f ? halfW / MathF.Abs(dx) : float.MaxValue;
        var ty = MathF.Abs(dy) > 1e-4f ? halfH / MathF.Abs(dy) : float.MaxValue;
        var t = MathF.Min(1f, MathF.Min(tx, ty));
        return new SKPoint(center.X + dx * t, center.Y + dy * t);
    }

    // ═════════════════════════ 2. DECISION TREE / DECISION MAP ═════════════════════════

    internal enum DecisionKind { Decision, Action, Outcome }

    internal sealed class DecisionNode(string label, DecisionKind kind, string edgeLabel = "")
    {
        internal string Label { get; set; } = label;
        internal DecisionKind Kind { get; set; } = kind;
        internal string EdgeLabel { get; set; } = edgeLabel;
        internal List<DecisionNode> Children { get; } = [];
    }

    internal sealed record DecisionDoc(string? Title, DecisionNode Root);

    internal static bool TryRenderDecision(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParseDecision(source, out var doc, out error) || doc is null) return false;

        try
        {
            var layout = ComputeDecisionLayout(doc);
            raster = SkiaDiagramRaster.Render(layout.LogicalW, layout.LogicalH, availableColumns, cell, isDark, "DECISION",
                (canvas, palette, w, h) => DrawDecisionTree(canvas, palette, w, h, doc, layout));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            raster = null;
        }
        if (raster is null) { error = "决策树位图栅格化失败"; return false; }
        return true;
    }

    internal static bool TryRenderDecisionText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseDecision(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);

        void Emit(DecisionNode node, string prefix, bool isRoot, bool isLast)
        {
            var shape = node.Kind switch
            {
                DecisionKind.Decision => "◇ " + node.Label,
                DecisionKind.Outcome => "(" + node.Label + ")",
                _ => "[" + node.Label + "]"
            };
            var edge = string.IsNullOrWhiteSpace(node.EdgeLabel) ? "" : $"<{node.EdgeLabel}> ";
            rows.Add(isRoot
                ? TerminalText.Clip("  " + shape, width)
                : TerminalText.Clip(prefix + (isLast ? "└── " : "├── ") + edge + shape, width));
            var nextPrefix = isRoot ? "  " : prefix + (isLast ? "    " : "│   ");
            for (var i = 0; i < node.Children.Count; i++)
                Emit(node.Children[i], nextPrefix, false, i == node.Children.Count - 1);
        }

        Emit(doc.Root, "", true, true);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryParseDecision(string source, out DecisionDoc? doc, out string error)
    {
        doc = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "决策树内容为空或超出限制";
            return false;
        }
        var trimmed = source.Trim();
        if (trimmed.StartsWith('{'))
            return TryParseDecisionJson(trimmed, out doc, out error);

        var rawLines = trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        string? title = null;
        var roots = new List<DecisionNode>();
        var stack = new Stack<(int Indent, DecisionNode Node)>();
        var nodeCount = 0;

        foreach (var rawLine in rawLines)
        {
            var expanded = rawLine.Replace("\t", "  ", StringComparison.Ordinal).TrimEnd();
            var line = expanded.TrimStart();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (nodeCount == 0 && (line.StartsWith("title:", StringComparison.OrdinalIgnoreCase) ||
                                   line.StartsWith("title ", StringComparison.OrdinalIgnoreCase)))
            {
                title = line[6..].Trim().Trim('"', '\'');
                continue;
            }

            var indent = expanded.Length - line.Length;
            // Strip optional list bullet
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = line[2..].TrimStart();

            // Extract optional branch edge label: [Yes] ..., |Yes| ..., Yes -> ...
            var edgeLabel = "";
            if (line.StartsWith('['))
            {
                var close = line.IndexOf(']');
                if (close > 1 && close < line.Length - 1)
                {
                    var after = line[(close + 1)..].TrimStart();
                    if (after.Length > 0)
                    {
                        edgeLabel = line[1..close].Trim();
                        line = after;
                        if (line.StartsWith("->", StringComparison.Ordinal)) line = line[2..].TrimStart();
                        else if (line.StartsWith(':')) line = line[1..].TrimStart();
                    }
                }
            }
            else if (line.StartsWith('|'))
            {
                var close = line.IndexOf('|', 1);
                if (close > 1 && close < line.Length - 1)
                {
                    edgeLabel = line[1..close].Trim();
                    line = line[(close + 1)..].TrimStart();
                }
            }
            else if (stack.Count > 0)
            {
                var arrow = line.IndexOf("->", StringComparison.Ordinal);
                if (arrow > 0 && arrow < 24 && !line[..arrow].Contains('?'))
                {
                    edgeLabel = line[..arrow].Trim().Trim(':');
                    line = line[(arrow + 2)..].TrimStart();
                }
            }

            var (label, kind) = ClassifyDecisionNode(line);
            if (label.Length == 0) continue;
            nodeCount++;
            if (nodeCount > 64) { error = "决策树节点数超出上限"; return false; }

            var node = new DecisionNode(label, kind, edgeLabel);
            while (stack.Count > 0 && stack.Peek().Indent >= indent) stack.Pop();
            if (stack.Count == 0) roots.Add(node);
            else stack.Peek().Node.Children.Add(node);
            stack.Push((indent, node));
        }

        if (roots.Count == 0)
        {
            error = "未解析到决策树节点";
            return false;
        }

        DecisionNode root;
        if (roots.Count == 1) root = roots[0];
        else
        {
            root = new DecisionNode(string.IsNullOrWhiteSpace(title) ? "决策起点" : title, DecisionKind.Decision);
            root.Children.AddRange(roots);
        }

        doc = new(title, root);
        return true;
    }

    private static (string Label, DecisionKind Kind) ClassifyDecisionNode(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("? ", StringComparison.Ordinal) || s.StartsWith("？", StringComparison.Ordinal))
            return (s[1..].Trim(), DecisionKind.Decision);
        if (s.StartsWith('{') && s.EndsWith('}') && s.Length > 2)
            return (s[1..^1].Trim(), DecisionKind.Decision);
        if (s.StartsWith("((", StringComparison.Ordinal) && s.EndsWith("))", StringComparison.Ordinal) && s.Length > 4)
            return (s[2..^2].Trim(), DecisionKind.Outcome);
        if (s.StartsWith('(') && s.EndsWith(')') && s.Length > 2)
            return (s[1..^1].Trim(), DecisionKind.Outcome);
        if (s.StartsWith("! ", StringComparison.Ordinal))
            return (s[2..].Trim(), DecisionKind.Outcome);
        if (s.StartsWith("outcome:", StringComparison.OrdinalIgnoreCase))
            return (s[8..].Trim(), DecisionKind.Outcome);
        if (s.StartsWith('[') && s.EndsWith(']') && s.Length > 2)
            return (s[1..^1].Trim(), DecisionKind.Action);
        if (s.EndsWith('?') || s.EndsWith('？'))
            return (s, DecisionKind.Decision);
        return (s, DecisionKind.Action);
    }

    private static bool TryParseDecisionJson(string json, out DecisionDoc? doc, out string error)
    {
        doc = null;
        error = "";
        try
        {
            using var jdoc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = jdoc.RootElement;
            var title = TryGetString(root, "title");
            var nodeEl = TryGetProp(root, "root", out var rEl) ? rEl : root;
            var parsed = ParseDecisionJsonNode(nodeEl, 0);
            if (parsed is null) { error = "决策树 JSON 缺少有效节点"; return false; }
            doc = new(title, parsed);
            return true;
        }
        catch (JsonException ex)
        {
            error = "决策树 JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static DecisionNode? ParseDecisionJsonNode(JsonElement el, int depth)
    {
        if (depth > 12 || el.ValueKind != JsonValueKind.Object) return null;
        var label = TryGetString(el, "label") ?? TryGetString(el, "name") ?? TryGetString(el, "text") ?? "";
        if (label.Length == 0) return null;
        var edge = TryGetString(el, "edge") ?? TryGetString(el, "branch") ?? "";
        var kindStr = (TryGetString(el, "kind") ?? TryGetString(el, "type") ?? "").ToLowerInvariant();
        var kind = kindStr switch
        {
            "decision" or "condition" or "diamond" => DecisionKind.Decision,
            "outcome" or "result" or "leaf" or "end" => DecisionKind.Outcome,
            "action" or "step" or "process" => DecisionKind.Action,
            _ => (label.EndsWith('?') || label.EndsWith('？')) ? DecisionKind.Decision : DecisionKind.Action
        };
        var node = new DecisionNode(label, kind, edge);
        if (TryGetProp(el, "children", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in chEl.EnumerateArray())
            {
                var cn = ParseDecisionJsonNode(c, depth + 1);
                if (cn is not null) node.Children.Add(cn);
            }
        }
        return node;
    }

    private sealed class PlacedDecision
    {
        public required DecisionNode Node { get; init; }
        public float X { get; set; }
        public float Y { get; set; }
        public float W { get; init; }
        public float H { get; init; }
        public float SubtreeW { get; set; }
        public string ShownLabel { get; init; } = "";
        public List<PlacedDecision> Children { get; } = [];
    }

    private sealed record DecisionLayout(PlacedDecision Root, int LogicalW, int LogicalH, float OffsetX, float OffsetY);

    private static DecisionLayout ComputeDecisionLayout(DecisionDoc doc)
    {
        const float hGap = 24f;
        const float vGap = 46f;

        PlacedDecision Build(DecisionNode n)
        {
            var isDiamond = n.Kind == DecisionKind.Decision;
            var maxTxt = isDiamond ? 128f : 148f;
            var shown = SkiaDiagramRaster.TruncateText(n.Label, maxTxt, 11.5f, bold: isDiamond);
            var tw = SkiaDiagramRaster.MeasureText(shown, 11.5f, bold: isDiamond);
            var w = isDiamond ? Math.Clamp(tw + 44f, 88f, 180f) : Math.Clamp(tw + 28f, 70f, 172f);
            var h = isDiamond ? 48f : 32f;

            var p = new PlacedDecision { Node = n, W = w, H = h, ShownLabel = shown };
            foreach (var c in n.Children) p.Children.Add(Build(c));
            return p;
        }

        var root = Build(doc.Root);

        float MeasureW(PlacedDecision n)
        {
            if (n.Children.Count == 0) { n.SubtreeW = n.W; return n.W; }
            var sum = 0f;
            for (var i = 0; i < n.Children.Count; i++)
            {
                if (i > 0) sum += hGap;
                sum += MeasureW(n.Children[i]);
            }
            n.SubtreeW = MathF.Max(n.W, sum);
            return n.SubtreeW;
        }
        MeasureW(root);

        void Place(PlacedDecision n, float centerX, float topY)
        {
            n.X = centerX - n.W * 0.5f;
            n.Y = topY;
            if (n.Children.Count == 0) return;
            var totalChildW = n.Children.Sum(c => c.SubtreeW) + (n.Children.Count - 1) * hGap;
            var cx = centerX - totalChildW * 0.5f;
            var nextY = topY + n.H + vGap;
            foreach (var c in n.Children)
            {
                Place(c, cx + c.SubtreeW * 0.5f, nextY);
                cx += c.SubtreeW + hGap;
            }
        }
        Place(root, 0f, 0f);

        float minX = float.MaxValue, maxX = float.MinValue, maxY = 0f;
        void Bounds(PlacedDecision n)
        {
            minX = MathF.Min(minX, n.X);
            maxX = MathF.Max(maxX, n.X + n.W);
            maxY = MathF.Max(maxY, n.Y + n.H);
            foreach (var c in n.Children) Bounds(c);
        }
        Bounds(root);

        var marginTop = string.IsNullOrWhiteSpace(doc.Title) ? 22f : 50f;
        var contentW = maxX - minX;
        var logicalW = Math.Clamp((int)MathF.Ceiling(contentW + 52f), 420, 1200);
        var logicalH = Math.Clamp((int)MathF.Ceiling(maxY + marginTop + 26f), 200, 860);
        var offsetX = (logicalW - contentW) * 0.5f - minX;
        return new(root, logicalW, logicalH, offsetX, marginTop);
    }

    private static void DrawDecisionTree(SKCanvas canvas, DiagramPalette p, float w, float h,
        DecisionDoc doc, DecisionLayout layout)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, doc.Title, out _);

        void DrawEdges(PlacedDecision parent)
        {
            var sx = layout.OffsetX + parent.X + parent.W * 0.5f;
            var sy = layout.OffsetY + parent.Y + parent.H;
            foreach (var child in parent.Children)
            {
                var ex = layout.OffsetX + child.X + child.W * 0.5f;
                var ey = layout.OffsetY + child.Y - 2f;
                var midY = (sy + ey) * 0.5f;

                var edgeTint = ClassifyBranchColor(p, child.Node.EdgeLabel);
                using var path = new SKPath();
                path.MoveTo(sx, sy);
                path.CubicTo(sx, midY, ex, midY, ex, ey);
                using var ep = new SKPaint
                {
                    Color = DiagramPalette.WithAlpha(edgeTint, 215),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.9f,
                    IsAntialias = true
                };
                canvas.DrawPath(path, ep);
                SkiaDiagramRaster.DrawArrowHead(canvas, new SKPoint(ex, ey), MathF.PI * 0.5f, 6.5f, edgeTint);

                if (!string.IsNullOrWhiteSpace(child.Node.EdgeLabel))
                {
                    var lx = (sx + ex) * 0.5f;
                    var ly = midY;
                    var lbl = SkiaDiagramRaster.TruncateText(child.Node.EdgeLabel, 74f, 10f, bold: true);
                    var bw = SkiaDiagramRaster.MeasureText(lbl, 10f, bold: true) + 12f;
                    var bRect = new SKRect(lx - bw * 0.5f, ly - 9f, lx + bw * 0.5f, ly + 9f);
                    var bFill = DiagramPalette.Blend(edgeTint, p.Background, p.IsDark ? 0.25f : 0.14f);
                    SkiaDiagramRaster.DrawPill(canvas, bRect, bFill, edgeTint, 1.2f, 9f);
                    SkiaDiagramRaster.DrawTextCentered(canvas, lbl, lx, ly, 10f, p.Text, bold: true);
                }

                DrawEdges(child);
            }
        }

        void DrawNodes(PlacedDecision n)
        {
            var rect = new SKRect(layout.OffsetX + n.X, layout.OffsetY + n.Y,
                layout.OffsetX + n.X + n.W, layout.OffsetY + n.Y + n.H);

            if (n.Node.Kind == DecisionKind.Decision)
            {
                using var diamond = new SKPath();
                diamond.MoveTo(rect.MidX, rect.Top);
                diamond.LineTo(rect.Right, rect.MidY);
                diamond.LineTo(rect.MidX, rect.Bottom);
                diamond.LineTo(rect.Left, rect.MidY);
                diamond.Close();

                var fill = DiagramPalette.Blend(p.Warning, p.Surface, p.IsDark ? 0.22f : 0.14f);
                using var fp = new SKPaint { Color = fill, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var sp = new SKPaint { Color = p.Warning, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, StrokeJoin = SKStrokeJoin.Round, IsAntialias = true };
                canvas.DrawPath(diamond, fp);
                canvas.DrawPath(diamond, sp);
                SkiaDiagramRaster.DrawTextCentered(canvas, n.ShownLabel, rect.MidX, rect.MidY, 11.5f, p.Text, bold: true);
            }
            else if (n.Node.Kind == DecisionKind.Outcome)
            {
                var accent = ClassifyOutcomeColor(p, n.Node.Label);
                var fill = DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.28f : 0.16f);
                SkiaDiagramRaster.DrawPill(canvas, rect, fill, accent, 2f, rect.Height * 0.5f);
                SkiaDiagramRaster.DrawTextCentered(canvas, n.ShownLabel, rect.MidX, rect.MidY, 11.5f, p.Text, bold: true);
            }
            else
            {
                var fill = DiagramPalette.Blend(p.Accent, p.Surface, p.IsDark ? 0.18f : 0.10f);
                SkiaDiagramRaster.DrawPill(canvas, rect, fill, p.Accent, 1.7f, 7f);
                SkiaDiagramRaster.DrawTextCentered(canvas, n.ShownLabel, rect.MidX, rect.MidY, 11.5f, p.Text, bold: false);
            }

            foreach (var c in n.Children) DrawNodes(c);
        }

        DrawEdges(layout.Root);
        DrawNodes(layout.Root);
    }

    private static SKColor ClassifyBranchColor(DiagramPalette p, string edge)
    {
        var low = edge.Trim().ToLowerInvariant();
        if (low is "yes" or "y" or "true" or "ok" or "pass" or "是" or "通过" or "同意") return p.Success;
        if (low is "no" or "n" or "false" or "fail" or "否" or "失败" or "拒绝") return p.Danger;
        return p.Accent;
    }

    private static SKColor ClassifyOutcomeColor(DiagramPalette p, string label)
    {
        var low = label.ToLowerInvariant();
        if (low.Contains("approve") || low.Contains("pass") || low.Contains("success") || low.Contains("accept") ||
            low.Contains("healthy") || low.Contains("批准") || low.Contains("通过") || low.Contains("成功") || low.Contains("发布"))
            return p.Success;
        if (low.Contains("reject") || low.Contains("fail") || low.Contains("block") || low.Contains("deny") ||
            low.Contains("abort") || low.Contains("阻断") || low.Contains("失败") || low.Contains("拒绝") || low.Contains("回滚"))
            return p.Danger;
        return p.SeriesColor(4); // Violet
    }

    // ═════════════════════════ 3. VENN DIAGRAM (2-SET & 3-SET) ═════════════════════════

    internal sealed record VennSet(string Id, string Label, string? TotalLabel);

    internal sealed record VennDoc(string? Title, List<VennSet> Sets, Dictionary<string, string> Regions);

    internal static bool TryRenderVenn(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParseVenn(source, out var doc, out error) || doc is null) return false;

        var (lw, lh) = doc.Sets.Count == 2 ? (580, 320) : (600, 380);
        raster = SkiaDiagramRaster.Render(lw, lh, availableColumns, cell, isDark, "VENN",
            (canvas, palette, w, h) => DrawVenn(canvas, palette, w, h, doc));
        if (raster is null) { error = "韦恩图位图栅格化失败"; return false; }
        return true;
    }

    internal static bool TryRenderVennText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseVenn(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);
        foreach (var s in doc.Sets)
            rows.Add($"  ● {s.Label}{(s.TotalLabel is not null ? $" ({s.TotalLabel})" : "")}");
        foreach (var (key, val) in doc.Regions)
            rows.Add($"    {key.Replace("|", " ∩ ", StringComparison.Ordinal)}: {val}");
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryParseVenn(string source, out VennDoc? doc, out string error)
    {
        doc = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "韦恩图内容为空或超出限制";
            return false;
        }
        var trimmed = source.Trim();
        if (trimmed.StartsWith('{'))
            return TryParseVennJson(trimmed, out doc, out error);

        string? title = null;
        var setOrder = new List<string>();
        var setLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var setTotals = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var regions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string EnsureSet(string key, string? label = null)
        {
            var existing = setOrder.FirstOrDefault(s => s.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(label)) setLabels[existing] = label;
                return existing;
            }
            setOrder.Add(key);
            setLabels[key] = string.IsNullOrWhiteSpace(label) ? key : label;
            return key;
        }

        foreach (var raw in trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (line.StartsWith("title:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim().Trim('"', '\'');
                continue;
            }

            var sep = line.IndexOf(':');
            if (sep <= 0) sep = line.IndexOf('=');
            if (sep <= 0) continue;

            var lhs = line[..sep].Trim().Trim('"', '\'');
            var rhs = line[(sep + 1)..].Trim().Trim('"', '\'');
            if (lhs.Length == 0 || rhs.Length == 0) continue;

            var parts = SplitSetExpr(lhs);
            if (parts.Length == 1)
            {
                // Support "A: Frontend = 24" or "A: 10"
                var eq = rhs.IndexOf('=');
                if (eq > 0)
                {
                    var lbl = rhs[..eq].Trim().Trim('"', '\'');
                    var val = rhs[(eq + 1)..].Trim();
                    var id = EnsureSet(parts[0], lbl);
                    setTotals[id] = val;
                    regions[id] = val;
                }
                else
                {
                    var id = EnsureSet(parts[0]);
                    regions[id] = rhs;
                }
            }
            else if (parts.Length is 2 or 3)
            {
                var normIds = parts.Select(p => EnsureSet(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var key = MakeRegionKey(normIds, setOrder);
                regions[key] = rhs;
            }
        }

        if (setOrder.Count is < 2 or > 3)
        {
            error = "韦恩图需要 2 个或 3 个集合";
            return false;
        }

        var sets = setOrder.Select(id => new VennSet(id, setLabels[id], setTotals.GetValueOrDefault(id))).ToList();
        doc = new(title, sets, regions);
        return true;
    }

    private static bool TryParseVennJson(string json, out VennDoc? doc, out string error)
    {
        doc = null;
        error = "";
        try
        {
            using var jdoc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = jdoc.RootElement;
            var title = TryGetString(root, "title");
            var sets = new List<VennSet>();
            var setOrder = new List<string>();
            var regions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (TryGetProp(root, "sets", out var setsEl) && setsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in setsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var id = item.GetString() ?? "";
                        if (id.Length == 0) continue;
                        setOrder.Add(id);
                        sets.Add(new(id, id, null));
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var id = TryGetString(item, "id") ?? TryGetString(item, "label") ?? TryGetString(item, "name") ?? "";
                        if (id.Length == 0) continue;
                        var label = TryGetString(item, "label") ?? TryGetString(item, "name") ?? id;
                        string? sizeStr = TryGetProp(item, "size", out var sz) || TryGetProp(item, "value", out sz)
                            ? (sz.ValueKind == JsonValueKind.String ? sz.GetString() : sz.ToString()) : null;
                        setOrder.Add(id);
                        sets.Add(new(id, label, sizeStr));
                        if (!string.IsNullOrWhiteSpace(sizeStr)) regions[id] = sizeStr;
                    }
                }
            }

            if (TryGetProp(root, "intersections", out var interEl) && interEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in interEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetProp(item, "sets", out var sArr) || sArr.ValueKind != JsonValueKind.Array) continue;
                    var ids = sArr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList();
                    var val = TryGetProp(item, "label", out var vEl) || TryGetProp(item, "value", out vEl) || TryGetProp(item, "size", out vEl)
                        ? (vEl.ValueKind == JsonValueKind.String ? vEl.GetString() ?? "" : vEl.ToString()) : "";
                    if (ids.Count > 0 && val.Length > 0)
                        regions[MakeRegionKey(ids, setOrder)] = val;
                }
            }

            if (sets.Count is < 2 or > 3) { error = "JSON 韦恩图需要 2 个或 3 个集合"; return false; }
            doc = new(title, sets, regions);
            return true;
        }
        catch (JsonException ex)
        {
            error = "韦恩图 JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static string[] SplitSetExpr(string expr) =>
        expr.Split(['&', '∩', '+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string MakeRegionKey(List<string> ids, List<string> order)
    {
        var ordered = ids.OrderBy(id =>
        {
            var idx = order.FindIndex(s => s.Equals(id, StringComparison.OrdinalIgnoreCase));
            return idx < 0 ? 999 : idx;
        }).ToList();
        return string.Join('|', ordered);
    }

    private static void DrawVenn(SKCanvas canvas, DiagramPalette p, float w, float h, VennDoc doc)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, doc.Title, out var contentTop);
        var cx = w * 0.5f;
        var availH = h - contentTop - 16f;
        var fillAlpha = (byte)(p.IsDark ? 96 : 82);

        string? Region(params int[] indices)
        {
            var ids = indices.Select(i => doc.Sets[i].Id).ToList();
            var key = MakeRegionKey(ids, doc.Sets.Select(s => s.Id).ToList());
            return doc.Regions.TryGetValue(key, out var val) ? val : null;
        }

        void DrawRegionBadge(string? text, float x, float y, bool emphasize = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var shown = SkiaDiagramRaster.TruncateText(text, 92f, emphasize ? 13f : 12f, bold: true);
            var tw = SkiaDiagramRaster.MeasureText(shown, emphasize ? 13f : 12f, bold: true);
            var pad = emphasize ? 14f : 12f;
            var bh = emphasize ? 24f : 22f;
            var rect = new SKRect(x - tw * 0.5f - pad * 0.5f, y - bh * 0.5f, x + tw * 0.5f + pad * 0.5f, y + bh * 0.5f);
            SkiaDiagramRaster.DrawPill(canvas, rect, DiagramPalette.WithAlpha(p.Background, 190),
                DiagramPalette.WithAlpha(p.Border, 140), 1f, bh * 0.5f);
            SkiaDiagramRaster.DrawTextCentered(canvas, shown, x, y, emphasize ? 13f : 12f, p.Text, bold: true);
        }

        if (doc.Sets.Count == 2)
        {
            var r = MathF.Min(availH * 0.39f, w * 0.24f);
            var d = r * 0.56f;
            var cy = contentTop + availH * 0.54f;
            var c0 = new SKPoint(cx - d, cy);
            var c1 = new SKPoint(cx + d, cy);
            var col0 = p.SeriesColor(0);
            var col1 = p.SeriesColor(3);

            DrawVennCircle(canvas, c0, r, col0, fillAlpha);
            DrawVennCircle(canvas, c1, r, col1, fillAlpha);

            // Set headers
            DrawVennSetLabel(canvas, p, doc.Sets[0], col0, c0.X - r * 0.28f, cy - r - 18f);
            DrawVennSetLabel(canvas, p, doc.Sets[1], col1, c1.X + r * 0.28f, cy - r - 18f);

            // 3 regions
            DrawRegionBadge(Region(0), c0.X - r * 0.36f, cy);
            DrawRegionBadge(Region(1), c1.X + r * 0.36f, cy);
            DrawRegionBadge(Region(0, 1), cx, cy, emphasize: true);
        }
        else
        {
            var r = MathF.Min(availH * 0.275f, w * 0.18f);
            var d = r * 0.58f;
            var cy = contentTop + availH * 0.46f;
            var cA = new SKPoint(cx - d * 0.866f, cy - d * 0.50f);
            var cB = new SKPoint(cx + d * 0.866f, cy - d * 0.50f);
            var cC = new SKPoint(cx, cy + d * 0.96f);

            var colA = p.SeriesColor(0);
            var colB = p.SeriesColor(1);
            var colC = p.SeriesColor(3);

            DrawVennCircle(canvas, cA, r, colA, fillAlpha);
            DrawVennCircle(canvas, cB, r, colB, fillAlpha);
            DrawVennCircle(canvas, cC, r, colC, fillAlpha);

            // Outer set titles
            DrawVennSetLabel(canvas, p, doc.Sets[0], colA, cA.X - r * 1.02f, cA.Y - r * 0.68f);
            DrawVennSetLabel(canvas, p, doc.Sets[1], colB, cB.X + r * 1.02f, cB.Y - r * 0.68f);
            DrawVennSetLabel(canvas, p, doc.Sets[2], colC, cC.X, cC.Y + r + 18f);

            // All 7 mathematically distinct region centroids
            DrawRegionBadge(Region(0), cA.X - r * 0.44f, cA.Y - r * 0.24f);
            DrawRegionBadge(Region(1), cB.X + r * 0.44f, cB.Y - r * 0.24f);
            DrawRegionBadge(Region(2), cC.X, cC.Y + r * 0.48f);

            DrawRegionBadge(Region(0, 1), cx, cA.Y - r * 0.36f);
            DrawRegionBadge(Region(0, 2), (cA.X + cC.X) * 0.5f - r * 0.24f, (cA.Y + cC.Y) * 0.5f + r * 0.14f);
            DrawRegionBadge(Region(1, 2), (cB.X + cC.X) * 0.5f + r * 0.24f, (cB.Y + cC.Y) * 0.5f + r * 0.14f);

            var triCx = (cA.X + cB.X + cC.X) / 3f;
            var triCy = (cA.Y + cB.Y + cC.Y) / 3f;
            DrawRegionBadge(Region(0, 1, 2), triCx, triCy, emphasize: true);
        }
    }

    private static void DrawVennCircle(SKCanvas canvas, SKPoint c, float r, SKColor color, byte alpha)
    {
        using var fill = new SKPaint { Color = DiagramPalette.WithAlpha(color, alpha), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var stroke = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, IsAntialias = true };
        canvas.DrawCircle(c, r, fill);
        canvas.DrawCircle(c, r, stroke);
    }

    private static void DrawVennSetLabel(SKCanvas canvas, DiagramPalette p, VennSet set, SKColor color, float x, float y)
    {
        var text = string.IsNullOrWhiteSpace(set.TotalLabel) ? set.Label : $"{set.Label} ({set.TotalLabel})";
        var shown = SkiaDiagramRaster.TruncateText(text, 136f, 12f, bold: true);
        var tw = SkiaDiagramRaster.MeasureText(shown, 12f, bold: true);
        var rect = new SKRect(x - tw * 0.5f - 10f, y - 11f, x + tw * 0.5f + 10f, y + 11f);
        var fill = DiagramPalette.Blend(color, p.Surface, p.IsDark ? 0.25f : 0.14f);
        SkiaDiagramRaster.DrawPill(canvas, rect, fill, color, 1.5f, 11f);
        SkiaDiagramRaster.DrawTextCentered(canvas, shown, x, y, 12f, p.Text, bold: true);
    }

    // ═════════════════════════ 4. UPSET SET-INTERSECTION PLOT ═════════════════════════

    internal sealed record UpSetSet(string Name, double Size);

    internal sealed record UpSetIntersection(HashSet<int> Members, double Size);

    internal sealed record UpSetDoc(string? Title, List<UpSetSet> Sets, List<UpSetIntersection> Intersections);

    internal static bool TryRenderUpSet(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParseUpSet(source, out var doc, out error) || doc is null) return false;

        var lw = Math.Clamp(260 + doc.Intersections.Count * 42, 540, 920);
        var lh = Math.Clamp(200 + doc.Sets.Count * 28, 300, 520);
        raster = SkiaDiagramRaster.Render(lw, lh, availableColumns, cell, isDark, "UPSET",
            (canvas, palette, w, h) => DrawUpSet(canvas, palette, w, h, doc));
        if (raster is null) { error = "UpSet 图位图栅格化失败"; return false; }
        return true;
    }

    internal static bool TryRenderUpSetText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseUpSet(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);
        var maxSz = Math.Max(1e-9, doc.Intersections.Max(i => i.Size));
        foreach (var inter in doc.Intersections)
        {
            var names = string.Join(" ∩ ", inter.Members.OrderBy(i => i).Select(i => doc.Sets[i].Name));
            var barLen = Math.Max(1, (int)Math.Round(inter.Size / maxSz * 16));
            rows.Add($"  {names} │ {new string('█', barLen)} {inter.Size:0.##}");
        }
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryParseUpSet(string source, out UpSetDoc? doc, out string error)
    {
        doc = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "UpSet 图内容为空或超出限制";
            return false;
        }
        var trimmed = source.Trim();
        if (trimmed.StartsWith('{'))
            return TryParseUpSetJson(trimmed, out doc, out error);

        string? title = null;
        var sortMode = "desc";
        var setNames = new List<string>();
        var explicitSizes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var rawIntersections = new List<(string[] Names, double Size)>();

        int EnsureSet(string name)
        {
            var idx = setNames.FindIndex(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) return idx;
            setNames.Add(name);
            return setNames.Count - 1;
        }

        foreach (var raw in trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (line.StartsWith("title:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim().Trim('"', '\'');
                continue;
            }
            if (line.StartsWith("sort:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("sort=", StringComparison.OrdinalIgnoreCase))
            {
                sortMode = line[5..].Trim().ToLowerInvariant();
                continue;
            }
            if (line.StartsWith("sets:", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line[5..].Trim().Trim('[', ']');
                foreach (var item in rest.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = item.IndexOfAny(['=', ':']);
                    if (eq > 0 && double.TryParse(item[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sz))
                    {
                        var nm = item[..eq].Trim().Trim('"', '\'');
                        EnsureSet(nm);
                        explicitSizes[nm] = sz;
                    }
                    else
                    {
                        EnsureSet(item.Trim('"', '\''));
                    }
                }
                continue;
            }

            var colon = line.LastIndexOf(':');
            if (colon <= 0) continue;
            var lhs = line[..colon].Trim();
            var rhs = line[(colon + 1)..].Trim();
            if (!double.TryParse(rhs, NumberStyles.Float, CultureInfo.InvariantCulture, out var count) || count < 0)
                continue;
            var members = SplitSetExpr(lhs).Select(s => s.Trim('"', '\'')).Where(s => s.Length > 0).ToArray();
            if (members.Length == 0) continue;
            foreach (var m in members) EnsureSet(m);
            rawIntersections.Add((members, count));
        }

        return FinalizeUpSet(title, sortMode, setNames, explicitSizes, rawIntersections, out doc, out error);
    }

    private static bool TryParseUpSetJson(string json, out UpSetDoc? doc, out string error)
    {
        doc = null;
        error = "";
        try
        {
            using var jdoc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = jdoc.RootElement;
            var title = TryGetString(root, "title");
            var sortMode = (TryGetString(root, "sort") ?? "desc").ToLowerInvariant();
            var setNames = new List<string>();
            var explicitSizes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var rawIntersections = new List<(string[] Names, double Size)>();

            void EnsureSet(string name)
            {
                if (!setNames.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase))) setNames.Add(name);
            }

            if (TryGetProp(root, "sets", out var setsEl))
            {
                if (setsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in setsEl.EnumerateObject())
                    {
                        EnsureSet(prop.Name);
                        if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var sz))
                            explicitSizes[prop.Name] = sz;
                    }
                }
                else if (setsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in setsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) EnsureSet(item.GetString() ?? "");
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            var nm = TryGetString(item, "name") ?? TryGetString(item, "label") ?? "";
                            if (nm.Length == 0) continue;
                            EnsureSet(nm);
                            if (TryGetDouble(item, "size", out var sz)) explicitSizes[nm] = sz;
                        }
                    }
                }
            }

            if (TryGetProp(root, "intersections", out var interEl) && interEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in interEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!TryGetProp(item, "sets", out var sArr) || sArr.ValueKind != JsonValueKind.Array) continue;
                    var names = sArr.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToArray();
                    var okSize = TryGetDouble(item, "size", out var sz) || TryGetDouble(item, "count", out sz) || TryGetDouble(item, "value", out sz);
                    if (names.Length > 0 && okSize && sz >= 0)
                    {
                        foreach (var nm in names) EnsureSet(nm);
                        rawIntersections.Add((names, sz));
                    }
                }
            }

            return FinalizeUpSet(title, sortMode, setNames, explicitSizes, rawIntersections, out doc, out error);
        }
        catch (JsonException ex)
        {
            error = "UpSet JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static bool FinalizeUpSet(string? title, string sortMode, List<string> setNames,
        Dictionary<string, double> explicitSizes, List<(string[] Names, double Size)> rawIntersections,
        out UpSetDoc? doc, out string error)
    {
        doc = null;
        error = "";
        if (setNames.Count < 2 || rawIntersections.Count == 0)
        {
            error = "UpSet 图至少需要 2 个集合和 1 条交集数据";
            return false;
        }
        if (setNames.Count > 10) setNames = setNames.Take(10).ToList();

        var intersections = new List<UpSetIntersection>();
        var derivedTotals = new double[setNames.Count];
        foreach (var (names, size) in rawIntersections)
        {
            var members = new HashSet<int>();
            foreach (var nm in names)
            {
                var idx = setNames.FindIndex(s => s.Equals(nm, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    members.Add(idx);
                    derivedTotals[idx] += size;
                }
            }
            if (members.Count > 0) intersections.Add(new(members, size));
        }

        if (intersections.Count == 0)
        {
            error = "UpSet 未解析到有效交集";
            return false;
        }

        if (sortMode == "desc") intersections = intersections.OrderByDescending(i => i.Size).ToList();
        else if (sortMode == "asc") intersections = intersections.OrderBy(i => i.Size).ToList();
        if (intersections.Count > 18) intersections = intersections.Take(18).ToList();

        var sets = new List<UpSetSet>();
        for (var i = 0; i < setNames.Count; i++)
        {
            var sz = explicitSizes.TryGetValue(setNames[i], out var exp) ? exp : derivedTotals[i];
            sets.Add(new(setNames[i], Math.Max(0, sz)));
        }

        doc = new(title, sets, intersections);
        return true;
    }

    private static void DrawUpSet(SKCanvas canvas, DiagramPalette p, float w, float h, UpSetDoc doc)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, doc.Title, out var contentTop);

        var setCount = doc.Sets.Count;
        var colCount = doc.Intersections.Count;

        var maxNameW = doc.Sets.Max(s => SkiaDiagramRaster.MeasureText(s.Name, 11.5f, bold: true));
        var nameColW = Math.Clamp(maxNameW + 14f, 54f, 118f);
        var setBarAreaW = Math.Clamp(w * 0.19f, 76f, 130f);

        var setBarLeft = 18f;
        var setBarRight = setBarLeft + setBarAreaW;
        var matrixLeft = setBarRight + nameColW + 14f;
        var matrixRight = w - 22f;
        var matrixW = MathF.Max(120f, matrixRight - matrixLeft);

        var rowH = Math.Clamp((h - contentTop - 160f) / Math.Max(1, setCount), 22f, 30f);
        var matrixH = rowH * setCount;
        var matrixBottom = h - 22f;
        var matrixTop = matrixBottom - matrixH;

        var barChartTop = contentTop + 34f;
        var barChartBottom = matrixTop - 16f;
        var barChartH = MathF.Max(68f, barChartBottom - barChartTop);

        var colW = matrixW / Math.Max(1, colCount);

        // ─── 1. Top-Right: Vertical Intersection-Size Bar Chart ───
        var rawMaxInter = Math.Max(1.0, doc.Intersections.Max(i => i.Size));
        var tickStep = NiceUpSetStep(rawMaxInter / 3.0);
        var maxInter = Math.Ceiling(rawMaxInter / tickStep) * tickStep;
        if (maxInter < rawMaxInter * 1.12) maxInter += tickStep;
        using var gridPaint = new SKPaint { Color = p.Grid, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var axisPaint = new SKPaint { Color = p.Border, Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f, IsAntialias = true };

        for (var val = 0.0; val <= maxInter + tickStep * 0.01; val += tickStep)
        {
            var py = barChartBottom - (float)(val / maxInter) * barChartH;
            canvas.DrawLine(matrixLeft, py, matrixRight, py, val <= 1e-6 ? axisPaint : gridPaint);
            SkiaDiagramRaster.DrawTextAligned(canvas, val.ToString("0.#", CultureInfo.InvariantCulture),
                matrixLeft - 6f, py, 9.5f, p.Muted, SKTextAlign.Right, mono: true);
        }
        canvas.DrawLine(matrixLeft, barChartTop, matrixLeft, barChartBottom, axisPaint);

        var barW = Math.Clamp(colW * 0.56f, 8f, 28f);
        for (var c = 0; c < colCount; c++)
        {
            var inter = doc.Intersections[c];
            var cx = matrixLeft + (c + 0.5f) * colW;
            var bh = (float)(inter.Size / maxInter) * barChartH;
            var top = barChartBottom - MathF.Max(2f, bh);
            var barColor = inter.Members.Count >= 3 ? p.SeriesColor(4) : inter.Members.Count == 2 ? p.Accent : p.SeriesColor(1);
            using var bp = new SKPaint { Color = barColor, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(cx - barW * 0.5f, top, cx + barW * 0.5f, barChartBottom), 3f, 3f, bp);
            SkiaDiagramRaster.DrawTextCentered(canvas, inter.Size.ToString("0.#", CultureInfo.InvariantCulture),
                cx, top - 9f, 9.5f, p.Text, bold: true, mono: true);
        }
        SkiaDiagramRaster.DrawTextAligned(canvas, "Intersection Size", matrixLeft, contentTop + 10f, 10.5f, p.Muted, SKTextAlign.Left, bold: true);

        // ─── 2. Bottom-Right: Connected Dot Matrix + Alternating Row Stripes ───
        for (var r = 0; r < setCount; r++)
        {
            var ry = matrixTop + r * rowH;
            if ((r & 1) == 0)
            {
                using var stripe = new SKPaint { Color = p.SurfaceAlt, Style = SKPaintStyle.Fill };
                canvas.DrawRect(setBarLeft, ry, matrixRight - setBarLeft, rowH, stripe);
            }
        }

        var dotR = MathF.Min(6.2f, MathF.Min(rowH * 0.28f, colW * 0.28f));
        var inactiveDotCol = p.IsDark ? new SKColor(0x2F, 0x3B, 0x52) : new SKColor(0xCB, 0xD5, 0xE1);
        using var inactivePaint = new SKPaint { Color = inactiveDotCol, Style = SKPaintStyle.Fill, IsAntialias = true };

        for (var c = 0; c < colCount; c++)
        {
            var inter = doc.Intersections[c];
            var cx = matrixLeft + (c + 0.5f) * colW;
            var activeCol = inter.Members.Count >= 3 ? p.SeriesColor(4) : inter.Members.Count == 2 ? p.Accent : p.SeriesColor(1);

            // Inactive background dots
            for (var r = 0; r < setCount; r++)
            {
                if (!inter.Members.Contains(r))
                    canvas.DrawCircle(cx, matrixTop + (r + 0.5f) * rowH, dotR * 0.85f, inactivePaint);
            }

            // Vertical connecting stem between topmost and bottommost active sets
            if (inter.Members.Count >= 2)
            {
                var minR = inter.Members.Min();
                var maxR = inter.Members.Max();
                using var stem = new SKPaint { Color = activeCol, Style = SKPaintStyle.Stroke, StrokeWidth = 2.6f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                canvas.DrawLine(cx, matrixTop + (minR + 0.5f) * rowH, cx, matrixTop + (maxR + 0.5f) * rowH, stem);
            }

            // Vivid active dots on top
            using var activePaint = new SKPaint { Color = activeCol, Style = SKPaintStyle.Fill, IsAntialias = true };
            foreach (var r in inter.Members)
                canvas.DrawCircle(cx, matrixTop + (r + 0.5f) * rowH, dotR, activePaint);
        }

        // ─── 3. Bottom-Left: Horizontal Set-Size Bars & Set Labels ───
        var maxSetSize = Math.Max(1.0, doc.Sets.Max(s => s.Size));
        var maxSetBarW = MathF.Max(24f, setBarAreaW - 30f);
        canvas.DrawLine(setBarRight, matrixTop, setBarRight, matrixBottom, axisPaint);
        SkiaDiagramRaster.DrawTextAligned(canvas, "Set Size", setBarRight, matrixTop - 9f, 10f, p.Muted, SKTextAlign.Right, bold: true);

        for (var r = 0; r < setCount; r++)
        {
            var s = doc.Sets[r];
            var cy = matrixTop + (r + 0.5f) * rowH;
            var setColor = p.SeriesColor(r);

            // Set name aligned neatly between left bar chart and dot matrix
            var shown = SkiaDiagramRaster.TruncateText(s.Name, nameColW, 11.5f, bold: true);
            SkiaDiagramRaster.DrawTextAligned(canvas, shown, matrixLeft - 10f, cy, 11.5f, p.Text, SKTextAlign.Right, bold: true);

            // Left-growing horizontal set-size bar
            var bw = MathF.Max(3f, (float)(s.Size / maxSetSize) * maxSetBarW);
            var bh = MathF.Min(13f, rowH * 0.56f);
            using var sbPaint = new SKPaint { Color = setColor, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(setBarRight - bw, cy - bh * 0.5f, setBarRight, cy + bh * 0.5f), 2.5f, 2.5f, sbPaint);
            SkiaDiagramRaster.DrawTextAligned(canvas, s.Size.ToString("0.#", CultureInfo.InvariantCulture),
                setBarRight - bw - 4f, cy, 9.5f, p.Muted, SKTextAlign.Right, mono: true);
        }
    }

    private static double NiceUpSetStep(double raw)
    {
        if (raw <= 0 || !double.IsFinite(raw)) return 1.0;
        var exp = Math.Floor(Math.Log10(raw));
        var frac = raw / Math.Pow(10, exp);
        var nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10;
        return nice * Math.Pow(10, exp);
    }

    // ───────────────────────── Shared JSON Helpers ─────────────────────────

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement val)
    {
        if (obj.TryGetProperty(name, out val)) return true;
        foreach (var p in obj.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { val = p.Value; return true; }
        val = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        TryGetProp(obj, name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool TryGetDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        if (!TryGetProp(obj, name, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value)) return true;
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
            return true;
        return false;
    }

    private static bool TryGetBool(JsonElement obj, string name, out bool value)
    {
        value = false;
        if (!TryGetProp(obj, name, out var el)) return false;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = el.GetBoolean(); return true; }
        return false;
    }
}
