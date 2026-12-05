namespace Fufucode.Fui;

internal static class FuiJobsWorkbench
{
    internal const string Title = "作业 · 只读";
    internal const string Footer = "只读 · ↑↓ 选择 · Enter 查看 · Esc 关闭";
    internal const string GroupPrefix = "job-group:";
    internal const string BackgroundPrefix = "job-bg:";

    internal static bool IsTitle(string title) =>
        string.Equals(title, Title, StringComparison.Ordinal);

    internal static bool IsGroupChoice(FuiChoice choice) =>
        choice.Value.StartsWith(GroupPrefix, StringComparison.Ordinal);

    internal static IReadOnlyList<FuiChoice> Choices(
        FuiAgentActivitySnapshot snapshot,
        IReadOnlyList<FuiBackgroundCommand>? backgroundCommands = null)
    {
        var bgCount = backgroundCommands?.Count ?? 0;
        if (snapshot.Jobs.Count == 0 && bgCount == 0) return [];
        var choices = new List<FuiChoice>();
        if (backgroundCommands is { Count: > 0 })
        {
            choices.Add(new FuiChoice(GroupPrefix + "bg", $"后台 Shell · {backgroundCommands.Count}"));
            foreach (var bg in backgroundCommands)
            {
                var cmd = TerminalText.SingleLine(bg.Command);
                var elapsed = Math.Max(0, (DateTimeOffset.UtcNow - bg.StartedAt).TotalSeconds);
                choices.Add(new FuiChoice(
                    BackgroundPrefix + bg.Id,
                    $"▸ 后台 · $ {cmd}",
                    $"运行中 {elapsed:0.0}s · ID {bg.Id}",
                    SearchText: $"{bg.Id}\n{bg.Command}"));
            }
        }
        AddGroup("running", "子代理运行中", snapshot.Jobs.Where(job => job.State == FuiAgentState.Running));
        AddGroup("failed", "子代理失败/截断", snapshot.Jobs.Where(job =>
            job.State is FuiAgentState.Failed or FuiAgentState.Truncated));
        AddGroup("settled", "子代理已完成/取消/未知", snapshot.Jobs.Where(job =>
            job.State is FuiAgentState.Completed or FuiAgentState.Cancelled or FuiAgentState.Unknown));
        return choices;

        void AddGroup(string key, string label, IEnumerable<FuiAgentJob> source)
        {
            var jobs = source.OrderBy(job => FuiAgentActivityRoster.StateOrder(job.State))
                .ThenByDescending(job => job.LastAt)
                .ThenBy(job => job.JobId, StringComparer.Ordinal)
                .ToArray();
            if (jobs.Length == 0) return;
            choices.Add(new FuiChoice(GroupPrefix + key, $"{label} · {jobs.Length}"));
            foreach (var job in jobs)
            {
                var agent = string.IsNullOrWhiteSpace(job.Agent) ? "未提供代理" : job.Agent;
                choices.Add(new FuiChoice(
                    job.JobId,
                    $"{FuiAgentActivityRoster.StateGlyph(job.State)} {FuiAgentActivityRoster.StateLabel(job.State)} · {agent} · {job.JobId}",
                    FuiAgentActivityRoster.JobSummary(snapshot, job),
                    SearchText: $"{job.JobId}\n{agent}\n{job.LastDetail}"));
            }
        }
    }

    internal static string Detail(FuiAgentActivitySnapshot snapshot, FuiAgentJob job) =>
        FuiAgentActivityRoster.Detail(snapshot, job) + "\n" +
        $"父作业 ID · {(string.IsNullOrWhiteSpace(job.ParentJobId) ? "未提供" : job.ParentJobId)}\n" +
        "取消/恢复 · 不可用（FUMO SubagentUpdated 没有控制事实源）";

    internal static string? Detail(
        FuiAgentActivitySnapshot snapshot,
        string choiceValue,
        IReadOnlyList<FuiBackgroundCommand>? backgroundCommands = null)
    {
        if (choiceValue.StartsWith(BackgroundPrefix, StringComparison.Ordinal))
        {
            var id = choiceValue[BackgroundPrefix.Length..];
            var bg = backgroundCommands?.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (bg is null) return null;
            var elapsed = Math.Max(0, (DateTimeOffset.UtcNow - bg.StartedAt).TotalSeconds);
            return $"后台 Shell 命令\nID · {bg.Id}\n命令 · $ {bg.Command}\n已运行 · {elapsed:0.0}s";
        }
        return snapshot.Find(choiceValue) is { } job ? Detail(snapshot, job) : null;
    }
}
