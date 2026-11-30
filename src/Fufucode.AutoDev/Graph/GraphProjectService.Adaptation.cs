using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    private static void ValidateAdaptationPolicy(GraphAdaptationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.BlockingRequestsPerTicket < 0 || policy.AnswerBatchSize < 1 || policy.AnswerIterations < 2 ||
            policy.MessageCharacters < 1 || policy.StrictPauseAfter < 2 || policy.StandardPauseAfter < policy.StrictPauseAfter)
            throw new ArgumentException("Invalid Graph adaptation limits.");
        if (policy.AllowedRebindModels is null || policy.AllowedRebindModels.Any(model =>
                string.IsNullOrWhiteSpace(model) || model != model.Trim()))
            throw new ArgumentException("Allowed rebind models must be exact configured model IDs.");
    }

    private static GraphResponsibilitySettings EffectiveSettings(GraphAdaptationPolicy policy,
        GraphOrganizationSnapshot state, string responsibilityId)
    {
        var saved = state.Settings.SingleOrDefault(item => item.ResponsibilityId == responsibilityId);
        return new(responsibilityId)
        {
            AnswerBatchSize = Math.Min(saved?.AnswerBatchSize ?? policy.AnswerBatchSize, policy.AnswerBatchSize),
            AnswerIterations = Math.Min(saved?.AnswerIterations ?? policy.AnswerIterations, policy.AnswerIterations),
            Model = saved?.Model is { } model && policy.AllowedRebindModels.Contains(model, StringComparer.Ordinal) ? model : null
        };
    }

    private void UpdateAdaptationPolicy(GraphAdaptationPolicy policy) =>
        OrganizationChange(CommandId(), new { operation = "adaptation-policy", policy }, null, (state, _) => state with
        {
            Settings = state.Settings.Select(item => item.Model is { } model && !policy.AllowedRebindModels.Contains(model, StringComparer.Ordinal)
                    ? item with { Model = null } : item)
                .Where(HasSettings).ToArray()
        });

    private static bool HasSettings(GraphResponsibilitySettings item) =>
        item.AnswerBatchSize.HasValue || item.AnswerIterations.HasValue || item.Model is not null;

    internal GraphOrganizationSnapshot TuneCommunication(string commandId, long expectedVersion, string responsibilityId,
        int batchSize, int iterations, string reason, string? evidenceRunId, GraphExecutionIdentity identity) =>
        AdjustResponsibility(commandId, expectedVersion, "L1", responsibilityId, reason, evidenceRunId,
            new { batchSize, iterations }, identity, (member, settings, policy) =>
            {
                if (member.Role is not (GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead))
                    throw new InvalidOperationException("Only a lead answers blocking requests.");
                if (batchSize < 1 || batchSize > policy.AnswerBatchSize || iterations < 2 || iterations > policy.AnswerIterations)
                    throw new ArgumentException("The requested answer limits exceed the project policy or cannot answer a request.");
                return settings with { AnswerBatchSize = batchSize, AnswerIterations = iterations };
            });

    internal GraphOrganizationSnapshot RebindModel(string commandId, long expectedVersion, string responsibilityId,
        string model, string reason, string? evidenceRunId, GraphExecutionIdentity identity) =>
        AdjustResponsibility(commandId, expectedVersion, "L2", responsibilityId, reason, evidenceRunId,
            new { model }, identity, (_, settings, policy) =>
            {
                if (model.Length != 0 && !policy.AllowedRebindModels.Contains(model, StringComparer.Ordinal))
                    throw new InvalidOperationException("The operator has not approved this model for responsibility rebinds.");
                return settings with { Model = model.Length == 0 ? null : model };
            });

    private GraphOrganizationSnapshot AdjustResponsibility(string commandId, long expectedVersion, string level,
        string responsibilityId, string reason, string? evidenceRunId, object change, GraphExecutionIdentity identity,
        Func<GraphResponsibility, GraphResponsibilitySettings, GraphAdaptationPolicy, GraphResponsibilitySettings> apply) =>
        OrganizationChange(commandId, new { expectedVersion, level, responsibilityId, reason, evidenceRunId, change }, identity, (state, actor) =>
        {
            if (state.Version != expectedVersion) throw new InvalidOperationException("Organization version conflict.");
            var context = Current;
            if (!IsRunAuthorized(context.Path, identity.TicketId, identity.RunId))
                throw new InvalidOperationException("The lead run is no longer authorized.");
            var member = state.Responsibilities.SingleOrDefault(r => r.Id == responsibilityId)
                ?? throw new ArgumentException("Unknown responsibility.");
            if (identity.Role == GraphExecutionRole.ScopeLead)
            {
                if (member.Role == GraphExecutionRole.ProjectLead || member.ModuleIds.Length == 0 ||
                    member.ModuleIds.Any(module => !IsModuleInScope(identity.ModuleIds, module)))
                    throw new InvalidOperationException("Cannot adjust a responsibility outside your scope.");
                if (member.TicketId is not null) OrganizationScope(identity, member.TicketId, null);
            }
            if (evidenceRunId is not null)
            {
                var run = context.Kernel.ReadSnapshot(context.AuthorityId).Runs.SingleOrDefault(r => r.Id == evidenceRunId);
                if (run is null || run.Status is RebirthRunStatus.Queued or RebirthRunStatus.Running)
                    throw new ArgumentException("A decision basis must reference a settled project run.");
                OrganizationScope(identity, run.TicketId, null);
            }
            Required(reason, nameof(reason));
            var before = state.Settings.SingleOrDefault(item => item.ResponsibilityId == responsibilityId) ?? new(responsibilityId);
            var after = apply(member, before, Options(context, _connection!, _transaction!).Adaptation);
            if (after == before) throw new InvalidOperationException("The responsibility already has these settings.");
            Entry(context, _connection!, _transaction!, identity.TicketId, null, "actuator-change",
                Serialize(new { level, identity.RunId, responsibilityId, reason, evidenceRunId, before, after }), commandId, actor);
            var settings = state.Settings.Where(item => item.ResponsibilityId != responsibilityId);
            if (HasSettings(after))
                settings = settings.Append(after);
            return state with { Settings = settings.ToArray() };
        }, lead: true);
}
