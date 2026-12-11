using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace FuFuCode.Fui;

// Built-in pure-C# Graphviz DOT renderer for ```dot / ```graphviz fences.
// Parses digraph/graph, rankdir (LR/TB/TD/RL/BT), node/edge defaults & attributes,
// subgraph cluster_* blocks, and edge chains, rendering via Skia (SIXEL / half-block)
// with a CJK-accurate Unicode box-drawing fallback.
internal static partial class DotDiagram
{
    private const int MaxSourceLength = 24576;
    private const int MaxNodes = 64;
    private const int MaxEdges = 128;

    internal enum DotShape { Box, Ellipse, Diamond, Circle, DoubleCircle, Record, Plaintext }

    internal sealed class DotNode(string id)
    {
        public string Id { get; } = id;
        public string Label { get; set; } = id;
        public DotShape Shape { get; set; } = DotShape.Ellipse;
        public bool Rounded { get; set; }
        public bool Dashed { get; set; }
        public bool Dotted { get; set; }
        public bool Filled { get; set; }
        public bool Bold { get; set; }
        public SKColor? FillColor { get; set; }
        public SKColor? StrokeColor { get; set; }
        public string? ClusterId { get; set; }
    }

    internal sealed record DotEdge(
        string From,
        string To,
        string Label,
        bool Directed,
        bool Dashed,
        bool Dotted,
        bool Bold,
        SKColor? Color);

    internal sealed class DotCluster(string id, string label)
    {
        public string Id { get; } = id;
        public string Label { get; set; } = label;
        public HashSet<string> Members { get; } = new(StringComparer.Ordinal);
    }

    internal sealed record DotGraph(
        bool IsDirected,
        string? Title,
        string RankDir,
        List<DotNode> Nodes,
        List<DotEdge> Edges,
        List<DotCluster> Clusters);

    private sealed record NodeDefaults(
        DotShape Shape = DotShape.Ellipse,
        bool Rounded = false,
        bool Dashed = false,
        bool Dotted = false,
        bool Filled = false,
        bool Bold = false,
        SKColor? FillColor = null,
        SKColor? StrokeColor = null);

