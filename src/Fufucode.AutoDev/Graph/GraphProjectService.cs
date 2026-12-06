using Fufucode.App.Abstractions.Graph;
using Microsoft.Data.Sqlite;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

internal interface IGraphWorkspaceReconciler
{
    void Reconcile(GraphSnapshot snapshot);
}

/// <summary>Durable Graph authority, projection and managed execution service.</summary>
public sealed partial class GraphProjectService : IGraphProjectService, IGraphOrganizationService
{
    private sealed class ProjectContext : IDisposable
    {
        internal required string HostId;
        internal required string Path;
        internal required string AuthorityId;
        internal required GraphAuthority Authority;
        internal required FileStream OwnerLock;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly Dictionary<string, ManagedRun> Runs = new(StringComparer.Ordinal);
        internal readonly SemaphoreSlim ScanGate = new(1, 1);
        internal CancellationTokenSource? AutonomyCancellation;
        internal Task? Pump;
        internal long? RequestWakeUtc;
        internal TaskCompletionSource? RequestWakeSignal;
        internal Task? Scan;
        internal CancellationTokenSource? ScanCancellation;
        public void Dispose()
        {
            Lifetime.Dispose(); ScanGate.Dispose(); AutonomyCancellation?.Dispose(); Authority.Dispose(); OwnerLock.Dispose();
        }
    }

    private sealed class ManagedRun
    {
        internal required string Id;
        internal required string TicketId;
        internal required CancellationTokenSource Cancellation;
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Task => Finished.Task;
        internal bool StopRequested;
        internal long LastProgressUtc;
    }

    private readonly object _gate = new();
    private readonly string _dataRoot;
    private readonly IGraphRunExecutor _executor;
    private readonly Dictionary<string, ProjectContext> _projects = new(StringComparer.Ordinal);
    private ProjectContext? _current;
    private bool _disposed;
    private bool _disposing;
    private string _actor = "human";
    private int _notificationSuppression;
    private bool _notificationPending;

    internal T InProjectScope<T>(string projectPath, Func<T> action)
    {
        lock (_gate)
        {
            CheckAlive();
            if (!_projects.TryGetValue(PathKey(projectPath), out var bound))
                throw new InvalidOperationException("The tool's project is not open in this execution owner.");
            return WithContext(bound, action);
        }
    }

    // Synchronous, under _gate. An admitted run may persist its terminal receipt during disposal.
    private T WithContext<T>(ProjectContext bound, Func<T> action)
    {
        var selected = _current;
        _notificationSuppression++;
        _current = bound;
        try { return action(); }
        finally
        {
            _current = selected;
            if (--_notificationSuppression == 0 && _notificationPending) { _notificationPending = false; Notify(); }
        }
    }
    private string? _agentCommand;
    private ProjectContext? _mutationContext;
    private SqliteConnection? _connection;
    private SqliteTransaction? _transaction;
    public event Action? Changed;

