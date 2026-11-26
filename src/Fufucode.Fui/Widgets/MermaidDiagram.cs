namespace Fufucode.Fui;

// Terminal Mermaid support is intentionally a truthful subset: common flowchart TD/LR nodes and
// labelled --> edges. Anything outside that grammar falls back to the original fenced source.
internal static class MermaidDiagram
{
    private enum NodeShape { Default, Square, Round, Diamond }

    private sealed class Node(string id)
    {
        internal string Id { get; } = id;
        internal string Label { get; set; } = id;
        internal NodeShape Shape { get; set; }
    }

    private sealed record Edge(Node From, Node To, string Label);

    internal static bool TryRender(string source, int width, out IReadOnlyList<string> rows, out string reason)
    {
        rows = [];
        reason = "";
        width = Math.Max(1, width);
        var input = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var lines = input.Select(line => line.Trim()).Where(line => line.Length != 0 && !line.StartsWith("%%", StringComparison.Ordinal)).ToArray();
        if (lines.Length == 0)
        {
            reason = "Mermaid 内容为空";
            return false;
        }
        if (lines[0].StartsWith("sequenceDiagram", StringComparison.OrdinalIgnoreCase))
            return TrySequence(lines, width, out rows, out reason);
        if (lines[0].StartsWith("stateDiagram", StringComparison.OrdinalIgnoreCase))
            return TryState(lines, width, out rows, out reason);
        if (lines[0].StartsWith("classDiagram", StringComparison.OrdinalIgnoreCase))
            return TryClass(lines, width, out rows, out reason);
        if (lines[0].StartsWith("erDiagram", StringComparison.OrdinalIgnoreCase))
            return TryEr(lines, width, out rows, out reason);
        if (lines[0].StartsWith("xychart", StringComparison.OrdinalIgnoreCase))
            return TryXyChart(lines, width, out rows, out reason);
        if (!TryHeader(lines[0], out var direction))
        {
            reason = "支持 flowchart/graph、sequenceDiagram、stateDiagram、classDiagram、erDiagram、xychart";
            return false;
        }

        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        var order = new List<Node>();
        var edges = new List<Edge>();
        for (var lineIndex = 1; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            if (UnsupportedDirective(line))
            {
                reason = "不支持子图、样式或交互指令";
                return false;
            }
            if (line.EndsWith(';')) line = line[..^1].TrimEnd();
            if (line.Contains(';'))
            {
                reason = "一行只能包含一个节点或连线";
                return false;
            }
            if (!TryParseStatement(line, nodes, order, edges, out reason)) return false;
        }
        if (order.Count == 0)
        {
            reason = "没有可显示的节点";
            return false;
        }

        var outgoing = order.ToDictionary(node => node.Id, _ => new List<Edge>(), StringComparer.Ordinal);
        var incoming = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            outgoing[edge.From.Id].Add(edge);
            incoming.Add(edge.To.Id);
        }

