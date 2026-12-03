using System.Buffers;
using System.Globalization;
using System.Text;

namespace Fufucode.Fui;

internal readonly record struct MarkdownImageRef(
    string Alt,
    string Target,
    int Start,
    int Length,
    bool KeepText = false,
    int? WidthPx = null,
    int? HeightPx = null);

// Extracts Markdown ![alt](target), single-line <img src="...">, image:/图片： shorthand,
// and bare local/remote image paths & URLs outside inline code spans.
internal static class MarkdownImages
{
    private static readonly string[] ImageExtensions =
    [
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico", ".svg",
        ".tif", ".tiff", ".qoi", ".tga", ".avif", ".heic", ".jxl"
    ];

    private static readonly SearchValues<string> ImageMarkers = SearchValues.Create(
        [
            "![", "<img", "image:", "图片：", "data:image/",
            ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".ico", ".svg",
            ".tif", ".tiff", ".qoi", ".tga", ".avif", ".heic", ".jxl"
        ],
        StringComparison.OrdinalIgnoreCase);

    internal static bool MayContainImage(string text) =>
        !string.IsNullOrEmpty(text) && text.AsSpan().ContainsAny(ImageMarkers);

    internal static bool MayContainDataUri(string text) =>
        text.Contains("data:image/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsRemoteUrl(string target) =>
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith("//", StringComparison.Ordinal);

    internal static bool IsDataUri(string target) =>
        target.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);

    internal static List<MarkdownImageRef> Extract(string line)
    {
        var refs = new List<MarkdownImageRef>();
        if (TryParseSimpleImage(line, out var simple))
        {
            refs.Add(simple);
            return refs;
        }
        var code = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '`')
            {
                var size = 1;
                while (i + size < line.Length && line[i + size] == '`') size++;
                if (code == 0) code = size;
                else if (size == code) code = 0;
                i += size - 1;
                continue;
            }
            if (code != 0 || Escaped(line, i)) continue;

