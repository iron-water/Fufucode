using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.App.Integration;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Views;

/// <summary>定时任务：到点检查与定时任务管理对话框。</summary>
internal sealed class ScheduleCenter(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal IScheduleStore? ActiveScheduleStore => _shell.ExtensionHostState?.ScheduleStore;
    private bool _checkingSchedules;

    internal async void CheckSchedules(object? sender, EventArgs e)
    {
        if (_checkingSchedules || _shell.IsClosed || _shell.Switching || _shell.ViewModel is null || _shell.ViewModel.Input.IsTurnActive || _shell.ActiveScheduledId is not null || _shell.Customization is null) return;
        var schedules = ActiveScheduleStore;
        if (schedules is null) return;
        _checkingSchedules = true;
        try
        {
            schedules.Reload();
            foreach (var task in schedules.Tasks.Where(t => t.State == "pending" && t.DueAt <= DateTimeOffset.UtcNow && t.SessionId == _shell.CurrentSessionId).ToArray())
            {
                // AutoRun 任务统一由 FumoHost 的 HostScheduleRunner 常驻派发（H5），避免与桌面端双份触发。
                if (task.AutoRun) continue;
                if (!schedules.TryClaim(task.Id, "ready")) continue;
                _shell.ViewModel.Timeline.AddNotification("计划任务已到期，等待确认：" + task.Prompt);
            }
        }
        catch (Exception error) { _shell.ViewModel.Timeline.AddNotification("计划任务读取失败：" + error.Message); _shell.Appearance.StatusTimer.Tick -= CheckSchedules; }
        finally { _checkingSchedules = false; }
    }

    internal Task ShowSchedulesAsync()
    {
        var schedules = ActiveScheduleStore;
        if (schedules is null)
        {
            _shell.ViewModel?.Timeline.AddNotification("未启用定时任务扩展：请在扩展管理中启用“定时任务”。");
            return Task.CompletedTask;
        }
        schedules.Reload();
        var panel = new StackPanel { Spacing = 12 };
        var date = new DatePicker { SelectedDate = DateTimeOffset.Now };
        var time = new TimePicker { SelectedTime = DateTime.Now.AddMinutes(10).TimeOfDay };
        var prompt = new TextBox { AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, PlaceholderText = "任务内容", MinHeight = 80 };
        var automatic = new CheckBox { Content = "到期时自动提交（应用须运行，会话须空闲）" };
        var add = new Button { Content = "创建计划任务" };
        add.Click += (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(prompt.Text) || date.SelectedDate is null || time.SelectedTime is null) throw new InvalidOperationException("请填写日期、时间和任务内容");
                var due = new DateTimeOffset(date.SelectedDate.Value.Date + time.SelectedTime.Value, DateTimeOffset.Now.Offset);
                if (due <= DateTimeOffset.Now) throw new InvalidOperationException("请选择未来时间");
                var task = new ScheduledTaskItem(Guid.NewGuid().ToString("N"), _shell.CurrentSessionId, due, prompt.Text, automatic.IsChecked == true);
                schedules.Mutate(tasks => [..tasks, task]); prompt.Text = ""; _shell.ViewModel?.Timeline.AddNotification("计划任务已保存：" + due.ToString("g"));
            }
            catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification(error.Message); }
        };
        panel.Children.Add(date); panel.Children.Add(time); panel.Children.Add(prompt); panel.Children.Add(automatic); panel.Children.Add(add);
        foreach (var task in schedules.Tasks.Where(t => t.SessionId == _shell.CurrentSessionId))
        {
            var row = new StackPanel { Spacing = 4 };
            row.Children.Add(new TextBlock { Text = $"{task.DueAt.LocalDateTime:g} · {task.State}\n{task.Prompt}\n{task.Error}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var remove = new Button { Content = "删除" }; remove.Click += (_, _) => { schedules.Mutate(tasks => tasks.Where(t => t.Id != task.Id).ToArray()); row.IsVisible = false; };
            controls.Children.Add(remove);
            if (task.State is "ready" or "failed" or "dispatching")
            {
                var run = new Button { Content = "编辑后确认发送" };
                run.Click += (_, _) => { if (_shell.ViewModel is not null) _shell.ViewModel.Input.ApplyExternalText(task.Prompt); schedules.Update(task.Id, t => t with { State = "draft" }); };
                controls.Children.Add(run);
            }
            row.Children.Add(controls); panel.Children.Add(row);
        }
        return _shell.Commands.ShowPanelAsync("计划任务（应用运行期间）", panel);
    }

    internal static IScheduleStore? ResolveScheduleStoreForTesting(string root) =>
        AppExtensionHost.TryGet(root)?.ScheduleStore;
}
