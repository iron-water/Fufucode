using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.DiagramDrawio;

/// <summary>Draw.io 图表扩展：向宿主贡献图表渲染器（纯本地），并提供状态面板。</summary>
public sealed class DrawioExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddDiagramRenderer(new DiagramRenderer(
            ["drawio", "mxgraph", "diagrams.net"],
            [".drawio", ".drawio.xml", ".drawio.svg", ".drawio.png"],
            request =>
            {
                var (ok, mediaType, data, error) = DrawioRenderer.Render(request.Format, request.SourceText, request.SourceBytes,
                    request.FilePath, request.IsDark, request.MaxWidthPx, request.MaxHeightPx);
                return new DiagramRenderResult(ok, mediaType, data, error);
            }));
        scope.AddPanel(new ExtensionPanel(
            "drawio-status",
            "Draw.io 渲染器",
            () => new ExtensionPanelSnapshot(
                "Draw.io 渲染器",
                [
                    new("内置引擎", "纯 C# mxGraph -> 矢量 SVG（零外部依赖）"),
                    new("压缩载荷", "支持 base64 + raw deflate + encodeURIComponent")
                ],
                [
                    "支持围栏：```drawio / ```mxgraph / ```diagrams.net",
                    "支持文件：.drawio / .drawio.xml / .drawio.svg / .drawio.png"
                ],
                [])));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Self-contained pure-C# Draw.io / mxGraph -> SVG renderer with `.drawio.svg` / `.drawio.png` pass-through.
/// </summary>
public static partial class DrawioRenderer
{
    private const int MaxDecompressedBytes = 16 * 1024 * 1024;
    private const string FontFamily = "Microsoft YaHei UI, Segoe UI, PingFang SC, Noto Sans CJK SC, DejaVu Sans, sans-serif";

    /// <summary>
    /// 渲染入口：返回 SVG 或 PNG 字节，失败时给出原因。
    /// </summary>
    public static (bool Ok, string MediaType, byte[] Data, string? Error) Render(
        string format,
        string? sourceText,
        byte[]? sourceBytes,
        string? filePath,
        bool isDark,
        int maxWidthPx,
        int maxHeightPx)
    {
        try
        {
            // 1. Direct PNG pass-through (.drawio.png or PNG bytes)
            if (sourceBytes is { Length: > 0 } && LooksLikePng(sourceBytes))
                return (true, "image/png", sourceBytes, null);

            var resolvedPath = ResolveExistingFilePath(sourceText, filePath);
            var shouldReadFromDisk = resolvedPath is not null && (
                (sourceBytes is null && string.IsNullOrWhiteSpace(sourceText)) ||
                string.Equals(sourceText?.Trim().Trim('"'), resolvedPath, StringComparison.OrdinalIgnoreCase));
            if (shouldReadFromDisk)
            {
                var diskBytes = File.ReadAllBytes(resolvedPath!);
                if (resolvedPath!.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || LooksLikePng(diskBytes))
                    return (true, "image/png", diskBytes, null);
                sourceBytes = diskBytes;
                sourceText = Encoding.UTF8.GetString(diskBytes);
            }
            else if (string.IsNullOrWhiteSpace(sourceText) && sourceBytes is { Length: > 0 })
            {
                sourceText = Encoding.UTF8.GetString(sourceBytes);
            }

            if (string.IsNullOrWhiteSpace(sourceText))
                return (false, "", [], "Draw.io 图表内容为空。");

            var trimmed = StripBom(sourceText).Trim();

            // 2. .drawio.svg pass-through (or re-render embedded mxfile if SVG contains <foreignObject>)
            if (LooksLikeSvg(trimmed) || format.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                return HandleSvgInput(trimmed, isDark);

            // 3. Extract <mxGraphModel> from raw XML or compressed <mxfile><diagram>...</diagram></mxfile>
            if (!TryExtractGraphModel(trimmed, out var graphModel, out var pageTitle, out var extractError))
                return (false, "", [], extractError);

            if (!TryRenderGraphModel(graphModel!, pageTitle, isDark, out var svg, out var renderError))
                return (false, "", [], renderError);

            return (true, "image/svg+xml", Encoding.UTF8.GetBytes(svg), null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false, "", [], $"Draw.io 解析失败：{ex.Message}");
        }
    }

    public static string RenderSvg(string source, bool isDark = true)
    {
        var result = Render("drawio", source, null, null, isDark, 960, 640);
        return result.Ok && result.MediaType == "image/svg+xml"
            ? Encoding.UTF8.GetString(result.Data)
            : "";
    }

    // ───────────────────────── Input & Decompression ─────────────────────────

    private static string? ResolveExistingFilePath(string? sourceText, string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            return filePath;

        if (!string.IsNullOrWhiteSpace(sourceText))
        {
            var single = sourceText.Trim().Trim('"');
            if (!single.Contains('\n') && !single.Contains('<') &&
                (single.EndsWith(".drawio", StringComparison.OrdinalIgnoreCase) ||
                 single.EndsWith(".drawio.xml", StringComparison.OrdinalIgnoreCase) ||
                 single.EndsWith(".drawio.svg", StringComparison.OrdinalIgnoreCase) ||
                 single.EndsWith(".drawio.png", StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(single))
            {
                return single;
            }
        }
        return null;
    }

    private static (bool Ok, string MediaType, byte[] Data, string? Error) HandleSvgInput(string svgText, bool isDark)
    {
        var hasUnsafeTags =
            svgText.Contains("<foreignObject", StringComparison.OrdinalIgnoreCase) ||
            svgText.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
            svgText.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase);

        if (!hasUnsafeTags)
            return (true, "image/svg+xml", Encoding.UTF8.GetBytes(svgText), null);

        // Draw.io .drawio.svg exports commonly embed the full mxfile in <svg content="..."> while using
        // <foreignObject> for HTML labels. Re-render the embedded mxfile into a clean audit-safe SVG!
        try
        {
            var doc = LoadXmlSafe(svgText);
            var contentAttr = doc.Root?.Attribute("content")?.Value;
            if (!string.IsNullOrWhiteSpace(contentAttr))
            {
                var embedded = WebUtility.HtmlDecode(contentAttr).Trim();
                if (TryExtractGraphModel(embedded, out var model, out var title, out _) &&
                    TryRenderGraphModel(model!, title, isDark, out var cleanSvg, out _))
                {
                    return (true, "image/svg+xml", Encoding.UTF8.GetBytes(cleanSvg), null);
                }
            }
        }
        catch
        {
            // Fall through to honest error below.
        }

        return (false, "", [], "该 .drawio.svg 包含不安全标签（如 foreignObject/script），且未找到可安全重绘的内置 mxfile 数据。");
    }

    private static bool TryExtractGraphModel(string xmlText, out XElement? graphModel, out string? pageTitle, out string error)
    {
        graphModel = null;
        pageTitle = null;
        error = "";

        if (!xmlText.Contains('<'))
        {
            // Support bare compressed base64 payload directly
            if (TryDecodeCompressedDiagram(xmlText, out var decodedBare) &&
                TryExtractGraphModel(decodedBare, out graphModel, out pageTitle, out error))
            {
                return true;
            }
            error = "输入不是有效的 Draw.io XML 或压缩图表载荷。";
            return false;
        }

        XDocument doc;
        try
        {
            doc = LoadXmlSafe(xmlText);
        }
        catch (Exception ex)
        {
            error = $"Draw.io XML 解析失败：{ex.Message}";
            return false;
        }

        var root = doc.Root;
        if (root is null)
        {
            error = "Draw.io XML 缺少根元素。";
            return false;
        }

        if (root.Name.LocalName.Equals("mxGraphModel", StringComparison.OrdinalIgnoreCase))
        {
            graphModel = root;
            return true;
        }

        var diagramEl = root.Name.LocalName.Equals("diagram", StringComparison.OrdinalIgnoreCase)
            ? root
            : root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("diagram", StringComparison.OrdinalIgnoreCase));

        if (diagramEl is null)
        {
            var directModel = root.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("mxGraphModel", StringComparison.OrdinalIgnoreCase));
            if (directModel is not null)
            {
                graphModel = directModel;
                return true;
            }
            error = "Draw.io XML 中未找到 <mxGraphModel> 或 <diagram> 节点。";
            return false;
        }

        pageTitle = diagramEl.Attribute("name")?.Value?.Trim();
        var nestedModel = diagramEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("mxGraphModel", StringComparison.OrdinalIgnoreCase));
        if (nestedModel is not null)
        {
            graphModel = nestedModel;
            return true;
        }