    private sealed record EdgeDefaults(
        bool Dashed = false,
        bool Dotted = false,
        bool Bold = false,
        SKColor? Color = null);

    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParse(source, out var graph, out error) || graph is null)
            return false;

        try
        {
            var layout = ComputeSkiaLayout(graph);
            raster = SkiaDiagramRaster.Render(
                layout.LogicalW,
                layout.LogicalH,
                availableColumns,
                cell,
                isDark,
                "DOT",
                (canvas, palette, w, h) => DrawSkia(canvas, palette, w, h, graph, layout));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            raster = null;
        }

        if (raster is null)
        {
            error = "DOT 图表位图栅格化失败";
            return false;
        }
        return true;
    }

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error)
    {
        error = "";
        if (!TryParse(source, out var graph, out error) || graph is null)
            return null;
        var layout = ComputeSkiaLayout(graph);
        return SkiaDiagramRaster.RenderPngBytes(
            layout.LogicalW,
            layout.LogicalH,
            isDark,
            (canvas, palette, w, h) => DrawSkia(canvas, palette, w, h, graph, layout));
    }

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParse(source, out var graph, out error) || graph is null)
            return false;

        var isHorizontal = graph.RankDir is "LR" or "RL";
        var primary = isHorizontal
            ? RenderTextHorizontal(graph, reversed: graph.RankDir == "RL", width)
            : RenderTextVertical(graph, reversed: graph.RankDir == "BT", width);

        var primaryMax = primary.Length == 0 ? 0 : primary.Max(s => TerminalText.Width(s));
        var chosen = primary;
        if (isHorizontal && primaryMax > width)
        {
            var vert = RenderTextVertical(graph, reversed: false, width);
            var vertMax = vert.Length == 0 ? 0 : vert.Max(s => TerminalText.Width(s));
            if (vertMax <= width || vertMax < primaryMax)
                chosen = vert;
        }

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(graph.Title))
            rows.Add("  ◆ " + TerminalText.Clip(graph.Title, Math.Max(4, width - 4)));
        rows.AddRange(chosen);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Tokenizer & Parser ─────────────────────────

    private enum TokKind { Ident, String, Symbol, Arrow }
    private readonly record struct Token(TokKind Kind, string Value);

    internal static bool TryParse(string source, out DotGraph? graph, out string error)
    {
        graph = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "DOT 内容为空或超出长度限制";
            return false;
        }

        var tokens = Tokenize(source);
        if (tokens.Count == 0)
        {
            error = "DOT 内容为空";
            return false;
        }

        var pos = 0;
        var isDirected = true;
        if (pos < tokens.Count && tokens[pos].Kind == TokKind.Ident &&
            tokens[pos].Value.Equals("strict", StringComparison.OrdinalIgnoreCase))
        {
            pos++;
        }

        var hasHeader = false;
        if (pos < tokens.Count && tokens[pos].Kind == TokKind.Ident &&
            (tokens[pos].Value.Equals("digraph", StringComparison.OrdinalIgnoreCase) ||
             tokens[pos].Value.Equals("graph", StringComparison.OrdinalIgnoreCase)))
        {
            hasHeader = true;
            isDirected = tokens[pos].Value.Equals("digraph", StringComparison.OrdinalIgnoreCase);
            pos++;
            // Optional graph ID before '{'
            if (pos < tokens.Count && tokens[pos].Value != "{" && tokens[pos].Kind is TokKind.Ident or TokKind.String)
                pos++;
        }

        if (hasHeader)
        {
            if (pos >= tokens.Count || tokens[pos].Value != "{")
            {
                error = "DOT 图表缺少左花括号 '{'";
                return false;
            }
            pos++;
        }

        var nodeMap = new Dictionary<string, DotNode>(StringComparer.Ordinal);
        var nodes = new List<DotNode>();
        var edges = new List<DotEdge>();
        var clusters = new List<DotCluster>();
        string? title = null;
        var rankDir = "TB";
        var nodeDef = new NodeDefaults();
        var edgeDef = new EdgeDefaults();

        DotNode EnsureNode(string rawId, string? activeCluster)
        {
            var id = StripPort(rawId);
            if (!nodeMap.TryGetValue(id, out var node))
            {
                node = new DotNode(id)
                {
                    Label = id,
                    Shape = nodeDef.Shape,
                    Rounded = nodeDef.Rounded,
                    Dashed = nodeDef.Dashed,
                    Dotted = nodeDef.Dotted,
                    Filled = nodeDef.Filled,
                    Bold = nodeDef.Bold,
                    FillColor = nodeDef.FillColor,
                    StrokeColor = nodeDef.StrokeColor,
                    ClusterId = activeCluster
                };
                nodeMap[id] = node;
                nodes.Add(node);
            }
            else if (node.ClusterId is null && activeCluster is not null)
            {
                node.ClusterId = activeCluster;
            }
            return node;
        }

        Dictionary<string, string> ReadAttrBlock()
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (pos < tokens.Count && tokens[pos].Value == "[")
            {
                pos++; // '['
                while (pos < tokens.Count && tokens[pos].Value != "]")
                {
                    if (tokens[pos].Value is "," or ";") { pos++; continue; }
                    var key = tokens[pos].Value;
                    pos++;
                    if (pos < tokens.Count && tokens[pos].Value == "=")
                    {
                        pos++;
                        if (pos < tokens.Count && tokens[pos].Value is not ("]" or "," or ";"))
                        {
                            attrs[key] = tokens[pos].Value;
                            pos++;
                        }
                    }
                }
                if (pos < tokens.Count && tokens[pos].Value == "]") pos++;
            }
            return attrs;
        }

        void ApplyGraphAttrs(Dictionary<string, string> attrs, DotCluster? cluster)
        {
            foreach (var (k, v) in attrs)
            {
                if (cluster is not null)
                {
                    if (k.Equals("label", StringComparison.OrdinalIgnoreCase))
                        cluster.Label = UnescapeDotLabel(v);
                    continue;
                }
                if (k.Equals("rankdir", StringComparison.OrdinalIgnoreCase))
                {
                    var dir = v.Trim().ToUpperInvariant();
                    if (dir is "LR" or "RL" or "TB" or "TD" or "BT")
                        rankDir = dir == "TD" ? "TB" : dir;
                }
                else if (k.Equals("label", StringComparison.OrdinalIgnoreCase) ||
                         k.Equals("title", StringComparison.OrdinalIgnoreCase))
                {
                    title = UnescapeDotLabel(v);
                }
            }
        }

        void ParseBlock(DotCluster? activeCluster, bool stopAtCloseBrace)
        {
            while (pos < tokens.Count)
            {
                if (tokens[pos].Value == "}")
                {
                    if (stopAtCloseBrace) pos++;
                    break;
                }
                if (tokens[pos].Value == ";") { pos++; continue; }

                // Subgraph block
                if (tokens[pos].Kind == TokKind.Ident &&
                    tokens[pos].Value.Equals("subgraph", StringComparison.OrdinalIgnoreCase))
                {
                    pos++;
                    var sgId = $"sg_{clusters.Count + 1}";
                    if (pos < tokens.Count && tokens[pos].Value != "{" && tokens[pos].Kind is TokKind.Ident or TokKind.String)
                    {
                        sgId = tokens[pos].Value;
                        pos++;
                    }
                    if (pos < tokens.Count && tokens[pos].Value == "{")
                    {
                        pos++;
                        var isCluster = sgId.StartsWith("cluster", StringComparison.OrdinalIgnoreCase);
                        var defaultLbl = isCluster && sgId.Length > 8 ? sgId[8..].Trim('_', ' ') : sgId;
                        var sg = new DotCluster(sgId, defaultLbl);
                        var prevCount = nodes.Count;
                        ParseBlock(sg, stopAtCloseBrace: true);
                        for (var k = prevCount; k < nodes.Count; k++)
                            sg.Members.Add(nodes[k].Id);
                        if (sg.Members.Count > 0 && (isCluster || !string.Equals(sg.Label, sgId, StringComparison.Ordinal)))
                            clusters.Add(sg);
                    }
                    continue;
                }

                // Bare block `{ ... }`
                if (tokens[pos].Value == "{")
                {
                    pos++;
                    ParseBlock(activeCluster, stopAtCloseBrace: true);
                    continue;
                }

                // Default `node [...]`, `edge [...]`, `graph [...]`
                if (tokens[pos].Kind == TokKind.Ident &&
                    pos + 1 < tokens.Count && tokens[pos + 1].Value == "[")
                {
                    var kw = tokens[pos].Value.ToLowerInvariant();
                    if (kw is "node" or "edge" or "graph")
                    {
                        pos++;
                        var attrs = ReadAttrBlock();
                        if (kw == "node") nodeDef = MergeNodeDefaults(nodeDef, attrs);
                        else if (kw == "edge") edgeDef = MergeEdgeDefaults(edgeDef, attrs);
                        else ApplyGraphAttrs(attrs, activeCluster);
                        continue;
                    }
                }

                // Graph-level `key = value`
                if (pos + 2 < tokens.Count && tokens[pos + 1].Value == "=" &&
                    tokens[pos].Kind is TokKind.Ident or TokKind.String)
                {
                    var key = tokens[pos].Value;
                    var val = tokens[pos + 2].Value;
                    pos += 3;
                    ApplyGraphAttrs(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = val }, activeCluster);
                    continue;
                }

                // Node or edge chain starting with an identifier/string
                if (tokens[pos].Kind is TokKind.Ident or TokKind.String)
                {
                    var firstId = tokens[pos].Value;
                    pos++;
                    if (pos < tokens.Count && tokens[pos].Kind == TokKind.Arrow)
                    {
                        var chain = new List<(string Id, bool Directed)> { (firstId, false) };
                        while (pos < tokens.Count && tokens[pos].Kind == TokKind.Arrow)
                        {
                            var arrowTok = tokens[pos].Value;
                            pos++;
                            if (pos >= tokens.Count || tokens[pos].Kind is not (TokKind.Ident or TokKind.String))
                                break;
                            var nextId = tokens[pos].Value;
                            pos++;
                            chain.Add((nextId, arrowTok == "->" || isDirected));
                        }
                        var attrs = pos < tokens.Count && tokens[pos].Value == "[" ? ReadAttrBlock() : [];
                        for (var c = 0; c < chain.Count - 1; c++)
                        {
                            if (edges.Count >= MaxEdges || nodes.Count >= MaxNodes) break;
                            var u = EnsureNode(chain[c].Id, activeCluster?.Id);
                            var v = EnsureNode(chain[c + 1].Id, activeCluster?.Id);
                            activeCluster?.Members.Add(u.Id);
                            activeCluster?.Members.Add(v.Id);
                            edges.Add(BuildEdge(u.Id, v.Id, chain[c + 1].Directed, edgeDef, attrs));
                        }
                        continue;
                    }

                    // Single node declaration with optional `[attrs]`
                    var node = EnsureNode(firstId, activeCluster?.Id);
                    activeCluster?.Members.Add(node.Id);
                    if (pos < tokens.Count && tokens[pos].Value == "[")
                    {
                        var attrs = ReadAttrBlock();
                        ApplyNodeAttrs(node, attrs);
                    }
                    continue;
                }

                pos++;
            }
        }

        ParseBlock(null, stopAtCloseBrace: hasHeader);

        if (nodes.Count == 0)
        {
            error = "未解析到 DOT 节点或连线";
            return false;
        }

        graph = new DotGraph(isDirected, title, rankDir, nodes, edges, clusters);
        return true;
    }

    private static List<Token> Tokenize(string source)
    {
        var list = new List<Token>();
        var i = 0;
        var n = source.Length;
        var atLineStart = true;
        while (i < n)
        {
            var c = source[i];
            if (c == '\n') { atLineStart = true; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }

            // Skip // and line-start # comments and /* ... */ block comments
            if (c == '/' && i + 1 < n && source[i + 1] == '/')
            {
                while (i < n && source[i] != '\n') i++;
                continue;
            }
            if (c == '#' && atLineStart)
            {
                while (i < n && source[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < n && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') atLineStart = true;
                    i++;
                }
                i = Math.Min(n, i + 2);
                continue;
            }
            atLineStart = false;

            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < n)
                {
                    if (source[i] == '\\' && i + 1 < n)
                    {
                        sb.Append(source[i]);
                        sb.Append(source[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (source[i] == '"') { i++; break; }
                    sb.Append(source[i++]);
                }
                list.Add(new Token(TokKind.String, sb.ToString()));
                continue;
            }

            if (c == '<' && i + 1 < n && source[i + 1] == '<')
            {
                // HTML-like label <<...>>
                var depth = 0;
                var start = i;
                while (i < n)
                {
                    if (source[i] == '<') depth++;
                    else if (source[i] == '>') { depth--; if (depth <= 0) { i++; break; } }
                    i++;
                }
                var stripped = HtmlTagRegex().Replace(source[start..i], " ").Trim();
                list.Add(new Token(TokKind.String, stripped));
                continue;
            }

            if ((c == '-' && i + 1 < n && source[i + 1] is '>' or '-'))
            {
                list.Add(new Token(TokKind.Arrow, source.Substring(i, 2)));
                i += 2;
                continue;
            }

            if (c is '{' or '}' or '[' or ']' or ';' or ',' or '=')
            {
                list.Add(new Token(TokKind.Symbol, c.ToString()));
                i++;
                continue;
            }

            // Identifier / number / color (# already handled if line-start comment, wait: hex colors inside [...]!)
            var tokStart = i;
            while (i < n && !char.IsWhiteSpace(source[i]) &&
                   source[i] is not ('{' or '}' or '[' or ']' or ';' or ',' or '=' or '"') &&
                   !(source[i] == '-' && i + 1 < n && source[i + 1] is '>' or '-'))
            {
                i++;
            }
            if (i > tokStart)
                list.Add(new Token(TokKind.Ident, source[tokStart..i]));
            else
                i++;
        }
        return list;
    }

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    private static string StripPort(string raw)
    {
        var colon = raw.IndexOf(':');
        return colon > 0 ? raw[..colon].Trim() : raw.Trim();
    }

    private static string UnescapeDotLabel(string raw) =>
        TerminalText.Clean(raw)
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\l", "\n", StringComparison.Ordinal)
            .Replace("\\r", "\n", StringComparison.Ordinal)
            .Replace("\\\"", "\"", StringComparison.Ordinal)
            .Trim();

    private static DotShape ParseShape(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "box" or "rect" or "rectangle" or "square" or "box3d" or "tab" or "folder" or "component" => DotShape.Box,
        "diamond" or "Mdiamond" or "mdiamond" => DotShape.Diamond,
        "circle" or "Mcircle" or "mcircle" or "point" => DotShape.Circle,
        "doublecircle" => DotShape.DoubleCircle,
        "record" or "Mrecord" or "mrecord" => DotShape.Record,
        "plaintext" or "plain" or "none" => DotShape.Plaintext,
        _ => DotShape.Ellipse
    };

    private static (bool Rounded, bool Dashed, bool Dotted, bool Filled, bool Bold) ParseStyleFlags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (false, false, false, false, false);
        var low = raw.ToLowerInvariant();
        return (
            low.Contains("rounded", StringComparison.Ordinal),
            low.Contains("dashed", StringComparison.Ordinal),
            low.Contains("dotted", StringComparison.Ordinal),
            low.Contains("filled", StringComparison.Ordinal),
            low.Contains("bold", StringComparison.Ordinal));
    }

    private static NodeDefaults MergeNodeDefaults(NodeDefaults prev, Dictionary<string, string> attrs)
    {
        var res = prev;
        if (attrs.TryGetValue("shape", out var sh)) res = res with { Shape = ParseShape(sh) };
        if (attrs.TryGetValue("style", out var st))
        {
            var (r, da, dt, fi, bo) = ParseStyleFlags(st);
            res = res with
            {
                Rounded = res.Rounded || r,
                Dashed = res.Dashed || da,
                Dotted = res.Dotted || dt,
                Filled = res.Filled || fi,
                Bold = res.Bold || bo
            };
        }
        if (attrs.TryGetValue("fillcolor", out var fc) && DiagramPalette.TryParseColor(fc, out var fcVal))
            res = res with { FillColor = fcVal };
        if (attrs.TryGetValue("color", out var sc) && DiagramPalette.TryParseColor(sc, out var scVal))
            res = res with { StrokeColor = scVal };
        return res;
    }

    private static EdgeDefaults MergeEdgeDefaults(EdgeDefaults prev, Dictionary<string, string> attrs)
    {
        var res = prev;
        if (attrs.TryGetValue("style", out var st))
        {
            var (_, da, dt, _, bo) = ParseStyleFlags(st);
            res = res with { Dashed = res.Dashed || da, Dotted = res.Dotted || dt, Bold = res.Bold || bo };
        }
        if (attrs.TryGetValue("color", out var col) && DiagramPalette.TryParseColor(col, out var cVal))
            res = res with { Color = cVal };
        return res;
    }

    private static void ApplyNodeAttrs(DotNode node, Dictionary<string, string> attrs)
    {
        if (attrs.TryGetValue("label", out var lbl)) node.Label = UnescapeDotLabel(lbl);
        if (attrs.TryGetValue("shape", out var sh))
        {
            node.Shape = ParseShape(sh);
            if (sh.Equals("Mrecord", StringComparison.OrdinalIgnoreCase)) node.Rounded = true;
        }
        if (attrs.TryGetValue("style", out var st))
        {
            var (r, da, dt, fi, bo) = ParseStyleFlags(st);
            if (r) node.Rounded = true;
            if (da) node.Dashed = true;
            if (dt) node.Dotted = true;
            if (fi) node.Filled = true;
            if (bo) node.Bold = true;
        }
        if (attrs.TryGetValue("fillcolor", out var fc) && DiagramPalette.TryParseColor(fc, out var fcVal))
            node.FillColor = fcVal;
        if (attrs.TryGetValue("color", out var sc) && DiagramPalette.TryParseColor(sc, out var scVal))
            node.StrokeColor = scVal;
    }

    private static DotEdge BuildEdge(string from, string to, bool directed, EdgeDefaults def, Dictionary<string, string> attrs)
    {
        var lbl = attrs.TryGetValue("label", out var l) ? UnescapeDotLabel(l).Replace('\n', ' ') : "";
        var (_, da, dt, _, bo) = attrs.TryGetValue("style", out var st) ? ParseStyleFlags(st) : (false, false, false, false, false);
        var color = attrs.TryGetValue("color", out var col) && DiagramPalette.TryParseColor(col, out var cVal) ? cVal : def.Color;
        return new DotEdge(from, to, lbl, directed, def.Dashed || da, def.Dotted || dt, def.Bold || bo, color);
    }

    // ───────────────────────── Shared Graph Layering ─────────────────────────

    private static (Dictionary<string, int> Layers, List<DotEdge> Forward, List<DotEdge> Back, List<DotEdge> Self)
        PartitionEdges(List<DotNode> nodes, List<DotEdge> edges)
    {
        var outgoing = nodes.ToDictionary(n => n.Id, _ => new List<DotEdge>(), StringComparer.Ordinal);
        var self = new List<DotEdge>();
        var nonSelf = new List<DotEdge>();
        foreach (var e in edges)
        {
            if (e.From == e.To) self.Add(e);
            else
            {
                outgoing[e.From].Add(e);
                nonSelf.Add(e);
            }
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var backSet = new HashSet<int>();
        var idxMap = new Dictionary<DotEdge, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < nonSelf.Count; i++) idxMap[nonSelf[i]] = i;

        void Dfs(string u)
        {
            state[u] = 1;
            foreach (var e in outgoing[u])
            {
                var s = state.GetValueOrDefault(e.To);
                if (s == 1) backSet.Add(idxMap[e]);
                else if (s == 0) Dfs(e.To);
            }
            state[u] = 2;
        }

        foreach (var n in nodes)
            if (state.GetValueOrDefault(n.Id) == 0) Dfs(n.Id);

        var forward = new List<DotEdge>();
        var back = new List<DotEdge>();
        for (var i = 0; i < nonSelf.Count; i++)
        {
            if (backSet.Contains(i)) back.Add(nonSelf[i]);
            else forward.Add(nonSelf[i]);
        }

        var layer = nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
        var changed = true;
        for (var iter = 0; iter < nodes.Count + 1 && changed; iter++)
        {
            changed = false;
            foreach (var e in forward)
            {
                var next = layer[e.From] + 1;
                if (next > layer[e.To]) { layer[e.To] = next; changed = true; }
            }
        }
        return (layer, forward, back, self);
    }

    // ───────────────────────── Skia 2x SSAA Layout & Drawing ─────────────────────────

    private sealed class PlacedDotNode
    {
        public required DotNode Node { get; init; }
        public int Layer { get; init; }
        public float X { get; set; }
        public float Y { get; set; }
        public float W { get; init; }
        public float H { get; init; }
        public string[] Lines { get; init; } = [];
    }

    private sealed record SkiaDotLayout(
        Dictionary<string, PlacedDotNode> Placed,
        List<DotEdge> Forward,
        List<DotEdge> Back,
        List<DotEdge> Self,
        int LogicalW,
        int LogicalH);

    private static SkiaDotLayout ComputeSkiaLayout(DotGraph graph)
    {
        var (layerMap, forward, back, self) = PartitionEdges(graph.Nodes, graph.Edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        var reversed = graph.RankDir is "BT" or "RL";
        if (reversed)
            foreach (var n in graph.Nodes) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var layers = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<DotNode>()).ToArray();
        foreach (var n in graph.Nodes) layers[layerMap[n.Id]].Add(n);

        // Simple barycenter sweep to minimize crossings
        var rankOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var l = 0; l <= maxLayer; l++)
            for (var r = 0; r < layers[l].Count; r++) rankOf[layers[l][r].Id] = r;

        for (var sweep = 0; sweep < 2; sweep++)
        {
            for (var l = 1; l <= maxLayer; l++)
            {
                layers[l] = layers[l].OrderBy(n =>
                {
                    var preds = forward.Where(e => e.To == n.Id && layerMap[e.From] < l).Select(e => rankOf[e.From]).ToList();
                    return preds.Count > 0 ? preds.Average() : rankOf[n.Id];
                }).ToList();
                for (var r = 0; r < layers[l].Count; r++) rankOf[layers[l][r].Id] = r;
            }
        }

        // Group same-cluster nodes contiguously within each layer
        for (var l = 0; l <= maxLayer; l++)
        {
            var seen = new List<string?>();
            foreach (var n in layers[l]) if (!seen.Contains(n.ClusterId)) seen.Add(n.ClusterId);
            layers[l].Sort((a, b) => seen.IndexOf(a.ClusterId).CompareTo(seen.IndexOf(b.ClusterId)));
        }

        var isHorizontal = graph.RankDir is "LR" or "RL";
        var placed = new Dictionary<string, PlacedDotNode>(StringComparer.Ordinal);

        foreach (var n in graph.Nodes)
        {
            var rawLines = FormatDotNodeLines(n);
            var maxLineW = rawLines.Select(l => SkiaDiagramRaster.MeasureText(l, 12f, bold: true)).DefaultIfEmpty(24f).Max();
            var padX = n.Shape switch
            {
                DotShape.Diamond => 42f,
                DotShape.Circle or DotShape.DoubleCircle => 24f,
                DotShape.Ellipse => 30f,
                _ => 24f
            };
            var nw = Math.Clamp(maxLineW + padX, n.Shape is DotShape.Circle or DotShape.DoubleCircle ? 48f : 72f, 220f);
            var nh = n.Shape switch
            {
                DotShape.Diamond => MathF.Max(46f, rawLines.Length * 16f + 22f),
                DotShape.Circle or DotShape.DoubleCircle => MathF.Max(48f, MathF.Min(nw, 78f)),
                _ => MathF.Max(34f, rawLines.Length * 16f + 16f)
            };
            if (n.Shape is DotShape.Circle or DotShape.DoubleCircle) nw = nh;
            placed[n.Id] = new PlacedDotNode
            {
                Node = n,
                Layer = layerMap[n.Id],
                W = nw,
                H = nh,
                Lines = rawLines
            };
        }

        var topOffset = string.IsNullOrWhiteSpace(graph.Title) ? 24f : 56f;
        var hasClusters = graph.Clusters.Count > 0;
        var padOuterX = hasClusters ? 38f : 28f;
        var padOuterY = hasClusters ? 34f : 22f;
        var backSpace = back.Count > 0 ? back.Count * 28f + 16f : 0f;
        var selfSpace = self.Count > 0 ? 32f : 0f;

        float contentW, contentH;
        if (isHorizontal)
        {
            var colW = layers.Select(col => col.Count == 0 ? 72f : col.Max(n => placed[n.Id].W)).ToArray();
            var colGaps = new float[Math.Max(0, maxLayer)];
            for (var c = 0; c < colGaps.Length; c++)
            {
                var maxEdgeLbl = forward
                    .Where(e => Math.Min(layerMap[e.From], layerMap[e.To]) <= c && Math.Max(layerMap[e.From], layerMap[e.To]) > c && e.Label.Length > 0)
                    .Select(e => SkiaDiagramRaster.MeasureText(e.Label, 10.5f, bold: true) + 28f)
                    .DefaultIfEmpty(0f).Max();
                colGaps[c] = MathF.Max(48f, maxEdgeLbl);
            }

            var colX = new float[maxLayer + 1];
            var cx = padOuterX;
            for (var c = 0; c <= maxLayer; c++)
            {
                colX[c] = cx;
                cx += colW[c] + (c < colGaps.Length ? colGaps[c] : 0f);
            }

            const float vNodeGap = 28f;
            var colHeights = layers.Select(col => col.Sum(n => placed[n.Id].H) + Math.Max(0, col.Count - 1) * vNodeGap).ToArray();
            var maxColH = MathF.Max(60f, colHeights.DefaultIfEmpty(60f).Max());

            for (var c = 0; c <= maxLayer; c++)
            {
                var col = layers[c];
                var cy = topOffset + padOuterY + selfSpace + (maxColH - colHeights[c]) * 0.5f;
                foreach (var n in col)
                {
                    var pn = placed[n.Id];
                    pn.X = colX[c] + (colW[c] - pn.W) * 0.5f;
                    pn.Y = cy;
                    cy += pn.H + vNodeGap;
                }
            }

            contentW = cx + padOuterX;
            contentH = topOffset + padOuterY + selfSpace + maxColH + padOuterY + backSpace;
        }
        else
        {
            var rowH = layers.Select(row => row.Count == 0 ? 36f : row.Max(n => placed[n.Id].H)).ToArray();
            var rowGaps = new float[Math.Max(0, maxLayer)];
            for (var l = 0; l < rowGaps.Length; l++)
            {
                var hasLbl = forward.Any(e => Math.Min(layerMap[e.From], layerMap[e.To]) <= l && Math.Max(layerMap[e.From], layerMap[e.To]) > l && e.Label.Length > 0);
                rowGaps[l] = hasLbl ? 54f : 42f;
            }

            var rowY = new float[maxLayer + 1];
            var cy = topOffset + padOuterY + selfSpace;
            for (var l = 0; l <= maxLayer; l++)
            {
                rowY[l] = cy;
                cy += rowH[l] + (l < rowGaps.Length ? rowGaps[l] : 0f);
            }

            const float hNodeGap = 34f;
            var rowWidths = layers.Select(row => row.Sum(n => placed[n.Id].W) + Math.Max(0, row.Count - 1) * hNodeGap).ToArray();
            var maxRowW = MathF.Max(120f, rowWidths.DefaultIfEmpty(120f).Max());

            for (var l = 0; l <= maxLayer; l++)
            {
                var row = layers[l];
                var cx = padOuterX + backSpace + (maxRowW - rowWidths[l]) * 0.5f;
                foreach (var n in row)
                {
                    var pn = placed[n.Id];
                    pn.X = cx;
                    pn.Y = rowY[l] + (rowH[l] - pn.H) * 0.5f;
                    cx += pn.W + hNodeGap;
                }
            }

            contentW = padOuterX + backSpace + maxRowW + padOuterX;
            contentH = cy + padOuterY;
        }

        var logicalW = Math.Clamp((int)MathF.Ceiling(contentW), 440, 1120);
        var logicalH = Math.Clamp((int)MathF.Ceiling(contentH), 220, 760);

        // Center graph inside clamped canvas if smaller than min logical dimensions
        if (logicalW > contentW)
        {
            var dx = (logicalW - contentW) * 0.5f;
            foreach (var pn in placed.Values) pn.X += dx;
        }
        return new SkiaDotLayout(placed, forward, back, self, logicalW, logicalH);
    }

    private static string[] FormatDotNodeLines(DotNode n)
    {
        var lbl = string.IsNullOrEmpty(n.Label) ? n.Id : n.Label;
        if (n.Shape == DotShape.Record)
        {
            var trimmed = lbl.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && trimmed.Length > 2)
                trimmed = trimmed[1..^1];
            return trimmed.Split('|', StringSplitOptions.TrimEntries).Select(s => s.Replace("<", "").Replace(">", "")).ToArray();
        }
        return lbl.Split('\n', StringSplitOptions.TrimEntries);
    }

    private static void DrawSkia(SKCanvas canvas, DiagramPalette p, float w, float h, DotGraph graph, SkiaDotLayout layout)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, graph.Title, out _);
        var isHorizontal = graph.RankDir is "LR" or "RL";

        // 1. Cluster frames behind nodes & edges
        foreach (var cl in graph.Clusters)
        {
            var members = cl.Members.Where(layout.Placed.ContainsKey).Select(id => layout.Placed[id]).ToList();
            if (members.Count == 0) continue;
            var rect = new SKRect(
                members.Min(m => m.X) - 14f,
                members.Min(m => m.Y) - 24f,
                members.Max(m => m.X + m.W) + 14f,
                members.Max(m => m.Y + m.H) + 12f);
            using var fill = new SKPaint { Color = DiagramPalette.WithAlpha(p.SurfaceAlt, 200), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var stroke = new SKPaint
            {
                Color = p.Border,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                PathEffect = SKPathEffect.CreateDash([5f, 4f], 0f),
                IsAntialias = true
            };
            canvas.DrawRoundRect(rect, 8f, 8f, fill);
            canvas.DrawRoundRect(rect, 8f, 8f, stroke);
            if (!string.IsNullOrWhiteSpace(cl.Label))
                SkiaDiagramRaster.DrawTextAligned(canvas, cl.Label, rect.Left + 10f, rect.Top + 12f, 10.5f, p.Muted, SKTextAlign.Left, bold: true);
        }

        // 2. Forward edges
        foreach (var e in layout.Forward)
        {
            var a = layout.Placed[e.From];
            var b = layout.Placed[e.To];
            var color = e.Color ?? (e.Dashed || e.Dotted ? p.Muted : p.Accent);
            SKPoint start, end, c1, c2;
            if (isHorizontal)
            {
                var goingRight = b.X >= a.X;
                start = new SKPoint(goingRight ? a.X + a.W : a.X, a.Y + a.H * 0.5f);
                end = new SKPoint(goingRight ? b.X - 2f : b.X + b.W + 2f, b.Y + b.H * 0.5f);
                var dx = MathF.Max(24f, MathF.Abs(end.X - start.X) * 0.45f) * (goingRight ? 1f : -1f);
                c1 = new SKPoint(start.X + dx, start.Y);
                c2 = new SKPoint(end.X - dx, end.Y);
            }
            else
            {
                var goingDown = b.Y >= a.Y;
                start = new SKPoint(a.X + a.W * 0.5f, goingDown ? a.Y + a.H : a.Y);
                end = new SKPoint(b.X + b.W * 0.5f, goingDown ? b.Y - 2f : b.Y + b.H + 2f);
                var dy = MathF.Max(22f, MathF.Abs(end.Y - start.Y) * 0.45f) * (goingDown ? 1f : -1f);
                c1 = new SKPoint(start.X, start.Y + dy);
                c2 = new SKPoint(end.X, end.Y - dy);
            }

            DrawSkiaEdge(canvas, p, start, c1, c2, end, e, color);
        }

        // 3. Back edges (routed cleanly outside main rank flow)
        for (var i = 0; i < layout.Back.Count; i++)
        {
            var e = layout.Back[i];
            var a = layout.Placed[e.From];
            var b = layout.Placed[e.To];
            var color = e.Color ?? p.Warning;
            SKPoint start, end, c1, c2;
            if (isHorizontal)
            {
                var laneY = layout.Placed.Values.Max(m => m.Y + m.H) + 22f + i * 24f;
                start = new SKPoint(a.X + a.W * 0.5f, a.Y + a.H);
                end = new SKPoint(b.X + b.W * 0.5f, b.Y + b.H + 2f);
                c1 = new SKPoint(start.X, laneY);
                c2 = new SKPoint(end.X, laneY);
            }
            else
            {
                var laneX = MathF.Max(14f, layout.Placed.Values.Min(m => m.X) - 24f - i * 24f);
                start = new SKPoint(a.X, a.Y + a.H * 0.5f);
                end = new SKPoint(b.X - 2f, b.Y + b.H * 0.5f);
                c1 = new SKPoint(laneX, start.Y);
                c2 = new SKPoint(laneX, end.Y);
            }
            DrawSkiaEdge(canvas, p, start, c1, c2, end, e, color);
        }

        // 4. Self loops
        foreach (var e in layout.Self)
        {
            var a = layout.Placed[e.From];
            var color = e.Color ?? p.Accent;
            var sx = a.X + a.W * 0.32f;
            var ex = a.X + a.W * 0.68f;
            var topY = a.Y;
            var loopY = topY - 28f;
            DrawSkiaEdge(canvas, p, new(sx, topY), new(sx - 6f, loopY), new(ex + 6f, loopY), new(ex, topY - 2f), e, color);
        }

        // 5. Nodes on top
        var idx = 0;
        foreach (var pn in layout.Placed.Values)
        {
            DrawSkiaNode(canvas, p, pn, idx++);
        }
    }

    private static void DrawSkiaEdge(SKCanvas canvas, DiagramPalette p, SKPoint start, SKPoint c1, SKPoint c2, SKPoint end,
        DotEdge e, SKColor color)
    {
        using var path = new SKPath();
        path.MoveTo(start);
        path.CubicTo(c1, c2, end);

        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = e.Bold ? 2.6f : 1.8f,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
            PathEffect = e.Dashed ? SKPathEffect.CreateDash([6f, 4f], 0f)
                : e.Dotted ? SKPathEffect.CreateDash([2f, 4f], 0f) : null
        };
        canvas.DrawPath(path, paint);

        if (e.Directed)
        {
            var angle = MathF.Atan2(end.Y - c2.Y, end.X - c2.X);
            SkiaDiagramRaster.DrawArrowHead(canvas, end, angle, 7.5f, color);
        }

        if (!string.IsNullOrWhiteSpace(e.Label))
        {
            // Cubic Bezier midpoint at t=0.5
            var mx = 0.125f * start.X + 0.375f * c1.X + 0.375f * c2.X + 0.125f * end.X;
            var my = 0.125f * start.Y + 0.375f * c1.Y + 0.375f * c2.Y + 0.125f * end.Y;
            var shown = SkiaDiagramRaster.TruncateText(e.Label, 110f, 10.5f, bold: true);
            var bw = SkiaDiagramRaster.MeasureText(shown, 10.5f, bold: true) + 12f;
            var badgeRect = new SKRect(mx - bw * 0.5f, my - 10f, mx + bw * 0.5f, my + 10f);
            SkiaDiagramRaster.DrawPill(canvas, badgeRect, p.Background, color, 1.1f, 7f);
            SkiaDiagramRaster.DrawTextCentered(canvas, shown, mx, my, 10.5f, p.Text, bold: true);
        }
    }

    private static void DrawSkiaNode(SKCanvas canvas, DiagramPalette p, PlacedDotNode pn, int colorIdx)
    {
        var n = pn.Node;
        var rect = new SKRect(pn.X, pn.Y, pn.X + pn.W, pn.Y + pn.H);
        var accent = n.StrokeColor ?? p.SeriesColor(colorIdx);
        var fill = n.FillColor is { } fc
            ? (n.Filled ? fc : DiagramPalette.Blend(fc, p.Surface, p.IsDark ? 0.32f : 0.20f))
            : DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.22f : 0.12f);

        var textColor = n.Filled && n.FillColor is { } customFill
            ? (Luminance(customFill) > 145 ? new SKColor(0x0F, 0x17, 0x2A) : SKColors.White)
            : p.Text;

        using var fillPaint = new SKPaint { Color = fill, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var strokePaint = new SKPaint
        {
            Color = accent,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = n.Bold ? 2.6f : 1.8f,
            IsAntialias = true,
            PathEffect = n.Dashed ? SKPathEffect.CreateDash([5f, 4f], 0f)
                : n.Dotted ? SKPathEffect.CreateDash([2f, 4f], 0f) : null
        };

        switch (n.Shape)
        {
            case DotShape.Plaintext:
                break;

            case DotShape.Diamond:
            {
                using var path = new SKPath();
                path.MoveTo(rect.MidX, rect.Top);
                path.LineTo(rect.Right, rect.MidY);
                path.LineTo(rect.MidX, rect.Bottom);
                path.LineTo(rect.Left, rect.MidY);
                path.Close();
                canvas.DrawPath(path, fillPaint);
                canvas.DrawPath(path, strokePaint);
                break;
            }

            case DotShape.Ellipse:
                canvas.DrawOval(rect, fillPaint);
                canvas.DrawOval(rect, strokePaint);
                break;

            case DotShape.Circle:
            case DotShape.DoubleCircle:
            {
                var r = MathF.Min(rect.Width, rect.Height) * 0.5f;
                canvas.DrawCircle(rect.MidX, rect.MidY, r, fillPaint);
                canvas.DrawCircle(rect.MidX, rect.MidY, r, strokePaint);
                if (n.Shape == DotShape.DoubleCircle)
                    canvas.DrawCircle(rect.MidX, rect.MidY, r - 4f, strokePaint);
                break;
            }

            case DotShape.Record:
            {
                var radius = n.Rounded ? 10f : 4f;
                canvas.DrawRoundRect(rect, radius, radius, fillPaint);
                canvas.DrawRoundRect(rect, radius, radius, strokePaint);
                if (pn.Lines.Length > 1)
                {
                    var segH = rect.Height / pn.Lines.Length;
                    for (var k = 1; k < pn.Lines.Length; k++)
                        canvas.DrawLine(rect.Left, rect.Top + k * segH, rect.Right, rect.Top + k * segH, strokePaint);
                }
                break;
            }

            default: // Box
            {
                var radius = n.Rounded ? 10f : 4f;
                canvas.DrawRoundRect(rect, radius, radius, fillPaint);
                canvas.DrawRoundRect(rect, radius, radius, strokePaint);
                break;
            }
        }

        var lineCount = Math.Max(1, pn.Lines.Length);
        var lineH = rect.Height / lineCount;
        for (var i = 0; i < pn.Lines.Length; i++)
        {
            var cy = rect.Top + (i + 0.5f) * lineH;
            var shown = SkiaDiagramRaster.TruncateText(pn.Lines[i], MathF.Max(20f, pn.W - 14f), 12f, bold: true);
            SkiaDiagramRaster.DrawTextCentered(canvas, shown, rect.MidX, cy, 12f, textColor, bold: true);
        }
    }

    private static double Luminance(SKColor c) => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;

    // ───────────────────────── Unicode Text Fallback ─────────────────────────

    private sealed record TextBox(DotNode Node, int Layer, int X, int Y, int W, int H, string DisplayText);

    private static string[] RenderTextHorizontal(DotGraph graph, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, self) = PartitionEdges(graph.Nodes, graph.Edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in graph.Nodes) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var cols = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<DotNode>()).ToArray();
        foreach (var n in graph.Nodes) cols[layerMap[n.Id]].Add(n);

        var labels = graph.Nodes.ToDictionary(n => n.Id, FormatTextLabel, StringComparer.Ordinal);
        var boxWidths = graph.Nodes.ToDictionary(n => n.Id, n => Math.Max(6, TerminalText.Width(labels[n.Id]) + 4), StringComparer.Ordinal);
        var colWidths = cols.Select(c => c.Count == 0 ? 6 : c.Max(n => boxWidths[n.Id])).ToArray();

        var colGaps = new int[Math.Max(0, maxLayer)];
        for (var c = 0; c < colGaps.Length; c++)
        {
            var maxLbl = forward
                .Where(e => Math.Min(layerMap[e.From], layerMap[e.To]) <= c && Math.Max(layerMap[e.From], layerMap[e.To]) > c && e.Label.Length > 0)
                .Select(e => TerminalText.Width(e.Label)).DefaultIfEmpty(0).Max();
            colGaps[c] = Math.Max(5, maxLbl + 4);
        }

        var colX = new int[maxLayer + 1];
        var cx = 0;
        for (var c = 0; c <= maxLayer; c++)
        {
            colX[c] = cx;
            cx += colWidths[c] + (c < colGaps.Length ? colGaps[c] : 0);
        }

        const int boxH = 3;
        var rowGap = self.Count > 0 ? 3 : 2;
        var maxRows = cols.Max(c => c.Count);
        var totalH = maxRows * boxH + Math.Max(0, maxRows - 1) * rowGap;

        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        for (var c = 0; c <= maxLayer; c++)
        {
            var col = cols[c];
            var colH = col.Count * boxH + Math.Max(0, col.Count - 1) * rowGap;
            var sy = (totalH - colH) / 2;
            for (var r = 0; r < col.Count; r++)
            {
                var n = col[r];
                var w = boxWidths[n.Id];
                boxes[n.Id] = new TextBox(n, c, colX[c] + (colWidths[c] - w) / 2, sy + r * (boxH + rowGap), w, boxH, labels[n.Id]);
            }
        }

        var backRows = back.Count > 0 ? back.Count * 3 + 1 : 0;
        var canvasW = Math.Max(1, cx + 2);
        var canvasH = Math.Max(1, totalH + backRows + (self.Count > 0 ? 2 : 0) + 1);
        var buf = new TextCanvas(canvasW, canvasH);

        foreach (var b in boxes.Values) DrawTextBox(buf, b);

        foreach (var e in forward)
        {
            var a = boxes[e.From];
            var b = boxes[e.To];
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            var goingRight = b.X >= a.X;
            var x1 = goingRight ? a.X + a.W : a.X - 1;
            var x2 = goingRight ? b.X - 1 : b.X + b.W;
            var hChar = e.Dashed || e.Dotted ? '┄' : '─';
            var vChar = e.Dashed || e.Dotted ? '┆' : '│';

            if (y1 == y2)
            {
                buf.DrawHLine(x1, x2, y1, hChar);
                if (e.Directed) buf.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                    buf.PutText(Math.Max(0, (x1 + x2 - TerminalText.Width(e.Label)) / 2), Math.Max(0, y1 - 1), e.Label);
            }
            else
            {
                var gapL = Math.Min(x1, x2);
                var gapR = Math.Max(x1, x2);
                var midX = goingRight
                    ? Math.Clamp(a.X + a.W + 1, gapL + 1, Math.Max(gapL + 1, gapR - 2))
                    : Math.Clamp(a.X - 2, gapL + 2, Math.Max(gapL + 2, gapR - 1));
                buf.DrawHOrdered(Math.Min(x1, midX), Math.Max(x1, midX), y1, hChar);
                buf.DrawVOrdered(midX, Math.Min(y1, y2) + 1, Math.Max(y1, y2) - 1, vChar);
                buf.Put(midX, y1, y2 > y1 ? (goingRight ? '╮' : '╭') : (goingRight ? '╯' : '╰'));
                buf.Put(midX, y2, y2 > y1 ? (goingRight ? '╰' : '╯') : (goingRight ? '╭' : '╮'));
                buf.DrawHOrdered(Math.Min(midX, x2) + (midX <= x2 ? 1 : 0), Math.Max(midX, x2) - (midX > x2 ? 1 : 0), y2, hChar);
                if (e.Directed) buf.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                {
                    var segStart = Math.Min(midX, x2) + 1;
                    var segLen = Math.Abs(x2 - midX) - 1;
                    var lx = segStart + Math.Max(1, (segLen - TerminalText.Width(e.Label)) / 2);
                    buf.PutText(lx, Math.Max(0, y2 - 1), e.Label);
                }
            }
        }

        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From];
            var b = boxes[e.To];
            var chY = totalH + 1 + i * 3;
            var sx = a.X + a.W / 2;
            var ex = b.X + b.W / 2;
            buf.DrawVLine(sx, a.Y + a.H, chY, '│');
            buf.DrawHLine(sx, ex, chY, e.Dashed ? '┄' : '─');
            buf.DrawVLine(ex, chY, b.Y + b.H, '│');
            if (e.Directed) buf.Put(ex, b.Y + b.H, '▲');
            if (e.Label.Length > 0)
                buf.PutText(Math.Max(0, (sx + ex - TerminalText.Width(e.Label)) / 2), chY + 1, e.Label);
        }

        return buf.ToLines();
    }

    private static string[] RenderTextVertical(DotGraph graph, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, self) = PartitionEdges(graph.Nodes, graph.Edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in graph.Nodes) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var rows = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<DotNode>()).ToArray();
        foreach (var n in graph.Nodes) rows[layerMap[n.Id]].Add(n);

        var leftMargin = back.Count > 0 ? back.Select(b => TerminalText.Width(b.Label) + 3).Sum() + 1 : 0;
        var labels = graph.Nodes.ToDictionary(n => n.Id, FormatTextLabel, StringComparer.Ordinal);
        var maxBoxW = Math.Max(10, maxWidth - leftMargin - 6);
        var boxWidths = graph.Nodes.ToDictionary(n => n.Id, n => Math.Clamp(TerminalText.Width(labels[n.Id]) + 4, 6, maxBoxW), StringComparer.Ordinal);

        const int boxH = 3;
        const int colGap = 3;
        const int rowGap = 3;
        var rowWidths = rows.Select(r => r.Sum(n => boxWidths[n.Id]) + Math.Max(0, r.Count - 1) * colGap).ToArray();
        var gridW = Math.Max(12, rowWidths.DefaultIfEmpty(12).Max());

        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        for (var l = 0; l <= maxLayer; l++)
        {
            var r = rows[l];
            var cx = leftMargin + Math.Max(0, (gridW - rowWidths[l]) / 2);
            var y = l * (boxH + rowGap);
            foreach (var n in r)
            {
                var w = boxWidths[n.Id];
                boxes[n.Id] = new TextBox(n, l, cx, y, w, boxH, labels[n.Id]);
                cx += w + colGap;
            }
        }

        var maxLblRight = forward.Where(e => e.Label.Length > 0).Select(e => TerminalText.Width(e.Label) + 4).DefaultIfEmpty(2).Max();
        var canvasW = Math.Max(leftMargin + gridW + maxLblRight, 12);
        var canvasH = (maxLayer + 1) * boxH + maxLayer * rowGap + (self.Count > 0 ? 2 : 0) + 1;
        var buf = new TextCanvas(canvasW, canvasH);

        foreach (var b in boxes.Values) DrawTextBox(buf, b);

        foreach (var e in forward)
        {
            var a = boxes[e.From];
            var b = boxes[e.To];
            var x1 = a.X + a.W / 2;
            var x2 = b.X + b.W / 2;
            var goingDown = b.Y >= a.Y;
            var y1 = goingDown ? a.Y + a.H : a.Y - 1;
            var y2 = goingDown ? b.Y - 1 : b.Y + b.H;
            var vChar = e.Dashed || e.Dotted ? '┆' : '│';
            var hChar = e.Dashed || e.Dotted ? '┄' : '─';

            if (x1 == x2 && !boxes.Values.Any(bx => bx != a && bx != b && bx.Layer > Math.Min(a.Layer, b.Layer) && bx.Layer < Math.Max(a.Layer, b.Layer) && x1 >= bx.X - 1 && x1 <= bx.X + bx.W))
            {
                buf.DrawVLine(x1, y1, y2, vChar);
                if (e.Directed) buf.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0) buf.PutText(x1 + 2, (y1 + y2) / 2, e.Label);
            }
            else
            {
                var midY = goingDown ? a.Y + a.H + 1 : a.Y - 2;
                buf.DrawVLine(x1, y1, midY, vChar);
                buf.DrawHLine(x1, x2, midY, hChar);
                buf.DrawVLine(x2, midY, y2, vChar);
                if (e.Directed) buf.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                    buf.PutText(Math.Max(0, (x1 + x2 - TerminalText.Width(e.Label)) / 2), midY, " " + e.Label + " ");
            }
        }

        var cursorX = 0;
        for (var i = back.Count - 1; i >= 0; i--)
        {
            var e = back[i];
            var a = boxes[e.From];
            var b = boxes[e.To];
            var lblW = TerminalText.Width(e.Label);
            var chX = cursorX + (lblW > 0 ? lblW + 1 : 0);
            cursorX = chX + 2;
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            buf.DrawHOrdered(chX + 1, a.X - 1, y1, e.Dashed ? '┄' : '─');
            buf.DrawVOrdered(chX, Math.Min(y1, y2) + 1, Math.Max(y1, y2) - 1, e.Dashed ? '┆' : '│');
            buf.Put(chX, y1, y1 >= y2 ? '╰' : '╭');
            buf.Put(chX, y2, y1 >= y2 ? '╭' : '╰');
            buf.DrawHOrdered(chX + 1, b.X - 2, y2, e.Dashed ? '┄' : '─');
            if (e.Directed) buf.Put(b.X - 1, y2, '▶');
            if (lblW > 0) buf.PutText(Math.Max(0, chX - 1 - lblW), (y1 + y2) / 2, e.Label);
        }

        return buf.ToLines();
    }

    private static string FormatTextLabel(DotNode n)
    {
        var single = string.Join(" / ", FormatDotNodeLines(n));
        return n.Shape switch
        {
            DotShape.Diamond => "◇ " + single,
            DotShape.Circle or DotShape.DoubleCircle => "● " + single,
            _ => single
        };
    }

    private static void DrawTextBox(TextCanvas canvas, TextBox box)
    {
        var rounded = box.Node.Rounded || box.Node.Shape is DotShape.Ellipse or DotShape.Diamond or DotShape.Circle or DotShape.DoubleCircle;
        var (tl, tr, bl, br) = rounded ? ('╭', '╮', '╰', '╯') : ('┌', '┐', '└', '┘');
        var inner = Math.Max(1, box.W - 2);
        var hChar = box.Node.Dashed ? '┄' : '─';
        var vChar = box.Node.Dashed ? '┆' : '│';

        canvas.Put(box.X, box.Y, tl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y, hChar);
        canvas.Put(box.X + box.W - 1, box.Y, tr);

        canvas.Put(box.X, box.Y + 1, vChar);
        var text = TerminalText.Clip(box.DisplayText, inner);
        var padL = Math.Max(0, (inner - TerminalText.Width(text)) / 2);
        canvas.PutText(box.X + 1 + padL, box.Y + 1, text);
        canvas.Put(box.X + box.W - 1, box.Y + 1, vChar);

        canvas.Put(box.X, box.Y + 2, bl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y + 2, hChar);
        canvas.Put(box.X + box.W - 1, box.Y + 2, br);
    }

    private sealed class TextCanvas
    {
        private readonly int _w;
        private readonly int _h;
        private readonly string[,] _cells;
        private readonly bool[,] _wideTrail;

        public TextCanvas(int w, int h)
        {
            _w = Math.Max(1, w);
            _h = Math.Max(1, h);
            _cells = new string[_h, _w];
            _wideTrail = new bool[_h, _w];
            for (var y = 0; y < _h; y++)
                for (var x = 0; x < _w; x++)
                    _cells[y, x] = " ";
        }

        private static bool IsBoxDrawing(char c) =>
            c is '─' or '┄' or '│' or '┆' or '┌' or '┐' or '└' or '┘' or '╭' or '╮' or '╰' or '╯' or '├' or '┤' or '┬' or '┴' or '┼';

        public void Put(int x, int y, char ch)
        {
            if ((uint)x >= (uint)_w || (uint)y >= (uint)_h) return;
            var existing = _cells[y, x];
            if (existing.Length == 1 && IsBoxDrawing(existing[0]) && IsBoxDrawing(ch))
                ch = MergeBox(existing[0], ch);
            _cells[y, x] = ch.ToString();
            _wideTrail[y, x] = false;
        }

        private static char MergeBox(char a, char b)
        {
            if (a == b) return a;
            if ((a is '─' or '┄' && b is '│' or '┆') || (b is '─' or '┄' && a is '│' or '┆')) return '┼';
            if ((a is '╮' && b is '╯') || (b is '╮' && a is '╯')) return '┤';
            if ((a is '╭' && b is '╰') || (b is '╭' && a is '╰')) return '├';
            if ((a is '╭' && b is '╮') || (b is '╭' && a is '╮')) return '┬';
            if ((a is '╰' && b is '╯') || (b is '╰' && a is '╯')) return '┴';
            return b;
        }

        public void PutText(int x, int y, string text)
        {
            if ((uint)y >= (uint)_h || string.IsNullOrEmpty(text)) return;
            var col = x;
            foreach (var rune in text.EnumerateRunes())
            {
                var s = rune.ToString();
                var rw = Math.Max(1, TerminalText.GlyphWidth(s));
                if (col + rw > _w) break;
                if (col >= 0)
                {
                    _cells[y, col] = s;
                    _wideTrail[y, col] = false;
                    for (var k = 1; k < rw; k++) { _cells[y, col + k] = ""; _wideTrail[y, col + k] = true; }
                }
                col += rw;
            }
        }

        public void DrawHLine(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h) return;
            for (var x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++) Put(x, y, ch);
        }

        public void DrawHOrdered(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h || x1 > x2) return;
            for (var x = x1; x <= x2; x++) Put(x, y, ch);
        }

        public void DrawVLine(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w) return;
            for (var y = Math.Min(y1, y2); y <= Math.Max(y1, y2); y++) Put(x, y, ch);
        }

        public void DrawVOrdered(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w || y1 > y2) return;
            for (var y = y1; y <= y2; y++) Put(x, y, ch);
        }

        public string[] ToLines()
        {
            var list = new List<string>(_h);
            var sb = new StringBuilder(_w);
            for (var y = 0; y < _h; y++)
            {
                sb.Clear();
                for (var x = 0; x < _w; x++)
                {
                    if (_wideTrail[y, x]) continue;
                    var cell = _cells[y, x];
                    if (cell.Length > 0) sb.Append(cell);
                }
                list.Add(sb.ToString().TrimEnd());
            }
            while (list.Count > 0 && list[^1].Length == 0) list.RemoveAt(list.Count - 1);
            while (list.Count > 0 && list[0].Length == 0) list.RemoveAt(0);
            return list.ToArray();
        }


    }
}
