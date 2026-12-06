using System;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Fufucode.App.Integration;
using Fufucode.Core.Automation;
using Fufucode.AutoDev.Graph;

namespace Fufucode.App;

public partial class MainWindow
{
    private void InitializeGraphDevelopment(GraphProjectRuntime runtime)
    {
        var service = runtime.Service;
        var projectPath = service.ReadSnapshot().ProjectPath;
        var validationPolicy = Task.Run(() => GraphProjectRuntime.LoadRepositoryValidationPolicyOrStrictAsync(projectPath))
            .GetAwaiter().GetResult();
        runtime.AttachHost(
            permission => AuthorizeGraphValidationAsync(permission),
            validationPolicy: validationPolicy,
            publicationGate: permission => service.ReadOptions().AutoPublish && (permission.TargetReference is "refs/heads/main" or "refs/heads/master")
                ? Task.FromResult(true)
                : ApproveGraphDevelopmentAsync("批准发布到用户主分支", JsonSerializer.Serialize(permission)),
            enableCoordinator: true,
            allowPublication: true,
            attachRecoveryProbe: true);
        Closed += (_, _) => runtime.StopCoordinator();
    }

    private Task<bool> AuthorizeGraphValidationAsync(ManagedValidationPermission permission)
    {
        static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
        var command = Quote(permission.Executable) + " " + string.Join(" ", System.Linq.Enumerable.Select(permission.Arguments, Quote));
        var policy = new Fufucode.Core.Security.SecurityPolicyStore(GraphLayout.Root).Current;
        var decision = Fufucode.Core.Security.SecurityPolicyEvaluator.EvaluateCommand(command, policy);
        return decision.Action switch
        {
            Fufucode.Core.Security.SecurityAction.Allow => Task.FromResult(true),
            Fufucode.Core.Security.SecurityAction.Deny => Task.FromResult(false),
            _ => ApproveGraphDevelopmentAsync("批准受保护的验证命令", JsonSerializer.Serialize(permission))
        };
    }

    private async Task<bool> ApproveGraphDevelopmentAsync(string title, string fullRequest)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => ApproveGraphDevelopmentAsync(title, fullRequest));
        if (_closed || !IsVisible) return false;
        var approve = new Button { Content = "批准此次操作" };
        var reject = new Button { Content = "拒绝", IsCancel = true };
        var dialog = new Window
        {
            Title = title, Width = 760, Height = 600, MinWidth = 480, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16),
                Children =
                {
                    new TextBox { Text = fullRequest, IsReadOnly = true, AcceptsReturn = true,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
                        HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0),
                        Children = { reject, approve } }
                }
            }
        };
        Grid.SetRow(((Grid)dialog.Content).Children[1], 1);
        approve.Click += (_, _) => dialog.Close(true);
        reject.Click += (_, _) => dialog.Close(false);
        // Closing either owner or dialog never counts as approval; failure to show also denies.
        EventHandler ownerClosed = (_, _) => dialog.Close(false);
        Closed += ownerClosed;
        try { return await dialog.ShowDialog<bool>(this); }
        catch (InvalidOperationException) { return false; }
        finally { Closed -= ownerClosed; }
    }
}
