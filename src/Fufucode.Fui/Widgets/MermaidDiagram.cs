using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Fufucode.Fui;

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

    private sealed record Edge(Node From, Node To, string Label, bool Dashed = false, bool Bidirectional = false);

    [GeneratedRegex(@"^([A-Za-z0-9_\u4e00-\u9fff.\-]+)\s*(-->>|->>|-->|->|--x|-x|--\)|-\))\s*([A-Za-z0-9_\u4e00-\u9fff.\-]+)\s*:\s*(.*)$")]
    private static partial Regex SeqMessageRegex();

    [GeneratedRegex(@"^Note\s+(left of|right of|over)\s+([^:]+)\s*:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeqNoteRegex();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(w|d|h|m|s)$", RegexOptions.IgnoreCase)]
    private static partial Regex GanttDurationRegex();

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
        string? activeSubgraph = null;

        for (var i = 1; i < lines.Count; i++)
        {
            foreach (var part in SplitSemicolons(lines[i]))
            {
                var stmt = part.Trim();
                if (stmt.Length == 0) continue;
                var first = FirstWord(stmt);
                if (first.Equals("subgraph", StringComparison.OrdinalIgnoreCase))
                {
                    activeSubgraph = stmt.Length > 8 ? CleanLabel(stmt[8..]).Trim('"') : "组";
                    continue;
                }
                if (first.Equals("end", StringComparison.OrdinalIgnoreCase))
                {
                    activeSubgraph = null;
                    continue;
                }
                if (first is "classDef" or "class" or "style" or "linkStyle" or "click" or "direction")
                    continue;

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

        // Try authored direction first; if LR/RL overflows width, auto-compare with TD so wide graphs stay crisp.
        var isHorizontal = direction is "LR" or "RL";
        var primary = isHorizontal
            ? RenderFlowHorizontal(order, edges, reversed: direction == "RL", width)
            : RenderFlowVertical(order, edges, reversed: direction == "BT", width);

        var primaryMax = primary.Length == 0 ? 0 : primary.Max(s => TerminalText.Width(s));
        string[] chosen = primary;
        if (isHorizontal && primaryMax > width)
        {
            var vertical = RenderFlowVertical(order, edges, reversed: false, width);
            var verticalMax = vertical.Length == 0 ? 0 : vertical.Max(s => TerminalText.Width(s));
            if (verticalMax <= width || verticalMax < primaryMax)
                chosen = vertical;
        }

        output = chosen.Select(line => TerminalText.Clip(line, width)).ToArray();
        return output.Length > 0;
    }

    private sealed record FlowBox(Node Node, int Layer, int Rank, int X, int Y, int W, int H, string DisplayText);

    private static (Dictionary<string, int> Layers, List<Edge> ForwardEdges, List<Edge> BackEdges) AssignLayers(
        List<Node> order, List<Edge> edges)
    {
        var outgoing = order.ToDictionary(n => n.Id, _ => new List<Edge>(), StringComparer.Ordinal);
        foreach (var e in edges) outgoing[e.From.Id].Add(e);

        // Identify back-edges via DFS so cycles (like D --> A) become clean feedback edges.
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unvisited, 1=visiting, 2=done
        var backSet = new HashSet<int>();
        var edgeIndex = new Dictionary<Edge, int>();
        for (var i = 0; i < edges.Count; i++) edgeIndex[edges[i]] = i;

        void Dfs(Node u)
        {
            state[u.Id] = 1;
            foreach (var e in outgoing[u.Id])
            {
                var s = state.GetValueOrDefault(e.To.Id);
                if (s == 1)
                {
                    backSet.Add(edgeIndex[e]);
                }
                else if (s == 0)
                {
                    Dfs(e.To);
                }
            }
            state[u.Id] = 2;
        }

        foreach (var n in order)
            if (state.GetValueOrDefault(n.Id) == 0) Dfs(n);

        var forward = new List<Edge>();
        var back = new List<Edge>();
        for (var i = 0; i < edges.Count; i++)
        {
            if (backSet.Contains(i)) back.Add(edges[i]);
            else forward.Add(edges[i]);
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
        return (layer, forward, back);
    }

    private static string[] RenderFlowHorizontal(List<Node> order, List<Edge> edges, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back) = AssignLayers(order, edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in order) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var columns = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<Node>()).ToArray();
        foreach (var n in order) columns[layerMap[n.Id]].Add(n);

        // Compute box sizes per node.
        var texts = order.ToDictionary(n => n.Id, FormatNodeLabel, StringComparer.Ordinal);
        var boxWidths = order.ToDictionary(n => n.Id, n => Math.Max(6, TerminalText.Width(texts[n.Id]) + 4), StringComparer.Ordinal);
        var colWidths = columns.Select(col => col.Count == 0 ? 6 : col.Max(n => boxWidths[n.Id])).ToArray();

        // Compute horizontal gap between adjacent layers based on longest edge label crossing that gap.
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
            colGaps[c] = Math.Max(5, maxLabel + 4);
        }

        // Compute X origin of each layer.
        var colX = new int[maxLayer + 1];
        var cursorX = 0;
        for (var c = 0; c <= maxLayer; c++)
        {
            colX[c] = cursorX;
            cursorX += colWidths[c] + (c < colGaps.Length ? colGaps[c] : 0);
        }

        // Compute Y placement per column (centered relative to tallest column).
        var maxRowsInCol = columns.Max(c => c.Count);
        const int boxH = 3;
        const int rowGap = 2;
        var totalGridH = maxRowsInCol * boxH + Math.Max(0, maxRowsInCol - 1) * rowGap;

        var boxes = new Dictionary<string, FlowBox>(StringComparer.Ordinal);
        for (var c = 0; c <= maxLayer; c++)
        {
            var col = columns[c];
            var colH = col.Count * boxH + Math.Max(0, col.Count - 1) * rowGap;
            var startY = (totalGridH - colH) / 2;
            for (var r = 0; r < col.Count; r++)
            {
                var n = col[r];
                var w = boxWidths[n.Id];
                var x = colX[c] + (colWidths[c] - w) / 2;
                var y = startY + r * (boxH + rowGap);
                boxes[n.Id] = new(n, c, r, x, y, w, boxH, texts[n.Id]);
            }
        }

        var backChannels = back.Count > 0 ? back.Count * 2 + 1 : 0;
        var canvasW = Math.Max(1, cursorX + 2);
        var canvasH = Math.Max(1, totalGridH + backChannels + 1);
        var canvas = new Canvas(canvasW, canvasH);

        // Draw boxes first.
        foreach (var box in boxes.Values)
            DrawNodeBox(canvas, box);

        // Route forward edges horizontally with orthogonal elbows.
        var branchSlot = new Dictionary<int, int>();
        foreach (var e in forward)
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
                    canvas.PutText(Math.Max(0, lx), ly, e.Label);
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
                    canvas.PutText(lx, ly, e.Label);
                }
            }
        }

        // Route back-edges cleanly along bottom feedback channels.
        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var channelY = totalGridH + 1 + i * 2;
            var startX = a.X + a.W / 2;
            var endX = b.X + b.W / 2;
            var startY = a.Y + a.H;
            var endY = b.Y + b.H;
            canvas.DrawVLine(startX, startY, channelY, '│');
            canvas.DrawHLine(startX, endX, channelY, '─');
            canvas.DrawVLine(endX, channelY, endY, '│');
            canvas.Put(endX, endY, '▲');
            if (e.Label.Length > 0)
            {
                var lx = (startX + endX - TerminalText.Width(e.Label)) / 2;
                canvas.PutText(Math.Max(0, lx), Math.Max(0, channelY - 1), e.Label);
            }
        }

        return canvas.ToLines();
    }

    private static string[] RenderFlowVertical(List<Node> order, List<Edge> edges, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back) = AssignLayers(order, edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in order) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var rows = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<Node>()).ToArray();
        foreach (var n in order) rows[layerMap[n.Id]].Add(n);

        var texts = order.ToDictionary(n => n.Id, FormatNodeLabel, StringComparer.Ordinal);
        var boxWidths = order.ToDictionary(n => n.Id,
            n => Math.Clamp(TerminalText.Width(texts[n.Id]) + 4, 6, Math.Max(8, maxWidth - 6)), StringComparer.Ordinal);

        const int boxH = 3;
        const int colGap = 3;
        const int rowGap = 3;

        var rowWidths = rows.Select(r => r.Sum(n => boxWidths[n.Id]) + Math.Max(0, r.Count - 1) * colGap).ToArray();
        var gridW = Math.Max(12, rowWidths.DefaultIfEmpty(12).Max());
        var leftMargin = back.Count > 0 ? 4 : 0;

        var boxes = new Dictionary<string, FlowBox>(StringComparer.Ordinal);
        for (var l = 0; l <= maxLayer; l++)
        {
            var r = rows[l];
            var startX = leftMargin + Math.Max(0, (gridW - rowWidths[l]) / 2);
            var y = l * (boxH + rowGap);
            var cx = startX;
            for (var c = 0; c < r.Count; c++)
            {
                var n = r[c];
                var w = boxWidths[n.Id];
                boxes[n.Id] = new(n, l, c, cx, y, w, boxH, texts[n.Id]);
                cx += w + colGap;
            }
        }

        var canvasW = leftMargin + gridW + (back.Count > 0 ? back.Count * 3 + 2 : 2);
        var canvasH = (maxLayer + 1) * boxH + maxLayer * rowGap + 1;
        var canvas = new Canvas(canvasW, canvasH);

        foreach (var box in boxes.Values)
            DrawNodeBox(canvas, box);

        foreach (var e in forward)
        {
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var x1 = a.X + a.W / 2;
            var x2 = b.X + b.W / 2;
            var goingDown = b.Y >= a.Y;
            var y1 = goingDown ? a.Y + a.H : a.Y - 1;
            var y2 = goingDown ? b.Y - 1 : b.Y + b.H;
            var vChar = e.Dashed ? '┆' : '│';
            var hChar = e.Dashed ? '┄' : '─';

            if (x1 == x2)
            {
                canvas.DrawVLine(x1, y1, y2, vChar);
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                {
                    var ly = (y1 + y2) / 2;
                    canvas.PutText(x1 + 2, ly, e.Label);
                }
            }
            else
            {
                var midY = goingDown ? a.Y + a.H + 1 : a.Y - 2;
                canvas.DrawVLine(x1, y1, midY, vChar);
                canvas.DrawHLine(x1, x2, midY, hChar);
                canvas.DrawVLine(x2, midY, y2, vChar);
                canvas.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                {
                    var lx = Math.Max(0, x2 - TerminalText.Width(e.Label) / 2);
                    var ly = Math.Clamp(midY, 0, canvasH - 1);
                    canvas.PutText(lx, ly, " " + e.Label + " ");
                }
            }
        }

        // Back-edges routed down the left side channel.
        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From.Id];
            var b = boxes[e.To.Id];
            var channelX = Math.Max(0, leftMargin - 2 - i * 2);
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            canvas.DrawHLine(a.X - 1, channelX, y1, '─');
            canvas.DrawVLine(channelX, y1, y2, '│');
            canvas.DrawHLine(channelX, b.X - 1, y2, '─');
            canvas.Put(b.X - 1, y2, '▶');
            if (e.Label.Length > 0)
                canvas.PutText(channelX + 1, (y1 + y2) / 2, e.Label);
        }

        return canvas.ToLines();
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
    private sealed record SeqMsg(int From, int To, string Label, bool Dashed, bool Cross) : SeqStep;
    private sealed record SeqNote(int StartIdx, int EndIdx, string Placement, string Text) : SeqStep;
    private sealed record SeqFrameStart(string Kind, string Label) : SeqStep;
    private sealed record SeqFrameElse(string Label) : SeqStep;
    private sealed record SeqFrameEnd : SeqStep;

    private static bool TryRenderSequence(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var participants = new List<SeqParticipant>();
        var idToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var steps = new List<SeqStep>();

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

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Equals("autonumber", StringComparison.OrdinalIgnoreCase)) { autoNumber = true; continue; }
            if (line.StartsWith("participant ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("actor ", StringComparison.OrdinalIgnoreCase))
            {
                var rest = line[(line.IndexOf(' ') + 1)..].Trim();
                var asIdx = rest.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asIdx > 0) EnsureParticipant(rest[..asIdx].Trim(), rest[(asIdx + 4)..].Trim());
                else EnsureParticipant(rest);
                continue;
            }
            if (line.StartsWith("activate ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("deactivate ", StringComparison.OrdinalIgnoreCase))
                continue;

            var noteMatch = SeqNoteRegex().Match(line);
            if (noteMatch.Success)
            {
                var placement = noteMatch.Groups[1].Value.ToLowerInvariant();
                var targets = noteMatch.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (targets.Length > 0)
                {
                    var a = EnsureParticipant(targets[0]);
                    var b = targets.Length > 1 ? EnsureParticipant(targets[^1]) : a;
                    steps.Add(new SeqNote(Math.Min(a, b), Math.Max(a, b), placement, CleanLabel(noteMatch.Groups[3].Value)));
                }
                continue;
            }

            var first = FirstWord(line).ToLowerInvariant();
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

            var msgMatch = SeqMessageRegex().Match(line);
            if (msgMatch.Success)
            {
                var from = EnsureParticipant(msgMatch.Groups[1].Value.Trim());
                var arrow = msgMatch.Groups[2].Value;
                var to = EnsureParticipant(msgMatch.Groups[3].Value.Trim());
                var label = CleanLabel(msgMatch.Groups[4].Value);
                if (autoNumber) label = $"{++msgNum}. {label}";
                steps.Add(new SeqMsg(from, to, label, arrow.StartsWith("--", StringComparison.Ordinal), arrow.EndsWith('x')));
            }
        }

        if (participants.Count == 0)
        {
            reason = "未识别到时序图参与者或消息";
            return false;
        }

        var count = participants.Count;
        var boxW = participants.Select(p => Math.Max(6, TerminalText.Width(p.Label) + 4)).ToArray();

        // Compute horizontal centers for each lifeline, ensuring messages between adjacent lifelines fit cleanly.
        var centers = new int[count];
        centers[0] = boxW[0] / 2;
        for (var i = 1; i < count; i++)
        {
            var minGap = boxW[i - 1] / 2 + boxW[i] / 2 + 4;
            foreach (var step in steps)
            {
                if (step is SeqMsg m && Math.Min(m.From, m.To) == i - 1 && Math.Max(m.From, m.To) == i)
                    minGap = Math.Max(minGap, TerminalText.Width(m.Label) + 6);
            }
            centers[i] = centers[i - 1] + minGap;
        }

        // Also guarantee multi-hop messages fit across spanned lifelines.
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

        // Compress gently if slightly wider than viewport while keeping boxes valid.
        var selfExtra = steps.OfType<SeqMsg>().Where(m => m.From == m.To && m.From == count - 1)
            .Select(m => TerminalText.Width(m.Label) + 6).DefaultIfEmpty(0).Max();
        var totalW = centers[^1] + boxW[^1] / 2 + 2 + selfExtra;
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
            totalW = centers[^1] + boxW[^1] / 2 + 2 + selfExtra;
        }

        // Calculate total canvas height.
        var bodyRows = 1; // breathing row under header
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
        var totalH = 3 + bodyRows + 3; // top boxes + body + bottom boxes
        var canvas = new Canvas(Math.Max(1, totalW), totalH);

        // Draw continuous vertical lifelines from row 3 to totalH - 4.
        var lifelineTop = 3;
        var lifelineBottom = totalH - 4;
        for (var i = 0; i < count; i++)
            canvas.DrawVLine(centers[i], lifelineTop, lifelineBottom, '│');

        // Draw top & bottom participant boxes.
        for (var i = 0; i < count; i++)
        {
            var w = boxW[i];
            var x = Math.Max(0, centers[i] - w / 2);
            DrawParticipantBox(canvas, x, 0, w, participants[i].Label, connectBottom: true, center: centers[i]);
            DrawParticipantBox(canvas, x, totalH - 3, w, participants[i].Label, connectTop: true, center: centers[i]);
        }

        // Draw steps.
        var y = 4;
        var frameLeft = Math.Max(0, centers[0] - boxW[0] / 2);
        var frameRight = Math.Min(totalW - 1, centers[^1] + boxW[^1] / 2);
        foreach (var step in steps)
        {
            switch (step)
            {
                case SeqMsg m when m.From == m.To:
                {
                    var cx = centers[m.From];
                    var loopW = Math.Max(4, Math.Min(10, totalW - cx - 2));
                    canvas.PutText(cx + 2, y, m.Label);
                    canvas.DrawHLine(cx, cx + loopW, y + 1, m.Dashed ? '┄' : '─');
                    canvas.Put(cx, y + 1, '├');
                    canvas.Put(cx + loopW, y + 1, '┐');
                    canvas.Put(cx + loopW, y + 2, '│');
                    canvas.DrawHLine(cx, cx + loopW, y + 3, m.Dashed ? '┄' : '─');
                    canvas.Put(cx + 1, y + 3, '◀');
                    canvas.Put(cx + loopW, y + 3, '┘');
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
                    }
                    else
                    {
                        canvas.Put(right, y + 1, '┤');
                        canvas.Put(left + 1, y + 1, m.Cross ? '×' : '◀');
                    }
                    y += 3;
                    break;
                }
                case SeqNote note:
                {
                    var cx = (centers[note.StartIdx] + centers[note.EndIdx]) / 2;
                    var noteW = Math.Min(Math.Max(8, TerminalText.Width(note.Text) + 4), Math.Max(8, totalW - 2));
                    var nx = Math.Clamp(cx - noteW / 2, 0, Math.Max(0, totalW - noteW));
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
        canvas.Put(x, y, rounded ? '╭' : '┌');
        for (var dx = 1; dx <= inner; dx++) canvas.Put(x + dx, y, '─');
        canvas.Put(x + w - 1, y, rounded ? '╮' : '┐');

        canvas.Put(x, y + 1, '│');
        var shown = TerminalText.Clip(label, inner);
        var pad = Math.Max(0, (inner - TerminalText.Width(shown)) / 2);
        canvas.PutText(x + 1 + pad, y + 1, shown);
        canvas.Put(x + w - 1, y + 1, '│');

        canvas.Put(x, y + 2, rounded ? '╰' : '└');
        for (var dx = 1; dx <= inner; dx++) canvas.Put(x + dx, y + 2, '─');
        canvas.Put(x + w - 1, y + 2, rounded ? '╯' : '┘');
    }

    // ───────────────────────── State Diagram ─────────────────────────

    private static bool TryRenderState(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        var order = new List<Node>();
        var edges = new List<Edge>();
        var direction = "TD";

        Node GetState(string raw, bool isTarget)
        {
            var id = raw == "[*]" ? (isTarget ? "__end__" : "__start__") : raw;
            if (!nodes.TryGetValue(id, out var node))
            {
                node = new Node(id)
                {
                    Label = raw == "[*]" ? (isTarget ? "结束" : "开始") : raw,
                    Shape = raw == "[*]" ? NodeShape.Circle : NodeShape.Round
                };
                nodes[id] = node;
                order.Add(node);
            }
            return node;
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith("direction ", StringComparison.OrdinalIgnoreCase))
            {
                direction = line[10..].Trim().ToUpperInvariant();
                continue;
            }
            var t = Transition(line);
            if (t is { } tr)
            {
                var from = GetState(tr.From, isTarget: false);
                var to = GetState(tr.To, isTarget: true);
                edges.Add(new(from, to, tr.Label));
                continue;
            }
            if (line.StartsWith("state ", StringComparison.OrdinalIgnoreCase))
            {
                var asIdx = line.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (asIdx > 6)
                {
                    var label = CleanLabel(line[6..asIdx]).Trim('"');
                    var id = line[(asIdx + 4)..].Trim();
                    var n = GetState(id, isTarget: false);
                    n.Label = label;
                }
            }
        }

        if (order.Count == 0)
        {
            reason = "未识别到状态转移";
            return false;
        }
        var rendered = direction is "LR" or "RL"
            ? RenderFlowHorizontal(order, edges, direction == "RL", width)
            : RenderFlowVertical(order, edges, direction == "BT", width);
        output = rendered.Select(l => TerminalText.Clip(l, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Class Diagram ─────────────────────────

    private static bool TryRenderClass(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var classes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var classOrder = new List<string>();
        var relations = new List<string>();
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
                classes[current].Add(line);
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon > 0 && !line.Contains("--", StringComparison.Ordinal) && !line.Contains("..", StringComparison.Ordinal))
            {
                var name = line[..colon].Trim();
                var member = line[(colon + 1)..].Trim();
                if (name.Length > 0 && member.Length > 0)
                {
                    EnsureClass(name);
                    classes[name].Add(member);
                    continue;
                }
            }
            if (line.Contains("--", StringComparison.Ordinal) || line.Contains("..", StringComparison.Ordinal))
                relations.Add(line);
        }

        if (classOrder.Count == 0 && relations.Count == 0)
        {
            reason = "未识别到类或关系";
            return false;
        }

        var rows = new List<string>();
        foreach (var name in classOrder)
        {
            var members = classes[name];
            var innerW = Math.Clamp(
                Math.Max(TerminalText.Width(name), members.Select(s => TerminalText.Width(s)).DefaultIfEmpty(0).Max()) + 2,
                10, Math.Max(10, width - 2));
            rows.Add("┌" + new string('─', innerW) + "┐");
            var padL = Math.Max(0, (innerW - TerminalText.Width(name)) / 2);
            var centered = new string(' ', padL) + TerminalText.Clip(name, innerW);
            rows.Add("│" + PadRight(centered, innerW) + "│");
            if (members.Count > 0)
            {
                rows.Add("├" + new string('─', innerW) + "┤");
                foreach (var m in members)
                    rows.Add("│ " + PadRight(TerminalText.Clip(m, Math.Max(1, innerW - 2)), Math.Max(1, innerW - 2)) + " │");
            }
            rows.Add("└" + new string('─', innerW) + "┘");
        }
        foreach (var rel in relations)
            rows.Add("  " + FormatRelationArrows(rel));

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
    }

    // ───────────────────────── ER Diagram ─────────────────────────

    private static bool TryRenderEr(List<string> lines, int width, out string[] output, out string reason)
    {
        output = [];
        reason = "";
        var entities = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        var relations = new List<string>();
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
                current = line[..^1].Trim();
                if (current.Length > 0) EnsureEntity(current);
                continue;
            }
            if (current is not null)
            {
                entities[current].Add(line);
                continue;
            }
            if (line.Contains("--", StringComparison.Ordinal) || line.Contains("..", StringComparison.Ordinal))
                relations.Add(line);
        }

        if (order.Count == 0 && relations.Count == 0)
        {
            reason = "未识别到 ER 实体或关系";
            return false;
        }

        var rows = new List<string>();
        foreach (var name in order)
        {
            var fields = entities[name];
            var innerW = Math.Clamp(
                Math.Max(TerminalText.Width(name), fields.Select(s => TerminalText.Width(s)).DefaultIfEmpty(0).Max()) + 2,
                10, Math.Max(10, width - 2));
            rows.Add("┌" + new string('─', innerW) + "┐");
            var padL = Math.Max(0, (innerW - TerminalText.Width(name)) / 2);
            rows.Add("│" + PadRight(new string(' ', padL) + TerminalText.Clip(name, innerW), innerW) + "│");
            if (fields.Count > 0)
            {
                rows.Add("├" + new string('─', innerW) + "┤");
                foreach (var f in fields)
                    rows.Add("│ " + PadRight(TerminalText.Clip(f, Math.Max(1, innerW - 2)), Math.Max(1, innerW - 2)) + " │");
            }
            rows.Add("└" + new string('─', innerW) + "┘");
        }
        foreach (var rel in relations)
            rows.Add("  " + rel);

        output = rows.Select(l => TerminalText.Clip(l, width)).ToArray();
        return true;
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

        SkipSpace(line, ref position);
        if (position >= line.Length) return true;
        if (StartsAt(line, position, "(["))
            return ReadDelimitedLabel(line, ref position, "([", "])", NodeShape.Stadium, node);
        if (StartsAt(line, position, "[["))
            return ReadDelimitedLabel(line, ref position, "[[", "]]", NodeShape.Square, node);
        if (StartsAt(line, position, "[("))
            return ReadDelimitedLabel(line, ref position, "[(", ")]", NodeShape.Round, node);
        if (StartsAt(line, position, "(("))
            return ReadDelimitedLabel(line, ref position, "((", "))", NodeShape.Circle, node);
        if (StartsAt(line, position, "{{"))
            return ReadDelimitedLabel(line, ref position, "{{", "}}", NodeShape.Diamond, node);
        if (line[position] == '[')
            return ReadDelimitedLabel(line, ref position, "[", "]", NodeShape.Square, node);
        if (line[position] == '(')
            return ReadDelimitedLabel(line, ref position, "(", ")", NodeShape.Round, node);
        if (line[position] == '{')
            return ReadDelimitedLabel(line, ref position, "{", "}", NodeShape.Diamond, node);
        return true;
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

        public void DrawVLine(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w) return;
            var a = Math.Min(y1, y2);
            var b = Math.Max(y1, y2);
            for (var y = a; y <= b; y++) Put(x, y, ch);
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
            c is '─' or '┄' or '│' or '┆' or '┌' or '┐' or '└' or '┘' or '├' or '┤' or '┬' or '┴' or '┼';

        private static char MergeBox(char a, char b)
        {
            if (a == b) return a;
            if ((a is '─' or '┄' && b is '│' or '┆') || (b is '─' or '┄' && a is '│' or '┆')) return '┼';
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

    private static string FormatRelationArrows(string rel) => rel
        .Replace("<|--", "◁──", StringComparison.Ordinal)
        .Replace("--|>", "──▷", StringComparison.Ordinal)
        .Replace("<|..", "◁┄┄", StringComparison.Ordinal)
        .Replace("..|>", "┄┄▷", StringComparison.Ordinal)
        .Replace("*--", "◆──", StringComparison.Ordinal)
        .Replace("--*", "──◆", StringComparison.Ordinal)
        .Replace("o--", "◇──", StringComparison.Ordinal)
        .Replace("--o", "──◇", StringComparison.Ordinal)
        .Replace("-->", "──▶", StringComparison.Ordinal)
        .Replace("<--", "◀──", StringComparison.Ordinal)
        .Replace("..>", "┄┄▶", StringComparison.Ordinal);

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
