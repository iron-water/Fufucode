using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace FuFuCode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private readonly record struct LineSpan(int ContentStart, int ContentEnd, int EndWithEol, string Eol);

    private readonly record struct EditLineScope(int? StartLine, int? EndLine)
    {
        public bool HasBounds => StartLine.HasValue || EndLine.HasValue;

        public string FormatRange() => (StartLine, EndLine) switch
        {
            ({ } s, { } e) => $"第 {s}-{e} 行",
            ({ } s, null) => $"第 {s} 行起",
            (null, { } e) => $"第 1-{e} 行",
            _ => "全文件",
        };
    }

    private readonly record struct ResolvedEditMatch(int Start, int Length, string Replacement, int LineNumber);

    private static bool TryParseLineScope(JsonElement obj, EditLineScope fallback, string prefix,
        out EditLineScope scope, out string? error)
    {
        scope = fallback;
        error = null;
        var hasOwnStart = false;
        var hasOwnEnd = false;
        int? start = null;
        int? end = null;

        if (obj.TryGetProperty("start_line", out var startElem) && startElem.ValueKind != JsonValueKind.Null)
        {
            if (startElem.ValueKind != JsonValueKind.Number || !startElem.TryGetInt32(out var s) || s < 1)
            {
                error = $"{prefix}start_line 必须是 >= 1 的整数。";
                return false;
            }
            start = s;
            hasOwnStart = true;
        }
        if (obj.TryGetProperty("end_line", out var endElem) && endElem.ValueKind != JsonValueKind.Null)
        {
            if (endElem.ValueKind != JsonValueKind.Number || !endElem.TryGetInt32(out var e) || e < 1)
            {
                error = $"{prefix}end_line 必须是 >= 1 的整数。";
                return false;
            }
            end = e;
            hasOwnEnd = true;
        }

        if (!hasOwnStart && !hasOwnEnd)
        {
            scope = fallback;
            return true;
        }

        start ??= fallback.StartLine;
        end ??= fallback.EndLine;
        if (start is { } sv && end is { } ev && ev < sv)
        {
            error = $"{prefix}end_line（{ev}）不能小于 start_line（{sv}）。";
            return false;
        }

        scope = new EditLineScope(start, end);
        return true;
    }

    private static LineSpan[] BuildLineIndex(string text)
    {
        if (text.Length == 0) return [];
        var lines = new List<LineSpan>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            var isCrlf = i > start && text[i - 1] == '\r';
            var contentEnd = isCrlf ? i - 1 : i;
            var eol = isCrlf ? "\r\n" : "\n";
            lines.Add(new LineSpan(start, contentEnd, i + 1, eol));
            start = i + 1;
        }
        if (start < text.Length)
            lines.Add(new LineSpan(start, text.Length, text.Length, string.Empty));
        return lines.ToArray();
    }

    private static (int FirstLine, int LastLine, int CharStart, int CharEnd, bool EmptyScope) ResolveScopeBounds(
        string rawContent, LineSpan[] lines, EditLineScope scope)
    {
        if (lines.Length == 0)
            return (0, -1, 0, 0, true);

        var first = Math.Max(0, (scope.StartLine ?? 1) - 1);
        var last = Math.Min(lines.Length - 1, (scope.EndLine ?? lines.Length) - 1);
        if (first >= lines.Length || last < first)
            return (first, last, rawContent.Length, rawContent.Length, true);

        return (first, last, lines[first].ContentStart, lines[last].EndWithEol, false);
    }

    private static (ResolvedEditMatch? Match, string? Error) ResolveLineRangeMatch(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string newStr, EditLineScope scope, string prefix, string relPath)
    {
        if (lines.Length == 0)
            return (null, $"{prefix}文件 '{relPath}' 为空，无法按 {scope.FormatRange()} 替换。");

        var startLine = scope.StartLine ?? 1;
        var endLine = scope.EndLine ?? startLine;
        if (startLine > lines.Length)
            return (null, $"{prefix}指定的 {scope.FormatRange()} 超出 '{relPath}' 总行数（共 {lines.Length} 行）。");

        var firstIdx = startLine - 1;
        var lastIdx = Math.Min(lines.Length - 1, endLine - 1);
        if (lastIdx < firstIdx)
            return (null, $"{prefix}无效行范围：{scope.FormatRange()}。");

        var localEol = uniformEol ?? DetectLocalLineEndingRange(lines, firstIdx, lastIdx);
        var normalizedNew = AdaptNewLineEndings(newStr, localEol);

        int spanStart;
        int spanEnd;
        string replacement;
        if (newStr.Length == 0)
        {
            if (lines[lastIdx].Eol.Length > 0)
            {
                spanStart = lines[firstIdx].ContentStart;
                spanEnd = lines[lastIdx].EndWithEol;
            }
            else if (firstIdx > 0)
            {
                spanStart = lines[firstIdx - 1].ContentEnd;
                spanEnd = lines[lastIdx].ContentEnd;
            }
            else
            {
                spanStart = 0;
                spanEnd = rawContent.Length;
            }
            replacement = string.Empty;
        }
        else if (newStr.Replace("\r\n", "\n").EndsWith('\n'))
        {
            spanStart = lines[firstIdx].ContentStart;
            spanEnd = lines[lastIdx].Eol.Length > 0 ? lines[lastIdx].EndWithEol : lines[lastIdx].ContentEnd;
            replacement = normalizedNew;
        }
        else
        {
            spanStart = lines[firstIdx].ContentStart;
            spanEnd = lines[lastIdx].ContentEnd;
            replacement = normalizedNew;
        }

        return (new ResolvedEditMatch(spanStart, spanEnd - spanStart, replacement, startLine), null);
    }

    private static (List<ResolvedEditMatch> Matches, string? Error) ResolveRegexMatches(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string pattern, string newStr, EditLineScope scope, string prefix)
    {
        Regex compiled;
        try
        {
            compiled = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException ex)
        {
            return ([], $"{prefix}正则表达式无效：{ex.Message}");
        }

        var (_, _, charStart, charEnd, emptyScope) = ResolveScopeBounds(rawContent, lines, scope);
        if (emptyScope) return ([], null);

        // 将作用域文本规范为 LF 并记录每个 LF 位置在原文的起始下标；
        // 对 \r\n 折叠出的 \n，映射其起始位置到 \r 处，确保未吞并 \n 的 `$` 匹配不会截断 \r。
        var lfBuilder = new StringBuilder(charEnd - charStart);
        var lfToRaw = new List<int>(charEnd - charStart + 1);
        for (var i = charStart; i < charEnd; i++)
        {
            if (rawContent[i] == '\r' && i + 1 < charEnd && rawContent[i + 1] == '\n')
            {
                lfToRaw.Add(i);
                lfBuilder.Append('\n');
                i++;
                continue;
            }
            lfToRaw.Add(i);
            lfBuilder.Append(rawContent[i]);
        }
        lfToRaw.Add(charEnd);
        var lfSlice = lfBuilder.ToString();

        MatchCollection matches;
        try
        {
            matches = compiled.Matches(lfSlice);
        }
        catch (RegexMatchTimeoutException)
        {
            return ([], $"{prefix}正则表达式匹配超时（超过 5 秒），请简化表达式或缩小 start_line/end_line 范围。");
        }

        var resolved = new List<ResolvedEditMatch>(matches.Count);
        var lfTemplate = newStr.Replace("\r\n", "\n");
        foreach (Match match in matches)
        {
            if (!match.Success) continue;
            var rawStart = lfToRaw[match.Index];
            var rawEnd = lfToRaw[match.Index + match.Length];
            var lineNo = FindLineNumberAtOffset(lines, rawStart);
            var localEol = uniformEol ?? DetectLocalLineEndingAtLine(lines, lineNo - 1, null);
            var evaluated = match.Result(lfTemplate);
            var adapted = AdaptNewLineEndings(evaluated, localEol);
            resolved.Add(new ResolvedEditMatch(rawStart, rawEnd - rawStart, adapted, lineNo));
        }
        return (resolved, null);
    }

    private static List<ResolvedEditMatch> ResolveMatches(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string oldStr, string newStr, EditLineScope scope, ref string? normalizedRawCache)
    {
        var (firstLine, lastLine, charStart, charEnd, emptyScope) = ResolveScopeBounds(rawContent, lines, scope);
        if (emptyScope || oldStr.Length == 0) return [];

        // 第 1 阶：精确子串匹配（原文 -> LF -> CRLF）。
        var exact = TryMatchExactSubstring(rawContent, rawContent, lines, uniformEol,
            oldStr, newStr, charStart, charEnd);
        if (exact.Count > 0) return exact;

        // 仅空白字符构成的锚点只走精确匹配，防止误把空行当作模糊锚点。
        if (string.IsNullOrWhiteSpace(oldStr)) return [];

        // 第 2a 阶：Unicode 似形符（智能引号、破折号、特殊空格）1:1 映射精确子串匹配。
        normalizedRawCache ??= NormalizeUnicodeLookalikes(rawContent);
        var normOld = NormalizeUnicodeLookalikes(oldStr);
        if (!string.Equals(normOld, oldStr, StringComparison.Ordinal) ||
            !ReferenceEquals(normalizedRawCache, rawContent))
        {
            var unicodeMatches = TryMatchExactSubstring(rawContent, normalizedRawCache, lines, uniformEol,
                normOld, newStr, charStart, charEnd);
            if (unicodeMatches.Count > 0) return unicodeMatches;
        }

        // 第 2b 阶：按行忽略行尾空白 + Unicode 似形符匹配。
        var lineMatches = TryMatchFuzzyLines(rawContent, lines, uniformEol,
            oldStr, newStr, firstLine, lastLine, allowIndentShift: false);
        if (lineMatches.Count > 0) return lineMatches;

        // 第 3 阶：全非空行统一缩进平移匹配，并同步调整 new_string 缩进。
        return TryMatchFuzzyLines(rawContent, lines, uniformEol,
            oldStr, newStr, firstLine, lastLine, allowIndentShift: true);
    }

    private static List<ResolvedEditMatch> TryMatchExactSubstring(
        string rawContent, string searchSource, LineSpan[] lines, string? uniformEol,
        string oldCandidateBase, string newStr, int charStart, int charEnd)
    {
        var lfOld = oldCandidateBase.Replace("\r\n", "\n");
        var lfNew = newStr.Replace("\r\n", "\n");
        var crlfOld = lfOld.Replace("\n", "\r\n");
        var crlfNew = lfNew.Replace("\n", "\r\n");

        var candidates = new List<(string Old, string New)>(3) { (oldCandidateBase, newStr) };
        if (!string.Equals(lfOld, oldCandidateBase, StringComparison.Ordinal))
            candidates.Add((lfOld, lfNew));
        if (!string.Equals(crlfOld, oldCandidateBase, StringComparison.Ordinal) &&
            !string.Equals(crlfOld, lfOld, StringComparison.Ordinal))
            candidates.Add((crlfOld, crlfNew));

        foreach (var (candidateOld, candidateNew) in candidates)
        {
            if (candidateOld.Length == 0 || charEnd - charStart < candidateOld.Length) continue;

            var hits = new List<int>();
            var cursor = charStart;
            while (charEnd - cursor >= candidateOld.Length)
            {
                var pos = searchSource.IndexOf(candidateOld, cursor, charEnd - cursor, StringComparison.Ordinal);
                if (pos < 0) break;
                hits.Add(pos);
                cursor = pos + candidateOld.Length;
            }
            if (hits.Count == 0) continue;

            var singleLineOld = !candidateOld.Contains('\n') && !candidateOld.Contains('\r');
            var hasMultiLineNew = candidateNew.Contains('\n');
            var results = new List<ResolvedEditMatch>(hits.Count);
            foreach (var pos in hits)
            {
                var lineNo = FindLineNumberAtOffset(lines, pos);
                var adaptedNew = singleLineOld && hasMultiLineNew
                    ? AdaptNewLineEndings(candidateNew, DetectLocalLineEndingAtLine(lines, lineNo - 1, uniformEol))
                    : candidateNew;
                results.Add(new ResolvedEditMatch(pos, candidateOld.Length, adaptedNew, lineNo));
            }
            return results;
        }
        return [];
    }

    private static List<ResolvedEditMatch> TryMatchFuzzyLines(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string oldStr, string newStr, int firstLine, int lastLine, bool allowIndentShift)
    {
        var lfOld = oldStr.Replace("\r\n", "\n");
        var consumeTrailingEol = lfOld.EndsWith('\n');
        var bodyOld = consumeTrailingEol ? lfOld[..^1] : lfOld;
        var needleLines = bodyOld.Split('\n');
        if (needleLines.Length == 0 || lastLine - firstLine + 1 < needleLines.Length) return [];

        var needleNorm = new string[needleLines.Length];
        var needleWs = new string[needleLines.Length];
        var hasContent = false;
        for (var i = 0; i < needleLines.Length; i++)
        {
            // 先做 Unicode 似形符归一再裁行尾空白，确保行尾的不换行空格 (\u00A0 等) 也能被视为行尾空白一起抹平。
            var normalizedEnd = NormalizeUnicodeLookalikes(needleLines[i]).TrimEnd(' ', '\t');
            var wsLen = CountLeadingWhitespace(normalizedEnd);
            needleWs[i] = normalizedEnd[..wsLen];
            needleNorm[i] = allowIndentShift ? normalizedEnd[wsLen..] : normalizedEnd;
            if (needleNorm[i].Length > 0) hasContent = true;
        }
        if (!hasContent) return [];

        var matches = new List<ResolvedEditMatch>();
        var limit = lastLine - needleLines.Length + 1;
        for (var i = firstLine; i <= limit; i++)
        {
            if (consumeTrailingEol && lines[i + needleLines.Length - 1].Eol.Length == 0)
                continue;

            if (!TryMatchBlockAtLine(rawContent, lines, i, needleNorm, needleWs, allowIndentShift,
                    out var addedPrefix, out var removedPrefix))
                continue;

            var startLine = lines[i];
            var endLine = lines[i + needleLines.Length - 1];
            var matchStart = startLine.ContentStart;
            var matchEnd = consumeTrailingEol ? endLine.EndWithEol : endLine.ContentEnd;
            var localEol = uniformEol ?? DetectLocalLineEndingRange(lines, i, i + needleLines.Length - 1);
            var adaptedNew = BuildLineReplacement(newStr, localEol, addedPrefix, removedPrefix);
            matches.Add(new ResolvedEditMatch(matchStart, matchEnd - matchStart, adaptedNew, i + 1));
            i += needleLines.Length - 1;
        }
        return matches;
    }

    private static bool TryMatchBlockAtLine(
        string rawContent, LineSpan[] lines, int startLineIndex,
        string[] needleNorm, string[] needleWs, bool allowIndentShift,
        out string addedPrefix, out string removedPrefix)
    {
        addedPrefix = string.Empty;
        removedPrefix = string.Empty;
        var shiftEstablished = false;

        for (var j = 0; j < needleNorm.Length; j++)
        {
            var lineSpan = lines[startLineIndex + j];
            var rawLineSlice = rawContent.Substring(lineSpan.ContentStart, lineSpan.ContentEnd - lineSpan.ContentStart);
            var hayNormLine = NormalizeUnicodeLookalikes(rawLineSlice).TrimEnd(' ', '\t');

            if (!allowIndentShift)
            {
                if (hayNormLine.Length == 0 && needleNorm[j].Length == 0) continue;
                if (!string.Equals(hayNormLine, needleNorm[j], StringComparison.Ordinal))
                    return false;
                continue;
            }

            var hayWsLen = CountLeadingWhitespace(hayNormLine);
            var hayContent = hayNormLine[hayWsLen..];
            if (needleNorm[j].Length == 0)
            {
                if (hayContent.Length != 0) return false;
                continue;
            }

            if (!string.Equals(hayContent, needleNorm[j], StringComparison.Ordinal))
                return false;

            var hayWs = hayNormLine[..hayWsLen];
            var oldWs = needleWs[j];
            if (!shiftEstablished)
            {
                shiftEstablished = true;
                if (hayWs.StartsWith(oldWs, StringComparison.Ordinal))
                    addedPrefix = hayWs[oldWs.Length..];
                else if (oldWs.StartsWith(hayWs, StringComparison.Ordinal))
                    removedPrefix = oldWs[hayWs.Length..];
                else
                    return false;
            }
            else if (addedPrefix.Length > 0)
            {
                if (!hayWs.StartsWith(addedPrefix, StringComparison.Ordinal) ||
                    !hayWs[addedPrefix.Length..].Equals(oldWs, StringComparison.Ordinal))
                    return false;
            }
            else if (removedPrefix.Length > 0)
            {
                if (!oldWs.StartsWith(removedPrefix, StringComparison.Ordinal) ||
                    !oldWs[removedPrefix.Length..].Equals(hayWs, StringComparison.Ordinal))
                    return false;
            }
            else if (!string.Equals(hayWs, oldWs, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return shiftEstablished || !allowIndentShift;
    }

    private static string BuildLineReplacement(string newStr, string localEol, string addedPrefix, string removedPrefix)
    {
        if (newStr.Length == 0) return string.Empty;
        var lfNew = newStr.Replace("\r\n", "\n");
        if (addedPrefix.Length == 0 && removedPrefix.Length == 0)
            return localEol == "\n" ? lfNew : lfNew.Replace("\n", localEol);

        var trailingEol = lfNew.EndsWith('\n');
        var body = trailingEol ? lfNew[..^1] : lfNew;
        var lines = body.Split('\n');
        var canStripAll = removedPrefix.Length > 0 && AllNonBlankStartWith(lines, removedPrefix);

        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                lines[i] = string.Empty;
                continue;
            }
            if (addedPrefix.Length > 0)
                lines[i] = addedPrefix + lines[i];
            else if (canStripAll)
                lines[i] = lines[i][removedPrefix.Length..];
        }

        var joined = string.Join(localEol, lines);
        return trailingEol ? joined + localEol : joined;
    }

    private static bool AllNonBlankStartWith(string[] lines, string prefix)
    {
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static int CountLeadingWhitespace(ReadOnlySpan<char> span)
    {
        var i = 0;
        while (i < span.Length && span[i] is ' ' or '\t') i++;
        return i;
    }

    private static string NormalizeUnicodeLookalikes(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!NeedsUnicodeNormalization(text[i])) continue;
            var chars = text.ToCharArray();
            for (var j = i; j < chars.Length; j++)
            {
                chars[j] = chars[j] switch
                {
                    '\u2018' or '\u2019' or '\u201A' or '\u201B' => '\'',
                    '\u201C' or '\u201D' or '\u201E' or '\u201F' => '"',
                    '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
                    '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' => ' ',
                    _ => chars[j],
                };
            }
            return new string(chars);
        }
        return text;
    }

    private static bool NeedsUnicodeNormalization(char c) => c switch
    {
        '\u2018' or '\u2019' or '\u201A' or '\u201B' => true,
        '\u201C' or '\u201D' or '\u201E' or '\u201F' => true,
        '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => true,
        '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' => true,
        _ => false,
    };

    private static string AdaptNewLineEndings(string text, string localEol) =>
        localEol == "\n" ? text.Replace("\r\n", "\n") : text.Replace("\r\n", "\n").Replace("\n", localEol);

    private static string DetectLocalLineEndingRange(LineSpan[] lines, int firstIdx, int lastIdx)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = Math.Max(0, firstIdx); i <= Math.Min(lines.Length - 1, lastIdx); i++)
        {
            if (lines[i].Eol == "\r\n") crlf++;
            else if (lines[i].Eol == "\n") lf++;
        }
        if (crlf > 0 || lf > 0) return crlf >= lf ? "\r\n" : "\n";
        return DetectLocalLineEndingAtLine(lines, firstIdx, null);
    }

    private static string DetectLocalLineEndingAtLine(LineSpan[] lines, int lineIndex, string? uniformEol)
    {
        if (uniformEol is not null) return uniformEol;
        if (lines.Length == 0) return "\n";
        var idx = Math.Clamp(lineIndex, 0, lines.Length - 1);
        if (lines[idx].Eol.Length > 0) return lines[idx].Eol;
        for (var d = 1; d < lines.Length; d++)
        {
            if (idx - d >= 0 && lines[idx - d].Eol.Length > 0) return lines[idx - d].Eol;
            if (idx + d < lines.Length && lines[idx + d].Eol.Length > 0) return lines[idx + d].Eol;
        }
        return "\n";
    }

    private static int FindLineNumberAtOffset(LineSpan[] lines, int offset)
    {
        if (lines.Length == 0) return 1;
        var lo = 0;
        var hi = lines.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (offset < lines[mid].ContentStart)
                hi = mid - 1;
            else if (offset >= lines[mid].EndWithEol && mid < lines.Length - 1)
                lo = mid + 1;
            else
                return mid + 1;
        }
        return lines.Length;
    }

    /// <summary>
    /// 供 write_file 覆盖时生成简洁的逐行 diff；超过安全复杂度上限或超时时跳过预览（不影响已写盘内容）。
    /// </summary>
    private static string BuildTextDiffPreview(string oldText, string newText, int maxChars, CancellationToken ct)
    {
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
            return string.Empty;
        if (oldText.Length > 1024 * 1024 || newText.Length > 1024 * 1024)
            return "（文本超过 1 MiB，已跳过覆盖 diff 预览）";

        var oldLines = oldText.Replace("\r\n", "\n").Split('\n');
        var newLines = newText.Replace("\r\n", "\n").Split('\n');

        var prefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLen && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix &&
               string.Equals(oldLines[oldLines.Length - 1 - suffix], newLines[newLines.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var oldMidLen = oldLines.Length - prefix - suffix;
        var newMidLen = newLines.Length - prefix - suffix;
        if ((long)oldMidLen * newMidLen > 2_000_000)
        {
            var contextStart = Math.Max(0, prefix - PreviewContextLines);
            var sbLarge = new StringBuilder();
            sbLarge.AppendLine($"@@ 第 {prefix + 1} 行起大幅改写（原变化 {oldMidLen} 行 → 新 {newMidLen} 行） @@");
            for (var i = contextStart; i < prefix; i++)
                sbLarge.AppendLine($"  {ClipPreviewLine(oldLines[i])}");
            for (var i = 0; i < Math.Min(oldMidLen, MaxPreviewChangedLines); i++)
                sbLarge.AppendLine($"- {ClipPreviewLine(oldLines[prefix + i])}");
            if (oldMidLen > MaxPreviewChangedLines)
                sbLarge.AppendLine($"- ... (其余 {oldMidLen - MaxPreviewChangedLines} 行)");
            for (var i = 0; i < Math.Min(newMidLen, MaxPreviewChangedLines); i++)
                sbLarge.AppendLine($"+ {ClipPreviewLine(newLines[prefix + i])}");
            if (newMidLen > MaxPreviewChangedLines)
                sbLarge.AppendLine($"+ ... (其余 {newMidLen - MaxPreviewChangedLines} 行)");
            return TruncateDiffPreview(sbLarge.ToString().TrimEnd(), maxChars);
        }

        // 标准 LCS 回溯生成局部 hunks（带时间与取消保护）。
        var dp = new int[(oldMidLen + 1) * (newMidLen + 1)];
        var width = newMidLen + 1;
        for (var i = oldMidLen - 1; i >= 0; i--)
        {
            if ((i & 63) == 0 && ct.IsCancellationRequested)
                return string.Empty;
            var oi = oldLines[prefix + i];
            var row = i * width;
            var nextRow = (i + 1) * width;
            for (var j = newMidLen - 1; j >= 0; j--)
            {
                dp[row + j] = string.Equals(oi, newLines[prefix + j], StringComparison.Ordinal)
                    ? dp[nextRow + j + 1] + 1
                    : Math.Max(dp[nextRow + j], dp[row + j + 1]);
            }
        }

        var ops = new List<(char Kind, int OldIdx, int NewIdx)>();
        var a = 0;
        var b = 0;
        while (a < oldMidLen && b < newMidLen)
        {
            if (string.Equals(oldLines[prefix + a], newLines[prefix + b], StringComparison.Ordinal))
            {
                ops.Add((' ', prefix + a, prefix + b));
                a++;
                b++;
            }
            else if (dp[(a + 1) * width + b] >= dp[a * width + b + 1])
            {
                ops.Add(('-', prefix + a, -1));
                a++;
            }
            else
            {
                ops.Add(('+', -1, prefix + b));
                b++;
            }
        }
        while (a < oldMidLen) { ops.Add(('-', prefix + a, -1)); a++; }
        while (b < newMidLen) { ops.Add(('+', -1, prefix + b)); b++; }

        var sb = new StringBuilder();
        var hunkCount = 0;
        var pos = 0;
        while (pos < ops.Count)
        {
            while (pos < ops.Count && ops[pos].Kind == ' ') pos++;
            if (pos >= ops.Count) break;

            var leadStart = Math.Max(0, pos - PreviewContextLines);
            var end = pos;
            var trailingEqual = 0;
            while (end < ops.Count)
            {
                if (ops[end].Kind == ' ')
                {
                    trailingEqual++;
                    if (trailingEqual > PreviewContextLines * 2) break;
                }
                else
                {
                    trailingEqual = 0;
                }
                end++;
            }
            var hunkEnd = Math.Min(ops.Count, trailingEqual > PreviewContextLines * 2 ? end - trailingEqual + PreviewContextLines : end);

            var headerLine = ops[pos].Kind == '+' ? ops[pos].NewIdx + 1 : ops[pos].OldIdx + 1;
            if (hunkCount++ > 0) sb.AppendLine();
            sb.AppendLine($"@@ 第 {headerLine} 行附近变更 @@");
            if (leadStart == 0 && prefix > 0 && pos < PreviewContextLines)
            {
                var preStart = Math.Max(0, prefix - (PreviewContextLines - pos));
                for (var c = preStart; c < prefix; c++)
                    sb.AppendLine($"  {ClipPreviewLine(oldLines[c])}");
            }
            for (var k = leadStart; k < hunkEnd; k++)
            {
                var lineText = ops[k].Kind == '+' ? newLines[ops[k].NewIdx] : oldLines[ops[k].OldIdx];
                sb.AppendLine($"{ops[k].Kind} {ClipPreviewLine(lineText)}");
            }
            if (hunkEnd == ops.Count && suffix > 0)
            {
                var shownTrail = Math.Min(PreviewContextLines, suffix);
                for (var c = 0; c < shownTrail; c++)
                    sb.AppendLine($"  {ClipPreviewLine(oldLines[oldLines.Length - suffix + c])}");
            }

            pos = hunkEnd;
            if (sb.Length >= maxChars) break;
        }

        return TruncateDiffPreview(sb.ToString().TrimEnd(), maxChars);
    }

    private static string TruncateDiffPreview(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var cut = SafeSliceLength(text, Math.Max(64, maxChars - 40));
        return text[..cut].TrimEnd() + "\n... (覆盖 diff 预览已达展示上限，全文已完整落盘)";
    }
}
