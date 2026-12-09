using System.ComponentModel;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.App.ViewModels;

namespace Fufucode.App.Views;

/// <summary>会话 → 内核时间线：代（换代 / 退回上一代）与工作区检查点（还原到此）。新的在上。</summary>
public sealed class KernelTimelineView : UserControl
{
    private KernelTimelineViewModel? _model;
    private readonly StackPanel _body = new() { Spacing = 0 };

    public KernelTimelineView()
    {
        Content = new ScrollViewer { Content = _body };
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as KernelTimelineViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Render();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Render();

    private void Render()
    {
        _body.Children.Clear();
        if (_model is not { } model) return;
        if (model.Status is { Length: > 0 } status)
            _body.Children.Add(SettingsLayout.Note(status, warning: model.StatusIsError));
        if (model.Timeline is not { } timeline) return;

        var reload = Button("换代", "kernel-reload", model.ReloadAsync);
        var rollback = Button("退回上一代", "kernel-rollback", model.RollbackAsync);
        rollback.IsEnabled = !model.IsBusy && timeline.Generations.Count > 1;
        _body.Children.Add(SettingsLayout.GroupHeader("代", first: true));
        var generations = timeline.Generations.Reverse().Select(g => (Control)SettingsLayout.Row(
            $"第 {g.Generation} 代" + (g.Generation == timeline.CurrentGeneration ? " · 当前" : ""),
            string.Join(" · ", new[] { KernelTimelineViewModel.ReasonLabel(g.Reason), g.Model, $"#{g.Sequence}" }
                .Where(part => !string.IsNullOrEmpty(part))),
            null)).ToList();
        generations.Insert(0, SettingsLayout.Row($"当前第 {timeline.CurrentGeneration} 代", null,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { rollback, reload } }));
        _body.Children.Add(SettingsLayout.Group(generations.ToArray()));

        _body.Children.Add(SettingsLayout.GroupHeader("工作区检查点"));
        if (!timeline.CheckpointsAvailable)
            _body.Children.Add(SettingsLayout.Note(timeline.UnavailableReason ?? "工作区检查点不可用。", warning: true));
        if (timeline.Checkpoints.Count == 0) return;
        _body.Children.Add(SettingsLayout.Group(timeline.Checkpoints.Reverse().Select(checkpoint =>
        {
            var restore = Button("还原到此", $"kernel-restore-{checkpoint.Sequence}", () => model.RestoreAsync(checkpoint));
            restore.IsEnabled = !model.IsBusy && timeline.CheckpointsAvailable;
            var title = KernelTimelineViewModel.KindLabel(checkpoint.Kind) +
                (checkpoint.ToolName is { Length: > 0 } tool ? " · " + tool : "");
            return (Control)SettingsLayout.Row(title,
                $"#{checkpoint.Sequence} · 第 {checkpoint.Generation} 代 · {KernelTimelineViewModel.ShortId(checkpoint.Id)}", restore);
        }).ToArray()));

        Button Button(string text, string automationId, System.Func<System.Threading.Tasks.Task> run)
        {
            var button = new Button { Content = text, IsEnabled = !model.IsBusy };
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += (_, _) => _ = run();
            return button;
        }
    }
}
