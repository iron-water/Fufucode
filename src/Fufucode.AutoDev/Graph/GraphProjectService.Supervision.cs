using Fufucode.App.Abstractions.Graph;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    /// <summary>Objective anomaly evidence only. Never decides technical progress from error counts or self-reported success.</summary>
    private void InspectRepeatedFailure(ProjectContext context, string ticketId)
    {
        var (recent, options) = context.Authority.Atomic((c, tx) =>
            (GraphAuthority.ReadTicketRuns(c, tx, ticketId).OrderByDescending(r => r.StartedUtc).ToArray(), Options(context, c, tx)));
        if (recent.Length == 0 || recent[0].Status is not (GraphRunState.Failed or GraphRunState.Interrupted)) return;
        var (level, action, threshold) = EffectiveFailureGate(options);
        if (action == GraphFailureAction.Ignore) return;
        var matching = recent.TakeWhile(run => options.Gates.FailureMatch switch
        {
            GraphFailureMatch.FailedOrInterrupted => run.Status is GraphRunState.Failed or GraphRunState.Interrupted,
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
