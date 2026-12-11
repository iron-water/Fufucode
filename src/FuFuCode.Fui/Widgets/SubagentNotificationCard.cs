using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal readonly record struct NotificationSegment(
    string Kind,
    string Text,
    ToolCallSnapshot? Tool = null);

/// <summary>
/// Parses internal <c>&lt;subagent_notification ...&gt;</c> and
/// <c>&lt;background_command_completed ...&gt;</c> messages into collapsible tool-card
/// snapshots so background completions render as collapsed cards rather than user input.
/// </summary>
internal static class SubagentNotificationParser
{
    internal const string SubagentToolName = "subagent_notification";
    internal const string BackgroundCommandToolName = "background_command_completed";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex OpenTagRegex = new(
        @"^[ \t]*<(?<tag>subagent_notification|background_command_completed)(?:\s+(?<attrs>[^>\r\n]*))?>[ \t]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AttrRegex = new(
        @"(?<name>[A-Za-z_][A-Za-z0-9_-]*)\s*=\s*""(?<value>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DurationMsRegex = new(
        @"(?<ms>\d+)\s*ms\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TotalTokensRegex = new(
        @"\btotal=(?<total>\d+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingIntRegex = new(
        @"^(?<count>\d+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static bool StartsWithOpeningTag(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().TrimStart();
        return span.StartsWith("<subagent_notification", StringComparison.Ordinal) ||
               span.StartsWith("<background_command_completed", StringComparison.Ordinal);
    }

    internal static bool TrySplit(string? rawText, out IReadOnlyList<NotificationSegment> segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(rawText)) return false;
        if (!rawText.Contains("<subagent_notification", StringComparison.Ordinal) &&
            !rawText.Contains("<background_command_completed", StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
                                .Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var results = new List<NotificationSegment>();
        var prose = new List<string>();
        var matchedAny = false;

        void FlushProse()
        {
            if (prose.Count == 0) return;
            var text = string.Join('\n', prose).Trim();
            prose.Clear();
            if (text.Length == 0) return;
            var kind = NativeCSharpChatSession.IsContextDeltaNote(text) ? "info" : "user";
            results.Add(new NotificationSegment(kind, text));
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var openMatch = OpenTagRegex.Match(lines[i]);
            if (!openMatch.Success)
            {
                prose.Add(lines[i]);
                continue;
            }

            var tag = openMatch.Groups["tag"].Value;
            var attrsText = openMatch.Groups["attrs"].Value;
            var closeToken = "</" + tag + ">";
            var depth = 1;
            var closeIndex = -1;

            for (var j = i + 1; j < lines.Length; j++)
            {
                var trimmed = lines[j].Trim();
                if (string.Equals(trimmed, closeToken, StringComparison.Ordinal))
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeIndex = j;
                        break;
                    }
                    continue;
                }
                var nested = OpenTagRegex.Match(lines[j]);
                if (nested.Success && string.Equals(nested.Groups["tag"].Value, tag, StringComparison.Ordinal))
                    depth++;
            }

            if (closeIndex < 0)
            {
                prose.Add(lines[i]);
                continue;
            }

            FlushProse();
            matchedAny = true;
            var body = closeIndex > i + 1
                ? string.Join('\n', lines[(i + 1)..closeIndex])
                : string.Empty;
            var attrs = ParseAttributes(attrsText);
            results.Add(tag == SubagentToolName
                ? BuildSubagentSegment(attrs, body)
                : BuildBackgroundCommandSegment(attrs, body));
            i = closeIndex;
        }