        var expanded = new HashSet<string>(StringComparer.Ordinal);
        var path = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string> { lines[0] };
        var roots = order.Where(node => !incoming.Contains(node.Id)).ToArray();
        if (roots.Length == 0) roots = [order[0]];
        foreach (var root in roots)
        {
            if (expanded.Contains(root.Id)) continue;
            if (output.Count > 1) output.Add("");
            RenderNode(root, "", "", true, null, direction, outgoing, expanded, path, width, output);
        }
        foreach (var node in order)
        {
            if (expanded.Contains(node.Id)) continue;
            if (output.Count > 1) output.Add("");
            RenderNode(node, "", "", true, null, direction, outgoing, expanded, path, width, output);
        }
        rows = output;
        return true;
    }

    private static bool TrySequence(string[] lines, int width, out IReadOnlyList<string> output, out string reason)
    {
        output = [];
        reason = "";
        var rows = new List<string> { lines[0] };
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var messages = 0;
        foreach (var line in lines.Skip(1))
        {
            if (line is "loop" or "alt" or "else" or "end" || line.StartsWith("loop ", StringComparison.Ordinal) ||
                line.StartsWith("alt ", StringComparison.Ordinal) || line.StartsWith("else", StringComparison.Ordinal))
            {
                rows.Add(line);
                continue;
            }
            if (line.StartsWith("participant ", StringComparison.Ordinal) ||
                line.StartsWith("actor ", StringComparison.Ordinal))
            {
                var participantRest = line[(line.IndexOf(' ') + 1)..].Trim();
                var aliasAt = participantRest.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
                if (aliasAt < 0) aliases[participantRest] = participantRest;
                else aliases[participantRest[..aliasAt].Trim()] = participantRest[(aliasAt + 4)..].Trim();
                rows.Add("participant " + (aliasAt < 0 ? participantRest : participantRest[(aliasAt + 4)..].Trim()));
                continue;
            }
            if (line.StartsWith("Note ", StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(line);
                continue;
            }
            var split = SequenceArrow(line);
            if (split < 0) continue;
            var arrowLength = line.AsSpan(split).StartsWith("-->>") ? 4 :
                line.AsSpan(split).StartsWith("->>") ? 3 :
                line.AsSpan(split).StartsWith("-->") ? 3 :
                line.AsSpan(split).StartsWith("--x") ? 3 : 2;
            var left = DisplayName(line[..split].Trim(), aliases);
            var rest = line[(split + arrowLength)..].Trim();
            var colon = rest.IndexOf(':');
            var right = (colon < 0 ? rest : rest[..colon]).Trim();
            var label = colon < 0 ? "" : rest[(colon + 1)..].Trim();
            rows.Add($"{left} → {DisplayName(right, aliases)}" + (label.Length == 0 ? "" : ": " + label));
            messages++;
        }
        if (messages == 0)
        {
            reason = "sequenceDiagram 没有可显示的消息";
            return false;
        }
        output = rows.Select(line => TerminalText.Clip(line, width)).ToArray();
        return true;
    }

    private static int SequenceArrow(string line)
    {
        var arrows = new[] { "-->>", "->>", "-->", "--x", "->", "-x" };
        foreach (var arrow in arrows)
        {
            var at = line.IndexOf(arrow, StringComparison.Ordinal);
            if (at > 0) return at;
        }
        return -1;
    }

    private static string DisplayName(string value, IReadOnlyDictionary<string, string> aliases) =>
        aliases.GetValueOrDefault(value, value);

    private static bool TryState(string[] lines, int width, out IReadOnlyList<string> output, out string reason)
    {
        var rows = new List<string> { lines[0] };
        foreach (var line in lines.Skip(1))
        {
            if (line is "{" or "}" || line.StartsWith("state ", StringComparison.Ordinal)) continue;
            var transition = Transition(line);
            if (transition is null) continue;
            rows.Add(transition.Value.From + " → " + transition.Value.To +
                (transition.Value.Label.Length == 0 ? "" : " : " + transition.Value.Label));
        }
        if (rows.Count == 1)
        {
            reason = "stateDiagram 没有可显示的转移";
            output = [];
            return false;
        }
        output = rows.Select(line => TerminalText.Clip(line, width)).ToArray();
        reason = "";
        return true;
    }

    private static bool TryClass(string[] lines, int width, out IReadOnlyList<string> output, out string reason)
    {
        var rows = new List<string> { lines[0] };
        var inClass = false;
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("class ", StringComparison.Ordinal))
            {
                inClass = true;
                rows.Add(line);
                continue;
            }
            if (line == "}")
            {
                inClass = false;
                continue;
            }
            if (inClass)
            {
                rows.Add("  " + line);
                continue;
            }
            if (line.Contains("--" , StringComparison.Ordinal) || line.Contains(".." , StringComparison.Ordinal))
                rows.Add(line);
        }
        if (rows.Count == 1)
        {
            reason = "classDiagram 没有可显示的类或关系";
            output = [];
            return false;
        }
        output = rows.Select(line => TerminalText.Clip(line, width)).ToArray();
        reason = "";
        return true;
    }

    private static bool TryEr(string[] lines, int width, out IReadOnlyList<string> output, out string reason)
    {
        var rows = new List<string> { lines[0] };
        var inEntity = false;
        foreach (var line in lines.Skip(1))
        {
            if (line.EndsWith('{'))
            {
                inEntity = true;
                rows.Add(line);
                continue;
            }
            if (line == "}")
            {
                inEntity = false;
                continue;
            }
            if (inEntity)
            {
                rows.Add("  " + line);
                continue;
            }
            if (line.Contains("||--", StringComparison.Ordinal) || line.Contains("}|--", StringComparison.Ordinal) ||
                line.Contains("}o--", StringComparison.Ordinal) || line.Contains("||--o{", StringComparison.Ordinal))
                rows.Add(line);
        }
        if (rows.Count == 1)
        {
            reason = "erDiagram 没有可显示的实体或关系";
            output = [];
            return false;
        }
        output = rows.Select(line => TerminalText.Clip(line, width)).ToArray();
        reason = "";
        return true;
    }

    private static bool TryXyChart(string[] lines, int width, out IReadOnlyList<string> output, out string reason)
    {
        var categories = new List<string>();
        var series = new List<(string Name, double[] Values)>();
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("x-axis", StringComparison.OrdinalIgnoreCase))
            {
                var axisOpen = line.IndexOf('[');
                var axisClose = line.LastIndexOf(']');
                if (axisOpen >= 0 && axisClose > axisOpen)
                    categories = line[(axisOpen + 1)..axisClose].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
                continue;
            }
            var space = line.IndexOf(' ');
            if (space <= 0) continue;
            var name = line[..space].Trim();
            if (name is not ("bar" or "line")) continue;
            var open = line.IndexOf('[');
            var close = line.LastIndexOf(']');
            if (open < 0 || close <= open) continue;
            var values = line[(open + 1)..close].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0)
                .ToArray();
            if (values.Length != 0) series.Add((name, values));
        }
        if (series.Count == 0)
        {
            reason = "xychart 没有 bar/line 数据";
            output = [];
            return false;
        }
        var max = Math.Max(1, series.SelectMany(item => item.Values).Max());
        var rows = new List<string> { lines[0] };
        for (var s = 0; s < series.Count; s++)
        {
            var (name, values) = series[s];
            rows.Add(name + ":");
            for (var i = 0; i < values.Length; i++)
            {
                var label = i < categories.Count ? categories[i] : (i + 1).ToString();
                var length = Math.Max(0, (int)Math.Round(values[i] / max * Math.Max(1, width - label.Length - 2)));
                rows.Add($"  {label} {new string('█', length)} {values[i]:0.##}");
            }
        }
        output = rows.Select(line => TerminalText.Clip(line, width)).ToArray();
        reason = "";
        return true;
    }

    private static (string From, string To, string Label)? Transition(string line)
    {
        var arrow = line.IndexOf("-->", StringComparison.Ordinal);
        if (arrow < 0) arrow = line.IndexOf("->", StringComparison.Ordinal);
        if (arrow <= 0) return null;
        var from = line[..arrow].Trim();
        var rest = line[(arrow + (line.AsSpan(arrow).StartsWith("-->") ? 3 : 2))..].Trim();
        var colon = rest.IndexOf(':');
        var to = (colon < 0 ? rest : rest[..colon]).Trim();
        var label = colon < 0 ? "" : rest[(colon + 1)..].Trim();
        return from.Length == 0 || to.Length == 0 ? null : (from.Replace("[*]", "开始", StringComparison.Ordinal),
            to.Replace("[*]", "结束", StringComparison.Ordinal), label);
    }

    private static bool TryHeader(string line, out string direction)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        direction = "";
        if (parts.Length != 2 || parts[0] is not ("flowchart" or "graph")) return false;
        parts[1] = parts[1].ToUpperInvariant();
        if (parts[1] is not ("TD" or "TB" or "LR")) return false;
        direction = parts[1] == "TB" ? "TD" : parts[1];
        return true;
    }

    private static bool UnsupportedDirective(string line)
    {
        var first = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first is "subgraph" or "end" or "classDef" or "class" or "style" or "linkStyle" or "click" or
            "direction" or "sequenceDiagram" or "classDiagram" or "stateDiagram" or "erDiagram" or "gantt" or
            "pie" or "journey";
    }

    private static bool TryParseStatement(string line, Dictionary<string, Node> nodes, List<Node> order,
        List<Edge> edges, out string reason)
    {
        reason = "";
        var position = 0;
        if (!TryNode(line, ref position, nodes, order, out var from))
        {
            reason = "节点语法无效";
            return false;
        }
        SkipSpace(line, ref position);
        if (position == line.Length) return true;

        while (position < line.Length)
        {
            string? label = null;
            if (StartsAt(line, position, "-->"))
            {
                position += 3;
            }
            else if (StartsAt(line, position, "--"))
            {
                position += 2;
                var close = line.IndexOf("-->", position, StringComparison.Ordinal);
                if (close < 0)
                {
                    reason = "仅支持 --> 连线";
                    return false;
                }
                label = line[position..close].Trim();
                position = close + 3;
            }
            else
            {
                reason = "仅支持 --> 连线";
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
            if (!TryNode(line, ref position, nodes, order, out var to))
            {
                reason = "连线目标节点无效";
                return false;
            }
            edges.Add(new(from, to, CleanLabel(label)));
            from = to;
            SkipSpace(line, ref position);
        }
        return true;
    }

    private static bool TryNode(string line, ref int position, Dictionary<string, Node> nodes, List<Node> order, out Node node)
    {
        node = null!;
        SkipSpace(line, ref position);
        var start = position;
        while (position < line.Length && (char.IsLetterOrDigit(line[position]) || line[position] is '_' or '-' or '.') &&
            !(line[position] == '-' && position + 1 < line.Length && line[position + 1] == '-'))
            position++;
        if (position == start) return false;
        var id = line[start..position];
        if (!char.IsLetter(id[0]) && id[0] != '_') return false;
        if (!nodes.TryGetValue(id, out node!))
        {
            node = new Node(id);
            nodes.Add(id, node);
            order.Add(node);
        }

        SkipSpace(line, ref position);
        if (position >= line.Length || line[position] is not ('[' or '(' or '{')) return true;
        var open = line[position++];
        var close = open switch { '[' => ']', '(' => ')', _ => '}' };
        var end = line.IndexOf(close, position);
        if (end < 0) return false;
        node.Label = CleanLabel(line[position..end]);
        node.Shape = open switch { '[' => NodeShape.Square, '(' => NodeShape.Round, _ => NodeShape.Diamond };
        position = end + 1;
        return true;
    }

    private static void RenderNode(Node node, string linePrefix, string childIndent, bool root, string? edgeLabel,
        string direction, Dictionary<string, List<Edge>> outgoing, HashSet<string> expanded, HashSet<string> path,
        int width, List<string> output)
    {
        var arrow = direction == "LR" ? "→" : "↓";
        var line = root ? NodeText(node) :
            linePrefix + (edgeLabel is { Length: > 0 } ? edgeLabel + " " + arrow + " " : arrow + " ") + NodeText(node);
        output.Add(TerminalText.Clip(line, width));
        if (!expanded.Add(node.Id)) return;

        path.Add(node.Id);
        var children = outgoing[node.Id];
        for (var i = 0; i < children.Count; i++)
        {
            var edge = children[i];
            var last = i == children.Count - 1;
            var branch = childIndent + (last ? "└─ " : "├─ ");
            if (path.Contains(edge.To.Id))
            {
                var cycle = branch + (edge.Label.Length == 0 ? "" : edge.Label + " ") + "↺ " + NodeText(edge.To);
                output.Add(TerminalText.Clip(cycle, width));
                continue;
            }
            var nextIndent = childIndent + (last ? "   " : "│  ");
            RenderNode(edge.To, branch, nextIndent, false, edge.Label, direction, outgoing, expanded, path, width, output);
        }
        path.Remove(node.Id);
    }

    private static string NodeText(Node node)
    {
        var label = node.Label.Length == 0 ? node.Id : node.Label;
        return node.Shape switch
        {
            NodeShape.Square => $"{node.Id}[{label}]",
            NodeShape.Round => $"{node.Id}({label})",
            NodeShape.Diamond => $"{node.Id}{{{label}}}",
            _ => label == node.Id ? $"({node.Id})" : $"{node.Id}({label})"
        };
    }

    private static string CleanLabel(string? value) => TerminalText.SingleLine(value ?? "").Trim();

    private static bool StartsAt(string text, int at, string value) =>
        at + value.Length <= text.Length && text.AsSpan(at, value.Length).SequenceEqual(value);

    private static void SkipSpace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
    }
}
