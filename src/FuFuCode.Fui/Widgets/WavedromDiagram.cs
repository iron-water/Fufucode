using System.Globalization;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace FuFuCode.Fui;

// Pure-C# Skia WaveDrom digital timing diagram renderer for ```wavedrom fences.
// Parses standard WaveDrom JSON (plus relaxed JS object syntax with single quotes / unquoted keys)
// and renders crisp timing waveforms with clock arrows, hatched unknowns, high-Z rails, colored
// data buses with centered labels, signal groups, and tick/tock headers & footers.
internal static class WavedromDiagram
{
    private const int MaxSourceLength = 24576;
    private const int MaxLanes = 32;
    private const int MaxWaveLen = 96;

    internal sealed record WaveLane(
        string Name,
        string Wave,
        string[] Data,
        double Phase,
        double Period,
        bool IsSpacer,
        int GroupDepth,
        string? GroupName);

    internal sealed record WaveGroupSpan(string Label, int StartLane, int EndLane, int Depth);

    internal sealed record WaveHeaderFooter(string? Text, int? TickStart, int? TockStart);

    internal sealed record WaveDoc(
        List<WaveLane> Lanes,
        List<WaveGroupSpan> Groups,
        WaveHeaderFooter? Head,
        WaveHeaderFooter? Foot,
        int TotalCycles);

    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error)
    {
        raster = null;
        error = "";
        if (!TryParse(source, out var doc, out error) || doc is null)
            return false;

        try
        {
            var (lw, lh) = ComputeCanvasSize(doc);
            raster = SkiaDiagramRaster.Render(
                lw, lh, availableColumns, cell, isDark, "WAVEDROM",
                (canvas, palette, w, h) => DrawWaveDrom(canvas, palette, w, h, doc));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            raster = null;
        }

        if (raster is null)
        {
            error = "波形图位图栅格化失败";
            return false;
        }
        return true;
    }

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error)
    {
        error = "";
        if (!TryParse(source, out var doc, out error) || doc is null)
            return null;
        var (lw, lh) = ComputeCanvasSize(doc);
        return SkiaDiagramRaster.RenderPngBytes(lw, lh, isDark,
            (canvas, palette, w, h) => DrawWaveDrom(canvas, palette, w, h, doc));
    }

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 16) { error = "窗口宽度不足"; return false; }
        if (!TryParse(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Head?.Text))
            rows.Add("  ◆ " + doc.Head.Text);

        var nameW = Math.Clamp(doc.Lanes.Where(l => !l.IsSpacer).Select(l => TerminalText.Width(l.Name)).DefaultIfEmpty(4).Max(),
            4, Math.Min(16, width / 4));
        var waveBudget = Math.Max(8, width - nameW - 6);

        foreach (var lane in doc.Lanes)
        {
            if (lane.IsSpacer) { rows.Add(""); continue; }
            var sb = new StringBuilder();
            var prev = '0';
            var dataIdx = 0;
            foreach (var ch in lane.Wave)
            {
                var eff = ch == '.' ? prev : ch;
                switch (eff)
                {
                    case 'p' or 'P': sb.Append("┌┐"); break;
                    case 'n' or 'N': sb.Append("└┘"); break;
                    case '1' or 'h' or 'H' or 'u': sb.Append("▀▀"); break;
                    case '0' or 'l' or 'L' or 'd': sb.Append("▄▄"); break;
                    case 'x': sb.Append("╳╳"); break;
                    case 'z': sb.Append("──"); break;
                    case '|': sb.Append("//"); break;
                    case '=' or (>= '2' and <= '9'):
                        if (ch != '.' && dataIdx < lane.Data.Length)
                        {
                            var lbl = lane.Data[dataIdx++];
                            sb.Append('[').Append(lbl).Append(']');
                        }
                        else sb.Append("══");
                        break;
                    default: sb.Append("  "); break;
                }
                if (ch is not '.' and not '|') prev = ch;
            }
            rows.Add($"  {PadRight(TerminalText.Clip(lane.Name, nameW), nameW)} │ {TerminalText.Clip(sb.ToString(), waveBudget)}");
        }

        if (!string.IsNullOrWhiteSpace(doc.Foot?.Text))
            rows.Add("  " + doc.Foot.Text);

        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Parser (Strict & Relaxed WaveDrom JSON) ─────────────────────────

    internal static bool TryParse(string source, out WaveDoc? doc, out string error)
    {
        doc = null;
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSourceLength)
        {
            error = "WaveDrom 内容为空或超出长度限制";
            return false;
        }

        try
        {
            var normalized = NormalizeRelaxedJson(source.Trim());
            using var jdoc = JsonDocument.Parse(normalized, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = jdoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "WaveDrom 根节点必须是 JSON 对象";
                return false;
            }
            if (!TryGetProp(root, "signal", out var sigEl) || sigEl.ValueKind != JsonValueKind.Array)
            {
                error = "WaveDrom 缺少 signal 数组";
                return false;
            }

            var lanes = new List<WaveLane>();
            var groups = new List<WaveGroupSpan>();
            ParseSignalArray(sigEl, lanes, groups, depth: 0, groupName: null);

            if (lanes.Count == 0 || lanes.All(l => l.IsSpacer))
            {
                error = "WaveDrom 未解析到任何信号波形";
                return false;
            }

            var head = TryGetProp(root, "head", out var headEl) ? ParseHeaderFooter(headEl) : null;
            var foot = TryGetProp(root, "foot", out var footEl) ? ParseHeaderFooter(footEl) : null;

            var maxCycles = 1;
            foreach (var lane in lanes)
            {
                if (lane.IsSpacer || lane.Wave.Length == 0) continue;
                var span = (int)Math.Ceiling(lane.Wave.Length * lane.Period + Math.Max(0, -lane.Phase));
                if (span > maxCycles) maxCycles = span;
            }
            maxCycles = Math.Clamp(maxCycles, 1, MaxWaveLen);

            doc = new WaveDoc(lanes, groups, head, foot, maxCycles);
            return true;
        }
        catch (JsonException ex)
        {
            error = "WaveDrom JSON 解析失败：" + ex.Message;
            return false;
        }
    }

    private static void ParseSignalArray(JsonElement arr, List<WaveLane> lanes, List<WaveGroupSpan> groups,
        int depth, string? groupName)
    {
        foreach (var item in arr.EnumerateArray())
        {
            if (lanes.Count >= MaxLanes) break;

            if (item.ValueKind == JsonValueKind.Array)
            {
                // Group array: ["GroupLabel", { ... }, ...]
                var els = item.EnumerateArray().ToList();
                if (els.Count == 0) continue;
                var startIdx = lanes.Count;
                var gLabel = els[0].ValueKind == JsonValueKind.String ? (els[0].GetString() ?? "") : "";
                var offset = els[0].ValueKind == JsonValueKind.String ? 1 : 0;
                for (var k = offset; k < els.Count && lanes.Count < MaxLanes; k++)
                {
                    if (els[k].ValueKind == JsonValueKind.Array)
                    {
                        var subStart = lanes.Count;
                        ParseSignalArray(els[k], lanes, groups, depth + 1, gLabel);
                        if (lanes.Count > subStart && !string.IsNullOrWhiteSpace(gLabel))
                            groups.Add(new(gLabel, subStart, lanes.Count - 1, depth + 1));
                    }
                    else if (els[k].ValueKind == JsonValueKind.Object)
                    {
                        AddLaneObject(els[k], lanes, depth + 1, gLabel);
                    }
                }
                if (lanes.Count > startIdx && !string.IsNullOrWhiteSpace(gLabel))
                    groups.Add(new(gLabel, startIdx, lanes.Count - 1, depth));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                AddLaneObject(item, lanes, depth, groupName);
            }
        }
    }

    private static void AddLaneObject(JsonElement obj, List<WaveLane> lanes, int depth, string? groupName)
    {
        var name = TryGetString(obj, "name") ?? "";
        var wave = TryGetString(obj, "wave") ?? "";
        if (wave.Length > MaxWaveLen) wave = wave[..MaxWaveLen];

        if (name.Length == 0 && wave.Length == 0)
        {
            lanes.Add(new("", "", [], 0, 1.0, IsSpacer: true, depth, groupName));
            return;
        }

        string[] data = [];
        if (TryGetProp(obj, "data", out var dataEl))
        {
            if (dataEl.ValueKind == JsonValueKind.String)
                data = (dataEl.GetString() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            else if (dataEl.ValueKind == JsonValueKind.Array)
                data = dataEl.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "") : e.ToString())
                    .ToArray();
        }

        var phase = TryGetDouble(obj, "phase", out var ph) ? Math.Clamp(ph, -4.0, 4.0) : 0.0;
        var period = TryGetDouble(obj, "period", out var pd) && pd > 0 ? Math.Clamp(pd, 0.5, 4.0) : 1.0;

        lanes.Add(new(name, wave, data, phase, period, IsSpacer: false, depth, groupName));
    }

    private static WaveHeaderFooter? ParseHeaderFooter(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String) return new(el.GetString(), null, null);
        if (el.ValueKind != JsonValueKind.Object) return null;
        var text = TryGetString(el, "text");
        int? tick = TryGetInt(el, "tick", out var tk) ? tk : null;
        int? tock = TryGetInt(el, "tock", out var to) ? to : null;
        if (text is null && tick is null && tock is null) return null;
        return new(text, tick, tock);
    }

    // Converts relaxed WaveDrom JS object literals (single-quoted strings, unquoted identifier keys)
    // into strict JSON while preserving string contents and comments intact.
    internal static string NormalizeRelaxedJson(string input)
    {
        var sb = new StringBuilder(input.Length + 32);
        var i = 0;
        var n = input.Length;
        while (i < n)
        {
            var c = input[i];
            // Line comment //
            if (c == '/' && i + 1 < n && input[i + 1] == '/')
            {
                while (i < n && input[i] != '\n') i++;
                continue;
            }
            // Block comment /* ... */
            if (c == '/' && i + 1 < n && input[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(input[i] == '*' && input[i + 1] == '/')) i++;
                i = Math.Min(n, i + 2);
                continue;
            }
            // Double-quoted string: copy verbatim
            if (c == '"')
            {
                sb.Append(c);
                i++;
                while (i < n)
                {
                    var sc = input[i++];
                    sb.Append(sc);
                    if (sc == '\\' && i < n) sb.Append(input[i++]);
                    else if (sc == '"') break;
                }
                continue;
            }
            // Single-quoted string -> double-quoted JSON string
            if (c == '\'')
            {
                sb.Append('"');
                i++;
                while (i < n)
                {
                    var sc = input[i++];
                    if (sc == '\\' && i < n)
                    {
                        var next = input[i++];
                        if (next == '\'') sb.Append('\'');
                        else { sb.Append('\\'); sb.Append(next); }
                    }
                    else if (sc == '"') sb.Append("\\\"");
                    else if (sc == '\'') break;
                    else sb.Append(sc);
                }
                sb.Append('"');
                continue;
            }
            // Potential unquoted object key: identifier followed by optional whitespace and ':'
            if (char.IsLetter(c) || c == '_' || c == '$')
            {
                var start = i;
                while (i < n && (char.IsLetterOrDigit(input[i]) || input[i] is '_' or '$')) i++;
                var ident = input[start..i];
                var look = i;
                while (look < n && char.IsWhiteSpace(input[look])) look++;
                if (look < n && input[look] == ':')
                {
                    sb.Append('"').Append(ident).Append('"');
                }
                else
                {
                    sb.Append(ident);
                }
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement val)
    {
        if (obj.TryGetProperty(name, out val)) return true;
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { val = p.Value; return true; }
        }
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

    private static bool TryGetInt(JsonElement obj, string name, out int value)
    {
        value = 0;
        if (!TryGetProp(obj, name, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;
        return false;
    }

    // ───────────────────────── Skia Timing Renderer ─────────────────────────

    private static (int Width, int Height) ComputeCanvasSize(WaveDoc doc)
    {
        var maxNameW = doc.Lanes.Where(l => !l.IsSpacer)
            .Select(l => SkiaDiagramRaster.MeasureText(l.Name, 12f, bold: true, mono: true))
            .DefaultIfEmpty(48f).Max();
        var groupPad = doc.Groups.Count > 0 ? 30f : 0f;
        var labelColW = Math.Clamp(maxNameW + 24f + groupPad, 72f, 190f);
        var cycleW = Math.Clamp(520f / Math.Max(4, doc.TotalCycles), 28f, 64f);
        var logicalW = Math.Clamp((int)MathF.Ceiling(labelColW + doc.TotalCycles * cycleW + 28f), 420, 1160);

        const float laneH = 34f;
        const float spacerH = 14f;
        var hasTitle = !string.IsNullOrWhiteSpace(doc.Head?.Text);
        var hasTopTick = doc.Head?.TickStart is not null || doc.Head?.TockStart is not null;
        var hasBotTick = doc.Foot?.TickStart is not null || doc.Foot?.TockStart is not null;
        var hasFootText = !string.IsNullOrWhiteSpace(doc.Foot?.Text);

        var bodyH = doc.Lanes.Sum(l => l.IsSpacer ? spacerH : laneH);
        var totalH = (hasTitle ? 44f : 16f)
            + (hasTopTick ? 20f : 4f)
            + bodyH
            + (hasBotTick ? 20f : 4f)
            + (hasFootText ? 24f : 12f);

        return (logicalW, Math.Clamp((int)MathF.Ceiling(totalH), 140, 820));
    }

    private enum LevelKind { None, Low, High, Mid, Bus, Unknown }

    private static void DrawWaveDrom(SKCanvas canvas, DiagramPalette p, float w, float h, WaveDoc doc)
    {
        SkiaDiagramRaster.DrawCard(canvas, p, w, h, doc.Head?.Text, out var contentTop);

        var maxNameW = doc.Lanes.Where(l => !l.IsSpacer)
            .Select(l => SkiaDiagramRaster.MeasureText(l.Name, 12f, bold: true, mono: true))
            .DefaultIfEmpty(48f).Max();
        var groupMargin = doc.Groups.Count > 0 ? 30f : 10f;
        var waveLeft = Math.Clamp(groupMargin + maxNameW + 18f, 80f, Math.Min(200f, w * 0.32f));
        var waveRight = w - 18f;
        var cycleW = (waveRight - waveLeft) / Math.Max(1, doc.TotalCycles);

        var y = contentTop;
        var hasTopTick = doc.Head?.TickStart is not null || doc.Head?.TockStart is not null;
        if (hasTopTick)
        {
            DrawTickRow(canvas, p, waveLeft, cycleW, doc.TotalCycles, y + 8f, doc.Head!.TickStart, doc.Head.TockStart);
            y += 20f;
        }
        else
        {
            y += 4f;
        }

        const float laneH = 34f;
        const float spacerH = 14f;
        var laneTops = new float[doc.Lanes.Count];
        var laneBottoms = new float[doc.Lanes.Count];

        // Compute lane Y coordinates
        var cursorY = y;
        for (var i = 0; i < doc.Lanes.Count; i++)
        {
            laneTops[i] = cursorY;
            cursorY += doc.Lanes[i].IsSpacer ? spacerH : laneH;
            laneBottoms[i] = cursorY;
        }
        var lanesEndY = cursorY;

        // Draw alternating lane background tint
        var visibleRowIdx = 0;
        for (var i = 0; i < doc.Lanes.Count; i++)
        {
            if (doc.Lanes[i].IsSpacer) continue;
            if ((visibleRowIdx & 1) == 1)
            {
                using var stripe = new SKPaint { Color = p.SurfaceAlt, Style = SKPaintStyle.Fill };
                canvas.DrawRect(10f, laneTops[i], w - 20f, laneH, stripe);
            }
            visibleRowIdx++;
        }

        // Draw vertical dotted cycle gridlines behind waveforms
        using (var gridPaint = new SKPaint
        {
            Color = p.Grid,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            PathEffect = SKPathEffect.CreateDash([2.5f, 3.5f], 0f),
            IsAntialias = true
        })
        {
            for (var c = 0; c <= doc.TotalCycles; c++)
            {
                var gx = waveLeft + c * cycleW;
                canvas.DrawLine(gx, y, gx, lanesEndY, gridPaint);
            }
        }

        // Draw group brackets on the left
        foreach (var grp in doc.Groups)
        {
            if (grp.StartLane < 0 || grp.EndLane >= doc.Lanes.Count) continue;
            var gx = 14f + grp.Depth * 10f;
            var gy1 = laneTops[grp.StartLane] + 4f;
            var gy2 = laneBottoms[grp.EndLane] - 4f;
            using var brPaint = new SKPaint { Color = p.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            canvas.DrawLine(gx + 5f, gy1, gx, gy1, brPaint);
            canvas.DrawLine(gx, gy1, gx, gy2, brPaint);
            canvas.DrawLine(gx, gy2, gx + 5f, gy2, brPaint);

            canvas.Save();
            canvas.RotateDegrees(-90f, gx - 2f, (gy1 + gy2) * 0.5f);
            var gLbl = SkiaDiagramRaster.TruncateText(grp.Label, MathF.Max(20f, gy2 - gy1), 9.5f, bold: true);
            SkiaDiagramRaster.DrawTextCentered(canvas, gLbl, gx - 2f, (gy1 + gy2) * 0.5f - 6f, 9.5f, p.Accent, bold: true);
            canvas.Restore();
        }

        // Draw each signal lane
        for (var i = 0; i < doc.Lanes.Count; i++)
        {
            var lane = doc.Lanes[i];
            if (lane.IsSpacer) continue;

            var top = laneTops[i];
            var mid = top + laneH * 0.5f;
            var yHigh = top + 7f;
            var yLow = top + laneH - 7f;

            // Signal label (right-aligned)
            var lbl = SkiaDiagramRaster.TruncateText(lane.Name, waveLeft - groupMargin - 10f, 12f, bold: true, mono: true);
            SkiaDiagramRaster.DrawTextAligned(canvas, lbl, waveLeft - 10f, mid, 12f, p.Accent, SKTextAlign.Right, bold: true, mono: true);

            DrawLaneWave(canvas, p, lane, waveLeft, waveRight, cycleW, yHigh, mid, yLow);
        }

        // Footer tick/tock and text
        var footY = lanesEndY + 6f;
        if (doc.Foot?.TickStart is not null || doc.Foot?.TockStart is not null)
        {
            DrawTickRow(canvas, p, waveLeft, cycleW, doc.TotalCycles, footY + 6f, doc.Foot!.TickStart, doc.Foot.TockStart);
            footY += 18f;
        }
        if (!string.IsNullOrWhiteSpace(doc.Foot?.Text))
        {
            SkiaDiagramRaster.DrawTextCentered(canvas, doc.Foot.Text, w * 0.5f, MathF.Min(h - 10f, footY + 6f), 11f, p.Muted);
        }
    }

    private static void DrawTickRow(SKCanvas canvas, DiagramPalette p, float waveLeft, float cycleW,
        int totalCycles, float cy, int? tickStart, int? tockStart)
    {
        if (tickStart is { } tk)
        {
            for (var c = 0; c <= totalCycles; c++)
                SkiaDiagramRaster.DrawTextCentered(canvas, (tk + c).ToString(CultureInfo.InvariantCulture),
                    waveLeft + c * cycleW, cy, 9.5f, p.Muted, mono: true);
        }
        if (tockStart is { } to)
        {
            for (var c = 0; c < totalCycles; c++)
                SkiaDiagramRaster.DrawTextCentered(canvas, (to + c).ToString(CultureInfo.InvariantCulture),
                    waveLeft + (c + 0.5f) * cycleW, cy, 9.5f, p.Muted, mono: true);
        }
    }

    private static void DrawLaneWave(SKCanvas canvas, DiagramPalette p, WaveLane lane,
        float waveLeft, float waveRight, float cycleW, float yHigh, float yMid, float yLow)
    {
        if (string.IsNullOrEmpty(lane.Wave)) return;

        var stepW = (float)(cycleW * lane.Period);
        var startX = waveLeft - (float)(lane.Phase * stepW);
        var slope = MathF.Min(4.5f, stepW * 0.16f);

        var waveStrokeColor = p.IsDark ? new SKColor(0xE2, 0xE8, 0xF0) : new SKColor(0x0F, 0x17, 0x2A);
        var clockStrokeColor = p.IsDark ? new SKColor(0x38, 0xBD, 0xF8) : new SKColor(0x02, 0x84, 0xC7);
        var highZColor = p.IsDark ? new SKColor(0x94, 0xA3, 0xB8) : new SKColor(0x64, 0x74, 0x8B);

        using var sigPaint = new SKPaint
        {
            Color = waveStrokeColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.9f,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        using var clkPaint = new SKPaint
        {
            Color = clockStrokeColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.9f,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };
        using var weakPaint = new SKPaint
        {
            Color = highZColor,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f,
            PathEffect = SKPathEffect.CreateDash([4f, 3f], 0f),
            IsAntialias = true
        };

        canvas.Save();
        canvas.ClipRect(new SKRect(waveLeft - 2f, yHigh - 6f, waveRight + 2f, yLow + 6f));

        // Group contiguous multi-cycle segments (for data buses, x, z, levels, clocks)
        var wave = lane.Wave;
        var prevLevel = LevelKind.None;
        var lastEffective = '\0';
        var dataIdx = 0;

        for (var idx = 0; idx < wave.Length;)
        {
            var rawCh = wave[idx];
            var x0 = startX + idx * stepW;

            if (rawCh == '|')
            {
                // Draw gap break over this cycle while maintaining previous line underneath
                var gx = x0 + stepW * 0.5f;
                if (prevLevel == LevelKind.High) canvas.DrawLine(x0, yHigh, x0 + stepW, yHigh, sigPaint);
                else if (prevLevel == LevelKind.Low) canvas.DrawLine(x0, yLow, x0 + stepW, yLow, sigPaint);
                else if (prevLevel == LevelKind.Mid) canvas.DrawLine(x0, yMid, x0 + stepW, yMid, sigPaint);
                DrawGapBreak(canvas, p, gx, yHigh - 2f, yLow + 2f);
                idx++;
                continue;
            }

            // Determine run length of trailing '.' characters
            var ch = rawCh == '.' ? lastEffective : rawCh;
            if (ch == '\0') { idx++; continue; }

            // Clock pulses repeat individually per '.' cycle
            if (ch is 'p' or 'P' or 'n' or 'N')
            {
                var pos = ch is 'p' or 'P';
                var arrow = ch is 'P' or 'N';
                var xHalf = x0 + stepW * 0.5f;
                var x1 = x0 + stepW;

                if (pos)
                {
                    if (prevLevel is LevelKind.Low or LevelKind.None)
                        canvas.DrawLine(x0, yLow, x0, yHigh, clkPaint);
                    else if (prevLevel == LevelKind.Mid)
                        canvas.DrawLine(x0, yMid, x0, yHigh, clkPaint);
                    canvas.DrawLine(x0, yHigh, xHalf, yHigh, clkPaint);
                    canvas.DrawLine(xHalf, yHigh, xHalf, yLow, clkPaint);
                    canvas.DrawLine(xHalf, yLow, x1, yLow, clkPaint);
                    if (arrow)
                        SkiaDiagramRaster.DrawArrowHead(canvas, new SKPoint(x0, yMid - 2f), -MathF.PI * 0.5f, 6.5f, clockStrokeColor);
                    prevLevel = LevelKind.Low;
                }
                else
                {
                    if (prevLevel is LevelKind.High or LevelKind.None)
                        canvas.DrawLine(x0, yHigh, x0, yLow, clkPaint);
                    else if (prevLevel == LevelKind.Mid)
                        canvas.DrawLine(x0, yMid, x0, yLow, clkPaint);
                    canvas.DrawLine(x0, yLow, xHalf, yLow, clkPaint);
                    canvas.DrawLine(xHalf, yLow, xHalf, yHigh, clkPaint);
                    canvas.DrawLine(xHalf, yHigh, x1, yHigh, clkPaint);
                    if (arrow)
                        SkiaDiagramRaster.DrawArrowHead(canvas, new SKPoint(x0, yMid + 2f), MathF.PI * 0.5f, 6.5f, clockStrokeColor);
                    prevLevel = LevelKind.High;
                }
                lastEffective = ch;
                idx++;
                continue;
            }

            // Non-clock states merge consecutive '.' into a single span for smooth bus/hatch rendering
            var runEnd = idx + 1;
            while (runEnd < wave.Length && wave[runEnd] == '.') runEnd++;
            var x1Span = startX + runEnd * stepW;

            if (ch is '0' or 'l' or 'L' or 'd')
            {
                DrawLevelTransition(canvas, sigPaint, prevLevel, LevelKind.Low, x0, slope, yHigh, yMid, yLow,
                    arrowDown: ch == 'L', arrowUp: false, waveStrokeColor);
                var startLineX = prevLevel is LevelKind.High or LevelKind.Mid or LevelKind.Bus or LevelKind.Unknown
                    ? x0 + (prevLevel is LevelKind.Bus or LevelKind.Unknown ? slope * 0.5f : slope) : x0;
                canvas.DrawLine(startLineX, yLow, x1Span, yLow, ch == 'd' ? weakPaint : sigPaint);
                prevLevel = LevelKind.Low;
            }
            else if (ch is '1' or 'h' or 'H' or 'u')
            {
                DrawLevelTransition(canvas, sigPaint, prevLevel, LevelKind.High, x0, slope, yHigh, yMid, yLow,
                    arrowDown: false, arrowUp: ch == 'H', waveStrokeColor);
                var startLineX = prevLevel is LevelKind.Low or LevelKind.Mid or LevelKind.Bus or LevelKind.Unknown
                    ? x0 + (prevLevel is LevelKind.Bus or LevelKind.Unknown ? slope * 0.5f : slope) : x0;
                canvas.DrawLine(startLineX, yHigh, x1Span, yHigh, ch == 'u' ? weakPaint : sigPaint);
                prevLevel = LevelKind.High;
            }
            else if (ch == 'z')
            {
                DrawLevelTransition(canvas, sigPaint, prevLevel, LevelKind.Mid, x0, slope, yHigh, yMid, yLow,
                    arrowDown: false, arrowUp: false, waveStrokeColor);
                using var zPaint = new SKPaint { Color = highZColor, Style = SKPaintStyle.Stroke, StrokeWidth = 1.9f, IsAntialias = true };
                var startLineX = prevLevel is LevelKind.High or LevelKind.Low ? x0 + slope : x0;
                canvas.DrawLine(startLineX, yMid, x1Span, yMid, zPaint);
                prevLevel = LevelKind.Mid;
            }
            else if (ch == 'x')
            {
                DrawUnknownBlock(canvas, p, x0, x1Span, yHigh, yMid, yLow, slope, prevLevel != LevelKind.None, sigPaint);
                prevLevel = LevelKind.Unknown;
            }
            else if (ch == '=' || (ch >= '2' && ch <= '9'))
            {
                var busColor = GetBusColor(p, ch);
                var label = dataIdx < lane.Data.Length ? lane.Data[dataIdx++] : "";
                var hasNext = runEnd < wave.Length;
                DrawDataBusBlock(canvas, p, busColor, x0, x1Span, yHigh, yMid, yLow, slope,
                    chamferLeft: prevLevel != LevelKind.None, chamferRight: hasNext, label);
                prevLevel = LevelKind.Bus;
            }

            lastEffective = ch;
            idx = runEnd;
        }

        canvas.Restore();
    }

    private static void DrawLevelTransition(SKCanvas canvas, SKPaint paint, LevelKind from, LevelKind to,
        float x0, float slope, float yHigh, float yMid, float yLow, bool arrowDown, bool arrowUp, SKColor arrowColor)
    {
        if (from == LevelKind.None || from == to) return;
        var yTo = to == LevelKind.High ? yHigh : to == LevelKind.Low ? yLow : yMid;
        if (from is LevelKind.Bus or LevelKind.Unknown)
        {
            if (to != LevelKind.Mid)
                canvas.DrawLine(x0, yMid, x0 + slope * 0.5f, yTo, paint);
        }
        else
        {
            var yFrom = from == LevelKind.High ? yHigh : from == LevelKind.Low ? yLow : yMid;
            canvas.DrawLine(x0, yFrom, x0 + slope, yTo, paint);
            if (arrowUp && yFrom > yTo)
                SkiaDiagramRaster.DrawArrowHead(canvas, new SKPoint(x0 + slope * 0.5f, yMid - 1f), -MathF.PI * 0.5f, 6f, arrowColor);
            if (arrowDown && yFrom < yTo)
                SkiaDiagramRaster.DrawArrowHead(canvas, new SKPoint(x0 + slope * 0.5f, yMid + 1f), MathF.PI * 0.5f, 6f, arrowColor);
        }
    }

    private static void DrawUnknownBlock(SKCanvas canvas, DiagramPalette p, float x0, float x1,
        float yHigh, float yMid, float yLow, float slope, bool chamferLeft, SKPaint borderPaint)
    {
        using var poly = BuildBusPath(x0, x1, yHigh, yMid, yLow, slope, chamferLeft, chamferRight: true);
        var fillCol = p.IsDark ? new SKColor(0x33, 0x41, 0x55, 165) : new SKColor(0xCB, 0xD5, 0xE1, 180);
        using var fill = new SKPaint { Color = fillCol, Style = SKPaintStyle.Fill, IsAntialias = true };
        canvas.DrawPath(poly, fill);

        // Diagonal cross-hatching clipped to the polygon
        canvas.Save();
        canvas.ClipPath(poly);
        using var hatch = new SKPaint
        {
            Color = p.IsDark ? new SKColor(0x94, 0xA3, 0xB8, 175) : new SKColor(0x47, 0x55, 0x69, 150),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.15f,
            IsAntialias = true
        };
        var h = yLow - yHigh;
        for (var hx = x0 - h; hx < x1 + h; hx += 6.5f)
            canvas.DrawLine(hx, yLow + 1f, hx + h, yHigh - 1f, hatch);
        canvas.Restore();

        canvas.DrawPath(poly, borderPaint);
    }

    private static void DrawDataBusBlock(SKCanvas canvas, DiagramPalette p, SKColor accent,
        float x0, float x1, float yHigh, float yMid, float yLow, float slope,
        bool chamferLeft, bool chamferRight, string label)
    {
        using var poly = BuildBusPath(x0, x1, yHigh, yMid, yLow, slope, chamferLeft, chamferRight);
        var fillCol = DiagramPalette.Blend(accent, p.Surface, p.IsDark ? 0.34f : 0.22f);
        using var fill = new SKPaint { Color = fillCol, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var border = new SKPaint
        {
            Color = accent,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.8f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        canvas.DrawPath(poly, fill);
        canvas.DrawPath(poly, border);

        if (!string.IsNullOrWhiteSpace(label))
        {
            var avail = MathF.Max(8f, (x1 - x0) - slope * 2.2f);
            var shown = SkiaDiagramRaster.TruncateText(label, avail, 11f, bold: true, mono: true);
            SkiaDiagramRaster.DrawTextCentered(canvas, shown, (x0 + x1) * 0.5f, yMid, 11f, p.Text, bold: true, mono: true);
        }
    }

    private static SKPath BuildBusPath(float x0, float x1, float yHigh, float yMid, float yLow,
        float slope, bool chamferLeft, bool chamferRight)
    {
        var s = MathF.Min(slope, MathF.Max(1f, (x1 - x0) * 0.28f));
        var path = new SKPath();
        if (chamferLeft)
        {
            path.MoveTo(x0, yMid);
            path.LineTo(x0 + s, yHigh);
        }
        else
        {
            path.MoveTo(x0, yHigh);
        }

        if (chamferRight)
        {
            path.LineTo(x1 - s, yHigh);
            path.LineTo(x1, yMid);
            path.LineTo(x1 - s, yLow);
        }
        else
        {
            path.LineTo(x1, yHigh);
            path.LineTo(x1, yLow);
        }

        if (chamferLeft)
        {
            path.LineTo(x0 + s, yLow);
            path.Close();
        }
        else
        {
            path.LineTo(x0, yLow);
            path.Close();
        }
        return path;
    }

    private static void DrawGapBreak(SKCanvas canvas, DiagramPalette p, float cx, float top, float bottom)
    {
        using var bgErase = new SKPaint { Color = p.Background, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var bgPath = new SKPath();
        bgPath.MoveTo(cx - 3f, top);
        bgPath.LineTo(cx + 3f, top);
        bgPath.LineTo(cx + 1f, bottom);
        bgPath.LineTo(cx - 5f, bottom);
        bgPath.Close();
        canvas.DrawPath(bgPath, bgErase);

        using var stroke = new SKPaint { Color = p.Warning, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        canvas.DrawLine(cx - 2f, top, cx - 5f, bottom, stroke);
        canvas.DrawLine(cx + 3f, top, cx, bottom, stroke);
    }

    private static SKColor GetBusColor(DiagramPalette p, char code) => code switch
    {
        '=' => p.SeriesColor(0), // Sky cyan
        '2' => p.SeriesColor(2), // Amber
        '3' => p.SeriesColor(3), // Rose
        '4' => p.SeriesColor(7), // Blue
        '5' => p.SeriesColor(1), // Emerald
        '6' => p.SeriesColor(4), // Violet
        '7' => p.SeriesColor(5), // Orange
        '8' => p.SeriesColor(6), // Teal
        '9' => p.Accent,
        _ => p.SeriesColor(0)
    };

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
