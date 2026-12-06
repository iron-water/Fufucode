using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;

namespace Fufucode.AutoDev.Graph;

internal static class GraphStorage
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    internal static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new InvalidDataException("Unreadable Graph data: " + typeof(T).Name);
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal static string HashUpper(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Id(string kind) => kind + "-" + Guid.NewGuid().ToString("N");
    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string PathKey(string path) => OperatingSystem.IsWindows() ? Canonical(path).ToUpperInvariant() : Canonical(path);

    internal static SqliteConnection Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 15
        }.ToString());
        c.Open();
        Execute(c, null, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=15000;");
        return c;
    }

    internal static int Execute(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        using var q = Command(c, tx, sql, parameters);
        return q.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        using var q = Command(c, tx, sql, parameters);
        var value = q.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    internal static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = sql;
        foreach (var (name, value) in parameters) q.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return q;
    }

    internal static List<T> Query<T>(SqliteConnection c, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> read,
        params (string, object?)[] parameters)
    {
        using var q = Command(c, tx, sql, parameters);
        using var r = q.ExecuteReader();
        var result = new List<T>();
        while (r.Read()) result.Add(read(r));
        return result;
    }

    internal static string PutBlob(SqliteConnection c, SqliteTransaction tx, string body)
    {
        var hash = Hash(body);
        Execute(c, tx, "INSERT OR IGNORE INTO graph_blobs(hash,body) VALUES($h,$b)", ("$h", hash), ("$b", body));
        return hash;
    }

    internal static string GetBlob(SqliteConnection c, SqliteTransaction tx, string hash) =>
        Scalar(c, tx, "SELECT body FROM graph_blobs WHERE hash=$h", ("$h", hash)) as string
            ?? throw new InvalidDataException("Missing Graph revision blob: " + hash);

    internal static string OrganizationMetadata(GraphOrganizationSnapshot state) => Serialize(state with { Messages = [] });

    internal static GraphOrganizationSnapshot ReadStoredOrganization(SqliteConnection c, SqliteTransaction tx, string json) =>
        WithMail(c, tx, Deserialize<GraphOrganizationSnapshot>(json));

    internal static void StoreMail(SqliteConnection c, SqliteTransaction tx, GraphOrganizationSnapshot state, IEnumerable<GraphOrganizationMessage> changed)
    {
        foreach (var m in changed)
            Execute(c, tx, "INSERT OR REPLACE INTO graph_mail_versions VALUES($p,$id,$v,$body)",
                ("$p", state.ProjectId), ("$id", m.Id), ("$v", state.Version), ("$body", Serialize(m)));
    }

    internal static GraphOrganizationSnapshot WithMail(SqliteConnection c, SqliteTransaction tx, GraphOrganizationSnapshot state) => state with
    {
        Messages = Query(c, tx, """
            SELECT body FROM (SELECT body, ROW_NUMBER() OVER(PARTITION BY message_id ORDER BY version DESC) AS n
              FROM graph_mail_versions WHERE project_id=$p AND version<=$v) WHERE n=1
            """, r => Deserialize<GraphOrganizationMessage>(r.GetString(0)), ("$p", state.ProjectId), ("$v", state.Version))
            .OrderBy(m => m.Sequence).ToArray()
    };

    /// <summary>Unified GraphAuthority schema version. Strictly above legacy RebirthKernel v2.</summary>
    internal const int SchemaVersion = 3;

    private static readonly string[] LegacyTables =
    [
        "graph_state", "graph_receipts", "graph_run_links", "graph_ticket_links",
        "graph_evidence_sources", "graph_organization_commands", "graph_org_revision",
        "graph_lead_cycle_events", "graph_lead_cycle_preferences", "graph_lead_cycle_batches",
        "graph_scope_cycle_events"
    ];

    private static readonly (string Table, string[] RequiredColumns)[] RequiredUnifiedColumns =
    [
        ("graph_projects", ["project_id", "project_path", "title", "status", "purpose", "acceptance_json",
            "allowed_paths_json", "autonomy_mode", "brief_version", "authority_revision", "revision",
            "synced_authority_revision", "options_json", "autonomy", "budget_started_utc", "created_utc", "updated_utc"]),
        ("graph_tickets", ["ticket_id", "project_id", "title", "goal", "acceptance_json", "acceptance_digest",
            "route", "status", "owner", "plan_version", "mandate_json", "priority", "session_id", "created_utc", "updated_utc"]),
        ("graph_runs", ["run_id", "ticket_id", "executor", "model", "workspace", "status", "started_utc",
            "ended_utc", "terminal_code", "detail", "settled", "session_id", "stop_requested"]),
        ("graph_evidence", ["evidence_id", "ticket_id", "run_id", "kind", "criterion", "reference", "passed",
            "verifier", "created_utc", "valid", "acceptance_digest", "file_path", "content_hash", "content_size", "observed_utc"]),
        ("graph_entries", ["entry_id", "project_id", "ticket_id", "module_id", "kind", "actor", "text", "reference", "created_utc", "version"]),
        ("graph_commands", ["project_id", "scope", "command_id", "payload_hash", "result_json"]),
        ("graph_revisions", ["project_id", "version", "summary", "created_utc", "title", "purpose", "status",
            "org_version", "modules_hash", "relations_hash", "sources_hash", "tickets_hash", "runs_hash",
            "evidence_hash", "decisions_hash", "inputs_hash", "org_hash"])
    ];

    internal static void EnsureDatabaseSchema(string databasePath)
    {
        var archiveLegacy = false;
        var legacyVersion = 0;
        using (var c = Open(databasePath))
        {
            var userVersion = Convert.ToInt32(Scalar(c, null, "PRAGMA user_version") ?? 0);
            if (userVersion > SchemaVersion)
                throw new InvalidOperationException($"Graph schema {userVersion} is newer than this app (supported: {SchemaVersion}).");
            if (userVersion == SchemaVersion) return;

            var tables = Query(c, null,
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'",
                r => r.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (tables.Count == 0 || (userVersion == 0 && IsCompatibleUnifiedSchema(c, tables)))
            {
                using var tx = c.BeginTransaction();
                Migrate(c, tx);
                Execute(c, tx, $"PRAGMA user_version={SchemaVersion}");
                tx.Commit();
                return;
            }

            archiveLegacy = true;
            legacyVersion = userVersion;
        }

        if (archiveLegacy)
        {
            SqliteConnection.ClearAllPools();
            ArchiveLegacyDatabase(databasePath, legacyVersion);
        }

        using var fresh = Open(databasePath);
        using var freshTx = fresh.BeginTransaction();
        Migrate(fresh, freshTx);
        Execute(fresh, freshTx, $"PRAGMA user_version={SchemaVersion}");
        freshTx.Commit();
    }

    private static bool IsCompatibleUnifiedSchema(SqliteConnection c, HashSet<string> tables)
    {
        if (tables.Any(t => t.StartsWith("rb_", StringComparison.OrdinalIgnoreCase))) return false;
        if (LegacyTables.Any(tables.Contains)) return false;
        foreach (var (table, required) in RequiredUnifiedColumns)
        {
            if (!tables.Contains(table)) continue;
            var actual = Query(c, null, $"PRAGMA table_info({table})", r => r.GetString(1))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (required.Any(col => !actual.Contains(col))) return false;
        }
        return true;
    }

    private static void ArchiveLegacyDatabase(string databasePath, int legacyVersion)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var archived = $"{databasePath}.legacy-v{legacyVersion}-{stamp}.bak";
        var suffix = 0;
        while (File.Exists(archived))
            archived = $"{databasePath}.legacy-v{legacyVersion}-{stamp}-{++suffix}.bak";
        if (File.Exists(databasePath)) File.Move(databasePath, archived);
        foreach (var companion in new[] { "-wal", "-shm" })
        {
            var source = databasePath + companion;
            if (File.Exists(source)) File.Move(source, archived + companion);
        }
        System.Diagnostics.Trace.TraceWarning($"Archived incompatible legacy Graph database '{databasePath}' to '{archived}'.");
    }

    internal static void Migrate(SqliteConnection c, SqliteTransaction tx) => Execute(c, tx, """
        CREATE TABLE IF NOT EXISTS graph_projects (
          project_id TEXT PRIMARY KEY,
          project_path TEXT NOT NULL DEFAULT '',
          title TEXT NOT NULL,
          status TEXT NOT NULL DEFAULT 'Active',
          purpose TEXT NOT NULL DEFAULT '',
          acceptance_json TEXT NOT NULL DEFAULT '[]',
          allowed_paths_json TEXT NOT NULL DEFAULT '[]',
          autonomy_mode TEXT NOT NULL DEFAULT 'Propose',
          brief_version INTEGER NOT NULL DEFAULT 1,
          authority_revision INTEGER NOT NULL DEFAULT 1,
          revision INTEGER NOT NULL DEFAULT 0,
          synced_authority_revision INTEGER NOT NULL DEFAULT 0,
          options_json TEXT NOT NULL DEFAULT '{}',
          autonomy INTEGER NOT NULL DEFAULT 0,
          budget_started_utc INTEGER,
          created_utc INTEGER NOT NULL,
          updated_utc INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS graph_tickets (
          ticket_id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          title TEXT NOT NULL,
          goal TEXT NOT NULL,
          acceptance_json TEXT NOT NULL,
          acceptance_digest TEXT NOT NULL,
          route TEXT NOT NULL,
          status TEXT NOT NULL,
          owner TEXT NOT NULL,
          plan_version INTEGER NOT NULL,
          mandate_json TEXT,
          priority TEXT NOT NULL DEFAULT 'P1',
          session_id TEXT,
          created_utc INTEGER NOT NULL,
          updated_utc INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS graph_tickets_project ON graph_tickets(project_id,status);
        CREATE TABLE IF NOT EXISTS graph_ticket_modules (
          ticket_id TEXT NOT NULL REFERENCES graph_tickets(ticket_id),
          module_id TEXT NOT NULL,
          PRIMARY KEY(ticket_id,module_id));
        CREATE TABLE IF NOT EXISTS graph_runs (
          run_id TEXT PRIMARY KEY,
          ticket_id TEXT NOT NULL REFERENCES graph_tickets(ticket_id),
          executor TEXT NOT NULL,
          model TEXT NOT NULL,
          workspace TEXT NOT NULL,
          status TEXT NOT NULL,
          started_utc INTEGER NOT NULL,
          ended_utc INTEGER,
          terminal_code TEXT,
          detail TEXT,
          settled INTEGER NOT NULL DEFAULT 0,
          session_id TEXT,
          stop_requested INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS graph_runs_ticket ON graph_runs(ticket_id,status);
        CREATE TABLE IF NOT EXISTS graph_evidence (
          evidence_id TEXT PRIMARY KEY,
          ticket_id TEXT NOT NULL REFERENCES graph_tickets(ticket_id),
          run_id TEXT,
          kind TEXT NOT NULL,
          criterion TEXT NOT NULL,
          reference TEXT NOT NULL,
          passed INTEGER NOT NULL,
          verifier TEXT NOT NULL,
          created_utc INTEGER NOT NULL,
          valid INTEGER NOT NULL DEFAULT 1,
          acceptance_digest TEXT NOT NULL,
          file_path TEXT,
          content_hash TEXT,
          content_size INTEGER,
          observed_utc INTEGER);
        CREATE INDEX IF NOT EXISTS graph_evidence_ticket ON graph_evidence(ticket_id,criterion);
        CREATE TABLE IF NOT EXISTS graph_decisions (
          decision_id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          ticket_id TEXT,
          kind TEXT NOT NULL,
          actor TEXT NOT NULL,
          target TEXT NOT NULL,
          scope TEXT NOT NULL,
          text TEXT NOT NULL,
          created_utc INTEGER NOT NULL,
          status TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS graph_decisions_project ON graph_decisions(project_id,status);
        CREATE TABLE IF NOT EXISTS graph_inputs (
          input_id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          ticket_id TEXT,
          actor TEXT NOT NULL,
          kind TEXT NOT NULL,
          text TEXT NOT NULL,
          state TEXT NOT NULL,
          created_utc INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS graph_inputs_project ON graph_inputs(project_id,state);
        CREATE TABLE IF NOT EXISTS graph_events (
          cursor INTEGER PRIMARY KEY AUTOINCREMENT,
          event_id TEXT NOT NULL UNIQUE,
          type TEXT NOT NULL,
          project_id TEXT NOT NULL,
          ticket_id TEXT,
          payload_json TEXT NOT NULL,
          occurred_utc INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS graph_events_project ON graph_events(project_id,type,cursor);
        CREATE TABLE IF NOT EXISTS graph_commands (
          project_id TEXT NOT NULL,
          scope TEXT NOT NULL,
          command_id TEXT NOT NULL,
          payload_hash TEXT NOT NULL,
          result_json TEXT NOT NULL,
          PRIMARY KEY(project_id,scope,command_id));
        CREATE TABLE IF NOT EXISTS graph_modules (
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          module_id TEXT NOT NULL,
          parent_id TEXT,
          module_json TEXT NOT NULL,
          origin TEXT NOT NULL,
          actor TEXT NOT NULL,
          version INTEGER NOT NULL,
          PRIMARY KEY(project_id,module_id));
        CREATE TABLE IF NOT EXISTS graph_relations (
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          relation_id TEXT NOT NULL,
          relation_json TEXT NOT NULL,
          origin TEXT NOT NULL,
          actor TEXT NOT NULL,
          version INTEGER NOT NULL,
          PRIMARY KEY(project_id,relation_id));
        CREATE TABLE IF NOT EXISTS graph_sources (
          project_id TEXT NOT NULL,
          entity_id TEXT NOT NULL,
          source_path TEXT NOT NULL,
          source_kind TEXT NOT NULL,
          content_hash TEXT NOT NULL,
          detail TEXT NOT NULL,
          observed_utc INTEGER NOT NULL,
          version INTEGER NOT NULL,
          PRIMARY KEY(project_id,entity_id,source_path,source_kind));
        CREATE TABLE IF NOT EXISTS graph_session_links (
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          session_id TEXT NOT NULL,
          ticket_id TEXT NOT NULL DEFAULT '',
          PRIMARY KEY(project_id,session_id,ticket_id));
        CREATE TABLE IF NOT EXISTS graph_entries (
          entry_id TEXT PRIMARY KEY,
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          ticket_id TEXT REFERENCES graph_tickets(ticket_id),
          module_id TEXT,
          kind TEXT NOT NULL,
          actor TEXT NOT NULL,
          text TEXT NOT NULL,
          reference TEXT,
          created_utc INTEGER NOT NULL,
          version INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS graph_entries_project ON graph_entries(project_id,created_utc);
        CREATE INDEX IF NOT EXISTS graph_entries_version ON graph_entries(project_id,version);
        CREATE INDEX IF NOT EXISTS graph_review_plans ON graph_entries(project_id,version,reference)
          WHERE kind='organization-review-plan' AND actor='host';
        CREATE INDEX IF NOT EXISTS graph_review_results ON graph_entries(project_id,reference)
          WHERE kind='organization-review-result' AND actor='host';
        CREATE TABLE IF NOT EXISTS graph_blobs (
          hash TEXT PRIMARY KEY,
          body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS graph_revisions (
          project_id TEXT NOT NULL REFERENCES graph_projects(project_id),
          version INTEGER NOT NULL,
          summary TEXT NOT NULL,
          created_utc INTEGER NOT NULL,
          title TEXT NOT NULL,
          purpose TEXT NOT NULL,
          status TEXT NOT NULL,
          org_version INTEGER NOT NULL,
          modules_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          relations_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          sources_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          tickets_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          runs_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          evidence_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          decisions_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          inputs_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          org_hash TEXT NOT NULL REFERENCES graph_blobs(hash),
          PRIMARY KEY(project_id,version));
        CREATE TABLE IF NOT EXISTS graph_organization (
          project_id TEXT PRIMARY KEY REFERENCES graph_projects(project_id),
          version INTEGER NOT NULL,
          state_json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS graph_mail_versions (
          project_id TEXT NOT NULL,
          message_id TEXT NOT NULL,
          version INTEGER NOT NULL,
          body TEXT NOT NULL,
          PRIMARY KEY(project_id,message_id,version));
        CREATE TABLE IF NOT EXISTS graph_mail_cursors (
          project_id TEXT NOT NULL,
          recipient_id TEXT NOT NULL,
          delivered_through INTEGER NOT NULL DEFAULT 0,
          read_through INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(project_id,recipient_id));
        CREATE TABLE IF NOT EXISTS graph_coordination_events (
          sequence INTEGER PRIMARY KEY AUTOINCREMENT,
          project_id TEXT NOT NULL,
          owner_id TEXT NOT NULL,
          event_key TEXT NOT NULL,
          source_ticket TEXT,
          payload TEXT NOT NULL,
          coordination_ticket TEXT,
          UNIQUE(project_id,owner_id,event_key));
        CREATE TABLE IF NOT EXISTS graph_coordination_preferences (
          project_id TEXT NOT NULL,
          owner_id TEXT NOT NULL,
          planned_watermark INTEGER NOT NULL DEFAULT 0,
          session_id TEXT,
          PRIMARY KEY(project_id,owner_id));
        CREATE TABLE IF NOT EXISTS graph_coordination_batches (
          project_id TEXT NOT NULL,
          owner_id TEXT NOT NULL,
          ticket_id TEXT PRIMARY KEY,
          from_watermark INTEGER NOT NULL,
          through_watermark INTEGER NOT NULL,
          state TEXT NOT NULL DEFAULT 'dispatched');
        """);
}

