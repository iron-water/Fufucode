using Fufucode.App.Abstractions.Graph;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private static bool IsTopologyChange(GraphReorganizationKind kind) =>
        kind is GraphReorganizationKind.Spawn or GraphReorganizationKind.Retire or GraphReorganizationKind.Split or GraphReorganizationKind.Merge;

    private static void ValidateReorganizationPolicy(GraphReorganizationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.MaximumResponsibilities is < 1 || policy.TopologyChangesPerWindow is < 0 ||
            policy.TopologyWindowMinutes is < 1 || policy.TopologyChangesPerWindow.HasValue != policy.TopologyWindowMinutes.HasValue ||
            policy.MinimumCompletedTicketsBetweenChanges < 0 || !double.IsFinite(policy.SplitMinimumBenefitRatio) ||
            !double.IsFinite(policy.MergeMinimumBenefitRatio) || policy.SplitMinimumBenefitRatio < 1 || policy.MergeMinimumBenefitRatio < 1)
            throw new ArgumentException("Invalid Reorganization requirements.");
    }

    public GraphOrganizationSnapshot Reorganize(long expectedVersion, GraphReorganizationPlan plan, string reason) =>
        Reorganize(CommandId(), expectedVersion, plan, reason, null);

    internal GraphOrganizationSnapshot Reorganize(string commandId, long expectedVersion, GraphReorganizationPlan plan,
        string reason, GraphExecutionIdentity? identity)
    {
        lock (_gate)
        {
            var context = Current;
            var applied = false;
            var result = OrganizationChange(commandId, new { expectedVersion, plan, reason }, identity, (state, actor) =>
            {
                ArgumentNullException.ThrowIfNull(plan);
                ArgumentNullException.ThrowIfNull(plan.Sources);
                ArgumentNullException.ThrowIfNull(plan.Responsibilities);
                ArgumentNullException.ThrowIfNull(plan.Requests);
                Required(reason, nameof(reason));
                if (state.Version != expectedVersion) throw new InvalidOperationException("Organization version conflict.");
                var topology = IsTopologyChange(plan.Operation);
                if (identity is not null && (!IsRunAuthorized(context.Path, identity.TicketId, identity.RunId) ||
                    identity.RequestBatch is not null || topology && identity.Role != GraphExecutionRole.ProjectLead))
                    throw new InvalidOperationException("The run does not have authority for this reorganization.");

                var sources = plan.Sources.Select(id => state.Responsibilities.SingleOrDefault(member => member.Id == id) ??
                    throw new ArgumentException("Unknown source responsibility: " + id)).ToArray();
                var replacements = plan.Responsibilities;
                var affected = plan.Sources.Concat(replacements.Select(member => member.Id)).ToHashSet(StringComparer.Ordinal);
                if (sources.Length != sources.Distinct().Count() || sources.Any(member => member.Role == GraphExecutionRole.ProjectLead) ||
                    replacements.Any(member => member.Role == GraphExecutionRole.ProjectLead ||
                        state.Responsibilities.Any(existing => existing.Id == member.Id) && !plan.Sources.Contains(member.Id)))
                    throw new ArgumentException("A reorganization can replace only the named sources and cannot change the ProjectLead.");
                ValidateReorganizationShape(plan.Operation, sources, replacements);

                var graph = BuildLiveSnapshot(context, _connection!, _transaction!, includeNavigation: false);
                var authority = GraphAuthority.ReadSnapshot(_connection!, _transaction!, context.AuthorityId);
                var sourceTickets = sources.SelectMany(member => member.OwnedTickets).ToHashSet(StringComparer.Ordinal);
                var unfinished = sourceTickets.Where(id => authority.Tickets.Any(ticket => ticket.Id == id &&
                    ticket.Status is not (GraphTicketState.Done or GraphTicketState.Cancelled))).ToArray();
                if (state.Handoffs.Any(h => h.AcceptedRunId is null && affected.Contains(h.ResponsibilityId)))
                    throw new InvalidOperationException("A prior handoff for an affected responsibility is still pending.");
                var nextMembers = state.Responsibilities.Where(member => !plan.Sources.Contains(member.Id)).Concat(replacements).ToArray();
                if (unfinished.Any(id => !replacements.Any(member => member.OwnsTicket(id))))
                    throw new InvalidOperationException("Every unfinished source ticket must retain an execution responsibility.");
                foreach (var replacement in replacements)
                {
                    if (replacement.Role == GraphExecutionRole.Executor && !replacement.OwnedTickets.Any())
                        throw new ArgumentException("An Executor must have an owned ticket.");
                    if (replacement.Role == GraphExecutionRole.ScopeLead && replacement.ModuleIds.Length == 0)
                        throw new ArgumentException("A ScopeLead requires an explicit module scope.");
                    foreach (var id in replacement.OwnedTickets)
                    {
                        if (nextMembers.Count(member => member.Role == replacement.Role && member.OwnsTicket(id)) != 1)
                            throw new InvalidOperationException("The new ticket responsibility is ambiguous for its role: " + id);
                        var ticket = graph.Tickets.SingleOrDefault(t => t.Id == id)
                            ?? throw new ArgumentException("Unknown ticket: " + id);
                        if (ticket.Status == "NeedsReconciliation" || ticket.ModuleIds.Any(module => !IsModuleInScope(replacement.ModuleIds, module)))
                            throw new InvalidOperationException("Reconcile unknown effects and cover the full scope of ticket " + id + ".");
                        if (authority.Tickets.Single(t => t.Id == id).Route is not "graph")
                            throw new InvalidOperationException("Coordinator tickets are assigned by the host.");
                    }
                }

                var changed = affected.Where(id => Serialize(state.Responsibilities.SingleOrDefault(member => member.Id == id)) !=
                    Serialize(nextMembers.SingleOrDefault(member => member.Id == id))).ToArray();
                if (changed.Length == 0) throw new InvalidOperationException("The reorganization does not change any responsibilities.");
                var next = ValidateOrganizationChange(state, expectedVersion, reason, nextMembers, changed, identity, validateRequests: false);
                var options = Options(context, _connection!, _transaction!);
                var modules = sources.Concat(replacements).SelectMany(member => member.ModuleIds).Distinct().ToArray();
                AssessReorganization(plan, graph, authority, options, affected, modules, identity);
                next = CarryOpenRequests(state, next, plan.Requests, affected, context, authority);
                ReleaseObsoleteCoordination(context, authority, sources, replacements);

                var settings = state.Settings.Where(item => nextMembers.Any(member => member.Id == item.ResponsibilityId)).ToArray();
                next = next with { Settings = settings };
                var handoffs = replacements.Select(member => BuildHandoff(plan.Operation, sources, member, next, graph))
                    .Where(handoff => handoff.Commitments.Length > 0).ToArray();
                Entry(context, _connection!, _transaction!, identity?.TicketId, null, "actuator-change", Serialize(new
                {
                    level = topology ? "L4" : "L3", plan.Operation, reason, runId = identity?.RunId, plan.Estimate,
                    affected = affected.Order(StringComparer.Ordinal), modules, before = sources, after = replacements,
                    handoffIds = handoffs.Select(h => h.Id), requestTransfers = plan.Requests
                }), commandId, actor);
                RecordOrganizationReview(context, _connection!, _transaction!, commandId, plan, options, graph,
                    modules, affected, sourceTickets.Concat(replacements.SelectMany(member => member.OwnedTickets)), identity);
                applied = true;
                return next with { Handoffs = [..state.Handoffs, ..handoffs] };
            }, lead: true);
            if (applied) ReconcileConfiguredWakes(context);
            return result;
        }
    }

    private static void ValidateReorganizationShape(GraphReorganizationKind operation, GraphResponsibility[] sources,
        GraphResponsibility[] replacements)
    {
        bool Edit(GraphExecutionRole from, GraphExecutionRole to) => sources.Length == 1 && replacements.Length == 1 &&
            sources[0].Id == replacements[0].Id && sources[0].Role == from && replacements[0].Role == to;
        var valid = operation switch
        {
            GraphReorganizationKind.Rescope => sources.Length == 1 && Edit(sources[0].Role, sources[0].Role) &&
                sources[0].OwnedTickets.Order().SequenceEqual(replacements[0].OwnedTickets.Order()),
            GraphReorganizationKind.Promote => Edit(GraphExecutionRole.Executor, GraphExecutionRole.ScopeLead),
            GraphReorganizationKind.Demote => Edit(GraphExecutionRole.ScopeLead, GraphExecutionRole.Executor),
            GraphReorganizationKind.Spawn => sources.Length == 0 && replacements.Length == 1,
            GraphReorganizationKind.Retire => sources.Length == 1 && replacements.Length == 0,
            GraphReorganizationKind.Split => sources.Length == 1 && replacements.Length > 1,
            GraphReorganizationKind.Merge => sources.Length > 1 && replacements.Length == 1,
            _ => false
        };
        if (!valid) throw new ArgumentException("The source and replacement responsibilities do not match the operation.");
    }

    private void AssessReorganization(GraphReorganizationPlan plan, GraphSnapshot graph, GraphAuthoritySnapshot authority,
        GraphOptions options, HashSet<string> affected, string[] modules, GraphExecutionIdentity? identity)
    {
        var policy = options.Reorganization;
        var estimate = plan.Estimate ?? throw new ArgumentException("A reorganization estimate is required.");
        Required(estimate.Unit, nameof(estimate.Unit));
        Required(estimate.LowerLevelAssessment, nameof(estimate.LowerLevelAssessment));
        if (new[] { estimate.ExpectedBenefit, estimate.HandoffCost, estimate.CoordinationCost, estimate.StabilityCost }
            .Any(value => !double.IsFinite(value) || value < 0))
            throw new ArgumentException("Use finite nonnegative costs and benefit in the same unit.");
        var ratio = plan.Operation switch
        {
            GraphReorganizationKind.Split => policy.SplitMinimumBenefitRatio,
            GraphReorganizationKind.Merge => policy.MergeMinimumBenefitRatio,
            _ => 1
        };
        if (estimate.ExpectedBenefit <= (estimate.HandoffCost + estimate.CoordinationCost + estimate.StabilityCost) * ratio)
            throw new InvalidOperationException("Expected benefit must exceed the configured cost threshold.");
        if (estimate.EvidenceRunId is { } id)
        {
            var run = authority.Runs.SingleOrDefault(run => run.Id == id);
            if (run is null || run.Status is GraphRunState.Queued or GraphRunState.Running)
                throw new ArgumentException("A reorganization must cite a settled run when supplying run evidence.");
            OrganizationScope(identity, run.TicketId, null);
        }
        var alternatives = options.Adaptation.AllowedRebindModels.Where(model => model != options.Model).ToHashSet();
        if (estimate.ModelCapacityConcern && policy.RequireModelTrialForCapacityChanges && alternatives.Count > 0)
        {
            var trial = graph.Entries.LastOrDefault(entry => entry.Kind == "run-result" && entry.Actor == "executor" &&
                entry.Reference is not null && entry.Reference == estimate.EvidenceRunId);
            if (trial is null || !ShowsModelTrial(trial, alternatives, affected))
                throw new InvalidOperationException("Record a run with an operator-approved alternate model for an affected responsibility before restructuring for model capacity.");
        }
        if (!IsTopologyChange(plan.Operation)) return;
        var prior = graph.Entries.Where(entry => entry.Kind == "actuator-change" && entry.Text.Contains("\"level\":\"L4\"", StringComparison.Ordinal)).ToArray();
        if (policy.TopologyChangesPerWindow is { } cap &&
            prior.Count(entry => entry.CreatedUtc > Now() - policy.TopologyWindowMinutes!.Value * 60_000L) >= cap)
            throw new InvalidOperationException("The topology change budget is exhausted.");
        if (policy.MinimumCompletedTicketsBetweenChanges == 0) return;
        var last = prior.LastOrDefault(entry =>
        {
            using var data = System.Text.Json.JsonDocument.Parse(entry.Text);
            return data.RootElement.TryGetProperty("affected", out var ids) &&
                ids.EnumerateArray().Any(id => affected.Contains(id.GetString()!)) ||
                data.RootElement.TryGetProperty("modules", out var priorModules) &&
                priorModules.EnumerateArray().Any(item => item.GetString() is { } module &&
                    (IsModuleInScope(modules, module) || modules.Any(current => IsModuleInScope([module], current))));
        });
        if (last is not null && authority.Tickets.Count(ticket => ticket.Status == GraphTicketState.Done && ticket.UpdatedUtc > last.CreatedUtc) <
                policy.MinimumCompletedTicketsBetweenChanges)
            throw new InvalidOperationException("The affected responsibilities have not reached the required topology dwell time.");
    }

    private static bool ShowsModelTrial(GraphEntry entry, HashSet<string> alternatives, HashSet<string> affected)
    {
        using var data = System.Text.Json.JsonDocument.Parse(entry.Text);
        var root = data.RootElement;
        return root.TryGetProperty("responsibilityId", out var responsibility) && affected.Contains(responsibility.GetString()!) &&
            root.TryGetProperty("responsibilitySettings", out var settings) && settings.ValueKind == System.Text.Json.JsonValueKind.Object &&
            settings.TryGetProperty("model", out var binding) && binding.GetString() is { } model && alternatives.Contains(model) &&
            root.TryGetProperty("modelUsage", out var usage) && usage.ValueKind == System.Text.Json.JsonValueKind.Object &&
            usage.TryGetProperty("model", out var used) && used.GetString() == model;
    }
}