    public GraphProjectService(string dataRoot, IGraphRunExecutor executor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _dataRoot = Canonical(dataRoot);
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public void SetProject(string projectId, string projectPath)
    {
        lock (_gate)
        {
            CheckAlive();
            var binding = GraphProjectIdentity.Resolve(_dataRoot, projectId, projectPath);
            var key = PathKey(binding.ProjectPath);
            if (_projects.TryGetValue(key, out var existing))
            { existing.HostId = projectId; _current = existing; Notify(); return; }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(binding.Database)!);
            // A second Graph execution owner must not mistake a live run for a crashed run.
            var ownerLock = new FileStream(binding.Database + ".graph-owner.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            GraphAuthority? authority = null;
            try
            {
                authority = new GraphAuthority(binding.Database);
                var context = new ProjectContext { HostId = projectId, Path = binding.ProjectPath,
                    AuthorityId = binding.AuthorityId, Authority = authority, OwnerLock = ownerLock };
                authority.Atomic((c, tx) =>
                {
                    if (GraphAuthority.TryGetProject(c, tx, context.AuthorityId) is null)
                        authority.EnsureProjectShell(Id("register"), context.AuthorityId, context.Path, System.IO.Path.GetFileName(context.Path), Now());
                    else
                        Execute(c, tx, "UPDATE graph_projects SET project_path=$path WHERE project_id=$id",
                            ("$path", context.Path), ("$id", context.AuthorityId));
                    var orphaned = Query(c, tx, """
                        SELECT r.run_id FROM graph_runs r JOIN graph_tickets t ON t.ticket_id=r.ticket_id
                        WHERE t.project_id=$id AND r.executor='graph' AND r.status IN ('Running','Queued')
                        """, r => r.GetString(0), ("$id", context.AuthorityId));
                    foreach (var runId in orphaned)
                        authority.CompleteRun(Id("recovery"), runId, GraphRunOutcome.Unknown, "owner-restarted",
                            "The execution owner restarted before receiving a terminal receipt. Reconcile side effects before retrying.", Now());
                    var recoveredOptions = Options(context, c, tx);
                    Execute(c, tx, "UPDATE graph_projects SET autonomy=0,options_json=$options WHERE project_id=$id",
                        ("$options", Serialize(recoveredOptions with { AutoAdvance = false })), ("$id", context.AuthorityId));
                    Capture(context, c, tx, "Project opened; automatic execution requires explicit resume");
                    return true;
                });
                _projects.Add(key, context); _current = context;
                if (_executor is IGraphWorkspaceReconciler reconciler) try { reconciler.Reconcile(ReadSnapshot()); } catch { _projects.Remove(key); _current = null; throw; }
            }
            catch { authority?.Dispose(); ownerLock.Dispose(); throw; }
            Notify();
        }
    }

    private ProjectContext Current
    {
        get { CheckAlive(); return _current ?? throw new InvalidOperationException("Select a project first."); }
    }
    private void CheckAlive()
    {
        if (_disposed || _disposing && _mutationContext is null) throw new ObjectDisposedException(nameof(GraphProjectService));
    }

    private void Notify()
    {
        if (_disposing || _disposed) return;
        if (_notificationSuppression != 0) { _notificationPending = true; return; }
        if (Changed is null) return;
        foreach (Action subscriber in Changed.GetInvocationList())
            try { subscriber(); } catch { /* A view callback cannot roll back committed authority. */ }
    }

    private T Change<T>(ProjectContext context, string summary, Func<SqliteConnection, SqliteTransaction, T> action, Func<bool>? changed = null)
    {
        if (_current != context) return WithContext(context, () => Change(context, summary, action, changed));
        if (_mutationContext == context) return action(_connection!, _transaction!);
        var result = context.Authority.Atomic((c, tx) =>
        {
            _mutationContext = context; _connection = c; _transaction = tx;
            try
            {
                var value = action(c, tx);
                if (changed?.Invoke() != false) Capture(context, c, tx, summary);
                return value;
            }
            finally { _mutationContext = null; _connection = null; _transaction = null; }
        });
        if (changed?.Invoke() != false) Notify();
        return result;
    }

    private static long Revision(ProjectContext context, SqliteConnection c, SqliteTransaction tx) =>
        Convert.ToInt64(Scalar(c, tx, "SELECT revision FROM graph_projects WHERE project_id=$id", ("$id", context.AuthorityId)));

    private static GraphOptions Options(ProjectContext context, SqliteConnection c, SqliteTransaction tx)
    {
        var json = (string)Scalar(c, tx, "SELECT options_json FROM graph_projects WHERE project_id=$id", ("$id", context.AuthorityId))!;
        return string.IsNullOrWhiteSpace(json) || json == "{}" ? new GraphOptions() : Deserialize<GraphOptions>(json);
    }

    public GraphOptions ReadOptions()
    {
        lock (_gate) { var context = Current; return context.Authority.Atomic((c, tx) => Options(context, c, tx)); }
    }

    public GraphSnapshot ReadSnapshot(long? revision = null)
    {
        lock (_gate)
        {
            var context = Current;
            return context.Authority.Atomic((c, tx) =>
            {
                if (!revision.HasValue)
                {
                    var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
                    if (project.AuthorityRevision != project.SyncedAuthorityRevision)
                        Capture(context, c, tx, "Authority changed");
                    return BuildLiveSnapshot(context, c, tx, includeNavigation: true);
                }
                return LoadRevision(context, c, tx, revision.Value);
            });
        }
    }

    private static GraphEntry ToEvidenceEntry(GraphEvidenceRecord e) =>
        new(e.Id, e.TicketId, null, "evidence", e.Verifier, Serialize(e), e.Reference, e.CreatedUtc);

    private static GraphEntry ToDecisionEntry(GraphDecisionRecord d) =>
        new(d.Id, d.TicketId, null, d.Kind.ToString(), d.Actor, Serialize(d), d.Target, d.CreatedUtc);

    private static GraphEntry ToInputEntry(GraphInputRecord i) =>
        new(i.Id, i.TicketId, null, "input:" + i.Kind, i.Actor, i.Text, i.State.ToString(), i.CreatedUtc);

    private static GraphRun ToGraphRun(GraphRunRecord run) =>
        new(run.Id, run.TicketId, run.StopRequested && run.Status is GraphRunState.Running or GraphRunState.Queued
            ? "StopRequested" : run.Status.ToString(), run.SessionId, run.Detail, run.StartedUtc, run.EndedUtc);

    private static string ComputeProjectStatus(GraphProjectRecord project) =>
        !project.Options.Enabled ? "Disabled"
        : string.IsNullOrWhiteSpace(project.Purpose) ? "NeedsPurpose"
        : project.Autonomy ? "Running"
        : project.Status == GraphProjectLifecycleStatus.Active ? "Paused"
        : project.Status.ToString();

    private static GraphTicket[] ReadProjectedTickets(SqliteConnection c, SqliteTransaction tx, string projectId, IReadOnlyList<GraphTicketRecord> authorityTickets)
    {
        var modulesByTicket = Query(c, tx, """
            SELECT tm.ticket_id,tm.module_id FROM graph_ticket_modules tm
            JOIN graph_tickets t ON t.ticket_id=tm.ticket_id
            WHERE t.project_id=$id ORDER BY tm.ticket_id,tm.module_id
            """, r => (Ticket: r.GetString(0), Module: r.GetString(1)), ("$id", projectId))
            .ToLookup(item => item.Ticket, item => item.Module, StringComparer.Ordinal);
        return authorityTickets.Select(t => new GraphTicket(t.Id, t.Title, t.Goal, t.Status.ToString(),
            modulesByTicket[t.Id].ToArray(), t.Acceptance, t.SessionId, t.CreatedUtc, t.UpdatedUtc)).ToArray();
    }

    private static GraphEntry[] ReadSourceEntries(SqliteConnection c, SqliteTransaction tx, string projectId, HashSet<string> moduleIds) =>
        Query(c, tx, """
            SELECT entity_id,source_path,source_kind,content_hash,detail,observed_utc,version FROM graph_sources WHERE project_id=$id
            """, r => new GraphEntry("source-" + Hash(r.GetString(0) + ":" + r.GetString(1) + ":" + r.GetString(2))[..24], null,
                moduleIds.Contains(r.GetString(0)) ? r.GetString(0) : null, "source", "scanner",
                Serialize(new { entityId = r.GetString(0), kind = r.GetString(2), hash = r.GetString(3), detail = r.GetString(4), version = r.GetInt64(6) }),
                r.GetString(1), r.GetInt64(5)), ("$id", projectId)).ToArray();

    private static GraphRevision[] ReadNavigation(SqliteConnection c, SqliteTransaction tx, string projectId) =>
        Query(c, tx, "SELECT version,summary,created_utc FROM graph_revisions WHERE project_id=$id ORDER BY version DESC",
            r => new GraphRevision(r.GetInt64(0), r.GetString(1), r.GetInt64(2)), ("$id", projectId)).ToArray();

    private static GraphSnapshot BuildLiveSnapshot(ProjectContext context, SqliteConnection c, SqliteTransaction tx, bool includeNavigation)
    {
        var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
        var modules = Query(c, tx, "SELECT module_json FROM graph_modules WHERE project_id=$id ORDER BY module_id",
            r => Deserialize<GraphModule>(r.GetString(0)), ("$id", context.AuthorityId));
        var moduleIds = modules.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var relations = Query(c, tx, "SELECT relation_json FROM graph_relations WHERE project_id=$id ORDER BY relation_id",
            r => Deserialize<GraphRelation>(r.GetString(0)), ("$id", context.AuthorityId));
        var tickets = ReadProjectedTickets(c, tx, context.AuthorityId, GraphAuthority.ReadTickets(c, tx, context.AuthorityId));
        var rawEntries = Query(c, tx, """
            SELECT entry_id,ticket_id,module_id,kind,actor,text,reference,created_utc FROM graph_entries
            WHERE project_id=$id ORDER BY created_utc,entry_id
            """, r => new GraphEntry(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetInt64(7)), ("$id", context.AuthorityId));
        var progressByRun = rawEntries.Where(e => e.Kind == "progress" && e.Reference is not null)
            .ToDictionary(e => e.Reference!, e => e.Text, StringComparer.Ordinal);
        var entries = new List<GraphEntry>(rawEntries.Count + 32);
        entries.AddRange(rawEntries);
        entries.AddRange(ReadSourceEntries(c, tx, context.AuthorityId, moduleIds));
        entries.AddRange(GraphAuthority.ReadEvidence(c, tx, context.AuthorityId).Select(ToEvidenceEntry));
        entries.AddRange(GraphAuthority.ReadDecisions(c, tx, context.AuthorityId).Select(ToDecisionEntry));
        entries.AddRange(GraphAuthority.ReadInputs(c, tx, context.AuthorityId).Select(ToInputEntry));
        var runs = GraphAuthority.ReadRuns(c, tx, context.AuthorityId).Select(run =>
        {
            var projected = ToGraphRun(run);
            return projected.Status is "Running" or "StopRequested" && progressByRun.TryGetValue(projected.Id, out var detail)
                ? projected with { Detail = detail } : projected;
        }).ToArray();
        var org = ReadStoredOrganization(context, c, tx);
        var navigation = includeNavigation ? ReadNavigation(c, tx, context.AuthorityId) : [];
        return new GraphSnapshot(context.HostId, context.Path, project.Title, project.Purpose, ComputeProjectStatus(project),
            project.Revision, false, modules, relations, tickets,
            entries.OrderBy(e => e.CreatedUtc).ThenBy(e => e.Id).ToArray(), navigation, runs)
        { Organization = org };
    }

    private static GraphSnapshot LoadRevision(ProjectContext context, SqliteConnection c, SqliteTransaction tx, long version)
    {
        var row = Query(c, tx, """
            SELECT title,purpose,status,org_version,modules_hash,relations_hash,sources_hash,tickets_hash,
                   runs_hash,evidence_hash,decisions_hash,inputs_hash,org_hash
            FROM graph_revisions WHERE project_id=$p AND version=$v
            """, r => (
                Title: r.GetString(0), Purpose: r.GetString(1), Status: r.GetString(2), OrgVersion: r.GetInt64(3),
                Modules: r.GetString(4), Relations: r.GetString(5), Sources: r.GetString(6), Tickets: r.GetString(7),
                Runs: r.GetString(8), Evidence: r.GetString(9), Decisions: r.GetString(10), Inputs: r.GetString(11),
                Org: r.GetString(12)),
            ("$p", context.AuthorityId), ("$v", version)).SingleOrDefault();
        if (row.Modules is null) throw new KeyNotFoundException("Unknown Graph revision: " + version);
        var modules = Deserialize<GraphModule[]>(GetBlob(c, tx, row.Modules));
        var relations = Deserialize<GraphRelation[]>(GetBlob(c, tx, row.Relations));
        var sources = Deserialize<GraphEntry[]>(GetBlob(c, tx, row.Sources));
        var tickets = Deserialize<GraphTicket[]>(GetBlob(c, tx, row.Tickets));
        var runs = Deserialize<GraphRun[]>(GetBlob(c, tx, row.Runs));
        var evidence = Deserialize<GraphEntry[]>(GetBlob(c, tx, row.Evidence));
        var decisions = Deserialize<GraphEntry[]>(GetBlob(c, tx, row.Decisions));
        var inputs = Deserialize<GraphEntry[]>(GetBlob(c, tx, row.Inputs));
        var org = WithMail(c, tx, Deserialize<GraphOrganizationSnapshot>(GetBlob(c, tx, row.Org)) with { Version = row.OrgVersion });
        var recorded = Query(c, tx, """
            SELECT entry_id,ticket_id,module_id,kind,actor,text,reference,created_utc FROM graph_entries
            WHERE project_id=$p AND kind<>'progress' AND version<=$v
            """, r => new GraphEntry(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetInt64(7)),
            ("$p", context.AuthorityId), ("$v", version));
        var entries = recorded.Concat(sources).Concat(evidence).Concat(decisions).Concat(inputs)
            .OrderBy(e => e.CreatedUtc).ThenBy(e => e.Id).ToArray();
        return new GraphSnapshot(context.HostId, context.Path, row.Title, row.Purpose, row.Status, version, true,
            modules, relations, tickets, entries, ReadNavigation(c, tx, context.AuthorityId), runs)
        { Organization = org };
    }

    private static GraphOrganizationSnapshot ReadStoredOrganization(ProjectContext context, SqliteConnection c, SqliteTransaction tx)
    {
        var json = Scalar(c, tx, "SELECT state_json FROM graph_organization WHERE project_id=$p", ("$p", context.AuthorityId)) as string;
        return json is null
            ? new(context.AuthorityId, 0, [new("project-lead", GraphExecutionRole.ProjectLead, [])], [], [])
            : GraphStorage.ReadStoredOrganization(c, tx, json);
    }

    internal void WakeOrganizationQueue()
    {
        lock (_gate) KickQueue(Current);
    }

    private static void Capture(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string summary)
    {
        SettleOrganizationReviews(context, c, tx);
        var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
        var version = checked(project.Revision + 1);
        var now = Now();
        Execute(c, tx, "UPDATE graph_projects SET revision=$version,synced_authority_revision=$auth WHERE project_id=$id",
            ("$version", version), ("$auth", project.AuthorityRevision), ("$id", context.AuthorityId));
        var modules = Query(c, tx, "SELECT module_json FROM graph_modules WHERE project_id=$id ORDER BY module_id",
            r => Deserialize<GraphModule>(r.GetString(0)), ("$id", context.AuthorityId)).ToArray();
        var moduleIds = modules.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var relations = Query(c, tx, "SELECT relation_json FROM graph_relations WHERE project_id=$id ORDER BY relation_id",
            r => Deserialize<GraphRelation>(r.GetString(0)), ("$id", context.AuthorityId)).ToArray();
        var sources = ReadSourceEntries(c, tx, context.AuthorityId, moduleIds);
        var tickets = ReadProjectedTickets(c, tx, context.AuthorityId, GraphAuthority.ReadTickets(c, tx, context.AuthorityId));
        var runs = GraphAuthority.ReadRuns(c, tx, context.AuthorityId).Select(ToGraphRun).ToArray();
        var evidence = GraphAuthority.ReadEvidence(c, tx, context.AuthorityId).Select(ToEvidenceEntry).ToArray();
        var decisions = GraphAuthority.ReadDecisions(c, tx, context.AuthorityId).Select(ToDecisionEntry).ToArray();
        var inputs = GraphAuthority.ReadInputs(c, tx, context.AuthorityId).Select(ToInputEntry).ToArray();
        var org = ReadStoredOrganization(context, c, tx);
        Execute(c, tx, """
            INSERT INTO graph_revisions(project_id,version,summary,created_utc,title,purpose,status,org_version,
              modules_hash,relations_hash,sources_hash,tickets_hash,runs_hash,evidence_hash,decisions_hash,inputs_hash,org_hash)
            VALUES($id,$version,$summary,$now,$title,$purpose,$status,$orgVersion,
              $modules,$relations,$sources,$tickets,$runs,$evidence,$decisions,$inputs,$org)
            """,
            ("$id", context.AuthorityId), ("$version", version), ("$summary", summary), ("$now", now),
            ("$title", project.Title), ("$purpose", project.Purpose), ("$status", ComputeProjectStatus(project)),
            ("$orgVersion", org.Version),
            ("$modules", PutBlob(c, tx, Serialize(modules))),
            ("$relations", PutBlob(c, tx, Serialize(relations))),
            ("$sources", PutBlob(c, tx, Serialize(sources))),
            ("$tickets", PutBlob(c, tx, Serialize(tickets))),
            ("$runs", PutBlob(c, tx, Serialize(runs))),
            ("$evidence", PutBlob(c, tx, Serialize(evidence))),
            ("$decisions", PutBlob(c, tx, Serialize(decisions))),
            ("$inputs", PutBlob(c, tx, Serialize(inputs))),
            ("$org", PutBlob(c, tx, OrganizationMetadata(org))));
    }

    private void Entry(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string? ticketId, string? moduleId,
        string kind, string text, string? reference = null, string? actor = null) =>
        StoreEntry(context, c, tx, ticketId, moduleId, kind, text, reference, actor ?? _actor);

    private static void StoreEntry(ProjectContext context, SqliteConnection c, SqliteTransaction tx, string? ticketId,
        string? moduleId, string kind, string text, string? reference, string actor) =>
        Execute(c, tx, """
            INSERT INTO graph_entries VALUES($id,$project,$ticket,$module,$kind,$actor,$text,$reference,$now,$version)
            """, ("$id", Id("entry")), ("$project", context.AuthorityId), ("$ticket", ticketId), ("$module", moduleId),
            ("$kind", kind), ("$actor", actor), ("$text", text), ("$reference", reference), ("$now", Now()),
            ("$version", Revision(context, c, tx) + 1));

    internal string ExecuteAgentCommand(string commandId, string payload, long? expectedRevision, Func<object?> action)
    {
        lock (_gate)
        {
            var context = Current;
            if (_agentCommand is not null) throw new InvalidOperationException("Nested model commands are not supported.");
            var mismatch = false;
            var json = context.Authority.Atomic((c, tx) =>
            {
                EnsureAgentMandate(context, c, tx);
                var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
                if (project.AuthorityRevision != project.SyncedAuthorityRevision)
                    Capture(context, c, tx, "Authority changed");
                var receipt = Query(c, tx,
                    "SELECT payload_hash,result_json FROM graph_commands WHERE project_id=$project AND scope='agent' AND command_id=$command",
                    r => (Hash: r.GetString(0), Json: r.GetString(1)), ("$project", context.AuthorityId), ("$command", commandId)).SingleOrDefault();
                if (receipt.Json is not null)
                {
                    if (receipt.Hash != Hash(payload))
                    {
                        Entry(context, c, tx, null, null, "conflict", "Command identity reused with different arguments", commandId, "system");
                        Capture(context, c, tx, "Rejected command identity conflict"); mismatch = true; return "";
                    }
                    return receipt.Json;
                }
                if (expectedRevision.HasValue && expectedRevision.Value != Revision(context, c, tx))
                {
                    Entry(context, c, tx, null, null, "conflict", Serialize(new { expectedRevision, actualRevision = Revision(context, c, tx), commandId }), null, "system");
                    Capture(context, c, tx, "Rejected stale Graph command"); mismatch = true; return "";
                }
                _actor = "agent"; _agentCommand = commandId;
                _mutationContext = context; _connection = c; _transaction = tx;
                try
                {
                    var value = Serialize(action());
                    Capture(context, c, tx, "Agent command: " + commandId);
                    Execute(c, tx, "INSERT INTO graph_commands VALUES($project,'agent',$command,$hash,$json)",
                        ("$project", context.AuthorityId), ("$command", commandId), ("$hash", Hash(payload)), ("$json", value));
                    return value;
                }
                finally { _actor = "human"; _agentCommand = null; _mutationContext = null; _connection = null; _transaction = null; }
            });
            Notify();
            if (mismatch) throw new InvalidOperationException("Graph command conflict; refresh the snapshot and use a new command identity.");
            KickQueue(context);
            return json;
        }
    }

    private static void EnsureAgentMandate(ProjectContext context, SqliteConnection c, SqliteTransaction tx)
    {
        var project = GraphAuthority.GetProject(c, tx, context.AuthorityId);
        var options = project.Options;
        if (!options.Enabled) throw new InvalidOperationException("Graph is disabled.");
        if (string.IsNullOrWhiteSpace(project.Purpose) || options.BudgetMinutes <= 0 || options.ComputeQuota <= 0
            || project.AutonomyMode != GraphAutonomyMode.WithinMandate)
            throw new InvalidOperationException("No active project mandate for model mutations.");
        if (project.BudgetStartedUtc is { } started && Now() - started >= options.BudgetMinutes * 60_000L)
            throw new InvalidOperationException("The project execution budget expired.");
    }
}
