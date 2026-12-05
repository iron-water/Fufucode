using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.DiagramPlantUml;

/// <summary>PlantUML 图表扩展：向宿主贡献图表渲染器（纯本地），并提供状态面板。</summary>
public sealed class PlantUmlExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        scope.AddDiagramRenderer(new DiagramRenderer(
            ["plantuml", "puml", "uml"],
            [".puml", ".plantuml", ".pu"],
            request =>
            {
                var (ok, mediaType, data, error) = PlantUmlRenderer.Render(request.Format, request.SourceText, request.SourceBytes,
                    request.FilePath, request.IsDark, request.MaxWidthPx, request.MaxHeightPx);
                return new DiagramRenderResult(ok, mediaType, data, error);
            }));
        scope.AddPanel(new ExtensionPanel(
            "plantuml-status",
            "PlantUML 渲染器",
            () =>
            {
                var cli = PlantUmlRenderer.DetectLocalCli();
                return new ExtensionPanelSnapshot(
                    "PlantUML 渲染器",
                    [
                        new("内置引擎", "纯 C# 矢量 SVG（时序 / 类 / 活动 / 用例与组件）"),
                        new("本机 CLI", cli ?? "未检测到（可选，复杂语法时启用）")
                    ],
                    [
                        "支持围栏：```plantuml / ```puml / ```uml",
                        "支持文件：.puml / .plantuml / .pu",
                        "网络策略：纯本地离线渲染，绝不静默调用外部服务器"
                    ],
                    []);
            }));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Self-contained pure-C# PlantUML -> SVG renderer with optional strictly-local CLI delegation
/// for exotic PlantUML dialects (timing, nwdiag, salt, archimate, etc.).
/// </summary>
public static partial class PlantUmlRenderer
{
    private const int MaxSourceChars = 256 * 1024;
    private const int LocalCliTimeoutMs = 8000;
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
        var text = sourceText;
        if (string.IsNullOrWhiteSpace(text) && sourceBytes is { Length: > 0 })
            text = Encoding.UTF8.GetString(sourceBytes);
        if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            text = File.ReadAllText(filePath, Encoding.UTF8);

        if (string.IsNullOrWhiteSpace(text))
            return (false, "", [], "PlantUML 图表内容为空。");
        if (text.Length > MaxSourceChars)
            return (false, "", [], "PlantUML 图表内容超出长度上限。");

        var preferCli = string.Equals(
            Environment.GetEnvironmentVariable("FUFUCODE_PLANTUML_MODE"),
            "cli",
            StringComparison.OrdinalIgnoreCase);

        if (preferCli && TryRenderWithLocalCli(text, out var preferredSvg, out _))
            return (true, "image/svg+xml", Encoding.UTF8.GetBytes(preferredSvg), null);

        if (TryRenderBuiltIn(text, isDark, out var svg, out var builtInReason, out var isComplexDialect))
            return (true, "image/svg+xml", Encoding.UTF8.GetBytes(svg), null);

        if (TryRenderWithLocalCli(text, out var cliSvg, out var cliError))
            return (true, "image/svg+xml", Encoding.UTF8.GetBytes(cliSvg), null);

