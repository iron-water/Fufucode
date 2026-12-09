using System;
using System.Linq;
using Avalonia.Interactivity;
using Fufucode.App.Views;

namespace Fufucode.App;

public partial class MainWindow
{
    private SessionIsland? _island;

    private void BuildSessionIsland() => (_island ??= new SessionIsland(this, IslandHost, IslandOverlay, IslandOverlayHost,
        CaptionBrandFallback, id => _actions.GetCommand(id), IslandState)).Build();

    private void RefreshIsland() => _island?.Refresh();

    private void IslandScrim_Click(object? sender, RoutedEventArgs e) => _island?.Collapse();

    /// <summary>会话岛的内容：普通会话取状态栏；Graph 页换成项目地图的运行状态。</summary>
    private SessionIslandState IslandState()
    {
        var vm = _vm;
        var running = vm?.StatusBar.IsRunning == true;
        var activity = vm?.StatusBar.ActivityText ?? "空闲";
        var named = vm?.Sidebar.CurrentName;
        var title = string.IsNullOrWhiteSpace(named) ? "新会话" : named!;
        var outcome = vm?.StatusBar.OutcomeText;
        var failed = outcome?.Contains("失败") == true;
        var model = vm?.StatusBar.ModelText;
        var usage = vm?.StatusBar.UsageText;
        var hasQueue = vm?.StatusBar.HasQueue == true;
        if (vm?.IsGraphPage == true && !Graph.GraphEntryPending && Graph.Workspace is { } graph)
        {
            var snapshot = graph.Model.Snapshot;
            title = snapshot.Title;
            activity = graph.Model.ProjectStatus;
            running = snapshot.Runs.Any(run => run.Status is "Running" or "Queued" or "Stopping");
            model = "Graph / " + activity;
            failed = snapshot.Runs.Any(run => run.Status == "Unknown");
            usage = null;
            hasQueue = false;
        }
        if (vm?.IsGraphPage == true && Graph.GraphEntryPending)
        {
            title = "新建图";
            activity = "待选择项目";
            running = failed = hasQueue = false;
            model = usage = null;
        }
        return new(title, activity, running, failed, model, usage, hasQueue, vm?.StatusBar.QueueText, outcome,
            vm?.Sidebar.ProjectName, Commands.BranchLabel.Replace("Git：", ""), Appearance.TurnStarted, vm?.CurrentBackendId, vm?.CurrentBackendName);
    }
}
