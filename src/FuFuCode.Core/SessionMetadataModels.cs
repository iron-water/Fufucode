using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Core;

/// <summary>
/// 统一会话展示与协作元数据（App / FUI / CLI 共享同一 desktop.db 键空间）。
/// </summary>
public sealed record SessionPresentation(
    bool Pinned = false,
    bool Archived = false,
    bool Unread = false,
    List<string>? RowActions = null,
    /// <summary>用户亲手改过名字；自动取名永远不能覆盖它。</summary>
    bool NameUserSet = false,
    /// <summary>已经尝试过自动取名，避免每次回合结束重复调用。</summary>
    bool NameAutoAttempted = false,
    /// <summary>已经发送过第一条用户消息；未成立的空会话不进入会话列表。</summary>
    bool HasUserMessage = false)
{
    private const string Prefix = "session:presentation:v1:";
    private static string Key(string id) => Prefix + id;

    public static SessionPresentation Load(DesktopMetadataStore store, string id)
    {
        var json = store.GetPreference(Key(id));
        if (json is null) return new();
        try { return JsonSerializer.Deserialize<SessionPresentation>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public static IReadOnlyDictionary<string, SessionPresentation> LoadAll(DesktopMetadataStore store)
    {
        var raw = store.GetPreferencesByPrefix(Prefix);
        var result = new Dictionary<string, SessionPresentation>(raw.Count, StringComparer.Ordinal);
        foreach (var (key, json) in raw)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var id = key[Prefix.Length..];
            try { result[id] = JsonSerializer.Deserialize<SessionPresentation>(json) ?? new(); }
            catch (JsonException) { result[id] = new(); }
        }
        return result;
    }

    public static void Save(DesktopMetadataStore store, string id, SessionPresentation state) =>
        store.SetPreference(Key(id), JsonSerializer.Serialize(state));
}

/// <summary>
/// 会话是否已经“真正成立”：至少发送过一条用户消息或已命名。
/// App 与 FUI 共用同一判定与标记逻辑。
/// </summary>
public static class SessionPresence
{
    private static readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc, bool HasUser)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool HasUserMessage(DesktopMetadataStore store, SessionRecord session) =>
        SessionPresentation.Load(store, session.Id).HasUserMessage || HasUserMessageInFile(session);

    public static bool IsEstablished(DesktopMetadataStore store, SessionRecord session) =>
        HasUserMessage(store, session) || !string.IsNullOrWhiteSpace(session.Name);

    /// <summary>把会话标记为已成立（发送第一条消息时调用，无需等文件落盘）。</summary>
    public static void MarkEstablished(DesktopMetadataStore store, string sessionId)
    {
        var presentation = SessionPresentation.Load(store, sessionId);
        if (presentation.HasUserMessage) return;
        SessionPresentation.Save(store, sessionId, presentation with { HasUserMessage = true });
    }

    private static bool HasUserMessageInFile(SessionRecord session)
    {
        var path = session.FilePath;
        if (path is not { Length: > 0 } || !File.Exists(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (Cache.TryGetValue(path, out var cached) &&
                cached.Length == info.Length && cached.WriteUtc == info.LastWriteTimeUtc)
                return cached.HasUser;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            var hasUser = path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                ? text.Contains("\"role\":\"user\"", StringComparison.Ordinal) ||
                  text.Contains("\"role\": \"user\"", StringComparison.Ordinal)
                : text.Contains("\"Role\": 1", StringComparison.Ordinal) ||
                  text.Contains("\"Role\":1", StringComparison.Ordinal);
            Cache[path] = (info.Length, info.LastWriteTimeUtc, hasUser);
            return hasUser;
        }
        catch (Exception)
        {
            return true;
        }
    }
}

/// <summary>统一会话标题规则（App 与 FUI 共享）。</summary>
public static class SessionTitles
{
    public const string NewSession = "新会话";
    private const int MechanicalLength = 16;

    public static string Display(SessionRecord session) =>
        string.IsNullOrWhiteSpace(session.Name) ? NewSession : session.Name!;

    public static string Mechanical(string prompt)
    {
        var text = Collapse(prompt);
        if (text.Length == 0) return NewSession;
        return text.Length <= MechanicalLength ? text : text[..MechanicalLength].TrimEnd() + "…";
    }

    public static string NamingPrompt(string prompt) =>
        "为下面这段用户请求起一个简短中文会话标题，不超过 14 个字，" +
        "只输出标题本身，不要引号、句号、编号、前缀或任何解释。\n\n用户请求：\n" + Collapse(prompt, 600);

    public static string? SanitizeGenerated(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var text = reply.Trim().Split('\n')[0].Trim();
        text = text.Trim('"', '“', '”', '\'', '「', '」', '《', '》', '*', '`', '-', ' ');
        if (text.StartsWith("标题", StringComparison.Ordinal))
            text = text["标题".Length..].TrimStart(':', '：', ' ');
        text = text.Trim();
        if (text.Length == 0) return null;
        if (text.All(c => char.IsDigit(c) || c is ' ' or '-' or '_' or '.')) return null;
        return text.Length <= 24 ? text : text[..24].TrimEnd() + "…";
    }

    public static string? FirstUserText(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role != MessageRole.User) continue;
            var text = string.Join(' ', message.Blocks.OfType<TextBlock>().Select(block => block.Text));
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }

    private static string Collapse(string text, int max = 2000)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= max ? collapsed : collapsed[..max];
    }
}