        var reason = isComplexDialect
            ? $"{builtInReason}；未检测到可用的本机 plantuml CLI 或 PLANTUML_JAR（{cliError}）。"
            : builtInReason;
        return (false, "", [], reason);
    }

    public static string RenderSvg(string source, bool isDark = true)
    {
        var result = Render("plantuml", source, null, null, isDark, 960, 640);
        return result.Ok ? Encoding.UTF8.GetString(result.Data) : "";
    }

    internal static string? DetectLocalCli()
    {
        if (TryResolveLocalCli(out var fileName, out var args))
            return $"{fileName} {args}".Trim();
        return null;
    }

    // ───────────────────────── Preprocessing & Dialect Routing ─────────────────────────

    private sealed record Palette(
        string CanvasBg,
        string BoxFill,
        string BoxStroke,
        string HeaderFill,
        string TextPrimary,
        string TextSecondary,
        string TextMuted,
        string LineStroke,
        string ArrowAccent,
        string NoteFill,
        string NoteStroke,
        string NoteText,
        string FrameFill,
        string FrameStroke,
        string FrameHeaderFill,
        string ActivationFill,
        string ActivationStroke,
        string InterfaceAccent,
        string AbstractAccent,
        string EnumAccent,
        string DecisionFill,
        string DecisionStroke,
        string GroupFill,
        string GroupStroke,
        string AccentNodeFill)
    {
        public static Palette For(bool isDark) => isDark
            ? new(
                CanvasBg: "#141923",
                BoxFill: "#1E293B",
                BoxStroke: "#60A5FA",
                HeaderFill: "#25344B",
                TextPrimary: "#F1F5F9",
                TextSecondary: "#CBD5E1",
                TextMuted: "#94A3B8",
                LineStroke: "#94A3B8",
                ArrowAccent: "#7DD3FC",
                NoteFill: "#3B311B",
                NoteStroke: "#F59E0B",
                NoteText: "#FEF3C7",
                FrameFill: "#1A2233",
                FrameStroke: "#64748B",
                FrameHeaderFill: "#334155",
                ActivationFill: "#1D4ED8",
                ActivationStroke: "#93C5FD",
                InterfaceAccent: "#34D399",
                AbstractAccent: "#C084FC",
                EnumAccent: "#FBBF24",
                DecisionFill: "#2E2448",
                DecisionStroke: "#A78BFA",
                GroupFill: "#182132",
                GroupStroke: "#475569",
                AccentNodeFill: "#38BDF8")
            : new(
                CanvasBg: "#FFFFFF",
                BoxFill: "#F8FAFC",
                BoxStroke: "#2563EB",
                HeaderFill: "#DBEAFE",
                TextPrimary: "#0F172A",
                TextSecondary: "#334155",
                TextMuted: "#64748B",
                LineStroke: "#475569",
                ArrowAccent: "#1D4ED8",
                NoteFill: "#FEF9C3",
                NoteStroke: "#CA8A04",
                NoteText: "#713F12",
                FrameFill: "#F1F5F9",
                FrameStroke: "#94A3B8",
                FrameHeaderFill: "#E2E8F0",
                ActivationFill: "#BFDBFE",
                ActivationStroke: "#2563EB",
                InterfaceAccent: "#059669",
                AbstractAccent: "#7C3AED",
                EnumAccent: "#D97706",
                DecisionFill: "#EDE9FE",
                DecisionStroke: "#7C3AED",
                GroupFill: "#F1F5F9",
                GroupStroke: "#94A3B8",
                AccentNodeFill: "#0284C7");
    }

    private enum DiagramKind { Unknown, Sequence, Class, Activity, ComponentOrUseCase }

    private static bool TryRenderBuiltIn(
        string rawSource,
        bool isDark,
        out string svg,
        out string reason,
        out bool isComplexDialect)
    {
        svg = "";
        reason = "";
        isComplexDialect = false;

        var (lines, headerTag, title, leftToRight) = Preprocess(rawSource);
        if (!string.IsNullOrEmpty(headerTag) &&
            !headerTag.Equals("uml", StringComparison.OrdinalIgnoreCase))
        {
            isComplexDialect = true;
            reason = $"PlantUML 扩展语法 @{headerTag} 不在内置纯 C# 子集中";
            return false;
        }

        if (lines.Count == 0)
        {
            reason = "PlantUML 内容为空或不包含可解析语句。";
            return false;
        }

        if (ContainsComplexDialectDirectives(lines))
        {
            isComplexDialect = true;
            reason = "检测到复杂 PlantUML 方言（如 timing / nwdiag / salt / archimate）";
            return false;
        }

        var palette = Palette.For(isDark);
        var kind = DetectDiagramKind(lines);
        return kind switch
        {
            DiagramKind.Sequence => TryRenderSequence(lines, title, palette, out svg, out reason),
            DiagramKind.Class => TryRenderClass(lines, title, leftToRight, palette, out svg, out reason),
            DiagramKind.Activity => TryRenderActivity(lines, title, palette, out svg, out reason),
            DiagramKind.ComponentOrUseCase => TryRenderComponentOrUseCase(lines, title, leftToRight, palette, out svg, out reason),
            _ => FailUnknown(out svg, out reason, out isComplexDialect)
        };
    }

    private static bool FailUnknown(out string svg, out string reason, out bool isComplex)
    {
        svg = "";
        reason = "未识别到内置支持的 PlantUML 图表类型（支持时序图、类图、活动图、用例图与组件图）";
        isComplex = true;
        return false;
    }

    private static (List<string> Lines, string HeaderTag, string? Title, bool LeftToRight) Preprocess(string raw)
    {
        // Remove /' ... '/ block comments.
        var cleaned = BlockCommentRegex().Replace(raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'), "\n");
        var rawLines = cleaned.Split('\n');
        var result = new List<string>(rawLines.Length);
        var headerTag = "";
        string? title = null;
        var leftToRight = false;
        var insideSkinparamBlock = false;
        var inStartBlock = false;
        var sawStart = false;

        foreach (var rawLine in rawLines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('\'')) continue;

            if (trimmed.StartsWith("@start", StringComparison.OrdinalIgnoreCase))
            {
                sawStart = true;
                inStartBlock = true;
                var rest = trimmed[6..];
                var sp = rest.IndexOfAny([' ', '\t']);
                headerTag = sp >= 0 ? rest[..sp].Trim() : rest.Trim();
                if (sp >= 0 && title is null)
                {
                    var maybeTitle = rest[(sp + 1)..].Trim().Trim('"');
                    if (maybeTitle.Length > 0 && !maybeTitle.StartsWith('-'))
                        title = maybeTitle;
                }
                continue;
            }
            if (trimmed.StartsWith("@end", StringComparison.OrdinalIgnoreCase))
            {
                if (sawStart) break;
                continue;
            }
            if (sawStart && !inStartBlock) continue;

            if (insideSkinparamBlock)
            {
                if (trimmed.Contains('}')) insideSkinparamBlock = false;
                continue;
            }
            if (trimmed.StartsWith("skinparam", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("hide ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("show ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("scale ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("!theme", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("!pragma", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Contains('{') && !trimmed.Contains('}'))
                    insideSkinparamBlock = true;
                continue;
            }

            if (trimmed.StartsWith("title ", StringComparison.OrdinalIgnoreCase))
            {
                title = trimmed[6..].Trim().Trim('"');
                continue;
            }
            if (trimmed.Equals("left to right direction", StringComparison.OrdinalIgnoreCase))
            {
                leftToRight = true;
                continue;
            }
            if (trimmed.Equals("top to bottom direction", StringComparison.OrdinalIgnoreCase))
            {
                leftToRight = false;
                continue;
            }

            result.Add(trimmed);
        }

        return (result, headerTag, title, leftToRight);
    }

    private static bool ContainsComplexDialectDirectives(List<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Equals("salt", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("nwdiag ", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("nwdiag {", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("robust ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("concise ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("clock ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("archimate ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static DiagramKind DetectDiagramKind(List<string> lines)
    {
        int seqScore = 0, classScore = 0, actScore = 0, compScore = 0;

        foreach (var line in lines)
        {
            var first = FirstWord(line).ToLowerInvariant();

            // Strong Activity signals
            if (line.Equals("start", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(':') && line.EndsWith(';') ||
                line.StartsWith("if ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("if(", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("elseif", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("endif", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("while ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("while(", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("endwhile", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("repeat", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("fork", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("partition ", StringComparison.OrdinalIgnoreCase))
            {
                actScore += 4;
            }

            // Strong Class signals
            if (first is "class" or "interface" or "enum" or "abstract" or "struct" or "record" or "annotation" &&
                !line.Contains("()", StringComparison.Ordinal))
            {
                classScore += 5;
            }
            if (line.Contains("<|--", StringComparison.Ordinal) || line.Contains("--|>", StringComparison.Ordinal) ||
                line.Contains("<|..", StringComparison.Ordinal) || line.Contains("..|>", StringComparison.Ordinal) ||
                line.Contains("*--", StringComparison.Ordinal) || line.Contains("--*", StringComparison.Ordinal) ||
                line.Contains("o--", StringComparison.Ordinal) || line.Contains("--o", StringComparison.Ordinal))
            {
                classScore += 5;
            }

            // Strong Component / Use Case signals
            if (first is "usecase" or "component" or "cloud" or "node" or "folder" or "storage" or "artifact" or "card" ||
                (first == "rectangle" && (line.Contains('{') || line.Contains(" as ", StringComparison.OrdinalIgnoreCase))))
            {
                compScore += 5;
            }
            if (UseCaseOrComponentInlineRegex().IsMatch(line))
                compScore += 4;

            // Strong Sequence signals
            if (first is "participant" or "boundary" or "control" or "entity" or "collections" or "autonumber" or "activate" or "deactivate" or "alt" or "opt" or "loop" or "par" or "return")
                seqScore += 5;
            if (line.StartsWith("==", StringComparison.Ordinal) && line.EndsWith("==", StringComparison.Ordinal))
                seqScore += 4;
            if (SeqMessageRegex().IsMatch(line) && !UseCaseOrComponentInlineRegex().IsMatch(line))
                seqScore += 2;
            if (first == "actor")
            {
                seqScore += 1;
                compScore += 1;
            }
            if (first == "database")
            {
                seqScore += 1;
                compScore += 2;
            }
        }

        var max = Math.Max(Math.Max(seqScore, classScore), Math.Max(actScore, compScore));
        if (max == 0) return DiagramKind.Unknown;
        if (actScore == max) return DiagramKind.Activity;
        if (classScore == max) return DiagramKind.Class;
        if (compScore > seqScore && compScore == max) return DiagramKind.ComponentOrUseCase;
        if (seqScore == max) return DiagramKind.Sequence;
        return DiagramKind.ComponentOrUseCase;
    }

    // ───────────────────────── 1. Sequence Diagrams ─────────────────────────

    private sealed record SeqParticipant(string Id, string Label, string Kind);
    private abstract record SeqItem;
    private sealed record SeqMsg(int From, int To, string Label, bool Dashed, bool OpenArrow, bool Lost, bool Bidirectional, bool ActivateTarget, bool DeactivateSource) : SeqItem;
    private sealed record SeqNote(int StartIdx, int EndIdx, string Placement, string Text) : SeqItem;
    private sealed record SeqDivider(string Label) : SeqItem;
    private sealed record SeqFrameStart(string Kind, string Label) : SeqItem;
    private sealed record SeqFrameElse(string Label) : SeqItem;
    private sealed record SeqFrameEnd : SeqItem;
    private sealed record SeqActivate(int ParticipantIdx, bool Activate) : SeqItem;

    private static bool TryRenderSequence(List<string> lines, string? title, Palette p, out string svg, out string reason)
    {
        svg = "";
        reason = "";
        var participants = new List<SeqParticipant>();
        var idToIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        var items = new List<SeqItem>();
        var autoNumber = false;
        var msgNum = 0;

        int Ensure(string id, string? label = null, string? kind = null)
        {
            var key = Unquote(id);
            if (idToIdx.TryGetValue(key, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(label) || !string.IsNullOrWhiteSpace(kind))
                {
                    var cur = participants[existing];
                    participants[existing] = new(
                        cur.Id,
                        string.IsNullOrWhiteSpace(label) ? cur.Label : Unquote(label),
                        string.IsNullOrWhiteSpace(kind) ? cur.Kind : kind);
                }
                return existing;
            }
            var idx = participants.Count;
            idToIdx[key] = idx;
            participants.Add(new(key, string.IsNullOrWhiteSpace(label) ? key : Unquote(label), kind ?? "participant"));
            return idx;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Equals("autonumber", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("autonumber ", StringComparison.OrdinalIgnoreCase))
            {
                autoNumber = true;
                continue;
            }

            var declMatch = SeqParticipantDeclRegex().Match(line);
            if (declMatch.Success)
            {
                var kind = declMatch.Groups[1].Value.ToLowerInvariant();
                var rest = declMatch.Groups[2].Value.Trim();
                // Strip trailing color like #lightblue
                rest = TrailingColorRegex().Replace(rest, "").Trim();
                var asMatch = AsAliasRegex().Match(rest);
                if (asMatch.Success)
                {
                    var lhs = Unquote(asMatch.Groups[1].Value.Trim());
                    var rhs = Unquote(asMatch.Groups[2].Value.Trim());
                    // In PlantUML: participant "Display" as Alias OR participant Alias as "Display"
                    if (asMatch.Groups[1].Value.Trim().StartsWith('"'))
                        Ensure(rhs, lhs, kind);
                    else
                        Ensure(lhs, rhs, kind);
                }
                else
                {
                    Ensure(rest, Unquote(rest), kind);
                }
                continue;
            }

            if (line.StartsWith("activate ", StringComparison.OrdinalIgnoreCase))
            {
                var target = FirstWord(line[9..].Trim());
                if (target.Length > 0) items.Add(new SeqActivate(Ensure(target), true));
                continue;
            }
            if (line.StartsWith("deactivate ", StringComparison.OrdinalIgnoreCase))
            {
                var target = FirstWord(line[11..].Trim());
                if (target.Length > 0) items.Add(new SeqActivate(Ensure(target), false));
                continue;
            }

            if (line.StartsWith("==", StringComparison.Ordinal) && line.EndsWith("==", StringComparison.Ordinal) && line.Length > 4)
            {
                items.Add(new SeqDivider(line.Trim('=').Trim()));
                continue;
            }

            var noteMatch = SeqNoteRegex().Match(line);
            if (noteMatch.Success)
            {
                var placement = noteMatch.Groups[1].Value.ToLowerInvariant();
                var targets = noteMatch.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var noteText = noteMatch.Groups[3].Value.Trim();
                if (noteText.Length == 0 && i + 1 < lines.Count)
                {
                    // Multi-line note ... end note
                    var buf = new List<string>();
                    while (i + 1 < lines.Count)
                    {
                        i++;
                        if (lines[i].Equals("end note", StringComparison.OrdinalIgnoreCase)) break;
                        buf.Add(lines[i]);
                    }
                    noteText = string.Join('\n', buf);
                }
                if (targets.Length > 0 && noteText.Length > 0)
                {
                    var a = Ensure(targets[0]);
                    var b = targets.Length > 1 ? Ensure(targets[^1]) : a;
                    items.Add(new SeqNote(Math.Min(a, b), Math.Max(a, b), placement, ExpandNewlines(noteText)));
                }
                continue;
            }

            var first = FirstWord(line).ToLowerInvariant();
            if (first is "alt" or "opt" or "loop" or "par" or "group" or "critical" or "break")
            {
                var lbl = line.Length > first.Length ? line[first.Length..].Trim() : "";
                items.Add(new SeqFrameStart(first, lbl));
                continue;
            }
            if (first == "else")
            {
                var lbl = line.Length > 4 ? line[4..].Trim() : "";
                items.Add(new SeqFrameElse(lbl));
                continue;
            }
            if (first == "end")
            {
                items.Add(new SeqFrameEnd());
                continue;
            }

            var msgMatch = SeqMessageRegex().Match(line);
            if (msgMatch.Success)
            {
                var leftRaw = msgMatch.Groups[1].Value.Trim();
                var arrow = msgMatch.Groups[2].Value.Trim();
                var rightRaw = msgMatch.Groups[3].Value.Trim();
                var mods = msgMatch.Groups[4].Value.Trim();
                var label = ExpandNewlines(msgMatch.Groups[5].Value.Trim());

                var leftIdx = Ensure(leftRaw);
                var rightIdx = Ensure(rightRaw);
                var reversed = arrow.StartsWith('<') && !arrow.EndsWith('>');
                var from = reversed ? rightIdx : leftIdx;
                var to = reversed ? leftIdx : rightIdx;
                var dashed = arrow.Contains("--", StringComparison.Ordinal);
                var openArrow = arrow.Contains(">>", StringComparison.Ordinal) || arrow.Contains("<<", StringComparison.Ordinal);
                var lost = arrow.EndsWith('x') || arrow.StartsWith('x');
                var bidir = arrow.StartsWith('<') && arrow.EndsWith('>');
                if (autoNumber) label = $"{++msgNum}. {label}".TrimEnd();

                var act = mods.Contains("++", StringComparison.Ordinal);
                var deact = mods.Contains("--", StringComparison.Ordinal);
                items.Add(new SeqMsg(from, to, label, dashed, openArrow, lost, bidir, act, deact));
                if (act) items.Add(new SeqActivate(to, true));
                if (deact) items.Add(new SeqActivate(from, false));
            }
        }

        if (participants.Count == 0)
        {
            reason = "未解析到 PlantUML 时序图参与者或消息。";
            return false;
        }

        var n = participants.Count;
        const double pad = 28;
        const double headerH = 44;
        const double actorExtraH = 14;
        var hasActor = participants.Any(x => x.Kind == "actor");
        var topBoxH = hasActor ? headerH + actorExtraH : headerH;
        var titleH = string.IsNullOrWhiteSpace(title) ? 0 : 34;

        var boxW = new double[n];
        for (var i = 0; i < n; i++)
            boxW[i] = Math.Max(92, EstimateMultiLineWidth(participants[i].Label, 13) + 28);

        var cx = new double[n];
        cx[0] = pad + boxW[0] / 2.0;
        for (var i = 1; i < n; i++)
        {
            var gap = boxW[i - 1] / 2.0 + boxW[i] / 2.0 + 48;
            foreach (var item in items)
            {
                if (item is SeqMsg m && Math.Min(m.From, m.To) == i - 1 && Math.Max(m.From, m.To) == i)
                    gap = Math.Max(gap, EstimateMultiLineWidth(m.Label, 12) + 44);
            }
            cx[i] = cx[i - 1] + gap;
        }
        // Guarantee multi-hop message labels fit.
        foreach (var item in items)
        {
            if (item is not SeqMsg m || m.From == m.To) continue;
            var l = Math.Min(m.From, m.To);
            var r = Math.Max(m.From, m.To);
            var need = EstimateMultiLineWidth(m.Label, 12) + 48;
            var span = cx[r] - cx[l];
            if (need > span)
            {
                var extra = need - span;
                for (var k = r; k < n; k++) cx[k] += extra;
            }
        }

        var rightEdge = cx[^1] + boxW[^1] / 2.0;
        foreach (var item in items)
        {
            if (item is SeqMsg m && m.From == m.To)
                rightEdge = Math.Max(rightEdge, cx[m.From] + 54 + EstimateMultiLineWidth(m.Label, 12) + 16);
            else if (item is SeqNote note && note.Placement == "right of")
                rightEdge = Math.Max(rightEdge, cx[note.EndIdx] + 24 + EstimateMultiLineWidth(note.Text, 11.5) + 32);
        }

        var leftShift = 0.0;
        foreach (var item in items)
        {
            if (item is SeqNote note && note.Placement == "left of")
            {
                var nw = Math.Max(84, EstimateMultiLineWidth(note.Text, 11.5) + 24);
                var neededLeft = cx[note.StartIdx] - 20 - nw - pad;
                if (neededLeft < 0) leftShift = Math.Max(leftShift, -neededLeft);
            }
        }
        if (leftShift > 0)
        {
            for (var i = 0; i < n; i++) cx[i] += leftShift;
            rightEdge += leftShift;
        }

        // First pass: measure Y coordinates for all items, frames, and activation bars.
        var topY = pad + titleH;
        var lifelineTop = topY + topBoxH;
        var curY = lifelineTop + 26;

        var frameBoxes = new List<(string Kind, string Label, double Top, double Bottom, int Depth, List<(double Y, string Label)> Elses)>();
        var frameStack = new Stack<int>();
        var activations = new List<(int Idx, double Top, double Bottom)>();
        var activeStart = new Dictionary<int, Stack<double>>();
        var itemY = new double[items.Count];

        for (var i = 0; i < items.Count; i++)
        {
            itemY[i] = curY;
            switch (items[i])
            {
                case SeqMsg m when m.From == m.To:
                {
                    var lns = CountLines(m.Label);
                    curY += 46 + (lns - 1) * 15;
                    break;
                }
                case SeqMsg m:
                {
                    var lns = CountLines(m.Label);
                    curY += 38 + (lns - 1) * 15;
                    break;
                }
                case SeqNote note:
                {
                    var lns = CountLines(note.Text);
                    curY += 28 + lns * 16 + 14;
                    break;
                }
                case SeqDivider:
                    curY += 34;
                    break;
                case SeqFrameStart fs:
                {
                    var depth = frameStack.Count;
                    frameStack.Push(frameBoxes.Count);
                    frameBoxes.Add((fs.Kind, fs.Label, curY - 6, curY + 36, depth, []));
                    curY += 34;
                    break;
                }
                case SeqFrameElse fe:
                {
                    if (frameStack.Count > 0)
                        frameBoxes[frameStack.Peek()].Elses.Add((curY, fe.Label));
                    curY += 28;
                    break;
                }
                case SeqFrameEnd:
                {
                    if (frameStack.Count > 0)
                    {
                        var idx = frameStack.Pop();
                        var fb = frameBoxes[idx];
                        frameBoxes[idx] = fb with { Bottom = curY + 6 };
                    }
                    curY += 20;
                    break;
                }
                case SeqActivate act:
                {
                    if (act.Activate)
                    {
                        if (!activeStart.TryGetValue(act.ParticipantIdx, out var st))
                            activeStart[act.ParticipantIdx] = st = new Stack<double>();
                        st.Push(Math.Max(lifelineTop + 8, curY - 12));
                    }
                    else if (activeStart.TryGetValue(act.ParticipantIdx, out var st) && st.Count > 0)
                    {
                        activations.Add((act.ParticipantIdx, st.Pop(), Math.Max(lifelineTop + 20, curY - 8)));
                    }
                    break;
                }
            }
        }

        // Close any still-open frames or activations gracefully.
        while (frameStack.Count > 0)
        {
            var idx = frameStack.Pop();
            var fb = frameBoxes[idx];
            frameBoxes[idx] = fb with { Bottom = curY + 6 };
        }
        foreach (var (pIdx, st) in activeStart)
        {
            while (st.Count > 0)
                activations.Add((pIdx, st.Pop(), curY));
        }

        var lifelineBottom = curY + 14;
        var bottomBoxY = lifelineBottom;
        var canvasW = Math.Ceiling(rightEdge + pad);
        var canvasH = Math.Ceiling(bottomBoxY + topBoxH + pad);

        var sb = StartSvg(canvasW, canvasH, p.CanvasBg);
        if (!string.IsNullOrWhiteSpace(title))
            DrawTitle(sb, canvasW / 2.0, pad + 16, title, p);

        // Draw combined fragment frames behind lifelines/messages.
        var frameLeftBase = Math.Max(14, cx[0] - boxW[0] / 2.0 - 12);
        var frameRightBase = Math.Min(canvasW - 14, cx[^1] + boxW[^1] / 2.0 + 12);
        foreach (var fb in frameBoxes)
        {
            var inset = fb.Depth * 8;
            var fx = frameLeftBase + inset;
            var fw = Math.Max(120, (frameRightBase - inset) - fx);
            var fh = Math.Max(34, fb.Bottom - fb.Top);
            sb.Append($"<rect x=\"{F(fx)}\" y=\"{F(fb.Top)}\" width=\"{F(fw)}\" height=\"{F(fh)}\" rx=\"4\" fill=\"{p.FrameFill}\" fill-opacity=\"0.65\" stroke=\"{p.FrameStroke}\" stroke-width=\"1.2\" />");

            var tag = fb.Kind;
            var tabW = Math.Max(48, EstimateTextWidth(tag, 11) + 20);
            sb.Append($"<polygon points=\"{F(fx)},{F(fb.Top)} {F(fx + tabW)},{F(fb.Top)} {F(fx + tabW)},{F(fb.Top + 14)} {F(fx + tabW - 8)},{F(fb.Top + 21)} {F(fx)},{F(fb.Top + 21)}\" fill=\"{p.FrameHeaderFill}\" stroke=\"{p.FrameStroke}\" stroke-width=\"1\" />");
            DrawText(sb, fx + 8, fb.Top + 14.5, tag, 11, p.TextPrimary, bold: true);
            if (!string.IsNullOrWhiteSpace(fb.Label))
                DrawText(sb, fx + tabW + 10, fb.Top + 14.5, $"[{fb.Label}]", 11, p.TextSecondary);

            foreach (var (ey, elbl) in fb.Elses)
            {
                sb.Append($"<line x1=\"{F(fx)}\" y1=\"{F(ey)}\" x2=\"{F(fx + fw)}\" y2=\"{F(ey)}\" stroke=\"{p.FrameStroke}\" stroke-width=\"1\" stroke-dasharray=\"5,4\" />");
                if (!string.IsNullOrWhiteSpace(elbl))
                    DrawText(sb, fx + 10, ey + 15, $"[{elbl}]", 11, p.TextSecondary);
            }
        }

        // Lifelines
        for (var i = 0; i < n; i++)
        {
            sb.Append($"<line x1=\"{F(cx[i])}\" y1=\"{F(lifelineTop)}\" x2=\"{F(cx[i])}\" y2=\"{F(lifelineBottom)}\" stroke=\"{p.LineStroke}\" stroke-width=\"1.2\" stroke-dasharray=\"6,4\" />");
        }

        // Activation bars
        foreach (var (pIdx, aTop, aBot) in activations)
        {
            var ah = Math.Max(14, aBot - aTop);
            sb.Append($"<rect x=\"{F(cx[pIdx] - 5)}\" y=\"{F(aTop)}\" width=\"10\" height=\"{F(ah)}\" rx=\"2\" fill=\"{p.ActivationFill}\" stroke=\"{p.ActivationStroke}\" stroke-width=\"1\" />");
        }

        // Top & bottom participant glyphs
        for (var i = 0; i < n; i++)
        {
            DrawSequenceParticipant(sb, participants[i], cx[i], topY, boxW[i], topBoxH, p);
            DrawSequenceParticipant(sb, participants[i], cx[i], bottomBoxY, boxW[i], topBoxH, p);
        }

        // Messages, notes, dividers
        for (var i = 0; i < items.Count; i++)
        {
            var y = itemY[i];
            switch (items[i])
            {
                case SeqMsg m when m.From == m.To:
                {
                    var x0 = cx[m.From];
                    var loopW = 42.0;
                    var lns = SplitLines(m.Label);
                    var arrowY1 = y + 4 + (lns.Length - 1) * 14;
                    var arrowY2 = arrowY1 + 22;
                    var dash = m.Dashed ? " stroke-dasharray=\"6,4\"" : "";
                    sb.Append($"<polyline points=\"{F(x0)},{F(arrowY1)} {F(x0 + loopW)},{F(arrowY1)} {F(x0 + loopW)},{F(arrowY2)} {F(x0 + 4)},{F(arrowY2)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.6\"{dash} />");
                    DrawArrowHead(sb, x0 + loopW, arrowY2, x0 + 2, arrowY2, p.ArrowAccent, m.OpenArrow);
                    DrawMultiLineText(sb, x0 + loopW + 8, arrowY1 + 8, lns, 12, p.TextPrimary, anchor: "start");
                    break;
                }
                case SeqMsg m:
                {
                    var x1 = cx[m.From];
                    var x2 = cx[m.To];
                    var dir = x2 >= x1 ? 1.0 : -1.0;
                    var lns = SplitLines(m.Label);
                    var arrowY = y + 12 + (lns.Length - 1) * 15;
                    var dash = m.Dashed ? " stroke-dasharray=\"6,4\"" : "";
                    var endX = m.Lost ? x2 - dir * 12 : x2 - dir * 2;
                    sb.Append($"<line x1=\"{F(x1)}\" y1=\"{F(arrowY)}\" x2=\"{F(endX)}\" y2=\"{F(arrowY)}\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.6\"{dash} />");
                    if (m.Lost)
                    {
                        sb.Append($"<line x1=\"{F(endX - 5)}\" y1=\"{F(arrowY - 5)}\" x2=\"{F(endX + 5)}\" y2=\"{F(arrowY + 5)}\" stroke=\"#F87171\" stroke-width=\"2\" />");
                        sb.Append($"<line x1=\"{F(endX - 5)}\" y1=\"{F(arrowY + 5)}\" x2=\"{F(endX + 5)}\" y2=\"{F(arrowY - 5)}\" stroke=\"#F87171\" stroke-width=\"2\" />");
                    }
                    else
                    {
                        DrawArrowHead(sb, x1, arrowY, x2, arrowY, p.ArrowAccent, m.OpenArrow);
                    }
                    if (m.Bidirectional)
                        DrawArrowHead(sb, x2, arrowY, x1, arrowY, p.ArrowAccent, m.OpenArrow);
                    if (lns.Length > 0 && !(lns.Length == 1 && lns[0].Length == 0))
                        DrawMultiLineText(sb, (x1 + x2) / 2.0, arrowY - 7 - (lns.Length - 1) * 15, lns, 12, p.TextPrimary, anchor: "middle");
                    break;
                }
                case SeqNote note:
                {
                    var lns = SplitLines(note.Text);
                    var nw = Math.Max(84, EstimateMultiLineWidth(note.Text, 11.5) + 26);
                    var nh = 16 + lns.Length * 16;
                    var nx = note.Placement switch
                    {
                        "left of" => cx[note.StartIdx] - 18 - nw,
                        "right of" => cx[note.EndIdx] + 18,
                        _ => (cx[note.StartIdx] + cx[note.EndIdx]) / 2.0 - nw / 2.0
                    };
                    nx = Math.Clamp(nx, 10, Math.Max(10, canvasW - nw - 10));
                    DrawStickyNote(sb, nx, y, nw, nh, lns, p);
                    break;
                }
                case SeqDivider div:
                {
                    var dy = y + 12;
                    sb.Append($"<line x1=\"{F(frameLeftBase)}\" y1=\"{F(dy)}\" x2=\"{F(frameRightBase)}\" y2=\"{F(dy)}\" stroke=\"{p.FrameStroke}\" stroke-width=\"1.4\" />");
                    sb.Append($"<line x1=\"{F(frameLeftBase)}\" y1=\"{F(dy + 3)}\" x2=\"{F(frameRightBase)}\" y2=\"{F(dy + 3)}\" stroke=\"{p.FrameStroke}\" stroke-width=\"1.4\" />");
                    var lw = Math.Max(60, EstimateTextWidth(div.Label, 11.5) + 22);
                    var lx = canvasW / 2.0 - lw / 2.0;
                    sb.Append($"<rect x=\"{F(lx)}\" y=\"{F(dy - 10)}\" width=\"{F(lw)}\" height=\"22\" rx=\"4\" fill=\"{p.FrameHeaderFill}\" stroke=\"{p.FrameStroke}\" stroke-width=\"1\" />");
                    DrawText(sb, canvasW / 2.0, dy + 5, div.Label, 11.5, p.TextPrimary, anchor: "middle", bold: true);
                    break;
                }
            }
        }

        svg = FinishSvg(sb);
        return true;
    }

    private static void DrawSequenceParticipant(StringBuilder sb, SeqParticipant part, double centerX, double topY, double w, double totalH, Palette p)
    {
        if (part.Kind == "actor")
        {
            var headCy = topY + 10;
            sb.Append($"<circle cx=\"{F(centerX)}\" cy=\"{F(headCy)}\" r=\"7\" fill=\"{p.BoxFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
            sb.Append($"<line x1=\"{F(centerX)}\" y1=\"{F(headCy + 7)}\" x2=\"{F(centerX)}\" y2=\"{F(headCy + 22)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
            sb.Append($"<line x1=\"{F(centerX - 11)}\" y1=\"{F(headCy + 13)}\" x2=\"{F(centerX + 11)}\" y2=\"{F(headCy + 13)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
            sb.Append($"<line x1=\"{F(centerX)}\" y1=\"{F(headCy + 22)}\" x2=\"{F(centerX - 9)}\" y2=\"{F(headCy + 34)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
            sb.Append($"<line x1=\"{F(centerX)}\" y1=\"{F(headCy + 22)}\" x2=\"{F(centerX + 9)}\" y2=\"{F(headCy + 34)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
            DrawText(sb, centerX, topY + totalH - 6, part.Label, 12.5, p.TextPrimary, anchor: "middle", bold: true);
            return;
        }

        var boxH = 38.0;
        var y = topY + (totalH - boxH) / 2.0;
        var x = centerX - w / 2.0;
        if (part.Kind == "database")
        {
            DrawCylinder(sb, x, y - 2, w, boxH + 4, p.BoxFill, p.InterfaceAccent, part.Label, p.TextPrimary);
            return;
        }

        sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(boxH)}\" rx=\"6\" fill=\"{p.BoxFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
        var lns = SplitLines(part.Label);
        var textY = y + boxH / 2.0 + 4.5 - (lns.Length - 1) * 7.5;
        DrawMultiLineText(sb, centerX, textY, lns, 13, p.TextPrimary, anchor: "middle", bold: true);
    }

    // ───────────────────────── 2. Class Diagrams ─────────────────────────

    private sealed class ClassNode(string id)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = id;
        public string Kind { get; set; } = "class";
        public string? Stereotype { get; set; }
        public string? Package { get; set; }
        public List<string> Fields { get; } = [];
        public List<string> Methods { get; } = [];
    }

    private enum ClassRelKind { Association, Dependency, Inheritance, Realization, Composition, Aggregation }

    private sealed record ClassRel(string From, string To, ClassRelKind Kind, bool Dashed, string Label, string LeftCard, string RightCard);

    private static bool TryRenderClass(List<string> lines, string? title, bool leftToRight, Palette p, out string svg, out string reason)
    {
        svg = "";
        reason = "";
        var nodes = new Dictionary<string, ClassNode>(StringComparer.Ordinal);
        var order = new List<ClassNode>();
        var rels = new List<ClassRel>();
        var packageStack = new Stack<string>();
        ClassNode? openClass = null;

        ClassNode Ensure(string id, string? name = null, string? kind = null)
        {
            var key = Unquote(id);
            if (!nodes.TryGetValue(key, out var node))
            {
                node = new ClassNode(key)
                {
                    Name = string.IsNullOrWhiteSpace(name) ? key : Unquote(name),
                    Kind = kind ?? "class",
                    Package = packageStack.Count > 0 ? packageStack.Peek() : null
                };
                nodes[key] = node;
                order.Add(node);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(name)) node.Name = Unquote(name);
                if (!string.IsNullOrWhiteSpace(kind)) node.Kind = kind;
                if (node.Package is null && packageStack.Count > 0) node.Package = packageStack.Peek();
            }
            return node;
        }

        void AddMember(ClassNode target, string member)
        {
            var m = member.Trim();
            if (m.Length == 0 || m is "--" or "==" or "..") return;
            if (m.Contains('(')) target.Methods.Add(m);
            else target.Fields.Add(m);
        }

        foreach (var line in lines)
        {
            if (openClass is not null)
            {
                if (line == "}")
                {
                    openClass = null;
                    continue;
                }
                if (line.EndsWith('}'))
                {
                    AddMember(openClass, line[..^1]);
                    openClass = null;
                    continue;
                }
                AddMember(openClass, line);
                continue;
            }

            if (line == "}")
            {
                if (packageStack.Count > 0) packageStack.Pop();
                continue;
            }

            var pkgMatch = PackageOpenRegex().Match(line);
            if (pkgMatch.Success)
            {
                packageStack.Push(Unquote(pkgMatch.Groups[2].Value.Trim()));
                continue;
            }

            var declMatch = ClassDeclRegex().Match(line);
            if (declMatch.Success)
            {
                var rawKind = declMatch.Groups[1].Value.Trim().ToLowerInvariant();
                var kind = rawKind.StartsWith("abstract", StringComparison.Ordinal) ? "abstract" : rawKind;
                var namePart = declMatch.Groups[2].Value.Trim();
                var aliasPart = declMatch.Groups[3].Value.Trim();
                var stereo = declMatch.Groups[4].Value.Trim();
                var opensBlock = declMatch.Groups[5].Value.Contains('{');

                var id = aliasPart.Length > 0 ? Unquote(aliasPart) : Unquote(namePart);
                var node = Ensure(id, Unquote(namePart), kind);
                if (stereo.Length > 0) node.Stereotype = stereo;
                if (opensBlock && !line.EndsWith('}')) openClass = node;
                continue;
            }

            var relMatch = ClassRelRegex().Match(line);
            if (relMatch.Success)
            {
                var lhs = Unquote(relMatch.Groups[1].Value.Trim());
                var leftCard = Unquote(relMatch.Groups[2].Value.Trim());
                var arrow = relMatch.Groups[3].Value.Trim();
                var rightCard = Unquote(relMatch.Groups[4].Value.Trim());
                var rhs = Unquote(relMatch.Groups[5].Value.Trim());
                var label = ExpandNewlines(relMatch.Groups[6].Value.Trim());

                Ensure(lhs);
                Ensure(rhs);

                var (from, to, rKind, dashed) = ParseClassArrow(lhs, rhs, arrow);
                rels.Add(new ClassRel(from, to, rKind, dashed, label, leftCard, rightCard));
                continue;
            }

            // Inline member syntax: ClassName : +member
            var colonIdx = line.IndexOf(':');
            if (colonIdx > 0 && !line.Contains("->", StringComparison.Ordinal) && !line.Contains("--", StringComparison.Ordinal))
            {
                var lhs = line[..colonIdx].Trim();
                var member = line[(colonIdx + 1)..].Trim();
                if (lhs.Length > 0 && !lhs.Contains(' ') && member.Length > 0 && nodes.TryGetValue(Unquote(lhs), out var target))
                    AddMember(target, member);
            }
        }

        if (order.Count == 0)
        {
            reason = "未解析到 PlantUML 类或关系定义。";
            return false;
        }

        // Compute box sizes
        var sizes = new Dictionary<string, (double W, double H, double HeaderH, double FieldsH)>(StringComparer.Ordinal);
        foreach (var node in order)
        {
            var stereoText = node.Stereotype is { Length: > 0 } s
                ? $"«{s}»"
                : node.Kind is "interface" or "abstract" or "enum" ? $"«{node.Kind}»" : null;
            var maxW = EstimateTextWidth(node.Name, 13.5) + 32;
            if (stereoText is not null) maxW = Math.Max(maxW, EstimateTextWidth(stereoText, 10.5) + 24);
            foreach (var f in node.Fields) maxW = Math.Max(maxW, EstimateTextWidth(f, 11.5) + 26);
            foreach (var m in node.Methods) maxW = Math.Max(maxW, EstimateTextWidth(m, 11.5) + 26);
            var w = Math.Max(128, maxW);
            var headerH = stereoText is not null ? 44.0 : 32.0;
            var fieldsH = node.Fields.Count > 0 ? node.Fields.Count * 17.0 + 12 : (node.Methods.Count > 0 ? 8 : 0);
            var methodsH = node.Methods.Count > 0 ? node.Methods.Count * 17.0 + 12 : 0;
            var h = headerH + fieldsH + methodsH + (node.Fields.Count == 0 && node.Methods.Count == 0 ? 12 : 0);
            sizes[node.Id] = (w, h, headerH, fieldsH);
        }

        // Layered DAG layout (parent/base on top for inheritance/realization, From -> To otherwise)
        var dagEdges = rels.Select(r => r.Kind is ClassRelKind.Inheritance or ClassRelKind.Realization
            ? (r.To, r.From) // base class above derived class
            : (r.From, r.To)).ToList();

        var positions = LayoutLayeredBoxes(
            order.Select(n => n.Id).ToList(),
            id => (sizes[id].W, sizes[id].H),
            dagEdges,
            horizontal: leftToRight,
            titleOffset: string.IsNullOrWhiteSpace(title) ? 0 : 34,
            out var canvasW,
            out var canvasH);

        var sb = StartSvg(canvasW, canvasH, p.CanvasBg);
        if (!string.IsNullOrWhiteSpace(title))
            DrawTitle(sb, canvasW / 2.0, 26, title, p);

        // Draw package containers around member nodes
        foreach (var group in order.Where(n => !string.IsNullOrEmpty(n.Package)).GroupBy(n => n.Package!))
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var n in group)
            {
                var (x, y) = positions[n.Id];
                var (w, h, _, _) = sizes[n.Id];
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x + w); maxY = Math.Max(maxY, y + h);
            }
            var gx = minX - 16;
            var gy = minY - 30;
            var gw = (maxX - minX) + 32;
            var gh = (maxY - minY) + 46;
            var tabW = Math.Max(68, EstimateTextWidth(group.Key, 11) + 20);
            sb.Append($"<rect x=\"{F(gx)}\" y=\"{F(gy)}\" width=\"{F(tabW)}\" height=\"20\" rx=\"3\" fill=\"{p.FrameHeaderFill}\" stroke=\"{p.GroupStroke}\" stroke-width=\"1.2\" />");
            DrawText(sb, gx + 8, gy + 14, group.Key, 11, p.TextSecondary, bold: true);
            sb.Append($"<rect x=\"{F(gx)}\" y=\"{F(gy + 18)}\" width=\"{F(gw)}\" height=\"{F(gh - 18)}\" rx=\"4\" fill=\"{p.GroupFill}\" fill-opacity=\"0.55\" stroke=\"{p.GroupStroke}\" stroke-width=\"1.2\" />");
        }

        // Draw relationships
        foreach (var rel in rels)
        {
            var (x1, y1) = positions[rel.From];
            var (w1, h1, _, _) = sizes[rel.From];
            var (x2, y2) = positions[rel.To];
            var (w2, h2, _, _) = sizes[rel.To];

            var (sx, sy, tx, ty) = ConnectRects(x1, y1, w1, h1, x2, y2, w2, h2);
            var dash = rel.Dashed ? " stroke-dasharray=\"6,4\"" : "";
            var midX = (sx + tx) / 2.0;
            var midY = (sy + ty) / 2.0;

            sb.Append($"<line x1=\"{F(sx)}\" y1=\"{F(sy)}\" x2=\"{F(tx)}\" y2=\"{F(ty)}\" stroke=\"{p.LineStroke}\" stroke-width=\"1.5\"{dash} />");

            switch (rel.Kind)
            {
                case ClassRelKind.Inheritance:
                case ClassRelKind.Realization:
                    DrawHollowTriangle(sb, sx, sy, tx, ty, p.CanvasBg, p.ArrowAccent);
                    break;
                case ClassRelKind.Composition:
                    DrawDiamondHead(sb, tx, ty, sx, sy, p.ArrowAccent, p.ArrowAccent);
                    break;
                case ClassRelKind.Aggregation:
                    DrawDiamondHead(sb, tx, ty, sx, sy, p.CanvasBg, p.ArrowAccent);
                    break;
                case ClassRelKind.Dependency:
                case ClassRelKind.Association:
                    DrawArrowHead(sb, sx, sy, tx, ty, p.ArrowAccent, open: true);
                    break;
            }

            if (!string.IsNullOrWhiteSpace(rel.Label))
                DrawLabelPill(sb, midX, midY, rel.Label, p);
        }

        // Draw class boxes
        foreach (var node in order)
        {
            var (x, y) = positions[node.Id];
            var (w, h, headerH, fieldsH) = sizes[node.Id];
            var stroke = node.Kind switch
            {
                "interface" => p.InterfaceAccent,
                "abstract" => p.AbstractAccent,
                "enum" => p.EnumAccent,
                _ => p.BoxStroke
            };
            sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(w)}\" height=\"{F(h)}\" rx=\"6\" fill=\"{p.BoxFill}\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
            sb.Append($"<rect x=\"{F(x + 1)}\" y=\"{F(y + 1)}\" width=\"{F(w - 2)}\" height=\"{F(headerH - 1)}\" rx=\"5\" fill=\"{p.HeaderFill}\" />");
            sb.Append($"<line x1=\"{F(x)}\" y1=\"{F(y + headerH)}\" x2=\"{F(x + w)}\" y2=\"{F(y + headerH)}\" stroke=\"{stroke}\" stroke-width=\"1.1\" />");

            var stereoText = node.Stereotype is { Length: > 0 } s
                ? $"«{s}»"
                : node.Kind is "interface" or "abstract" or "enum" ? $"«{node.Kind}»" : null;
            if (stereoText is not null)
            {
                DrawText(sb, x + w / 2.0, y + 15, stereoText, 10.5, stroke, anchor: "middle");
                DrawText(sb, x + w / 2.0, y + 33, node.Name, 13.5, p.TextPrimary, anchor: "middle", bold: true, italic: node.Kind == "abstract");
            }
            else
            {
                DrawText(sb, x + w / 2.0, y + 21, node.Name, 13.5, p.TextPrimary, anchor: "middle", bold: true);
            }

            var cy = y + headerH + 16;
            foreach (var field in node.Fields)
            {
                DrawText(sb, x + 11, cy, field, 11.5, p.TextSecondary);
                cy += 17;
            }
            if (node.Methods.Count > 0)
            {
                var divY = y + headerH + fieldsH;
                sb.Append($"<line x1=\"{F(x)}\" y1=\"{F(divY)}\" x2=\"{F(x + w)}\" y2=\"{F(divY)}\" stroke=\"{p.GroupStroke}\" stroke-width=\"1\" />");
                cy = divY + 16;
                foreach (var method in node.Methods)
                {
                    DrawText(sb, x + 11, cy, method, 11.5, p.TextPrimary);
                    cy += 17;
                }
            }
        }

        svg = FinishSvg(sb);
        return true;
    }

    private static (string From, string To, ClassRelKind Kind, bool Dashed) ParseClassArrow(string lhs, string rhs, string arrow)
    {
        var dashed = arrow.Contains("..", StringComparison.Ordinal);
        if (arrow.StartsWith("<|", StringComparison.Ordinal))
            return (rhs, lhs, dashed ? ClassRelKind.Realization : ClassRelKind.Inheritance, dashed);
        if (arrow.EndsWith("|>", StringComparison.Ordinal))
            return (lhs, rhs, dashed ? ClassRelKind.Realization : ClassRelKind.Inheritance, dashed);
        if (arrow.StartsWith('*'))
            return (lhs, rhs, ClassRelKind.Composition, dashed);
        if (arrow.EndsWith('*'))
            return (rhs, lhs, ClassRelKind.Composition, dashed);
        if (arrow.StartsWith('o'))
            return (lhs, rhs, ClassRelKind.Aggregation, dashed);
        if (arrow.EndsWith('o'))
            return (rhs, lhs, ClassRelKind.Aggregation, dashed);
        if (arrow.StartsWith('<') && !arrow.EndsWith('>'))
            return (rhs, lhs, dashed ? ClassRelKind.Dependency : ClassRelKind.Association, dashed);
        return (lhs, rhs, dashed ? ClassRelKind.Dependency : ClassRelKind.Association, dashed);
    }

    // ───────────────────────── 3. Activity Diagrams ─────────────────────────

    private abstract class ActNode
    {
        public double W { get; set; }
        public double H { get; set; }
        public double EntryX { get; set; }
    }

    private sealed class ActSeq(List<ActNode> children) : ActNode { public List<ActNode> Children { get; } = children; }
    private sealed class ActStart : ActNode;
    private sealed class ActStop : ActNode;
    private sealed class ActAction(string text) : ActNode { public string Text { get; } = text; }
    private sealed class ActIf(string condition, string thenLabel, ActSeq thenBranch, string elseLabel, ActSeq? elseBranch) : ActNode
    {
        public string Condition { get; } = condition;
        public string ThenLabel { get; } = thenLabel;
        public ActSeq ThenBranch { get; } = thenBranch;
        public string ElseLabel { get; } = elseLabel;
        public ActSeq? ElseBranch { get; } = elseBranch;
    }
    private sealed class ActWhile(string condition, string yesLabel, string noLabel, ActSeq body) : ActNode
    {
        public string Condition { get; } = condition;
        public string YesLabel { get; } = yesLabel;
        public string NoLabel { get; } = noLabel;
        public ActSeq Body { get; } = body;
    }
    private sealed class ActFork(List<ActSeq> branches) : ActNode { public List<ActSeq> Branches { get; } = branches; }
    private sealed class ActPartition(string title, ActSeq body) : ActNode
    {
        public string Title { get; } = title;
        public ActSeq Body { get; } = body;
    }

    private static bool TryRenderActivity(List<string> lines, string? title, Palette p, out string svg, out string reason)
    {
        svg = "";
        reason = "";
        var idx = 0;
        var root = ParseActivityBlock(lines, ref idx, stopTokens: []);
        if (root.Children.Count == 0)
        {
            reason = "未解析到 PlantUML 活动图节点。";
            return false;
        }

        MeasureAct(root);
        const double pad = 32;
        var titleH = string.IsNullOrWhiteSpace(title) ? 0 : 34;
        var canvasW = Math.Ceiling(Math.Max(220, root.W + pad * 2));
        var canvasH = Math.Ceiling(Math.Max(140, root.H + pad * 2 + titleH));

        var sb = StartSvg(canvasW, canvasH, p.CanvasBg);
        if (!string.IsNullOrWhiteSpace(title))
            DrawTitle(sb, canvasW / 2.0, pad + 12, title, p);

        var startX = (canvasW - root.W) / 2.0;
        DrawAct(sb, root, startX, pad + titleH, p);

        svg = FinishSvg(sb);
        return true;
    }

    private static ActSeq ParseActivityBlock(List<string> lines, ref int idx, string[] stopTokens)
    {
        var list = new List<ActNode>();
        while (idx < lines.Count)
        {
            var line = lines[idx];
            var first = FirstWord(line).ToLowerInvariant();
            if (stopTokens.Any(tok =>
                line.Equals(tok, StringComparison.OrdinalIgnoreCase) ||
                first.Equals(tok, StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(tok + " ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(tok + "(", StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            if (line.Equals("start", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new ActStart());
                idx++;
                continue;
            }
            if (line.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("end", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("kill", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new ActStop());
                idx++;
                continue;
            }
            if (line.StartsWith(':'))
            {
                var buf = new StringBuilder(line[1..]);
                while (idx + 1 < lines.Count && !EndsAction(buf.ToString()))
                {
                    idx++;
                    buf.Append('\n').Append(lines[idx]);
                }
                var text = buf.ToString().TrimEnd();
                if (text.Length > 0 && text[^1] is ';' or '|' or '<' or '>' or '/' or ']' or '}')
                    text = text[..^1];
                list.Add(new ActAction(ExpandNewlines(text.Trim())));
                idx++;
                continue;
            }

            var ifMatch = ActIfRegex().Match(line);
            if (ifMatch.Success)
            {
                var cond = ExpandNewlines(ifMatch.Groups[1].Value.Trim());
                var thenLbl = ifMatch.Groups[2].Value.Trim();
                if (thenLbl.Length == 0) thenLbl = "yes";
                idx++;
                var thenSeq = ParseActivityBlock(lines, ref idx, ["elseif", "else", "endif"]);
                ActSeq? elseSeq = null;
                var elseLbl = "no";

                if (idx < lines.Count && lines[idx].StartsWith("elseif", StringComparison.OrdinalIgnoreCase))
                {
                    // Treat elseif recursively as a nested ActIf inside the else branch!
                    var nested = ParseElseIfChain(lines, ref idx);
                    elseSeq = new ActSeq([nested]);
                }
                else if (idx < lines.Count && lines[idx].StartsWith("else", StringComparison.OrdinalIgnoreCase))
                {
                    var em = ActElseRegex().Match(lines[idx]);
                    if (em.Success && em.Groups[1].Value.Trim().Length > 0)
                        elseLbl = em.Groups[1].Value.Trim();
                    idx++;
                    elseSeq = ParseActivityBlock(lines, ref idx, ["endif"]);
                }
                if (idx < lines.Count && lines[idx].Equals("endif", StringComparison.OrdinalIgnoreCase))
                    idx++;

                list.Add(new ActIf(cond, thenLbl, thenSeq, elseLbl, elseSeq));
                continue;
            }

            var whileMatch = ActWhileRegex().Match(line);
            if (whileMatch.Success)
            {
                var cond = ExpandNewlines(whileMatch.Groups[1].Value.Trim());
                var yesLbl = whileMatch.Groups[2].Value.Trim();
                if (yesLbl.Length == 0) yesLbl = "yes";
                idx++;
                var body = ParseActivityBlock(lines, ref idx, ["endwhile"]);
                var noLbl = "no";
                if (idx < lines.Count && lines[idx].StartsWith("endwhile", StringComparison.OrdinalIgnoreCase))
                {
                    var ew = ActEndWhileRegex().Match(lines[idx]);
                    if (ew.Success && ew.Groups[1].Value.Trim().Length > 0)
                        noLbl = ew.Groups[1].Value.Trim();
                    idx++;
                }
                list.Add(new ActWhile(cond, yesLbl, noLbl, body));
                continue;
            }

            if (line.Equals("repeat", StringComparison.OrdinalIgnoreCase))
            {
                idx++;
                var body = ParseActivityBlock(lines, ref idx, ["repeat while"]);
                var cond = "repeat?";
                var yesLbl = "yes";
                if (idx < lines.Count && lines[idx].StartsWith("repeat while", StringComparison.OrdinalIgnoreCase))
                {
                    var rw = ActWhileRegex().Match(lines[idx][7..]);
                    if (rw.Success)
                    {
                        cond = ExpandNewlines(rw.Groups[1].Value.Trim());
                        if (rw.Groups[2].Value.Trim().Length > 0) yesLbl = rw.Groups[2].Value.Trim();
                    }
                    idx++;
                }
                list.Add(new ActWhile(cond, yesLbl, "done", body));
                continue;
            }

            if (line.Equals("fork", StringComparison.OrdinalIgnoreCase))
            {
                idx++;
                var branches = new List<ActSeq>();
                while (idx < lines.Count)
                {
                    branches.Add(ParseActivityBlock(lines, ref idx, ["fork again", "end fork", "end merge"]));
                    if (idx < lines.Count && lines[idx].Equals("fork again", StringComparison.OrdinalIgnoreCase))
                    {
                        idx++;
                        continue;
                    }
                    if (idx < lines.Count && (lines[idx].Equals("end fork", StringComparison.OrdinalIgnoreCase) ||
                                              lines[idx].Equals("end merge", StringComparison.OrdinalIgnoreCase)))
                    {
                        idx++;
                    }
                    break;
                }
                if (branches.Count > 0) list.Add(new ActFork(branches));
                continue;
            }

            var partMatch = ActPartitionRegex().Match(line);
            if (partMatch.Success)
            {
                var pTitle = Unquote(partMatch.Groups[1].Value.Trim());
                idx++;
                var body = ParseActivityBlock(lines, ref idx, ["}"]);
                if (idx < lines.Count && lines[idx] == "}") idx++;
                list.Add(new ActPartition(pTitle, body));
                continue;
            }

            // Skip notes or unrecognized activity directives cleanly
            if (line.StartsWith("note ", StringComparison.OrdinalIgnoreCase))
            {
                if (!line.Contains(':'))
                {
                    while (idx + 1 < lines.Count && !lines[idx].Equals("end note", StringComparison.OrdinalIgnoreCase))
                        idx++;
                }
                idx++;
                continue;
            }

            idx++;
        }
        return new ActSeq(list);
    }

    private static ActIf ParseElseIfChain(List<string> lines, ref int idx)
    {
        var line = lines[idx];
        var m = ActElseIfRegex().Match(line);
        var cond = m.Success ? ExpandNewlines(m.Groups[1].Value.Trim()) : "condition?";
        var thenLbl = m.Success && m.Groups[2].Value.Trim().Length > 0 ? m.Groups[2].Value.Trim() : "yes";
        idx++;
        var thenSeq = ParseActivityBlock(lines, ref idx, ["elseif", "else", "endif"]);
        ActSeq? elseSeq = null;
        var elseLbl = "no";
        if (idx < lines.Count && lines[idx].StartsWith("elseif", StringComparison.OrdinalIgnoreCase))
        {
            elseSeq = new ActSeq([ParseElseIfChain(lines, ref idx)]);
        }
        else if (idx < lines.Count && lines[idx].StartsWith("else", StringComparison.OrdinalIgnoreCase))
        {
            var em = ActElseRegex().Match(lines[idx]);
            if (em.Success && em.Groups[1].Value.Trim().Length > 0) elseLbl = em.Groups[1].Value.Trim();
            idx++;
            elseSeq = ParseActivityBlock(lines, ref idx, ["endif"]);
        }
        return new ActIf(cond, thenLbl, thenSeq, elseLbl, elseSeq);
    }

    private static bool EndsAction(string text)
    {
        var trimmed = text.TrimEnd();
        return trimmed.Length > 0 && trimmed[^1] is ';' or '|' or '<' or '>' or '/' or ']' or '}';
    }

    private const double ActGapY = 26;

    private static void MeasureAct(ActNode node)
    {
        switch (node)
        {
            case ActStart:
            case ActStop:
                node.W = 28; node.H = 28; node.EntryX = 14;
                break;
            case ActAction a:
            {
                var lns = SplitLines(a.Text);
                node.W = Math.Max(110, EstimateMultiLineWidth(a.Text, 12.5) + 32);
                node.H = Math.Max(36, lns.Length * 17 + 18);
                node.EntryX = node.W / 2.0;
                break;
            }
            case ActSeq seq:
            {
                if (seq.Children.Count == 0)
                {
                    seq.W = 40; seq.H = 16; seq.EntryX = 20;
                    break;
                }
                double maxLeft = 0, maxRight = 0, totalH = 0;
                for (var i = 0; i < seq.Children.Count; i++)
                {
                    var ch = seq.Children[i];
                    MeasureAct(ch);
                    maxLeft = Math.Max(maxLeft, ch.EntryX);
                    maxRight = Math.Max(maxRight, ch.W - ch.EntryX);
                    totalH += ch.H + (i > 0 ? ActGapY : 0);
                }
                seq.W = maxLeft + maxRight;
                seq.H = totalH;
                seq.EntryX = maxLeft;
                break;
            }
            case ActIf branch:
            {
                MeasureAct(branch.ThenBranch);
                if (branch.ElseBranch is not null) MeasureAct(branch.ElseBranch);
                var dw = Math.Max(92, EstimateMultiLineWidth(branch.Condition, 11.5) + 40);
                var dh = Math.Max(46, CountLines(branch.Condition) * 15 + 28);
                var leftW = Math.Max(80, branch.ThenBranch.W);
                var rightW = branch.ElseBranch is not null ? Math.Max(80, branch.ElseBranch.W) : 70;
                const double colGap = 44;
                var branchesW = leftW + colGap + rightW;
                var branchesH = Math.Max(branch.ThenBranch.H, branch.ElseBranch?.H ?? 24);
                branch.W = Math.Max(dw + 24, branchesW);
                branch.H = dh + 30 + branchesH + 26;
                branch.EntryX = leftW + colGap / 2.0;
                if (branch.W > branchesW)
                    branch.EntryX = branch.W / 2.0;
                break;
            }
            case ActWhile loop:
            {
                MeasureAct(loop.Body);
                var dw = Math.Max(92, EstimateMultiLineWidth(loop.Condition, 11.5) + 40);
                var dh = Math.Max(46, CountLines(loop.Condition) * 15 + 28);
                const double loopRail = 44;
                var innerW = Math.Max(dw, loop.Body.W);
                loop.W = innerW + loopRail;
                loop.H = dh + ActGapY + loop.Body.H + 26;
                loop.EntryX = innerW / 2.0;
                break;
            }
            case ActFork fork:
            {
                double totalW = 0, maxH = 0;
                for (var i = 0; i < fork.Branches.Count; i++)
                {
                    MeasureAct(fork.Branches[i]);
                    totalW += fork.Branches[i].W + (i > 0 ? 32 : 0);
                    maxH = Math.Max(maxH, fork.Branches[i].H);
                }
                fork.W = Math.Max(100, totalW);
                fork.H = 12 + ActGapY + maxH + ActGapY + 12;
                fork.EntryX = fork.W / 2.0;
                break;
            }
            case ActPartition part:
            {
                MeasureAct(part.Body);
                var titleW = EstimateTextWidth(part.Title, 11.5) + 32;
                part.W = Math.Max(titleW, part.Body.W + 32);
                part.H = part.Body.H + 46;
                part.EntryX = (part.W - part.Body.W) / 2.0 + part.Body.EntryX;
                break;
            }
        }
    }

    private static void DrawAct(StringBuilder sb, ActNode node, double x, double y, Palette p)
    {
        var cx = x + node.EntryX;
        switch (node)
        {
            case ActStart:
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + 14)}\" r=\"10\" fill=\"{p.AccentNodeFill}\" />");
                break;
            case ActStop:
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + 14)}\" r=\"11\" fill=\"none\" stroke=\"{p.AccentNodeFill}\" stroke-width=\"2\" />");
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + 14)}\" r=\"6\" fill=\"{p.AccentNodeFill}\" />");
                break;
            case ActAction a:
            {
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(a.W)}\" height=\"{F(a.H)}\" rx=\"10\" fill=\"{p.BoxFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                var lns = SplitLines(a.Text);
                var ty = y + a.H / 2.0 + 4.5 - (lns.Length - 1) * 8.5;
                DrawMultiLineText(sb, cx, ty, lns, 12.5, p.TextPrimary, anchor: "middle");
                break;
            }
            case ActSeq seq:
            {
                var cy = y;
                for (var i = 0; i < seq.Children.Count; i++)
                {
                    var ch = seq.Children[i];
                    var chX = cx - ch.EntryX;
                    DrawAct(sb, ch, chX, cy, p);
                    if (i + 1 < seq.Children.Count)
                    {
                        var nextY = cy + ch.H + ActGapY;
                        DrawVerticalArrow(sb, cx, cy + ch.H, nextY, p.ArrowAccent);
                    }
                    cy += ch.H + ActGapY;
                }
                break;
            }
            case ActIf branch:
            {
                var dw = Math.Max(92, EstimateMultiLineWidth(branch.Condition, 11.5) + 40);
                var dh = Math.Max(46, CountLines(branch.Condition) * 15 + 28);
                var dCy = y + dh / 2.0;
                DrawDiamond(sb, cx, dCy, dw, dh, p.DecisionFill, p.DecisionStroke);
                var condLns = SplitLines(branch.Condition);
                DrawMultiLineText(sb, cx, dCy + 4 - (condLns.Length - 1) * 7.5, condLns, 11.5, p.TextPrimary, anchor: "middle", bold: true);

                var leftW = Math.Max(80, branch.ThenBranch.W);
                var rightW = branch.ElseBranch is not null ? Math.Max(80, branch.ElseBranch.W) : 70;
                const double colGap = 44;
                var totalBranchW = leftW + colGap + rightW;
                var baseLeft = x + (branch.W - totalBranchW) / 2.0;
                var thenX = baseLeft + (leftW - branch.ThenBranch.W) / 2.0;
                var thenCx = thenX + branch.ThenBranch.EntryX;
                var elseX = baseLeft + leftW + colGap + (rightW - (branch.ElseBranch?.W ?? 0)) / 2.0;
                var elseCx = branch.ElseBranch is not null ? elseX + branch.ElseBranch.EntryX : baseLeft + leftW + colGap + rightW / 2.0;
                var childY = y + dh + 30;
                var mergeY = y + branch.H - 8;

                // Left (then) connector
                sb.Append($"<polyline points=\"{F(cx - dw / 2.0)},{F(dCy)} {F(thenCx)},{F(dCy)} {F(thenCx)},{F(childY - 2)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                DrawArrowHead(sb, thenCx, dCy, thenCx, childY, p.ArrowAccent, false);
                DrawText(sb, (cx - dw / 2.0 + thenCx) / 2.0, dCy - 6, branch.ThenLabel, 10.5, p.InterfaceAccent, anchor: "middle", bold: true);
                DrawAct(sb, branch.ThenBranch, thenX, childY, p);
                sb.Append($"<polyline points=\"{F(thenCx)},{F(childY + branch.ThenBranch.H)} {F(thenCx)},{F(mergeY)} {F(cx)},{F(mergeY)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");

                // Right (else) connector
                sb.Append($"<polyline points=\"{F(cx + dw / 2.0)},{F(dCy)} {F(elseCx)},{F(dCy)} {F(elseCx)},{F(branch.ElseBranch is not null ? childY - 2 : mergeY)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                DrawText(sb, (cx + dw / 2.0 + elseCx) / 2.0, dCy - 6, branch.ElseLabel, 10.5, p.EnumAccent, anchor: "middle", bold: true);
                if (branch.ElseBranch is not null)
                {
                    DrawArrowHead(sb, elseCx, dCy, elseCx, childY, p.ArrowAccent, false);
                    DrawAct(sb, branch.ElseBranch, elseX, childY, p);
                    sb.Append($"<polyline points=\"{F(elseCx)},{F(childY + branch.ElseBranch.H)} {F(elseCx)},{F(mergeY)} {F(cx)},{F(mergeY)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                }
                else
                {
                    sb.Append($"<line x1=\"{F(elseCx)}\" y1=\"{F(mergeY)}\" x2=\"{F(cx)}\" y2=\"{F(mergeY)}\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                }

                // Merge diamond dot
                sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(mergeY)}\" r=\"4\" fill=\"{p.DecisionStroke}\" />");
                sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(mergeY + 4)}\" x2=\"{F(cx)}\" y2=\"{F(y + branch.H)}\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                break;
            }
            case ActWhile loop:
            {
                var dw = Math.Max(92, EstimateMultiLineWidth(loop.Condition, 11.5) + 40);
                var dh = Math.Max(46, CountLines(loop.Condition) * 15 + 28);
                var dCy = y + dh / 2.0;
                DrawDiamond(sb, cx, dCy, dw, dh, p.DecisionFill, p.DecisionStroke);
                var condLns = SplitLines(loop.Condition);
                DrawMultiLineText(sb, cx, dCy + 4 - (condLns.Length - 1) * 7.5, condLns, 11.5, p.TextPrimary, anchor: "middle", bold: true);

                var bodyY = y + dh + ActGapY;
                DrawVerticalArrow(sb, cx, y + dh, bodyY, p.ArrowAccent);
                DrawText(sb, cx + 10, y + dh + 15, loop.YesLabel, 10.5, p.InterfaceAccent);
                DrawAct(sb, loop.Body, cx - loop.Body.EntryX, bodyY, p);

                var railX = x + loop.W - 14;
                var botY = bodyY + loop.Body.H + 10;
                sb.Append($"<polyline points=\"{F(cx)},{F(bodyY + loop.Body.H)} {F(cx)},{F(botY)} {F(railX)},{F(botY)} {F(railX)},{F(dCy)} {F(cx + dw / 2.0 + 2)},{F(dCy)}\" fill=\"none\" stroke=\"{p.ArrowAccent}\" stroke-width=\"1.5\" />");
                DrawArrowHead(sb, railX, dCy, cx + dw / 2.0, dCy, p.ArrowAccent, false);
                DrawText(sb, railX - 4, dCy - 8, loop.NoLabel, 10, p.TextMuted, anchor: "end");
                break;
            }
            case ActFork fork:
            {
                var barW = fork.W;
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(barW)}\" height=\"6\" rx=\"3\" fill=\"{p.AccentNodeFill}\" />");
                var botBarY = y + fork.H - 6;
                var bx = x;
                var childY = y + 6 + ActGapY;
                foreach (var b in fork.Branches)
                {
                    var bcx = bx + b.EntryX;
                    DrawVerticalArrow(sb, bcx, y + 6, childY, p.ArrowAccent);
                    DrawAct(sb, b, bx, childY, p);
                    DrawVerticalArrow(sb, bcx, childY + b.H, botBarY, p.ArrowAccent);
                    bx += b.W + 32;
                }
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(botBarY)}\" width=\"{F(barW)}\" height=\"6\" rx=\"3\" fill=\"{p.AccentNodeFill}\" />");
                break;
            }
            case ActPartition part:
            {
                sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y)}\" width=\"{F(part.W)}\" height=\"{F(part.H)}\" rx=\"6\" fill=\"{p.GroupFill}\" fill-opacity=\"0.65\" stroke=\"{p.GroupStroke}\" stroke-width=\"1.4\" />");
                DrawText(sb, x + 12, y + 18, part.Title, 11.5, p.TextSecondary, bold: true);
                var bodyX = x + (part.W - part.Body.W) / 2.0;
                DrawAct(sb, part.Body, bodyX, y + 30, p);
                break;
            }
        }
    }

    // ───────────────────────── 4. Use Case & Component Diagrams ─────────────────────────

    private sealed class CompNode(string id)
    {
        public string Id { get; } = id;
        public string Label { get; set; } = id;
        public string Kind { get; set; } = "component"; // actor, usecase, component, database, cloud, interface, node
        public string? Group { get; set; }
    }

    private sealed record CompEdge(string From, string To, bool Dashed, bool Directed, string Label);

    private static bool TryRenderComponentOrUseCase(List<string> lines, string? title, bool leftToRight, Palette p, out string svg, out string reason)
    {
        svg = "";
        reason = "";
        var nodes = new Dictionary<string, CompNode>(StringComparer.Ordinal);
        var order = new List<CompNode>();
        var edges = new List<CompEdge>();
        var groupStack = new Stack<string>();
        var sawUseCase = false;

        CompNode Ensure(string id, string? label = null, string? kind = null)
        {
            var key = Unquote(id);
            if (!nodes.TryGetValue(key, out var node))
            {
                node = new CompNode(key)
                {
                    Label = string.IsNullOrWhiteSpace(label) ? key : Unquote(label),
                    Kind = kind ?? "component",
                    Group = groupStack.Count > 0 ? groupStack.Peek() : null
                };
                nodes[key] = node;
                order.Add(node);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(label)) node.Label = Unquote(label);
                if (!string.IsNullOrWhiteSpace(kind)) node.Kind = kind;
                if (node.Group is null && groupStack.Count > 0) node.Group = groupStack.Peek();
            }
            if (node.Kind == "usecase") sawUseCase = true;
            return node;
        }

        string ParseInlineEndpoint(string raw)
        {
            var s = raw.Trim();
            if (s.StartsWith('[') && s.EndsWith(']') && s.Length > 2)
                return Ensure(s[1..^1].Trim(), s[1..^1].Trim(), "component").Id;
            if (s.StartsWith('(') && s.EndsWith(')') && s.Length > 2)
                return Ensure(s[1..^1].Trim(), s[1..^1].Trim(), "usecase").Id;
            if (s.StartsWith(':') && s.EndsWith(':') && s.Length > 2)
                return Ensure(s[1..^1].Trim(), s[1..^1].Trim(), "actor").Id;
            return Ensure(s).Id;
        }

        foreach (var line in lines)
        {
            if (line == "}")
            {
                if (groupStack.Count > 0) groupStack.Pop();
                continue;
            }

            var pkgMatch = PackageOpenRegex().Match(line);
            if (pkgMatch.Success)
            {
                groupStack.Push(Unquote(pkgMatch.Groups[2].Value.Trim()));
                continue;
            }

            var declMatch = CompDeclRegex().Match(line);
            if (declMatch.Success && !line.Contains("->", StringComparison.Ordinal) && !line.Contains("..", StringComparison.Ordinal))
            {
                var kind = declMatch.Groups[1].Value.ToLowerInvariant();
                var rawName = declMatch.Groups[2].Value.Trim();
                var alias = declMatch.Groups[3].Value.Trim();
                var cleanName = StripBrackets(rawName);
                var id = alias.Length > 0 ? Unquote(alias) : cleanName;
                Ensure(id, cleanName, kind);
                continue;
            }

            var edgeMatch = CompEdgeRegex().Match(line);
            if (edgeMatch.Success)
            {
                var lhs = ParseInlineEndpoint(edgeMatch.Groups[1].Value);
                var arrow = edgeMatch.Groups[2].Value.Trim();
                var rhs = ParseInlineEndpoint(edgeMatch.Groups[3].Value);
                var label = ExpandNewlines(edgeMatch.Groups[4].Value.Trim());

                var dashed = arrow.Contains("..", StringComparison.Ordinal);
                var rev = arrow.StartsWith('<') && !arrow.EndsWith('>');
                var directed = arrow.Contains('>') || arrow.Contains('<');
                edges.Add(new CompEdge(rev ? rhs : lhs, rev ? lhs : rhs, dashed, directed, label));
                continue;
            }

            // Standalone shorthand like [API] as api or (Login) as uc1
            var shortMatch = CompShorthandDeclRegex().Match(line);
            if (shortMatch.Success)
            {
                var token = shortMatch.Groups[1].Value.Trim();
                var alias = Unquote(shortMatch.Groups[2].Value.Trim());
                var kind = token[0] switch { '[' => "component", '(' => "usecase", ':' => "actor", _ => "component" };
                var label = token[1..^1].Trim();
                Ensure(alias.Length > 0 ? alias : label, label, kind);
            }
        }

        if (order.Count == 0)
        {
            reason = "未解析到 PlantUML 用例或组件节点。";
            return false;
        }

        var sizes = new Dictionary<string, (double W, double H)>(StringComparer.Ordinal);
        foreach (var node in order)
        {
            var textW = EstimateMultiLineWidth(node.Label, 12.5);
            sizes[node.Id] = node.Kind switch
            {
                "actor" => (Math.Max(78, textW + 20), 68),
                "usecase" => (Math.Max(118, textW + 42), Math.Max(46, CountLines(node.Label) * 16 + 26)),
                "database" => (Math.Max(104, textW + 34), 56),
                "interface" => (Math.Max(82, textW + 20), 50),
                _ => (Math.Max(116, textW + 38), Math.Max(46, CountLines(node.Label) * 17 + 24))
            };
        }

        var horizontal = leftToRight || sawUseCase;
        var positions = LayoutLayeredBoxes(
            order.Select(n => n.Id).ToList(),
            id => sizes[id],
            edges.Select(e => (e.From, e.To)).ToList(),
            horizontal,
            titleOffset: string.IsNullOrWhiteSpace(title) ? 0 : 34,
            out var canvasW,
            out var canvasH);

        var sb = StartSvg(canvasW, canvasH, p.CanvasBg);
        if (!string.IsNullOrWhiteSpace(title))
            DrawTitle(sb, canvasW / 2.0, 26, title, p);

        // Groups
        foreach (var group in order.Where(n => !string.IsNullOrEmpty(n.Group)).GroupBy(n => n.Group!))
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var n in group)
            {
                var (x, y) = positions[n.Id];
                var (w, h) = sizes[n.Id];
                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x + w); maxY = Math.Max(maxY, y + h);
            }
            var gx = minX - 18;
            var gy = minY - 30;
            var gw = (maxX - minX) + 36;
            var gh = (maxY - minY) + 46;
            sb.Append($"<rect x=\"{F(gx)}\" y=\"{F(gy)}\" width=\"{F(gw)}\" height=\"{F(gh)}\" rx=\"8\" fill=\"{p.GroupFill}\" fill-opacity=\"0.6\" stroke=\"{p.GroupStroke}\" stroke-width=\"1.4\" stroke-dasharray=\"5,3\" />");
            DrawText(sb, gx + 12, gy + 18, group.Key, 11.5, p.TextSecondary, bold: true);
        }

        // Edges
        foreach (var e in edges)
        {
            var (x1, y1) = positions[e.From];
            var (w1, h1) = sizes[e.From];
            var (x2, y2) = positions[e.To];
            var (w2, h2) = sizes[e.To];
            var (sx, sy, tx, ty) = ConnectRects(x1, y1, w1, h1, x2, y2, w2, h2);
            var dash = e.Dashed ? " stroke-dasharray=\"6,4\"" : "";
            sb.Append($"<line x1=\"{F(sx)}\" y1=\"{F(sy)}\" x2=\"{F(tx)}\" y2=\"{F(ty)}\" stroke=\"{p.LineStroke}\" stroke-width=\"1.6\"{dash} />");
            if (e.Directed)
                DrawArrowHead(sb, sx, sy, tx, ty, p.ArrowAccent, open: e.Dashed);
            if (!string.IsNullOrWhiteSpace(e.Label))
                DrawLabelPill(sb, (sx + tx) / 2.0, (sy + ty) / 2.0, e.Label, p);
        }

        // Nodes
        foreach (var node in order)
        {
            var (x, y) = positions[node.Id];
            var (w, h) = sizes[node.Id];
            var lns = SplitLines(node.Label);
            switch (node.Kind)
            {
                case "actor":
                {
                    var cx = x + w / 2.0;
                    sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + 12)}\" r=\"8\" fill=\"{p.BoxFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + 20)}\" x2=\"{F(cx)}\" y2=\"{F(y + 37)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    sb.Append($"<line x1=\"{F(cx - 12)}\" y1=\"{F(y + 26)}\" x2=\"{F(cx + 12)}\" y2=\"{F(y + 26)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + 37)}\" x2=\"{F(cx - 10)}\" y2=\"{F(y + 50)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    sb.Append($"<line x1=\"{F(cx)}\" y1=\"{F(y + 37)}\" x2=\"{F(cx + 10)}\" y2=\"{F(y + 50)}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    DrawText(sb, cx, y + h - 4, node.Label, 12, p.TextPrimary, anchor: "middle", bold: true);
                    break;
                }
                case "usecase":
                {
                    sb.Append($"<ellipse cx=\"{F(x + w / 2.0)}\" cy=\"{F(y + h / 2.0)}\" rx=\"{F(w / 2.0)}\" ry=\"{F(h / 2.0)}\" fill=\"{p.BoxFill}\" stroke=\"{p.InterfaceAccent}\" stroke-width=\"1.6\" />");
                    var ty = y + h / 2.0 + 4.5 - (lns.Length - 1) * 8;
                    DrawMultiLineText(sb, x + w / 2.0, ty, lns, 12.5, p.TextPrimary, anchor: "middle");
                    break;
                }
                case "database":
                    DrawCylinder(sb, x, y, w, h, p.BoxFill, p.EnumAccent, node.Label, p.TextPrimary);
                    break;
                case "interface":
                {
                    var cx = x + w / 2.0;
                    sb.Append($"<circle cx=\"{F(cx)}\" cy=\"{F(y + 16)}\" r=\"10\" fill=\"{p.BoxFill}\" stroke=\"{p.AbstractAccent}\" stroke-width=\"1.8\" />");
                    DrawText(sb, cx, y + h - 6, node.Label, 12, p.TextPrimary, anchor: "middle");
                    break;
                }
                default:
                {
                    // UML Component box with protruding side tabs
                    sb.Append($"<rect x=\"{F(x + 6)}\" y=\"{F(y)}\" width=\"{F(w - 6)}\" height=\"{F(h)}\" rx=\"5\" fill=\"{p.BoxFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.6\" />");
                    sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y + 10)}\" width=\"12\" height=\"7\" rx=\"1\" fill=\"{p.HeaderFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.3\" />");
                    sb.Append($"<rect x=\"{F(x)}\" y=\"{F(y + h - 17)}\" width=\"12\" height=\"7\" rx=\"1\" fill=\"{p.HeaderFill}\" stroke=\"{p.BoxStroke}\" stroke-width=\"1.3\" />");
                    var ty = y + h / 2.0 + 4.5 - (lns.Length - 1) * 8;
                    DrawMultiLineText(sb, x + 6 + (w - 6) / 2.0, ty, lns, 12.5, p.TextPrimary, anchor: "middle", bold: true);
                    break;
                }
            }
        }

        svg = FinishSvg(sb);
        return true;
    }

    // ───────────────────────── Shared Layered Layout & SVG Helpers ─────────────────────────

    private static Dictionary<string, (double X, double Y)> LayoutLayeredBoxes(
        List<string> ids,
        Func<string, (double W, double H)> sizeOf,
        List<(string From, string To)> edges,
        bool horizontal,
        double titleOffset,
        out double canvasW,
        out double canvasH)
    {
        var outgoing = ids.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var (from, to) in edges)
        {
            if (from != to && outgoing.ContainsKey(from) && outgoing.ContainsKey(to))
                outgoing[from].Add(to);
        }

        // Break cycles via DFS so longest-path layering always terminates cleanly.
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var dag = new List<(string From, string To)>();
        void Dfs(string u)
        {
            state[u] = 1;
            foreach (var v in outgoing[u])
            {
                var st = state.GetValueOrDefault(v);
                if (st == 1) continue;
                dag.Add((u, v));
                if (st == 0) Dfs(v);
            }
            state[u] = 2;
        }
        foreach (var id in ids)
            if (state.GetValueOrDefault(id) == 0) Dfs(id);

        var layer = ids.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        for (var iter = 0; iter < ids.Count + 1; iter++)
        {
            var changed = false;
            foreach (var (u, v) in dag)
            {
                if (layer[u] + 1 > layer[v])
                {
                    layer[v] = layer[u] + 1;
                    changed = true;
                }
            }
            if (!changed) break;
        }

        var maxLayer = layer.Values.DefaultIfEmpty(0).Max();
        var buckets = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<string>()).ToArray();
        foreach (var id in ids) buckets[layer[id]].Add(id);

        const double pad = 34;
        const double majorGap = 64;
        const double minorGap = 32;
        var positions = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);

        if (horizontal)
        {
            var colW = buckets.Select(b => b.Count == 0 ? 80 : b.Max(id => sizeOf(id).W)).ToArray();
            var colH = buckets.Select(b => b.Sum(id => sizeOf(id).H) + Math.Max(0, b.Count - 1) * minorGap).ToArray();
            var totalH = colH.DefaultIfEmpty(100).Max();
            var curX = pad;
            for (var c = 0; c <= maxLayer; c++)
            {
                var curY = pad + titleOffset + (totalH - colH[c]) / 2.0;
                foreach (var id in buckets[c])
                {
                    var (w, h) = sizeOf(id);
                    positions[id] = (curX + (colW[c] - w) / 2.0, curY);
                    curY += h + minorGap;
                }
                curX += colW[c] + (c < maxLayer ? majorGap : 0);
            }
            canvasW = Math.Ceiling(curX + pad);
            canvasH = Math.Ceiling(totalH + pad * 2 + titleOffset);
        }
        else
        {
            var rowH = buckets.Select(b => b.Count == 0 ? 50 : b.Max(id => sizeOf(id).H)).ToArray();
            var rowW = buckets.Select(b => b.Sum(id => sizeOf(id).W) + Math.Max(0, b.Count - 1) * minorGap).ToArray();
            var totalW = rowW.DefaultIfEmpty(160).Max();
            var curY = pad + titleOffset;
            for (var r = 0; r <= maxLayer; r++)
            {
                var curX = pad + (totalW - rowW[r]) / 2.0;
                foreach (var id in buckets[r])
                {
                    var (w, h) = sizeOf(id);
                    positions[id] = (curX, curY + (rowH[r] - h) / 2.0);
                    curX += w + minorGap;
                }
                curY += rowH[r] + (r < maxLayer ? majorGap : 0);
            }
            canvasW = Math.Ceiling(totalW + pad * 2);
            canvasH = Math.Ceiling(curY + pad);
        }

        return positions;
    }

    private static (double Sx, double Sy, double Tx, double Ty) ConnectRects(
        double x1, double y1, double w1, double h1,
        double x2, double y2, double w2, double h2)
    {
        var cx1 = x1 + w1 / 2.0; var cy1 = y1 + h1 / 2.0;
        var cx2 = x2 + w2 / 2.0; var cy2 = y2 + h2 / 2.0;
        var (sx, sy) = RayBoxEdge(cx1, cy1, w1 / 2.0, h1 / 2.0, cx2 - cx1, cy2 - cy1);
        var (tx, ty) = RayBoxEdge(cx2, cy2, w2 / 2.0, h2 / 2.0, cx1 - cx2, cy1 - cy2);
        return (sx, sy, tx, ty);
    }

    private static (double X, double Y) RayBoxEdge(double cx, double cy, double hw, double hh, double dx, double dy)
    {
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return (cx, cy);
        var tx = Math.Abs(dx) > 1e-6 ? hw / Math.Abs(dx) : double.PositiveInfinity;
        var ty = Math.Abs(dy) > 1e-6 ? hh / Math.Abs(dy) : double.PositiveInfinity;
        var t = Math.Min(tx, ty);
        return (cx + dx * t, cy + dy * t);
    }

    private static StringBuilder StartSvg(double width, double height, string bg)
    {
        var sb = new StringBuilder(4096);
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{F(width)}\" height=\"{F(height)}\" viewBox=\"0 0 {F(width)} {F(height)}\">");
        sb.Append($"<rect x=\"0\" y=\"0\" width=\"{F(width)}\" height=\"{F(height)}\" rx=\"8\" fill=\"{bg}\" />");
        return sb;
    }

    private static string FinishSvg(StringBuilder sb)
    {
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static void DrawTitle(StringBuilder sb, double cx, double y, string title, Palette p) =>
        DrawText(sb, cx, y, title, 15, p.TextPrimary, anchor: "middle", bold: true);

    private static void DrawText(StringBuilder sb, double x, double y, string text, double size, string fill,
        string anchor = "start", bool bold = false, bool italic = false)
    {
        var weight = bold ? " font-weight=\"700\"" : "";
        var style = italic ? " font-style=\"italic\"" : "";
        var anchorAttr = anchor == "start" ? "" : $" text-anchor=\"{anchor}\"";
        sb.Append($"<text x=\"{F(x)}\" y=\"{F(y)}\" font-family=\"{FontFamily}\" font-size=\"{F(size)}\" fill=\"{fill}\"{anchorAttr}{weight}{style}>{Esc(text)}</text>");
    }

    private static void DrawMultiLineText(StringBuilder sb, double x, double firstBaselineY, string[] lines, double size,
        string fill, string anchor = "start", bool bold = false)
    {
        for (var i = 0; i < lines.Length; i++)
            DrawText(sb, x, firstBaselineY + i * (size * 1.3), lines[i], size, fill, anchor, bold);
    }

    private static void DrawVerticalArrow(StringBuilder sb, double x, double y1, double y2, string color)
    {
        sb.Append($"<line x1=\"{F(x)}\" y1=\"{F(y1)}\" x2=\"{F(x)}\" y2=\"{F(y2 - 2)}\" stroke=\"{color}\" stroke-width=\"1.5\" />");
        DrawArrowHead(sb, x, y1, x, y2, color, open: false);
    }

    private static void DrawArrowHead(StringBuilder sb, double x1, double y1, double x2, double y2, string color, bool open)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return;
        var ux = dx / len; var uy = dy / len;
        var px = -uy; var py = ux;
        const double size = 9.0;
        const double halfW = 4.5;
        var bx = x2 - ux * size;
        var by = y2 - uy * size;
        var lx = bx + px * halfW; var ly = by + py * halfW;
        var rx = bx - px * halfW; var ry = by - py * halfW;
        if (open)
            sb.Append($"<polyline points=\"{F(lx)},{F(ly)} {F(x2)},{F(y2)} {F(rx)},{F(ry)}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"1.6\" />");
        else
            sb.Append($"<polygon points=\"{F(x2)},{F(y2)} {F(lx)},{F(ly)} {F(rx)},{F(ry)}\" fill=\"{color}\" />");
    }

    private static void DrawHollowTriangle(StringBuilder sb, double x1, double y1, double x2, double y2, string fill, string stroke)
    {
        var dx = x2 - x1; var dy = y2 - y1;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return;
        var ux = dx / len; var uy = dy / len;
        var px = -uy; var py = ux;
        const double size = 12.0;
        const double halfW = 6.0;
        var bx = x2 - ux * size; var by = y2 - uy * size;
        sb.Append($"<polygon points=\"{F(x2)},{F(y2)} {F(bx + px * halfW)},{F(by + py * halfW)} {F(bx - px * halfW)},{F(by - py * halfW)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
    }

    private static void DrawDiamondHead(StringBuilder sb, double x1, double y1, double x2, double y2, string fill, string stroke)
    {
        var dx = x2 - x1; var dy = y2 - y1;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3) return;
        var ux = dx / len; var uy = dy / len;
        var px = -uy; var py = ux;
        var midX = x2 - ux * 7.0; var midY = y2 - uy * 7.0;
        var backX = x2 - ux * 14.0; var backY = y2 - uy * 14.0;
        sb.Append($"<polygon points=\"{F(x2)},{F(y2)} {F(midX + px * 5)},{F(midY + py * 5)} {F(backX)},{F(backY)} {F(midX - px * 5)},{F(midY - py * 5)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.4\" />");
    }

    private static void DrawDiamond(StringBuilder sb, double cx, double cy, double w, double h, string fill, string stroke)
    {
        var hw = w / 2.0; var hh = h / 2.0;
        sb.Append($"<polygon points=\"{F(cx)},{F(cy - hh)} {F(cx + hw)},{F(cy)} {F(cx)},{F(cy + hh)} {F(cx - hw)},{F(cy)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
    }

    private static void DrawCylinder(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string label, string textColor)
    {
        var ry = Math.Min(9.0, h * 0.2);
        var cx = x + w / 2.0;
        var rx = w / 2.0;
        sb.Append($"<path d=\"M {F(x)} {F(y + ry)} L {F(x)} {F(y + h - ry)} A {F(rx)} {F(ry)} 0 0 0 {F(x + w)} {F(y + h - ry)} L {F(x + w)} {F(y + ry)} Z\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
        sb.Append($"<ellipse cx=\"{F(cx)}\" cy=\"{F(y + ry)}\" rx=\"{F(rx)}\" ry=\"{F(ry)}\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.6\" />");
        var lns = SplitLines(label);
        var ty = y + ry + (h - ry) / 2.0 + 4 - (lns.Length - 1) * 7.5;
        DrawMultiLineText(sb, cx, ty, lns, 12, textColor, anchor: "middle", bold: true);
    }

    private static void DrawStickyNote(StringBuilder sb, double x, double y, double w, double h, string[] lines, Palette p)
    {
        const double fold = 10;
        sb.Append($"<polygon points=\"{F(x)},{F(y)} {F(x + w - fold)},{F(y)} {F(x + w)},{F(y + fold)} {F(x + w)},{F(y + h)} {F(x)},{F(y + h)}\" fill=\"{p.NoteFill}\" stroke=\"{p.NoteStroke}\" stroke-width=\"1.2\" />");
        sb.Append($"<polyline points=\"{F(x + w - fold)},{F(y)} {F(x + w - fold)},{F(y + fold)} {F(x + w)},{F(y + fold)}\" fill=\"none\" stroke=\"{p.NoteStroke}\" stroke-width=\"1.2\" />");
        DrawMultiLineText(sb, x + 10, y + 18, lines, 11.5, p.NoteText);
    }

    private static void DrawLabelPill(StringBuilder sb, double cx, double cy, string label, Palette p)
    {
        var lns = SplitLines(label);
        var w = EstimateMultiLineWidth(label, 11) + 14;
        var h = lns.Length * 14 + 8;
        sb.Append($"<rect x=\"{F(cx - w / 2.0)}\" y=\"{F(cy - h / 2.0)}\" width=\"{F(w)}\" height=\"{F(h)}\" rx=\"4\" fill=\"{p.CanvasBg}\" fill-opacity=\"0.92\" stroke=\"{p.GroupStroke}\" stroke-width=\"0.8\" />");
        DrawMultiLineText(sb, cx, cy + 4 - (lns.Length - 1) * 7, lns, 11, p.TextSecondary, anchor: "middle");
    }

    // ───────────────────────── Optional Local CLI Delegation ─────────────────────────

    private static bool TryRenderWithLocalCli(string source, out string svg, out string error)
    {
        svg = "";
        error = "";
        if (!TryResolveLocalCli(out var fileName, out var arguments))
        {
            error = "未找到 plantuml 或 java+PLANTUML_JAR";
            return false;
        }

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            if (!proc.Start())
            {
                error = "无法启动本机 plantuml 进程";
                return false;
            }

            var wrapped = source.Contains("@start", StringComparison.OrdinalIgnoreCase)
                ? source
                : $"@startuml\n{source}\n@enduml\n";

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            proc.StandardInput.Write(wrapped);
            proc.StandardInput.Close();

            if (!proc.WaitForExit(LocalCliTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                error = $"本机 plantuml 执行超时（>{LocalCliTimeoutMs / 1000}s）";
                return false;
            }

            var stdout = outTask.GetAwaiter().GetResult();
            var stderr = errTask.GetAwaiter().GetResult();
            var svgPos = stdout.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
            if (proc.ExitCode == 0 && svgPos >= 0)
            {
                var xmlPos = stdout.IndexOf("<?xml", StringComparison.OrdinalIgnoreCase);
                svg = stdout[(xmlPos >= 0 && xmlPos < svgPos ? xmlPos : svgPos)..].Trim();
                return true;
            }

            error = string.IsNullOrWhiteSpace(stderr)
                ? $"本机 plantuml 退出码 {proc.ExitCode}"
                : stderr.Split('\n')[0].Trim();
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryResolveLocalCli(out string fileName, out string arguments)
    {
        fileName = "";
        arguments = "";

        var explicitBin = Environment.GetEnvironmentVariable("PLANTUML_BIN");
        if (!string.IsNullOrWhiteSpace(explicitBin) && File.Exists(explicitBin))
        {
            fileName = explicitBin;
            arguments = "-tsvg -pipe -charset UTF-8";
            return true;
        }

        var jar = Environment.GetEnvironmentVariable("PLANTUML_JAR");
        if (!string.IsNullOrWhiteSpace(jar) && File.Exists(jar) && TryFindOnPath("java", out var javaExe))
        {
            fileName = javaExe;
            arguments = $"-Djava.awt.headless=true -jar \"{jar}\" -tsvg -pipe -charset UTF-8";
            return true;
        }

        if (TryFindOnPath("plantuml", out var pumlExe))
        {
            fileName = pumlExe;
            arguments = "-tsvg -pipe -charset UTF-8";
            return true;
        }

        return false;
    }

    private static bool TryFindOnPath(string command, out string fullPath)
    {
        fullPath = "";
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;

        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir, command + ext);
                    if (File.Exists(candidate))
                    {
                        fullPath = candidate;
                        return true;
                    }
                }
                catch { }
            }
        }
        return false;
    }

    // ───────────────────────── String & Metric Utilities ─────────────────────────

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";

    private static string Unquote(string s)
    {
        var t = s.Trim();
        if (t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\'')))
            return t[1..^1];
        return t;
    }

    private static string StripBrackets(string s)
    {
        var t = Unquote(s);
        if (t.Length >= 2 && ((t[0] == '[' && t[^1] == ']') || (t[0] == '(' && t[^1] == ')') || (t[0] == ':' && t[^1] == ':')))
            return t[1..^1].Trim();
        return t;
    }

    private static string FirstWord(string s)
    {
        var i = 0;
        while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '(' && s[i] != '{') i++;
        return s[..i];
    }

    private static string ExpandNewlines(string s) =>
        s.Replace("\\n", "\n", StringComparison.Ordinal);

    private static string[] SplitLines(string s) =>
        string.IsNullOrEmpty(s) ? [""] : s.Split('\n');

    private static int CountLines(string s) =>
        string.IsNullOrEmpty(s) ? 1 : s.Count(c => c == '\n') + 1;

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

    // ───────────────────────── Regexes ─────────────────────────

    [GeneratedRegex(@"/'.*?'/", RegexOptions.Singleline)]
    private static partial Regex BlockCommentRegex();

    [GeneratedRegex(@"^(participant|actor|boundary|control|entity|database|collections|queue)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SeqParticipantDeclRegex();

    [GeneratedRegex(@"^(.+?)\s+as\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AsAliasRegex();

    [GeneratedRegex(@"\s+#[A-Za-z0-9_]+$")]
    private static partial Regex TrailingColorRegex();

    [GeneratedRegex(@"^note\s+(left of|right of|over)\s+([^:]+?)(?:\s*:\s*(.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeqNoteRegex();

    [GeneratedRegex(@"^(""[^""]+""|[^\s\-<>:]+)\s*(<--?>|<--|-->|<-|->|-->>|->>|<<--|<<-|-->x|->x)\s*(""[^""]+""|[^\s\-<>:]+)\s*(\+\+|--)?\s*(?::\s*(.*))?$")]
    private static partial Regex SeqMessageRegex();

    [GeneratedRegex(@"^(package|namespace|rectangle|node|cloud|folder)\s+(""[^""]+""|[^\s{]+)(?:\s+as\s+\S+)?\s*\{$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageOpenRegex();

    [GeneratedRegex(@"^(abstract\s+class|abstract|class|interface|enum|struct|record|annotation)\s+(""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+)(?:\s+as\s+(""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+))?(?:\s*<<([^>]+)>>)?(?:\s+#[A-Za-z0-9_]+)?\s*(\{?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ClassDeclRegex();

    [GeneratedRegex(@"^(""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+)(?:\s+""([^""]+)"")?\s*(<\|\-\-|\-\-\|>|<\|\.\.|\.\.\|>|\*\-\-|\-\-\*|o\-\-|\-\-o|\-\->|<\-\-|\.\.>|<\.\.|\-\-|\.\.)\s*(?:""([^""]+)""\s+)?(""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+)(?:\s*:\s*(.*))?$")]
    private static partial Regex ClassRelRegex();

    [GeneratedRegex(@"^if\s*\((.+?)\)\s*then(?:\s*\(([^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ActIfRegex();

    [GeneratedRegex(@"^elseif\s*\((.+?)\)\s*then(?:\s*\(([^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ActElseIfRegex();

    [GeneratedRegex(@"^else(?:\s*\(([^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ActElseRegex();

    [GeneratedRegex(@"^while\s*\((.+?)\)(?:\s*is\s*\(([^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ActWhileRegex();

    [GeneratedRegex(@"^endwhile(?:\s*\(([^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex ActEndWhileRegex();

    [GeneratedRegex(@"^partition\s+(""[^""]+""|[^{]+)\s*\{$", RegexOptions.IgnoreCase)]
    private static partial Regex ActPartitionRegex();

    [GeneratedRegex(@"(\[[^\]]+\]|\([^()]+\)|:[A-Za-z0-9_\u4e00-\u9fff ]+:)")]
    private static partial Regex UseCaseOrComponentInlineRegex();

    [GeneratedRegex(@"^(actor|usecase|component|database|cloud|node|rectangle|interface|storage|artifact|card|queue)\s+(""[^""]+""|\[[^\]]+\]|\([^)]+\)|[^\s]+)(?:\s+as\s+(""[^""]+""|[^\s]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CompDeclRegex();

    [GeneratedRegex(@"^(\[[^\]]+\]|\([^)]+\)|:[^:]+:|""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+)\s*(<--?>|<--|-->|<-|->|\.\.>|<\.\.|\-\-|\.\.|-[a-z]+->|<-[a-z]+-|\.[a-z]+\.>)\s*(\[[^\]]+\]|\([^)]+\)|:[^:]+:|""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+)(?:\s*:\s*(.*))?$")]
    private static partial Regex CompEdgeRegex();

    [GeneratedRegex(@"^(\[[^\]]+\]|\([^)]+\)|:[^:]+:)(?:\s+as\s+(""[^""]+""|[A-Za-z0-9_\u4e00-\u9fff.$]+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex CompShorthandDeclRegex();
}
