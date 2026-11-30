using Microsoft.Data.Sqlite;

namespace Fufucode.Fui;

internal sealed record FuiInputHistoryEntry(string Text, string? Project, DateTimeOffset CommittedUtc);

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

    internal void Record(string text, string? project, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var stored = text.Length > MaxTextLength ? text[..MaxTextLength] : text;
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
                    INSERT INTO input_history(text, project, session_id, committed_utc)
                    VALUES($text, $project, $session, $utc);
                    """;
                insert.Parameters.AddWithValue("$text", stored);
                insert.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);
                insert.Parameters.AddWithValue("$session", (object?)sessionId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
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
                committed_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_input_history_utc ON input_history(committed_utc DESC);
            """;
        command.ExecuteNonQuery();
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
