using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

internal enum GraphAutonomyMode { Observe, Propose, WithinMandate, Restricted }
internal enum GraphProjectLifecycleStatus { Active, Paused, Completed, Archived }
internal enum GraphTicketState
{
    Proposed, Authorized, Active, WaitingPerson, WaitingDependency, WaitingResource,
    Review, ReplanRequired, NeedsReconciliation, HumanOwned, Done, Cancelled, Failed
}
internal enum GraphTicketPriority { P0, P1, P2, P3, P4 }
internal enum GraphRunState { Queued, Running, Completed, Failed, Interrupted, Unknown }
internal enum GraphRunOutcome { Completed, Failed, Interrupted, Unknown }
internal enum GraphEvidenceKind { Artifact, Test, Review, HumanAcceptance, Note }
internal enum GraphDecisionKind { Veto, Constraint, Plan, Stop, Takeover, Acceptance, Replan, Gate }
internal enum GraphInputKind { Query, Suggestion, Evidence, Veto, ScopeChange, Stop, Takeover, Answer, NewGoal }
internal enum GraphInputState { Received, Delivered, Read, Applied, Failed, Unknown }

internal sealed record GraphProjectRecord(
    string Id,
    string Path,
    string Title,
    GraphProjectLifecycleStatus Status,
    string Purpose,
    string[] Acceptance,
    string[] AllowedPaths,
    GraphAutonomyMode AutonomyMode,
    long BriefVersion,
    long AuthorityRevision,
    long Revision,
    long SyncedAuthorityRevision,
    GraphOptions Options,
    bool Autonomy,
    long? BudgetStartedUtc,
    long CreatedUtc,
    long UpdatedUtc);

internal sealed record GraphTicketRecord(
    string Id,
    string ProjectId,
    string Title,
    string Goal,
    string[] Acceptance,
    string AcceptanceDigest,
    string Route,
    GraphTicketState Status,
    string Owner,
    long PlanVersion,
    string? MandateJson,
    GraphTicketPriority Priority,
    string? SessionId,
    long CreatedUtc,
    long UpdatedUtc);

internal sealed record GraphRunRecord(
    string Id,
    string TicketId,
    string Executor,
    string Model,
    string Workspace,
    GraphRunState Status,
    long StartedUtc,
    long? EndedUtc,
    string? TerminalCode,
    string? Detail,
    bool Settled,
    string? SessionId,
    bool StopRequested);

internal sealed record GraphEvidenceRecord(
    string Id,
    string TicketId,
    string? RunId,
    GraphEvidenceKind Kind,
    string Criterion,
    string Reference,
    bool Passed,
    string Verifier,
    long CreatedUtc,
    bool Valid,
    string AcceptanceDigest = "");

internal sealed record GraphDecisionRecord(
    string Id,
    string ProjectId,
    string? TicketId,
    GraphDecisionKind Kind,
    string Actor,
    string Target,
    string Scope,
    string Text,
    long CreatedUtc,
    string Status);

internal sealed record GraphInputRecord(
    string Id,
    string ProjectId,
    string? TicketId,
    string Actor,
    GraphInputKind Kind,
    string Text,
    GraphInputState State,
    long CreatedUtc);

internal sealed record GraphVetoResult(GraphDecisionRecord Decision, int TicketsReplanned);

internal sealed record GraphAuthoritySnapshot(
    GraphProjectRecord Project,
    IReadOnlyList<GraphTicketRecord> Tickets,
    IReadOnlyList<GraphRunRecord> Runs,
    IReadOnlyList<GraphEvidenceRecord> Evidence,
    IReadOnlyList<GraphDecisionRecord> Decisions,
    IReadOnlyList<GraphInputRecord> Inputs);

/// <summary>Single SQLite authority for Graph projects, tickets, runs, evidence, decisions and human inputs.</summary>
internal sealed class GraphAuthority : IDisposable
{
    private const string AuthorityScope = "authority";
    private readonly string _path;
    private SqliteConnection? _scopeConnection;
    private SqliteTransaction? _scopeTransaction;

    internal GraphAuthority(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _path = Path.GetFullPath(databasePath);
        using var c = Open(_path);
        using var tx = c.BeginTransaction();
        Migrate(c, tx);
        tx.Commit();
    }

    internal string DatabasePath => _path;