        if (!matchedAny) return false;
        FlushProse();
        segments = results;
        return results.Count > 0;
    }

    private static NotificationSegment BuildSubagentSegment(Dictionary<string, string> attrs, string body)
    {
        var jobId = GetAttr(attrs, "jobId");
        var agent = GetAttr(attrs, "agent");
        var workspace = GetAttr(attrs, "workspace");
        var turnText = GetAttr(attrs, "turn");
        var statusAttr = GetAttr(attrs, "status");
        var labelAttr = GetAttr(attrs, "label");
        var successAttr = GetAttr(attrs, "success");

        string? description = null;
        string? model = null;
        string? bodyStatus = null;
        string? toolsLine = null;
        string? changedFiles = null;
        string? applied = null;
        string? schemaWarning = null;
        string? errorText = null;
        var notes = new List<string>();
        int? turn = int.TryParse(turnText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTurn)
            ? parsedTurn
            : null;

        var lines = body.Split('\n');
        var idx = 0;
        while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx])) idx++;

        if (idx < lines.Length && ParseBracketHeader(lines[idx].Trim(), out var hdrAgent, out var hdrWorkspace, out var hdrDesc))
        {
            agent ??= hdrAgent;
            workspace ??= hdrWorkspace;
            description ??= hdrDesc;
            idx++;
        }

        // Parse contiguous key: value metadata header emitted by SubagentRecord.Card(...)
        while (idx < lines.Length)
        {
            var rawLine = lines[idx];
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                idx++;
                break;
            }

            if (TryReadMeta(trimmed, "jobId:", out var v)) { jobId ??= v; idx++; continue; }
            if (TryReadMeta(trimmed, "status:", out v)) { bodyStatus = v; idx++; continue; }
            if (TryReadMeta(trimmed, "turn:", out v))
            {
                if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
                    turn = t;
                idx++;
                continue;
            }
            if (TryReadMeta(trimmed, "model:", out v)) { model = v; idx++; continue; }
            if (TryReadMeta(trimmed, "tools:", out v)) { toolsLine = v; idx++; continue; }
            if (TryReadMeta(trimmed, "changedFiles:", out v)) { changedFiles = v; idx++; continue; }
            if (TryReadMeta(trimmed, "applied:", out v)) { applied = v; idx++; continue; }
            if (TryReadMeta(trimmed, "schemaWarning:", out v)) { schemaWarning = v; idx++; continue; }
            if (TryReadMeta(trimmed, "note:", out v)) { notes.Add(v); idx++; continue; }
            if (TryReadMeta(trimmed, "baseHead:", out _) ||
                TryReadMeta(trimmed, "patchSha256:", out _) ||
                TryReadMeta(trimmed, "patchPath:", out _))
            {
                idx++;
                continue;
            }
            if (TryReadMeta(trimmed, "error:", out v))
            {
                var errBuilder = new StringBuilder(v);
                idx++;
                while (idx < lines.Length && !string.IsNullOrWhiteSpace(lines[idx]))
                {
                    errBuilder.Append('\n').Append(lines[idx]);
                    idx++;
                }
                errorText = errBuilder.ToString().Trim();
                continue;
            }
            break;
        }

        while (idx < lines.Length && string.IsNullOrWhiteSpace(lines[idx])) idx++;
        var reportBody = idx < lines.Length
            ? string.Join('\n', lines[idx..]).Trim()
            : string.Empty;

        string? patchText = null;
        reportBody = ExtractTrailingPatch(reportBody, out patchText);

        var effectiveStatus = !string.IsNullOrWhiteSpace(bodyStatus)
            ? bodyStatus!
            : !string.IsNullOrWhiteSpace(statusAttr)
                ? statusAttr!
                : string.Equals(successAttr, "false", StringComparison.OrdinalIgnoreCase)
                    ? "failed"
                    : "completed";

        var toolStatus = effectiveStatus.ToLowerInvariant() switch
        {
            "stopped" => ToolCallStatus.Cancelled,
            "failed" => ToolCallStatus.Failed,
            _ => ToolCallStatus.Completed
        };
        var isError = toolStatus == ToolCallStatus.Failed;

        int? toolCount = null;
        long? durationMs = null;
        long? totalTokens = null;
        if (!string.IsNullOrWhiteSpace(toolsLine))
        {
            var countMatch = LeadingIntRegex.Match(toolsLine);
            if (countMatch.Success && int.TryParse(countMatch.Groups["count"].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var cnt))
                toolCount = cnt;

            var msMatch = DurationMsRegex.Match(toolsLine);
            if (msMatch.Success && long.TryParse(msMatch.Groups["ms"].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var ms))
                durationMs = ms;

            var tokMatch = TotalTokensRegex.Match(toolsLine);
            if (tokMatch.Success && long.TryParse(tokMatch.Groups["total"].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var tok))
                totalTokens = tok;
        }

        var normalizedLabel = NormalizeLabel(labelAttr);
        var meta = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(agent)) meta["agent"] = agent;
        if (!string.IsNullOrWhiteSpace(description)) meta["description"] = description;
        if (!string.IsNullOrWhiteSpace(workspace)) meta["workspace"] = workspace;
        if (!string.IsNullOrWhiteSpace(jobId)) meta["jobId"] = jobId;
        if (turn is > 1) meta["turn"] = turn.Value;
        if (!string.IsNullOrWhiteSpace(effectiveStatus)) meta["status"] = effectiveStatus;
        if (!string.IsNullOrWhiteSpace(model)) meta["model"] = model;
        if (!string.IsNullOrWhiteSpace(normalizedLabel)) meta["label"] = normalizedLabel;
        if (!string.IsNullOrWhiteSpace(toolsLine)) meta["tools"] = toolsLine;
        if (toolCount is { } tc) meta["toolCount"] = tc;
        if (totalTokens is { } tt) meta["totalTokens"] = tt;
        if (!string.IsNullOrWhiteSpace(changedFiles)) meta["changedFiles"] = changedFiles;
        if (!string.IsNullOrWhiteSpace(applied)) meta["applied"] = applied;
        if (!string.IsNullOrWhiteSpace(schemaWarning)) meta["schemaWarning"] = schemaWarning;
        if (notes.Count > 0) meta["notes"] = notes.ToArray();
        if (!string.IsNullOrWhiteSpace(errorText)) meta["error"] = errorText;
        if (!string.IsNullOrWhiteSpace(patchText)) meta["patch"] = patchText;

        var argsJson = JsonSerializer.Serialize(meta, JsonOptions);
        var snapshot = new ToolCallSnapshot(
            SubagentToolName,
            argsJson,
            toolStatus,
            StatusText: null,
            Output: reportBody.Length > 0 ? reportBody : null,
            IsErrorOutput: isError,
            DurationMs: durationMs);

        var targetSummary = BuildTargetSummary(agent, description, normalizedLabel, jobId);
        var stateCn = toolStatus switch
        {
            ToolCallStatus.Failed => "失败",
            ToolCallStatus.Cancelled => "已停止",
            _ => "完成"
        };
        var lineText = $"子代理结果 [{stateCn}] {targetSummary}".TrimEnd() +
                       (reportBody.Length > 0 ? "\n" + reportBody : errorText is { Length: > 0 } ? "\n" + errorText : "");
        return new NotificationSegment("tool", lineText, snapshot);
    }

    private static NotificationSegment BuildBackgroundCommandSegment(Dictionary<string, string> attrs, string body)
    {
        var command = GetAttr(attrs, "command") ?? "后台命令";
        var success = !string.Equals(GetAttr(attrs, "success"), "false", StringComparison.OrdinalIgnoreCase);
        var status = success ? ToolCallStatus.Completed : ToolCallStatus.Failed;
        var cleanBody = body.Trim();
        var argsJson = JsonSerializer.Serialize(new { command }, JsonOptions);
        var snapshot = new ToolCallSnapshot(
            BackgroundCommandToolName,
            argsJson,
            status,
            StatusText: null,
            Output: cleanBody,
            IsErrorOutput: !success,
            DurationMs: null);
        var stateCn = success ? "完成" : "失败";
        var lineText = $"后台命令 [{stateCn}] {command}".TrimEnd() +
                       (cleanBody.Length > 0 ? "\n" + cleanBody : "");
        return new NotificationSegment("tool", lineText, snapshot);
    }

    private static bool ParseBracketHeader(string line, out string? agent, out string? workspace, out string? description)
    {
        agent = null;
        workspace = null;
        description = null;
        const string prefix = "[子代理 ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(']'))
            return false;
        var inner = line[prefix.Length..^1].Trim();
        if (inner.Length == 0) return false;
        var parts = inner.Split(" · ", 3, StringSplitOptions.TrimEntries);
        if (parts.Length >= 1 && parts[0].Length > 0) agent = parts[0];
        if (parts.Length >= 2 && parts[1].Length > 0) workspace = parts[1];
        if (parts.Length >= 3 && parts[2].Length > 0) description = parts[2];
        return agent is not null;
    }

    private static string ExtractTrailingPatch(string text, out string? patch)
    {
        patch = null;
        if (string.IsNullOrEmpty(text)) return text;
        const string open = "<patch>\n";
        const string close = "\n</patch>";
        var start = text.LastIndexOf(open, StringComparison.Ordinal);
        if (start < 0) return text;
        var end = text.IndexOf(close, start + open.Length, StringComparison.Ordinal);
        if (end < 0) return text;
        var after = text[(end + close.Length)..].Trim();
        if (after.Length > 0) return text;
        patch = text[(start + open.Length)..end].TrimEnd('\r', '\n');
        return text[..start].TrimEnd();
    }

    private static string? NormalizeLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var trimmed = label.Trim();
        if (trimmed.StartsWith("subagent:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["subagent:".Length..].Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    private static string BuildTargetSummary(string? agent, string? description, string? label, string? jobId)
    {
        if (!string.IsNullOrWhiteSpace(agent) && !string.IsNullOrWhiteSpace(description))
            return $"{agent} · {description}";
        if (!string.IsNullOrWhiteSpace(agent))
            return agent!;
        if (!string.IsNullOrWhiteSpace(description))
            return description!;
        if (!string.IsNullOrWhiteSpace(label))
            return label!;
        return jobId ?? "";
    }

    private static bool TryReadMeta(string line, string prefix, out string value)
    {
        if (line.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = line[prefix.Length..].Trim();
            return true;
        }
        value = "";
        return false;
    }

    private static Dictionary<string, string> ParseAttributes(string attrsText)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(attrsText)) return map;
        foreach (Match match in AttrRegex.Matches(attrsText))
        {
            var name = match.Groups["name"].Value;
            var value = UnescapeXmlAttr(match.Groups["value"].Value);
            map[name] = value;
        }
        return map;
    }

    private static string? GetAttr(Dictionary<string, string> attrs, string name) =>
        attrs.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string UnescapeXmlAttr(string value) =>
        value.Replace("&quot;", "\"", StringComparison.Ordinal)
             .Replace("&lt;", "<", StringComparison.Ordinal)
             .Replace("&gt;", ">", StringComparison.Ordinal)
             .Replace("&amp;", "&", StringComparison.Ordinal);
}
