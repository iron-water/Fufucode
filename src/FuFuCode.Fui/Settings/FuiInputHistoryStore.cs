using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Fui;

internal sealed record FuiInputHistoryEntry(string Text, string? Project, DateTimeOffset CommittedUtc);

internal sealed record StoredAtomRef(
    int Id,
    ComposerAtomKind Kind,
    string Token,
    int LineCount,
    string? ContentHash = null,
    string? InlineExpansion = null,
    string? AttachmentPath = null,
    string? DetailLabel = null,
    string? FormatBadge = null,
    string? Selector = null,
    bool WrapAsPastedContent = false);

internal sealed record StoredDraftSnapshot(string DisplayText, int Cursor, StoredAtomRef[] Atoms);

// Cross-session prompt history persisted under <dataRoot>/fui/input-history.sqlite.
// Null or unwritable paths degrade safely so headless unit tests never leak state to disk.
internal sealed class FuiInputHistoryStore
{
    private const int MaxStoredRows = 1000;
    private const int MaxTextLength = 64 * 1024;
    private readonly string _databasePath;
    private readonly object _gate = new();
    private bool _initialized;

    private FuiInputHistoryStore(string databasePath) => _databasePath = databasePath;

    internal static FuiInputHistoryStore? OpenOrNull(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        try
        {
            var folder = Path.Combine(dataRoot, "fui");
            Directory.CreateDirectory(folder);
            var store = new FuiInputHistoryStore(Path.Combine(folder, "input-history.sqlite"));
            store.EnsureSchema();
            return store;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            return null;
        }
    }

    internal void Record(string text, string? project, string? sessionId) =>
        RecordStructured(text, null, null, project, sessionId);

