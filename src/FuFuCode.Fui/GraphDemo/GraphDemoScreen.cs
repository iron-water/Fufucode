using System.Text;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// 一格一字元的畫面緩衝。寬字元（CJK / emoji）在起始格寫入字串，
/// 後續格寫 <see cref="Continuation"/>，因此框線與表格不會被半個字元推歪。
/// </summary>
internal sealed class CellGrid(int cols, int rows)
{
    internal const string Continuation = "\0";
    internal const string Blank = " ";

    internal int Cols { get; } = Math.Max(1, cols);
    internal int Rows { get; } = Math.Max(1, rows);
    internal string[] Glyphs { get; } = Create(Math.Max(1, cols) * Math.Max(1, rows));
    internal short[] Inks { get; } = new short[Math.Max(1, cols) * Math.Max(1, rows)];

    private static string[] Create(int cells)
    {
        var glyphs = new string[cells];
        Array.Fill(glyphs, Blank);
        return glyphs;
    }

    internal void Fill(Ink ink = Ink.Plain)
    {
        Array.Fill(Glyphs, Blank);
        Array.Fill(Inks, (short)ink);
    }

    internal bool Inside(int x, int y) => x >= 0 && y >= 0 && x < Cols && y < Rows;

    internal void Set(int x, int y, string glyph, Ink ink)
    {
        if (!Inside(x, y)) return;
        var index = y * Cols + x;
        Glyphs[index] = glyph;
        Inks[index] = (short)ink;
    }

    internal void Put(int x, int y, char glyph, Ink ink) => Set(x, y, glyph.ToString(), ink);

    /// <summary>寫入一段文字（不自動換行），回傳實際佔用的格數。超出 <paramref name="maxCols"/> 時以省略號收尾。</summary>
    internal int Text(int x, int y, string text, int maxCols, Ink ink)
    {
        if (maxCols <= 0 || y < 0 || y >= Rows || text.Length == 0) return 0;
        var clipped = TerminalText.Width(text) > maxCols ? TerminalText.Clip(text, maxCols) : text;
        var span = clipped.AsSpan();
        var column = 0;
        while (span.Length > 0)
        {
            var length = TerminalText.NextGlyph(span, out var width);
            var glyph = span[..length].ToString();
            if (column + width > maxCols) break;
            var targetX = x + column;
            if (width == 2)
            {
                // 兩格寬字元必須兩格都在畫面內，否則整格留白，避免半個豆腐。
                if (!Inside(targetX, y) || !Inside(targetX + 1, y)) break;
                Set(targetX + 1, y, Continuation, ink);
            }
            Set(targetX, y, glyph, ink);
            column += width;
            span = span[length..];
        }
        return column;
    }

    /// <summary>用空白填滿一段格子（清背景），寬字元的殘留格會被覆蓋。</summary>
    internal void Clear(CellRect rect, Ink ink = Ink.Plain)
    {
        for (var y = rect.Y; y < rect.Bottom; y++)
            for (var x = rect.X; x < rect.Right; x++) Set(x, y, Blank, ink);
    }

    internal void Horizontal(int x, int y, int cols, char glyph, Ink ink)
    {
        for (var i = 0; i < cols; i++) Put(x + i, y, glyph, ink);
    }

    internal void Vertical(int x, int y, int rows, char glyph, Ink ink)
    {
        for (var i = 0; i < rows; i++) Put(x, y + i, glyph, ink);
    }

    /// <summary>
    /// 圓角框。標題嵌在上邊線內（<c>╭─ 名稱 ──╮</c>），這是終端省一列又保持「標題列」語義的通行做法。
    /// </summary>
    internal void Box(CellRect rect, Ink borderInk, string? title = null, Ink titleInk = Ink.Plain, bool dashed = false)
    {
        if (rect.Cols < 2 || rect.Rows < 2) return;
        var horizontal = dashed ? '┄' : '─';
        var vertical = dashed ? '┆' : '│';
        var (topLeft, topRight, bottomLeft, bottomRight) = dashed
            ? ('┌', '┐', '└', '┘')
            : ('╭', '╮', '╰', '╯');
        Put(rect.X, rect.Y, topLeft, borderInk);
        Put(rect.Right - 1, rect.Y, topRight, borderInk);
        Put(rect.X, rect.Bottom - 1, bottomLeft, borderInk);
        Put(rect.Right - 1, rect.Bottom - 1, bottomRight, borderInk);
        Horizontal(rect.X + 1, rect.Y, rect.Cols - 2, horizontal, borderInk);
        Horizontal(rect.X + 1, rect.Bottom - 1, rect.Cols - 2, horizontal, borderInk);
        Vertical(rect.X, rect.Y + 1, rect.Rows - 2, vertical, borderInk);
        Vertical(rect.Right - 1, rect.Y + 1, rect.Rows - 2, vertical, borderInk);
        if (string.IsNullOrEmpty(title) || rect.Cols < 8) return;
        var room = rect.Cols - 6;
        var label = TerminalText.Width(title) > room ? TerminalText.Clip(title, room) : title;
        Put(rect.X + 1, rect.Y, horizontal, borderInk);
        Text(rect.X + 2, rect.Y, " " + label + " ", room + 2, titleInk);
    }

