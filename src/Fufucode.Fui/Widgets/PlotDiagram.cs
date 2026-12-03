using System.Globalization;
using System.Text.Json;
using SkiaSharp;

namespace Fufucode.Fui;

// Pure-C# Skia chart renderer for ```plot / ```chart fences.
// Supports JSON specs, Flot-style [[x,y],...] arrays, and concise YAML-like syntax for
// line, bar, area, scatter, and pie charts with auto-scaled axes, gridlines, and legends.
internal static class PlotDiagram
{
    private const int MaxSourceLength = 24576;
    private const int MaxSeries = 16;
    private const int MaxPointsPerSeries = 512;

    internal enum ChartKind { Line, Bar, Area, Scatter, Pie }

    internal readonly record struct DataPoint(double X, double Y, string? Label = null);

    internal sealed record PlotSeries(string Name, List<DataPoint> Points, SKColor? Color, bool HasExplicitX);

    internal sealed record PlotSpec(
        ChartKind Kind,
        string? Title,
        string? XLabel,
        string? YLabel,
        List<string> Labels,
        List<PlotSeries> Series);

    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParse(source, out var spec, out error) || spec is null)
            return false;

        var (lw, lh) = spec.Kind == ChartKind.Pie ? (640, 340) : (700, 360);
        raster = SkiaDiagramRaster.Render(
            lw, lh, availableColumns, cell, isDark, "PLOT",
            (canvas, palette, w, h) => DrawPlot(canvas, palette, w, h, spec));

        if (raster is null)
        {
            error = "图表位图栅格化失败";
            return false;
        }
        return true;
    }

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error)
    {
        error = "";
        if (!TryParse(source, out var spec, out error) || spec is null)
            return null;
        var (lw, lh) = spec.Kind == ChartKind.Pie ? (640, 340) : (700, 360);
        return SkiaDiagramRaster.RenderPngBytes(lw, lh, isDark,
            (canvas, palette, w, h) => DrawPlot(canvas, palette, w, h, spec));
    }

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParse(source, out var spec, out error) || spec is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(spec.Title))
            rows.Add("  ◆ " + spec.Title);

        if (spec.Kind == ChartKind.Pie)
        {
            var slices = CollectPieSlices(spec);
            var sum = Math.Max(1e-9, slices.Sum(s => s.Value));
            var labelW = Math.Clamp(slices.Max(s => TerminalText.Width(s.Label)), 4, Math.Min(18, width / 3));
            var barW = Math.Max(6, width - labelW - 14);
            foreach (var (lbl, val, _) in slices)
            {
                var pct = val / sum * 100.0;
                var len = Math.Max(1, (int)Math.Round(val / sum * barW));
                rows.Add($"  {PadRight(TerminalText.Clip(lbl, labelW), labelW)} │ {new string('█', len)} {pct:0.0}%");
            }
        }
        else
        {
            var maxAbs = Math.Max(1e-9, spec.Series.SelectMany(s => s.Points).Select(p => Math.Abs(p.Y)).DefaultIfEmpty(1).Max());
            var labelW = Math.Clamp(spec.Labels.Select(l => TerminalText.Width(l)).DefaultIfEmpty(4).Max(), 4, Math.Min(14, width / 4));
            var barW = Math.Max(6, width - labelW - 14);
            foreach (var s in spec.Series)
            {
                if (spec.Series.Count > 1) rows.Add("  ▸ " + s.Name);
                for (var i = 0; i < Math.Min(s.Points.Count, 12); i++)
                {
                    var pt = s.Points[i];
                    var lbl = i < spec.Labels.Count ? spec.Labels[i] : FormatNum(pt.X);
                    var len = Math.Clamp((int)Math.Round(Math.Max(0, pt.Y) / maxAbs * barW), 0, barW);
                    var bar = spec.Kind is ChartKind.Line or ChartKind.Scatter
                        ? (len > 0 ? new string('─', Math.Max(0, len - 1)) + "●" : "●")
                        : new string('█', len);
                    rows.Add($"  {PadRight(TerminalText.Clip(lbl, labelW), labelW)} │ {bar} {FormatNum(pt.Y)}");
                }
            }
        }

        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Parser (JSON + Flot + YAML-like) ─────────────────────────

    internal static bool TryParse(string source, out PlotSpec? spec, out string error)
    {
        spec = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "图表配置为空或超出长度限制";
            return false;
        }

        var trimmed = source.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return TryParseJson(trimmed, out spec, out error);

        return TryParseYamlLike(trimmed, out spec, out error);
    }

    private static bool TryParseJson(string json, out PlotSpec? spec, out string error)
    {
        spec = null;
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
                return TryParseFlotArray(root, out spec, out error);

            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "JSON 图表根节点必须是对象或数组";
                return false;
            }

            if (IsVegaLiteRoot(root))
                return TryParseVegaLite(root, out spec, out error);

            var kind = ChartKind.Line;
            if (TryGetProp(root, "type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
                kind = ParseChartKind(typeEl.GetString());

            var title = TryGetString(root, "title");
            var xLabel = TryGetString(root, "xLabel") ?? TryGetString(root, "xlabel") ?? TryGetString(root, "xAxis");
            var yLabel = TryGetString(root, "yLabel") ?? TryGetString(root, "ylabel") ?? TryGetString(root, "yAxis");

            var labels = new List<string>();
            if (TryGetProp(root, "labels", out var labelsEl) && labelsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in labelsEl.EnumerateArray())
                    labels.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString());
            }

            var series = new List<PlotSeries>();
            if (TryGetProp(root, "series", out var seriesEl) && seriesEl.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var item in seriesEl.EnumerateArray())
                {
                    if (series.Count >= MaxSeries) break;
                    idx++;
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        var name = TryGetString(item, "name") ?? TryGetString(item, "label") ?? $"Series {idx}";
                        SKColor? color = DiagramPalette.TryParseColor(TryGetString(item, "color"), out var c) ? c : null;

                        if (TryGetProp(item, "data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                        {
                            var pts = ParseJsonDataPoints(dataEl, out var hasX);
                            if (pts.Count > 0) series.Add(new(name, pts, color, hasX));
                        }
                        else if (TryGetProp(item, "value", out var valEl) && TryGetDouble(valEl, out var val))
                        {
                            series.Add(new(name, [new DataPoint(idx - 1, val, name)], color, false));
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Array)
                    {
                        var pts = ParseJsonDataPoints(item, out var hasX);
                        if (pts.Count > 0) series.Add(new($"Series {idx}", pts, null, hasX));
                    }
                }
            }
            else if (TryGetProp(root, "data", out var rootDataEl))
            {
                if (rootDataEl.ValueKind == JsonValueKind.Array)
                {
                    var pts = ParseJsonDataPoints(rootDataEl, out var hasX);
                    if (pts.Count > 0)
                        series.Add(new(title ?? "Series 1", pts, null, hasX));
                }
                else if (rootDataEl.ValueKind == JsonValueKind.Object)
                {
                    var pts = new List<DataPoint>();
                    var i = 0;
                    foreach (var prop in rootDataEl.EnumerateObject())
                    {
                        if (TryGetDouble(prop.Value, out var v))
                        {
                            labels.Add(prop.Name);
                            pts.Add(new(i++, v, prop.Name));
                        }
                    }
                    if (pts.Count > 0) series.Add(new(title ?? "Data", pts, null, false));
                }
            }

            if (series.Count == 0)
            {
                error = "未解析到有效的图表数据序列";
                return false;
            }

            spec = new PlotSpec(kind, title, xLabel, yLabel, labels, series);
            return true;
        }
        catch (JsonException ex)
        {
            error = "JSON 图表语法错误：" + ex.Message;
            return false;
        }
    }

    // ───────────────────────── Vega-Lite JSON Support ─────────────────────────

    private sealed record VegaChannel(string? Field, string? Type, string? Title, string? Aggregate, SKColor? ValueColor);

    private static bool IsVegaLiteRoot(JsonElement root)
    {
        var schema = TryGetString(root, "$schema");
        if (!string.IsNullOrEmpty(schema) && schema.Contains("vega-lite", StringComparison.OrdinalIgnoreCase))
            return true;
        if (TryGetProp(root, "encoding", out var enc) && enc.ValueKind == JsonValueKind.Object)
            return true;
        return TryGetProp(root, "mark", out _) &&
               TryGetProp(root, "data", out var dataEl) &&
               dataEl.ValueKind == JsonValueKind.Object &&
               TryGetProp(dataEl, "values", out _);
    }

    private static bool TryParseVegaLite(JsonElement root, out PlotSpec? spec, out string error)
    {
        spec = null;
        error = "";

        string? title = null;
        if (TryGetProp(root, "title", out var titleEl))
        {
            title = titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString()
                : titleEl.ValueKind == JsonValueKind.Object
                    ? TryGetString(titleEl, "text")
                    : null;
        }

        var markStr = "line";
        SKColor? markColor = null;
        if (TryGetProp(root, "mark", out var markEl))
        {
            if (markEl.ValueKind == JsonValueKind.String)
                markStr = markEl.GetString() ?? "line";
            else if (markEl.ValueKind == JsonValueKind.Object)
            {
                markStr = TryGetString(markEl, "type") ?? "line";
                if (DiagramPalette.TryParseColor(TryGetString(markEl, "color"), out var mc))
                    markColor = mc;
            }
        }
        var kind = ParseVegaMark(markStr);

        List<JsonElement>? rows = null;
        if (TryGetProp(root, "data", out var dataEl))
        {
            if (dataEl.ValueKind == JsonValueKind.Array)
            {
                rows = dataEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
            }
            else if (dataEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProp(dataEl, "values", out var valsEl) && valsEl.ValueKind == JsonValueKind.Array)
                    rows = valsEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
                else if (TryGetString(dataEl, "name") is { Length: > 0 } dsName &&
                         TryGetProp(root, "datasets", out var dsObj) && dsObj.ValueKind == JsonValueKind.Object &&
                         TryGetProp(dsObj, dsName, out var dsArr) && dsArr.ValueKind == JsonValueKind.Array)
                    rows = dsArr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
            }
        }

        if (rows is not { Count: > 0 })
        {
            error = "Vega-Lite 缺少有效的 data.values 数据集";
            return false;
        }

        JsonElement encEl = default;
        var hasEncoding = TryGetProp(root, "encoding", out encEl) && encEl.ValueKind == JsonValueKind.Object;
        var xCh = hasEncoding ? ReadVegaChannel(encEl, "x") : new VegaChannel(null, null, null, null, null);
        var yCh = hasEncoding ? ReadVegaChannel(encEl, "y") : new VegaChannel(null, null, null, null, null);
        var thetaCh = hasEncoding ? ReadVegaChannel(encEl, "theta") : new VegaChannel(null, null, null, null, null);
        var colorCh = hasEncoding ? ReadVegaChannel(encEl, "color") : new VegaChannel(null, null, null, null, null);

        var staticColor = colorCh.ValueColor ?? markColor;
        var labels = new List<string>();
        var series = new List<PlotSeries>();

        if (kind == ChartKind.Pie)
        {
            var valField = thetaCh.Field ?? yCh.Field;
            var lblField = colorCh.Field ?? xCh.Field;
            var pts = new List<DataPoint>();
            for (var i = 0; i < rows.Count && pts.Count < MaxPointsPerSeries; i++)
            {
                var row = rows[i];
                var lbl = lblField is not null ? GetVegaFieldText(row, lblField) ?? $"Item {i + 1}" : $"Item {i + 1}";
                var val = valField is not null && TryGetVegaFieldDouble(row, valField, out var dv) ? Math.Max(0, dv) : 1.0;
                labels.Add(lbl);
                pts.Add(new DataPoint(i, val, lbl));
            }
            if (pts.Count > 0)
                series.Add(new PlotSeries(title ?? "Arc", pts, staticColor, false));
        }
        else
        {
            // Detect horizontal bar / swapped axes (x quantitative, y nominal/ordinal)
            var swappedAxes = xCh.Type == "quantitative" && yCh.Type is "nominal" or "ordinal";
            var catCh = swappedAxes ? yCh : xCh;
            var valCh = swappedAxes ? xCh : yCh;

            var xIsNumeric = !swappedAxes &&
                (kind == ChartKind.Scatter || catCh.Type == "quantitative") &&
                catCh.Field is not null &&
                rows.All(r => TryGetVegaFieldDouble(r, catCh.Field, out _));

            var xLabel = catCh.Title ?? catCh.Field;
            var yLabel = valCh.Title ?? valCh.Field;

            if (!string.IsNullOrWhiteSpace(colorCh.Field))
            {
                var groupNames = new List<string>();
                foreach (var row in rows)
                {
                    var g = GetVegaFieldText(row, colorCh.Field) ?? "Series";
                    if (!groupNames.Contains(g, StringComparer.Ordinal))
                        groupNames.Add(g);
                }

                if (xIsNumeric && catCh.Field is not null)
                {
                    foreach (var gName in groupNames.Take(MaxSeries))
                    {
                        var pts = new List<DataPoint>();
                        foreach (var row in rows)
                        {
                            if (pts.Count >= MaxPointsPerSeries) break;
                            var rg = GetVegaFieldText(row, colorCh.Field) ?? "Series";
                            if (!string.Equals(rg, gName, StringComparison.Ordinal)) continue;
                            if (!TryGetVegaFieldDouble(row, catCh.Field, out var px)) continue;
                            var py = valCh.Aggregate == "count" || valCh.Field is null ? 1.0
                                : TryGetVegaFieldDouble(row, valCh.Field, out var yv) ? yv : 0.0;
                            pts.Add(new DataPoint(px, py));
                        }
                        if (pts.Count > 0) series.Add(new PlotSeries(gName, pts, null, true));
                    }
                }
                else
                {
                    foreach (var row in rows)
                    {
                        var cat = catCh.Field is not null ? GetVegaFieldText(row, catCh.Field) ?? "" : "";
                        if (cat.Length > 0 && !labels.Contains(cat, StringComparer.Ordinal))
                            labels.Add(cat);
                    }
                    if (labels.Count == 0)
                        for (var i = 0; i < rows.Count; i++) labels.Add((i + 1).ToString(CultureInfo.InvariantCulture));

                    foreach (var gName in groupNames.Take(MaxSeries))
                    {
                        var valsByCat = new double[labels.Count];
                        foreach (var row in rows)
                        {
                            var rg = GetVegaFieldText(row, colorCh.Field) ?? "Series";
                            if (!string.Equals(rg, gName, StringComparison.Ordinal)) continue;
                            var cat = catCh.Field is not null ? GetVegaFieldText(row, catCh.Field) ?? "" : "";
                            var catIdx = labels.IndexOf(cat);
                            if (catIdx < 0) continue;
                            var py = valCh.Aggregate == "count" || valCh.Field is null ? 1.0
                                : TryGetVegaFieldDouble(row, valCh.Field, out var yv) ? yv : 0.0;
                            valsByCat[catIdx] += py;
                        }
                        var pts = valsByCat.Select((v, idx) => new DataPoint(idx, v, labels[idx])).ToList();
                        series.Add(new PlotSeries(gName, pts, null, false));
                    }
                }
            }
            else
            {
                var pts = new List<DataPoint>();
                for (var i = 0; i < rows.Count && pts.Count < MaxPointsPerSeries; i++)
                {
                    var row = rows[i];
                    var py = valCh.Aggregate == "count" || valCh.Field is null ? 1.0
                        : TryGetVegaFieldDouble(row, valCh.Field, out var yv) ? yv : double.NaN;
                    if (double.IsNaN(py)) continue;

                    if (xIsNumeric && catCh.Field is not null && TryGetVegaFieldDouble(row, catCh.Field, out var px))
                    {
                        pts.Add(new DataPoint(px, py));
                    }
                    else
                    {
                        var cat = catCh.Field is not null
                            ? GetVegaFieldText(row, catCh.Field) ?? (i + 1).ToString(CultureInfo.InvariantCulture)
                            : (i + 1).ToString(CultureInfo.InvariantCulture);
                        labels.Add(cat);
                        pts.Add(new DataPoint(labels.Count - 1, py, cat));
                    }
                }
                if (pts.Count > 0)
                {
                    var sName = valCh.Title ?? valCh.Field ?? title ?? "Series 1";
                    series.Add(new PlotSeries(sName, pts, staticColor, xIsNumeric));
                }
            }

            if (series.Count == 0)
            {
                error = "未从 Vega-Lite 编码中解析到有效数据点";
                return false;
            }
            spec = new PlotSpec(kind, title, xLabel, yLabel, labels, series);
            return true;
        }

        if (series.Count == 0)
        {
            error = "未从 Vega-Lite 编码中解析到有效数据点";
            return false;
        }
        spec = new PlotSpec(kind, title, xCh.Title ?? xCh.Field, yCh.Title ?? yCh.Field, labels, series);
        return true;
    }

    private static ChartKind ParseVegaMark(string? mark) => (mark ?? "").Trim().ToLowerInvariant() switch
    {
        "bar" => ChartKind.Bar,
        "area" => ChartKind.Area,
        "point" or "circle" or "square" or "tick" => ChartKind.Scatter,
        "arc" => ChartKind.Pie,
        _ => ChartKind.Line
    };

    private static VegaChannel ReadVegaChannel(JsonElement enc, string name)
    {
        if (!TryGetProp(enc, name, out var ch) || ch.ValueKind != JsonValueKind.Object)
            return new VegaChannel(null, null, null, null, null);
        var field = TryGetString(ch, "field");
        var type = TryGetString(ch, "type")?.ToLowerInvariant();
        var title = TryGetString(ch, "title");
        if (title is null && TryGetProp(ch, "axis", out var ax) && ax.ValueKind == JsonValueKind.Object)
            title = TryGetString(ax, "title");
        var agg = TryGetString(ch, "aggregate")?.ToLowerInvariant();
        SKColor? valCol = DiagramPalette.TryParseColor(TryGetString(ch, "value"), out var c) ? c : null;
        return new VegaChannel(field, type, title, agg, valCol);
    }

    private static string? GetVegaFieldText(JsonElement row, string field)
    {
        if (!TryGetProp(row, field, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => el.ToString(),
            _ => null
        };
    }

    private static bool TryGetVegaFieldDouble(JsonElement row, string field, out double val)
    {
        val = 0;
        return TryGetProp(row, field, out var el) && TryGetDouble(el, out val);
    }

    private static bool TryParseFlotArray(JsonElement arr, out PlotSpec? spec, out string error)
    {
        spec = null;
        error = "";
        var items = arr.EnumerateArray().ToList();
        if (items.Count == 0)
        {
            error = "图表数据数组为空";
            return false;
        }

        var series = new List<PlotSeries>();
        // Case 1: Array of Flot series objects [{ label, data: [[x,y],...] }]
        if (items[0].ValueKind == JsonValueKind.Object)
        {
            var idx = 0;
            foreach (var obj in items)
            {
                if (series.Count >= MaxSeries) break;
                idx++;
                if (obj.ValueKind != JsonValueKind.Object) continue;
                var name = TryGetString(obj, "label") ?? TryGetString(obj, "name") ?? $"Series {idx}";
                SKColor? color = DiagramPalette.TryParseColor(TryGetString(obj, "color"), out var c) ? c : null;
                if (TryGetProp(obj, "data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                {
                    var pts = ParseJsonDataPoints(dataEl, out var hasX);
                    if (pts.Count > 0) series.Add(new(name, pts, color, hasX));
                }
            }
        }
        // Case 2: Single Flot pair list [[x,y], [x,y], ...] vs array of series [[[x,y],...], [[x,y],...]]
        else if (items[0].ValueKind == JsonValueKind.Array)
        {
            var inner0 = items[0].EnumerateArray().FirstOrDefault();
            if (inner0.ValueKind == JsonValueKind.Array)
            {
                var idx = 0;
                foreach (var sEl in items)
                {
                    if (series.Count >= MaxSeries || sEl.ValueKind != JsonValueKind.Array) continue;
                    idx++;
                    var pts = ParseJsonDataPoints(sEl, out var hasX);
                    if (pts.Count > 0) series.Add(new($"Series {idx}", pts, null, hasX));
                }
            }
            else
            {
                var pts = ParseJsonDataPoints(arr, out var hasX);
                if (pts.Count > 0) series.Add(new("Series 1", pts, null, hasX));
            }
        }
        else if (items[0].ValueKind == JsonValueKind.Number)
        {
            var pts = ParseJsonDataPoints(arr, out var hasX);
            if (pts.Count > 0) series.Add(new("Series 1", pts, null, hasX));
        }

        if (series.Count == 0)
        {
            error = "未解析到有效的 Flot 坐标序列";
            return false;
        }
        spec = new PlotSpec(ChartKind.Line, null, null, null, [], series);
        return true;
    }

    private static List<DataPoint> ParseJsonDataPoints(JsonElement arr, out bool hasExplicitX)
    {
        var pts = new List<DataPoint>();
        hasExplicitX = false;
        var idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            if (pts.Count >= MaxPointsPerSeries) break;
            if (TryGetDouble(el, out var y))
            {
                pts.Add(new(idx++, y));
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                var pair = el.EnumerateArray().ToList();
                if (pair.Count >= 2 && TryGetDouble(pair[0], out var px) && TryGetDouble(pair[1], out var py))
                {
                    hasExplicitX = true;
                    pts.Add(new(px, py));
                    idx++;
                }
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                double px = 0, py = 0;
                var hasX = TryGetProp(el, "x", out var xEl) && TryGetDouble(xEl, out px);
                var hasY = (TryGetProp(el, "y", out var yEl) || TryGetProp(el, "value", out yEl)) && TryGetDouble(yEl, out py);
                if (hasY)
                {
                    if (hasX) hasExplicitX = true;
                    pts.Add(new(hasX ? px : idx, py, TryGetString(el, "label") ?? TryGetString(el, "name")));
                    idx++;
                }
            }
        }
        return pts;
    }

    private static bool TryParseYamlLike(string text, out PlotSpec? spec, out string error)
    {
        spec = null;
        error = "";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var kind = ChartKind.Line;
        string? title = null, xLabel = null, yLabel = null;
        var labels = new List<string>();
        var series = new List<PlotSeries>();

        var inSeriesList = false;
        string? curName = null;
        List<DataPoint>? curPoints = null;
        SKColor? curColor = null;
        var curHasX = false;

        void FlushCurrent()
        {
            if (curPoints is { Count: > 0 })
                series.Add(new(curName ?? $"Series {series.Count + 1}", curPoints, curColor, curHasX));
            curName = null;
            curPoints = null;
            curColor = null;
            curHasX = false;
        }

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (trimmed.Equals("series:", StringComparison.OrdinalIgnoreCase))
            {
                inSeriesList = true;
                continue;
            }

            if (inSeriesList && trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                FlushCurrent();
                trimmed = trimmed[2..].Trim();
                // Allow inline "- name: Foo" or "- Foo: [1, 2, 3]"
            }

            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim().Trim('"', '\'');
            var val = trimmed[(colon + 1)..].Trim();
            var keyLow = key.ToLowerInvariant();

            if (!inSeriesList)
            {
                if (keyLow == "type") { kind = ParseChartKind(val.Trim('"', '\'')); continue; }
                if (keyLow == "title") { title = val.Trim('"', '\''); continue; }
                if (keyLow is "xlabel" or "x-label" or "x_label") { xLabel = val.Trim('"', '\''); continue; }
                if (keyLow is "ylabel" or "y-label" or "y_label") { yLabel = val.Trim('"', '\''); continue; }
                if (keyLow is "labels" or "x" or "categories")
                {
                    labels = ParseStringList(val);
                    continue;
                }
                if (keyLow == "data")
                {
                    var pts = ParseValueList(val, out var hasX);
                    if (pts.Count > 0) series.Add(new(title ?? "Series 1", pts, null, hasX));
                    continue;
                }

                // Concise series or pie entry: "Revenue: 10, 20, 30" or "Alpha: 60"
                var inlinePts = ParseValueList(val, out var inlineHasX);
                if (inlinePts.Count > 0 && series.Count < MaxSeries)
                {
                    if (kind == ChartKind.Pie && inlinePts.Count == 1)
                    {
                        series.Add(new(key, [new DataPoint(series.Count, inlinePts[0].Y, key)], null, false));
                    }
                    else
                    {
                        series.Add(new(key, inlinePts, null, inlineHasX));
                    }
                }
            }
            else
            {
                if (keyLow is "name" or "label") { curName = val.Trim('"', '\''); continue; }
                if (keyLow == "color")
                {
                    curColor = DiagramPalette.TryParseColor(val, out var c) ? c : null;
                    continue;
                }
                if (keyLow == "data")
                {
                    curPoints = ParseValueList(val, out curHasX);
                    continue;
                }
                if (keyLow == "value" && double.TryParse(val.Trim('"', '\''), NumberStyles.Float, CultureInfo.InvariantCulture, out var singleVal))
                {
                    curPoints = [new DataPoint(series.Count, singleVal, curName)];
                    curHasX = false;
                    continue;
                }
                // Direct "- Sales: [1, 2, 3]"
                var pts = ParseValueList(val, out var hx);
                if (pts.Count > 0)
                {
                    curName = key;
                    curPoints = pts;
                    curHasX = hx;
                }
            }
        }
        FlushCurrent();

        if (series.Count == 0)
        {
            error = "未解析到图表数据序列";
            return false;
        }
        spec = new PlotSpec(kind, title, xLabel, yLabel, labels, series);
        return true;
    }

    private static List<string> ParseStringList(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith('[') && s.EndsWith(']')) s = s[1..^1];
        return s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => v.Trim('"', '\'')).Where(v => v.Length > 0).ToList();
    }

    private static List<DataPoint> ParseValueList(string raw, out bool hasExplicitX)
    {
        hasExplicitX = false;
        var s = raw.Trim();
        if (s.StartsWith("[[", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(s);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    return ParseJsonDataPoints(doc.RootElement, out hasExplicitX);
            }
            catch (JsonException) { }
        }
        if (s.StartsWith('[') && s.EndsWith(']')) s = s[1..^1];
        var pts = new List<DataPoint>();
        var idx = 0;
        foreach (var tok in s.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (pts.Count >= MaxPointsPerSeries) break;
            if (double.TryParse(tok.Trim('"', '\''), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v))
                pts.Add(new(idx++, v));
        }
        return pts;
    }

    private static ChartKind ParseChartKind(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "bar" or "bars" or "column" => ChartKind.Bar,
        "area" or "stacked-area" => ChartKind.Area,
        "scatter" or "points" or "xy" => ChartKind.Scatter,
        "pie" or "donut" or "doughnut" => ChartKind.Pie,
        _ => ChartKind.Line
    };

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        TryGetProp(obj, name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool TryGetDouble(JsonElement el, out double val)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out val) && double.IsFinite(val)) return true;
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out val) && double.IsFinite(val))
            return true;
        val = 0;
        return false;
    }

    // ───────────────────────── Skia Chart Drawing ─────────────────────────

    private static void DrawPlot(SKCanvas canvas, DiagramPalette p, float w, float h, PlotSpec spec)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, spec.Title, out var contentTop);
        if (spec.Kind == ChartKind.Pie)
            DrawPieChart(canvas, p, w, h, contentTop, spec);
        else
            DrawCartesianChart(canvas, p, w, h, contentTop, spec);
    }

    private static List<(string Label, double Value, SKColor? Color)> CollectPieSlices(PlotSpec spec)
    {
        var slices = new List<(string Label, double Value, SKColor? Color)>();
        if (spec.Series.Count == 1 && spec.Series[0].Points.Count > 1)
        {
            var s = spec.Series[0];
            for (var i = 0; i < s.Points.Count; i++)
            {
                var lbl = s.Points[i].Label ?? (i < spec.Labels.Count ? spec.Labels[i] : $"Item {i + 1}");
                var val = Math.Max(0, s.Points[i].Y);
                if (val > 0) slices.Add((lbl, val, null));
            }
        }
        else
        {
            for (var i = 0; i < spec.Series.Count; i++)
            {
                var s = spec.Series[i];
                var val = Math.Max(0, s.Points.Sum(pt => Math.Max(0, pt.Y)));
                var lbl = string.IsNullOrWhiteSpace(s.Name) && i < spec.Labels.Count ? spec.Labels[i] : s.Name;
                if (val > 0) slices.Add((lbl, val, s.Color));
            }
        }
        if (slices.Count == 0) slices.Add(("Empty", 1, null));
        return slices;
    }

    private static void DrawPieChart(SKCanvas canvas, DiagramPalette p, float w, float h, float contentTop, PlotSpec spec)
    {
        var slices = CollectPieSlices(spec);
        var total = Math.Max(1e-9, slices.Sum(s => s.Value));

        var availH = h - contentTop - 20f;
        var radius = MathF.Min(availH * 0.44f, (w * 0.50f) * 0.44f);
        var cx = 36f + radius + 16f;
        var cy = contentTop + availH * 0.5f;
        var oval = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);

        var startAngle = -90f;
        for (var i = 0; i < slices.Count; i++)
        {
            var (_, val, customColor) = slices[i];
            var sweep = (float)(val / total * 360.0);
            var color = customColor ?? p.SeriesColor(i);

            using var fill = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var sep = new SKPaint { Color = p.Background, Style = SKPaintStyle.Stroke, StrokeWidth = 2.0f, IsAntialias = true };
            canvas.DrawArc(oval, startAngle, sweep, true, fill);
            canvas.DrawArc(oval, startAngle, sweep, true, sep);

            var pct = val / total * 100.0;
            if (pct >= 6.5)
            {
                var midRad = (startAngle + sweep * 0.5f) * MathF.PI / 180f;
                var lx = cx + MathF.Cos(midRad) * radius * 0.66f;
                var ly = cy + MathF.Sin(midRad) * radius * 0.66f;
                var txtColor = Luminance(color) > 155 ? new SKColor(0x0F, 0x17, 0x2A) : SKColors.White;
                SkiaDiagramRaster.DrawTextCentered(canvas, $"{pct:0.#}%", lx, ly, 11f, txtColor, bold: true);
            }
            startAngle += sweep;
        }

        // Subtle inner cutout for crisp modern donut aesthetic when >= 2 slices
        if (slices.Count >= 2)
        {
            var holeR = radius * 0.34f;
            using var holePaint = new SKPaint { Color = p.Background, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawCircle(cx, cy, holeR, holePaint);
            SkiaDiagramRaster.DrawTextCentered(canvas, FormatNum(total), cx, cy, 12f, p.Muted, bold: true);
        }

        // Right-side legend table
        var legX = cx + radius + 34f;
        var legW = MathF.Max(120f, w - legX - 20f);
        var rowH = MathF.Min(24f, MathF.Max(16f, availH / Math.Max(1, slices.Count)));
        var legStartY = contentTop + MathF.Max(8f, (availH - rowH * slices.Count) * 0.5f);

        for (var i = 0; i < slices.Count && legStartY + i * rowH < h - 14f; i++)
        {
            var (lbl, val, customColor) = slices[i];
            var color = customColor ?? p.SeriesColor(i);
            var ry = legStartY + i * rowH + rowH * 0.5f;

            using var swPaint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(legX, ry - 5f, legX + 10f, ry + 5f), 2.5f, 2.5f, swPaint);

            var pctStr = $"{FormatNum(val)} ({val / total * 100.0:0.#}%)";
            var pctW = SkiaDiagramRaster.MeasureText(pctStr, 11f, mono: true);
            var nameShown = SkiaDiagramRaster.TruncateText(lbl, MathF.Max(40f, legW - pctW - 24f), 11.5f);
            SkiaDiagramRaster.DrawTextAligned(canvas, nameShown, legX + 16f, ry, 11.5f, p.Text, SKTextAlign.Left);
            SkiaDiagramRaster.DrawTextAligned(canvas, pctStr, legX + legW, ry, 11f, p.Muted, SKTextAlign.Right, mono: true);
        }
    }

    private static void DrawCartesianChart(SKCanvas canvas, DiagramPalette p, float w, float h, float contentTop, PlotSpec spec)
    {
        var showLegend = spec.Series.Count > 1 || (spec.Series.Count == 1 && !string.IsNullOrWhiteSpace(spec.Series[0].Name) &&
                         spec.Series[0].Name != "Series 1" && spec.Series[0].Name != spec.Title);
        var legendTop = contentTop + 2f;
        var plotTop = showLegend ? contentTop + 26f : contentTop + 8f;
        var plotLeft = string.IsNullOrWhiteSpace(spec.YLabel) ? 58f : 72f;
        var plotRight = w - 22f;
        var plotBottom = string.IsNullOrWhiteSpace(spec.XLabel) ? h - 36f : h - 50f;
        var plotW = MathF.Max(40f, plotRight - plotLeft);
        var plotH = MathF.Max(40f, plotBottom - plotTop);

        if (showLegend)
            DrawHorizontalLegend(canvas, p, plotLeft, legendTop, plotW, spec.Series);

        var allPts = spec.Series.SelectMany(s => s.Points).ToList();
        var rawMinY = allPts.Min(pt => pt.Y);
        var rawMaxY = allPts.Max(pt => pt.Y);
        if (spec.Kind is ChartKind.Bar or ChartKind.Area)
        {
            rawMinY = Math.Min(0, rawMinY);
            rawMaxY = Math.Max(0, rawMaxY);
        }
        var (yMin, yMax, yStep) = ComputeNiceRange(rawMinY, rawMaxY, 5);
        var ySpan = Math.Max(1e-9, yMax - yMin);

        var numericX = spec.Kind == ChartKind.Scatter || (spec.Labels.Count == 0 && spec.Series.Any(s => s.HasExplicitX));
        double xMin = 0, xMax = 1, xStep = 1;
        var categoryCount = Math.Max(spec.Labels.Count, spec.Series.Max(s => s.Points.Count));
        if (numericX)
        {
            var rxMin = allPts.Min(pt => pt.X);
            var rxMax = allPts.Max(pt => pt.X);
            (xMin, xMax, xStep) = ComputeNiceRange(rxMin, rxMax, 6);
        }
        var xSpan = Math.Max(1e-9, xMax - xMin);

        float MapY(double y) => plotBottom - (float)((y - yMin) / ySpan) * plotH;
        float MapXNumeric(double x) => plotLeft + (float)((x - xMin) / xSpan) * plotW;
        float MapXCategory(int idx, int count) =>
            spec.Kind == ChartKind.Bar
                ? plotLeft + (idx + 0.5f) / Math.Max(1, count) * plotW
                : (count <= 1 ? plotLeft + plotW * 0.5f : plotLeft + (float)idx / (count - 1) * plotW);

        // Background plot panel
        using (var panelPaint = new SKPaint { Color = p.SurfaceAlt, Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(plotLeft, plotTop, plotRight, plotBottom), 4f, 4f, panelPaint);

        // Horizontal Y gridlines & tick labels
        using var gridPaint = new SKPaint { Color = p.Grid, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
        using var axisPaint = new SKPaint { Color = p.Border, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, IsAntialias = true };

        for (var v = yMin; v <= yMax + yStep * 0.001; v += yStep)
        {
            var py = MapY(v);
            if (py < plotTop - 2f || py > plotBottom + 2f) continue;
            canvas.DrawLine(plotLeft, py, plotRight, py, Math.Abs(v) < yStep * 1e-4 ? axisPaint : gridPaint);
            SkiaDiagramRaster.DrawTextAligned(canvas, FormatNum(v), plotLeft - 7f, py, 10.5f, p.Muted, SKTextAlign.Right, mono: true);
        }

        // X gridlines & labels
        if (numericX)
        {
            for (var v = xMin; v <= xMax + xStep * 0.001; v += xStep)
            {
                var px = MapXNumeric(v);
                if (px < plotLeft - 2f || px > plotRight + 2f) continue;
                canvas.DrawLine(px, plotTop, px, plotBottom, gridPaint);
                SkiaDiagramRaster.DrawTextAligned(canvas, FormatNum(v), px, plotBottom + 14f, 10.5f, p.Muted, SKTextAlign.Center, mono: true);
            }
        }
        else
        {
            var maxLabels = Math.Max(2, (int)(plotW / 54f));
            var labelStride = Math.Max(1, (int)Math.Ceiling((double)categoryCount / maxLabels));
            for (var i = 0; i < categoryCount; i += labelStride)
            {
                var px = MapXCategory(i, categoryCount);
                var lbl = i < spec.Labels.Count ? spec.Labels[i] : (i + 1).ToString(CultureInfo.InvariantCulture);
                var shown = SkiaDiagramRaster.TruncateText(lbl, plotW / Math.Min(categoryCount, maxLabels) - 4f, 10.5f);
                SkiaDiagramRaster.DrawTextAligned(canvas, shown, px, plotBottom + 14f, 10.5f, p.Muted, SKTextAlign.Center);
            }
        }

        // Axes frame
        canvas.DrawLine(plotLeft, plotTop, plotLeft, plotBottom, axisPaint);
        canvas.DrawLine(plotLeft, plotBottom, plotRight, plotBottom, axisPaint);

        // Series data rendering
        if (spec.Kind == ChartKind.Bar)
        {
            var groupW = plotW / Math.Max(1, categoryCount);
            var innerGroupW = groupW * 0.74f;
            var barW = MathF.Max(4f, innerGroupW / Math.Max(1, spec.Series.Count) - 2f);
            var zeroY = Math.Clamp(MapY(0), plotTop, plotBottom);
            var showBarValues = categoryCount * spec.Series.Count <= 14;

            for (var sIdx = 0; sIdx < spec.Series.Count; sIdx++)
            {
                var s = spec.Series[sIdx];
                var color = s.Color ?? p.SeriesColor(sIdx);
                using var barPaint = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };

                for (var i = 0; i < s.Points.Count; i++)
                {
                    var gx = plotLeft + i * groupW + (groupW - innerGroupW) * 0.5f;
                    var bx = gx + sIdx * (barW + 2f);
                    var by = MapY(s.Points[i].Y);
                    var top = MathF.Min(by, zeroY);
                    var bot = MathF.Max(by, zeroY);
                    var rect = new SKRect(bx, top, bx + barW, MathF.Max(top + 2f, bot));
                    canvas.DrawRoundRect(rect, 3f, 3f, barPaint);

                    if (showBarValues)
                    {
                        var vy = s.Points[i].Y >= 0 ? top - 8f : bot + 10f;
                        if (vy >= plotTop - 4f && vy <= plotBottom + 10f)
                            SkiaDiagramRaster.DrawTextCentered(canvas, FormatNum(s.Points[i].Y), rect.MidX, vy, 9.5f, p.Text, mono: true);
                    }
                }
            }
        }
        else if (spec.Kind == ChartKind.Scatter)
        {
            for (var sIdx = 0; sIdx < spec.Series.Count; sIdx++)
            {
                var s = spec.Series[sIdx];
                var color = s.Color ?? p.SeriesColor(sIdx);
                using var fill = new SKPaint { Color = DiagramPalette.WithAlpha(color, 175), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var ring = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
                foreach (var pt in s.Points)
                {
                    var px = MapXNumeric(pt.X);
                    var py = MapY(pt.Y);
                    canvas.DrawCircle(px, py, 5f, fill);
                    canvas.DrawCircle(px, py, 5f, ring);
                }
            }
        }
        else
        {
            // Line or Area
            var zeroY = Math.Clamp(MapY(0), plotTop, plotBottom);
            for (var sIdx = 0; sIdx < spec.Series.Count; sIdx++)
            {
                var s = spec.Series[sIdx];
                if (s.Points.Count == 0) continue;
                var color = s.Color ?? p.SeriesColor(sIdx);
                var coords = new SKPoint[s.Points.Count];
                for (var i = 0; i < s.Points.Count; i++)
                {
                    var px = numericX ? MapXNumeric(s.Points[i].X) : MapXCategory(i, categoryCount);
                    var py = MapY(s.Points[i].Y);
                    coords[i] = new SKPoint(px, py);
                }

                if (spec.Kind == ChartKind.Area && coords.Length >= 2)
                {
                    using var areaPath = new SKPath();
                    areaPath.MoveTo(coords[0].X, zeroY);
                    foreach (var pt in coords) areaPath.LineTo(pt);
                    areaPath.LineTo(coords[^1].X, zeroY);
                    areaPath.Close();

                    using var shader = SKShader.CreateLinearGradient(
                        new SKPoint(0, plotTop), new SKPoint(0, plotBottom),
                        [DiagramPalette.WithAlpha(color, 115), DiagramPalette.WithAlpha(color, 10)],
                        SKShaderTileMode.Clamp);
                    using var areaPaint = new SKPaint { Shader = shader, Style = SKPaintStyle.Fill, IsAntialias = true };
                    canvas.DrawPath(areaPath, areaPaint);
                }

                if (coords.Length >= 2)
                {
                    using var linePath = new SKPath();
                    linePath.MoveTo(coords[0]);
                    for (var i = 1; i < coords.Length; i++) linePath.LineTo(coords[i]);
                    using var stroke = new SKPaint
                    {
                        Color = color,
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 2.4f,
                        StrokeJoin = SKStrokeJoin.Round,
                        StrokeCap = SKStrokeCap.Round,
                        IsAntialias = true
                    };
                    canvas.DrawPath(linePath, stroke);
                }

                if (coords.Length <= 32)
                {
                    using var dotBg = new SKPaint { Color = p.Background, Style = SKPaintStyle.Fill, IsAntialias = true };
                    using var dotFg = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
                    foreach (var pt in coords)
                    {
                        canvas.DrawCircle(pt, 4.2f, dotBg);
                        canvas.DrawCircle(pt, 3.0f, dotFg);
                    }
                }
            }
        }

        // Optional axis titles
        if (!string.IsNullOrWhiteSpace(spec.XLabel))
            SkiaDiagramRaster.DrawTextCentered(canvas, spec.XLabel, plotLeft + plotW * 0.5f, h - 14f, 11f, p.Muted, bold: true);
        if (!string.IsNullOrWhiteSpace(spec.YLabel))
        {
            canvas.Save();
            canvas.RotateDegrees(-90f, 16f, plotTop + plotH * 0.5f);
            SkiaDiagramRaster.DrawTextCentered(canvas, spec.YLabel, 16f, plotTop + plotH * 0.5f, 11f, p.Muted, bold: true);
            canvas.Restore();
        }
    }

    private static void DrawHorizontalLegend(SKCanvas canvas, DiagramPalette p, float left, float top, float width, List<PlotSeries> series)
    {
        var cx = left;
        var cy = top + 9f;
        for (var i = 0; i < series.Count; i++)
        {
            var s = series[i];
            var color = s.Color ?? p.SeriesColor(i);
            var lbl = SkiaDiagramRaster.TruncateText(s.Name, 110f, 11f);
            var itemW = 16f + SkiaDiagramRaster.MeasureText(lbl, 11f) + 14f;
            if (cx + itemW > left + width && i > 0) break;

            using var sw = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(cx, cy - 4.5f, cx + 11f, cy + 4.5f), 2.5f, 2.5f, sw);
            SkiaDiagramRaster.DrawTextAligned(canvas, lbl, cx + 15f, cy, 11f, p.Text, SKTextAlign.Left);
            cx += itemW;
        }
    }

    private static (double Min, double Max, double Step) ComputeNiceRange(double min, double max, int maxTicks)
    {
        if (Math.Abs(max - min) < 1e-9)
        {
            var pad = Math.Abs(min) > 1e-6 ? Math.Abs(min) * 0.25 : 1.0;
            min -= pad;
            max += pad;
        }
        var range = NiceNum(max - min, round: false);
        var step = NiceNum(range / Math.Max(2, maxTicks - 1), round: true);
        if (step <= 0 || !double.IsFinite(step)) step = 1.0;
        var niceMin = Math.Floor(min / step) * step;
        var niceMax = Math.Ceiling(max / step) * step;
        return (niceMin, niceMax, step);
    }

    private static double NiceNum(double range, bool round)
    {
        var exp = Math.Floor(Math.Log10(Math.Max(1e-12, range)));
        var frac = range / Math.Pow(10, exp);
        double niceFrac;
        if (round)
            niceFrac = frac < 1.5 ? 1 : frac < 3 ? 2 : frac < 7 ? 5 : 10;
        else
            niceFrac = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10;
        return niceFrac * Math.Pow(10, exp);
    }

    private static string FormatNum(double v)
    {
        if (Math.Abs(v) < 1e-9) return "0";
        if (Math.Abs(v) >= 1_000_000) return (v / 1_000_000).ToString("0.#M", CultureInfo.InvariantCulture);
        if (Math.Abs(v) >= 10_000) return (v / 1_000).ToString("0.#k", CultureInfo.InvariantCulture);
        return v.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static double Luminance(SKColor c) => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