    internal void RecordStructured(string expandedText, ComposerDraftState? draft, PasteCacheStore? pasteCache,
        string? project, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(expandedText)) return;
        var stored = expandedText.Length > MaxTextLength ? expandedText[..MaxTextLength] : expandedText;
        var atomsJson = SerializeDraftSnapshot(draft, pasteCache);
        lock (_gate)
        {
            try
            {
                EnsureSchema();
                using var connection = Open();
                using var del = connection.CreateCommand();
                del.CommandText = "DELETE FROM input_history WHERE text = $text;";
                del.Parameters.AddWithValue("$text", stored);
                del.ExecuteNonQuery();

                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO input_history(text, project, session_id, committed_utc, atoms_json)
                    VALUES($text, $project, $session, $utc, $atoms);
                    """;
                insert.Parameters.AddWithValue("$text", stored);
                insert.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);
                insert.Parameters.AddWithValue("$session", (object?)sessionId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
                insert.Parameters.AddWithValue("$atoms", (object?)atomsJson ?? DBNull.Value);
                insert.ExecuteNonQuery();

                using var trim = connection.CreateCommand();
                trim.CommandText = """
                    DELETE FROM input_history
                    WHERE id NOT IN (SELECT id FROM input_history ORDER BY id DESC LIMIT $limit);
                    """;
                trim.Parameters.AddWithValue("$limit", MaxStoredRows);
                trim.ExecuteNonQuery();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
            }
        }
    }

    internal IReadOnlyList<(string ExpandedText, ComposerDraftState? Draft)> RecentStructured(PasteCacheStore? pasteCache, int limit = 100)
    {
        lock (_gate)
        {
            try
            {
                EnsureSchema();
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT text, atoms_json FROM (
                        SELECT id, text, atoms_json FROM input_history ORDER BY id DESC LIMIT $limit
                    ) ORDER BY id ASC;
                    """;
                command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                using var reader = command.ExecuteReader();
                var items = new List<(string, ComposerDraftState?)>();
                while (reader.Read())
                {
                    var text = reader.GetString(0);
                    var rawJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                    items.Add((text, DeserializeDraftSnapshot(rawJson, pasteCache)));
                }
                return items;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                return [];
            }
        }
    }

    private static string? SerializeDraftSnapshot(ComposerDraftState? draft, PasteCacheStore? pasteCache)
    {
        if (draft?.Atoms is not { Count: > 0 } atoms) return null;
        try
        {
            var refs = new List<StoredAtomRef>(atoms.Count);
            foreach (var atom in atoms.Values)
            {
                if (atom.Kind == ComposerAtomKind.Paste)
                {
                    var hash = atom.ContentHash ?? PasteCacheStore.ComputeHash(atom.Expansion);
                    if (pasteCache is not null && atom.Expansion.Length >= PasteCacheStore.DiskThresholdChars)
                    {
                        pasteCache.Store(atom.Expansion);
                        refs.Add(new(atom.Id, atom.Kind, atom.Token, atom.LineCount,
                            ContentHash: hash, DetailLabel: atom.DetailLabel, FormatBadge: atom.FormatBadge,
                            WrapAsPastedContent: atom.WrapAsPastedContent));
                    }
                    else
                    {
                        refs.Add(new(atom.Id, atom.Kind, atom.Token, atom.LineCount,
                            ContentHash: hash,
                            InlineExpansion: atom.Expansion.Length <= 4096 ? atom.Expansion : null,
                            DetailLabel: atom.DetailLabel, FormatBadge: atom.FormatBadge,
                            WrapAsPastedContent: atom.WrapAsPastedContent));
                    }
                }
                else
                {
                    refs.Add(new(atom.Id, atom.Kind, atom.Token, atom.LineCount,
                        ContentHash: atom.ContentHash,
                        InlineExpansion: atom.Expansion,
                        AttachmentPath: atom.AttachmentPath,
                        DetailLabel: atom.DetailLabel,
                        FormatBadge: atom.FormatBadge,
                        Selector: atom.Selector));
                }
            }
            return JsonSerializer.Serialize(new StoredDraftSnapshot(draft.Text, draft.Cursor, [.. refs]));
        }
        catch
        {
            return null;
        }
    }

    private static ComposerDraftState? DeserializeDraftSnapshot(string? json, PasteCacheStore? pasteCache)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var snap = JsonSerializer.Deserialize<StoredDraftSnapshot>(json);
            if (snap is null || snap.Atoms is not { Length: > 0 }) return null;
            var map = new Dictionary<string, ComposerAtom>(snap.Atoms.Length, StringComparer.Ordinal);
            foreach (var item in snap.Atoms)
            {
                if (string.IsNullOrEmpty(item.Token)) continue;
                if (item.Kind == ComposerAtomKind.Paste)
                {
                    string expansion;
                    var unavailable = false;
                    if (item.InlineExpansion is not null)
                        expansion = item.InlineExpansion;
                    else if (item.ContentHash is { Length: > 0 } h && pasteCache is not null && pasteCache.TryGet(h, out var cached))
                        expansion = cached;
                    else
                    {
                        expansion = "";
                        unavailable = true;
                    }
                    if (unavailable) continue; // Fall back cleanly instead of injecting empty dead placeholder.
                    map[item.Token] = new(item.Id, item.Kind, item.Token, expansion, item.LineCount,
                        DetailLabel: item.DetailLabel, ContentHash: item.ContentHash,
                        FormatBadge: item.FormatBadge, WrapAsPastedContent: item.WrapAsPastedContent);
                }
                else
                {
                    map[item.Token] = new(item.Id, item.Kind, item.Token, item.InlineExpansion ?? "", item.LineCount,
                        AttachmentPath: item.AttachmentPath, DetailLabel: item.DetailLabel,
                        ContentHash: item.ContentHash, FormatBadge: item.FormatBadge, Selector: item.Selector);
                }
            }
            return map.Count == 0 ? null : new(snap.DisplayText, snap.Cursor, map);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal IReadOnlyList<string> Recent(int limit = 100)
    {
        lock (_gate)
        {
            try
            {
                EnsureSchema();
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT text FROM (
                        SELECT id, text FROM input_history ORDER BY id DESC LIMIT $limit
                    ) ORDER BY id ASC;
                    """;
                command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                using var reader = command.ExecuteReader();
                var items = new List<string>();
                while (reader.Read()) items.Add(reader.GetString(0));
                return items;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                return [];
            }
        }
    }

    internal IReadOnlyList<FuiInputHistoryEntry> Search(string query = "", int limit = 200)
    {
        lock (_gate)
        {
            try
            {
                EnsureSchema();
                using var connection = Open();
                using var command = connection.CreateCommand();
                if (string.IsNullOrWhiteSpace(query))
                {
                    command.CommandText = "SELECT text, project, committed_utc FROM input_history ORDER BY id DESC LIMIT $limit;";
                }
                else
                {
                    command.CommandText = "SELECT text, project, committed_utc FROM input_history WHERE text LIKE $pattern ESCAPE '\\' ORDER BY id DESC LIMIT $limit;";
                    command.Parameters.AddWithValue("$pattern", "%" + EscapeLike(query.Trim()) + "%");
                }
                command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
                using var reader = command.ExecuteReader();
                var items = new List<FuiInputHistoryEntry>();
                while (reader.Read())
                {
                    var text = reader.GetString(0);
                    var project = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var utc = DateTimeOffset.TryParse(reader.GetString(2), out var parsed)
                        ? parsed : DateTimeOffset.MinValue;
                    items.Add(new(text, project, utc));
                }
                return items;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                return [];
            }
        }
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private void EnsureSchema()
    {
        if (_initialized) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS input_history (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                text TEXT NOT NULL,
                project TEXT,
                session_id TEXT,
                committed_utc TEXT NOT NULL,
                atoms_json TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_input_history_utc ON input_history(committed_utc DESC);
            """;
        command.ExecuteNonQuery();
        try
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE input_history ADD COLUMN atoms_json TEXT;";
            alter.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Column already exists on migrated or freshly created databases.
        }
        _initialized = true;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        connection.Open();
        return connection;
    }
}
