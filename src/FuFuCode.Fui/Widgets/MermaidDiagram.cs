using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FuFuCode.Fui;

// Pure-C# 2D Unicode box-drawing Mermaid renderer supporting flowchart/graph (TD/TB/LR/RL/BT),
// sequenceDiagram, stateDiagram[-v2], classDiagram, erDiagram, xychart[-beta], pie, gantt, mindmap, and timeline.
// Uses display-cell-accurate placement so CJK labels keep crisp aligned borders and lifelines.
internal static partial class MermaidDiagram
{
    private const int MaxSourceLength = 8192;
    private const int MaxLines = 160;
    private const int MaxNodes = 48;
    private const int MaxEdges = 96;

    private enum NodeShape { Default, Square, Round, Diamond, Stadium, Circle }

    private sealed class Node(string id)
    {
        public string Id { get; } = id;
        public string Label { get; set; } = "";
        public NodeShape Shape { get; set; }
        public string? Subgraph { get; set; }
    }

    private sealed record SubgraphDef(string Id, string Title, string? ParentId);

    private sealed record Edge(Node From, Node To, string Label, bool Dashed = false, bool Bidirectional = false);

    [GeneratedRegex(@"^Note\s+(left of|right of|over)\s+([^:]+)\s*:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeqNoteRegex();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(w|d|h|m|s)$", RegexOptions.IgnoreCase)]
    private static partial Regex GanttDurationRegex();

    [GeneratedRegex(@"^([A-Za-z0-9_.\-]+)\s*\[(.+)\]$")]
    private static partial Regex SubgraphIdTitleRegex();

    internal static bool TryRender(string source, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        if (width < 12)
        {
            reason = "窗口宽度不足";
            return false;
        }
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            reason = "图表内容为空或超出限制";
            return false;
        }

        var rawLines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var lines = new List<string>();
        var indentedLines = new List<string>();
        foreach (var raw in rawLines)
        {
            var uncommented = StripComment(raw);
            var trimmed = uncommented.Trim();
            if (trimmed.Length == 0) continue;
            lines.Add(trimmed);
            indentedLines.Add(uncommented.Replace("\t", "  ", StringComparison.Ordinal).TrimEnd());
            if (lines.Count > MaxLines)
            {
                reason = "图表行数超出限制";
                return false;
            }
        }
        if (lines.Count == 0)
        {
            reason = "缺少图表头部";
            return false;
        }

        var header = lines[0];
        if (header.Equals("sequenceDiagram", StringComparison.OrdinalIgnoreCase))
            return TryRenderSequence(lines, width, out output, out reason);
        if (header.StartsWith("stateDiagram", StringComparison.OrdinalIgnoreCase))
            return TryRenderState(lines, width, out output, out reason);
        if (header.Equals("classDiagram", StringComparison.OrdinalIgnoreCase))
            return TryRenderClass(lines, width, out output, out reason);
        if (header.Equals("erDiagram", StringComparison.OrdinalIgnoreCase))
            return TryRenderEr(lines, width, out output, out reason);
        if (header.StartsWith("xychart", StringComparison.OrdinalIgnoreCase))
            return TryRenderXyChart(lines, width, out output, out reason);
        if (header.StartsWith("pie", StringComparison.OrdinalIgnoreCase))
            return TryRenderPie(lines, width, out output, out reason);
        if (header.Equals("gantt", StringComparison.OrdinalIgnoreCase))
            return TryRenderGantt(lines, width, out output, out reason);
        if (header.Equals("mindmap", StringComparison.OrdinalIgnoreCase))
            return TryRenderMindmap(indentedLines, width, out output, out reason);
        if (header.Equals("timeline", StringComparison.OrdinalIgnoreCase))
            return TryRenderTimeline(lines, width, out output, out reason);
        if (header.StartsWith("gitGraph", StringComparison.OrdinalIgnoreCase))
            return TryRenderGitGraph(lines, width, out output, out reason);
        if (header.Equals("journey", StringComparison.OrdinalIgnoreCase))
            return TryRenderJourney(lines, width, out output, out reason);
        if (header.Equals("quadrantChart", StringComparison.OrdinalIgnoreCase))
            return TryRenderQuadrantChart(lines, width, out output, out reason);
        if (header.Equals("sankey-beta", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("sankey", StringComparison.OrdinalIgnoreCase))
            return TryRenderSankey(lines, width, out output, out reason);
        if (header.Equals("block-beta", StringComparison.OrdinalIgnoreCase) ||
            header.Equals("block", StringComparison.OrdinalIgnoreCase))
            return TryRenderBlockDiagram(lines, width, out output, out reason);

        if (!TryHeader(header, out var direction))
        {
            reason = "不支持的 Mermaid 图表类型：" + header;
            return false;
        }

        return TryRenderFlowchart(lines, direction, width, out output, out reason);
    }

    // ───────────────────────── Flowchart / Graph ─────────────────────────

    private static bool TryRenderFlowchart(List<string> lines, string direction, int width,
        out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        var order = new List<Node>();
        var edges = new List<Edge>();
        var subgraphs = new Dictionary<string, SubgraphDef>(StringComparer.Ordinal);
        var subgraphOrder = new List<SubgraphDef>();
        var subgraphStack = new Stack<string>();

        for (var i = 1; i < lines.Count; i++)
        {
            foreach (var part in SplitSemicolons(lines[i]))
            {
                var stmt = part.Trim();
                if (stmt.Length == 0) continue;
                var first = FirstWord(stmt);
                if (first.Equals("subgraph", StringComparison.OrdinalIgnoreCase))
                {
                    var (sgId, sgTitle) = ParseSubgraphHeader(stmt.Length > 8 ? stmt[8..] : "");
                    var parentId = subgraphStack.Count > 0 ? subgraphStack.Peek() : null;
                    if (!subgraphs.TryGetValue(sgId, out var sg))
                    {
                        sg = new SubgraphDef(sgId, sgTitle, parentId);
                        subgraphs[sgId] = sg;
                        subgraphOrder.Add(sg);
                    }
                    subgraphStack.Push(sgId);
                    continue;
                }
                if (first.Equals("end", StringComparison.OrdinalIgnoreCase))
                {
                    if (subgraphStack.Count > 0) subgraphStack.Pop();
                    continue;
                }
                if (first.Equals("classDef", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("class", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("linkStyle", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("click", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("direction", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("accTitle", StringComparison.OrdinalIgnoreCase) ||
                    first.Equals("accDescr", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var activeSubgraph = subgraphStack.Count > 0 ? subgraphStack.Peek() : null;
                if (!TryParseFlowStatement(stmt, nodes, order, edges, activeSubgraph, out reason))
                    return false;
                if (order.Count > MaxNodes || edges.Count > MaxEdges)
                {
                    reason = "节点或连线数超出上限";
                    return false;
                }
            }
        }

        if (order.Count == 0)
        {
            reason = "没有解析到节点";
            return false;
        }

        var isHorizontal = direction is "LR" or "RL";
        var primary = isHorizontal
            ? RenderFlowHorizontal(order, edges, subgraphOrder, reversed: direction == "RL", width)
            : RenderFlowVertical(order, edges, subgraphOrder, reversed: direction == "BT", width);

        var primaryMax = primary.Length == 0 ? 0 : primary.Max(s => TerminalText.Width(s));
        string[] chosen = primary;
        if (isHorizontal && primaryMax > width)
        {
            var vertical = RenderFlowVertical(order, edges, subgraphOrder, reversed: false, width);
            var verticalMax = vertical.Length == 0 ? 0 : vertical.Max(s => TerminalText.Width(s));
            if (verticalMax <= width || verticalMax < primaryMax)
                chosen = vertical;
        }

        output = chosen.Select(line => TerminalText.Clip(line, width)).ToArray();
        return output.Length > 0;
    }

    private static (string Id, string Title) ParseSubgraphHeader(string rawRest)
    {
        var rest = rawRest.Trim();
        if (rest.Length == 0) return ("__sg", "分组");
        var idMatch = SubgraphIdTitleRegex().Match(rest);
        if (idMatch.Success)
        {
            var id = idMatch.Groups[1].Value.Trim();
            var title = CleanLabel(idMatch.Groups[2].Value).Trim('"');
            return (id, title.Length > 0 ? title : id);
        }
        var clean = CleanLabel(rest).Trim('"');
        return (clean, clean);
    }

    private sealed record FlowBox(Node Node, int Layer, int Rank, int X, int Y, int W, int H, string DisplayText);

    private static (Dictionary<string, int> Layers, List<Edge> ForwardEdges, List<Edge> BackEdges, List<Edge> SelfLoops)
        AssignLayers(List<Node> order, List<Edge> edges)
    {
        var outgoing = order.ToDictionary(n => n.Id, _ => new List<Edge>(), StringComparer.Ordinal);
        var selfLoops = new List<Edge>();
        var nonSelf = new List<Edge>();
        foreach (var e in edges)
        {
            if (e.From.Id == e.To.Id)
            {
                selfLoops.Add(e);
            }
            else
            {
                outgoing[e.From.Id].Add(e);
                nonSelf.Add(e);
            }
        }

        // Identify back-edges via DFS so cycles (like G --> C or Failed --> Planning) become clean feedback edges.
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unvisited, 1=visiting, 2=done
        var backSet = new HashSet<int>();
        var edgeIndex = new Dictionary<Edge, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < nonSelf.Count; i++) edgeIndex[nonSelf[i]] = i;

        void Dfs(Node u)
        {
            state[u.Id] = 1;
            foreach (var e in outgoing[u.Id])
            {
                var s = state.GetValueOrDefault(e.To.Id);
                if (s == 1)
                    backSet.Add(edgeIndex[e]);
                else if (s == 0)
                    Dfs(e.To);
            }
            state[u.Id] = 2;
        }

        foreach (var n in order)
            if (state.GetValueOrDefault(n.Id) == 0) Dfs(n);

        var forward = new List<Edge>();
        var back = new List<Edge>();
        for (var i = 0; i < nonSelf.Count; i++)
        {
            if (backSet.Contains(i)) back.Add(nonSelf[i]);
            else forward.Add(nonSelf[i]);
        }

        // Longest-path layering on the DAG of forward edges.
        var layer = order.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
        var changed = true;
        for (var iter = 0; iter < order.Count + 1 && changed; iter++)
        {
            changed = false;
            foreach (var e in forward)
            {
                var next = layer[e.From.Id] + 1;
                if (next > layer[e.To.Id])
                {
                    layer[e.To.Id] = next;
                    changed = true;
                }
            }
        }
        return (layer, forward, back, selfLoops);
    }

    private static string[] RenderFlowHorizontal(List<Node> order, List<Edge> edges, List<SubgraphDef> subgraphs,
        bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, selfLoops) = AssignLayers(order, edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in order) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var columns = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<Node>()).ToArray();
        foreach (var n in order) columns[layerMap[n.Id]].Add(n);
        for (var c = 0; c <= maxLayer; c++) GroupBySubgraph(columns[c]);

        var selfByNode = selfLoops.GroupBy(e => e.From.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var texts = order.ToDictionary(n => n.Id, FormatNodeLabel, StringComparer.Ordinal);
        var boxWidths = order.ToDictionary(n => n.Id, n => Math.Max(6, TerminalText.Width(texts[n.Id]) + 4), StringComparer.Ordinal);
        var colWidths = columns.Select(col => col.Count == 0 ? 6 : col.Max(n => boxWidths[n.Id])).ToArray();

        // Compute horizontal gap between adjacent columns based on labels and subgraph boundaries.
        var colGaps = new int[Math.Max(0, maxLayer)];
        for (var c = 0; c < colGaps.Length; c++)
        {
            var maxLabel = 0;
            foreach (var e in forward)
            {
                var lf = layerMap[e.From.Id];
                var lt = layerMap[e.To.Id];
                if (Math.Min(lf, lt) <= c && Math.Max(lf, lt) > c && e.Label.Length > 0)
                    maxLabel = Math.Max(maxLabel, TerminalText.Width(e.Label));
            }
            var crossesSg = columns[c].Any(n => n.Subgraph is not null) || columns[c + 1].Any(n => n.Subgraph is not null);
            var sameSg = columns[c].Count > 0 && columns[c + 1].Count > 0 &&
                columns[c].All(a => columns[c + 1].All(b => string.Equals(a.Subgraph, b.Subgraph, StringComparison.Ordinal)));
            var minSgGap = crossesSg && !sameSg ? 7 : 5;
            colGaps[c] = Math.Max(minSgGap, maxLabel + 4);
        }

        var hasSubgraphs = subgraphs.Count > 0 && order.Any(n => n.Subgraph is not null);
        var leftMargin = hasSubgraphs ? 2 : 0;
        var topMargin = hasSubgraphs ? 2 : 0;

        var colX = new int[maxLayer + 1];
        var cursorX = leftMargin;
        for (var c = 0; c <= maxLayer; c++)
        {
            colX[c] = cursorX;
            cursorX += colWidths[c] + (c < colGaps.Length ? colGaps[c] : 0);
        }

        const int boxH = 3;
        var hasSelfLoopInRow = selfLoops.Count > 0;
        var rowGap = hasSelfLoopInRow ? 3 : (hasSubgraphs ? 3 : 2);
        var maxRowsInCol = columns.Max(c => c.Count);
        var totalGridH = maxRowsInCol * boxH + Math.Max(0, maxRowsInCol - 1) * rowGap;

        var boxes = new Dictionary<string, FlowBox>(StringComparer.Ordinal);
        for (var c = 0; c <= maxLayer; c++)
        {
            var col = columns[c];
            var colH = col.Count * boxH + Math.Max(0, col.Count - 1) * rowGap;
            var startY = topMargin + (totalGridH - colH) / 2;
            for (var r = 0; r < col.Count; r++)
            {
                var n = col[r];
                var w = boxWidths[n.Id];
                var x = colX[c] + (colWidths[c] - w) / 2;
                var y = startY + r * (boxH + rowGap);
                boxes[n.Id] = new(n, c, r, x, y, w, boxH, texts[n.Id]);
            }
        }

        var skipForward = new List<Edge>();
        var directForward = new List<Edge>();
        foreach (var e in forward)
        {
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            if (Math.Abs(b.Layer - a.Layer) >= 2 && IsHorizontalLineBlocked(boxes.Values, a, b))
                skipForward.Add(e);
            else
                directForward.Add(e);
        }

        var topChannels = skipForward.Count > 0 ? skipForward.Count * 2 + 1 : 0;
        if (topChannels > 0)
        {
            foreach (var kv in boxes.ToList())
                boxes[kv.Key] = kv.Value with { Y = kv.Value.Y + topChannels };
            topMargin += topChannels;
        }

        var gridBottom = boxes.Values.Max(b => b.Y + b.H);
        var sgExtraBottom = hasSubgraphs ? 2 : 0;
        var backChannels = back.Count > 0 ? back.Count * 3 + 2 : 0;
        var selfExtraBottom = selfLoops.Count > 0 ? 3 : 0;
        var canvasW = Math.Max(1, cursorX + (hasSubgraphs ? 4 : 2));
        var canvasH = Math.Max(1, gridBottom + sgExtraBottom + Math.Max(backChannels, selfExtraBottom) + 1);

        // Ensure subgraph frame titles fit horizontally.
        foreach (var sg in subgraphs)
        {
            var members = boxes.Values.Where(b => string.Equals(b.Node.Subgraph, sg.Id, StringComparison.Ordinal)).ToList();
            if (members.Count > 0)
                canvasW = Math.Max(canvasW, members.Min(b => b.X) + TerminalText.Width(sg.Title) + 8);
        }

        var canvas = new Canvas(canvasW, canvasH);
        var occupiedLabels = new List<(int X1, int X2, int Y)>();

        DrawSubgraphFrames(canvas, subgraphs, boxes.Values.ToList(), occupiedLabels);

        foreach (var box in boxes.Values)
            DrawNodeBox(canvas, box);

        // Self-loops in LR mode: tucked cleanly below each box.
        foreach (var (nodeId, loops) in selfByNode)
        {
            var a = boxes[nodeId];
            var loopY = a.Y + a.H;
            var lx = a.X + 1;
            var rx = Math.Max(lx + 3, a.X + a.W - 2);
            canvas.Put(lx, loopY, '╰');
            canvas.DrawHLine(lx + 1, rx - 1, loopY, '─');
            canvas.Put(rx, loopY, '╯');
            canvas.Put(lx, a.Y + a.H - 1, '┬');
            canvas.Put(rx, a.Y + a.H - 1, '▲');
            var lbl = string.Join("/", loops.Select(l => l.Label).Where(s => s.Length > 0));
            if (lbl.Length > 0)
                PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, lx, loopY + 1, lbl);
        }

        var branchSlot = new Dictionary<int, int>();
        foreach (var e in directForward)
        {
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            var goingRight = b.X >= a.X;
            var x1 = goingRight ? a.X + a.W : a.X - 1;
            var x2 = goingRight ? b.X - 1 : b.X + b.W;
            var hChar = e.Dashed ? '┄' : '─';

            if (y1 == y2)
            {
                canvas.DrawHLine(x1, x2, y1, hChar);
                canvas.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Bidirectional) canvas.Put(x1, y1, goingRight ? '◀' : '▶');
                if (e.Label.Length > 0)
                {
                    var lx = (x1 + x2 - TerminalText.Width(e.Label)) / 2;
                    var ly = y1 > 0 ? y1 - 1 : y1;
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, Math.Max(0, lx), ly, e.Label);
                }
            }
            else
            {
                var gapLeft = Math.Min(x1, x2);
                var gapRight = Math.Max(x1, x2);
                var slot = branchSlot.GetValueOrDefault(a.Layer);
                branchSlot[a.Layer] = slot + 1;
                var midX = goingRight
                    ? Math.Clamp(a.X + a.W + 1 + (slot % 2), gapLeft + 1, Math.Max(gapLeft + 1, gapRight - 2))
                    : Math.Clamp(a.X - 2 - (slot % 2), gapLeft + 2, Math.Max(gapLeft + 2, gapRight - 1));
                canvas.DrawHLine(x1, midX, y1, hChar);
                canvas.DrawVLine(midX, y1, y2, e.Dashed ? '┆' : '│');
                canvas.DrawHLine(midX, x2, y2, hChar);
                canvas.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                {
                    var segStart = Math.Min(midX, x2) + 1;
                    var segLen = Math.Abs(x2 - midX) - 1;
                    var labelW = TerminalText.Width(e.Label);
                    var lx = segStart + Math.Max(0, (segLen - labelW) / 2);
                    var ly = y2 > 0 ? y2 - 1 : y2;
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, lx, ly, e.Label);
                }
            }
        }

        // Skip-layer forward edges routed along top channels above all boxes.
        for (var i = 0; i < skipForward.Count; i++)
        {
            var e = skipForward[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var channelY = 1 + i * 2;
            var exitX = a.Rank == 0 ? a.X + a.W / 2 : a.X + a.W + 1;
            var entryX = b.Rank == 0 ? b.X + b.W / 2 : b.X - 2;
            if (a.Rank != 0) canvas.DrawHOrdered(a.X + a.W, exitX, a.Y + 1, '─');
            canvas.DrawVOrdered(exitX, channelY + 1, a.Rank == 0 ? a.Y - 1 : a.Y + 1, '│');
            canvas.DrawHLine(exitX, entryX, channelY, e.Dashed ? '┄' : '─');
            canvas.Put(exitX, channelY, exitX <= entryX ? '╭' : '╮');
            canvas.Put(entryX, channelY, exitX <= entryX ? '╮' : '╭');
            if (b.Rank == 0)
            {
                canvas.DrawVOrdered(entryX, channelY + 1, b.Y - 1, '│');
                canvas.Put(entryX, b.Y - 1, '▼');
            }
            else
            {
                canvas.DrawVOrdered(entryX, channelY + 1, b.Y + 1, '│');
                canvas.DrawHOrdered(entryX, b.X - 1, b.Y + 1, '─');
                canvas.Put(b.X - 1, b.Y + 1, '▶');
            }
            if (e.Label.Length > 0)
            {
                var lx = (exitX + entryX - TerminalText.Width(e.Label)) / 2;
                PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, Math.Max(0, lx), Math.Max(0, channelY - 1), e.Label);
            }
        }

        // Back-edges routed along dedicated bottom channels outside all boxes.
        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var channelY = gridBottom + sgExtraBottom + 1 + i * 3;
            var exitClear = !boxes.Values.Any(box => box != a && box.X < a.X + a.W && box.X + box.W > a.X && box.Y > a.Y);
            var entryClear = !boxes.Values.Any(box => box != b && box.X < b.X + b.W && box.X + box.W > b.X && box.Y > b.Y);
            var startX = exitClear ? a.X + a.W / 2 : a.X + a.W + 1;
            var endX = entryClear ? b.X + b.W / 2 : b.X - 2;
            var startY = exitClear ? a.Y + a.H : a.Y + 1;
            var endY = entryClear ? b.Y + b.H : b.Y + 1;
            if (!exitClear) canvas.DrawHOrdered(a.X + a.W, startX, a.Y + 1, '─');
            canvas.DrawVOrdered(startX, startY, channelY - 1, '│');
            canvas.DrawHOrdered(Math.Min(startX, endX) + 1, Math.Max(startX, endX) - 1, channelY, '─');
            canvas.Put(startX, channelY, startX >= endX ? '╯' : '╰');
            canvas.Put(endX, channelY, startX >= endX ? '╰' : '╯');
            canvas.DrawVOrdered(endX, endY, channelY - 1, '│');
            if (entryClear)
            {
                canvas.Put(endX, endY, '▲');
            }
            else
            {
                canvas.DrawHOrdered(endX, b.X - 1, b.Y + 1, '─');
                canvas.Put(b.X - 1, b.Y + 1, '▶');
            }
            if (e.Label.Length > 0)
            {
                var lx = (startX + endX - TerminalText.Width(e.Label)) / 2;
                PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, Math.Max(0, lx), channelY + 1, e.Label);
            }
        }

