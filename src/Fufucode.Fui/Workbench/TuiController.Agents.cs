namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private FuiAgentActivitySnapshot _agentActivity = FuiAgentActivitySnapshot.Empty;

    private void UpdateAgentActivity(FuiAgentActivitySnapshot snapshot)
    {
        _agentActivity = snapshot;
        if (_pickerAction == "jobs") _picker?.ReplaceChoices(FuiJobsWorkbench.Choices(snapshot, _backgroundCommands));
        Dirty = true;
    }

    private void ResetAgentActivity() => _agentActivity = FuiAgentActivitySnapshot.Empty;

    private string AgentStatusSummary => FuiAgentActivityRoster.RunningSummary(_agentActivity);
}