internal static class GraphModuleScope
{
    internal static Dictionary<string, string?> Parents(IEnumerable<GraphModule> modules) =>
        modules.ToDictionary(m => m.Id, m => m.ParentId, StringComparer.Ordinal);

    internal static bool IsInScope(IReadOnlyDictionary<string, string?> parents, IEnumerable<string> scope, string moduleId)
    {
        var allowed = scope as IReadOnlySet<string> ?? scope.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (string? id = moduleId; id is not null && seen.Add(id); id = parents.GetValueOrDefault(id))
            if (allowed.Contains(id)) return true;
        return false;
    }

    internal static bool Contains(IReadOnlyDictionary<string, string?> parents, string root, string moduleId)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (string? current = moduleId; current is not null && seen.Add(current); current = parents.GetValueOrDefault(current))
            if (current == root) return true;
        return false;
    }

    internal static string[] CollectDescendants(IEnumerable<GraphModule> modules, IEnumerable<string> roots)
    {
        var byParent = modules.Where(m => m.ParentId is not null).ToLookup(m => m.ParentId!, m => m.Id, StringComparer.Ordinal);
        var scope = new HashSet<string>(roots, StringComparer.Ordinal);
        var queue = new Queue<string>(scope);
        while (queue.TryDequeue(out var id))
            foreach (var child in byParent[id])
                if (scope.Add(child)) queue.Enqueue(child);
        return scope.Order(StringComparer.Ordinal).ToArray();
    }
}

