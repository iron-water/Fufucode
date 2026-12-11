using System.Text.RegularExpressions;
using SkiaSharp;

namespace FuFuCode.Fui;

// XiaoShuJiang / Markmap style mindmap visualizer: parses Markdown headings, indented lists,
// and indentation trees, then renders rounded-pill nodes + colored cubic Bezier branches via Skia
// (high-DPI SIXEL & TrueColor half-block) with a CJK-safe Unicode tree fallback.
internal static partial class MindmapDiagram
{
    private const int MaxSourceLength = 16384;
    private const int MaxNodes = 96;

    internal enum MindmapDirection { Auto, LeftToRight, RightToLeft, Both }

    internal sealed class MindmapNode(string label)
    {
        internal string Label { get; } = label;
        internal List<MindmapNode> Children { get; } = [];
    }

    internal sealed record MindmapDocument(string? Title, MindmapDirection Direction, MindmapNode Root);

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^([-*+]|\d+[.)])\s+(.+)$")]
    private static partial Regex ListItemRegex();

    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParse(source, out var doc, out error) || doc is null)
            return false;

        try
        {
            var layout = ComputeLayout(doc);
            raster = SkiaDiagramRaster.Render(
                layout.LogicalWidth,
                layout.LogicalHeight,
                availableColumns,
                cell,
                isDark,
                "MINDMAP",
                (canvas, palette, w, h) => DrawMindmap(canvas, palette, w, h, doc, layout));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            raster = null;
        }

        if (raster is null)
        {
            error = "思维导图位图栅格化失败";
            return false;
        }
        return true;
    }

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error)
    {
        error = "";
        if (!TryParse(source, out var doc, out error) || doc is null)
            return null;
        var layout = ComputeLayout(doc);
        return SkiaDiagramRaster.RenderPngBytes(
            layout.LogicalWidth,
            layout.LogicalHeight,
            isDark,
            (canvas, palette, w, h) => DrawMindmap(canvas, palette, w, h, doc, layout));
    }

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12)
        {
            error = "窗口宽度不足";
            return false;
        }
        if (!TryParse(source, out var doc, out error) || doc is null)
            return false;

        var rows = new List<string>();
        var root = doc.Root;
        var rootLabel = TerminalText.SingleLine(root.Label);
        var rootInner = Math.Clamp(TerminalText.Width(rootLabel) + 2, 4, Math.Max(4, width - 4));
        var clippedRoot = TerminalText.Clip(rootLabel, rootInner - 2);
        var padL = Math.Max(0, (rootInner - TerminalText.Width(clippedRoot)) / 2);

        if (!string.IsNullOrWhiteSpace(doc.Title) && !doc.Title.Equals(root.Label, StringComparison.Ordinal))
            rows.Add("  ◆ " + TerminalText.Clip(doc.Title, Math.Max(4, width - 4)));

        rows.Add("  ╭" + new string('─', rootInner) + "╮");
        rows.Add("  │" + PadRight(new string(' ', padL) + clippedRoot, rootInner) + "│");
        rows.Add(root.Children.Count > 0
            ? "  ╰─┬" + new string('─', Math.Max(0, rootInner - 2)) + "╯"
            : "  ╰" + new string('─', rootInner) + "╯");

        void Emit(List<MindmapNode> children, string prefix)
        {
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                var isLast = i == children.Count - 1;
                var branch = isLast ? "└── " : "├── ";
                rows.Add(TerminalText.Clip(prefix + branch + TerminalText.SingleLine(child.Label), width));
                if (child.Children.Count > 0)
                    Emit(child.Children, prefix + (isLast ? "    " : "│   "));
            }
        }

        Emit(root.Children, "    ");
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryParse(string source, out MindmapDocument? document, out string error)
    {
        document = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "思维导图内容为空或超出长度限制";
            return false;
        }

        var rawLines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        string? title = null;
        var direction = MindmapDirection.Auto;
        var startIdx = 0;

        // Optional YAML frontmatter block --- ... ---
        while (startIdx < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[startIdx])) startIdx++;
        if (startIdx < rawLines.Length && rawLines[startIdx].Trim() == "---")
        {
            startIdx++;
            while (startIdx < rawLines.Length && rawLines[startIdx].Trim() != "---")
            {
                TryConsumeDirective(rawLines[startIdx].Trim(), ref title, ref direction);
                startIdx++;
            }
            if (startIdx < rawLines.Length && rawLines[startIdx].Trim() == "---") startIdx++;
        }

        var roots = new List<MindmapNode>();
        var stack = new Stack<(int Level, MindmapNode Node)>();
        var headingBaseLevel = 0;
        var sawHeading = false;
        var nodeCount = 0;

        for (var i = startIdx; i < rawLines.Length; i++)
        {
            var raw = rawLines[i].Replace("\t", "  ", StringComparison.Ordinal).TrimEnd();
            var trimmed = raw.TrimStart();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("%%", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            // Directives before any node (e.g. direction=lr, title: ...)
            if (nodeCount == 0 && TryConsumeDirective(trimmed, ref title, ref direction))
                continue;
            if (nodeCount == 0 && trimmed.Equals("mindmap", StringComparison.OrdinalIgnoreCase))
                continue;

            var indent = raw.Length - trimmed.Length;
            int level;
            string text;

            var hm = HeadingRegex().Match(trimmed);
            if (hm.Success)
            {
                var hDepth = hm.Groups[1].Value.Length; // 1..6
                level = hDepth * 100;
                headingBaseLevel = level;
                sawHeading = true;
                text = CleanNodeText(hm.Groups[2].Value);
            }
            else
            {
                var lm = ListItemRegex().Match(trimmed);
                if (lm.Success)
                {
                    text = CleanNodeText(lm.Groups[2].Value);
                    level = sawHeading ? headingBaseLevel + 10 + indent : indent;
                }
                else
                {
                    text = CleanNodeText(trimmed);
                    level = sawHeading ? headingBaseLevel + 10 + indent : indent;
                }
            }

            if (text.Length == 0) continue;
            nodeCount++;
            if (nodeCount > MaxNodes)
            {
                error = "思维导图节点数超出上限";
                return false;
            }

            var node = new MindmapNode(text);
            while (stack.Count > 0 && stack.Peek().Level >= level)
                stack.Pop();

            if (stack.Count == 0) roots.Add(node);
            else stack.Peek().Node.Children.Add(node);

            stack.Push((level, node));
        }

        if (roots.Count == 0)
        {
            error = "未解析到思维导图节点";
            return false;
        }

        MindmapNode root;
        if (roots.Count == 1)
        {
            root = roots[0];
        }
        else
        {
            root = new MindmapNode(string.IsNullOrWhiteSpace(title) ? "思维导图" : title);
            root.Children.AddRange(roots);
        }

        if (direction == MindmapDirection.Auto)
            direction = root.Children.Count >= 2 ? MindmapDirection.Both : MindmapDirection.LeftToRight;

        document = new MindmapDocument(title, direction, root);
        return true;
    }

    private static bool TryConsumeDirective(string trimmed, ref string? title, ref MindmapDirection direction)
    {
        var sep = trimmed.IndexOfAny(['=', ':']);
        if (sep <= 0) return false;
        var key = trimmed[..sep].Trim().ToLowerInvariant();
        var val = trimmed[(sep + 1)..].Trim().Trim('"', '\'');
        if (key is "direction" or "dir" or "layout")
        {
            direction = val.ToLowerInvariant() switch
            {
                "lr" or "right" or "ltr" => MindmapDirection.LeftToRight,
                "rl" or "left" or "rtl" => MindmapDirection.RightToLeft,
                "both" or "radial" or "center" or "tb" => MindmapDirection.Both,
                _ => direction
            };
            return true;
        }
        if (key == "title")
        {
            if (val.Length > 0) title = val;
            return true;
        }
        return false;
    }

    private static string CleanNodeText(string raw)
    {
        var s = raw.Trim();
        // Unwrap Mermaid-style mindmap shapes: root((text)), ((text)), [text], (text), {{text}}
        (string Open, string Close)[] wrappers =
        [
            ("((", "))"), ("{{", "}}"), ("([", "])"), ("[", "]"), ("(", ")")
        ];
        foreach (var (open, close) in wrappers)
        {
            var idx = s.IndexOf(open, StringComparison.Ordinal);
            if (idx >= 0 && s.EndsWith(close, StringComparison.Ordinal) && s.Length > idx + open.Length + close.Length)
            {
                var prefix = s[..idx];
                if (prefix.Length == 0 || prefix.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                {
                    s = s[(idx + open.Length)..^close.Length].Trim();
                    break;
                }
            }
        }
        // Strip lightweight inline Markdown formatting for clean diagram labels
        s = s.Replace("**", "", StringComparison.Ordinal)
             .Replace("__", "", StringComparison.Ordinal)
             .Replace("`", "", StringComparison.Ordinal)
             .Trim('"', '\'');
        return TerminalText.SingleLine(s).Trim();
    }

    // ───────────────────────── Skia Layout & Rendering ─────────────────────────

    private sealed class PlacedNode
    {
        public required MindmapNode Node { get; init; }
        public int Depth { get; init; }
        public int BranchIndex { get; init; }
        public int Side { get; init; } // +1 right, -1 left, 0 center
        public float X { get; set; }
        public float Y { get; set; }
        public float W { get; init; }
        public float H { get; init; }
        public float SubtreeH { get; set; }
        public string DisplayText { get; init; } = "";
        public List<PlacedNode> Children { get; } = [];
    }

    private sealed record MindmapLayout(PlacedNode Root, int LogicalWidth, int LogicalHeight, float OffsetX, float OffsetY, bool ShowTitleBar);

    private static MindmapLayout ComputeLayout(MindmapDocument doc)
    {
        const float hGap = 34f;
        const float vGap = 10f;

        PlacedNode Build(MindmapNode node, int depth, int branchIdx, int side)
        {
            var fontSize = depth == 0 ? 15f : depth == 1 ? 12.5f : 11.5f;
            var bold = depth <= 1;
            var maxNodeW = depth == 0 ? 210f : depth == 1 ? 175f : 165f;
            var padX = depth == 0 ? 18f : depth == 1 ? 14f : 12f;
            var padY = depth == 0 ? 10f : depth == 1 ? 7f : 5.5f;
            var shown = SkiaDiagramRaster.TruncateText(node.Label, maxNodeW - padX * 2, fontSize, bold);
            var textW = SkiaDiagramRaster.MeasureText(shown, fontSize, bold);
            var w = Math.Clamp(textW + padX * 2 + (depth >= 2 ? 8f : 0f), depth == 0 ? 72f : 54f, maxNodeW);
            var h = fontSize + padY * 2;

            var placed = new PlacedNode
            {
                Node = node,
                Depth = depth,
                BranchIndex = branchIdx,
                Side = side,
                W = w,
                H = h,
                DisplayText = shown
            };

            if (depth == 0)
            {
                var total = node.Children.Count;
                var rightCount = doc.Direction switch
                {
                    MindmapDirection.LeftToRight => total,
                    MindmapDirection.RightToLeft => 0,
                    _ => (total + 1) / 2
                };
                for (var i = 0; i < total; i++)
                {
                    var childSide = i < rightCount ? 1 : -1;
                    placed.Children.Add(Build(node.Children[i], 1, i, childSide));
                }
            }
            else
            {
                foreach (var child in node.Children)
                    placed.Children.Add(Build(child, depth + 1, branchIdx, side));
            }
            return placed;
        }

        var root = Build(doc.Root, 0, 0, 0);

        float MeasureSide(PlacedNode node)
        {
            if (node.Children.Count == 0)
            {
                node.SubtreeH = node.H;
                return node.SubtreeH;
            }
            var sum = 0f;
            for (var i = 0; i < node.Children.Count; i++)
            {
                if (i > 0) sum += vGap;
                sum += MeasureSide(node.Children[i]);
            }
            node.SubtreeH = MathF.Max(node.H, sum);
            return node.SubtreeH;
        }

        var rightChildren = root.Children.Where(c => c.Side >= 0).ToList();
        var leftChildren = root.Children.Where(c => c.Side < 0).ToList();

        var rightH = 0f;
        for (var i = 0; i < rightChildren.Count; i++)
        {
            if (i > 0) rightH += vGap + 4f;
            rightH += MeasureSide(rightChildren[i]);
        }
        var leftH = 0f;
        for (var i = 0; i < leftChildren.Count; i++)
        {
            if (i > 0) leftH += vGap + 4f;
            leftH += MeasureSide(leftChildren[i]);
        }

        root.X = -root.W * 0.5f;
        root.Y = -root.H * 0.5f;

        void PositionSubtree(PlacedNode parent, float centerY, int side)
        {
            parent.Y = centerY - parent.H * 0.5f;
            if (parent.Children.Count == 0) return;

            var totalH = parent.Children.Sum(c => c.SubtreeH) + (parent.Children.Count - 1) * vGap;
            var cursorY = centerY - totalH * 0.5f;
            foreach (var child in parent.Children)
            {
                child.X = side >= 0 ? parent.X + parent.W + hGap : parent.X - hGap - child.W;
                PositionSubtree(child, cursorY + child.SubtreeH * 0.5f, side);
                cursorY += child.SubtreeH + vGap;
            }
        }

        var rCursor = -rightH * 0.5f;
        foreach (var child in rightChildren)
        {
            child.X = root.X + root.W + hGap + 6f;
            PositionSubtree(child, rCursor + child.SubtreeH * 0.5f, 1);
            rCursor += child.SubtreeH + vGap + 4f;
        }
        var lCursor = -leftH * 0.5f;
        foreach (var child in leftChildren)
        {
            child.X = root.X - (hGap + 6f) - child.W;
            PositionSubtree(child, lCursor + child.SubtreeH * 0.5f, -1);
            lCursor += child.SubtreeH + vGap + 4f;
        }

        float minX = root.X, maxX = root.X + root.W, minY = root.Y, maxY = root.Y + root.H;
        void Bounds(PlacedNode n)
        {
            minX = MathF.Min(minX, n.X);
            maxX = MathF.Max(maxX, n.X + n.W);
            minY = MathF.Min(minY, n.Y);
            maxY = MathF.Max(maxY, n.Y + n.H);
            foreach (var c in n.Children) Bounds(c);
        }
        Bounds(root);

        var showTitle = !string.IsNullOrWhiteSpace(doc.Title) &&
                        !doc.Title.Equals(doc.Root.Label, StringComparison.Ordinal);
        const float marginX = 24f;
        var marginTop = showTitle ? 48f : 22f;
        const float marginBottom = 22f;

        var contentW = maxX - minX;
        var contentH = maxY - minY;
        var logicalW = Math.Clamp((int)MathF.Ceiling(contentW + marginX * 2), 360, 1280);
        var logicalH = Math.Clamp((int)MathF.Ceiling(contentH + marginTop + marginBottom), 180, 900);

        var offsetX = (logicalW - contentW) * 0.5f - minX;
        var offsetY = marginTop + (logicalH - marginTop - marginBottom - contentH) * 0.5f - minY;
        return new(root, logicalW, logicalH, offsetX, offsetY, showTitle);
    }

    private static void DrawMindmap(SKCanvas canvas, DiagramPalette p, float w, float h,
        MindmapDocument doc, MindmapLayout layout)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, layout.ShowTitleBar ? doc.Title : null, out _);

        void DrawConnections(PlacedNode parent)
        {
            foreach (var child in parent.Children)
            {
                var accent = p.SeriesColor(child.BranchIndex);
                var goingRight = child.Side >= 0;
                var sx = layout.OffsetX + (goingRight ? parent.X + parent.W : parent.X);
                var sy = layout.OffsetY + parent.Y + parent.H * 0.5f;
                var ex = layout.OffsetX + (goingRight ? child.X : child.X + child.W);
                var ey = layout.OffsetY + child.Y + child.H * 0.5f;
                var dx = MathF.Abs(ex - sx) * 0.52f;
                var c1x = goingRight ? sx + dx : sx - dx;
                var c2x = goingRight ? ex - dx : ex + dx;

                using var path = new SKPath();
                path.MoveTo(sx, sy);
                path.CubicTo(c1x, sy, c2x, ey, ex, ey);

                var strokeW = parent.Depth == 0 ? 2.6f : parent.Depth == 1 ? 2.0f : 1.5f;
                using var edgePaint = new SKPaint
                {
                    Color = DiagramPalette.WithAlpha(accent, (byte)(parent.Depth == 0 ? 225 : 185)),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = strokeW,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true
                };
                canvas.DrawPath(path, edgePaint);
                DrawConnections(child);
            }
        }

        void DrawNodes(PlacedNode n)
        {
            var rect = new SKRect(
                layout.OffsetX + n.X,
                layout.OffsetY + n.Y,
                layout.OffsetX + n.X + n.W,
                layout.OffsetY + n.Y + n.H);

            if (n.Depth == 0)
            {
                // Root capsule with vibrant fill & soft outer glow
                var glowRect = SKRect.Inflate(rect, 3f, 3f);
                SkiaDiagramRaster.DrawPill(canvas, glowRect, DiagramPalette.WithAlpha(p.Accent, 48), SKColors.Transparent, 0f, glowRect.Height * 0.5f);
                SkiaDiagramRaster.DrawPill(canvas, rect, p.Accent, DiagramPalette.Blend(SKColors.White, p.Accent, 0.25f), 1.8f, rect.Height * 0.5f);
                var rootTextColor = p.IsDark ? new SKColor(0x0B, 0x11, 0x1E) : SKColors.White;
                SkiaDiagramRaster.DrawTextCentered(canvas, n.DisplayText, rect.MidX, rect.MidY, 15f, rootTextColor, bold: true);
            }
            else if (n.Depth == 1)
            {
                var accent = p.SeriesColor(n.BranchIndex);
                var fill = DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.24f : 0.14f);
                SkiaDiagramRaster.DrawPill(canvas, rect, fill, accent, 1.8f, rect.Height * 0.5f);
                SkiaDiagramRaster.DrawTextCentered(canvas, n.DisplayText, rect.MidX, rect.MidY, 12.5f, p.Text, bold: true);
            }
            else
            {
                var accent = p.SeriesColor(n.BranchIndex);
                var fill = DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.10f : 0.06f);
                var border = DiagramPalette.WithAlpha(accent, (byte)(p.IsDark ? 170 : 155));
                SkiaDiagramRaster.DrawPill(canvas, rect, fill, border, 1.3f, 8f);
                var dotX = n.Side >= 0 ? rect.Left + 8f : rect.Right - 8f;
                using var dotPaint = new SKPaint { Color = accent, Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawCircle(dotX, rect.MidY, 2.8f, dotPaint);
                var textCx = n.Side >= 0 ? rect.MidX + 3f : rect.MidX - 3f;
                SkiaDiagramRaster.DrawTextCentered(canvas, n.DisplayText, textCx, rect.MidY, 11.5f, p.Text, bold: false);
            }

            foreach (var child in n.Children) DrawNodes(child);
        }

        DrawConnections(layout.Root);
        DrawNodes(layout.Root);
    }

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
