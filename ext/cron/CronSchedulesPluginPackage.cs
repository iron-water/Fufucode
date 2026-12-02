using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.CronSchedules;

public sealed class CronSchedulesPluginPackage : IPluginPackage
{
    public string Id => "automation.cron";
    public string Version => "1.0.0";

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var store = scope.Context.GetService<IScheduleStore>()
            ?? (string.IsNullOrWhiteSpace(scope.Context.DataRoot)
                ? null
                : new WorkbenchScheduleStore(scope.Context.DataRoot));
        if (store is not null)
        {
            scope.AddDataPanel(new PluginDataPanel(
                Id,
                "cron-schedules",
                "定时任务",
                () => BuildSnapshot(store, scope.Context.DataRoot)));
        }
        return Task.CompletedTask;
    }

    private static PluginDataPanelSnapshot BuildSnapshot(IScheduleStore store, string? dataRoot)
    {
        store.Reload();
        var reloadAction = new PluginPanelAction(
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
            var errorMetrics = new List<PluginPanelMetric>
            {
                new("状态", "读取失败"),
                new("错误信息", error),
            };
            if (!string.IsNullOrWhiteSpace(dataRoot))
                errorMetrics.Add(new("文件路径", Path.Combine(dataRoot, "scheduled-tasks.json")));

            return new PluginDataPanelSnapshot("定时任务", errorMetrics, [error], [reloadAction]);
        }

        var tasks = store.Tasks;
        var pending = tasks.Count(t => string.Equals(t.State, "pending", StringComparison.OrdinalIgnoreCase));
        var ready = tasks.Count(t => string.Equals(t.State, "ready", StringComparison.OrdinalIgnoreCase));
        var failed = tasks.Count(t => string.Equals(t.State, "failed", StringComparison.OrdinalIgnoreCase));

        var metrics = new List<PluginPanelMetric>
        {
            new("任务数", tasks.Count.ToString(CultureInfo.InvariantCulture)),
            new("待执行", pending.ToString(CultureInfo.InvariantCulture)),
            new("待确认", ready.ToString(CultureInfo.InvariantCulture)),
            new("失败", failed.ToString(CultureInfo.InvariantCulture)),
        };
        if (!string.IsNullOrWhiteSpace(dataRoot))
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

        return new PluginDataPanelSnapshot("定时任务", metrics, rows, [reloadAction]);
    }
}