    internal T Atomic<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        if (_scopeConnection is not null) return action(_scopeConnection, _scopeTransaction!);
        using var connection = Open(_path);
        using var transaction = connection.BeginTransaction();
        _scopeConnection = connection;
        _scopeTransaction = transaction;
        try
        {
            var result = action(connection, transaction);
            transaction.Commit();
            return result;
        }
        finally { _scopeConnection = null; _scopeTransaction = null; }
    }

    private T Mutate<T>(string commandId, string payload, Func<SqliteConnection, SqliteTransaction, T> action) =>
        Atomic((c, tx) => ExecuteCommand(c, tx, commandId, payload, action));

    private static T ExecuteCommand<T>(SqliteConnection c, SqliteTransaction tx, string commandId, string payload,
        Func<SqliteConnection, SqliteTransaction, T> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandId);
        var hash = HashUpper(payload);
        var prior = Query(c, tx,
            "SELECT payload_hash,result_json FROM graph_commands WHERE project_id='' AND scope=$scope AND command_id=$id",
            r => (Hash: r.GetString(0), Json: r.GetString(1)), ("$scope", AuthorityScope), ("$id", commandId)).SingleOrDefault();
        if (prior.Json is not null)
        {
            if (prior.Hash != hash)
                throw new InvalidOperationException("Command identity reused with different input.");
            return Deserialize<T>(prior.Json);
        }
        var result = action(c, tx);
        Execute(c, tx, "INSERT INTO graph_commands(project_id,scope,command_id,payload_hash,result_json) VALUES('',$scope,$id,$hash,$json)",
            ("$scope", AuthorityScope), ("$id", commandId), ("$hash", hash), ("$json", Serialize(result)));
        return result;
    }

    internal static string[] Clean(string[]? values) =>
        (values ?? []).Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    internal static string AcceptanceDigest(string[] criteria) => HashUpper(Serialize(Clean(criteria)));

    private static string Required(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value.Trim();
    }

    private static string[] DeserializeArray(string json) => Deserialize<string[]>(json);

    internal static GraphProjectRecord GetProject(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, """
            SELECT project_id,project_path,title,status,purpose,acceptance_json,allowed_paths_json,autonomy_mode,
                   brief_version,authority_revision,revision,synced_authority_revision,options_json,autonomy,
                   budget_started_utc,created_utc,updated_utc
            FROM graph_projects WHERE project_id=$id
            """, ReadProjectRow, ("$id", projectId)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown project: " + projectId);

    internal static GraphProjectRecord? TryGetProject(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, """
            SELECT project_id,project_path,title,status,purpose,acceptance_json,allowed_paths_json,autonomy_mode,
                   brief_version,authority_revision,revision,synced_authority_revision,options_json,autonomy,
                   budget_started_utc,created_utc,updated_utc
            FROM graph_projects WHERE project_id=$id
            """, ReadProjectRow, ("$id", projectId)).SingleOrDefault();

    private static GraphProjectRecord ReadProjectRow(SqliteDataReader r)
    {
        var optionsJson = r.GetString(12);
        var options = string.IsNullOrWhiteSpace(optionsJson) || optionsJson == "{}"
            ? new GraphOptions() : Deserialize<GraphOptions>(optionsJson);
        return new GraphProjectRecord(
            r.GetString(0), r.GetString(1), r.GetString(2),
            Enum.Parse<GraphProjectLifecycleStatus>(r.GetString(3)),
            r.GetString(4), DeserializeArray(r.GetString(5)), DeserializeArray(r.GetString(6)),
            Enum.Parse<GraphAutonomyMode>(r.GetString(7)),
            r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11),
            options, r.GetInt64(13) != 0, r.IsDBNull(14) ? null : r.GetInt64(14),
            r.GetInt64(15), r.GetInt64(16));
    }

    internal static GraphTicketRecord GetTicket(SqliteConnection c, SqliteTransaction? tx, string ticketId) =>
        Query(c, tx, """
            SELECT ticket_id,project_id,title,goal,acceptance_json,acceptance_digest,route,status,owner,
                   plan_version,mandate_json,priority,session_id,created_utc,updated_utc
            FROM graph_tickets WHERE ticket_id=$id
            """, ReadTicketRow, ("$id", ticketId)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown ticket: " + ticketId);

    internal static GraphTicketRecord GetProjectTicket(SqliteConnection c, SqliteTransaction? tx, string projectId, string ticketId) =>
        Query(c, tx, """
            SELECT ticket_id,project_id,title,goal,acceptance_json,acceptance_digest,route,status,owner,
                   plan_version,mandate_json,priority,session_id,created_utc,updated_utc
            FROM graph_tickets WHERE project_id=$project AND ticket_id=$id
            """, ReadTicketRow, ("$project", projectId), ("$id", ticketId)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown ticket in this project: " + ticketId);

    internal static GraphTicketRecord? TryGetProjectTicket(SqliteConnection c, SqliteTransaction? tx, string projectId, string ticketId) =>
        Query(c, tx, """
            SELECT ticket_id,project_id,title,goal,acceptance_json,acceptance_digest,route,status,owner,
                   plan_version,mandate_json,priority,session_id,created_utc,updated_utc
            FROM graph_tickets WHERE project_id=$project AND ticket_id=$id
            """, ReadTicketRow, ("$project", projectId), ("$id", ticketId)).SingleOrDefault();

    internal static bool TicketExists(SqliteConnection c, SqliteTransaction? tx, string projectId, string ticketId) =>
        Scalar(c, tx, "SELECT 1 FROM graph_tickets WHERE project_id=$project AND ticket_id=$id",
            ("$project", projectId), ("$id", ticketId)) is not null;

    internal static GraphTicketRecord[] ReadTickets(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, """
            SELECT ticket_id,project_id,title,goal,acceptance_json,acceptance_digest,route,status,owner,
                   plan_version,mandate_json,priority,session_id,created_utc,updated_utc
            FROM graph_tickets WHERE project_id=$project ORDER BY created_utc,ticket_id
            """, ReadTicketRow, ("$project", projectId)).ToArray();

    private static GraphTicketRecord ReadTicketRow(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            DeserializeArray(r.GetString(4)), r.GetString(5), r.GetString(6),
            Enum.Parse<GraphTicketState>(r.GetString(7)), r.GetString(8), r.GetInt64(9),
            r.IsDBNull(10) ? null : r.GetString(10), Enum.Parse<GraphTicketPriority>(r.GetString(11)),
            r.IsDBNull(12) ? null : r.GetString(12), r.GetInt64(13), r.GetInt64(14));

    internal static GraphRunRecord GetRun(SqliteConnection c, SqliteTransaction? tx, string runId) =>
        Query(c, tx, """
            SELECT run_id,ticket_id,executor,model,workspace,status,started_utc,ended_utc,terminal_code,detail,
                   settled,session_id,stop_requested
            FROM graph_runs WHERE run_id=$id
            """, ReadRunRow, ("$id", runId)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown run: " + runId);

    internal static GraphRunRecord? TryGetProjectRun(SqliteConnection c, SqliteTransaction? tx, string projectId, string runId) =>
        Query(c, tx, """
            SELECT r.run_id,r.ticket_id,r.executor,r.model,r.workspace,r.status,r.started_utc,r.ended_utc,
                   r.terminal_code,r.detail,r.settled,r.session_id,r.stop_requested
            FROM graph_runs r JOIN graph_tickets t ON t.ticket_id=r.ticket_id
            WHERE t.project_id=$project AND r.run_id=$id
            """, ReadRunRow, ("$project", projectId), ("$id", runId)).SingleOrDefault();

    internal static GraphRunRecord[] ReadRuns(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, """
            SELECT r.run_id,r.ticket_id,r.executor,r.model,r.workspace,r.status,r.started_utc,r.ended_utc,
                   r.terminal_code,r.detail,r.settled,r.session_id,r.stop_requested
            FROM graph_runs r JOIN graph_tickets t ON t.ticket_id=r.ticket_id
            WHERE t.project_id=$project ORDER BY r.started_utc,r.run_id
            """, ReadRunRow, ("$project", projectId)).ToArray();

    internal static GraphRunRecord[] ReadTicketRuns(SqliteConnection c, SqliteTransaction? tx, string ticketId) =>
        Query(c, tx, """
            SELECT run_id,ticket_id,executor,model,workspace,status,started_utc,ended_utc,terminal_code,detail,
                   settled,session_id,stop_requested
            FROM graph_runs WHERE ticket_id=$ticket ORDER BY started_utc,run_id
            """, ReadRunRow, ("$ticket", ticketId)).ToArray();

    internal static GraphRunRecord? GetLatestTicketRun(SqliteConnection c, SqliteTransaction? tx, string ticketId) =>
        Query(c, tx, """
            SELECT run_id,ticket_id,executor,model,workspace,status,started_utc,ended_utc,terminal_code,detail,
                   settled,session_id,stop_requested
            FROM graph_runs WHERE ticket_id=$ticket ORDER BY started_utc DESC, run_id DESC LIMIT 1
            """, ReadRunRow, ("$ticket", ticketId)).SingleOrDefault();

    internal static bool HasActiveRun(SqliteConnection c, SqliteTransaction? tx, string ticketId) =>
        Scalar(c, tx, "SELECT 1 FROM graph_runs WHERE ticket_id=$ticket AND status IN ('Queued','Running') LIMIT 1",
            ("$ticket", ticketId)) is not null;

    internal static bool HasRunStatus(SqliteConnection c, SqliteTransaction? tx, string ticketId, GraphRunState status) =>
        Scalar(c, tx, "SELECT 1 FROM graph_runs WHERE ticket_id=$ticket AND status=$status LIMIT 1",
            ("$ticket", ticketId), ("$status", status.ToString())) is not null;

    private static GraphRunRecord ReadRunRow(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            Enum.Parse<GraphRunState>(r.GetString(5)), r.GetInt64(6),
            r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9), r.GetInt32(10) != 0,
            r.IsDBNull(11) ? null : r.GetString(11), r.GetInt32(12) != 0);

    internal static GraphEvidenceRecord[] ReadEvidence(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, """
            SELECT e.evidence_id,e.ticket_id,e.run_id,e.kind,e.criterion,e.reference,e.passed,e.verifier,
                   e.created_utc,e.valid,e.acceptance_digest
            FROM graph_evidence e JOIN graph_tickets t ON t.ticket_id=e.ticket_id
            WHERE t.project_id=$project ORDER BY e.created_utc,e.evidence_id
            """, ReadEvidenceRow, ("$project", projectId)).ToArray();

    private static GraphEvidenceRecord ReadEvidenceRow(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
            Enum.Parse<GraphEvidenceKind>(r.GetString(3)), r.GetString(4), r.GetString(5),
            r.GetInt32(6) != 0, r.GetString(7), r.GetInt64(8), r.GetInt32(9) != 0, r.GetString(10));

    internal static GraphDecisionRecord GetDecision(SqliteConnection c, SqliteTransaction? tx, string id) =>
        Query(c, tx, "SELECT decision_id,project_id,ticket_id,kind,actor,target,scope,text,created_utc,status FROM graph_decisions WHERE decision_id=$id",
            ReadDecisionRow, ("$id", id)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown decision: " + id);

    internal static GraphDecisionRecord[] ReadDecisions(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, "SELECT decision_id,project_id,ticket_id,kind,actor,target,scope,text,created_utc,status FROM graph_decisions WHERE project_id=$project ORDER BY created_utc,decision_id",
            ReadDecisionRow, ("$project", projectId)).ToArray();

    private static GraphDecisionRecord ReadDecisionRow(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
            Enum.Parse<GraphDecisionKind>(r.GetString(3)), r.GetString(4), r.GetString(5),
            r.GetString(6), r.GetString(7), r.GetInt64(8), r.GetString(9));

    internal static GraphInputRecord GetInput(SqliteConnection c, SqliteTransaction? tx, string id) =>
        Query(c, tx, "SELECT input_id,project_id,ticket_id,actor,kind,text,state,created_utc FROM graph_inputs WHERE input_id=$id",
            ReadInputRow, ("$id", id)).SingleOrDefault()
        ?? throw new KeyNotFoundException("Unknown input: " + id);

    internal static GraphInputRecord[] ReadInputs(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        Query(c, tx, "SELECT input_id,project_id,ticket_id,actor,kind,text,state,created_utc FROM graph_inputs WHERE project_id=$project ORDER BY created_utc,input_id",
            ReadInputRow, ("$project", projectId)).ToArray();

    private static GraphInputRecord ReadInputRow(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
            r.GetString(3), Enum.Parse<GraphInputKind>(r.GetString(4)), r.GetString(5),
            Enum.Parse<GraphInputState>(r.GetString(6)), r.GetInt64(7));

    internal static bool IsVetoed(SqliteConnection c, SqliteTransaction? tx, string projectId, string ticketId, string route) =>
        Scalar(c, tx, """
            SELECT 1 FROM graph_decisions WHERE project_id=$project AND kind='Veto' AND status='Active'
              AND (target='project:' || $project OR ticket_id=$ticket OR target='ticket:' || $ticket OR target='route:' || $route)
            LIMIT 1
            """, ("$project", projectId), ("$ticket", ticketId), ("$route", route)) is not null;

    internal static bool IsRouteVetoed(SqliteConnection c, SqliteTransaction? tx, string projectId, string route) =>
        Scalar(c, tx, """
            SELECT 1 FROM graph_decisions WHERE project_id=$project AND kind='Veto' AND status='Active'
              AND (target='project:' || $project OR target='route:' || $route)
            LIMIT 1
            """, ("$project", projectId), ("$route", route)) is not null;

    internal static bool HasActiveStopRequest(SqliteConnection c, SqliteTransaction? tx, string ticketId, long? sinceUtc) =>
        Scalar(c, tx, """
            SELECT 1 FROM graph_decisions WHERE ticket_id=$ticket AND kind='Stop' AND status='Requested'
              AND ($since IS NULL OR created_utc>=$since)
            LIMIT 1
            """, ("$ticket", ticketId), ("$since", sinceUtc)) is not null;

    private static void TouchProject(SqliteConnection c, SqliteTransaction tx, string projectId, long nowUtc) =>
        Execute(c, tx, "UPDATE graph_projects SET authority_revision=authority_revision+1,updated_utc=$now WHERE project_id=$id",
            ("$now", nowUtc), ("$id", projectId));

    private static void AppendEvent(SqliteConnection c, SqliteTransaction tx, string eventId, string type,
        string projectId, string? ticketId, object payload, long nowUtc) =>
        Execute(c, tx, """
            INSERT OR IGNORE INTO graph_events(event_id,type,project_id,ticket_id,payload_json,occurred_utc)
            VALUES($event,$type,$project,$ticket,$payload,$now)
            """, ("$event", eventId), ("$type", type), ("$project", projectId), ("$ticket", ticketId),
            ("$payload", Serialize(payload)), ("$now", nowUtc));

    internal GraphProjectRecord EnsureProjectShell(string commandId, string projectId, string projectPath, string title, long nowUtc) =>
        Mutate(commandId, Serialize(new { projectId, projectPath, title, shell = true }), (c, tx) =>
        {
            Execute(c, tx, """
                INSERT INTO graph_projects(project_id,project_path,title,status,purpose,acceptance_json,allowed_paths_json,
                  autonomy_mode,brief_version,authority_revision,revision,synced_authority_revision,options_json,autonomy,
                  created_utc,updated_utc)
                VALUES($id,$path,$title,'Active','','[]','[]','Propose',1,1,0,0,$options,0,$now,$now)
                """, ("$id", projectId), ("$path", projectPath), ("$title", Required(title, nameof(title))),
                ("$options", Serialize(new GraphOptions())), ("$now", nowUtc));
            AppendEvent(c, tx, commandId + ":project.registered", "project.registered", projectId, null,
                new { projectId, title }, nowUtc);
            return GetProject(c, tx, projectId);
        });

    internal GraphProjectRecord CreateProject(string commandId, string title, string purpose, string[] acceptance,
        string[] allowedPaths, GraphAutonomyMode autonomyMode, string actor, long nowUtc, string? projectId = null,
        string projectPath = "")
    {
        var statement = Required(purpose, nameof(purpose));
        var criteria = Clean(acceptance);
        if (criteria.Length == 0) throw new ArgumentException("A project brief needs at least one acceptance condition.", nameof(acceptance));
        if (!Enum.IsDefined(autonomyMode)) throw new ArgumentOutOfRangeException(nameof(autonomyMode));
        var paths = Clean(allowedPaths);
        var id = string.IsNullOrWhiteSpace(projectId) ? "project-" + Guid.NewGuid().ToString("N")[..12] : projectId!;
        var payload = Serialize(new { title, purpose = statement, acceptance = criteria, allowedPaths = paths, autonomyMode, actor, projectId = id });
        return Mutate(commandId, payload, (c, tx) =>
        {
            if (TryGetProject(c, tx, id) is not null)
                throw new InvalidOperationException("Project already exists: " + id);
            Execute(c, tx, """
                INSERT INTO graph_projects(project_id,project_path,title,status,purpose,acceptance_json,allowed_paths_json,
                  autonomy_mode,brief_version,authority_revision,revision,synced_authority_revision,options_json,autonomy,
                  created_utc,updated_utc)
                VALUES($id,$path,$title,'Active',$purpose,$acceptance,$paths,$mode,1,1,0,0,$options,0,$now,$now)
                """, ("$id", id), ("$path", projectPath), ("$title", Required(title, nameof(title))),
                ("$purpose", statement), ("$acceptance", Serialize(criteria)), ("$paths", Serialize(paths)),
                ("$mode", autonomyMode.ToString()), ("$options", Serialize(new GraphOptions())), ("$now", nowUtc));
            AppendEvent(c, tx, commandId + ":project.created", "project.created", id, null,
                new { projectId = id, title, purpose = statement }, nowUtc);
            return GetProject(c, tx, id);
        });
    }

    internal GraphProjectRecord UpdateMandate(string commandId, string projectId, long expectedBriefVersion,
        string purpose, string[] acceptance, string[] allowedPaths, GraphAutonomyMode autonomyMode, string actor, long nowUtc)
    {
        var statement = Required(purpose, nameof(purpose));
        var criteria = Clean(acceptance);
        if (criteria.Length == 0) throw new ArgumentException("A project brief needs at least one acceptance condition.", nameof(acceptance));
        if (!Enum.IsDefined(autonomyMode)) throw new ArgumentOutOfRangeException(nameof(autonomyMode));
        var paths = Clean(allowedPaths);
        var payload = Serialize(new { projectId, expectedBriefVersion, purpose = statement, acceptance = criteria, allowedPaths = paths, autonomyMode, actor });
        return Mutate(commandId, payload, (c, tx) =>
        {
            var project = GetProject(c, tx, projectId);
            if (project.BriefVersion != expectedBriefVersion)
                throw new InvalidOperationException("The project brief changed; refresh before updating.");
            if (project.Status is GraphProjectLifecycleStatus.Completed or GraphProjectLifecycleStatus.Archived)
                throw new InvalidOperationException("A completed or archived project cannot change its brief.");
            var next = checked(project.BriefVersion + 1);
            Execute(c, tx, """
                UPDATE graph_projects
                SET purpose=$purpose,acceptance_json=$acceptance,allowed_paths_json=$paths,autonomy_mode=$mode,
                    brief_version=$version,status='Active',authority_revision=authority_revision+1,updated_utc=$now
                WHERE project_id=$id
                """, ("$purpose", statement), ("$acceptance", Serialize(criteria)), ("$paths", Serialize(paths)),
                ("$mode", autonomyMode.ToString()), ("$version", next), ("$now", nowUtc), ("$id", projectId));
            AppendEvent(c, tx, commandId + ":brief.updated", "brief.updated", projectId, null,
                new { projectId, version = next, purpose = statement, autonomyMode = autonomyMode.ToString() }, nowUtc);
            return GetProject(c, tx, projectId);
        });
    }

    internal GraphTicketRecord CreateTicket(string commandId, string projectId, string title, string goal,
        string[] acceptance, string route, string owner, long nowUtc, long planVersion = 1,
        string? ticketId = null, string? mandateJson = null, GraphTicketPriority priority = GraphTicketPriority.P1)
    {
        var criteria = Clean(acceptance);
        if (criteria.Length == 0) throw new ArgumentException("A ticket needs at least one acceptance condition.", nameof(acceptance));
        var normalizedRoute = string.IsNullOrWhiteSpace(route) ? "default" : route.Trim();
        if (!Enum.IsDefined(priority)) throw new ArgumentOutOfRangeException(nameof(priority));
        var digest = AcceptanceDigest(criteria);
        var id = string.IsNullOrWhiteSpace(ticketId) ? "ticket-" + Guid.NewGuid().ToString("N")[..12] : ticketId!;
        var payload = Serialize(new { projectId, title, goal, acceptance = criteria, route = normalizedRoute, owner, planVersion, ticketId = id, priority });
        return Mutate(commandId, payload, (c, tx) =>
        {
            var project = GetProject(c, tx, projectId);
            if (project.Status != GraphProjectLifecycleStatus.Active)
                throw new InvalidOperationException("The project is not active.");
            if (IsRouteVetoed(c, tx, projectId, normalizedRoute))
                throw new InvalidOperationException("This route is blocked by an active human veto.");
            var status = project.AutonomyMode == GraphAutonomyMode.WithinMandate
                ? GraphTicketState.Authorized : GraphTicketState.Proposed;
            Execute(c, tx, """
                INSERT INTO graph_tickets(ticket_id,project_id,title,goal,acceptance_json,acceptance_digest,route,status,
                  owner,plan_version,mandate_json,priority,created_utc,updated_utc)
                VALUES($id,$project,$title,$goal,$acceptance,$digest,$route,$status,$owner,$plan,$mandate,$priority,$now,$now)
                """, ("$id", id), ("$project", projectId), ("$title", Required(title, nameof(title))),
                ("$goal", Required(goal, nameof(goal))), ("$acceptance", Serialize(criteria)),
                ("$digest", digest), ("$route", normalizedRoute), ("$status", status.ToString()),
                ("$owner", Required(owner, nameof(owner))), ("$plan", planVersion),
                ("$mandate", mandateJson), ("$priority", priority.ToString()), ("$now", nowUtc));
            TouchProject(c, tx, projectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.created", "ticket.created", projectId, id,
                new { ticketId = id, title, acceptance = criteria, route = normalizedRoute, status = status.ToString(), priority = priority.ToString() }, nowUtc);
            return GetTicket(c, tx, id);
        });
    }

    internal GraphTicketRecord AuthorizeTicket(string commandId, string ticketId, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId, actor }), (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            var project = GetProject(c, tx, ticket.ProjectId);
            if (project.Status != GraphProjectLifecycleStatus.Active)
                throw new InvalidOperationException("The project is not active.");
            if (ticket.Status != GraphTicketState.Proposed)
                throw new InvalidOperationException("Only a proposed ticket can be authorized.");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("This ticket is blocked by an active human veto.");
            Execute(c, tx, "UPDATE graph_tickets SET status='Authorized',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.authorized", "ticket.authorized", ticket.ProjectId, ticketId,
                new { ticketId, actor }, nowUtc);
            return GetTicket(c, tx, ticketId);
        });

    internal GraphRunRecord StartRun(string commandId, string ticketId, string executor, string model,
        string workspace, long nowUtc, string? runId = null)
    {
        var id = string.IsNullOrWhiteSpace(runId) ? "run-" + Guid.NewGuid().ToString("N")[..12] : runId!;
        var payload = Serialize(new { ticketId, executor, model, workspace, runId = id });
        return Mutate(commandId, payload, (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            var project = GetProject(c, tx, ticket.ProjectId);
            if (project.Status != GraphProjectLifecycleStatus.Active)
                throw new InvalidOperationException("Project is not active.");
            if (project.Options.ComputeQuota <= 0)
                throw new InvalidOperationException("Compute quota is paused or zero.");
            if (ticket.Status is GraphTicketState.Proposed or GraphTicketState.HumanOwned
                or GraphTicketState.ReplanRequired or GraphTicketState.NeedsReconciliation
                or GraphTicketState.WaitingDependency or GraphTicketState.WaitingPerson
                or GraphTicketState.Done or GraphTicketState.Cancelled or GraphTicketState.Failed)
                throw new InvalidOperationException("The ticket cannot run in state " + ticket.Status + ".");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("The ticket is blocked by an active human veto.");
            if (HasActiveRun(c, tx, ticketId))
                throw new InvalidOperationException("The ticket already has an active run.");
            Execute(c, tx, """
                INSERT INTO graph_runs(run_id,ticket_id,executor,model,workspace,status,started_utc,settled,stop_requested)
                VALUES($id,$ticket,$executor,$model,$workspace,'Running',$now,0,0)
                """, ("$id", id), ("$ticket", ticketId), ("$executor", Required(executor, nameof(executor))),
                ("$model", Required(model, nameof(model))), ("$workspace", Required(workspace, nameof(workspace))),
                ("$now", nowUtc));
            Execute(c, tx, "UPDATE graph_tickets SET status='Active',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":run.started", "run.started", ticket.ProjectId, ticketId,
                new { runId = id, executor, model, workspace }, nowUtc);
            return GetRun(c, tx, id);
        });
    }

    internal GraphRunRecord CompleteRun(string commandId, string runId, GraphRunOutcome outcome,
        string? terminalCode, string? detail, long nowUtc) =>
        CompleteRunCore(commandId, runId, outcome, terminalCode, detail, nowUtc, null);

    internal GraphRunRecord CompleteRunAtRequest(string commandId, string runId, bool clean, string? detail, long nowUtc) =>
        CompleteRunCore(commandId, runId, GraphRunOutcome.Completed, clean ? "waiting-for-request" : "request-checkpoint-rejected",
            detail, nowUtc, clean ? GraphTicketState.WaitingDependency : GraphTicketState.ReplanRequired);

    private GraphRunRecord CompleteRunCore(string commandId, string runId, GraphRunOutcome outcome,
        string? terminalCode, string? detail, long nowUtc, GraphTicketState? settlement) =>
        Mutate(commandId, Serialize(new { runId, outcome, terminalCode, detail }), (c, tx) =>
        {
            var run = GetRun(c, tx, runId);
            if (run.Status != GraphRunState.Running)
                throw new InvalidOperationException("Only a running run can be completed.");
            var status = outcome switch
            {
                GraphRunOutcome.Completed => GraphRunState.Completed,
                GraphRunOutcome.Failed => GraphRunState.Failed,
                GraphRunOutcome.Interrupted => GraphRunState.Interrupted,
                _ => GraphRunState.Unknown
            };
            var ticket = GetTicket(c, tx, run.TicketId);
            Execute(c, tx, """
                UPDATE graph_runs SET status=$status,ended_utc=$now,terminal_code=$code,detail=$detail,settled=1
                WHERE run_id=$id
                """, ("$status", status.ToString()), ("$now", nowUtc), ("$code", terminalCode),
                ("$detail", detail), ("$id", runId));
            var ticketStatus = outcome switch
            {
                GraphRunOutcome.Unknown => GraphTicketState.NeedsReconciliation,
                _ when ticket.Status is GraphTicketState.HumanOwned or GraphTicketState.Cancelled => ticket.Status,
                _ when IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route) => GraphTicketState.ReplanRequired,
                GraphRunOutcome.Completed => settlement ?? GraphTicketState.Review,
                _ => GraphTicketState.ReplanRequired
            };
            Execute(c, tx, "UPDATE graph_decisions SET status=$status WHERE ticket_id=$id AND kind='Stop' AND status='Requested'",
                ("$status", outcome == GraphRunOutcome.Interrupted ? "Acknowledged" : "Settled:" + status), ("$id", run.TicketId));
            Execute(c, tx, "UPDATE graph_tickets SET status=$status,updated_utc=$now WHERE ticket_id=$id",
                ("$status", ticketStatus.ToString()), ("$now", nowUtc), ("$id", run.TicketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":run.completed", "run.completed", ticket.ProjectId, run.TicketId,
                new { runId, outcome = outcome.ToString(), terminalCode, detail, ticketStatus = ticketStatus.ToString() }, nowUtc);
            return GetRun(c, tx, runId);
        });

    internal void ReleaseRequestDependency(string commandId, string runId, bool answered, long nowUtc) =>
        Mutate(commandId, Serialize(new { runId, answered }), (c, tx) =>
        {
            var run = GetRun(c, tx, runId);
            var ticket = GetTicket(c, tx, run.TicketId);
            if (run.TerminalCode != "waiting-for-request" || ticket.Status != GraphTicketState.WaitingDependency)
                throw new InvalidOperationException("The run did not leave a waiting dependency.");
            var status = answered && !IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route)
                ? GraphTicketState.Authorized : GraphTicketState.ReplanRequired;
            Execute(c, tx, "UPDATE graph_tickets SET status=$status,updated_utc=$now WHERE ticket_id=$id",
                ("$status", status.ToString()), ("$now", nowUtc), ("$id", ticket.Id));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.request-settled", "ticket.request-settled", ticket.ProjectId, ticket.Id,
                new { runId, answered, status = status.ToString() }, nowUtc);
            return true;
        });

    internal GraphEvidenceRecord AddEvidence(string commandId, string ticketId, string? runId,
        GraphEvidenceKind kind, string criterion, string reference, bool passed, string verifier, long nowUtc,
        string? evidenceId = null)
    {
        var id = string.IsNullOrWhiteSpace(evidenceId) ? "evidence-" + Guid.NewGuid().ToString("N")[..12] : evidenceId!;
        var payload = Serialize(new { ticketId, runId, kind, criterion, reference, passed, verifier, evidenceId = id });
        return Mutate(commandId, payload, (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            if (runId is not null)
            {
                var run = GetRun(c, tx, runId);
                if (run.TicketId != ticketId) throw new InvalidOperationException("The run belongs to another ticket.");
                if (run.Status is GraphRunState.Queued or GraphRunState.Running)
                    throw new InvalidOperationException("Evidence cannot be attached before the run ends.");
            }
            Execute(c, tx, """
                INSERT INTO graph_evidence(evidence_id,ticket_id,run_id,kind,criterion,reference,passed,verifier,created_utc,valid,acceptance_digest)
                VALUES($id,$ticket,$run,$kind,$criterion,$reference,$passed,$verifier,$now,1,$digest)
                """, ("$id", id), ("$ticket", ticketId), ("$run", runId),
                ("$kind", kind.ToString()), ("$criterion", Required(criterion, nameof(criterion))),
                ("$reference", Required(reference, nameof(reference))), ("$passed", passed ? 1 : 0),
                ("$verifier", Required(verifier, nameof(verifier))), ("$now", nowUtc), ("$digest", ticket.AcceptanceDigest));
            if (!passed && ticket.Status is not (GraphTicketState.Done or GraphTicketState.Cancelled))
                Execute(c, tx, "UPDATE graph_tickets SET status='ReplanRequired',updated_utc=$now WHERE ticket_id=$id",
                    ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":evidence.recorded", "evidence.recorded", ticket.ProjectId, ticketId,
                new { evidenceId = id, runId, kind = kind.ToString(), criterion, passed, reference }, nowUtc);
            return Query(c, tx, """
                SELECT evidence_id,ticket_id,run_id,kind,criterion,reference,passed,verifier,created_utc,valid,acceptance_digest
                FROM graph_evidence WHERE evidence_id=$id
                """, ReadEvidenceRow, ("$id", id)).Single();
        });
    }

    internal void InvalidateEvidence(string commandId, string evidenceId, string reason, long nowUtc) =>
        Mutate(commandId, Serialize(new { evidenceId, reason }), (c, tx) =>
        {
            var ticketId = Scalar(c, tx, "SELECT ticket_id FROM graph_evidence WHERE evidence_id=$id", ("$id", evidenceId)) as string
                ?? throw new KeyNotFoundException("Unknown evidence: " + evidenceId);
            var ticket = GetTicket(c, tx, ticketId);
            Execute(c, tx, "UPDATE graph_evidence SET valid=0 WHERE evidence_id=$id", ("$id", evidenceId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":evidence.invalidated", "evidence.invalidated", ticket.ProjectId, ticketId,
                new { evidenceId, reason }, nowUtc);
            return true;
        });

    /// <summary>Human acceptance is separate from an executor finishing a run. Evidence is never manufactured here.</summary>
    internal GraphTicketRecord AcceptTicket(string commandId, string ticketId, string reference, long nowUtc) =>
        Atomic((c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            if (ticket.Status is not (GraphTicketState.Review or GraphTicketState.Done))
                throw new InvalidOperationException("Only reviewing or completed work can be accepted by a human.");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("The ticket is blocked by an active human veto.");
            var cleanRef = Required(reference, nameof(reference));
            if (Convert.ToInt64(Scalar(c, tx,
                "SELECT COUNT(*) FROM graph_evidence WHERE ticket_id=$id AND reference=$ref AND valid=1 AND passed=1 AND kind<>'Note' AND acceptance_digest=$digest",
                ("$id", ticketId), ("$ref", cleanRef), ("$digest", ticket.AcceptanceDigest))) == 0)
                throw new InvalidOperationException("Acceptance must reference existing, valid passing evidence.");
            foreach (var criterion in ticket.Acceptance)
                if (Convert.ToInt64(Scalar(c, tx,
                    "SELECT COUNT(*) FROM graph_evidence WHERE ticket_id=$id AND criterion=$criterion AND valid=1 AND passed=1 AND kind<>'Note' AND acceptance_digest=$digest",
                    ("$id", ticketId), ("$criterion", criterion), ("$digest", ticket.AcceptanceDigest))) == 0)
                    throw new InvalidOperationException("Missing valid non-note passing evidence for: " + criterion);
            if (Scalar(c, tx, "SELECT 1 FROM graph_decisions WHERE ticket_id=$ticket AND kind='Acceptance' AND status='Accepted' AND text=$text",
                ("$ticket", ticketId), ("$text", cleanRef)) is not null)
                return ticket;
            var completed = ticket.Status == GraphTicketState.Done ? ticket : CompleteTicket(commandId, ticketId, nowUtc);
            Execute(c, tx, """
                INSERT INTO graph_decisions(decision_id,project_id,ticket_id,kind,actor,target,scope,text,created_utc,status)
                VALUES($id,$project,$ticket,'Acceptance','human',$target,'ticket',$text,$now,'Accepted')
                """, ("$id", "accept-" + HashUpper(commandId)[..24]), ("$project", ticket.ProjectId),
                ("$ticket", ticketId), ("$target", "ticket:" + ticketId), ("$text", cleanRef), ("$now", nowUtc));
            if (ticket.Status == GraphTicketState.Done) TouchProject(c, tx, ticket.ProjectId, nowUtc);
            return completed;
        });

    internal GraphTicketRecord CompleteTicket(string commandId, string ticketId, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId }), (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            if (ticket.Status is not (GraphTicketState.Review or GraphTicketState.Active))
                throw new InvalidOperationException("Only a reviewing or active ticket can be completed.");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("The ticket is blocked by an active human veto.");
            foreach (var criterion in ticket.Acceptance)
                if (Convert.ToInt64(Scalar(c, tx,
                    "SELECT COUNT(*) FROM graph_evidence WHERE ticket_id=$ticket AND criterion=$criterion AND passed=1 AND valid=1 AND acceptance_digest=$digest",
                    ("$ticket", ticketId), ("$criterion", criterion), ("$digest", ticket.AcceptanceDigest))) == 0)
                    throw new InvalidOperationException("Missing valid passing evidence for: " + criterion);
            // A Graph repository delivery cannot bypass Commit-on-Done by calling CompleteTicket directly.
            if (Convert.ToInt64(Scalar(c, tx, """
                SELECT COUNT(*) FROM graph_entries r WHERE r.ticket_id=$ticket AND r.kind='run-result' AND r.actor='executor'
                AND r.entry_id=(SELECT entry_id FROM graph_entries WHERE ticket_id=$ticket AND kind='run-result' AND actor='executor' ORDER BY created_utc DESC,entry_id DESC LIMIT 1)
                AND json_valid(r.text) AND json_extract(r.text,'$.candidateManifestPath') IS NOT NULL
                AND NOT (COALESCE(json_extract(r.text,'$.deliveryStatus'),'')='DelegatedWork' AND EXISTS (
                    SELECT 1 FROM graph_entries g WHERE g.ticket_id=$ticket AND g.kind='goal-verification' AND g.actor='host-verifier'
                        AND json_extract(g.text,'$.runId')=json_extract(r.text,'$.id')))
                AND NOT EXISTS (SELECT 1 FROM graph_entries v WHERE v.ticket_id=$ticket AND v.kind='integration-version' AND v.actor='host'
                    AND json_valid(v.text) AND json_extract(v.text,'$.runId')=json_extract(r.text,'$.id')
                    AND length(json_extract(v.text,'$.integrationCommit')) IN (40,64))
                """, ("$ticket", ticketId))) != 0)
                throw new InvalidOperationException("Repository delivery requires a recorded host integration commit before completion.");
            Execute(c, tx, "UPDATE graph_tickets SET status='Done',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.completed", "ticket.completed", ticket.ProjectId, ticketId,
                new { ticketId, acceptance = ticket.Acceptance }, nowUtc);
            return GetTicket(c, tx, ticketId);
        });

    internal GraphProjectRecord CompleteProject(string commandId, string projectId, long nowUtc) =>
        Mutate(commandId, Serialize(new { projectId }), (c, tx) =>
        {
            var project = GetProject(c, tx, projectId);
            if (project.Status != GraphProjectLifecycleStatus.Active)
                throw new InvalidOperationException("The project is not active.");
            if (Convert.ToInt64(Scalar(c, tx, "SELECT COUNT(*) FROM graph_tickets WHERE project_id=$project AND status NOT IN ('Done','Cancelled')",
                ("$project", projectId))) > 0)
                throw new InvalidOperationException("Every ticket must be done or cancelled before the project can complete.");
            Execute(c, tx, "UPDATE graph_projects SET status='Completed',authority_revision=authority_revision+1,updated_utc=$now WHERE project_id=$id",
                ("$now", nowUtc), ("$id", projectId));
            AppendEvent(c, tx, commandId + ":project.completed", "project.completed", projectId, null,
                new { projectId }, nowUtc);
            return GetProject(c, tx, projectId);
        });

    internal GraphTicketRecord ResumeTicket(string commandId, string ticketId, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId, actor, operation = "resume" }), (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            if (ticket.Status != GraphTicketState.ReplanRequired)
                throw new InvalidOperationException("Only a ticket waiting for replan can resume.");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("Lift the active human veto before resuming this route.");
            Execute(c, tx, "UPDATE graph_tickets SET status='Authorized',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.resumed", "ticket.resumed", ticket.ProjectId, ticketId,
                new { ticketId, actor }, nowUtc);
            return GetTicket(c, tx, ticketId);
        });

    internal GraphTicketRecord ReconcileTicket(string commandId, string ticketId, string resolution, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId, resolution, operation = "reconcile" }), (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            if (ticket.Status != GraphTicketState.NeedsReconciliation)
                throw new InvalidOperationException("Only an unknown-outcome ticket can be reconciled.");
            if (IsVetoed(c, tx, ticket.ProjectId, ticket.Id, ticket.Route))
                throw new InvalidOperationException("Lift the active human veto before reconciling this route.");
            Execute(c, tx, "UPDATE graph_tickets SET status='Authorized',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", ticketId));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":ticket.reconciled", "ticket.reconciled", ticket.ProjectId, ticketId,
                new { ticketId, resolution = Required(resolution, nameof(resolution)) }, nowUtc);
            return GetTicket(c, tx, ticketId);
        });

    internal GraphVetoResult RecordVeto(string commandId, string projectId, string? ticketId,
        string target, string scope, string text, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { projectId, ticketId, target, scope, text, actor }), (c, tx) =>
        {
            GetProject(c, tx, projectId);
            return InsertVeto(c, tx, commandId, projectId, ticketId, target, scope, text, actor, nowUtc);
        });

    private static GraphVetoResult InsertVeto(SqliteConnection c, SqliteTransaction tx, string commandId,
        string projectId, string? ticketId, string target, string scope, string text, string actor, long nowUtc)
    {
        var normalizedTarget = !string.IsNullOrWhiteSpace(target) ? target.Trim()
            : ticketId is not null ? "ticket:" + ticketId : "project:" + projectId;
        var id = "veto-" + Guid.NewGuid().ToString("N")[..12];
        Execute(c, tx, """
            INSERT INTO graph_decisions(decision_id,project_id,ticket_id,kind,actor,target,scope,text,created_utc,status)
            VALUES($id,$project,$ticket,'Veto',$actor,$target,$scope,$text,$now,'Active')
            """, ("$id", id), ("$project", projectId), ("$ticket", ticketId),
            ("$actor", Required(actor, nameof(actor))), ("$target", normalizedTarget),
            ("$scope", Required(scope, nameof(scope))), ("$text", Required(text, nameof(text))), ("$now", nowUtc));
        var targets = Query(c, tx, "SELECT ticket_id,route,status FROM graph_tickets WHERE project_id=$project",
            r => (Id: r.GetString(0), Route: r.GetString(1), Status: Enum.Parse<GraphTicketState>(r.GetString(2))),
            ("$project", projectId))
            .Where(t => t.Status is not (GraphTicketState.Done or GraphTicketState.Cancelled) &&
                (normalizedTarget == "project:" + projectId || ticketId == t.Id ||
                 normalizedTarget == "ticket:" + t.Id || normalizedTarget == "route:" + t.Route))
            .Select(t => t.Id).ToArray();
        foreach (var targetId in targets)
            Execute(c, tx, "UPDATE graph_tickets SET status='ReplanRequired',updated_utc=$now WHERE ticket_id=$id",
                ("$now", nowUtc), ("$id", targetId));
        TouchProject(c, tx, projectId, nowUtc);
        AppendEvent(c, tx, commandId + ":veto.recorded", "veto.recorded", projectId, ticketId,
            new { decisionId = id, target = normalizedTarget, scope, text, replanned = targets.Length }, nowUtc);
        return new GraphVetoResult(new GraphDecisionRecord(id, projectId, ticketId, GraphDecisionKind.Veto,
            actor, normalizedTarget, scope, text, nowUtc, "Active"), targets.Length);
    }

    internal GraphDecisionRecord LiftVeto(string commandId, string projectId, string decisionId, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { projectId, decisionId, actor, operation = "lift" }), (c, tx) =>
        {
            var decision = GetDecision(c, tx, decisionId);
            if (decision.ProjectId != projectId || decision.Kind != GraphDecisionKind.Veto)
                throw new InvalidOperationException("The decision is not a veto of this project.");
            if (decision.Status != "Active")
                throw new InvalidOperationException("The veto is not active.");
            Execute(c, tx, "UPDATE graph_decisions SET status='Lifted' WHERE decision_id=$id", ("$id", decisionId));
            TouchProject(c, tx, projectId, nowUtc);
            AppendEvent(c, tx, commandId + ":veto.lifted", "veto.lifted", projectId, decision.TicketId,
                new { decisionId, actor }, nowUtc);
            return GetDecision(c, tx, decisionId);
        });

    internal GraphDecisionRecord RequestStop(string commandId, string ticketId, string reason, long nowUtc, string actor = "human") =>
        Mutate(commandId, Serialize(new { ticketId, reason, actor, request = true }), (c, tx) =>
        {
            var ticket = GetTicket(c, tx, ticketId);
            var id = "stop-" + HashUpper(commandId)[..24];
            Execute(c, tx, """
                INSERT INTO graph_decisions(decision_id,project_id,ticket_id,kind,actor,target,scope,text,created_utc,status)
                VALUES($id,$project,$ticket,'Stop',$actor,$target,'ticket',$text,$now,'Requested')
                """, ("$id", id), ("$project", ticket.ProjectId), ("$ticket", ticketId),
                ("$actor", actor), ("$target", "ticket:" + ticketId), ("$text", Required(reason, nameof(reason))), ("$now", nowUtc));
            TouchProject(c, tx, ticket.ProjectId, nowUtc);
            AppendEvent(c, tx, commandId + ":run.stop_requested", "run.stop_requested", ticket.ProjectId, ticketId,
                new { ticketId, reason }, nowUtc);
            return GetDecision(c, tx, id);
        });

    internal GraphTicketRecord StopTicket(string commandId, string ticketId, string reason, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId, reason, actor }), (c, tx) =>
        {
            StopTicketCore(c, tx, ticketId, reason, actor, nowUtc, commandId + ":ticket.stopped");
            return GetTicket(c, tx, ticketId);
        });

    internal GraphTicketRecord TakeoverTicket(string commandId, string ticketId, string actor, long nowUtc) =>
        Mutate(commandId, Serialize(new { ticketId, actor }), (c, tx) =>
        {
            TakeoverTicketCore(c, tx, ticketId, actor, nowUtc, commandId + ":ticket.takeover");
            return GetTicket(c, tx, ticketId);
        });

    private static void StopTicketCore(SqliteConnection c, SqliteTransaction tx, string ticketId,
        string reason, string actor, long nowUtc, string eventId)
    {
        var ticket = GetTicket(c, tx, ticketId);
        if (ticket.Status is GraphTicketState.Done or GraphTicketState.Cancelled)
            throw new InvalidOperationException("The ticket already ended.");
        Execute(c, tx, "UPDATE graph_tickets SET status='Cancelled',updated_utc=$now WHERE ticket_id=$id",
            ("$now", nowUtc), ("$id", ticketId));
        Execute(c, tx, """
            UPDATE graph_runs SET status='Interrupted',ended_utc=$now,terminal_code='human-stop',detail=$reason
            WHERE ticket_id=$ticket AND status IN ('Queued','Running')
            """, ("$now", nowUtc), ("$reason", Required(reason, nameof(reason))), ("$ticket", ticketId));
        TouchProject(c, tx, ticket.ProjectId, nowUtc);
        AppendEvent(c, tx, eventId, "ticket.stopped", ticket.ProjectId, ticketId,
            new { ticketId, reason, actor }, nowUtc);
    }

    private static void TakeoverTicketCore(SqliteConnection c, SqliteTransaction tx, string ticketId,
        string actor, long nowUtc, string eventId)
    {
        var ticket = GetTicket(c, tx, ticketId);
        if (ticket.Status is GraphTicketState.Done or GraphTicketState.Cancelled)
            throw new InvalidOperationException("The ticket already ended.");
        Execute(c, tx, "UPDATE graph_tickets SET status='HumanOwned',owner=$actor,updated_utc=$now WHERE ticket_id=$id",
            ("$actor", Required(actor, nameof(actor))), ("$now", nowUtc), ("$id", ticketId));
        Execute(c, tx, """
            UPDATE graph_runs SET status='Interrupted',ended_utc=$now,terminal_code='human-takeover'
            WHERE ticket_id=$ticket AND status IN ('Queued','Running')
            """, ("$now", nowUtc), ("$ticket", ticketId));
        TouchProject(c, tx, ticket.ProjectId, nowUtc);
        AppendEvent(c, tx, eventId, "ticket.takeover", ticket.ProjectId, ticketId,
            new { ticketId, actor }, nowUtc);
    }

    internal GraphInputRecord RecordHumanInput(string commandId, string projectId, string? ticketId,
        string actor, GraphInputKind kind, string text, long nowUtc, string? target = null,
        string? scope = null, string? inputId = null)
    {
        var id = string.IsNullOrWhiteSpace(inputId) ? "input-" + Guid.NewGuid().ToString("N")[..12] : inputId!;
        var payload = Serialize(new { projectId, ticketId, actor, kind, text, target, scope, inputId = id });
        return Mutate(commandId, payload, (c, tx) =>
        {
            GetProject(c, tx, projectId);
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Input text is required.", nameof(text));
            var state = GraphInputState.Delivered;
            if (kind == GraphInputKind.Veto)
            {
                InsertVeto(c, tx, commandId + ":input-veto", projectId, ticketId, target ?? "", scope ?? "human input", text, actor, nowUtc);
                state = GraphInputState.Applied;
            }
            else if (kind == GraphInputKind.Stop)
            {
                if (ticketId is null) throw new ArgumentException("Stop needs a ticket target.", nameof(ticketId));
                StopTicketCore(c, tx, ticketId, text, actor, nowUtc, commandId + ":input-stop");
                state = GraphInputState.Applied;
            }
            else if (kind == GraphInputKind.Takeover)
            {
                if (ticketId is null) throw new ArgumentException("Takeover needs a ticket target.", nameof(ticketId));
                TakeoverTicketCore(c, tx, ticketId, actor, nowUtc, commandId + ":input-takeover");
                state = GraphInputState.Applied;
            }
            Execute(c, tx, """
                INSERT INTO graph_inputs(input_id,project_id,ticket_id,actor,kind,text,state,created_utc)
                VALUES($id,$project,$ticket,$actor,$kind,$text,$state,$now)
                """, ("$id", id), ("$project", projectId), ("$ticket", ticketId),
                ("$actor", Required(actor, nameof(actor))), ("$kind", kind.ToString()),
                ("$text", text), ("$state", state.ToString()), ("$now", nowUtc));
            TouchProject(c, tx, projectId, nowUtc);
            AppendEvent(c, tx, commandId + ":input.recorded", "input.recorded", projectId, ticketId,
                new { inputId = id, kind = kind.ToString(), state = state.ToString(), target }, nowUtc);
            return GetInput(c, tx, id);
        });
    }

    internal GraphAuthoritySnapshot ReadSnapshot(string projectId) =>
        Atomic((c, tx) => ReadSnapshot(c, tx, projectId));

    internal static GraphAuthoritySnapshot ReadSnapshot(SqliteConnection c, SqliteTransaction? tx, string projectId) =>
        new(GetProject(c, tx, projectId), ReadTickets(c, tx, projectId), ReadRuns(c, tx, projectId),
            ReadEvidence(c, tx, projectId), ReadDecisions(c, tx, projectId), ReadInputs(c, tx, projectId));

    public void Dispose() { }
}
