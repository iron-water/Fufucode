using System;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Hosting;

namespace Fufucode.App.Views;

/// <summary>分叉会话：从某条消息分叉，或分叉到新的 Git worktree。</summary>
internal sealed class SessionFork(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal async Task ForkIntoWorktreeAsync()
    {
        if (_shell.IdleReal() is { } reason) throw new InvalidOperationException(reason);
        var host = _shell.Host!;
        _shell.Switching = true;
        _shell.Actions.RefreshCapabilities();
        try
        {
            await host.Current.RefreshHistoryAsync();
            var cursor = host.Current.History.Cursor ?? throw new InvalidOperationException("会话尚无分叉点。");
            var fork = await host.Current.Remote.ForkAsync(cursor);
            var destination = fork.Session.ProjectPath;
            var id = fork.Session.Id;
            new MainWindow(_shell.Options with { ProjectPath = destination, SessionId = id }).Show();
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"工作区分叉失败：{error.Message}", error);
        }
        finally { _shell.Switching = false; _shell.Actions.RefreshCapabilities(); }
    }

    internal async Task ForkFromMessageAsync(TimelineEntryViewModel? source = null, bool retry = false, Views.ChatPage? origin = null)
    {
        var host = _shell.Host ?? throw new InvalidOperationException("Mock 没有持久 Pi entry，无法分叉");
        var side = _shell.SideChat.HasPage && ReferenceEquals(origin, _shell.SideChat.Page);
        var activeVm = side ? _shell.SideChat.Page.DataContext as MainViewModel : _shell.ViewModel;
        var session = side ? _shell.SideChat.Session : host.Current;
        if (session is null) throw new InvalidOperationException("会话已关闭");
        if (activeVm?.Input.IsTurnActive == true) throw new InvalidOperationException("请等待本轮完全结束后分叉");
        await session.RefreshHistoryAsync();
        var entries = session.History.Entries.Where(e => e.OnCurrentBranch && e.Message?.Role == "user").ToArray();
        var selected = -1;
        if (source is not null && activeVm is { } vm)
        {
            var before = vm.Timeline.Entries.TakeWhile(e => e != source).OfType<UserMessageViewModel>().ToList();
            var user = source as UserMessageViewModel ?? before.LastOrDefault();
            if (source is UserMessageViewModel) before.Add(user!);
            var index = before.Count - 1;
            if (user is not null && index >= 0 && index < entries.Length &&
                string.Join("\n", entries[index].Message!.Content.OfType<PiTextBlock>().Select(b => b.Text)) == user.Text) selected = index;
        }
        var picker = new ListBox { ItemsSource = entries.Select(e => string.Join("\n", e.Message!.Content.OfType<PiTextBlock>().Select(b => b.Text))).ToArray(), SelectedIndex = selected };
        var confirm = new Button { Content = retry ? "分叉并重试" : "从此请求分叉", IsEnabled = selected >= 0 };
        var cancel = new Button { Content = "取消", IsCancel = true };
        picker.SelectionChanged += (_, _) => confirm.IsEnabled = picker.SelectedIndex >= 0;
        var dialog = new Window { Title = retry ? "重试可能再次执行工具，请确认" : "选择真实 Pi 分叉点", Width = 620, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(20), RowSpacing = 12 };
        grid.Children.Add(picker);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, confirm } };
        Grid.SetRow(row, 1); grid.Children.Add(row); dialog.Content = grid;
        cancel.Click += (_, _) => dialog.Close(-1); confirm.Click += (_, _) => dialog.Close(picker.SelectedIndex);
        var response = await Fufucode.App.Views.SkinDialog.ShowAsync<int?>(dialog, _shell.Window);
        if (response is not { } choice || choice < 0 || choice >= entries.Length) return;
        var result = side ? await host.ForkSessionAsync(session, entries[choice].Id) : await host.ForkAsync(entries[choice].Id);
        if (side)
        {
            var previousSide = _shell.SideChat.Session;
            if (activeVm is not null) { activeVm.WorkspacePanel.Dispose(); activeVm.Sidebar.Dispose(); }
            _shell.SideChat.Session = result.Session; _shell.SideChat.AttachSideSession(result.Session);
            (_shell.SideChat.Page.DataContext as MainViewModel)!.Input.DraftText = host.Manager.Metadata.GetDraft(result.Session.Session.Id) ?? "";
            if (previousSide is not null && !ReferenceEquals(previousSide, result.Session))
                await Integration.LiveSessionPool.ReleaseAsync(host.Manager, previousSide);
        }
        else await _shell.AttachRealSessionLoadedAsync();
        var nextVm = side ? _shell.SideChat.Page.DataContext as MainViewModel : _shell.ViewModel;
        if (retry && !string.IsNullOrWhiteSpace(nextVm?.Input.DraftText)) await nextVm.Input.SendCommand.ExecuteAsync(null);
    }
}