        return canvas.ToLines();
    }

    private static string[] RenderFlowVertical(List<Node> order, List<Edge> edges, List<SubgraphDef> subgraphs,
        bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, selfLoops) = AssignLayers(order, edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in order) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var rows = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<Node>()).ToArray();
        foreach (var n in order) rows[layerMap[n.Id]].Add(n);
        for (var l = 0; l <= maxLayer; l++) GroupBySubgraph(rows[l]);

        var selfByNode = selfLoops.GroupBy(e => e.From.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var selfReserveW = order.ToDictionary(n => n.Id, n =>
        {
            if (!selfByNode.TryGetValue(n.Id, out var loops)) return 0;
            var maxLbl = loops.Select(l => TerminalText.Width(l.Label)).DefaultIfEmpty(0).Max();
            return 4 + (maxLbl > 0 ? maxLbl + 1 : 0);
        }, StringComparer.Ordinal);

        // Compute left margin channels for back-edges so trunk + label stay strictly outside all boxes.
        var backLanes = new (int LabelX, int ChannelX, string Label)[back.Count];
        var leftCursor = 0;
        for (var i = back.Count - 1; i >= 0; i--)
        {
            var lbl = back[i].Label;
            var lblW = TerminalText.Width(lbl);
            var labelX = leftCursor;
            var channelX = leftCursor + (lblW > 0 ? lblW + 1 : 0);
            backLanes[i] = (labelX, channelX, lbl);
            leftCursor = channelX + 2;
        }
        var hasSubgraphs = subgraphs.Count > 0 && order.Any(n => n.Subgraph is not null);
        var leftMargin = leftCursor > 0 ? leftCursor + (hasSubgraphs ? 2 : 1) : (hasSubgraphs ? 2 : 0);
        if (leftMargin > Math.Max(8, maxWidth / 3))
        {
            var availLeft = Math.Max(4, maxWidth / 3);
            var scale = (double)availLeft / leftMargin;
            for (var i = 0; i < backLanes.Length; i++)
            {
                var ch = Math.Clamp((int)Math.Floor(backLanes[i].ChannelX * scale), i * 2, availLeft - 2);
                backLanes[i] = (Math.Max(0, ch - Math.Max(0, TerminalText.Width(backLanes[i].Label)) - 1), ch, backLanes[i].Label);
            }
            leftMargin = availLeft;
        }

        var texts = order.ToDictionary(n => n.Id, FormatNodeLabel, StringComparer.Ordinal);
        var maxBoxBudget = Math.Max(10, maxWidth - leftMargin - 8);
        var boxWidths = order.ToDictionary(n => n.Id,
            n => Math.Clamp(TerminalText.Width(texts[n.Id]) + 4, 6, maxBoxBudget), StringComparer.Ordinal);

        const int boxH = 3;
        const int baseColGap = 3;

        // Determine per-layer subgraph spans for vertical spacing.
        var sgLayerMin = new Dictionary<string, int>(StringComparer.Ordinal);
        var sgLayerMax = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var n in order)
        {
            if (n.Subgraph is null) continue;
            var l = layerMap[n.Id];
            sgLayerMin[n.Subgraph] = sgLayerMin.TryGetValue(n.Subgraph, out var mn) ? Math.Min(mn, l) : l;
            sgLayerMax[n.Subgraph] = sgLayerMax.TryGetValue(n.Subgraph, out var mx) ? Math.Max(mx, l) : l;
        }

        var topMargin = sgLayerMin.Values.Any(v => v == 0) ? 2 : 0;
        var rowGaps = new int[Math.Max(0, maxLayer)];
        for (var l = 0; l < rowGaps.Length; l++)
        {
            var endsHere = sgLayerMax.Values.Any(v => v == l);
            var startsNext = sgLayerMin.Values.Any(v => v == l + 1);
            rowGaps[l] = (endsHere && startsNext) ? 5 : (endsHere || startsNext) ? 4 : 3;
        }

        var rowWidths = new int[maxLayer + 1];
        for (var l = 0; l <= maxLayer; l++)
        {
            var r = rows[l];
            var wSum = 0;
            for (var c = 0; c < r.Count; c++)
            {
                wSum += boxWidths[r[c].Id] + selfReserveW[r[c].Id];
                if (c < r.Count - 1)
                {
                    var crossesSg = !string.Equals(r[c].Subgraph, r[c + 1].Subgraph, StringComparison.Ordinal) &&
                        (r[c].Subgraph is not null || r[c + 1].Subgraph is not null);
                    wSum += crossesSg ? 7 : baseColGap;
                }
            }
            rowWidths[l] = wSum;
        }
        var gridW = Math.Max(12, rowWidths.DefaultIfEmpty(12).Max());

        var boxes = new Dictionary<string, FlowBox>(StringComparer.Ordinal);
        var curY = topMargin;
        for (var l = 0; l <= maxLayer; l++)
        {
            var r = rows[l];
            var startX = leftMargin + Math.Max(0, (gridW - rowWidths[l]) / 2);
            var cx = startX;
            for (var c = 0; c < r.Count; c++)
            {
                var n = r[c];
                var w = boxWidths[n.Id];
                boxes[n.Id] = new(n, l, c, cx, curY, w, boxH, texts[n.Id]);
                cx += w + selfReserveW[n.Id];
                if (c < r.Count - 1)
                {
                    var crossesSg = !string.Equals(r[c].Subgraph, r[c + 1].Subgraph, StringComparison.Ordinal) &&
                        (r[c].Subgraph is not null || r[c + 1].Subgraph is not null);
                    cx += crossesSg ? 7 : baseColGap;
                }
            }
            if (l < rowGaps.Length) curY += boxH + rowGaps[l];
        }

        // Partition forward edges into direct vs corridor-routed (when vertical path hits intermediate boxes).
        var directForward = new List<Edge>();
        var corridorForward = new List<Edge>();
        foreach (var e in forward)
        {
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            if (a.Layer == b.Layer && Math.Abs(a.Rank - b.Rank) > 1)
                corridorForward.Add(e);
            else if (Math.Abs(b.Layer - a.Layer) >= 2 && IsVerticalPathBlocked(boxes.Values, a, b))
                corridorForward.Add(e);
            else
                directForward.Add(e);
        }

        // Assign non-overlapping right-side corridors for blocked skip-layer forward edges.
        var corridorSpecs = new List<(Edge Edge, int CorridorX)>();
        var gridRightEdge = boxes.Values.Max(b => b.X + b.W + selfReserveW[b.Node.Id]);
        for (var i = 0; i < corridorForward.Count; i++)
        {
            var e = corridorForward[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var minL = Math.Min(a.Layer, b.Layer);
            var maxL = Math.Max(a.Layer, b.Layer);
            var spanRight = boxes.Values
                .Where(bx => bx.Layer >= minL && bx.Layer <= maxL)
                .Max(bx => bx.X + bx.W + selfReserveW[bx.Node.Id]);
            var baseCorridor = Math.Max(spanRight + 2, gridRightEdge + 1) + i * 3;
            corridorSpecs.Add((e, baseCorridor));
        }

        var bottomGridY = boxes.Values.Max(b => b.Y + b.H);
        var sgBottomExtra = sgLayerMax.Values.Any(v => v == maxLayer) ? 2 : 0;
        var backBottomExtra = back.Any(e => boxes[e.From.Id].Layer == maxLayer || boxes[e.To.Id].Layer == maxLayer) ? 2 : 0;
        var maxRightCorridor = corridorSpecs.Count > 0 ? corridorSpecs.Max(c => c.CorridorX) + 3 : 0;
        var canvasW = Math.Max(leftMargin + gridW + (hasSubgraphs ? 4 : 2), maxRightCorridor);
        foreach (var sg in subgraphs)
        {
            var members = boxes.Values.Where(b => string.Equals(b.Node.Subgraph, sg.Id, StringComparison.Ordinal)).ToList();
            if (members.Count > 0)
                canvasW = Math.Max(canvasW, members.Min(b => b.X) + TerminalText.Width(sg.Title) + 8);
        }
        // Account for direct edge labels next to single-column edges.
        foreach (var e in directForward)
        {
            if (e.Label.Length == 0) continue;
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            if (a.X + a.W / 2 == b.X + b.W / 2)
                canvasW = Math.Max(canvasW, a.X + a.W / 2 + 3 + TerminalText.Width(e.Label));
        }

        var canvasH = bottomGridY + Math.Max(sgBottomExtra, backBottomExtra) + 1;
        var canvas = new Canvas(Math.Max(1, canvasW), Math.Max(1, canvasH));
        var occupiedLabels = new List<(int X1, int X2, int Y)>();

        DrawSubgraphFrames(canvas, subgraphs, boxes.Values.ToList(), occupiedLabels);

        foreach (var box in boxes.Values)
            DrawNodeBox(canvas, box);

        // Self-loops on the right side of each node (within reserved space).
        foreach (var (nodeId, loops) in selfByNode)
        {
            var a = boxes[nodeId];
            var rx = a.X + a.W + 2;
            canvas.Put(a.X + a.W, a.Y, '─');
            canvas.Put(a.X + a.W + 1, a.Y, '─');
            canvas.Put(rx, a.Y, '╮');
            canvas.Put(rx, a.Y + 1, '│');
            canvas.Put(a.X + a.W, a.Y + 2, '◀');
            canvas.Put(a.X + a.W + 1, a.Y + 2, '─');
            canvas.Put(rx, a.Y + 2, '╯');
            var lbl = string.Join("/", loops.Select(l => l.Label).Where(s => s.Length > 0));
            if (lbl.Length > 0)
                PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, rx + 2, a.Y + 1, lbl);
        }

        // Direct forward edges (adjacent layers or clear vertical corridors).
        foreach (var e in directForward)
        {
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var x1 = a.X + a.W / 2;
            var x2 = b.X + b.W / 2;
            var vChar = e.Dashed ? '┆' : '│';
            var hChar = e.Dashed ? '┄' : '─';

            if (a.Layer == b.Layer)
            {
                var goingRight = b.X >= a.X;
                var sx = goingRight ? a.X + a.W : a.X - 1;
                var ex = goingRight ? b.X - 1 : b.X + b.W;
                var y = a.Y + 1;
                canvas.DrawHLine(sx, ex, y, hChar);
                canvas.Put(ex, y, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, Math.Min(sx, ex) + 1, Math.Max(0, y - 1), e.Label);
                continue;
            }

            var goingDown = b.Y >= a.Y;
            var y1 = goingDown ? a.Y + a.H : a.Y - 1;
            var y2 = goingDown ? b.Y - 1 : b.Y + b.H;

            if (x1 == x2)
            {
                canvas.DrawVLine(x1, y1, y2, vChar);
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                {
                    var ly = (y1 + y2) / 2;
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, x1 + 2, ly, e.Label);
                }
            }
            else
            {
                var midY = goingDown
                    ? (a.Y + a.H + b.Y - 1) / 2
                    : (b.Y + b.H + a.Y - 1) / 2;
                if (goingDown)
                {
                    canvas.DrawVOrdered(x1, y1, midY - 1, vChar);
                    canvas.DrawHOrdered(Math.Min(x1, x2) + 1, Math.Max(x1, x2) - 1, midY, hChar);
                    canvas.DrawVOrdered(x2, midY + 1, y2, vChar);
                }
                else
                {
                    canvas.DrawVOrdered(x1, midY + 1, y1, vChar);
                    canvas.DrawHOrdered(Math.Min(x1, x2) + 1, Math.Max(x1, x2) - 1, midY, hChar);
                    canvas.DrawVOrdered(x2, y2, midY - 1, vChar);
                }
                canvas.Put(x1, midY, goingDown ? (x2 > x1 ? '╰' : '╯') : (x2 > x1 ? '╭' : '╮'));
                canvas.Put(x2, midY, goingDown ? (x2 > x1 ? '╮' : '╭') : (x2 > x1 ? '╯' : '╰'));
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                {
                    var segW = Math.Abs(x2 - x1) - 1;
                    var lblW = TerminalText.Width(e.Label);
                    if (segW >= lblW + 2)
                    {
                        var lx = Math.Min(x1, x2) + 1 + (segW - lblW) / 2;
                        PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, lx, midY, " " + e.Label + " ");
                    }
                    else
                    {
                        var ly = goingDown ? Math.Min(y2, midY + 1) : Math.Max(y2, midY - 1);
                        PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, x2 + 2, ly, e.Label);
                    }
                }
            }
        }

        // Corridor-routed skip-layer forward edges (never slice through intermediate boxes).
        for (var i = 0; i < corridorSpecs.Count; i++)
        {
            var (e, corridorX) = corridorSpecs[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var vChar = e.Dashed ? '┆' : '│';
            var hChar = e.Dashed ? '┄' : '─';
            var goingDown = b.Y >= a.Y;

            var exitClearRight = !boxes.Values.Any(bx => bx != a && bx.Layer == a.Layer && bx.X >= a.X + a.W) &&
                !selfByNode.ContainsKey(a.Node.Id);
            var entryClearRight = !boxes.Values.Any(bx => bx != b && bx.Layer == b.Layer && bx.X >= b.X + b.W) &&
                !selfByNode.ContainsKey(b.Node.Id);

            int exitY;
            if (exitClearRight)
            {
                exitY = a.Y + 1;
                canvas.DrawHOrdered(a.X + a.W, corridorX - 1, exitY, hChar);
                if (e.Label.Length > 0)
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, a.X + a.W + 2, exitY, " " + e.Label + " ");
            }
            else
            {
                exitY = goingDown ? a.Y + a.H : Math.Max(0, a.Y - 1);
                var sx = a.X + a.W / 2;
                canvas.DrawHOrdered(sx + 1, corridorX - 1, exitY, hChar);
                canvas.Put(sx, exitY, goingDown ? '╰' : '╭');
                if (e.Label.Length > 0)
                    PlaceSafeLabel(canvas, boxes.Values, occupiedLabels, sx + 2, exitY, " " + e.Label + " ");
            }

            int entryY;
            if (entryClearRight)
            {
                entryY = b.Y + 1;
                canvas.DrawHOrdered(b.X + b.W + 1, corridorX - 1, entryY, hChar);
                canvas.Put(b.X + b.W, entryY, '◀');
            }
            else
            {
                entryY = goingDown ? b.Y - 1 : b.Y + b.H;
                var ex = b.X + b.W / 2;
                canvas.DrawHOrdered(ex + 1, corridorX - 1, entryY, hChar);
                canvas.Put(ex, entryY, goingDown ? '▼' : '▲');
            }

            canvas.DrawVOrdered(corridorX, Math.Min(exitY, entryY) + 1, Math.Max(exitY, entryY) - 1, vChar);
            canvas.Put(corridorX, exitY, goingDown ? '╮' : '╯');
            canvas.Put(corridorX, entryY, goingDown ? '╯' : '╮');
        }

        // Back-edges routed cleanly in dedicated left-margin channels outside all node boxes.
        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var (labelX, channelX, lbl) = backLanes[i];
            var vChar = e.Dashed ? '┆' : '│';
            var hChar = e.Dashed ? '┄' : '─';

            var exitClearLeft = !boxes.Values.Any(bx => bx != a && bx.Layer == a.Layer && bx.X < a.X);
            var entryClearLeft = !boxes.Values.Any(bx => bx != b && bx.Layer == b.Layer && bx.X < b.X);

            int y1;
            if (exitClearLeft)
            {
                y1 = a.Y + 1;
                canvas.DrawHOrdered(channelX + 1, a.X - 1, y1, hChar);
            }
            else
            {
                y1 = Math.Min(canvasH - 1, a.Y + a.H);
                var sx = a.X + a.W / 2;
                canvas.DrawHOrdered(channelX + 1, sx - 1, y1, hChar);
                canvas.Put(sx, y1, '╯');
            }

            int y2;
            if (entryClearLeft)
            {
                y2 = b.Y + 1;
                canvas.DrawHOrdered(channelX + 1, b.X - 2, y2, hChar);
                canvas.Put(b.X - 1, y2, '▶');
            }
            else
            {
                y2 = Math.Max(0, b.Y - 1);
                var ex = b.X + b.W / 2;
                canvas.DrawHOrdered(channelX + 1, ex - 1, y2, hChar);
                canvas.Put(ex, y2, '▼');
            }

            var minY = Math.Min(y1, y2);
            var maxY = Math.Max(y1, y2);
            canvas.DrawVOrdered(channelX, minY + 1, maxY - 1, vChar);
            canvas.Put(channelX, y1, y1 >= y2 ? '╰' : '╭');
            canvas.Put(channelX, y2, y1 >= y2 ? '╭' : '╰');

            if (lbl.Length > 0)
            {
                var midY = (minY + maxY) / 2;
                var budget = Math.Max(1, channelX - labelX - 1);
                var shown = TerminalText.Clip(lbl, budget);
                // Ensure label stays strictly inside left margin [0 .. channelX - 1]
                var lx = Math.Max(0, channelX - 1 - TerminalText.Width(shown));
                if (midY == y1 || midY == y2)
                {
                    if (midY + 1 < maxY) midY++;
                    else if (midY - 1 > minY) midY--;
                }
                canvas.PutText(lx, midY, shown);
            }
        }

        return canvas.ToLines();
    }

    private static void GroupBySubgraph(List<Node> row)
    {
        if (row.Count <= 2) return;
        var seenOrder = new List<string?>();
        foreach (var n in row)
            if (!seenOrder.Contains(n.Subgraph)) seenOrder.Add(n.Subgraph);
        row.Sort((a, b) =>
        {
            var ia = seenOrder.IndexOf(a.Subgraph);
            var ib = seenOrder.IndexOf(b.Subgraph);
            return ia.CompareTo(ib);
        });
    }

    private static bool IsVerticalPathBlocked(IEnumerable<FlowBox> allBoxes, FlowBox a, FlowBox b)
    {
        var x1 = a.X + a.W / 2;
        var x2 = b.X + b.W / 2;
        if (x1 != x2) return true;
        var minL = Math.Min(a.Layer, b.Layer);
        var maxL = Math.Max(a.Layer, b.Layer);
        return allBoxes.Any(bx => bx.Layer > minL && bx.Layer < maxL && x1 >= bx.X - 1 && x1 <= bx.X + bx.W);
    }

    private static bool IsHorizontalLineBlocked(IEnumerable<FlowBox> allBoxes, FlowBox a, FlowBox b)
    {
        var y1 = a.Y + 1;
        var y2 = b.Y + 1;
        if (y1 != y2) return true;
        var minL = Math.Min(a.Layer, b.Layer);
        var maxL = Math.Max(a.Layer, b.Layer);
        return allBoxes.Any(bx => bx.Layer > minL && bx.Layer < maxL && y1 >= bx.Y && y1 < bx.Y + bx.H);
    }

    private static void DrawSubgraphFrames(Canvas canvas, List<SubgraphDef> subgraphs, List<FlowBox> boxes,
        List<(int X1, int X2, int Y)> occupiedLabels)
    {
        foreach (var sg in subgraphs)
        {
            var members = boxes.Where(b => string.Equals(b.Node.Subgraph, sg.Id, StringComparison.Ordinal)).ToList();
            if (members.Count == 0) continue;

            var minX = Math.Max(0, members.Min(b => b.X) - 2);
            var maxX = members.Max(b => b.X + b.W - 1) + 2;
            var minY = Math.Max(0, members.Min(b => b.Y) - 2);
            var maxY = members.Max(b => b.Y + b.H - 1) + 1;

            var title = TerminalText.Clip(sg.Title, Math.Max(4, canvas.Width - minX - 6));
            var titleW = TerminalText.Width(title);
            var minNeededRight = minX + titleW + 5;
            if (maxX < minNeededRight) maxX = Math.Min(canvas.Width - 1, minNeededRight);

            var overlapsNonMember = boxes.Any(b =>
                !string.Equals(b.Node.Subgraph, sg.Id, StringComparison.Ordinal) &&
                b.X <= maxX && b.X + b.W - 1 >= minX &&
                b.Y <= maxY && b.Y + b.H - 1 >= minY);

            if (!overlapsNonMember && maxX - minX >= 4 && maxY - minY >= 3)
            {
                canvas.Put(minX, minY, '╭');
                canvas.DrawHLine(minX + 1, maxX - 1, minY, '─');
                canvas.Put(maxX, minY, '╮');
                if (titleW > 0 && minX + 2 + titleW + 1 < maxX)
                {
                    var tag = " " + title + " ";
                    canvas.PutText(minX + 1, minY, tag);
                    occupiedLabels.Add((minX + 1, minX + TerminalText.Width(tag), minY));
                }
                for (var y = minY + 1; y < maxY; y++)
                {
                    canvas.Put(minX, y, '│');
                    canvas.Put(maxX, y, '│');
                }
                canvas.Put(minX, maxY, '╰');
                canvas.DrawHLine(minX + 1, maxX - 1, maxY, '─');
                canvas.Put(maxX, maxY, '╯');
            }
            else if (titleW > 0)
            {
                var topBox = members.OrderBy(b => b.Y).First();
                var headerY = Math.Max(0, topBox.Y - 1);
                var header = $"╭─ {title} ─╮";
                PlaceSafeLabel(canvas, boxes, occupiedLabels, Math.Max(0, topBox.X), headerY, header);
            }
        }
    }

    private static void PlaceSafeLabel(Canvas canvas, IEnumerable<FlowBox> boxes,
        List<(int X1, int X2, int Y)> occupied, int x, int y, string text)
    {
        if (string.IsNullOrEmpty(text) || y < 0 || y >= canvas.Height) return;
        var w = TerminalText.Width(text);
        var lx = Math.Max(0, x);
        if (lx + w > canvas.Width) lx = Math.Max(0, canvas.Width - w);
        var rx = lx + w - 1;

        bool Collides(int tx, int ty)
        {
            if (ty < 0 || ty >= canvas.Height) return true;
            var trx = tx + w - 1;
            if (boxes.Any(b => ty >= b.Y && ty < b.Y + b.H && trx >= b.X && tx <= b.X + b.W - 1))
                return true;
            return occupied.Any(o => o.Y == ty && trx >= o.X1 && tx <= o.X2);
        }

        if (!Collides(lx, y))
        {
            canvas.PutText(lx, y, text);
            occupied.Add((lx, rx, y));
            return;
        }
        // Try shifting right or down/up 1 row to avoid overwriting any box or label.
        int[] dyTry = [-1, 1, -2, 2];
        foreach (var dy in dyTry)
        {
            if (!Collides(lx, y + dy))
            {
                canvas.PutText(lx, y + dy, text);
                occupied.Add((lx, rx, y + dy));
                return;
            }
        }
    }

    private static void DrawNodeBox(Canvas canvas, FlowBox box)
    {
        var (tl, tr, bl, br) = box.Node.Shape switch
        {
            NodeShape.Round or NodeShape.Stadium or NodeShape.Circle => ('╭', '╮', '╰', '╯'),
            NodeShape.Diamond => ('╭', '╮', '╰', '╯'),
            _ => ('┌', '┐', '└', '┘')
        };
        var inner = Math.Max(1, box.W - 2);
        canvas.Put(box.X, box.Y, tl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y, '─');
        canvas.Put(box.X + box.W - 1, box.Y, tr);

        canvas.Put(box.X, box.Y + 1, '│');
        var text = TerminalText.Clip(box.DisplayText, inner);
        var textW = TerminalText.Width(text);
        var padLeft = Math.Max(0, (inner - textW) / 2);
        canvas.PutText(box.X + 1 + padLeft, box.Y + 1, text);
        canvas.Put(box.X + box.W - 1, box.Y + 1, '│');

        canvas.Put(box.X, box.Y + 2, bl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y + 2, '─');
        canvas.Put(box.X + box.W - 1, box.Y + 2, br);
    }

    private static string FormatNodeLabel(Node node)
    {
        var label = node.Label.Length == 0 ? node.Id : node.Label;
        return node.Shape switch
        {
            NodeShape.Diamond => "◇ " + label,
            NodeShape.Circle => "● " + label,
            _ => label
        };
    }

    // ───────────────────────── Sequence Diagram ─────────────────────────

    private sealed record SeqParticipant(string Id, string Label);
    private abstract record SeqStep;
    private sealed record SeqMsg(int From, int To, string Label, bool Dashed, bool Cross, bool Bidirectional = false) : SeqStep;
    private sealed record SeqNote(int StartIdx, int EndIdx, string Placement, string Text) : SeqStep;
    private sealed record SeqFrameStart(string Kind, string Label) : SeqStep;
    private sealed record SeqFrameElse(string Label) : SeqStep;
    private sealed record SeqFrameEnd : SeqStep;

    private static bool TryParseSeqMessage(string line, out string from, out string arrow, out string to, out string label)
    {
        from = arrow = to = label = "";
        var colon = FindUnquotedChar(line, ':');
        var lhs = (colon >= 0 ? line[..colon] : line).Trim();
        label = colon >= 0 ? CleanLabel(line[(colon + 1)..]) : "";
        if (lhs.Length == 0) return false;

        string[] primaryArrows = ["<<-->>", "<<->>", "-->>", "-->", "--x", "--)", "->>", "->", "-)"];
        var arrowIdx = -1;
        var matchedArrow = "";
        var inQuote = false;
        for (var i = 0; i < lhs.Length; i++)
        {
            if (lhs[i] == '"') { inQuote = !inQuote; continue; }
            if (inQuote) continue;
            foreach (var op in primaryArrows)
            {
                if (StartsAt(lhs, i, op))
                {
                    arrowIdx = i;
                    matchedArrow = op;
                    break;
                }
            }
            if (arrowIdx >= 0) break;
        }

        if (arrowIdx < 0)
        {
            inQuote = false;
            for (var i = 1; i < lhs.Length; i++)
            {
                if (lhs[i] == '"') { inQuote = !inQuote; continue; }
                if (inQuote) continue;
                if (StartsAt(lhs, i, "-x") && lhs[i - 1] != '-' && (i + 2 == lhs.Length || lhs[i + 2] != '-'))
                {
                    arrowIdx = i;
                    matchedArrow = "-x";
                    break;
                }
            }
        }

        if (arrowIdx <= 0) return false;
        from = lhs[..arrowIdx].Trim().Trim('"');
        var toRaw = lhs[(arrowIdx + matchedArrow.Length)..].Trim();
        if (toRaw.Length > 1 && toRaw[0] is '+' or '-')
            toRaw = toRaw[1..].Trim();
        to = toRaw.Trim('"');
        arrow = matchedArrow;
        return from.Length > 0 && to.Length > 0;
    }

    private static int FindUnquotedChar(string text, char target)
    {
        var inQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"') inQuote = !inQuote;
            else if (text[i] == target && !inQuote) return i;
        }
        return -1;
    }

    private static bool TryRenderSequence(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var participants = new List<SeqParticipant>();
        var idToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var steps = new List<SeqStep>();
        string? title = null;

        int EnsureParticipant(string id, string? alias = null)
        {
            if (idToIndex.TryGetValue(id, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    participants[existing] = new(id, alias.Trim());
                return existing;
            }
            var idx = participants.Count;
            idToIndex[id] = idx;
            participants.Add(new(id, string.IsNullOrWhiteSpace(alias) ? id : alias.Trim()));
            return idx;
        }

        var autoNumber = false;
        var msgNum = 0;
        var msgStep = 1;

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "title")
            {
                title = line.Length > 5 ? CleanLabel(line[5..]).Trim('"') : title;
                continue;
            }
            if (first == "autonumber")
            {
                autoNumber = true;
                var nums = line[10..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (nums.Length >= 1 && int.TryParse(nums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                    msgNum = start - 1;
                if (nums.Length >= 2 && int.TryParse(nums[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var step) && step > 0)
                    msgStep = step;
                continue;
            }
            if (first is "participant" or "actor")
            {
                var rest = line[(line.IndexOf(' ') + 1)..].Trim();
                var asIdx = rest.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asIdx > 0) EnsureParticipant(rest[..asIdx].Trim().Trim('"'), rest[(asIdx + 4)..].Trim().Trim('"'));
                else EnsureParticipant(rest.Trim('"'));
                continue;
            }
            if (first is "activate" or "deactivate" or "destroy" or "create" or "box" or "links" or "link")
                continue;

            var noteMatch = SeqNoteRegex().Match(line);
            if (noteMatch.Success)
            {
                var placement = noteMatch.Groups[1].Value.ToLowerInvariant();
                var targets = noteMatch.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (targets.Length > 0)
                {
                    var a = EnsureParticipant(targets[0].Trim('"'));
                    var b = targets.Length > 1 ? EnsureParticipant(targets[^1].Trim('"')) : a;
                    steps.Add(new SeqNote(Math.Min(a, b), Math.Max(a, b), placement, CleanLabel(noteMatch.Groups[3].Value)));
                }
                continue;
            }

            if (first is "loop" or "alt" or "opt" or "par" or "critical" or "rect" or "break")
            {
                var lbl = line.Length > first.Length ? CleanLabel(line[first.Length..]) : "";
                steps.Add(new SeqFrameStart(first, lbl));
                continue;
            }
            if (first is "else" or "and")
            {
                var lbl = line.Length > first.Length ? CleanLabel(line[first.Length..]) : "";
                steps.Add(new SeqFrameElse(lbl));
                continue;
            }
            if (first == "end")
            {
                steps.Add(new SeqFrameEnd());
                continue;
            }

            if (TryParseSeqMessage(line, out var fromId, out var arrow, out var toId, out var label))
            {
                var from = EnsureParticipant(fromId);
                var to = EnsureParticipant(toId);
                if (autoNumber)
                {
                    msgNum += msgStep;
                    label = label.Length > 0 ? $"{msgNum}. {label}" : $"{msgNum}.";
                }
                var dashed = arrow.StartsWith("--", StringComparison.Ordinal) || arrow.StartsWith("<<--", StringComparison.Ordinal);
                var cross = arrow.EndsWith('x');
                var bidir = arrow.StartsWith("<<", StringComparison.Ordinal);
                steps.Add(new SeqMsg(from, to, label, dashed, cross, bidir));
            }
        }

        if (participants.Count == 0)
        {
            reason = "未识别到时序图参与者或消息";
            return false;
        }

        var count = participants.Count;
        var boxW = participants.Select(p => Math.Max(6, TerminalText.Width(p.Label) + 4)).ToArray();

        // Compute horizontal centers for each lifeline, including self-messages on non-last lifelines.
        var centers = new int[count];
        centers[0] = boxW[0] / 2;
        for (var i = 1; i < count; i++)
        {
            var minGap = boxW[i - 1] / 2 + boxW[i] / 2 + 4;
            foreach (var step in steps)
            {
                if (step is SeqMsg m)
                {
                    if (m.From == m.To && m.From == i - 1)
                        minGap = Math.Max(minGap, Math.Max(12, TerminalText.Width(m.Label) + 5));
                    else if (Math.Min(m.From, m.To) == i - 1 && Math.Max(m.From, m.To) == i)
                        minGap = Math.Max(minGap, TerminalText.Width(m.Label) + 6);
                }
            }
            centers[i] = centers[i - 1] + minGap;
        }

        // Guarantee multi-hop messages fit across spanned lifelines.
        foreach (var step in steps)
        {
            if (step is not SeqMsg m || m.From == m.To) continue;
            var left = Math.Min(m.From, m.To);
            var right = Math.Max(m.From, m.To);
            var need = TerminalText.Width(m.Label) + 6;
            var span = centers[right] - centers[left];
            if (need > span)
            {
                var extra = need - span;
                for (var k = right; k < count; k++) centers[k] += extra;
            }
        }

        var selfExtra = steps.OfType<SeqMsg>().Where(m => m.From == m.To && m.From == count - 1)
            .Select(m => Math.Max(10, TerminalText.Width(m.Label) + 6)).DefaultIfEmpty(0).Max();
        var maxNoteW = steps.OfType<SeqNote>().Select(n => TerminalText.Width(n.Text) + 4).DefaultIfEmpty(0).Max();
        var totalW = Math.Max(centers[^1] + boxW[^1] / 2 + 2 + selfExtra, maxNoteW + 2);
        if (totalW > width && count > 1)
        {
            var targetSpan = Math.Max(count * 8, width - boxW[0] / 2 - boxW[^1] / 2 - 2);
            var curSpan = Math.Max(1, centers[^1] - centers[0]);
            for (var i = 1; i < count; i++)
            {
                var scaled = centers[0] + (int)Math.Round((centers[i] - centers[0]) * (double)targetSpan / curSpan);
                var minNeighbor = centers[i - 1] + Math.Max(6, (boxW[i - 1] + boxW[i]) / 2 + 2);
                centers[i] = Math.Max(minNeighbor, scaled);
            }
            totalW = Math.Max(centers[^1] + boxW[^1] / 2 + 2 + selfExtra, maxNoteW + 2);
        }

        var bodyRows = 1;
        foreach (var step in steps)
        {
            bodyRows += step switch
            {
                SeqMsg m when m.From == m.To => 4,
                SeqMsg => 3,
                SeqNote => 3,
                SeqFrameStart => 2,
                SeqFrameElse => 2,
                SeqFrameEnd => 2,
                _ => 1
            };
        }
        var titleOffset = string.IsNullOrWhiteSpace(title) ? 0 : 2;
        var totalH = titleOffset + 3 + bodyRows + 3;
        var canvas = new Canvas(Math.Max(1, totalW), totalH);
        if (!string.IsNullOrWhiteSpace(title))
            canvas.PutText(2, 0, "◆ " + TerminalText.Clip(title, Math.Max(4, totalW - 4)));

        var lifelineTop = titleOffset + 3;
        var lifelineBottom = totalH - 4;
        for (var i = 0; i < count; i++)
            canvas.DrawVLine(centers[i], lifelineTop, lifelineBottom, '│');

        for (var i = 0; i < count; i++)
        {
            var w = boxW[i];
            var x = Math.Max(0, centers[i] - w / 2);
            DrawParticipantBox(canvas, x, titleOffset, w, participants[i].Label, connectBottom: true, center: centers[i]);
            DrawParticipantBox(canvas, x, totalH - 3, w, participants[i].Label, connectTop: true, center: centers[i]);
        }

        var y = titleOffset + 4;
        var frameLeft = Math.Max(0, centers[0] - boxW[0] / 2);
        var frameRight = Math.Min(totalW - 1, centers[^1] + boxW[^1] / 2);
        foreach (var step in steps)
        {
            switch (step)
            {
                case SeqMsg m when m.From == m.To:
                {
                    var cx = centers[m.From];
                    var availRight = m.From < count - 1
                        ? Math.Max(4, centers[m.From + 1] - cx - 2)
                        : Math.Max(4, totalW - cx - 2);
                    var loopW = Math.Clamp(6, 4, Math.Min(10, availRight));
                    var shown = TerminalText.Clip(m.Label, Math.Max(2, availRight - 1));
                    canvas.PutText(cx + 2, y, shown);
                    canvas.DrawHOrdered(cx + 1, cx + loopW - 1, y + 1, m.Dashed ? '┄' : '─');
                    canvas.Put(cx, y + 1, '├');
                    canvas.PutRaw(cx + loopW, y + 1, '┐');
                    canvas.PutRaw(cx + loopW, y + 2, '│');
                    canvas.DrawHOrdered(cx + 2, cx + loopW - 1, y + 3, m.Dashed ? '┄' : '─');
                    canvas.PutRaw(cx + 1, y + 3, '◀');
                    canvas.PutRaw(cx + loopW, y + 3, '┘');
                    y += 4;
                    break;
                }
                case SeqMsg m:
                {
                    var x1 = centers[m.From];
                    var x2 = centers[m.To];
                    var goingRight = x2 > x1;
                    var left = Math.Min(x1, x2);
                    var right = Math.Max(x1, x2);
                    var span = Math.Max(1, right - left - 2);
                    var label = TerminalText.Clip(m.Label, span);
                    var lx = left + 1 + Math.Max(0, (span - TerminalText.Width(label)) / 2);
                    canvas.PutText(lx, y, label);
                    var hChar = m.Dashed ? '┄' : '─';
                    canvas.DrawHLine(left + 1, right - 1, y + 1, hChar);
                    if (goingRight)
                    {
                        canvas.Put(left, y + 1, '├');
                        canvas.Put(right - 1, y + 1, m.Cross ? '×' : '▶');
                        if (m.Bidirectional) canvas.Put(left + 1, y + 1, '◀');
                    }
                    else
                    {
                        canvas.Put(right, y + 1, '┤');
                        canvas.Put(left + 1, y + 1, m.Cross ? '×' : '◀');
                        if (m.Bidirectional) canvas.Put(right - 1, y + 1, '▶');
                    }
                    y += 3;
                    break;
                }
                case SeqNote note:
                {
                    var noteW = Math.Min(Math.Max(8, TerminalText.Width(note.Text) + 4), Math.Max(8, totalW - 2));
                    var nx = note.Placement switch
                    {
                        "left of" => Math.Clamp(centers[note.StartIdx] - noteW - 1, 0, Math.Max(0, totalW - noteW)),
                        "right of" => Math.Clamp(centers[note.EndIdx] + 1, 0, Math.Max(0, totalW - noteW)),
                        _ => Math.Clamp((centers[note.StartIdx] + centers[note.EndIdx]) / 2 - noteW / 2, 0, Math.Max(0, totalW - noteW))
                    };
                    DrawSimpleBox(canvas, nx, y, noteW, note.Text, rounded: true);
                    y += 3;
                    break;
                }
                case SeqFrameStart frame:
                {
                    var tag = $"[{frame.Kind}]" + (frame.Label.Length > 0 ? " " + frame.Label : "");
                    canvas.Put(frameLeft, y, '┌');
                    canvas.DrawHLine(frameLeft + 1, frameRight - 1, y, '─');
                    canvas.Put(frameRight, y, '┐');
                    canvas.PutText(frameLeft + 2, y, " " + TerminalText.Clip(tag, Math.Max(1, frameRight - frameLeft - 4)) + " ");
                    y += 2;
                    break;
                }
                case SeqFrameElse branch:
                {
                    canvas.Put(frameLeft, y, '├');
                    canvas.DrawHLine(frameLeft + 1, frameRight - 1, y, '┄');
                    canvas.Put(frameRight, y, '┤');
                    if (branch.Label.Length > 0)
                        canvas.PutText(frameLeft + 2, y, " " + TerminalText.Clip(branch.Label, Math.Max(1, frameRight - frameLeft - 4)) + " ");
                    y += 2;
                    break;
                }
                case SeqFrameEnd:
                {
                    canvas.Put(frameLeft, y, '└');
                    canvas.DrawHLine(frameLeft + 1, frameRight - 1, y, '─');
                    canvas.Put(frameRight, y, '┘');
                    y += 2;
                    break;
                }
            }
        }

        output = canvas.ToLines().Select(line => TerminalText.Clip(line, width)).ToArray();
        return output.Length > 0;
    }

    private static void DrawParticipantBox(Canvas canvas, int x, int y, int w, string label,
        bool connectBottom = false, int center = 0, bool connectTop = false)
    {
        var inner = Math.Max(1, w - 2);
        canvas.Put(x, y, '┌');
        for (var dx = 1; dx <= inner; dx++) canvas.Put(x + dx, y, '─');
        canvas.Put(x + w - 1, y, '┐');
        if (connectTop && center > x && center < x + w - 1) canvas.Put(center, y, '┴');

        canvas.Put(x, y + 1, '│');
        var shown = TerminalText.Clip(label, inner);
        var pad = Math.Max(0, (inner - TerminalText.Width(shown)) / 2);
        canvas.PutText(x + 1 + pad, y + 1, shown);
        canvas.Put(x + w - 1, y + 1, '│');

        canvas.Put(x, y + 2, '└');
        for (var dx = 1; dx <= inner; dx++) canvas.Put(x + dx, y + 2, '─');
        canvas.Put(x + w - 1, y + 2, '┘');
        if (connectBottom && center > x && center < x + w - 1) canvas.Put(center, y + 2, '┬');
    }

    private static void DrawSimpleBox(Canvas canvas, int x, int y, int w, string label, bool rounded)
    {
        var inner = Math.Max(1, w - 2);
        canvas.PutRaw(x, y, rounded ? '╭' : '┌');
        for (var dx = 1; dx <= inner; dx++) canvas.PutRaw(x + dx, y, '─');
        canvas.PutRaw(x + w - 1, y, rounded ? '╮' : '┐');

        canvas.PutRaw(x, y + 1, '│');
        for (var dx = 1; dx <= inner; dx++) canvas.PutRaw(x + dx, y + 1, ' ');
        var shown = TerminalText.Clip(label, inner);
        var pad = Math.Max(0, (inner - TerminalText.Width(shown)) / 2);
        canvas.PutText(x + 1 + pad, y + 1, shown);
        canvas.PutRaw(x + w - 1, y + 1, '│');

        canvas.PutRaw(x, y + 2, rounded ? '╰' : '└');
        for (var dx = 1; dx <= inner; dx++) canvas.PutRaw(x + dx, y + 2, '─');
        canvas.PutRaw(x + w - 1, y + 2, rounded ? '╯' : '┘');
    }

    // ───────────────────────── State Diagram ─────────────────────────

    private static bool TryRenderState(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        var order = new List<Node>();
        var edges = new List<Edge>();
        var subgraphs = new List<SubgraphDef>();
        var sgStack = new Stack<string>();
        var direction = "TD";

        Node GetState(string raw, bool isTarget)
        {
            var id = raw == "[*]" ? (isTarget ? "__end__" : "__start__") : raw;
            var activeSg = sgStack.Count > 0 ? sgStack.Peek() : null;
            if (!nodes.TryGetValue(id, out var node))
            {
                node = new Node(id)
                {
                    Label = raw == "[*]" ? (isTarget ? "结束" : "开始") : raw,
                    Shape = raw == "[*]" ? NodeShape.Circle : NodeShape.Round,
                    Subgraph = activeSg
                };
                nodes[id] = node;
                order.Add(node);
            }
            else if (node.Subgraph is null && activeSg is not null)
            {
                node.Subgraph = activeSg;
            }
            return node;
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line == "}")
            {
                if (sgStack.Count > 0) sgStack.Pop();
                continue;
            }
            if (line.StartsWith("direction ", StringComparison.OrdinalIgnoreCase))
            {
                direction = line[10..].Trim().ToUpperInvariant();
                continue;
            }
            if (line.StartsWith("note ", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("state ", StringComparison.OrdinalIgnoreCase))
            {
                if (line.EndsWith('{'))
                {
                    var head = line[6..^1].Trim();
                    var asIdx = head.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                    var sgId = asIdx > 0 ? head[(asIdx + 4)..].Trim() : head;
                    var sgTitle = asIdx > 0 ? CleanLabel(head[..asIdx]).Trim('"') : CleanLabel(head).Trim('"');
                    var parent = sgStack.Count > 0 ? sgStack.Peek() : null;
                    subgraphs.Add(new SubgraphDef(sgId, sgTitle, parent));
                    sgStack.Push(sgId);
                    continue;
                }
                var asPos = line.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asPos > 6)
                {
                    var label = CleanLabel(line[6..asPos]).Trim('"');
                    var id = line[(asPos + 4)..].Trim();
                    var n = GetState(id, isTarget: false);
                    n.Label = label;
                }
                continue;
            }
            var t = Transition(line);
            if (t is { } tr)
            {
                var from = GetState(tr.From, isTarget: false);
                var to = GetState(tr.To, isTarget: true);
                edges.Add(new(from, to, tr.Label));
            }
        }

        if (order.Count == 0)
        {
            reason = "未识别到状态转移";
            return false;
        }
        var rendered = direction is "LR" or "RL"
            ? RenderFlowHorizontal(order, edges, subgraphs, direction == "RL", width)
            : RenderFlowVertical(order, edges, subgraphs, direction == "BT", width);
        output = rendered.Select(l => TerminalText.Clip(l, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Class Diagram ─────────────────────────

    private sealed record RelationLine(string Left, string Arrow, string Right, string Label);

    private static bool TryRenderClass(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var classes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var stereotypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var classOrder = new List<string>();
        var relations = new List<RelationLine>();
        string? current = null;

        void EnsureClass(string name)
        {
            if (!classes.ContainsKey(name))
            {
                classes[name] = [];
                classOrder.Add(name);
            }
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line == "}") { current = null; continue; }
            if (line.StartsWith("direction ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("note ", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("class ", StringComparison.OrdinalIgnoreCase))
            {
                var body = line[6..].Trim();
                var open = body.IndexOf('{');
                var name = (open < 0 ? body : body[..open]).Trim();
                if (name.Length > 0)
                {
                    EnsureClass(name);
                    if (open >= 0) current = name;
                }
                continue;
            }
            if (current is not null)
            {
                if (line.StartsWith("<<", StringComparison.Ordinal) && line.EndsWith(">>", StringComparison.Ordinal))
                    stereotypes[current] = line;
                else
                    classes[current].Add(line.Replace('~', '<').Replace(">>", ">"));
                continue;
            }
            if (TryParseClassRelation(line, out var rel))
            {
                relations.Add(rel);
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                var name = line[..colon].Trim();
                var member = line[(colon + 1)..].Trim();
                if (name.Length > 0 && member.Length > 0)
                {
                    EnsureClass(name);
                    classes[name].Add(member);
                }
            }
        }

        if (classOrder.Count == 0 && relations.Count == 0)
        {
            reason = "未识别到类或关系";
            return false;
        }

        var boxes = classOrder
            .Select(name => (name, stereotypes.GetValueOrDefault(name), classes[name]))
            .ToList();
        output = RenderEntityBoxesAndRelations(boxes, relations, width);
        return output.Length > 0;
    }

    private static bool TryParseClassRelation(string line, out RelationLine rel)
    {
        rel = null!;
        string[] ops =
        [
            "<|--", "--|>", "<|..", "..|>",
            "*--", "--*", "o--", "--o",
            "<-->", "<..>", "-->", "<--", "..>", "<..", "--", ".."
        ];

        var colon = FindUnquotedChar(line, ':');
        var lhs = (colon >= 0 ? line[..colon] : line).Trim();
        var label = colon >= 0 ? CleanLabel(line[(colon + 1)..]).Trim('"') : "";

        foreach (var op in ops)
        {
            var idx = lhs.IndexOf(op, StringComparison.Ordinal);
            if (idx <= 0) continue;
            var left = lhs[..idx].Trim();
            var right = lhs[(idx + op.Length)..].Trim();
            if (left.Length == 0 || right.Length == 0) continue;
            // Strip multiplicity quotes like "1" / "*" cleanly into [1] suffix if present.
            left = NormalizeClassEndpoint(left);
            right = NormalizeClassEndpoint(right);
            rel = new RelationLine(left, FormatClassArrow(op), right, label);
            return true;
        }
        return false;
    }

    private static string NormalizeClassEndpoint(string raw)
    {
        var s = raw.Trim();
        var q1 = s.IndexOf('"');
        if (q1 < 0) return s;
        var q2 = s.IndexOf('"', q1 + 1);
        if (q2 <= q1) return s.Trim('"');
        var card = s[(q1 + 1)..q2].Trim();
        var rest = (s[..q1] + " " + s[(q2 + 1)..]).Trim();
        return rest.Length == 0 ? card : card.Length == 0 ? rest : $"{rest} [{card}]";
    }

    private static string FormatClassArrow(string op) => op switch
    {
        "<|--" => "◁──",
        "--|>" => "──▷",
        "<|.." => "◁┄┄",
        "..|>" => "┄┄▷",
        "*--" => "◆──",
        "--*" => "──◆",
        "o--" => "◇──",
        "--o" => "──◇",
        "<-->" => "◀──▶",
        "<..>" => "◀┄┄▶",
        "-->" => "──▶",
        "<--" => "◀──",
        "..>" => "┄┄▶",
        "<.." => "◀┄┄",
        "--" => "───",
        ".." => "┄┄┄",
        _ => op
    };

    // ───────────────────────── ER Diagram ─────────────────────────

    [GeneratedRegex(@"^([A-Za-z0-9_\-\u4e00-\u9fff""]+)\s+([|o}{]{1,2})(--|\.\.)([|o}{]{1,2})\s+([A-Za-z0-9_\-\u4e00-\u9fff""]+)(?:\s*:\s*(.*))?$")]
    private static partial Regex ErRelationRegex();

    private static bool TryRenderEr(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var entities = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        var relations = new List<RelationLine>();
        string? current = null;

        void EnsureEntity(string name)
        {
            if (!entities.ContainsKey(name))
            {
                entities[name] = [];
                order.Add(name);
            }
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line == "}") { current = null; continue; }
            if (line.EndsWith('{'))
            {
                current = line[..^1].Trim().Trim('"');
                if (current.Length > 0) EnsureEntity(current);
                continue;
            }
            if (current is not null)
            {
                entities[current].Add(line);
                continue;
            }
            var m = ErRelationRegex().Match(line);
            if (m.Success)
            {
                var left = m.Groups[1].Value.Trim('"');
                var lCard = m.Groups[2].Value;
                var link = m.Groups[3].Value;
                var rCard = m.Groups[4].Value;
                var right = m.Groups[5].Value.Trim('"');
                var lbl = m.Groups[6].Success ? CleanLabel(m.Groups[6].Value).Trim('"') : "";
                relations.Add(new RelationLine(left, FormatErArrow(lCard, link, rCard), right, lbl));
            }
        }

        if (order.Count == 0 && relations.Count == 0)
        {
            reason = "未识别到 ER 实体或关系";
            return false;
        }

        var boxes = order
            .Select(name => (name, (string?)null, entities[name]))
            .ToList();
        output = RenderEntityBoxesAndRelations(boxes, relations, width);
        return output.Length > 0;
    }

    private static string FormatErArrow(string leftCard, string link, string rightCard)
    {
        var l = leftCard switch
        {
            "||" => "╟",
            "|o" or "o|" => "├o",
            "}|" or "|{" => "}├",
            "}o" or "o{" => "}o",
            _ => leftCard
        };
        var mid = link == ".." ? "┄┄" : "──";
        var r = rightCard switch
        {
            "||" => "╢",
            "o|" or "|o" => "o┤",
            "|{" or "}|" => "┤{",
            "o{" or "}o" => "o{",
            _ => rightCard
        };
        return l + mid + r;
    }

    private static string[] RenderEntityBoxesAndRelations(
        List<(string Name, string? Stereotype, List<string> Items)> entities,
        List<RelationLine> relations,
        int width)
    {
        var rows = new List<string>();

        if (entities.Count > 0)
        {
            var renderedBoxes = new List<(int Width, List<string> Lines)>();
            foreach (var (name, stereo, items) in entities)
            {
                var contentW = Math.Max(
                    TerminalText.Width(name),
                    Math.Max(
                        stereo is null ? 0 : TerminalText.Width(stereo),
                        items.Select(s => TerminalText.Width(s)).DefaultIfEmpty(0).Max()));
                var innerW = Math.Clamp(contentW + 2, 10, Math.Max(10, width - 2));
                var boxLines = new List<string> { "┌" + new string('─', innerW) + "┐" };
                if (!string.IsNullOrEmpty(stereo))
                {
                    var clippedStereo = TerminalText.Clip(stereo, innerW);
                    var padS = Math.Max(0, (innerW - TerminalText.Width(clippedStereo)) / 2);
                    boxLines.Add("│" + PadRight(new string(' ', padS) + clippedStereo, innerW) + "│");
                }
                var clippedName = TerminalText.Clip(name, innerW);
                var padL = Math.Max(0, (innerW - TerminalText.Width(clippedName)) / 2);
                boxLines.Add("│" + PadRight(new string(' ', padL) + clippedName, innerW) + "│");
                if (items.Count > 0)
                {
                    boxLines.Add("├" + new string('─', innerW) + "┤");
                    foreach (var item in items)
                        boxLines.Add("│ " + PadRight(TerminalText.Clip(item, Math.Max(1, innerW - 2)), Math.Max(1, innerW - 2)) + " │");
                }
                boxLines.Add("└" + new string('─', innerW) + "┘");
                renderedBoxes.Add((innerW + 2, boxLines));
            }

            // Pack entity boxes into horizontal shelf rows fitting within width.
            var idx = 0;
            while (idx < renderedBoxes.Count)
            {
                var rowGroup = new List<(int Width, List<string> Lines)>();
                var usedW = 0;
                while (idx < renderedBoxes.Count)
                {
                    var next = renderedBoxes[idx];
                    var needed = rowGroup.Count == 0 ? next.Width : usedW + 2 + next.Width;
                    if (rowGroup.Count > 0 && needed > width) break;
                    rowGroup.Add(next);
                    usedW = needed;
                    idx++;
                }

                var maxH = rowGroup.Max(b => b.Lines.Count);
                for (var r = 0; r < maxH; r++)
                {
                    var sb = new StringBuilder();
                    for (var c = 0; c < rowGroup.Count; c++)
                    {
                        if (c > 0) sb.Append("  ");
                        var box = rowGroup[c];
                        if (r < box.Lines.Count) sb.Append(box.Lines[r]);
                        else if (c < rowGroup.Count - 1) sb.Append(' ', box.Width);
                    }
                    rows.Add(sb.ToString().TrimEnd());
                }
            }
        }

        if (relations.Count > 0)
        {
            var maxLeft = relations.Max(r => TerminalText.Width(r.Left));
            var maxArrow = relations.Max(r => TerminalText.Width(r.Arrow));
            var maxRight = relations.Max(r => TerminalText.Width(r.Right));
            var alignedPrefix = 2 + maxLeft + 2 + maxArrow + 2 + maxRight;
            var useAligned = alignedPrefix <= width - 6;

            foreach (var r in relations)
            {
                if (useAligned)
                {
                    var line = "  " + PadRight(r.Left, maxLeft) + "  " + PadRight(r.Arrow, maxArrow) + "  " +
                        (r.Label.Length > 0 ? PadRight(r.Right, maxRight) + "  : " + r.Label : r.Right);
                    rows.Add(line);
                }
                else
                {
                    var line = $"  {r.Left} {r.Arrow} {r.Right}" + (r.Label.Length > 0 ? " : " + r.Label : "");
                    rows.Add(line);
                }
            }
        }

        return rows.Select(l => TerminalText.Clip(l, width)).ToArray();
    }

    // ───────────────────────── XYChart & Pie ─────────────────────────

    private static bool TryRenderXyChart(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        var categories = new List<string>();
        var series = new List<(string Kind, double[] Values)>();
        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
                title = line[6..].Trim().Trim('"');
            else if (line.StartsWith("x-axis", StringComparison.OrdinalIgnoreCase))
            {
                var open = line.IndexOf('[');
                var close = line.LastIndexOf(']');
                if (open >= 0 && close > open)
                    categories.AddRange(line[(open + 1)..close]
                        .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(v => v.Trim().Trim('"')));
            }
            else if (line.StartsWith("bar ", StringComparison.OrdinalIgnoreCase) ||
                     line.StartsWith("line ", StringComparison.OrdinalIgnoreCase))
            {
                var open = line.IndexOf('[');
                var close = line.LastIndexOf(']');
                if (open >= 0 && close > open)
                {
                    var values = line[(open + 1)..close]
                        .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(v => double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN)
                        .Where(v => !double.IsNaN(v)).ToArray();
                    if (values.Length > 0)
                        series.Add((line.StartsWith("line", StringComparison.OrdinalIgnoreCase) ? "line" : "bar", values));
                }
            }
        }
        if (series.Count == 0)
        {
            reason = "未识别到图表数值序列";
            return false;
        }
        var max = Math.Max(1e-9, series.SelectMany(s => s.Values).Max());
        var labelW = Math.Clamp(categories.Select(s => TerminalText.Width(s)).DefaultIfEmpty(3).Max(), 3, 14);
        var barBudget = Math.Max(6, width - labelW - 14);
        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
            rows.Add("  " + title);
        foreach (var (kind, values) in series)
        {
            for (var i = 0; i < values.Length; i++)
            {
                var label = i < categories.Count ? categories[i] : (i + 1).ToString(CultureInfo.InvariantCulture);
                var len = Math.Max(0, (int)Math.Round(values[i] / max * barBudget));
                var bar = kind == "line"
                    ? (len > 0 ? new string('─', Math.Max(0, len - 1)) + "●" : "●")
                    : new string('█', len);
                rows.Add($"  {PadRight(TerminalText.Clip(label, labelW), labelW)} │ {bar} {values[i]:0.##}");
            }
        }
        rows.Add("  " + new string(' ', labelW) + " └" + new string('─', Math.Min(barBudget + 6, Math.Max(4, width - labelW - 4))));
        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    private static bool TryRenderPie(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        var items = new List<(string Label, double Value)>();
        var first = lines[0];
        var tIdx = first.IndexOf("title ", StringComparison.OrdinalIgnoreCase);
        if (tIdx >= 0) title = first[(tIdx + 6)..].Trim().Trim('"');

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = line[6..].Trim().Trim('"');
                continue;
            }
            var colon = line.LastIndexOf(':');
            if (colon <= 0) continue;
            var label = line[..colon].Trim().Trim('"');
            if (double.TryParse(line[(colon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val >= 0)
                items.Add((label, val));
        }
        if (items.Count == 0)
        {
            reason = "未识别到饼图数据";
            return false;
        }
        var sum = Math.Max(1e-9, items.Sum(x => x.Value));
        var labelW = Math.Clamp(items.Select(x => TerminalText.Width(x.Label)).Max(), 4, 18);
        var barBudget = Math.Max(6, width - labelW - 14);
        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title)) rows.Add("  " + title);
        foreach (var (label, val) in items)
        {
            var pct = val / sum * 100.0;
            var len = Math.Max(1, (int)Math.Round(val / sum * barBudget));
            rows.Add($"  {PadRight(TerminalText.Clip(label, labelW), labelW)} │ {new string('█', len)} {pct:0.0}%");
        }
        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    // ───────────────────────── Gantt Chart ─────────────────────────

    private sealed class GanttTask
    {
        public string Section { get; init; } = "";
        public string Label { get; init; } = "";
        public string? Id { get; set; }
        public bool IsDone { get; set; }
        public bool IsActive { get; set; }
        public bool IsCrit { get; set; }
        public bool IsMilestone { get; set; }
        public List<string> AfterIds { get; } = [];
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public double? StartNum { get; set; }
        public double? EndNum { get; set; }
        public double? DurationDays { get; set; }
        public double ResolvedStart { get; set; }
        public double ResolvedEnd { get; set; }
    }

    private static bool TryRenderGantt(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        var currentSection = "";
        var tasks = new List<GanttTask>();

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "title")
            {
                title = line.Length > 5 ? CleanLabel(line[5..]).Trim('"') : title;
                continue;
            }
            if (first == "section")
            {
                currentSection = line.Length > 7 ? CleanLabel(line[7..]).Trim('"') : "";
                continue;
            }
            if (first is "dateformat" or "axisformat" or "tickinterval" or "excludes" or "includes"
                or "todaymarker" or "weekday" or "click" or "acctitle" or "accdescr")
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var label = CleanLabel(line[..colon]);
            if (label.Length == 0) continue;
            var meta = line[(colon + 1)..];
            var parts = meta.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var task = new GanttTask { Section = currentSection, Label = label };

            foreach (var rawToken in parts)
            {
                var token = rawToken.Trim();
                if (token.Length == 0) continue;
                var lower = token.ToLowerInvariant();
                if (lower == "done") { task.IsDone = true; continue; }
                if (lower == "active") { task.IsActive = true; continue; }
                if (lower == "crit") { task.IsCrit = true; continue; }
                if (lower is "milestone" or "vert") { task.IsMilestone = true; continue; }
                if (lower.StartsWith("after ", StringComparison.Ordinal))
                {
                    foreach (var dep in token[6..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                        task.AfterIds.Add(dep.Trim());
                    continue;
                }
                if (lower.StartsWith("until ", StringComparison.Ordinal))
                    continue;

                var durMatch = GanttDurationRegex().Match(token);
                if (durMatch.Success &&
                    double.TryParse(durMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount))
                {
                    task.DurationDays = durMatch.Groups[2].Value.ToLowerInvariant() switch
                    {
                        "w" => amount * 7.0,
                        "d" => amount,
                        "h" => amount / 24.0,
                        "m" => amount / 1440.0,
                        "s" => amount / 86400.0,
                        _ => amount
                    };
                    continue;
                }

                if (TryParseGanttDate(token, out var dt))
                {
                    if (task.StartDate is null && task.AfterIds.Count == 0 && task.StartNum is null)
                        task.StartDate = dt;
                    else
                        task.EndDate = dt;
                    continue;
                }

                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && num >= 0)
                {
                    if (task.StartNum is null && task.StartDate is null && task.AfterIds.Count == 0)
                        task.StartNum = num;
                    else
                        task.EndNum = num;
                    continue;
                }

                if (task.Id is null && !token.Contains(' '))
                    task.Id = token;
            }

            tasks.Add(task);
            if (tasks.Count > MaxNodes)
            {
                reason = "甘特图任务数超出上限";
                return false;
            }
        }

        if (tasks.Count == 0)
        {
            reason = "未识别到甘特图任务";
            return false;
        }

        DateTime? baseDate = null;
        foreach (var t in tasks)
        {
            if (t.StartDate is { } sd && (baseDate is null || sd < baseDate.Value)) baseDate = sd;
            if (t.EndDate is { } ed && (baseDate is null || ed < baseDate.Value)) baseDate = ed;
        }

        var endById = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (var pass = 0; pass < 2; pass++)
        {
            var cursor = 0.0;
            foreach (var t in tasks)
            {
                double start;
                if (t.StartDate is { } sd && baseDate is { } bd)
                    start = (sd - bd).TotalDays;
                else if (t.StartNum is { } sn)
                    start = sn;
                else if (t.AfterIds.Count > 0)
                {
                    var foundDep = false;
                    var maxDep = 0.0;
                    foreach (var dep in t.AfterIds)
                    {
                        if (endById.TryGetValue(dep, out var depEnd))
                        {
                            maxDep = foundDep ? Math.Max(maxDep, depEnd) : depEnd;
                            foundDep = true;
                        }
                    }
                    start = foundDep ? maxDep : cursor;
                }
                else
                    start = cursor;

                double end;
                if (t.EndDate is { } ed && baseDate is { } bd2)
                    end = (ed - bd2).TotalDays;
                else if (t.EndNum is { } en)
                    end = en;
                else if (t.DurationDays is { } dur)
                    end = start + dur;
                else if (t.IsMilestone)
                    end = start;
                else
                    end = start + 1.0;

                if (end < start) end = start;
                t.ResolvedStart = start;
                t.ResolvedEnd = end;
                if (!string.IsNullOrEmpty(t.Id))
                    endById[t.Id] = end;
                cursor = end;
            }
        }

        var minT = tasks.Min(t => t.ResolvedStart);
        var maxT = tasks.Max(t => t.ResolvedEnd);
        var span = Math.Max(1.0, maxT - minT);

        var maxLabel = tasks.Max(t => TerminalText.Width(t.Label));
        var labelW = Math.Clamp(maxLabel, 6, Math.Max(6, Math.Min(24, width / 3)));
        var leftInnerW = labelW + 4; // " " + badge(1) + " " + label + " "
        var barW = Math.Max(8, width - leftInnerW - 5); // "  │" + left + "│" + bar + "│"
        var totalInnerW = leftInnerW + 1 + barW;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
            rows.Add("  ◆ " + title);

        string FormatTick(double dayOffset)
        {
            if (baseDate is { } bd)
            {
                var dt = bd.AddDays(dayOffset);
                return span > 365 ? dt.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                    : dt.ToString("MM-dd", CultureInfo.InvariantCulture);
            }
            return $"D{dayOffset:0.#}";
        }

        var t0 = FormatTick(minT);
        var tMid = FormatTick(minT + span / 2.0);
        var t1 = FormatTick(maxT);
        var axisChars = new char[barW];
        Array.Fill(axisChars, ' ');
        PlaceAscii(axisChars, 0, t0);
        var midPos = Math.Max(t0.Length + 1, (barW - tMid.Length) / 2);
        if (midPos + tMid.Length < barW - t1.Length)
            PlaceAscii(axisChars, midPos, tMid);
        var endPos = Math.Max(0, barW - t1.Length);
        if (endPos >= t0.Length + 1 || barW <= t0.Length + t1.Length)
            PlaceAscii(axisChars, endPos, t1);

        rows.Add("  " + new string(' ', leftInnerW + 2) + new string(axisChars));
        rows.Add("  ┌" + new string('─', leftInnerW) + "┬" + new string('─', barW) + "┐");

        var q1 = barW / 4;
        var q2 = barW / 2;
        var q3 = (barW * 3) / 4;
        string? emittedSection = null;

        foreach (var t in tasks)
        {
            if (t.Section.Length > 0 && !string.Equals(emittedSection, t.Section, StringComparison.Ordinal))
            {
                emittedSection = t.Section;
                var secText = " ▸ " + TerminalText.Clip(t.Section, Math.Max(1, totalInnerW - 4)) + " ";
                var secW = TerminalText.Width(secText);
                var fill = Math.Max(0, totalInnerW - secW);
                rows.Add("  ├" + secText + new string('─', fill) + "┤");
            }

            var badge = t.IsMilestone ? '◆' : t.IsCrit ? '!' : t.IsDone ? '✓' : t.IsActive ? '▶' : ' ';
            var barChar = t.IsCrit ? '▓' : t.IsDone ? '▒' : t.IsActive ? '█' : '▇';
            var grid = new char[barW];
            Array.Fill(grid, ' ');
            if (q1 > 0 && q1 < barW - 1) grid[q1] = '┆';
            if (q2 > 0 && q2 < barW - 1) grid[q2] = '┆';
            if (q3 > 0 && q3 < barW - 1) grid[q3] = '┆';

            var cStart = Math.Clamp((int)Math.Floor((t.ResolvedStart - minT) / span * (barW - 1)), 0, barW - 1);
            var cEnd = Math.Clamp((int)Math.Ceiling((t.ResolvedEnd - minT) / span * (barW - 1)), cStart, barW - 1);
            if (t.IsMilestone)
            {
                grid[cStart] = '◆';
            }
            else
            {
                for (var c = cStart; c <= cEnd; c++) grid[c] = barChar;
            }

            var leftCell = $" {badge} {PadRight(TerminalText.Clip(t.Label, labelW), labelW)} ";
            rows.Add("  │" + leftCell + "│" + new string(grid) + "│");
        }

        rows.Add("  └" + new string('─', leftInnerW) + "┴" + new string('─', barW) + "┘");
        rows.Add("  ✓ 完成  ▶ 进行中  ! 关键  ◆ 里程碑");
        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    private static bool TryParseGanttDate(string token, out DateTime result)
    {
        result = default;
        if (token.Length < 4 || (!token.Contains('-') && !token.Contains('/') && !token.Contains(':')))
            return false;
        string[] formats =
        [
            "yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d",
            "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "MM-dd", "HH:mm"
        ];
        return DateTime.TryParseExact(token, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out result) ||
               DateTime.TryParse(token, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }

    private static void PlaceAscii(char[] buffer, int start, string text)
    {
        for (var i = 0; i < text.Length && start + i < buffer.Length; i++)
            buffer[start + i] = text[i];
    }

    // ───────────────────────── Mindmap ─────────────────────────

    private sealed class MermaidMindNode(string label, string shape)
    {
        public string Label { get; } = label;
        public string Shape { get; } = shape;
        public List<MermaidMindNode> Children { get; } = [];
    }

    private static bool TryRenderMindmap(List<string> indentedLines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var roots = new List<MermaidMindNode>();
        var stack = new Stack<(int Indent, MermaidMindNode Node)>();
        var count = 0;

        for (var i = 1; i < indentedLines.Count; i++)
        {
            var raw = indentedLines[i];
            var trimmed = raw.TrimStart();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("::icon(", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(":::", StringComparison.Ordinal))
                continue;

            var indent = raw.Length - trimmed.Length;
            var (label, shape) = ParseMindmapToken(trimmed);
            if (label.Length == 0) continue;

            var node = new MermaidMindNode(label, shape);
            count++;
            if (count > MaxNodes * 2)
            {
                reason = "思维导图节点数超出上限";
                return false;
            }

            while (stack.Count > 0 && stack.Peek().Indent >= indent)
                stack.Pop();

            if (stack.Count == 0) roots.Add(node);
            else stack.Peek().Node.Children.Add(node);

            stack.Push((indent, node));
        }

        if (roots.Count == 0)
        {
            reason = "未识别到思维导图节点";
            return false;
        }

        var rows = new List<string>();
        for (var r = 0; r < roots.Count; r++)
        {
            if (r > 0) rows.Add("");
            var root = roots[r];
            var rootInner = Math.Clamp(TerminalText.Width(root.Label) + 2, 4, Math.Max(4, width - 4));
            var clippedRoot = TerminalText.Clip(root.Label, rootInner - 2);
            var padL = Math.Max(0, (rootInner - TerminalText.Width(clippedRoot)) / 2);
            rows.Add("  ╭" + new string('─', rootInner) + "╮");
            rows.Add("  │" + PadRight(new string(' ', padL) + clippedRoot, rootInner) + "│");
            if (root.Children.Count > 0)
                rows.Add("  ╰─┬" + new string('─', Math.Max(0, rootInner - 2)) + "╯");
            else
                rows.Add("  ╰" + new string('─', rootInner) + "╯");

            void EmitChildren(List<MermaidMindNode> children, string prefix)
            {
                for (var c = 0; c < children.Count; c++)
                {
                    var child = children[c];
                    var isLast = c == children.Count - 1;
                    var branch = isLast ? "└── " : "├── ";
                    var display = child.Shape switch
                    {
                        "circle" => "◎ " + child.Label,
                        "hex" => "⬡ " + child.Label,
                        "square" => "[" + child.Label + "]",
                        "round" => "(" + child.Label + ")",
                        _ => child.Label
                    };
                    rows.Add(TerminalText.Clip(prefix + branch + display, width));
                    if (child.Children.Count > 0)
                        EmitChildren(child.Children, prefix + (isLast ? "    " : "│   "));
                }
            }

            EmitChildren(root.Children, "    ");
        }

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    private static (string Label, string Shape) ParseMindmapToken(string raw)
    {
        var s = raw.Trim();
        (string Open, string Close, string Shape)[] pairs =
        [
            ("((", "))", "circle"),
            ("))", "((", "circle"),
            ("{{", "}}", "hex"),
            ("([", "])", "round"),
            ("(", ")", "round"),
            ("[", "]", "square"),
            (")", "(", "round")
        ];
        foreach (var (open, close, shape) in pairs)
        {
            var idx = s.IndexOf(open, StringComparison.Ordinal);
            if (idx >= 0 && s.EndsWith(close, StringComparison.Ordinal) && s.Length > idx + open.Length + close.Length)
            {
                var prefix = s[..idx];
                if (prefix.Length == 0 || prefix.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-'))
                {
                    var inner = CleanLabel(s[(idx + open.Length)..^close.Length]).Trim('"');
                    if (inner.Length > 0) return (inner, shape);
                }
            }
        }
        return (CleanLabel(s).Trim('"'), "plain");
    }

    // ───────────────────────── Timeline ─────────────────────────

    private sealed class TimelineSection(string name)
    {
        public string Name { get; } = name;
        public List<(string Period, List<string> Events)> Entries { get; } = [];
    }

    private static bool TryRenderTimeline(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        var sections = new List<TimelineSection>();
        var current = new TimelineSection("");
        sections.Add(current);

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "title")
            {
                title = line.Length > 5 ? CleanLabel(line[5..]).Trim('"') : title;
                continue;
            }
            if (first == "section")
            {
                var secName = line.Length > 7 ? CleanLabel(line[7..]).Trim('"') : "";
                current = new TimelineSection(secName);
                sections.Add(current);
                continue;
            }
            if (line.StartsWith(':'))
            {
                if (current.Entries.Count > 0)
                {
                    var extras = line[1..].Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var ev in extras)
                    {
                        var clean = CleanLabel(ev);
                        if (clean.Length > 0) current.Entries[^1].Events.Add(clean);
                    }
                }
                continue;
            }

            var parts = line.Split(':');
            var period = CleanLabel(parts[0]);
            if (period.Length == 0) continue;
            var events = new List<string>();
            for (var p = 1; p < parts.Length; p++)
            {
                var ev = CleanLabel(parts[p]);
                if (ev.Length > 0) events.Add(ev);
            }
            current.Entries.Add((period, events));
        }

        var activeSections = sections.Where(s => s.Entries.Count > 0).ToList();
        if (activeSections.Count == 0)
        {
            reason = "未识别到时间线事件";
            return false;
        }

        var allPeriods = activeSections.SelectMany(s => s.Entries).Select(e => e.Period).ToList();
        var periodW = Math.Clamp(allPeriods.Max(p => TerminalText.Width(p)), 4, Math.Max(4, Math.Min(18, width / 4)));
        var railPad = new string(' ', periodW);
        var eventBudget = Math.Max(8, width - periodW - 11);

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
        {
            var tInner = Math.Clamp(TerminalText.Width(title) + 2, 6, Math.Max(6, width - 4));
            var tClip = TerminalText.Clip(title, tInner - 2);
            var tPad = Math.Max(0, (tInner - TerminalText.Width(tClip)) / 2);
            rows.Add("  ╭" + new string('─', tInner) + "╮");
            rows.Add("  │" + PadRight(new string(' ', tPad) + tClip, tInner) + "│");
            rows.Add("  ╰" + new string('─', tInner) + "╯");
        }

        for (var sIdx = 0; sIdx < activeSections.Count; sIdx++)
        {
            var sec = activeSections[sIdx];
            if (sec.Name.Length > 0)
            {
                var headerLabel = " " + TerminalText.Clip(sec.Name, Math.Max(4, width - 12)) + " ";
                var tailLen = Math.Max(3, Math.Min(width - 8 - TerminalText.Width(headerLabel), 24));
                rows.Add("  ═══" + headerLabel + new string('═', tailLen));
            }

            for (var eIdx = 0; eIdx < sec.Entries.Count; eIdx++)
            {
                var (period, events) = sec.Entries[eIdx];
                var hasNext = eIdx < sec.Entries.Count - 1 || sIdx < activeSections.Count - 1;
                var periodCell = PadRight(TerminalText.Clip(period, periodW), periodW);

                if (events.Count == 0)
                {
                    rows.Add($"  {periodCell} ──●");
                }
                else
                {
                    rows.Add($"  {periodCell} ──●── {TerminalText.Clip(events[0], eventBudget)}");
                    var railChar = hasNext ? '│' : ' ';
                    for (var k = 1; k < events.Count; k++)
                    {
                        var branch = k == events.Count - 1 ? "└─ " : "├─ ";
                        rows.Add($"  {railPad}   {railChar}  {branch}{TerminalText.Clip(events[k], Math.Max(4, eventBudget - 3))}");
                    }
                }
                if (hasNext)
                    rows.Add($"  {railPad}   │");
            }
        }

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    // ───────────────────────── Git Graph ─────────────────────────

    private sealed record GitEvent(string Kind, int Lane, int SecondaryLane, string Branch, string Id, string Tag, string Type);

    [GeneratedRegex(@"\b(id|tag|type|order|parent)\s*:\s*(?:""([^""]*)""|'([^']*)'|([^\s,]+))", RegexOptions.IgnoreCase)]
    private static partial Regex GitAttrRegex();

    private static bool TryRenderGitGraph(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var branchOrder = new List<string> { "main" };
        var branchLane = new Dictionary<string, int>(StringComparer.Ordinal) { ["main"] = 0 };
        var events = new List<GitEvent>();
        var currentBranch = "main";
        var autoCommitIdx = 0;

        int EnsureBranch(string name)
        {
            if (branchLane.TryGetValue(name, out var idx)) return idx;
            idx = branchOrder.Count;
            branchOrder.Add(name);
            branchLane[name] = idx;
            return idx;
        }

        static Dictionary<string, string> ParseGitAttrs(string raw)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in GitAttrRegex().Matches(raw))
            {
                var k = m.Groups[1].Value;
                var v = m.Groups[2].Success ? m.Groups[2].Value :
                    m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
                dict[k] = v.Trim();
            }
            return dict;
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "commit")
            {
                var attrs = ParseGitAttrs(line);
                var id = attrs.GetValueOrDefault("id", $"#{++autoCommitIdx}");
                var tag = attrs.GetValueOrDefault("tag", "");
                var type = attrs.GetValueOrDefault("type", "NORMAL").ToUpperInvariant();
                events.Add(new GitEvent("commit", EnsureBranch(currentBranch), -1, currentBranch, id, tag, type));
            }
            else if (first == "branch")
            {
                var rest = line[6..].Trim();
                var name = FirstWord(rest).Trim('"');
                if (name.Length == 0) continue;
                var fromLane = EnsureBranch(currentBranch);
                var toLane = EnsureBranch(name);
                currentBranch = name;
                events.Add(new GitEvent("branch", fromLane, toLane, name, "", "", ""));
            }
            else if (first is "checkout" or "switch")
            {
                var name = line[first.Length..].Trim().Trim('"');
                if (name.Length > 0)
                {
                    EnsureBranch(name);
                    currentBranch = name;
                }
            }
            else if (first == "merge")
            {
                var rest = line[5..].Trim();
                var src = FirstWord(rest).Trim('"');
                if (src.Length == 0) continue;
                var attrs = ParseGitAttrs(rest);
                var curLane = EnsureBranch(currentBranch);
                var srcLane = EnsureBranch(src);
                var id = attrs.GetValueOrDefault("id", "");
                var tag = attrs.GetValueOrDefault("tag", "");
                events.Add(new GitEvent("merge", curLane, srcLane, src, id, tag, ""));
            }
            else if (first == "cherry-pick")
            {
                var attrs = ParseGitAttrs(line);
                var id = attrs.GetValueOrDefault("id", $"#{++autoCommitIdx}");
                var tag = attrs.GetValueOrDefault("tag", "");
                events.Add(new GitEvent("cherry-pick", EnsureBranch(currentBranch), -1, currentBranch, id, tag, ""));
            }
        }

        if (events.Count == 0)
        {
            reason = "未识别到 Git 提交或分支操作";
            return false;
        }

        // Precompute last step touching each lane so merged branches close cleanly with ╯ vs ┤.
        var lastUse = new int[branchOrder.Count];
        Array.Fill(lastUse, -1);
        for (var idx = 0; idx < events.Count; idx++)
        {
            var ev = events[idx];
            lastUse[ev.Lane] = idx;
            if (ev.SecondaryLane >= 0) lastUse[ev.SecondaryLane] = idx;
        }

        var railW = Math.Max(2, branchOrder.Count * 2);
        var alive = new bool[branchOrder.Count];
        alive[0] = true;

        var rows = new List<string> { "  ◆ Git Graph (" + string.Join(", ", branchOrder) + ")" };
        string? lastShownBranch = null;

        for (var idx = 0; idx < events.Count; idx++)
        {
            var ev = events[idx];
            var rail = new char[railW];
            Array.Fill(rail, ' ');
            for (var l = 0; l < branchOrder.Count; l++)
                if (alive[l]) rail[l * 2] = '│';

            string desc;
            if (ev.Kind == "branch")
            {
                alive[ev.SecondaryLane] = true;
                var minL = Math.Min(ev.Lane, ev.SecondaryLane);
                var maxL = Math.Max(ev.Lane, ev.SecondaryLane);
                for (var x = minL * 2 + 1; x < maxL * 2; x++)
                    rail[x] = (x % 2 == 0 && alive[x / 2]) ? '┼' : '─';
                rail[ev.Lane * 2] = ev.SecondaryLane > ev.Lane ? '├' : '┤';
                rail[ev.SecondaryLane * 2] = ev.SecondaryLane > ev.Lane ? '╮' : '╭';
                desc = $"branch {ev.Branch}";
                lastShownBranch = ev.Branch;
            }
            else if (ev.Kind == "merge")
            {
                var minL = Math.Min(ev.Lane, ev.SecondaryLane);
                var maxL = Math.Max(ev.Lane, ev.SecondaryLane);
                var srcCloses = lastUse[ev.SecondaryLane] == idx && ev.SecondaryLane != 0;
                for (var x = minL * 2 + 1; x < maxL * 2; x++)
                    rail[x] = (x % 2 == 0 && alive[x / 2]) ? '┼' : '─';
                rail[ev.Lane * 2] = '◎';
                rail[ev.SecondaryLane * 2] = ev.SecondaryLane > ev.Lane
                    ? (srcCloses ? '╯' : '┤')
                    : (srcCloses ? '╰' : '├');
                if (srcCloses) alive[ev.SecondaryLane] = false;
                desc = $"merge {ev.Branch}";
                if (ev.Id.Length > 0) desc += $" ({ev.Id})";
                if (ev.Tag.Length > 0) desc += $"  [tag: {ev.Tag}]";
                lastShownBranch = branchOrder[ev.Lane];
            }
            else
            {
                rail[ev.Lane * 2] = ev.Kind == "cherry-pick" ? '◈' : ev.Type switch
                {
                    "HIGHLIGHT" => '◆',
                    "REVERSE" => '✕',
                    _ => '●'
                };
                var branchBadge = !string.Equals(lastShownBranch, ev.Branch, StringComparison.Ordinal)
                    ? $"[{ev.Branch}] "
                    : "";
                var prefix = ev.Kind == "cherry-pick" ? "cherry-pick " : "";
                var tagPart = ev.Tag.Length > 0 ? $"  [tag: {ev.Tag}]" : "";
                desc = $"{branchBadge}{prefix}{ev.Id}{tagPart}";
                lastShownBranch = ev.Branch;
            }

            var railStr = new string(rail).TrimEnd();
            var paddedRail = PadRight(railStr, railW);
            var textBudget = Math.Max(8, width - railW - 4);
            rows.Add($"  {paddedRail}  {TerminalText.Clip(desc, textBudget)}");
        }

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    // ───────────────────────── User Journey ─────────────────────────

    private sealed record JourneyTask(string Section, string Label, double Score, string Actors);

    private static bool TryRenderJourney(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        var currentSection = "";
        var tasks = new List<JourneyTask>();

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "title")
            {
                title = line.Length > 5 ? CleanLabel(line[5..]).Trim('"') : title;
                continue;
            }
            if (first == "section")
            {
                currentSection = line.Length > 7 ? CleanLabel(line[7..]).Trim('"') : "";
                continue;
            }

            var parts = line.Split(':');
            if (parts.Length < 2) continue;
            var taskLabel = CleanLabel(parts[0]);
            if (taskLabel.Length == 0) continue;
            if (!double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var score))
                continue;
            var actors = parts.Length >= 3 ? CleanLabel(string.Join(", ", parts.Skip(2))) : "";
            tasks.Add(new JourneyTask(currentSection, taskLabel, Math.Max(0, score), actors));
        }

        if (tasks.Count == 0)
        {
            reason = "未识别到用户旅程任务评分";
            return false;
        }

        var scale = tasks.Max(t => t.Score) > 5.0 ? Math.Ceiling(tasks.Max(t => t.Score)) : 5.0;
        var hasActors = tasks.Any(t => t.Actors.Length > 0);
        var scoreStrings = tasks.Select(t => FormatJourneyScore(t.Score, scale)).ToList();
        var sectionAvgMaxW = tasks
            .Where(t => t.Section.Length > 0)
            .GroupBy(t => t.Section, StringComparer.Ordinal)
            .Select(g => TerminalText.Width($"均值 {g.Average(x => x.Score):0.0} / {scale:0.#}"))
            .DefaultIfEmpty(0).Max();
        var scoreW = Math.Max(Math.Max(12, sectionAvgMaxW), scoreStrings.Max(s => TerminalText.Width(s)));
        var actorW = hasActors ? Math.Clamp(tasks.Max(t => TerminalText.Width(t.Actors)) + 2, 4, Math.Max(4, width / 4)) : 0;
        var overhead = hasActors ? 12 : 9; // borders + padding
        var taskW = Math.Clamp(
            Math.Max(tasks.Max(t => TerminalText.Width(t.Label)) + 2, tasks.Max(t => TerminalText.Width(t.Section)) + 2),
            8, Math.Max(8, width - scoreW - actorW - overhead));

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
            rows.Add("  ◆ " + title);

        if (hasActors)
            rows.Add("  ┌" + new string('─', taskW + 2) + "┬" + new string('─', scoreW + 2) + "┬" + new string('─', actorW + 2) + "┐");
        else
            rows.Add("  ┌" + new string('─', taskW + 2) + "┬" + new string('─', scoreW + 2) + "┐");

        string? emittedSection = null;
        for (var i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            if (t.Section.Length > 0 && !string.Equals(emittedSection, t.Section, StringComparison.Ordinal))
            {
                if (emittedSection is not null)
                {
                    rows.Add(hasActors
                        ? "  ├" + new string('─', taskW + 2) + "┼" + new string('─', scoreW + 2) + "┼" + new string('─', actorW + 2) + "┤"
                        : "  ├" + new string('─', taskW + 2) + "┼" + new string('─', scoreW + 2) + "┤");
                }
                emittedSection = t.Section;
                var secTasks = tasks.Where(x => string.Equals(x.Section, t.Section, StringComparison.Ordinal)).ToList();
                var secAvg = secTasks.Average(x => x.Score);
                var secLbl = PadRight(TerminalText.Clip("▸ " + t.Section, taskW), taskW);
                var secScore = PadRight(TerminalText.Clip($"均值 {secAvg:0.0} / {scale:0.#}", scoreW), scoreW);
                rows.Add(hasActors
                    ? $"  │ {secLbl} │ {secScore} │ {new string(' ', actorW)} │"
                    : $"  │ {secLbl} │ {secScore} │");
            }

            var lblCell = PadRight(TerminalText.Clip("  " + t.Label, taskW), taskW);
            var scoreCell = PadRight(TerminalText.Clip(scoreStrings[i], scoreW), scoreW);
            if (hasActors)
            {
                var badge = t.Actors.Length > 0 ? $"[{t.Actors}]" : "";
                var actorCell = PadRight(TerminalText.Clip(badge, actorW), actorW);
                rows.Add($"  │ {lblCell} │ {scoreCell} │ {actorCell} │");
            }
            else
            {
                rows.Add($"  │ {lblCell} │ {scoreCell} │");
            }
        }

        rows.Add(hasActors
            ? "  └" + new string('─', taskW + 2) + "┴" + new string('─', scoreW + 2) + "┴" + new string('─', actorW + 2) + "┘"
            : "  └" + new string('─', taskW + 2) + "┴" + new string('─', scoreW + 2) + "┘");

        var overallAvg = tasks.Average(t => t.Score);
        rows.Add($"  共 {tasks.Count} 项 · 综合评分 {overallAvg:0.0} / {scale:0.#}");
        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    private static string FormatJourneyScore(double score, double scale)
    {
        var stars = Math.Clamp((int)Math.Round(score / Math.Max(1.0, scale) * 5.0), 0, 5);
        var starBar = new string('★', stars) + new string('☆', 5 - stars);
        return $"{starBar} {score:0.#}/{scale:0.#}";
    }

    // ───────────────────────── Quadrant Chart ─────────────────────────

    [GeneratedRegex(@"^(.+?):?\s*\[\s*([0-9]*\.?[0-9]+)\s*,\s*([0-9]*\.?[0-9]+)\s*\]")]
    private static partial Regex QuadrantPointRegex();

    private static bool TryRenderQuadrantChart(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        string? title = null;
        string xLow = "", xHigh = "", yLow = "", yHigh = "";
        var quadrants = new string[4];
        var points = new List<(string Label, double X, double Y)>();

        static (string Low, string High) ParseAxis(string raw)
        {
            var arrow = raw.IndexOf("-->", StringComparison.Ordinal);
            if (arrow >= 0)
                return (CleanLabel(raw[..arrow]).Trim('"'), CleanLabel(raw[(arrow + 3)..]).Trim('"'));
            return (CleanLabel(raw).Trim('"'), "");
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "title")
            {
                title = line.Length > 5 ? CleanLabel(line[5..]).Trim('"') : title;
                continue;
            }
            if (first == "x-axis")
            {
                (xLow, xHigh) = ParseAxis(line.Length > 6 ? line[6..] : "");
                continue;
            }
            if (first == "y-axis")
            {
                (yLow, yHigh) = ParseAxis(line.Length > 6 ? line[6..] : "");
                continue;
            }
            if (first is "quadrant-1" or "quadrant-2" or "quadrant-3" or "quadrant-4")
            {
                var qIdx = first[^1] - '1';
                quadrants[qIdx] = line.Length > 10 ? CleanLabel(line[10..]).Trim('"') : "";
                continue;
            }

            var pm = QuadrantPointRegex().Match(line);
            if (pm.Success &&
                double.TryParse(pm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) &&
                double.TryParse(pm.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var py))
            {
                var lbl = CleanLabel(pm.Groups[1].Value).Trim('"', ':').Trim();
                if (lbl.Length > 0)
                    points.Add((lbl, Math.Clamp(px, 0.0, 1.0), Math.Clamp(py, 0.0, 1.0)));
            }
        }

        if (points.Count == 0)
        {
            reason = "未识别到象限图数据点";
            return false;
        }

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(title))
            rows.Add("  ◆ " + title);
        if (yHigh.Length > 0)
            rows.Add("  ▲ " + yHigh);

        var halfW = Math.Clamp((width - 6) / 2, 14, 34);
        const int halfH = 7;
        var gridW = halfW * 2 + 3;
        var gridH = halfH * 2 + 3;
        var midX = 1 + halfW;
        var midY = 1 + halfH;
        var right = gridW - 1;
        var bot = gridH - 1;

        var canvas = new Canvas(gridW, gridH);
        canvas.Put(0, 0, '┌');
        canvas.DrawHLine(1, midX - 1, 0, '─');
        canvas.Put(midX, 0, '┬');
        canvas.DrawHLine(midX + 1, right - 1, 0, '─');
        canvas.Put(right, 0, '┐');

        for (var y = 1; y < bot; y++)
        {
            if (y == midY)
            {
                canvas.Put(0, y, '├');
                canvas.DrawHLine(1, midX - 1, y, '─');
                canvas.Put(midX, y, '┼');
                canvas.DrawHLine(midX + 1, right - 1, y, '─');
                canvas.Put(right, y, '┤');
            }
            else
            {
                canvas.Put(0, y, '│');
                canvas.Put(midX, y, '│');
                canvas.Put(right, y, '│');
            }
        }

        canvas.Put(0, bot, '└');
        canvas.DrawHLine(1, midX - 1, bot, '─');
        canvas.Put(midX, bot, '┴');
        canvas.DrawHLine(midX + 1, right - 1, bot, '─');
        canvas.Put(right, bot, '┘');

        var occupied = new List<(int X1, int X2, int Y)>();

        void PlaceQuadHeader(string text, int qLeft, int qRight, int y, bool alignRight)
        {
            if (string.IsNullOrEmpty(text)) return;
            var tag = "[" + TerminalText.Clip(text, Math.Max(4, qRight - qLeft - 2)) + "]";
            var w = TerminalText.Width(tag);
            var x = alignRight ? Math.Max(qLeft, qRight - w + 1) : qLeft;
            canvas.PutText(x, y, tag);
            occupied.Add((x, x + w - 1, y));
        }

        // Q1=top-right, Q2=top-left, Q3=bottom-left, Q4=bottom-right
        PlaceQuadHeader(quadrants[1], 2, midX - 2, 1, alignRight: false);
        PlaceQuadHeader(quadrants[0], midX + 2, right - 2, 1, alignRight: true);
        PlaceQuadHeader(quadrants[2], 2, midX - 2, bot - 1, alignRight: false);
        PlaceQuadHeader(quadrants[3], midX + 2, right - 2, bot - 1, alignRight: true);

        var overflowLegend = new List<string>();
        foreach (var (lbl, px, py) in points)
        {
            var isRight = px >= 0.5;
            var isTop = py >= 0.5;
            var qLeft = isRight ? midX + 2 : 2;
            var qRight = isRight ? right - 2 : midX - 2;
            var qTop = isTop ? 2 : midY + 1;
            var qBot = isTop ? midY - 1 : bot - 2;

            var localX = isRight ? (px - 0.5) * 2.0 : px * 2.0;
            var localY = isTop ? (1.0 - py) * 2.0 : (0.5 - py) * 2.0;
            var idealY = Math.Clamp(qTop + (int)Math.Round(localY * (qBot - qTop)), qTop, qBot);

            var marker = "● " + TerminalText.Clip(lbl, Math.Max(4, qRight - qLeft - 2));
            var markerW = TerminalText.Width(marker);
            var idealX = Math.Clamp(qLeft + (int)Math.Round(localX * Math.Max(0, qRight - qLeft - markerW + 1)),
                qLeft, Math.Max(qLeft, qRight - markerW + 1));

            bool Free(int tx, int ty, int tw) =>
                tx >= qLeft && tx + tw - 1 <= qRight && ty >= qTop && ty <= qBot &&
                !occupied.Any(o => o.Y == ty && tx + tw - 1 >= o.X1 && tx <= o.X2);

            var placed = false;
            int[] dyOrder = [0, 1, -1, 2, -2, 3, -3, 4, -4];
            foreach (var dy in dyOrder)
            {
                var ty = idealY + dy;
                if (ty < qTop || ty > qBot) continue;
                int[] dxOrder = [0, -2, 2, -4, 4, -(idealX - qLeft)];
                foreach (var dx in dxOrder)
                {
                    var tx = Math.Clamp(idealX + dx, qLeft, Math.Max(qLeft, qRight - markerW + 1));
                    if (Free(tx, ty, markerW))
                    {
                        canvas.PutText(tx, ty, marker);
                        occupied.Add((tx, tx + markerW - 1, ty));
                        placed = true;
                        break;
                    }
                }
                if (placed) break;
            }

            if (!placed)
            {
                var idxTag = $"●{overflowLegend.Count + 1}";
                overflowLegend.Add($"{idxTag} {lbl} ({px:0.##}, {py:0.##})");
                for (var ty = qTop; ty <= qBot && !placed; ty++)
                {
                    for (var tx = qLeft; tx <= qRight - TerminalText.Width(idxTag) + 1; tx++)
                    {
                        if (Free(tx, ty, TerminalText.Width(idxTag)))
                        {
                            canvas.PutText(tx, ty, idxTag);
                            occupied.Add((tx, tx + TerminalText.Width(idxTag) - 1, ty));
                            placed = true;
                            break;
                        }
                    }
                }
            }
        }

        foreach (var line in canvas.ToLines())
            rows.Add("  " + line);

        if (yLow.Length > 0)
            rows.Add("  ▼ " + yLow);
        if (xLow.Length > 0 || xHigh.Length > 0)
        {
            var arrowSpan = Math.Max(4, gridW - TerminalText.Width(xLow) - TerminalText.Width(xHigh) - 4);
            rows.Add($"  {xLow} {new string('─', arrowSpan)}▶ {xHigh}".TrimEnd());
        }
        foreach (var item in overflowLegend)
            rows.Add("  " + item);

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    // ───────────────────────── Sankey Diagram ─────────────────────────

    private sealed record SankeyFlow(string Source, string Target, double Value);

    private static bool TryRenderSankey(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var flows = new List<SankeyFlow>();

        for (var i = 1; i < lines.Count; i++)
        {
            var fields = ParseCsvRow(lines[i]);
            if (fields.Count < 3) continue;
            var src = CleanLabel(fields[0]);
            var tgt = CleanLabel(fields[1]);
            if (src.Length == 0 || tgt.Length == 0) continue;
            if (!double.TryParse(fields[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val <= 0)
                continue;
            flows.Add(new SankeyFlow(src, tgt, val));
        }

        if (flows.Count == 0)
        {
            reason = "未识别到 Sankey 流量数据";
            return false;
        }

        // Group by source ordered by topological stage (sources with zero in-degree first).
        var targetsSet = new HashSet<string>(flows.Select(f => f.Target), StringComparer.Ordinal);
        var sourceOrder = flows.Select(f => f.Source).Distinct(StringComparer.Ordinal).ToList();
        var stage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in sourceOrder) stage[s] = targetsSet.Contains(s) ? 1 : 0;
        for (var pass = 0; pass < sourceOrder.Count; pass++)
        {
            foreach (var f in flows)
            {
                if (stage.TryGetValue(f.Source, out var ss) && stage.TryGetValue(f.Target, out var ts) && ss + 1 > ts)
                    stage[f.Target] = ss + 1;
            }
        }
        var orderedSources = sourceOrder.OrderBy(s => stage[s]).ToList();

        var maxVal = Math.Max(1e-9, flows.Max(f => f.Value));
        var targetW = Math.Clamp(flows.Max(f => TerminalText.Width(f.Target)), 6, Math.Max(6, width / 3));
        var valSampleW = flows.Max(f => $"{f.Value:0.##} (100.0%)".Length);
        var barW = Math.Clamp(width - targetW - valSampleW - 14, 8, 28);

        var rows = new List<string> { "  ◆ Sankey Flow" };
        foreach (var src in orderedSources)
        {
            var group = flows.Where(f => string.Equals(f.Source, src, StringComparison.Ordinal)).ToList();
            var totalOut = Math.Max(1e-9, group.Sum(f => f.Value));
            rows.Add($"  ▸ {src} (总计 {totalOut:0.##})");

            for (var k = 0; k < group.Count; k++)
            {
                var f = group[k];
                var branch = k == group.Count - 1 ? "└─ " : "├─ ";
                var pct = f.Value / totalOut * 100.0;
                var units = f.Value / maxVal * barW;
                var full = Math.Clamp((int)Math.Floor(units), 0, barW);
                var frac = units - full;
                var tail = (frac >= 0.25 || full == 0) && full < barW ? "▓" : "";
                if (full == 0 && tail.Length == 0) tail = "▓";
                var bar = new string('█', full) + tail + "▶";
                var paddedTarget = PadRight(TerminalText.Clip(f.Target, targetW), targetW);
                var paddedBar = PadRight(bar, barW + 2);
                rows.Add($"    {branch}{paddedTarget}  {paddedBar}  {f.Value:0.##} ({pct:0.0}%)");
            }
        }

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    private static List<string> ParseCsvRow(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var inQuote = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuote && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else inQuote = !inQuote;
            }
            else if (ch == ',' && !inQuote)
            {
                list.Add(sb.ToString().Trim());
                sb.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }
        list.Add(sb.ToString().Trim());
        return list;
    }

    // ───────────────────────── Block Diagram (block-beta) ─────────────────────────

    private sealed record BlockItem(string Id, string Label, NodeShape Shape, int Span, bool IsSpace);
    private sealed record PlacedBlock(BlockItem Item, int Row, int Col, int X, int Y, int W, int H);
    private sealed record BlockLink(string FromId, string ToId, string Label, bool Dashed, bool Bidirectional);

    private static bool TryRenderBlockDiagram(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var explicitColumns = 0;
        var items = new List<BlockItem>();
        var links = new List<BlockLink>();
        var maxLineCols = 0;

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var first = FirstWord(line).ToLowerInvariant();
            if (first == "columns")
            {
                var arg = line.Length > 7 ? line[7..].Trim() : "";
                if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cols) && cols > 0)
                    explicitColumns = Math.Min(cols, 12);
                continue;
            }
            if (first is "style" or "classdef" or "class" or "end" || first.StartsWith("block", StringComparison.Ordinal))
                continue;

            if (TryParseBlockLink(line, out var link))
            {
                links.Add(link);
                continue;
            }

            var parsed = ParseBlockItems(line);
            if (parsed.Count > 0)
            {
                items.AddRange(parsed);
                maxLineCols = Math.Max(maxLineCols, parsed.Sum(p => p.Span));
            }
        }

        if (items.Count == 0)
        {
            reason = "未识别到 block-beta 模块定义";
            return false;
        }

        var columns = explicitColumns > 0 ? explicitColumns : Math.Clamp(maxLineCols, 1, 6);
        var cells = new List<(BlockItem Item, int Row, int Col)>();
        var r = 0;
        var c = 0;
        foreach (var item in items)
        {
            var span = Math.Clamp(item.Span, 1, columns);
            if (c + span > columns)
            {
                r++;
                c = 0;
            }
            if (!item.IsSpace)
                cells.Add((item with { Span = span }, r, c));
            c += span;
            if (c >= columns)
            {
                r++;
                c = 0;
            }
        }

        if (cells.Count == 0)
        {
            reason = "未识别到有效块节点";
            return false;
        }

        var totalRows = cells.Max(x => x.Row) + 1;
        var hasHorizontalLink = links.Any(l =>
        {
            var a = cells.FirstOrDefault(x => x.Item.Id == l.FromId);
            var b = cells.FirstOrDefault(x => x.Item.Id == l.ToId);
            return a.Item is not null && b.Item is not null && a.Row == b.Row;
        });
        var hGap = hasHorizontalLink && width >= columns * 10 + (columns - 1) * 5 ? 5 : 3;
        var vGap = links.Any(l =>
        {
            var a = cells.FirstOrDefault(x => x.Item.Id == l.FromId);
            var b = cells.FirstOrDefault(x => x.Item.Id == l.ToId);
            return a.Item is not null && b.Item is not null && (a.Row != b.Row || Math.Abs(a.Col - b.Col) > a.Item.Span);
        }) ? 3 : 1;

        var maxSingleW = cells.Where(x => x.Item.Span == 1)
            .Select(x => TerminalText.Width(x.Item.Label) + 4)
            .DefaultIfEmpty(8).Max();
        var maxUnitW = Math.Max(6, (width - (columns - 1) * hGap - 2) / columns);
        var colW = Math.Clamp(maxSingleW, 6, maxUnitW);
        const int boxH = 3;

        var placed = new Dictionary<string, PlacedBlock>(StringComparer.Ordinal);
        foreach (var (item, rowIdx, colIdx) in cells)
        {
            var bw = item.Span * colW + (item.Span - 1) * hGap;
            var bx = colIdx * (colW + hGap);
            var by = rowIdx * (boxH + vGap);
            placed[item.Id] = new PlacedBlock(item, rowIdx, colIdx, bx, by, bw, boxH);
        }

        var canvasW = columns * colW + (columns - 1) * hGap + 2;
        var canvasH = totalRows * boxH + (totalRows - 1) * vGap;
        var canvas = new Canvas(Math.Max(1, canvasW), Math.Max(1, canvasH));

        foreach (var pb in placed.Values)
        {
            var node = new Node(pb.Item.Id) { Label = pb.Item.Label, Shape = pb.Item.Shape };
            DrawNodeBox(canvas, new FlowBox(node, pb.Row, pb.Col, pb.X, pb.Y, pb.W, pb.H, pb.Item.Label));
        }

        foreach (var l in links)
        {
            if (!placed.TryGetValue(l.FromId, out var a) || !placed.TryGetValue(l.ToId, out var b))
                continue;
            var hChar = l.Dashed ? '┄' : '─';
            var vChar = l.Dashed ? '┆' : '│';

            if (a.Row == b.Row)
            {
                var left = a.X < b.X ? a : b;
                var right = a.X < b.X ? b : a;
                var goingRight = b.X > a.X;
                if (left.Col + left.Item.Span == right.Col)
                {
                    var sx = left.X + left.W;
                    var ex = right.X - 1;
                    var y = left.Y + 1;
                    canvas.DrawHOrdered(sx, ex, y, hChar);
                    canvas.Put(goingRight ? ex : sx, y, goingRight ? '▶' : '◀');
                    if (l.Bidirectional) canvas.Put(goingRight ? sx : ex, y, goingRight ? '◀' : '▶');
                    if (l.Label.Length > 0 && ex - sx + 1 >= TerminalText.Width(l.Label))
                        canvas.PutText(sx, Math.Max(0, y - 1), TerminalText.Clip(l.Label, ex - sx + 1));
                    continue;
                }
            }

            var x1 = a.X + a.W / 2;
            var x2 = b.X + b.W / 2;
            var goingDown = b.Row >= a.Row;
            var y1 = goingDown ? a.Y + a.H : a.Y - 1;
            var y2 = goingDown ? b.Y - 1 : b.Y + b.H;
            if (x1 == x2 && a.Row != b.Row)
            {
                canvas.DrawVLine(x1, y1, y2, vChar);
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
            }
            else
            {
                var midY = goingDown ? Math.Min(y2, y1 + 1) : Math.Max(y2, y1 - 1);
                canvas.DrawVLine(x1, y1, midY, vChar);
                canvas.DrawHLine(x1, x2, midY, hChar);
                canvas.DrawVLine(x2, midY, y2, vChar);
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
            }
        }

        output = canvas.ToLines().Select(l => TerminalText.Clip(l, width)).ToArray();
        return output.Length > 0;
    }

    private static bool TryParseBlockLink(string line, out BlockLink link)
    {
        link = null!;
        var pos = 0;
        SkipSpace(line, ref pos);
        var s = pos;
        while (pos < line.Length && (char.IsLetterOrDigit(line[pos]) || line[pos] is '_' or '-') &&
               !(line[pos] == '-' && pos + 1 < line.Length && line[pos + 1] is '-' or '.' or '>'))
            pos++;
        if (pos == s) return false;
        var from = line[s..pos];
        if (!TryParseConnector(line, ref pos, out var lbl, out var dashed, out var bidir))
            return false;
        SkipSpace(line, ref pos);
        if (pos < line.Length && line[pos] == '|')
        {
            var close = line.IndexOf('|', pos + 1);
            if (close < 0) return false;
            lbl = line[(pos + 1)..close].Trim();
            pos = close + 1;
            SkipSpace(line, ref pos);
        }
        var ts = pos;
        while (pos < line.Length && (char.IsLetterOrDigit(line[pos]) || line[pos] is '_' or '-'))
            pos++;
        if (pos == ts) return false;
        var to = line[ts..pos];
        link = new BlockLink(from, to, CleanLabel(lbl).Trim('"'), dashed, bidir);
        return true;
    }

    private static List<BlockItem> ParseBlockItems(string line)
    {
        var items = new List<BlockItem>();
        var pos = 0;
        while (pos < line.Length)
        {
            SkipSpace(line, ref pos);
            if (pos >= line.Length) break;
            var start = pos;
            while (pos < line.Length && (char.IsLetterOrDigit(line[pos]) || line[pos] is '_' or '-'))
                pos++;
            if (pos == start) { pos++; continue; }
            var id = line[start..pos];
            if (id.Equals("space", StringComparison.OrdinalIgnoreCase))
            {
                var span = ParseOptionalSpan(line, ref pos);
                items.Add(new BlockItem(id, "", NodeShape.Default, span, IsSpace: true));
                continue;
            }

            var label = id;
            var shape = NodeShape.Square;
            var dummy = new Node(id);
            if (StartsAt(line, pos, "([") && ReadDelimitedLabel(line, ref pos, "([", "])", NodeShape.Stadium, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (StartsAt(line, pos, "[(") && ReadDelimitedLabel(line, ref pos, "[(", ")]", NodeShape.Round, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (StartsAt(line, pos, "((") && ReadDelimitedLabel(line, ref pos, "((", "))", NodeShape.Circle, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (StartsAt(line, pos, "{{") && ReadDelimitedLabel(line, ref pos, "{{", "}}", NodeShape.Diamond, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (pos < line.Length && line[pos] == '[' && ReadDelimitedLabel(line, ref pos, "[", "]", NodeShape.Square, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (pos < line.Length && line[pos] == '(' && ReadDelimitedLabel(line, ref pos, "(", ")", NodeShape.Round, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);
            else if (pos < line.Length && line[pos] == '{' && ReadDelimitedLabel(line, ref pos, "{", "}", NodeShape.Diamond, dummy))
                (label, shape) = (dummy.Label, dummy.Shape);

            var colSpan = ParseOptionalSpan(line, ref pos);
            items.Add(new BlockItem(id, label.Length > 0 ? label : id, shape, colSpan, IsSpace: false));
        }
        return items;
    }

    private static int ParseOptionalSpan(string line, ref int pos)
    {
        if (pos >= line.Length || line[pos] != ':') return 1;
        pos++;
        var s = pos;
        while (pos < line.Length && char.IsDigit(line[pos])) pos++;
        return pos > s && int.TryParse(line[s..pos], NumberStyles.Integer, CultureInfo.InvariantCulture, out var span) && span > 0
            ? span
            : 1;
    }

    // ───────────────────────── Flowchart Parser ─────────────────────────

    private static bool TryHeader(string line, out string direction)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        direction = "";
        if (parts.Length < 1 || parts[0] is not ("flowchart" or "graph")) return false;
        var dir = parts.Length >= 2 ? parts[1].ToUpperInvariant() : "TD";
        if (dir is not ("TD" or "TB" or "LR" or "RL" or "BT")) return false;
        direction = dir == "TB" ? "TD" : dir;
        return true;
    }

    private static bool TryParseFlowStatement(string line, Dictionary<string, Node> nodes, List<Node> order,
        List<Edge> edges, string? activeSubgraph, out string reason)
    {
        reason = "";
        var position = 0;
        if (!TryNodeGroup(line, ref position, nodes, order, activeSubgraph, out var fromGroup))
        {
            reason = "节点语法无效：" + line;
            return false;
        }
        SkipSpace(line, ref position);
        if (position == line.Length) return true;

        while (position < line.Length)
        {
            if (!TryParseConnector(line, ref position, out var label, out var dashed, out var bidirectional))
            {
                reason = "不支持的连线语法：" + line[position..];
                return false;
            }
            SkipSpace(line, ref position);
            if (position < line.Length && line[position] == '|')
            {
                var close = line.IndexOf('|', position + 1);
                if (close < 0)
                {
                    reason = "条件标签缺少右竖线";
                    return false;
                }
                label = line[(position + 1)..close].Trim();
                position = close + 1;
                SkipSpace(line, ref position);
            }
            if (!TryNodeGroup(line, ref position, nodes, order, activeSubgraph, out var toGroup))
            {
                reason = "连线目标节点无效";
                return false;
            }
            var cleanLabel = CleanLabel(label).Trim('"');
            foreach (var f in fromGroup)
                foreach (var t in toGroup)
                    edges.Add(new(f, t, cleanLabel, dashed, bidirectional));
            fromGroup = toGroup;
            SkipSpace(line, ref position);
        }
        return true;
    }

    private static bool TryNodeGroup(string line, ref int position, Dictionary<string, Node> nodes, List<Node> order,
        string? activeSubgraph, out List<Node> group)
    {
        group = [];
        if (!TryNode(line, ref position, nodes, order, activeSubgraph, out var first)) return false;
        group.Add(first);
        while (true)
        {
            var saved = position;
            SkipSpace(line, ref position);
            if (position < line.Length && line[position] == '&')
            {
                position++;
                if (!TryNode(line, ref position, nodes, order, activeSubgraph, out var next)) return false;
                group.Add(next);
                continue;
            }
            position = saved;
            break;
        }
        return true;
    }

    private static bool TryParseConnector(string line, ref int position, out string? label, out bool dashed, out bool bidirectional)
    {
        label = null;
        dashed = false;
        bidirectional = false;
        SkipSpace(line, ref position);
        if (position >= line.Length) return false;

        if (StartsAt(line, position, "<-->")) { position += 4; bidirectional = true; return true; }
        if (StartsAt(line, position, "<-.->")) { position += 5; dashed = true; bidirectional = true; return true; }
        if (StartsAt(line, position, "<==>")) { position += 4; bidirectional = true; return true; }
        if (StartsAt(line, position, "-.->")) { position += 4; dashed = true; return true; }
        if (StartsAt(line, position, "-.-")) { position += 3; dashed = true; return true; }
        if (StartsAt(line, position, "==>")) { position += 3; return true; }
        if (StartsAt(line, position, "-->")) { position += 3; return true; }
        if (StartsAt(line, position, "---")) { position += 3; return true; }
        if (StartsAt(line, position, "-."))
        {
            position += 2;
            var close = line.IndexOf(".->", position, StringComparison.Ordinal);
            if (close < 0) close = line.IndexOf(".-", position, StringComparison.Ordinal);
            if (close < 0) return false;
            label = line[position..close].Trim();
            dashed = true;
            position = close + (StartsAt(line, close, ".->") ? 3 : 2);
            return true;
        }
        if (StartsAt(line, position, "=="))
        {
            position += 2;
            var close = line.IndexOf("==>", position, StringComparison.Ordinal);
            if (close < 0) return false;
            label = line[position..close].Trim();
            position = close + 3;
            return true;
        }
        if (StartsAt(line, position, "--"))
        {
            position += 2;
            var close = line.IndexOf("-->", position, StringComparison.Ordinal);
            if (close < 0) close = line.IndexOf("---", position, StringComparison.Ordinal);
            if (close < 0) return false;
            label = line[position..close].Trim();
            position = close + 3;
            return true;
        }
        return false;
    }

    private static bool TryNode(string line, ref int position, Dictionary<string, Node> nodes, List<Node> order,
        string? activeSubgraph, out Node node)
    {
        node = null!;
        SkipSpace(line, ref position);
        var start = position;
        while (position < line.Length &&
               (char.IsLetterOrDigit(line[position]) || line[position] is '_' or '-' or '.') &&
               !(line[position] == '-' && position + 1 < line.Length && line[position + 1] is '-' or '.' or '>'))
            position++;
        if (position == start) return false;
        var id = line[start..position];
        if (!nodes.TryGetValue(id, out node!))
        {
            node = new Node(id) { Subgraph = activeSubgraph };
            nodes.Add(id, node);
            order.Add(node);
        }
        else if (node.Subgraph is null && activeSubgraph is not null)
        {
            node.Subgraph = activeSubgraph;
        }

        SkipSpace(line, ref position);
        if (StartsAt(line, position, ":::")) SkipInlineClass(line, ref position);
        if (position >= line.Length) return true;
        bool ok;
        if (StartsAt(line, position, "(["))
            ok = ReadDelimitedLabel(line, ref position, "([", "])", NodeShape.Stadium, node);
        else if (StartsAt(line, position, "[["))
            ok = ReadDelimitedLabel(line, ref position, "[[", "]]", NodeShape.Square, node);
        else if (StartsAt(line, position, "[("))
            ok = ReadDelimitedLabel(line, ref position, "[(", ")]", NodeShape.Round, node);
        else if (StartsAt(line, position, "(("))
            ok = ReadDelimitedLabel(line, ref position, "((", "))", NodeShape.Circle, node);
        else if (StartsAt(line, position, "{{"))
            ok = ReadDelimitedLabel(line, ref position, "{{", "}}", NodeShape.Diamond, node);
        else if (line[position] == '[')
            ok = ReadDelimitedLabel(line, ref position, "[", "]", NodeShape.Square, node);
        else if (line[position] == '(')
            ok = ReadDelimitedLabel(line, ref position, "(", ")", NodeShape.Round, node);
        else if (line[position] == '{')
            ok = ReadDelimitedLabel(line, ref position, "{", "}", NodeShape.Diamond, node);
        else
            ok = true;

        if (ok && StartsAt(line, position, ":::")) SkipInlineClass(line, ref position);
        return ok;
    }

    private static void SkipInlineClass(string line, ref int position)
    {
        position += 3;
        while (position < line.Length && (char.IsLetterOrDigit(line[position]) || line[position] is '_' or '-'))
            position++;
    }

    private static bool ReadDelimitedLabel(string line, ref int position, string open, string close, NodeShape shape, Node node)
    {
        position += open.Length;
        var end = line.IndexOf(close, position, StringComparison.Ordinal);
        if (end < 0) return false;
        var raw = line[position..end].Trim();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1];
        node.Label = CleanLabel(raw.Replace("<br/>", " ", StringComparison.OrdinalIgnoreCase)
            .Replace("<br>", " ", StringComparison.OrdinalIgnoreCase));
        node.Shape = shape;
        position = end + close.Length;
        return true;
    }

    // ───────────────────────── 2D Display-Width Canvas ─────────────────────────

    private sealed class Canvas
    {
        private readonly int _w;
        private readonly int _h;
        private readonly string[,] _cells;
        private readonly bool[,] _wideTrail;

        public int Width => _w;
        public int Height => _h;

        public Canvas(int w, int h)
        {
            _w = Math.Max(1, w);
            _h = Math.Max(1, h);
            _cells = new string[_h, _w];
            _wideTrail = new bool[_h, _w];
            for (var y = 0; y < _h; y++)
                for (var x = 0; x < _w; x++)
                    _cells[y, x] = " ";
        }

        public void Put(int x, int y, char ch)
        {
            if ((uint)x >= (uint)_w || (uint)y >= (uint)_h) return;
            var existing = _cells[y, x];
            if (existing.Length == 1 && IsBoxDrawing(existing[0]) && IsBoxDrawing(ch))
                ch = MergeBox(existing[0], ch);
            _cells[y, x] = ch.ToString();
            _wideTrail[y, x] = false;
        }

        public void PutRaw(int x, int y, char ch)
        {
            if ((uint)x >= (uint)_w || (uint)y >= (uint)_h) return;
            _cells[y, x] = ch.ToString();
            _wideTrail[y, x] = false;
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
                    for (var k = 1; k < rw; k++)
                    {
                        _cells[y, col + k] = "";
                        _wideTrail[y, col + k] = true;
                    }
                }
                col += rw;
            }
        }

        public void DrawHLine(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h) return;
            var a = Math.Min(x1, x2);
            var b = Math.Max(x1, x2);
            for (var x = a; x <= b; x++) Put(x, y, ch);
        }

        public void DrawHOrdered(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h || x1 > x2) return;
            for (var x = x1; x <= x2; x++) Put(x, y, ch);
        }

        public void DrawVLine(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w) return;
            var a = Math.Min(y1, y2);
            var b = Math.Max(y1, y2);
            for (var y = a; y <= b; y++) Put(x, y, ch);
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

        private static bool IsBoxDrawing(char c) =>
            c is '─' or '┄' or '│' or '┆' or '┌' or '┐' or '└' or '┘' or '╭' or '╮' or '╰' or '╯' or '├' or '┤' or '┬' or '┴' or '┼';

        private static char MergeBox(char a, char b)
        {
            if (a == b) return a;
            if ((a is '─' or '┄' && b is '│' or '┆') || (b is '─' or '┄' && a is '│' or '┆')) return '┼';
            if ((a is '╰' or '└' && b is '╯' or '┘') || (b is '╰' or '└' && a is '╯' or '┘')) return '┴';
            if ((a is '╭' or '┌' && b is '╮' or '┐') || (b is '╭' or '┌' && a is '╮' or '┐')) return '┬';
            if ((a is '╭' or '┌' && b is '╰' or '└') || (b is '╭' or '┌' && a is '╰' or '└')) return '├';
            if ((a is '╮' or '┐' && b is '╯' or '┘') || (b is '╮' or '┐' && a is '╯' or '┘')) return '┤';
            if ((a is '─' or '┄' && b is '╭' or '╮' or '┌' or '┐') || (b is '─' or '┄' && a is '╭' or '╮' or '┌' or '┐')) return '┬';
            if ((a is '─' or '┄' && b is '╰' or '╯' or '└' or '┘') || (b is '─' or '┄' && a is '╰' or '╯' or '└' or '┘')) return '┴';
            if ((a is '│' or '┆' && b is '╭' or '╰' or '┌' or '└') || (b is '│' or '┆' && a is '╭' or '╰' or '┌' or '└')) return '├';
            if ((a is '│' or '┆' && b is '╮' or '╯' or '┐' or '┘') || (b is '│' or '┆' && a is '╮' or '╯' or '┐' or '┘')) return '┤';
            return b;
        }
    }

    // ───────────────────────── Helpers ─────────────────────────

    private static (string From, string To, string Label)? Transition(string line)
    {
        var arrow = line.IndexOf("-->", StringComparison.Ordinal);
        if (arrow < 0) arrow = line.IndexOf("->", StringComparison.Ordinal);
        if (arrow <= 0) return null;
        var from = line[..arrow].Trim();
        var rest = line[(arrow + (line.AsSpan(arrow).StartsWith("-->") ? 3 : 2))..].Trim();
        var colon = rest.IndexOf(':');
        var to = (colon < 0 ? rest : rest[..colon]).Trim();
        var label = colon < 0 ? "" : CleanLabel(rest[(colon + 1)..]);
        return from.Length == 0 || to.Length == 0 ? null : (from, to, label);
    }

    private static string StripComment(string line)
    {
        var idx = line.IndexOf("%%", StringComparison.Ordinal);
        return idx < 0 ? line : line[..idx];
    }

    private static IEnumerable<string> SplitSemicolons(string line)
    {
        var inQuote = false;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuote = !inQuote;
            else if (line[i] == ';' && !inQuote)
            {
                yield return line[start..i];
                start = i + 1;
            }
        }
        yield return line[start..];
    }

    private static string FirstWord(string line)
    {
        var space = line.IndexOfAny([' ', '\t']);
        return space < 0 ? line : line[..space];
    }

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }

    private static string CleanLabel(string? value) => TerminalText.SingleLine(value ?? "").Trim();

    private static bool StartsAt(string text, int at, string value) =>
        at + value.Length <= text.Length && text.AsSpan(at, value.Length).SequenceEqual(value);

    private static void SkipSpace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
    }
}