            if (line[i] == '!' && i + 1 < line.Length && line[i + 1] == '[' &&
                TryParseMarkdownImage(line, i, out var md))
            {
                refs.Add(md);
                i = md.Start + md.Length - 1;
                continue;
            }
            if (line[i] == '<' && TryParseHtmlImage(line, i, out var html))
            {
                refs.Add(html);
                i = html.Start + html.Length - 1;
                continue;
            }
            if ((i == 0 || char.IsWhiteSpace(line[i - 1]) || line[i - 1] is '(' or '[' or '"' or '\'' or '：' or ':') &&
                TryParseBareImageToken(line, i, out var bare))
            {
                refs.Add(bare);
                i = bare.Start + bare.Length - 1;
            }
        }
        return refs;
    }

    private static bool TryParseBareImageToken(string line, int start, out MarkdownImageRef result)
    {
        result = default;
        if (start >= line.Length) return false;
        var quoted = line[start] is '"' or '\'';
        var end = start;
        if (quoted)
        {
            var q = line[start];
            end = start + 1;
            while (end < line.Length && line[end] != q && line[end] != '\n') end++;
            if (end >= line.Length || line[end] != q) return false;
            end++;
        }
        else
        {
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not ('`' or '<' or '>'))
                end++;
        }

        var token = line[start..end];
        var raw = quoted ? token[1..^1] : token.TrimEnd(',', ';', '。', '，', ')', ']', '!', '?');
        if (raw.Length < 5) return false;
        // Skip Markdown links handled elsewhere unless the target itself is an image URL/path.
        if (raw.StartsWith("![", StringComparison.Ordinal) || raw.StartsWith("[", StringComparison.Ordinal))
            return false;
        var pathOnly = raw;
        var qIdx = pathOnly.IndexOfAny(['?', '#']);
        if (qIdx >= 0) pathOnly = pathOnly[..qIdx];
        if (!HasImageExtension(pathOnly)) return false;

        var looksLikePathOrUrl =
            IsRemoteUrl(raw) ||
            raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("~/", StringComparison.Ordinal) ||
            raw.StartsWith("~\\", StringComparison.Ordinal) ||
            raw.Contains('/') ||
            raw.Contains('\\') ||
            (raw.Length >= 3 && char.IsAsciiLetter(raw[0]) && raw[1] == ':');
        if (!looksLikePathOrUrl) return false;

        result = new(Path.GetFileName(pathOnly), raw, start, quoted ? end - start : raw.Length, KeepText: true);
        return true;
    }

    private static bool HasImageExtension(string path)
    {
        foreach (var ext in ImageExtensions)
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool TryParseSimpleImage(string line, out MarkdownImageRef result)
    {
        result = default;
        var trimmed = line.TrimStart();
        var prefixLength = trimmed.StartsWith("image:", StringComparison.OrdinalIgnoreCase) ? 6 :
            trimmed.StartsWith("图片：", StringComparison.Ordinal) ? 3 : 0;
        if (prefixLength == 0) return false;
        var target = trimmed[prefixLength..].Trim().Trim('<', '>');
        if (target.Length == 0) return false;
        result = new("图片", target, line.Length - trimmed.Length, trimmed.Length);
        return true;
    }

    internal static string CollapseDataUris(string line)
    {
        if (!MayContainDataUri(line)) return line;
        var refs = Extract(line);
        var current = line;
        if (refs.Count != 0)
        {
            StringBuilder? sb = null;
            var copied = 0;
            foreach (var item in refs)
            {
                if (!IsDataUri(item.Target)) continue;
                sb ??= new(line.Length);
                sb.Append(line, copied, item.Start - copied).Append(FormatFallback(item));
                copied = item.Start + item.Length;
            }
            if (sb is not null) current = sb.Append(line, copied, line.Length - copied).ToString();
        }
        return CollapseIncompleteDataUri(current);
    }

    // While an AI reply streams a large inline data:image/... URI, hide the unfinished base64 tail
    // outside inline code spans instead of flooding the terminal with raw base64 text.
    internal static string CollapseIncompleteDataUri(string line)
    {
        if (!MayContainDataUri(line)) return line;
        var code = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '`')
            {
                var size = 1;
                while (i + size < line.Length && line[i + size] == '`') size++;
                if (code == 0) code = size;
                else if (size == code) code = 0;
                i += size - 1;
                continue;
            }
            if (code != 0 || Escaped(line, i)) continue;

            if (line[i] == '!' && i + 1 < line.Length && line[i + 1] == '[')
            {
                var closeBracket = FindClosingBracket(line, i + 1);
                if (closeBracket > 0 && closeBracket + 1 < line.Length && line[closeBracket + 1] == '(')
                {
                    var dest = closeBracket + 2;
                    while (dest < line.Length && char.IsWhiteSpace(line[dest])) dest++;
                    if (dest < line.Length && line[dest] == '<') dest++;
                    if (line.AsSpan(dest).StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) &&
                        !TryParseMarkdownImage(line, i, out _))
                    {
                        var mime = ExtractDataUriMime(line[dest..]);
                        return line[..i] + $"[图片加载中：{mime}…]";
                    }
                }
            }
            else if (line[i] == '<' && i + 5 <= line.Length &&
                line.AsSpan(i, 4).Equals("<img", StringComparison.OrdinalIgnoreCase) &&
                line[i + 4] is ' ' or '\t' &&
                line.AsSpan(i).IndexOf("data:image/", StringComparison.OrdinalIgnoreCase) >= 0 &&
                !TryParseHtmlImage(line, i, out _))
            {
                var idx = line.IndexOf("data:image/", i, StringComparison.OrdinalIgnoreCase);
                var mime = idx >= 0 ? ExtractDataUriMime(line[idx..]) : "image";
                return line[..i] + $"[图片加载中：{mime}…]";
            }
        }
        return line;
    }

    internal static string FormatFallback(MarkdownImageRef item)
    {
        var alt = item.Alt.Trim();
        if (IsDataUri(item.Target))
        {
            var mime = ExtractDataUriMime(item.Target);
            return alt.Length > 0 ? $"[图片：{alt} ({mime})]" : $"[图片：{mime}]";
        }
        if (IsRemoteUrl(item.Target))
            return alt.Length > 0 ? $"[外链图片：{alt} ({item.Target})]" : $"[外链图片：{item.Target}]";
        return alt.Length > 0 ? $"[图片：{alt} ({item.Target})]" : $"[图片：{item.Target}]";
    }

    internal static bool TryDecodeDataUri(string target, out string mimeType, out byte[] bytes)
    {
        mimeType = "";
        bytes = [];
        if (!IsDataUri(target)) return false;
        var comma = target.IndexOf(',');
        if (comma < 12 || comma + 1 >= target.Length) return false;

        var header = target[5..comma];
        var parts = header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !parts[0].StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return false;
        mimeType = parts[0].ToLowerInvariant();
        var isBase64 = parts.Skip(1).Any(p => p.Equals("base64", StringComparison.OrdinalIgnoreCase));
        var payload = target[(comma + 1)..];

        if (isBase64)
        {
            var maxBase64 = (long)ProjectFiles.MaxAttachmentBytes * 4 / 3 + 256;
            if (payload.Length > maxBase64) return false;
            var clean = payload.Contains('%') ? SafeUnescape(payload) : payload;
            if (clean is null) return false;
            // Strip ASCII whitespace inside base64 payloads.
            if (clean.IndexOfAny([' ', '\t', '\r', '\n']) >= 0)
            {
                var sb = new StringBuilder(clean.Length);
                foreach (var ch in clean)
                    if (ch is not (' ' or '\t' or '\r' or '\n')) sb.Append(ch);
                clean = sb.ToString();
            }
            try
            {
                var decoded = Convert.FromBase64String(clean);
                if (decoded.Length == 0 || decoded.Length > ProjectFiles.MaxAttachmentBytes) return false;
                bytes = decoded;
                return true;
            }
            catch (FormatException) { return false; }
        }

        if (mimeType == "image/svg+xml")
        {
            if (payload.Length > ProjectFiles.MaxAttachmentBytes * 3) return false;
            var text = payload.Contains('%') ? SafeUnescape(payload) : payload;
            if (text is null) return false;
            var utf8 = Encoding.UTF8.GetBytes(text);
            if (utf8.Length == 0 || utf8.Length > ProjectFiles.MaxAttachmentBytes) return false;
            bytes = utf8;
            return true;
        }
        return false;
    }

    private static string ExtractDataUriMime(string target)
    {
        var end = target.IndexOfAny([';', ',']);
        return end > 5 ? target[5..end].ToLowerInvariant() : "data:image";
    }

    private static string? SafeUnescape(string text)
    {
        try { return Uri.UnescapeDataString(text); }
        catch (UriFormatException) { return null; }
    }

    private static bool TryParseMarkdownImage(string line, int start, out MarkdownImageRef result)
    {
        result = default;
        var closeBracket = FindClosingBracket(line, start + 1);
        if (closeBracket < 0 || closeBracket + 1 >= line.Length || line[closeBracket + 1] != '(') return false;

        var destStart = closeBracket + 2;
        while (destStart < line.Length && char.IsWhiteSpace(line[destStart])) destStart++;
        if (destStart >= line.Length) return false;

        string target;
        int closeParen;
        int? destWidth = null;
        int? destHeight = null;
        if (line[destStart] == '<')
        {
            var angleEnd = line.IndexOf('>', destStart + 1);
            if (angleEnd < 0) return false;
            target = line[(destStart + 1)..angleEnd].Trim();
            if (!TryParseParenTrailer(line, angleEnd + 1, out closeParen, out destWidth, out destHeight))
                return false;
        }
        else
        {
            var depth = 0;
            var pos = destStart;
            var targetEnd = -1;
            while (pos < line.Length)
            {
                var ch = line[pos];
                if (ch == '\\' && pos + 1 < line.Length) { pos += 2; continue; }
                if (ch == '(') { depth++; pos++; continue; }
                if (ch == ')')
                {
                    if (depth == 0) { targetEnd = pos; break; }
                    depth--;
                    pos++;
                    continue;
                }
                if (char.IsWhiteSpace(ch) && depth == 0) { targetEnd = pos; break; }
                pos++;
            }
            if (targetEnd <= destStart) return false;
            target = line[destStart..targetEnd];
            if (targetEnd < line.Length && line[targetEnd] == ')')
            {
                closeParen = targetEnd;
            }
            else if (!TryParseParenTrailer(line, targetEnd, out closeParen, out destWidth, out destHeight))
            {
                return false;
            }
        }

        if (target.Length == 0) return false;
        var rawAlt = line[(start + 2)..closeBracket];
        var alt = ExtractAltSizeDirective(rawAlt, out var altWidth, out var altHeight);
        result = new(alt, target, start, closeParen - start + 1,
            WidthPx: destWidth ?? altWidth, HeightPx: destHeight ?? altHeight);
        return true;
    }

    private static string ExtractAltSizeDirective(string rawAlt, out int? widthPx, out int? heightPx)
    {
        widthPx = null;
        heightPx = null;
        var trimmed = rawAlt.AsSpan().TrimEnd();
        if (trimmed.Length < 3) return rawAlt;
        // Scan backward to the start of the last whitespace-delimited token.
        var tokenStart = trimmed.Length;
        while (tokenStart > 0 && !char.IsWhiteSpace(trimmed[tokenStart - 1])) tokenStart--;
        var token = trimmed[tokenStart..];
        if (!TryParseSizeDirective(token, out widthPx, out heightPx)) return rawAlt;
        return trimmed[..tokenStart].TrimEnd().ToString();
    }

    internal static bool TryParseSizeDirective(ReadOnlySpan<char> token, out int? widthPx, out int? heightPx)
    {
        widthPx = null;
        heightPx = null;
        if (token.Length < 3 || token[0] != '=') return false;
        var spec = token[1..];
        var sep = spec.IndexOfAny('x', 'X', '×');
        if (sep < 0) return false;
        var wSpan = spec[..sep];
        var hSpan = spec[(sep + 1)..];
        if (wSpan.IsEmpty && hSpan.IsEmpty) return false;
        if (!wSpan.IsEmpty)
        {
            if (!TryParsePositivePx(wSpan, out var w)) return false;
            widthPx = w;
        }
        if (!hSpan.IsEmpty)
        {
            if (!TryParsePositivePx(hSpan, out var h)) return false;
            heightPx = h;
        }
        return widthPx is not null || heightPx is not null;
    }

    private static bool TryParsePositivePx(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        if (span.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            span = span[..^2];
        if (span.IsEmpty || span.Length > 5) return false;
        foreach (var ch in span)
            if (!char.IsAsciiDigit(ch)) return false;
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is > 0 and <= 16384;
    }

    private static int FindClosingBracket(string line, int open)
    {
        var depth = 0;
        for (var i = open + 1; i < line.Length; i++)
        {
            if (line[i] == '\\') { i++; continue; }
            if (line[i] == '[') depth++;
            else if (line[i] == ']')
            {
                if (depth == 0) return i;
                depth--;
            }
        }
        return -1;
    }

    private static bool TryParseParenTrailer(string line, int pos, out int closeParen, out int? widthPx, out int? heightPx)
    {
        closeParen = -1;
        widthPx = null;
        heightPx = null;
        var sawTitle = false;
        var sawSize = false;
        while (pos < line.Length)
        {
            while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
            if (pos >= line.Length) return false;
            if (line[pos] == ')') { closeParen = pos; return true; }

            if (!sawTitle && line[pos] is '"' or '\'')
            {
                sawTitle = true;
                var quote = line[pos++];
                while (pos < line.Length)
                {
                    if (line[pos] == '\\') { pos += 2; continue; }
                    if (line[pos] == quote) { pos++; break; }
                    pos++;
                }
                continue;
            }

            if (!sawSize && line[pos] == '=')
            {
                sawSize = true;
                var start = pos;
                while (pos < line.Length && !char.IsWhiteSpace(line[pos]) && line[pos] != ')') pos++;
                if (!TryParseSizeDirective(line.AsSpan(start, pos - start), out widthPx, out heightPx))
                    return false;
                continue;
            }

            return false;
        }
        return false;
    }

    private static bool TryParseHtmlImage(string line, int start, out MarkdownImageRef result)
    {
        result = default;
        if (start + 5 > line.Length || !line.AsSpan(start, 4).Equals("<img", StringComparison.OrdinalIgnoreCase))
            return false;
        if (line[start + 4] is not (' ' or '\t')) return false;

        // Find closing '>' outside quoted attribute values.
        char quote = '\0';
        var end = -1;
        for (var i = start + 5; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') { quote = ch; continue; }
            if (ch == '>') { end = i; break; }
        }
        if (end < 0) return false;

        var body = line.AsSpan(start + 5, end - (start + 5));
        string? src = null;
        string alt = "";
        int? widthPx = null;
        int? heightPx = null;
        var pos = 0;
        while (pos < body.Length)
        {
            while (pos < body.Length && (char.IsWhiteSpace(body[pos]) || body[pos] == '/')) pos++;
            var nameStart = pos;
            while (pos < body.Length && (char.IsLetterOrDigit(body[pos]) || body[pos] is '-' or '_')) pos++;
            if (pos == nameStart) { pos++; continue; }
            var name = body[nameStart..pos];
            while (pos < body.Length && char.IsWhiteSpace(body[pos])) pos++;
            if (pos >= body.Length || body[pos] != '=') continue;
            pos++;
            while (pos < body.Length && char.IsWhiteSpace(body[pos])) pos++;
            if (pos >= body.Length) break;
            ReadOnlySpan<char> value;
            if (body[pos] is '"' or '\'')
            {
                var q = body[pos++];
                var valStart = pos;
                while (pos < body.Length && body[pos] != q) pos++;
                value = body[valStart..pos];
                if (pos < body.Length) pos++;
            }
            else
            {
                var valStart = pos;
                while (pos < body.Length && !char.IsWhiteSpace(body[pos]) && body[pos] != '/') pos++;
                value = body[valStart..pos];
            }
            if (name.Equals("src", StringComparison.OrdinalIgnoreCase)) src = value.ToString().Trim();
            else if (name.Equals("alt", StringComparison.OrdinalIgnoreCase)) alt = value.ToString();
            else if (name.Equals("width", StringComparison.OrdinalIgnoreCase) &&
                TryParsePositivePx(value.Trim(), out var parsedW)) widthPx = parsedW;
            else if (name.Equals("height", StringComparison.OrdinalIgnoreCase) &&
                TryParsePositivePx(value.Trim(), out var parsedH)) heightPx = parsedH;
        }
        if (string.IsNullOrEmpty(src)) return false;
        result = new(alt, src, start, end - start + 1, WidthPx: widthPx, HeightPx: heightPx);
        return true;
    }

    private static bool Escaped(string text, int index)
    {
        var count = 0;
        while (index > 0 && text[--index] == '\\') count++;
        return (count & 1) != 0;
    }
}