    internal string Row(int row)
    {
        if (row < 0 || row >= Rows) return "";
        var builder = new StringBuilder(Cols);
        for (var x = 0; x < Cols; x++)
        {
            var glyph = Glyphs[row * Cols + x];
            if (glyph == Continuation) continue;
            builder.Append(glyph);
        }
        return builder.ToString();
    }

    internal CellGrid Clone()
    {
        var copy = new CellGrid(Cols, Rows);
        Array.Copy(Glyphs, copy.Glyphs, Glyphs.Length);
        Array.Copy(Inks, copy.Inks, Inks.Length);
        return copy;
    }
}

internal readonly record struct DemoFrameStats(int Bytes, int ChangedCells, int Runs, long DiffTicks)
{
    internal double DiffMs => DiffTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}

/// <summary>
/// 差量柵格化：只輸出「與上一幀不同」的連續區段，並附上絕對游標定位。
/// 這是終端上避免閃爍與殘影的關鍵——不做整屏擦除，也不重畫未變動的格子。
/// </summary>
internal static class DemoRaster
{
    internal static string FullClear(TuiTheme theme) => "\x1b[2J\x1b[H" + (theme.StylingEnabled ? theme.Reset : "");

    internal static string Diff(CellGrid? previous, CellGrid next, TuiTheme theme, out DemoFrameStats stats)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var paint = new StringBuilder(8192);
        var reset = theme.Reset;

        var full = previous is null || previous.Cols != next.Cols || previous.Rows != next.Rows;
        if (full) paint.Append("\x1b[2J");
        var changed = 0;
        var runs = 0;
        for (var y = 0; y < next.Rows; y++)
        {
            var start = -1;
            for (var x = 0; x <= next.Cols; x++)
            {
                var differs = x < next.Cols && (full || Differs(previous!, next, y * next.Cols + x));
                if (differs && start < 0) start = x;
                if (differs || start < 0) continue;
                // [start, x) 是連續變動區段。
                changed += x - start;
                runs++;
                paint.Append("\x1b[").Append(y + 1).Append(';').Append(start + 1).Append('H');
                var active = "";
                for (var cellX = start; cellX < x; cellX++)
                {
                    var index = y * next.Cols + cellX;
                    var glyph = next.Glyphs[index];
                    if (glyph == CellGrid.Continuation) continue;
                    var style = theme.Style((Ink)next.Inks[index]);
                    if (!string.Equals(style, active, StringComparison.Ordinal))
                    {
                        if (active.Length > 0) paint.Append(reset);
                        if (style.Length > 0) paint.Append(style);
                        active = style;
                    }
                    paint.Append(glyph);
                }
                if (active.Length > 0) paint.Append(reset);
                start = -1;
            }
        }
        stopwatch.Stop();
        var bytes = paint.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(paint.ToString());
        stats = new DemoFrameStats(bytes, changed, runs, stopwatch.ElapsedTicks);
        return paint.ToString();
    }

    private static bool Differs(CellGrid previous, CellGrid next, int index) =>
        previous.Inks[index] != next.Inks[index] ||
        !string.Equals(previous.Glyphs[index], next.Glyphs[index], StringComparison.Ordinal);

    /// <summary>把畫面輸出成純文字（截圖用）。寬字元的續格被略過，行尾空白保留以維持框線右緣。</summary>
    internal static string ToText(CellGrid grid)
    {
        var builder = new StringBuilder();
        for (var y = 0; y < grid.Rows; y++) builder.Append(grid.Row(y)).Append('\n');
        return builder.ToString();
    }
}
