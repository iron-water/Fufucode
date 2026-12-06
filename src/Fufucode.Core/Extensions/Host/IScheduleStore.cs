using System;
using System.Collections.Generic;

namespace Fufucode.Core.Extensions;

/// <summary>
/// 用户定时任务契约（automation.cron 扩展发布存储服务）。
/// </summary>
public sealed record ScheduledTaskItem(
    string Id,
    string? SessionId,
    DateTimeOffset DueAt,
    string Prompt,
    bool AutoRun,
    string State = "pending",
    string? Error = null);

/// <summary>
/// 用户定时任务存储统一接口。
/// </summary>
public interface IScheduleStore
{
    IReadOnlyList<ScheduledTaskItem> Tasks { get; }
    string? LoadError { get; }
    void Reload();
    void Save(IReadOnlyList<ScheduledTaskItem> tasks);
    bool TryClaim(string id, string state);
    void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit);
    void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit);
}
