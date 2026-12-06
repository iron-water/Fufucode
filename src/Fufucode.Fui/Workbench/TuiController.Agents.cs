using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private FuiAgentActivitySnapshot _agentActivity = FuiAgentActivitySnapshot.Empty;
    private Task<(bool ClosePickerOnSuccess, NativeSubagentControlResult Result)>? _subagentControlTask;

    private void UpdateAgentActivity(FuiAgentActivitySnapshot snapshot)
    {
        _agentActivity = snapshot;
        if (_pickerAction == "jobs") _picker?.ReplaceChoices(FuiJobsWorkbench.Choices(snapshot, _backgroundCommands));
        Dirty = true;
    }

    private void ResetAgentActivity()
    {
        _agentActivity = FuiAgentActivitySnapshot.Empty;
        _subagentControlTask = null;
    }

    private void SeedAgentActivityFromSession(ITuiSession session)
    {
        if (session is not IFuiSubagentControlSession control) return;
        IReadOnlyList<NativeSubagentJobSnapshot> jobs;
        try { jobs = control.ListSubagentJobs(); }
        catch { return; }
        if (jobs.Count == 0) return;
        var tracker = new FuiAgentActivityTracker();
        _agentActivity = tracker.Seed(jobs);
    }

    private string AgentStatusSummary => FuiAgentActivityRoster.RunningSummary(_agentActivity);

    private NativeSubagentJobSnapshot? ResolveSubagentControl(string jobId)
    {
        if (_active is not IFuiSubagentControlSession control) return null;
        try
        {
            return control.ListSubagentJobs()
                .FirstOrDefault(item => string.Equals(item.JobId, jobId, StringComparison.Ordinal));
        }
        catch { return null; }
    }

    private void TriggerSelectedJobResume()
    {
        if (_picker?.Current is not { } choice) return;
        if (choice.Value.StartsWith(FuiJobsWorkbench.BackgroundPrefix, StringComparison.Ordinal))
        {
            Error("后台 Shell 命令不支持子代理恢复。");
            return;
        }
        StartSubagentResume(choice.Value, prompt: null, closePickerOnSuccess: true);
    }

    private void TriggerSelectedJobStop()
    {
        if (_picker?.Current is not { } choice) return;
        if (choice.Value.StartsWith(FuiJobsWorkbench.BackgroundPrefix, StringComparison.Ordinal))
        {
            Error("后台 Shell 命令请使用 /stop 停止。");
            return;
        }
        StartSubagentStop(choice.Value, closePickerOnSuccess: false);
    }

    private void StartSubagentResume(string jobId, string? prompt, bool closePickerOnSuccess)
    {
        if (_active is not IFuiSubagentControlSession control)
        {
            Error("当前会话未提供子代理控制能力。");
            return;
        }
        if (_subagentControlTask is not null)
        {
            Error("已有子代理控制操作正在执行，请稍候。");
            return;
        }
        _status = "正在恢复子代理…";
        Dirty = true;
        _subagentControlTask = RunSubagentControlAsync(
            closePickerOnSuccess,
            () => control.ResumeSubagentAsync(jobId, prompt, token));
    }

    private void StartSubagentStop(string jobId, bool closePickerOnSuccess)
    {
        if (_active is not IFuiSubagentControlSession control)
        {
            Error("当前会话未提供子代理控制能力。");
            return;
        }
        if (_subagentControlTask is not null)
        {
            Error("已有子代理控制操作正在执行，请稍候。");
            return;
        }
        _status = "正在停止子代理…";
        Dirty = true;
        _subagentControlTask = RunSubagentControlAsync(
            closePickerOnSuccess,
            () => control.StopSubagentAsync(jobId, token));
    }

    private async Task<(bool ClosePickerOnSuccess, NativeSubagentControlResult Result)> RunSubagentControlAsync(
        bool closePickerOnSuccess,
        Func<Task<NativeSubagentControlResult>> operation)
    {
        try
        {
            var result = await operation();
            return (closePickerOnSuccess, result);
        }
        finally
        {
            _wake?.Invoke();
        }
    }

    private void ObserveSubagentControl()
    {
        if (_subagentControlTask is not { IsCompleted: true } finished) return;
        _subagentControlTask = null;
        try
        {
            var (closePickerOnSuccess, result) = finished.GetAwaiter().GetResult();
            if (result.Accepted)
            {
                if (closePickerOnSuccess && _pickerAction == "jobs")
                    ClosePicker();
                else if (_pickerAction == "jobs")
                    _picker?.ReplaceChoices(FuiJobsWorkbench.Choices(_agentActivity, _backgroundCommands));
                Info(result.Message);
                _status = TerminalText.SingleLine(result.Message);
            }
            else
            {
                Error(result.Message);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Error(ex.GetBaseException().Message);
        }
        Dirty = true;
    }
}
