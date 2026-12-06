using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Extensions;

namespace Fufucode.Extensions.CronSchedules;

/// <summary>定时任务扩展：发布任务存储服务（宿主的调度器与界面经服务表取用）并贡献状态面板。</summary>
public sealed class CronSchedulesExtension : IExtension
{
    public IReadOnlyList<Type> Provides => [typeof(IScheduleStore)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var dataRoot = scope.Context.DataRoot;
        var store = new WorkbenchScheduleStore(dataRoot);
        scope.Provide<IScheduleStore>(store);
        scope.AddPanel(new ExtensionPanel("cron-schedules", "定时任务", () => BuildSnapshot(store, dataRoot)));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot(IScheduleStore store, string dataRoot)
    {
        store.Reload();
        var reloadAction = new ExtensionPanelAction(
            "reload",
            "重新读取",
            _ =>
            {
                store.Reload();
                return ValueTask.FromResult(store.LoadError is null
                    ? $"已读取 {store.Tasks.Count} 条任务"
                    : $"读取失败：{store.LoadError}");
            });

        if (store.LoadError is { } error)
        {
            var errorMetrics = new List<ExtensionPanelMetric>
            {
                new("状态", "读取失败"),
                new("错误信息", error),
            };
            errorMetrics.Add(new("文件路径", Path.Combine(dataRoot, "scheduled-tasks.json")));

            return new ExtensionPanelSnapshot("定时任务", errorMetrics, [error], [reloadAction]);
        }

        var tasks = store.Tasks;
        var pending = tasks.Count(t => string.Equals(t.State, "pending", StringComparison.OrdinalIgnoreCase));
        var ready = tasks.Count(t => string.Equals(t.State, "ready", StringComparison.OrdinalIgnoreCase));
        var failed = tasks.Count(t => string.Equals(t.State, "failed", StringComparison.OrdinalIgnoreCase));

        var metrics = new List<ExtensionPanelMetric>
        {
            new("任务数", tasks.Count.ToString(CultureInfo.InvariantCulture)),
            new("待执行", pending.ToString(CultureInfo.InvariantCulture)),
            new("待确认", ready.ToString(CultureInfo.InvariantCulture)),
            new("失败", failed.ToString(CultureInfo.InvariantCulture)),
        };
        metrics.Add(new("文件路径", Path.Combine(dataRoot, "scheduled-tasks.json")));

        var rows = tasks
            .OrderBy(t => t.DueAt)
            .Select(t =>
            {
                var mode = t.AutoRun ? "自动" : "确认";
                var prompt = t.Prompt.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (prompt.Length > 60) prompt = prompt[..60] + "…";
                var errSuffix = string.IsNullOrWhiteSpace(t.Error) ? string.Empty : $" | {t.Error}";
                return $"{t.DueAt.LocalDateTime:yyyy-MM-dd HH:mm} | {t.State} | {mode} | {prompt}{errSuffix}";
            })
            .ToArray();

        return new ExtensionPanelSnapshot("定时任务", metrics, rows, [reloadAction]);
    }
}
