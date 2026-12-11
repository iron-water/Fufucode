using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Controls;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App.Views;

/// <summary>侧栏会话的重命名 / 置顶 / 归档命令与会话列表刷新。</summary>
internal sealed class SessionManagementCommands(IMainWindowShell shell) : ISessionManagement
{
    private readonly IMainWindowShell _shell = shell;

    private readonly RelayCommandHost _renameSession = new();
    private readonly RelayCommandHost _pinSession = new();
    private readonly RelayCommandHost _archiveSession = new();
    private SessionItemViewModel? _managedSession;

    ICommand? ISessionManagement.Rename => _renameSession.Command;
    ICommand? ISessionManagement.TogglePin => _pinSession.Command;
    ICommand? ISessionManagement.Archive => _archiveSession.Command;

    internal void InitializeSessionManagement()
    {
        _renameSession.Execute = async _ => await RenameManagedSessionAsync();
        _pinSession.Execute = _ => ToggleManagedPin();
        _archiveSession.Execute = async _ =>
        {
            try { await ArchiveManagedSessionAsync(); }
            catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification("归档失败：" + error.Message); }
        };
        _renameSession.CanExecute = CanManageSession;
        _pinSession.CanExecute = CanManageSession;
        _archiveSession.CanExecute = CanManageSession;
        if (_shell.ViewModel?.Sidebar is { } sidebar)
        {
            sidebar.AttachSessionManagement(this);
            sidebar.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(SidebarViewModel.SelectedSession)) return;
                _managedSession = sidebar.SelectedSession;
                _renameSession.RaiseCanExecuteChanged();
                _pinSession.RaiseCanExecuteChanged();
                _archiveSession.RaiseCanExecuteChanged();
            };
        }
    }

    /// <summary>会话管理页当前指向的会话；未选中时不提供操作。</summary>
    private SessionItemViewModel? ManagedSession
    {
        get
        {
            _managedSession = _shell.ViewModel?.Sidebar.SelectedSession;
            return _managedSession;
        }
    }

    private bool CanManageSession() => _shell.Host is not null && ManagedSession?.Id is { Length: > 0 };

    bool ISessionManagement.IsPinned(string? sessionId) =>
        _shell.Host is not null && sessionId is { Length: > 0 } &&
        SessionPresentation.Load(_shell.Host.Manager.Metadata, sessionId).Pinned;

    private void ToggleManagedPin()
    {
        if (_shell.Host is null || ManagedSession?.Id is not { } id) return;
        var current = SessionPresentation.Load(_shell.Host.Manager.Metadata, id);
        SessionPresentation.Save(_shell.Host.Manager.Metadata, id, current with { Pinned = !current.Pinned });
        NotifySessionChanged();
    }

    internal async Task RenameManagedSessionAsync()
    {
        if (_shell.Host is null || ManagedSession?.Id is not { } id) return;
        var session = _shell.Host.Sessions.FirstOrDefault(s => s.Id == id);
        if (session is null) return;
        var box = new TextBox { Text = session.Name ?? "", MinWidth = 280, MaxLength = 120 };
        var save = new Button { Content = "保存", Classes = { "accent" }, IsDefault = true, MinWidth = 88 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 88 };
        var dialog = Views.AppDialog.Create("重命名会话", 460);
        var body = new StackPanel
        {
            Spacing = 14,
            Children = { Views.AppDialog.Field("会话名称", box, "名称会显示在侧栏与会话页中。") },
        };
        var root = new Grid { RowDefinitions = new("Auto,Auto,Auto") };
        root.Children.Add(Views.AppDialog.Header("Icon.Edit", "重命名会话",
            "给这个会话一个容易识别的名字。"));
        var content = Views.AppDialog.Body(Views.AppDialog.Card(body));
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        var footer = Views.AppDialog.Footer(cancel, save);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        dialog.Content = root;
        dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        cancel.Click += (_, _) => dialog.Close();
        void Commit()
        {
            var name = (box.Text ?? "").Trim();
            dialog.Close();
            if (name.Length > 0) _ = RenameAndRefreshAsync(name, id);
        }
        save.Click += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            e.Handled = true;
            Commit();
        };
        await FuFuCode.App.Views.SkinDialog.ShowAsync(dialog, _shell.Window);
    }

    private async Task RenameAndRefreshAsync(string name, string id)
    {
        try
        {
            if (_shell.Host is null) return;
            if (id != _shell.Host.Current.Session.Id) await _shell.SwitchSessionAsync(id);
            await _shell.Host.RenameCurrentAsync(name);
            // 用户亲手改的名字是最高准则：自动取名永远不再覆盖它。
            SessionPresentation.Save(_shell.Host.Manager.Metadata, id,
                SessionPresentation.Load(_shell.Host.Manager.Metadata, id) with { NameUserSet = true, NameAutoAttempted = true });
            NotifySessionChanged();
        }
        catch (Exception error) { _shell.ViewModel?.Timeline.AddNotification("重命名失败：" + error.Message); }
    }

    private async Task ArchiveManagedSessionAsync()
    {
        if (_shell.Host is null || ManagedSession?.Id is not { } id) return;
        var current = SessionPresentation.Load(_shell.Host.Manager.Metadata, id);
        SessionPresentation.Save(_shell.Host.Manager.Metadata, id, current with { Archived = true });
        if (id == _shell.Host.Current.Session.Id)
        {
            var archivedProjects = ProjectArchive.LoadSet(_shell.Host.Manager.Metadata);
            var next = _shell.Host.Sessions.FirstOrDefault(s => s.Id != id &&
                !SessionArchive.IsArchived(_shell.Host.Manager.Metadata, s, archivedProjects));
            if (next is null) await _shell.SwitchSessionAsync(null); else await _shell.SwitchSessionAsync(next.Id);
        }
        _shell.ArchivePage?.Refresh();
        NotifySessionChanged();
    }

    /// <summary>会话元数据变化后刷新本窗口，并通知同进程其它窗口刷新。</summary>
    internal void NotifySessionChanged()
    {
        RefreshSessionList();
        Integration.SessionChangeBus.Publish(_shell.Window);
    }

    internal void RefreshSessionList()
    {
        if (_shell.Host is null || _shell.ViewModel is null) return;
        _shell.ViewModel.Sidebar.UpdateSessions(MainWindow.BuildSessionItems(_shell.Host), _shell.Host.Current.Session.Id, _shell.Host.Current.Session.Name ?? "");
        _shell.ViewModel.Sidebar.AttachSessionManagement(this);
        _shell.RenderOverview();
    }

    /// <summary>极简命令宿主：让会话管理页的按钮按需启用。</summary>
    private sealed class RelayCommandHost
    {
        private Func<bool> _canExecute = () => true;
        private Action<object?>? _execute;
        private readonly SimpleCommand _command;
        public RelayCommandHost() => _command = new SimpleCommand(this);
        public event EventHandler? CanExecuteChanged;
        public Action<object?>? Execute { get => _execute; set { _execute = value; RaiseCanExecuteChanged(); } }
        public Func<bool> CanExecute { get => _canExecute; set { _canExecute = value ?? (() => true); RaiseCanExecuteChanged(); } }
        public ICommand Command => _command;
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

        private sealed class SimpleCommand : ICommand
        {
            private readonly RelayCommandHost _owner;
            public SimpleCommand(RelayCommandHost owner) { _owner = owner; _owner.CanExecuteChanged += (_, _) => CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
            public event EventHandler? CanExecuteChanged;
            public bool CanExecute(object? parameter) => _owner._canExecute() && _owner._execute is not null;
            public void Execute(object? parameter) => _owner._execute?.Invoke(parameter);
        }
    }
}