/// <summary>项目归档状态（App 与 FUI 共享）。</summary>
public static class ProjectArchive
{
    private const string Key = "project:archive:v1";

    public static IReadOnlyList<string> Load(DesktopMetadataStore store)
    {
        var json = store.GetPreference(Key);
        if (json is null) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static IReadOnlySet<string> LoadSet(DesktopMetadataStore store) =>
        Load(store).ToHashSet(StringComparer.Ordinal);

    public static bool IsArchived(DesktopMetadataStore store, string projectId) =>
        projectId.Length > 0 && LoadSet(store).Contains(projectId);

    public static bool IsArchivedPath(DesktopMetadataStore store, string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath)) return false;
        return store.TryGetProject(projectPath) is { } project && IsArchived(store, project.Id);
    }

    public static void SetArchived(DesktopMetadataStore store, string projectId, bool archived)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var list = Load(store).Where(id => !string.Equals(id, projectId, StringComparison.Ordinal)).ToList();
        if (archived) list.Insert(0, projectId);
        store.SetPreference(Key, JsonSerializer.Serialize(list));
    }
}

/// <summary>会话是否已归档：显式归档，或所属项目已归档。</summary>
public static class SessionArchive
{
    public static bool IsArchived(DesktopMetadataStore store, SessionRecord record,
        IReadOnlySet<string>? archivedProjects = null) =>
        SessionPresentation.Load(store, record.Id).Archived ||
        (archivedProjects ?? ProjectArchive.LoadSet(store)).Contains(record.ProjectId);

    public static bool IsArchived(IReadOnlyDictionary<string, SessionPresentation> presentations,
        SessionRecord record, IReadOnlySet<string> archivedProjects) =>
        (presentations.TryGetValue(record.Id, out var presentation) && presentation.Archived) ||
        archivedProjects.Contains(record.ProjectId);
}

public sealed record SessionSummaryEntry(long Length, long LastWriteTicksUtc, bool Readable, int Count, string? Preview);

/// <summary>
/// 会话日志摘要缓存（键控 (Length, LastWriteTicksUtc)）：避免每次启动后首次 /resume 重新扫描几十上百 MB 的历史 .jsonl；
/// 任何长度或最后修改时间戳变化均立即失效并按实重扫。
/// </summary>
public static class SessionSummaryCache
{
    private const string Key = "session:summaries:v1";

    public static Dictionary<string, SessionSummaryEntry> Load(DesktopMetadataStore store)
    {
        var json = store.GetPreference(Key);
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, SessionSummaryEntry>>(json) is { } map
                ? new(map, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    public static void Save(DesktopMetadataStore store, IReadOnlyDictionary<string, SessionSummaryEntry> entries)
    {
        try
        {
            store.SetPreference(Key, JsonSerializer.Serialize(entries));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            // 缓存写入属纯加速优化；遇并发锁表或只读数据库时静默降级，不影响 /resume 主路径。
        }
    }
}