        var inner = diagramEl.Value.Trim();
        if (inner.Length == 0)
        {
            error = "Draw.io <diagram> 节点内容为空。";
            return false;
        }

        // Handle HTML-entity encoded XML inside <diagram>
        if (inner.StartsWith('<'))
            return TryExtractGraphModel(inner, out graphModel, out _, out error);

        if (!TryDecodeCompressedDiagram(inner, out var inflatedXml))
        {
            error = "无法解压 Draw.io <diagram> 的 Base64+Deflate 载荷。";
            return false;
        }

        try
        {
            var innerDoc = LoadXmlSafe(inflatedXml);
            var innerRoot = innerDoc.Root;
            if (innerRoot is not null && innerRoot.Name.LocalName.Equals("mxGraphModel", StringComparison.OrdinalIgnoreCase))
            {
                graphModel = innerRoot;
                return true;
            }
            graphModel = innerRoot?.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("mxGraphModel", StringComparison.OrdinalIgnoreCase));
            if (graphModel is not null) return true;
        }
        catch (Exception ex)
        {
            error = $"解压后的 mxGraphModel XML 无效：{ex.Message}";
            return false;
        }

        error = "解压后的 Draw.io 载荷中未找到 <mxGraphModel>。";
        return false;
    }

    internal static bool TryDecodeCompressedDiagram(string base64Text, out string xml)
    {
        xml = "";
        try
        {
            var compact = WhitespaceRegex().Replace(base64Text, "");
            if (compact.Length == 0) return false;
            var compressed = Convert.FromBase64String(compact);
            if (compressed.Length == 0) return false;

            byte[]? inflated = null;
            // Draw.io uses raw deflate (RFC 1951); fallback to zlib if header 0x78 is present.
            if (!TryInflateRaw(compressed, out inflated))
                TryInflateZlib(compressed, out inflated);

            if (inflated is null || inflated.Length == 0)
                return false;

            var text = Encoding.UTF8.GetString(inflated).Trim();
            if (!text.StartsWith('<'))
            {
                try
                {
                    text = Uri.UnescapeDataString(text);
                }
                catch
                {
                    return false;
                }
            }
            if (!text.Contains("<mxGraphModel", StringComparison.OrdinalIgnoreCase))
                return false;

            xml = text;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInflateRaw(byte[] input, out byte[]? output)
    {
        output = null;
        try
        {
            using var src = new MemoryStream(input, writable: false);
            using var deflate = new DeflateStream(src, CompressionMode.Decompress);
            return TryReadBounded(deflate, out output);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryInflateZlib(byte[] input, out byte[]? output)
    {
        output = null;
        try
        {
            using var src = new MemoryStream(input, writable: false);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            return TryReadBounded(zlib, out output);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadBounded(Stream stream, out byte[]? output)
    {
        output = null;
        using var dst = new MemoryStream();
        var buf = new byte[16384];
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            if (dst.Length + read > MaxDecompressedBytes) return false;
            dst.Write(buf, 0, read);
        }
        output = dst.ToArray();
        return true;
    }

    private static XDocument LoadXmlSafe(string xml)
    {
        using var sr = new StringReader(xml);
        using var reader = XmlReader.Create(sr, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8_000_000,
            IgnoreComments = true
        });
        return XDocument.Load(reader);
    }

    // ───────────────────────── Graph Model Parsing ─────────────────────────

    private sealed record Pt(double X, double Y);

    private sealed class CellStyle
    {
        public Dictionary<string, string> Map { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => Map.TryGetValue(key, out var v) ? v : null;
        public bool HasFlag(string name) => Flags.Contains(name);
        public bool IsTrue(string key) => Map.TryGetValue(key, out var v) && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
        public double? GetDouble(string key) =>
            Map.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
                ? d
                : null;
    }

    private sealed class CellItem
    {
        public string Id { get; init; } = "";
        public string Parent { get; init; } = "";
        public string Value { get; init; } = "";
        public CellStyle Style { get; init; } = new();
        public bool IsVertex { get; init; }
        public bool IsEdge { get; init; }
        public string? SourceId { get; init; }
        public string? TargetId { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
        public bool Relative { get; init; }
        public Pt? SourcePoint { get; init; }
        public Pt? TargetPoint { get; init; }
        public Pt? Offset { get; init; }
        public List<Pt> Waypoints { get; init; } = [];
        public int Order { get; init; }

        // Computed absolute coordinates for vertices
        public double AbsX { get; set; }
        public double AbsY { get; set; }
        public int Depth { get; set; }
        public List<(string Text, double RelX, Pt? Offset, CellStyle Style)> AttachedLabels { get; } = [];
    }

    private static bool TryRenderGraphModel(XElement graphModel, string? pageTitle, bool isDark, out string svg, out string error)
    {
        svg = "";
        error = "";

        var rootEl = graphModel.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("root", StringComparison.OrdinalIgnoreCase))
                     ?? graphModel;

        var cells = new Dictionary<string, CellItem>(StringComparer.Ordinal);
        var orderList = new List<CellItem>();
        var orderIdx = 0;

        foreach (var child in rootEl.Elements())
        {
            XElement? cellEl = null;
            string? wrapperId = null;
            string? wrapperLabel = null;

            if (child.Name.LocalName.Equals("mxCell", StringComparison.OrdinalIgnoreCase))
            {
                cellEl = child;
            }
            else if (child.Name.LocalName.Equals("UserObject", StringComparison.OrdinalIgnoreCase) ||
                     child.Name.LocalName.Equals("object", StringComparison.OrdinalIgnoreCase))
            {
                wrapperId = child.Attribute("id")?.Value;
                wrapperLabel = child.Attribute("label")?.Value;
                cellEl = child.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("mxCell", StringComparison.OrdinalIgnoreCase));
            }

            if (cellEl is null) continue;

            var id = cellEl.Attribute("id")?.Value ?? wrapperId ?? $"cell-{orderIdx}";
            var parent = cellEl.Attribute("parent")?.Value ?? "";
            var rawValue = wrapperLabel ?? cellEl.Attribute("value")?.Value ?? "";
            var style = ParseStyle(cellEl.Attribute("style")?.Value);
            var isVertex = cellEl.Attribute("vertex")?.Value == "1";
            var isEdge = cellEl.Attribute("edge")?.Value == "1";
            var source = cellEl.Attribute("source")?.Value;
            var target = cellEl.Attribute("target")?.Value;

            var geom = cellEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("mxGeometry", StringComparison.OrdinalIgnoreCase));
            var x = ParseAttrDouble(geom, "x");
            var y = ParseAttrDouble(geom, "y");
            var w = ParseAttrDouble(geom, "width");
            var h = ParseAttrDouble(geom, "height");
            var relative = geom?.Attribute("relative")?.Value == "1";

            Pt? srcPt = null;
            Pt? tgtPt = null;
            Pt? offsetPt = null;
            var waypoints = new List<Pt>();

            if (geom is not null)
            {
                foreach (var gChild in geom.Elements())
                {
                    if (gChild.Name.LocalName.Equals("mxPoint", StringComparison.OrdinalIgnoreCase))
                    {
                        var asRole = gChild.Attribute("as")?.Value ?? "";
                        var pt = new Pt(ParseAttrDouble(gChild, "x"), ParseAttrDouble(gChild, "y"));
                        if (asRole.Equals("sourcePoint", StringComparison.OrdinalIgnoreCase)) srcPt = pt;
                        else if (asRole.Equals("targetPoint", StringComparison.OrdinalIgnoreCase)) tgtPt = pt;
                        else if (asRole.Equals("offset", StringComparison.OrdinalIgnoreCase)) offsetPt = pt;
                    }
                    else if (gChild.Name.LocalName.Equals("Array", StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(gChild.Attribute("as")?.Value, "points", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var ptEl in gChild.Elements().Where(e => e.Name.LocalName.Equals("mxPoint", StringComparison.OrdinalIgnoreCase)))
                            waypoints.Add(new Pt(ParseAttrDouble(ptEl, "x"), ParseAttrDouble(ptEl, "y")));
                    }
                }
            }

            var item = new CellItem
            {
                Id = id,
                Parent = parent,
                Value = CleanHtmlLabel(rawValue),
                Style = style,
                IsVertex = isVertex,
                IsEdge = isEdge,
                SourceId = string.IsNullOrWhiteSpace(source) ? null : source,
                TargetId = string.IsNullOrWhiteSpace(target) ? null : target,
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Relative = relative,
                SourcePoint = srcPt,
                TargetPoint = tgtPt,
                Offset = offsetPt,
                Waypoints = waypoints,
                Order = orderIdx++
            };

            cells[id] = item;
            orderList.Add(item);
        }

        // Attach child edge labels to their parent edges, and separate real vertices from edges.
        var vertices = new List<CellItem>();
        var edges = new List<CellItem>();
        foreach (var item in orderList)
        {
            if (item.IsEdge)
            {
                edges.Add(item);
            }
            else if (item.IsVertex)
            {
                if (cells.TryGetValue(item.Parent, out var parentCell) && parentCell.IsEdge)
                {
                    if (!string.IsNullOrWhiteSpace(item.Value))
                        parentCell.AttachedLabels.Add((item.Value, item.Relative ? item.X : 0.0, item.Offset, item.Style));
                    continue;
                }
                if (item.Width > 0 || item.Height > 0 || !string.IsNullOrWhiteSpace(item.Value))
                    vertices.Add(item);
            }
        }

        if (vertices.Count == 0 && edges.Count == 0)
        {
            error = "Draw.io 模型中不包含可渲染的顶点或连线。";
            return false;
        }

        // Compute absolute coordinates and nesting depth for all vertices and parent offsets for edges.
        (double OffX, double OffY, int Depth) ComputeParentOffset(string parentId)
        {
            double ox = 0, oy = 0;
            var depth = 0;
            var cur = parentId;
            var guard = 0;
            while (!string.IsNullOrEmpty(cur) && guard++ < 32 && cells.TryGetValue(cur, out var anc))
            {
                if (anc.IsVertex)
                {
                    ox += anc.X;
                    oy += anc.Y;
                    depth++;
                }
                cur = anc.Parent;
            }
            return (ox, oy, depth);
        }

        foreach (var v in vertices)
        {
            var (ox, oy, depth) = ComputeParentOffset(v.Parent);
            v.AbsX = v.X + ox;
            v.AbsY = v.Y + oy;
            v.Depth = depth;
        }

        // Precompute routed polylines for all edges so bounding box includes waypoints and endpoints accurately.
        var routedEdges = new List<(CellItem Edge, List<Pt> Points)>(edges.Count);
        foreach (var edge in edges)
        {
            var (ox, oy, _) = ComputeParentOffset(edge.Parent);
            var pts = RouteEdge(edge, cells, ox, oy);
            if (pts.Count >= 2)
                routedEdges.Add((edge, pts));
        }

        // Compute overall bounding box.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Expand(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y)) return;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        foreach (var v in vertices)
        {
            var vw = v.Width > 0 ? v.Width : Math.Max(60, EstimateMultiLineWidth(v.Value, v.Style.GetDouble("fontSize") ?? 12) + 20);
            var vh = v.Height > 0 ? v.Height : Math.Max(28, CountLines(v.Value) * 16 + 12);
            Expand(v.AbsX, v.AbsY);
            Expand(v.AbsX + vw, v.AbsY + vh);
        }
        foreach (var (_, pts) in routedEdges)
        {
            foreach (var pt in pts) Expand(pt.X, pt.Y);
        }

        if (minX > maxX || minY > maxY)
        {
            minX = 0; minY = 0; maxX = 240; maxY = 120;
        }

        const double pad = 28;
        var showTitle = !string.IsNullOrWhiteSpace(pageTitle) &&
                        !pageTitle.Equals("Page-1", StringComparison.OrdinalIgnoreCase) &&
                        !pageTitle.Equals("第 1 页", StringComparison.OrdinalIgnoreCase);
        var titleH = showTitle ? 28.0 : 0.0;
        var shiftX = pad - minX;
        var shiftY = pad + titleH - minY;
        var canvasW = Math.Ceiling(Math.Max(160, (maxX - minX) + pad * 2));
        var canvasH = Math.Ceiling(Math.Max(100, (maxY - minY) + pad * 2 + titleH));

        var canvasBg = isDark ? "#141923" : "#FFFFFF";
        var defaultFill = isDark ? "#1E293B" : "#FFFFFF";
        var defaultStroke = isDark ? "#94A3B8" : "#334155";
        var defaultTextDark = "#0F172A";
        var defaultTextLight = "#F1F5F9";

        var sb = new StringBuilder(4096);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{F(canvasW)}\" height=\"{F(canvasH)}\" viewBox=\"0 0 {F(canvasW)} {F(canvasH)}\">");
        sb.Append($"<rect x=\"0\" y=\"0\" width=\"{F(canvasW)}\" height=\"{F(canvasH)}\" rx=\"8\" fill=\"{canvasBg}\" />");

        if (showTitle)
        {
            var titleColor = isDark ? "#CBD5E1" : "#334155";
            DrawText(sb, canvasW / 2.0, pad + 10, pageTitle!, 13.5, titleColor, anchor: "middle", bold: true);
        }

        // Draw vertices sorted by depth (containers first) then document order.
        foreach (var v in vertices.OrderBy(c => c.Depth).ThenBy(c => c.Order))
        {
            DrawVertex(sb, v, shiftX, shiftY, isDark, canvasBg, defaultFill, defaultStroke, defaultTextDark, defaultTextLight);
        }

        // Draw edges on top of vertices, with labels last.
        foreach (var (edge, rawPts) in routedEdges)
        {
            var shifted = rawPts.Select(pt => new Pt(pt.X + shiftX, pt.Y + shiftY)).ToList();
            DrawEdge(sb, edge, shifted, isDark, canvasBg, defaultStroke, defaultTextDark, defaultTextLight);
        }

        sb.Append("</svg>");
        svg = sb.ToString();
        return true;
    }

    // ───────────────────────── Vertex Rendering ─────────────────────────

    private static void DrawVertex(
        StringBuilder sb,
        CellItem v,
        double shiftX,
        double shiftY,
        bool isDark,
        string canvasBg,
        string defaultFill,
        string defaultStroke,
        string defaultTextDark,
        string defaultTextLight)
    {
        var style = v.Style;
        var fontSize = Math.Clamp(style.GetDouble("fontSize") ?? 12.0, 8.0, 36.0);
        var x = v.AbsX + shiftX;
        var y = v.AbsY + shiftY;
        var w = v.Width > 0 ? v.Width : Math.Max(60, EstimateMultiLineWidth(v.Value, fontSize) + 20);
        var h = v.Height > 0 ? v.Height : Math.Max(28, CountLines(v.Value) * (fontSize * 1.35) + 12);

        var shape = DetectShape(style);
        var isTextOnly = shape == "text";

        var rawFill = style.Get("fillColor");
        var fill = ResolveFillColor(rawFill, isTextOnly, defaultFill);
        var rawStroke = style.Get("strokeColor");
        var stroke = ResolveStrokeColor(rawStroke, isTextOnly, isDark, fill, defaultStroke);
        var strokeWidth = Math.Clamp(style.GetDouble("strokeWidth") ?? 1.5, 0.5, 8.0);
        var dashed = style.IsTrue("dashed");
        var opacity = Math.Clamp((style.GetDouble("opacity") ?? 100.0) / 100.0, 0.05, 1.0);
        var rotation = style.GetDouble("rotation") ?? 0.0;

        var strokeAttr = stroke == "none"
            ? "stroke=\"none\""
            : $"stroke=\"{stroke}\" stroke-width=\"{F(strokeWidth)}\"{(dashed ? " stroke-dasharray=\"6,4\"" : "")}";
        var opacityAttr = opacity < 0.99 ? $" opacity=\"{F(opacity)}\"" : "";

        if (Math.Abs(rotation) > 0.01)
            sb.Append($"<g transform=\"rotate({F(rotation)} {F(x + w / 2.0)} {F(y + h / 2.0)})\"{opacityAttr}>");
        else if (opacity < 0.99)
            sb.Append($"<g{opacityAttr}>");

        switch (shape)
        {
            case "text":
                if (fill != "none" || stroke != "none")
                    sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(h)}\" fill=\"{fill}\" {strokeAttr} />");
                break;

            case "ellipse":
                sb.Append($"<ellipse cx=\"{F(x + w / 2.0)}\" cy=\"{F(y + h / 2.0)}\" rx=\"{F(w / 2.0)}\" ry=\"{F(h / 2.0)}\" fill=\"{fill}\" {strokeAttr} />");
                if (string.Equals(style.Get("shape"), "doubleEllipse", StringComparison.OrdinalIgnoreCase))
                    sb.Append($"<ellipse cx=\"{F(x + w / 2.0)}\" cy=\"{F(y + h / 2.0)}\" rx=\"{F(Math.Max(2, w / 2.0 - 4))}\" ry=\"{F(Math.Max(2, h / 2.0 - 4))}\" fill=\"none\" {strokeAttr} />");
                break;

            case "rhombus":
                sb.Append($"<polygon points=\"{F(x + w / 2.0)},{F(y)} {F(x + w)},{F(y + h / 2.0)} {F(x + w / 2.0)},{F(y + h)} {F(x)},{F(y + h / 2.0)}\" fill=\"{fill}\" {strokeAttr} />");
                break;

            case "cylinder":
            {
                var ry = Math.Min(12.0, h * 0.22);
                var rx = w / 2.0;
                sb.Append($"<path d=\"M {F(x)} {F(y + ry)} L {F(x)} {F(y + h - ry)} A {F(rx)} {F(ry)} 0 0 0 {F(x + w)} {F(y + h - ry)} L {F(x + w)} {F(y + ry)} Z\" fill=\"{fill}\" {strokeAttr} />");
                sb.Append($"<ellipse cx=\"{F(x + rx)}\" cy=\"{F(y + ry)}\" rx=\"{F(rx)}\" ry=\"{F(ry)}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "hexagon":
            {
                var dx = Math.Min(w * 0.22, 24.0);
                sb.Append($"<polygon points=\"{F(x + dx)},{F(y)} {F(x + w - dx)},{F(y)} {F(x + w)},{F(y + h / 2.0)} {F(x + w - dx)},{F(y + h)} {F(x + dx)},{F(y + h)} {F(x)},{F(y + h / 2.0)}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "parallelogram":
            {
                var skew = Math.Min(w * 0.18, 22.0);
                sb.Append($"<polygon points=\"{F(x + skew)},{F(y)} {F(x + w)},{F(y)} {F(x + w - skew)},{F(y + h)} {F(x)},{F(y + h)}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "trapezoid":
            {
                var inset = Math.Min(w * 0.18, 22.0);
                sb.Append($"<polygon points=\"{F(x + inset)},{F(y)} {F(x + w - inset)},{F(y)} {F(x + w)},{F(y + h)} {F(x)},{F(y + h)}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "triangle":
                sb.Append($"<polygon points=\"{F(x)},{F(y)} {F(x + w)},{F(y + h / 2.0)} {F(x)},{F(y + h)}\" fill=\"{fill}\" {strokeAttr} />");
                break;

            case "cloud":
            {
                var d = $"M {F(x + w * 0.25)} {F(y + h * 0.78)} " +
                        $"C {F(x + w * 0.04)} {F(y + h * 0.78)} {F(x + w * 0.02)} {F(y + h * 0.45)} {F(x + w * 0.2)} {F(y + h * 0.42)} " +
                        $"C {F(x + w * 0.22)} {F(y + h * 0.12)} {F(x + w * 0.56)} {F(y + h * 0.08)} {F(x + w * 0.65)} {F(y + h * 0.28)} " +
                        $"C {F(x + w * 0.86)} {F(y + h * 0.22)} {F(x + w * 0.98)} {F(y + h * 0.48)} {F(x + w * 0.84)} {F(y + h * 0.68)} " +
                        $"C {F(x + w * 0.84)} {F(y + h * 0.84)} {F(x + w * 0.6)} {F(y + h * 0.86)} {F(x + w * 0.52)} {F(y + h * 0.8)} " +
                        $"C {F(x + w * 0.42)} {F(y + h * 0.88)} {F(x + w * 0.28)} {F(y + h * 0.84)} {F(x + w * 0.25)} {F(y + h * 0.78)} Z";
                sb.Append($"<path d=\"{d}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "document":
            {
                var wave = Math.Min(14.0, h * 0.18);
                var d = $"M {F(x)} {F(y)} L {F(x + w)} {F(y)} L {F(x + w)} {F(y + h - wave)} " +
                        $"Q {F(x + w * 0.75)} {F(y + h - wave * 2.2)} {F(x + w * 0.5)} {F(y + h - wave)} " +
                        $"Q {F(x + w * 0.25)} {F(y + h + wave * 0.3)} {F(x)} {F(y + h - wave)} Z";
                sb.Append($"<path d=\"{d}\" fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "note":
            {
                var fold = Math.Min(16.0, Math.Min(w, h) * 0.28);
                sb.Append($"<polygon points=\"{F(x)},{F(y)} {F(x + w - fold)},{F(y)} {F(x + w)},{F(y + fold)} {F(x + w)},{F(y + h)} {F(x)},{F(y + h)}\" fill=\"{fill}\" {strokeAttr} />");
                sb.Append($"<polyline points=\"{F(x + w - fold)},{F(y)} {F(x + w - fold)},{F(y + fold)} {F(x + w)},{F(y + fold)}\" fill=\"none\" {strokeAttr} />");
                break;
            }

            case "actor":
            {
                var cx = x + w / 2.0;
                var headR = Math.Min(w * 0.26, h * 0.16);
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + headR + 2)}\" r=\"{F(headR)}\" fill=\"{fill}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + headR * 2 + 2)}\" x2=\"{F(cx)}\" y2=\"{F(y + h * 0.65)}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(x + w * 0.15)}\" y1=\"{F(y + h * 0.42)}\" x2=\"{F(x + w * 0.85)}\" y2=\"{F(y + h * 0.42)}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + h * 0.65)}\" x2=\"{F(x + w * 0.18)}\" y2=\"{F(y + h)}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + h * 0.65)}\" x2=\"{F(x + w * 0.82)}\" y2=\"{F(y + h)}\" {strokeAttr} />");
                break;
            }

            case "swimlane":
            {
                var startSize = Math.Clamp(style.GetDouble("startSize") ?? 26.0, 18.0, Math.Max(18.0, h * 0.5));
                var r = style.IsTrue("rounded") ? 6.0 : 0.0;
                var rAttr = r > 0 ? $" rx=\"{F(r)}\"" : "";
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(h)}\"{rAttr} fill=\"{fill}\" fill-opacity=\"0.35\" {strokeAttr} />");
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(startSize)}\"{rAttr} fill=\"{fill}\" {strokeAttr} />");
                break;
            }

            case "process":
            {
                var r = style.IsTrue("rounded") ? 6.0 : 0.0;
                var rAttr = r > 0 ? $" rx=\"{F(r)}\"" : "";
                var inset = Math.Min(12.0, w * 0.12);
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(h)}\"{rAttr} fill=\"{fill}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(x + inset)}\" y1=\"{F(y)}\" x2=\"{F(x + inset)}\" y2=\"{F(y + h)}\" {strokeAttr} />");
                sb.Append($"<line x1=\"{F(x + w - inset)}\" y1=\"{F(y)}\" x2=\"{F(x + w - inset)}\" y2=\"{F(y + h)}\" {strokeAttr} />");
                break;
            }

            default:
            {
                var rounded = style.IsTrue("rounded");
                var arcSize = style.GetDouble("arcSize");
                var rx = rounded
                    ? (arcSize is { } pct ? Math.Min(w, h) * (pct / 100.0) : Math.Min(10.0, Math.Min(w, h) * 0.2))
                    : 0.0;
                var rxAttr = rx > 0.1 ? $" rx=\"{F(rx)}\"" : "";
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(h)}\"{rxAttr} fill=\"{fill}\" {strokeAttr} />");
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(v.Value))
        {
            var effectiveBg = fill == "none" ? canvasBg : fill;
            var fontColor = ResolveFontColor(style.Get("fontColor"), effectiveBg, defaultTextDark, defaultTextLight);
            var fontStyleBits = (int)(style.GetDouble("fontStyle") ?? 0);
            var bold = (fontStyleBits & 1) != 0;
            var italic = (fontStyleBits & 2) != 0;
            var align = style.Get("align")?.ToLowerInvariant() ?? "center";
            var vAlign = style.Get("verticalAlign")?.ToLowerInvariant() ?? (shape == "swimlane" ? "top" : "middle");

            var textX = align switch
            {
                "left" => x + 8,
                "right" => x + w - 8,
                _ => x + w / 2.0
            };
            var anchor = align switch
            {
                "left" => "start",
                "right" => "end",
                _ => "middle"
            };

            var lines = SplitLines(v.Value);
            var lineH = fontSize * 1.3;
            var blockH = lines.Length * lineH;
            double firstY;
            if (shape == "swimlane")
            {
                var startSize = Math.Clamp(style.GetDouble("startSize") ?? 26.0, 18.0, Math.Max(18.0, h * 0.5));
                firstY = y + startSize / 2.0 + fontSize * 0.35 - (lines.Length - 1) * lineH * 0.5;
            }
            else if (shape == "actor")
            {
                firstY = y + h + fontSize + 2;
            }
            else
            {
                var cylTop = shape == "cylinder" ? Math.Min(12.0, h * 0.22) * 1.6 : 0.0;
                var availH = h - cylTop;
                firstY = vAlign switch
                {
                    "top" => y + cylTop + fontSize + 5,
                    "bottom" => y + h - blockH + fontSize - 4,
                    _ => y + cylTop + (availH - blockH) / 2.0 + fontSize * 0.88
                };
            }

            for (var i = 0; i < lines.Length; i++)
                DrawText(sb, textX, firstY + i * lineH, lines[i], fontSize, fontColor, anchor, bold, italic);
        }

        if (Math.Abs(rotation) > 0.01 || opacity < 0.99)
            sb.Append("</g>");
    }

    // ───────────────────────── Edge Routing & Rendering ─────────────────────────

    private static List<Pt> RouteEdge(CellItem edge, Dictionary<string, CellItem> cells, double parentOffX, double parentOffY)
    {
        var style = edge.Style;
        var hasSrc = edge.SourceId is not null && cells.TryGetValue(edge.SourceId, out var srcCell) && srcCell.IsVertex;
        var hasTgt = edge.TargetId is not null && cells.TryGetValue(edge.TargetId, out var tgtCell) && tgtCell.IsVertex;
        srcCell = hasSrc ? cells[edge.SourceId!] : null;
        tgtCell = hasTgt ? cells[edge.TargetId!] : null;

        var absWaypoints = edge.Waypoints.Count == 0
            ? edge.Waypoints
            : edge.Waypoints.Select(w => new Pt(w.X + parentOffX, w.Y + parentOffY)).ToList();
        var absSrcPt = edge.SourcePoint is { } sp ? new Pt(sp.X + parentOffX, sp.Y + parentOffY) : null;
        var absTgtPt = edge.TargetPoint is { } tp ? new Pt(tp.X + parentOffX, tp.Y + parentOffY) : null;

        var firstTarget = absWaypoints.Count > 0
            ? absWaypoints[0]
            : (tgtCell is not null ? CenterOf(tgtCell) : absTgtPt ?? new Pt(0, 0));
        var lastSource = absWaypoints.Count > 0
            ? absWaypoints[^1]
            : (srcCell is not null ? CenterOf(srcCell) : absSrcPt ?? new Pt(0, 0));

        var startPt = srcCell is not null
            ? ResolvePort(srcCell, style.GetDouble("exitX"), style.GetDouble("exitY"), firstTarget)
            : absSrcPt;
        var endPt = tgtCell is not null
            ? ResolvePort(tgtCell, style.GetDouble("entryX"), style.GetDouble("entryY"), lastSource)
            : absTgtPt;

        if (startPt is null && endPt is null) return [];
        startPt ??= absWaypoints.Count > 0 ? absWaypoints[0] : endPt!;
        endPt ??= absWaypoints.Count > 0 ? absWaypoints[^1] : startPt;

        var raw = new List<Pt>(absWaypoints.Count + 2) { startPt };
        raw.AddRange(absWaypoints);
        raw.Add(endPt);

        var edgeStyle = style.Get("edgeStyle") ?? "";
        var isOrthogonal =
            edgeStyle.Contains("orthogonal", StringComparison.OrdinalIgnoreCase) ||
            edgeStyle.Contains("elbow", StringComparison.OrdinalIgnoreCase) ||
            edgeStyle.Contains("entityRelation", StringComparison.OrdinalIgnoreCase) ||
            style.IsTrue("orthogonal");

        if (!isOrthogonal || style.IsTrue("curved"))
            return raw;

        return Orthogonalize(raw, srcCell, tgtCell, style.GetDouble("exitX"), style.GetDouble("exitY"));
    }

    private static List<Pt> Orthogonalize(List<Pt> raw, CellItem? src, CellItem? tgt, double? exitX, double? exitY)
    {
        if (raw.Count == 2)
        {
            var a = raw[0];
            var b = raw[1];
            if (Math.Abs(a.X - b.X) < 1.0 || Math.Abs(a.Y - b.Y) < 1.0)
                return raw;

            var horizFirst = exitX is 0.0 or 1.0 ||
                             (exitY is not (0.0 or 1.0) && Math.Abs(b.X - a.X) >= Math.Abs(b.Y - a.Y));
            if (horizFirst)
            {
                var midX = (a.X + b.X) / 2.0;
                return [a, new Pt(midX, a.Y), new Pt(midX, b.Y), b];
            }
            else
            {
                var midY = (a.Y + b.Y) / 2.0;
                return [a, new Pt(a.X, midY), new Pt(b.X, midY), b];
            }
        }

        // Insert orthogonal elbows between any diagonal consecutive waypoints.
        var result = new List<Pt>(raw.Count * 2) { raw[0] };
        for (var i = 1; i < raw.Count; i++)
        {
            var prev = result[^1];
            var next = raw[i];
            if (Math.Abs(prev.X - next.X) > 1.0 && Math.Abs(prev.Y - next.Y) > 1.0)
            {
                if (Math.Abs(next.X - prev.X) >= Math.Abs(next.Y - prev.Y))
                    result.Add(new Pt(next.X, prev.Y));
                else
                    result.Add(new Pt(prev.X, next.Y));
            }
            result.Add(next);
        }
        return result;
    }

    private static Pt CenterOf(CellItem cell) => new(cell.AbsX + cell.Width / 2.0, cell.AbsY + cell.Height / 2.0);

    private static Pt ResolvePort(CellItem cell, double? relX, double? relY, Pt toward)
    {
        if (relX is { } rx && relY is { } ry)
            return new Pt(cell.AbsX + cell.Width * rx, cell.AbsY + cell.Height * ry);

        var cx = cell.AbsX + cell.Width / 2.0;
        var cy = cell.AbsY + cell.Height / 2.0;
        var dx = toward.X - cx;
        var dy = toward.Y - cy;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
            return new Pt(cx, cy);

        var hw = Math.Max(1.0, cell.Width / 2.0);
        var hh = Math.Max(1.0, cell.Height / 2.0);
        var shape = DetectShape(cell.Style);

        if (shape == "ellipse")
        {
            var angle = Math.Atan2(dy, dx);
            return new Pt(cx + hw * Math.Cos(angle), cy + hh * Math.Sin(angle));
        }
        if (shape == "rhombus")
        {
            var denom = Math.Abs(dx) / hw + Math.Abs(dy) / hh;
            var t = denom > 1e-6 ? 1.0 / denom : 0.0;
            return new Pt(cx + dx * t, cy + dy * t);
        }

        var tx = Math.Abs(dx) > 1e-6 ? hw / Math.Abs(dx) : double.PositiveInfinity;
        var ty = Math.Abs(dy) > 1e-6 ? hh / Math.Abs(dy) : double.PositiveInfinity;
        var scale = Math.Min(tx, ty);
        return new Pt(cx + dx * scale, cy + dy * scale);
    }

    private static void DrawEdge(
        StringBuilder sb,
        CellItem edge,
        List<Pt> pts,
        bool isDark,
        string canvasBg,
        string defaultStroke,
        string defaultTextDark,
        string defaultTextLight)
    {
        var style = edge.Style;
        var stroke = ResolveStrokeColor(style.Get("strokeColor"), isTextOnly: false, isDark, fill: "none", defaultStroke);
        if (stroke == "none") stroke = defaultStroke;
        var strokeWidth = Math.Clamp(style.GetDouble("strokeWidth") ?? 1.5, 0.5, 8.0);
        var dashed = style.IsTrue("dashed");
        var dashAttr = dashed ? " stroke-dasharray=\"6,4\"" : "";

        if (style.IsTrue("curved") && pts.Count == 3)
        {
            sb.Append($"<path d=\"M {F(pts[0].X)} {F(pts[0].Y)} Q {F(pts[1].X)} {F(pts[1].Y)} {F(pts[2].X)} {F(pts[2].Y)}\" fill=\"none\" stroke=\"{stroke}\" stroke-width=\"{F(strokeWidth)}\"{dashAttr} />");
        }
        else if (style.IsTrue("curved") && pts.Count >= 4)
        {
            var d = new StringBuilder($"M {F(pts[0].X)} {F(pts[0].Y)}");
            for (var i = 1; i < pts.Count - 1; i++)
            {
                var mx = (pts[i].X + pts[i + 1].X) / 2.0;
                var my = (pts[i].Y + pts[i + 1].Y) / 2.0;
                d.Append($" Q {F(pts[i].X)} {F(pts[i].Y)} {F(mx)} {F(my)}");
            }
            d.Append($" L {F(pts[^1].X)} {F(pts[^1].Y)}");
            sb.Append($"<path d=\"{d}\" fill=\"none\" stroke=\"{stroke}\" stroke-width=\"{F(strokeWidth)}\"{dashAttr} />");
        }
        else
        {
            var ptStr = string.Join(' ', pts.Select(p => $"{F(p.X)},{F(p.Y)}"));
            sb.Append($"<polyline points=\"{ptStr}\" fill=\"none\" stroke=\"{stroke}\" stroke-width=\"{F(strokeWidth)}\" stroke-linejoin=\"round\"{dashAttr} />");
        }

        // End arrowhead (Draw.io defaults to classic unless endArrow=none)
        var endArrow = style.Get("endArrow") ?? "classic";
        if (!endArrow.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var filled = style.Get("endFill") != "0";
            DrawMarkerArrow(sb, pts[^2], pts[^1], endArrow, stroke, filled ? stroke : canvasBg);
        }

        // Start arrowhead (default none)
        var startArrow = style.Get("startArrow");
        if (!string.IsNullOrWhiteSpace(startArrow) && !startArrow.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var filled = style.Get("startFill") != "0";
            DrawMarkerArrow(sb, pts[1], pts[0], startArrow, stroke, filled ? stroke : canvasBg);
        }

        // Inline edge value label
        if (!string.IsNullOrWhiteSpace(edge.Value))
        {
            var mid = PointAlongPolyline(pts, 0.5);
            DrawEdgeLabel(sb, mid.X + (edge.Offset?.X ?? 0), mid.Y + (edge.Offset?.Y ?? 0),
                edge.Value, style, canvasBg, defaultTextDark, defaultTextLight);
        }

        // Attached child edgeLabel cells
        foreach (var (text, relX, offset, lblStyle) in edge.AttachedLabels)
        {
            var t = Math.Clamp((relX + 1.0) / 2.0, 0.08, 0.92);
            var anchorPt = PointAlongPolyline(pts, t);
            DrawEdgeLabel(sb, anchorPt.X + (offset?.X ?? 0), anchorPt.Y + (offset?.Y ?? 0),
                text, lblStyle, canvasBg, defaultTextDark, defaultTextLight);
        }
    }

    private static void DrawMarkerArrow(StringBuilder sb, Pt from, Pt to, string kind, string stroke, string fill)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return;
        var ux = dx / len; var uy = dy / len;
        var px = -uy; var py = ux;

        switch (kind.ToLowerInvariant())
        {
            case "open":
            case "openthin":
            {
                var bx = to.X - ux * 10; var by = to.Y - uy * 10;
                sb.Append($"<polyline points=\"{F(bx + px * 5)},{F(by + py * 5)} {F(to.X)},{F(to.Y)} {F(bx - px * 5)},{F(by - py * 5)}\" fill=\"none\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
                break;
            }
            case "diamond":
            case "diamondthin":
            {
                var midX = to.X - ux * 7; var midY = to.Y - uy * 7;
                var backX = to.X - ux * 14; var backY = to.Y - uy * 14;
                sb.Append($"<polygon points=\"{F(to.X)},{F(to.Y)} {F(midX + px * 5)},{F(midY + py * 5)} {F(backX)},{F(backY)} {F(midX - px * 5)},{F(midY - py * 5)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.3\" />");
                break;
            }
            case "oval":
            {
                var cx = to.X - ux * 4.5; var cy = to.Y - uy * 4.5;
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(cy)}\" r=\"4.5\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.3\" />");
                break;
            }
            default:
            {
                var bx = to.X - ux * 10; var by = to.Y - uy * 10;
                sb.Append($"<polygon points=\"{F(to.X)},{F(to.Y)} {F(bx + px * 4.8)},{F(by + py * 4.8)} {F(bx - px * 4.8)},{F(by - py * 4.8)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1\" />");
                break;
            }
        }
    }

    private static void DrawEdgeLabel(
        StringBuilder sb,
        double cx,
        double cy,
        string text,
        CellStyle style,
        string canvasBg,
        string defaultTextDark,
        string defaultTextLight)
    {
        var fontSize = Math.Clamp(style.GetDouble("fontSize") ?? 11.0, 8.0, 24.0);
        var bg = ResolveFillColor(style.Get("labelBackgroundColor"), isTextOnly: false, canvasBg);
        var effectiveBg = bg == "none" ? canvasBg : bg;
        var fontColor = ResolveFontColor(style.Get("fontColor"), effectiveBg, defaultTextDark, defaultTextLight);
        var lines = SplitLines(text);
        var lineH = fontSize * 1.3;
        var w = EstimateMultiLineWidth(text, fontSize) + 12;
        var h = lines.Length * lineH + 6;
        if (bg != "none")
            sb.Append($"<rect x=\"{F(cx - w / 2.0)}\" y=\"{F(cy - h / 2.0)}\" width=\"{F(w)}\" height=\"{F(h)}\" rx=\"3\" fill=\"{bg}\" fill-opacity=\"0.92\" />");

        var firstY = cy - (lines.Length - 1) * lineH * 0.5 + fontSize * 0.34;
        for (var i = 0; i < lines.Length; i++)
            DrawText(sb, cx, firstY + i * lineH, lines[i], fontSize, fontColor, anchor: "middle");
    }

    private static Pt PointAlongPolyline(List<Pt> pts, double fraction)
    {
        if (pts.Count == 1) return pts[0];
        var segLengths = new double[pts.Count - 1];
        double total = 0;
        for (var i = 0; i < segLengths.Length; i++)
        {
            var dx = pts[i + 1].X - pts[i].X;
            var dy = pts[i + 1].Y - pts[i].Y;
            segLengths[i] = Math.Sqrt(dx * dx + dy * dy);
            total += segLengths[i];
        }
        if (total < 1e-6) return pts[0];
        var target = total * Math.Clamp(fraction, 0.0, 1.0);
        double acc = 0;
        for (var i = 0; i < segLengths.Length; i++)
        {
            if (acc + segLengths[i] >= target || i == segLengths.Length - 1)
            {
                var t = segLengths[i] > 1e-6 ? (target - acc) / segLengths[i] : 0.0;
                return new Pt(
                    pts[i].X + (pts[i + 1].X - pts[i].X) * t,
                    pts[i].Y + (pts[i + 1].Y - pts[i].Y) * t);
            }
            acc += segLengths[i];
        }
        return pts[^1];
    }

    // ───────────────────────── Style & Color Resolution ─────────────────────────

    private static CellStyle ParseStyle(string? raw)
    {
        var style = new CellStyle();
        if (string.IsNullOrWhiteSpace(raw)) return style;
        foreach (var token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0)
                style.Map[token[..eq].Trim()] = token[(eq + 1)..].Trim();
            else
                style.Flags.Add(token);
        }
        return style;
    }

    private static string DetectShape(CellStyle style)
    {
        var explicitShape = style.Get("shape")?.ToLowerInvariant();
        if (!string.IsNullOrEmpty(explicitShape))
        {
            if (explicitShape is "ellipse" or "doubleellipse") return "ellipse";
            if (explicitShape == "rhombus") return "rhombus";
            if (explicitShape.StartsWith("cylinder", StringComparison.Ordinal)) return "cylinder";
            if (explicitShape == "hexagon") return "hexagon";
            if (explicitShape == "parallelogram") return "parallelogram";
            if (explicitShape == "trapezoid") return "trapezoid";
            if (explicitShape == "triangle") return "triangle";
            if (explicitShape == "cloud") return "cloud";
            if (explicitShape == "document") return "document";
            if (explicitShape == "note") return "note";
            if (explicitShape is "umlactor" or "actor") return "actor";
            if (explicitShape == "process") return "process";
        }

        if (style.HasFlag("text")) return "text";
        if (style.HasFlag("rhombus")) return "rhombus";
        if (style.HasFlag("ellipse")) return "ellipse";
        if (style.HasFlag("cylinder")) return "cylinder";
        if (style.HasFlag("cloud")) return "cloud";
        if (style.HasFlag("triangle")) return "triangle";
        if (style.HasFlag("swimlane")) return "swimlane";
        return "rect";
    }

    private static string ResolveFillColor(string? raw, bool isTextOnly, string defaultFill)
    {
        if (string.IsNullOrWhiteSpace(raw)) return isTextOnly ? "none" : defaultFill;
        if (raw.Equals("none", StringComparison.OrdinalIgnoreCase)) return "none";
        if (raw.Equals("default", StringComparison.OrdinalIgnoreCase)) return isTextOnly ? "none" : defaultFill;
        return SanitizeColor(raw, defaultFill);
    }

    private static string ResolveStrokeColor(string? raw, bool isTextOnly, bool isDark, string fill, string defaultStroke)
    {
        if (string.IsNullOrWhiteSpace(raw)) return isTextOnly ? "none" : defaultStroke;
        if (raw.Equals("none", StringComparison.OrdinalIgnoreCase)) return "none";
        if (raw.Equals("default", StringComparison.OrdinalIgnoreCase)) return isTextOnly ? "none" : defaultStroke;
        var clean = SanitizeColor(raw, defaultStroke);
        // Lift pure black strokes when rendered over dark transparent canvas or dark default fill.
        if (isDark && IsNearBlack(clean) && (fill == "none" || IsDarkHex(fill)))
            return defaultStroke;
        return clean;
    }

    private static string ResolveFontColor(string? raw, string effectiveBgHex, string darkInk, string lightInk)
    {
        var bgIsDark = IsDarkHex(effectiveBgHex);
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("default", StringComparison.OrdinalIgnoreCase))
            return bgIsDark ? lightInk : darkInk;
        var clean = SanitizeColor(raw, bgIsDark ? lightInk : darkInk);
        if (bgIsDark && IsNearBlack(clean)) return lightInk;
        if (!bgIsDark && IsNearWhite(clean)) return darkInk;
        return clean;
    }

    private static string SanitizeColor(string raw, string fallback)
    {
        var s = raw.Trim();
        if (HexColorRegex().IsMatch(s)) return s;
        if (NamedColorRegex().IsMatch(s)) return s;
        return fallback;
    }

    private static bool TryParseHexRgb(string color, out int r, out int g, out int b)
    {
        r = g = b = 0;
        if (string.IsNullOrEmpty(color) || color[0] != '#') return false;
        if (color.Length == 7 &&
            int.TryParse(color.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
            int.TryParse(color.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
            int.TryParse(color.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
            return true;
        if (color.Length == 4 &&
            int.TryParse(color.AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
            int.TryParse(color.AsSpan(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
            int.TryParse(color.AsSpan(3, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
        {
            r *= 17; g *= 17; b *= 17;
            return true;
        }
        return false;
    }

    private static bool IsDarkHex(string color) =>
        TryParseHexRgb(color, out var r, out var g, out var b)
            ? (0.299 * r + 0.587 * g + 0.114 * b) < 135.0
            : false;

    private static bool IsNearBlack(string color) =>
        color.Equals("black", StringComparison.OrdinalIgnoreCase) ||
        (TryParseHexRgb(color, out var r, out var g, out var b) && r < 40 && g < 40 && b < 40);

    private static bool IsNearWhite(string color) =>
        color.Equals("white", StringComparison.OrdinalIgnoreCase) ||
        (TryParseHexRgb(color, out var r, out var g, out var b) && r > 225 && g > 225 && b > 225);

    // ───────────────────────── Helpers ─────────────────────────

    private static void DrawText(StringBuilder sb, double x, double y, string text, double size, string fill,
        string anchor = "start", bool bold = false, bool italic = false)
    {
        var weight = bold ? " font-weight=\"700\"" : "";
        var style = italic ? " font-style=\"italic\"" : "";
        var anchorAttr = anchor == "start" ? "" : $" text-anchor=\"{anchor}\"";
        sb.Append($"<text x=\"{F(x)}\" y=\"{F(y)}\" font-family=\"{FontFamily}\" font-size=\"{F(size)}\" fill=\"{fill}\"{anchorAttr}{weight}{style}>{Esc(text)}</text>");
    }

    private static string CleanHtmlLabel(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        s = HtmlBreakRegex().Replace(s, "\n");
        s = HtmlBlockEndRegex().Replace(s, "\n");
        s = HtmlTagRegex().Replace(s, "");
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        var lines = s.Split('\n').Select(l => l.Trim()).ToList();
        while (lines.Count > 0 && lines[0].Length == 0) lines.RemoveAt(0);
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }

    private static double ParseAttrDouble(XElement? el, string attr) =>
        el?.Attribute(attr)?.Value is { } s &&
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
        double.IsFinite(d)
            ? d
            : 0.0;

    private static bool LooksLikePng(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
        bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool LooksLikeSvg(string text)
    {
        var head = text.Length > 1024 ? text[..1024] : text;
        return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripBom(string s) =>
        s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";
    private static string[] SplitLines(string s) => string.IsNullOrEmpty(s) ? [""] : s.Split('\n');
    private static int CountLines(string s) => string.IsNullOrEmpty(s) ? 1 : s.Count(c => c == '\n') + 1;

    private static double EstimateMultiLineWidth(string text, double fontSize) =>
        SplitLines(text).Max(l => EstimateTextWidth(l, fontSize));

    private static double EstimateTextWidth(string text, double fontSize)
    {
        double w = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80) w += fontSize * 1.02;
            else if (ch is 'i' or 'l' or 'I' or '.' or ',' or ':' or ';' or '!' or '\'' or '|') w += fontSize * 0.36;
            else if (ch is 'W' or 'M' or '@' or '%') w += fontSize * 0.85;
            else if (char.IsUpper(ch)) w += fontSize * 0.68;
            else w += fontSize * 0.56;
        }
        return w;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^#([0-9A-Fa-f]{3}|[0-9A-Fa-f]{6})$")]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^[A-Za-z]{3,20}$")]
    private static partial Regex NamedColorRegex();

    [GeneratedRegex(@"<\s*br\s*/?\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"</\s*(div|p|li|tr)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockEndRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