/// <summary>Host identity aliases the existing project authority instead of cloning its tickets under a new id.</summary>
internal static class GraphProjectIdentity
{
    internal sealed record Binding(string Database, string AuthorityId, string ProjectPath);

    internal static Binding Resolve(string dataRoot, string hostId, string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        var canonical = GraphStorage.Canonical(projectPath);
        var key = GraphStorage.PathKey(canonical);
        var index = Path.Combine(dataRoot, "auto-dev", "graph", "projects.db");
        using var c = GraphStorage.Open(index);
        GraphStorage.Execute(c, null, """
            CREATE TABLE IF NOT EXISTS graph_project_paths (
              path_key TEXT PRIMARY KEY, project_path TEXT NOT NULL, database_path TEXT NOT NULL, authority_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS graph_project_aliases (
              host_id TEXT PRIMARY KEY, path_key TEXT NOT NULL REFERENCES graph_project_paths(path_key));
            """);
        using var tx = c.BeginTransaction();
        var prior = GraphStorage.Scalar(c, tx, "SELECT path_key FROM graph_project_aliases WHERE host_id=$host", ("$host", hostId)) as string;
        if (prior is not null && prior != key)
            throw new InvalidOperationException("Host project id already belongs to another project path.");
        var binding = GraphStorage.Query(c, tx,
            "SELECT database_path,authority_id,project_path FROM graph_project_paths WHERE path_key=$path",
            r => new Binding(r.GetString(0), r.GetString(1), r.GetString(2)), ("$path", key)).SingleOrDefault();
        var canonicalRoot = GraphStorage.Canonical(dataRoot) + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (binding is null)
        {
            binding = new Binding(RebirthPaths.Database(dataRoot, canonical), hostId, canonical);
            GraphStorage.Execute(c, tx, "INSERT INTO graph_project_paths VALUES($key,$path,$db,$authority)",
                ("$key", key), ("$path", canonical), ("$db", binding.Database), ("$authority", binding.AuthorityId));
        }
        else if (!GraphStorage.Canonical(binding.Database).StartsWith(canonicalRoot, pathComparison))
        {
            binding = binding with { Database = RebirthPaths.Database(dataRoot, canonical) };
            GraphStorage.Execute(c, tx, "UPDATE graph_project_paths SET database_path=$db WHERE path_key=$key",
                ("$db", binding.Database), ("$key", key));
        }
        GraphStorage.Execute(c, tx, "INSERT OR IGNORE INTO graph_project_aliases VALUES($host,$path)", ("$host", hostId), ("$path", key));
        tx.Commit();
        return binding;
    }
}
