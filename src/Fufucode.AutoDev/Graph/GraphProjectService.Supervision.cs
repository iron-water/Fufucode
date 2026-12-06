using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    /// <summary>Objective anomaly evidence only. Never decides technical progress from error counts or self-reported success.</summary>
    private void InspectRepeatedFailure(ProjectContext context, string ticketId)
    {
        var authority = context.Kernel.ReadSnapshot(context.AuthorityId);
        var recent = authority.Runs.Where(r => r.TicketId == ticketId).OrderByDescending(r => r.StartedUtc).ToArray();
        if (recent.Length == 0 || recent[0].Status is not (RebirthRunStatus.Failed or RebirthRunStatus.Interrupted)) return;
        var options = context.Kernel.Atomic((c, tx) => Options(context, c, tx));
        var (level, action, threshold) = EffectiveFailureGate(options);
        if (action == GraphFailureAction.Ignore) return;
        var matching = recent.TakeWhile(run => options.Gates.FailureMatch switch
        {
            GraphFailureMatch.FailedOrInterrupted => run.Status is RebirthRunStatus.Failed or RebirthRunStatus.Interrupted,
            GraphFailureMatch.SameStatus => run.Status == recent[0].Status,
            _ => run.Status == recent[0].Status && run.Detail == recent[0].Detail
        }).ToArray();
        var pause = action == GraphFailureAction.Pause && matching.Length >= threshold;
        if (!pause && matching.Length < (options.Gates.FailureThreshold ?? options.Adaptation.StrictPauseAfter)) return;
        Change(context, "Kernel observed repeated execution failure", (c, tx) =>
        {
            Entry(context, c, tx, ticketId, null, "supervision", Serialize(new
            { level, matchingFailures = matching.Length, match = options.Gates.FailureMatch, threshold, configuredAction = action,
                action = pause ? "pause-and-replan" : "record-warning", sourceRuns = matching.Select(r => r.Id) }), null, "host");
            return true;
        });
        if (pause) PauseAutonomy(context, "Current supervision policy paused after matching execution failures");
    }
}
