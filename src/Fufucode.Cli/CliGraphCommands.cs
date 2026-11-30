using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.Cli;

internal static class CliGraphCommands
{
    internal const string Usage = """
        fufucode graph <command> --project PATH [--app-data PATH]
          init <purpose>                         Record the project purpose
          input <text>                           Queue a human project input for the Lead
          scan                                   Scan project sources
          status [revision] | organization       Inspect persisted Graph state
          metrics                                Report observed run and delivery metrics
          options [file.json]                    Read or update Graph options (JSON)
          gates [file.json]                      Read or patch live gate requirements
          reorganize <file.json>                 Apply an assessed, versioned reorganization
          reviews [change-id]                    Read pending and settled reorganization measurements
          ticket <file.json>                     Create work (title, goal, moduleIds, acceptance)
          trust <trusted|untrusted>              Record the project trust decision
          run <ticket-id> [--validation FILE]     Execute one ticket
          advance [--validation FILE]            Run the authorized queue until idle
          deliver --validation FILE              Process pending candidates using approved checks
          goal-evidence <ticket-id>               Inspect delegated child evidence and verified versions
          verify-goal <ticket-id> <file.json>     Check the current integrated version for the parent goal
          accept <ticket-id> <evidence-ref>       Explicitly accept reviewed evidence
          cancel-request <message-id> <reason>    Release a blocked ticket for explicit replanning
          veto|lift-veto|reconcile <ticket-id> <reason>

        --model ID sets the project model on run or advance. --thinking and --max-iterations apply to this invocation.
        options JSON includes adaptation limits and the model allowlist for responsibility rebinds.
        gates accepts { "expectedVersion": 0, "policy": { "wakeLimit": 2 }, "reason": "..." }.
        FILE is a JSON array of approved { "executable": "/absolute/path", "arguments": ["..."] } checks.
        verify-goal uses one explicitly approved { "executable", "arguments", "coveredCriteria" } check.
        Headless delivery integrates internally. Publishing requires separate authorization.
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private sealed record TicketInput(string Title, string Goal, string[] ModuleIds, string[] Acceptance);
    private sealed record ValidationCheck(string Executable, string[] Arguments);
    private sealed record GoalCheck(string Executable, string[] Arguments, string[] CoveredCriteria);
    private sealed record GateChange(long ExpectedVersion, JsonElement Policy, string Reason);
    private sealed record ReorganizationChange(long ExpectedVersion, GraphReorganizationPlan Plan, string Reason);

    internal static async Task<int> RunAsync(CliOptions cli, TextWriter output, CancellationToken token)
    {
        var args = cli.Arguments.ToList();
        if (args.Count == 0 || args is ["help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        var command = args[0];
        var validationFile = args.IndexOf("--validation");
        ValidationCheck[]? checks = null;
        if (validationFile >= 0)
        {
            if (command is not ("advance" or "run" or "deliver") || validationFile != args.Count - 2)
                throw new ArgumentException("Use --validation FILE at the end of run, advance or deliver.");
            checks = await ReadAsync<ValidationCheck[]>(args[validationFile + 1], token);
            if (checks.Length == 0 || checks.Any(c => c is null || !Path.IsPathFullyQualified(c.Executable ?? "") ||
                c.Arguments is null || c.Arguments.Any(a => a is null)))
                throw new ArgumentException("Specify at least one complete validation check with an absolute executable path.");
            args.RemoveRange(validationFile, 2);
        }

        var layout = new AppDataLayout(cli.AppDataRoot);
        var path = AppDataLayout.NormalizeProjectPath(cli.ProjectPath);
        var manager = new PersistentSessionManager(string.Empty, string.Empty, layout);
        if (args is ["trust", "trusted" or "untrusted"])
        {
            manager.SetProjectTrustDecision(path, args[1] == "trusted" ? ProjectTrustDecision.Trust : ProjectTrustDecision.DoNotTrust);
            await WriteAsync(output, manager.GetProjectTrustStatus(path));
            return 0;
        }

        GraphProjectService graph = null!;
        GraphDevelopmentHost? host = null;
        var executor = new GraphNativeExecutor(layout,
            request => new GraphToolHandler(graph, request.ProjectPath, request.Identity),
            authorize: request => graph.IsRunAuthorized(request.ProjectPath, request.TicketId, request.RunId),
            resolveRepair: request => host?.GetIntegrationRepairBindingAsync(request.TicketId) ??
                Task.FromResult<GraphIntegrationRepairBinding?>(null),
            toolAllowed: name => name is "read_file" or "list_dir" or "glob_files" or "grep_search" or
                "update_plan" or "write_file" or "edit_file" or "apply_patch" || name.StartsWith("graph_", StringComparison.Ordinal),
            thinkingLevel: cli.ThinkingLevel, maxIterations: cli.MaxIterations);
        using var owner = graph = new GraphProjectService(layout.Root, executor);
        graph.SetProject(manager.Metadata.GetOrCreateProject(path).Id, path);

        switch (args)
        {
            case ["init", var purpose]:
                graph.SetPurpose(purpose);
                break;
            case ["input", var text]:
                await WriteAsync(output, new { inputId = graph.SubmitProjectInput(text) });
                return 0;
            case ["scan"]:
                await graph.ScanAsync(token);
                break;
            case ["status", var revision] when long.TryParse(revision, out var value) && value >= 0:
                await WriteAsync(output, graph.ReadSnapshot(value));
                return 0;
            case ["status"]:
                break;
            case ["organization"]:
                await WriteAsync(output, graph.ReadOrganizationSnapshot());
                return 0;
            case ["metrics"]:
                await WriteAsync(output, GraphExecutionMetrics.Read(graph.ReadSnapshot()));
                return 0;
            case ["reviews"] or ["reviews", _]:
                await WriteAsync(output, graph.ReadOrganizationReviews(args.Count == 2 ? args[1] : null));
                return 0;
            case ["gates", var file]:
                var change = await ReadAsync<GateChange>(file, token);
                await WriteAsync(output, graph.ConfigureGates(change.ExpectedVersion, change.Policy, change.Reason));
                return 0;
            case ["gates"]:
                await WriteAsync(output, graph.ReadGates());
                return 0;
            case ["reorganize", var file]:
                var reorganization = await ReadAsync<ReorganizationChange>(file, token);
                await WriteAsync(output, graph.Reorganize(reorganization.ExpectedVersion, reorganization.Plan, reorganization.Reason));
                return 0;
            case ["goal-evidence", var goal]:
                await WriteAsync(output, graph.ReadGoalEvidence(goal));
                return 0;
            case ["verify-goal", var goal, var file]:
                var check = await ReadAsync<GoalCheck>(file, token);
                if (check.Executable is null || !Path.IsPathFullyQualified(check.Executable) || check.Arguments is null ||
                    check.Arguments.Any(a => a is null) || check.CoveredCriteria is null)
                    throw new ArgumentException("Specify an absolute executable, arguments and exact parent criteria.");
                var reference = await GraphGoalVerification.VerifyAsync(layout, graph, goal,
                    new(check.Executable, check.Arguments, TimeSpan.FromSeconds(graph.ReadOptions().ValidationTimeoutSeconds)),
                    check.CoveredCriteria, token);
                await WriteAsync(output, new { ticketId = goal, evidenceReference = reference });
                return 0;
            case ["options", var file]:
                await graph.SaveOptionsAsync(await ReadAsync<GraphOptions>(file, token), token);
                await WriteAsync(output, graph.ReadOptions());
                return 0;
            case ["options"]:
                await WriteAsync(output, graph.ReadOptions());
                return 0;
            case ["ticket", var file]:
                var request = await ReadAsync<TicketInput>(file, token);
                ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
                ArgumentException.ThrowIfNullOrWhiteSpace(request.Goal);
                ArgumentNullException.ThrowIfNull(request.ModuleIds);
                ArgumentNullException.ThrowIfNull(request.Acceptance);
                await WriteAsync(output, graph.CreateTicket(request.Title, request.Goal, request.ModuleIds, request.Acceptance));
                return 0;
            case ["run", _] or ["advance"] or ["deliver"] when command != "deliver" || checks is not null:
                if (cli.Backend is not (null or BackendId.NativeCSharp))
                    throw new ArgumentException("Graph currently requires the FUMO backend.");
                if (cli.ModelOverride is { } model && command != "deliver")
                    await graph.SaveOptionsAsync(graph.ReadOptions() with { Model = model }, token);
                var policy = checks is null ? null : await GraphDevelopmentHost.CreateRepositoryValidationPolicyAsync(path, token);
                host = new GraphDevelopmentHost(layout, graph, permission => Task.FromResult(checks?.Any(
                        check => check.Executable == permission.Executable &&
                            check.Arguments.SequenceEqual(permission.Arguments, StringComparer.Ordinal)) == true),
                    permission =>
                    {
                        graph.RequireDeliveryAuthorization(permission.TicketId);
                        return Task.FromResult(true);
                    }, policy);
                using (var delivery = checks is null ? null : new GraphDeliveryCoordinator(graph, host, token, allowPublication: false))
                {
                    var before = graph.ReadSnapshot();
                    if (command == "advance") await graph.SetAutonomyAsync(true, token);
                    if (command == "run") await graph.RunTicketAsync(args[1], token);
                    GraphSnapshot snapshot;
                    long observedRevision;
                    do
                    {
                        observedRevision = graph.ReadSnapshot().Revision;
                        await graph.WaitForIdleAsync(token);
                        if (delivery is not null) await delivery.WaitForIdleAsync(token);
                        snapshot = graph.ReadSnapshot();
                    } while (snapshot.Revision != observedRevision);
                    await WriteAsync(output, snapshot);
                    var prior = before.Runs.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                    var priorEntries = before.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
                    var newEntries = snapshot.Entries.Where(e => !priorEntries.Contains(e.Id)).ToArray();
                    var pending = snapshot.Tickets.Where(t => t.Status == "Review").Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
                    var relevantEntries = command == "deliver" ? snapshot.Entries : newEntries;
                    var waitingForAnswer = command == "advance" && graph.ReadOrganizationSnapshot().Messages.Any(m =>
                        m.BlockingRunId is not null && snapshot.Tickets.Any(t => t.Id == m.Content.BlocksTicketId &&
                            (m.IsOpenRequest && t.Status == "WaitingDependency" ||
                                m.RequestStatus == GraphRequestStatus.Declined && t.Status == "ReplanRequired")));
                    return waitingForAnswer || snapshot.Runs.Any(r => !prior.Contains(r.Id) && r.Status != "Completed") ||
                        newEntries.Any(e => e.Kind == "scheduler-error" ||
                            e.Kind == "run-result" && DeliveryStatus(e) == "RequestCheckpointRejected" ||
                            checks is not null && e.Kind is ("recovery-inspection" or "delivery")) ||
                        checks is not null && relevantEntries.Any(e => e.Kind == "run-result" && e.Actor == "executor" &&
                            e.TicketId is not null && pending.Contains(e.TicketId) && HasCandidate(e)) ? 3 : 0;
                }
            case ["accept", var ticket, var evidence]:
                graph.AcceptTicket(ticket, evidence);
                break;
            case ["cancel-request", var message, var reason]:
                await WriteAsync(output, graph.ResolveOrganizationRequest("cli-cancel-" + Guid.NewGuid().ToString("N"),
                    message, GraphRequestStatus.Cancelled, reason));
                return 0;
            case ["veto", var ticket, var reason]:
                graph.VetoTicket(ticket, reason);
                break;
            case ["lift-veto", var ticket, var reason]:
                graph.LiftVeto(ticket, reason);
                break;
            case ["reconcile", var ticket, var reason]:
                graph.ReconcileTicket(ticket, reason);
                break;
            default:
                throw new ArgumentException(Usage);
        }

        await WriteAsync(output, graph.ReadSnapshot());
        return 0;
    }

    private static async Task<T> ReadAsync<T>(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, token) ??
            throw new ArgumentException($"Expected a JSON value in {path}.");
    }

    private static Task WriteAsync<T>(TextWriter output, T value) =>
        output.WriteLineAsync(JsonSerializer.Serialize(value, Json));

    private static bool HasCandidate(GraphEntry entry) => DeliveryStatus(entry) == "CandidateReady";

    private static string? DeliveryStatus(GraphEntry entry)
    {
        using var data = JsonDocument.Parse(entry.Text);
        return data.RootElement.TryGetProperty("deliveryStatus", out var status) ? status.GetString() : null;
    }
}
