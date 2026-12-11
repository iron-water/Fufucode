using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App.Views;

/// <summary>通知投递：系统通知渠道、提示条焦点与辅助页可见性。</summary>
internal sealed class NotificationDeliveryModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal NotificationDeliveryViewModel ViewModel { get; set; } = null!;
    private readonly HashSet<string> _windowsNoticeKeys = new(StringComparer.Ordinal);
    private readonly Queue<string> _windowsNoticeOrder = new();
    private readonly HashSet<string> _windowsFallbackKeys = new(StringComparer.Ordinal);
    private bool _notificationDeliveryRefreshing;
    internal NotificationDeliveryViewModel NotificationDeliveryForTesting => ViewModel;
    internal Func<NotificationItemViewModel, Task<WindowsToastResult>>? WindowsNoticeDeliveryForTesting { get; set; }

    internal void InitializeNotificationDelivery()
    {
        var root = Program.SelfTestMode ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata") : _shell.Options.CreateAppDataLayout().Root;
        // “始终允许”规则跟随同一个数据根：自测/审阅构建不会读写用户的真实规则。
        Integration.ApprovalPolicy.Configure(root);
        if (!Program.SelfTestMode) Infrastructure.WindowsToastService.EnsureProtocolRegistration();
        ViewModel = new(new NotificationDeliveryPreferencesStore(root));
        ViewModel.Changed += RefreshNotificationChannel;
        _shell.SettingsPage.AttachNotificationDelivery(ViewModel);
        _shell.Notifications.Items.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null) foreach (NotificationItemViewModel item in e.OldItems) item.PropertyChanged -= OnNotificationReadChanged;
            if (e.NewItems is not null) foreach (NotificationItemViewModel item in e.NewItems) item.PropertyChanged += OnNotificationReadChanged;
            RefreshNotificationChannel();
        };
        foreach (var dock in _shell.FloatingDock.AllDockHosts()) dock.BadgeText = NotificationBadge;
        RefreshNotificationChannel();
    }

    private void OnNotificationReadChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(NotificationItemViewModel.IsRead)) RefreshNotificationChannel(); }
    private string? NotificationBadge(string id) => id == "notifications" && ViewModel?.DeliversToPage == true &&
        _shell.Notifications.UnreadCount > 0 ? _shell.Notifications.UnreadCount.ToString() : null;

    internal void SeedNotificationMigration()
    {
        if (ViewModel is null || _shell.LayoutContext is null || _shell.DockLayout.NotificationMigrationApplied) return;
        _shell.DockLayout.NotificationMigrationApplied = true;
        if (ViewModel.LegacyPosition is not { } position || _shell.DockLayout.Find("notifications") is not null ||
            _shell.DockLayout.FindFloating("notifications") is not null) return;
        var previousSelection = _shell.DockLayout.Selected[DockZone.Right];
        var previousHidden = _shell.DockLayout.Hidden[DockZone.Right];
        _shell.DockLayout.Open("notifications", DockZone.Right);
        var state = _shell.DockLayout.FloatPage("notifications")!;
        _shell.DockLayout.Selected[DockZone.Right] = previousSelection;
        _shell.DockLayout.Hidden[DockZone.Right] = previousHidden;
        state.Width = position.Width; state.Height = position.Height;
        state.X = position.X; state.Y = position.Y; state.Hidden = true;
    }

    internal void RefreshNotificationChannel()
    {
        if (ViewModel is null || _shell.Notifications is null || _shell.IsClosed || _notificationDeliveryRefreshing) return;
        _notificationDeliveryRefreshing = true;
        try
        {
            _shell.SetNotificationPromptVisible(_shell.Notifications.HasPrompt && (ViewModel.DeliversToToast ||
                (ViewModel.DeliversToWindows && _shell.Notifications.LatestPrompt is { } latest && _windowsFallbackKeys.Contains(latest.Key))));
            Avalonia.Automation.AutomationProperties.SetHelpText(_shell.CaptionNotifications, "切换 Chat / Graph");
            _shell.NotificationsView.ShowChannelPrompt(ViewModel.DeliversToPage
                ? _shell.Notifications.Items.FirstOrDefault(item => item.IsProactive && !item.IsRead && (!item.IsApproval || item.RequiresAction)) : null);
            foreach (var dock in _shell.FloatingDock.AllDockHosts()) { dock.BadgeText = NotificationBadge; dock.RefreshBadges(); }
            if (ViewModel.DeliversToWindows && _shell.Notifications.LatestPrompt is { } notice &&
                _windowsNoticeKeys.Add(notice.Key))
            {
                _windowsNoticeOrder.Enqueue(notice.Key);
                while (_windowsNoticeOrder.Count > 256)
                { var expired = _windowsNoticeOrder.Dequeue(); _windowsNoticeKeys.Remove(expired); _windowsFallbackKeys.Remove(expired); }
                _ = DeliverWindowsNoticeAsync(notice);
            }
        }
        finally { _notificationDeliveryRefreshing = false; }
    }

    /// <summary>
    /// 系统通知上的三个按钮：允许 / 始终允许 / 拒绝。
    /// 按钮以协议激活回本应用，链接携带请求 Id、会话与决定；只有仍挂起的同一请求会被应答。
    /// </summary>
    internal IReadOnlyList<WindowsToastAction> WindowsActionsFor(NotificationItemViewModel notice)
    {
        if (!notice.IsToolApproval) return [];
        var project = _shell.Host?.ProjectPath;
        // mock/自测会话没有真实 Guid：生成不了可回跳的链接就不放按钮，避免点了没有反应。
        var allow = Integration.ApprovalLink.TryCreate(notice.RequestId, notice.SessionId, Integration.ApprovalDecision.Allow, project);
        var always = Integration.ApprovalLink.TryCreate(notice.RequestId, notice.SessionId, Integration.ApprovalDecision.AlwaysAllow, project);
        var deny = Integration.ApprovalLink.TryCreate(notice.RequestId, notice.SessionId, Integration.ApprovalDecision.Deny, project);
        if (allow is null || deny is null) return [];
        var request = _shell.DialogHost?.PendingRequestFor(notice.RequestId!) ?? _shell.SideDialogHost?.PendingRequestFor(notice.RequestId!);
        if (request is not null && ApprovalPolicy.RequiresSecurityConfirmation(request))
            return [new("允许", allow), new("拒绝", deny)];
        return always is null ? [] : [new("允许", allow), new("始终允许", always), new("拒绝", deny)];
    }

    /// <summary>
    /// 系统通知正文：工具审批要带上被批准的原始命令，否则“允许/始终允许”是盲签。
    /// 正文过长时截断，完整内容仍在会话页内的审批弹窗里。
    /// </summary>
    private string ForwardableMessage(NotificationItemViewModel notice)
    {
        if (!notice.IsToolApproval || _shell.DialogHost is null) return notice.Message;
        var request = (_shell.DialogHost.PendingRequestFor(notice.RequestId!) ?? _shell.SideDialogHost?.PendingRequestFor(notice.RequestId!));
        if (request is not { } pending) return notice.Message;
        var detail = ApprovalPolicy.DetailOf(pending);
        if (string.IsNullOrWhiteSpace(detail)) return notice.Message;
        const int limit = 240;
        var text = detail.Length > limit ? detail[..limit] + "…" : detail;
        return notice.Message + "\n" + text;
    }

    private async Task DeliverWindowsNoticeAsync(NotificationItemViewModel notice)
    {
        WindowsToastResult result;
        try
        {
            result = WindowsNoticeDeliveryForTesting is { } test ? await test(notice) : Program.SelfTestMode
                ? new WindowsToastResult(false, "自测不投递系统通知，已回退应用内提醒")
                : await WindowsToastService.SendAsync(notice.Key, notice.Title, ForwardableMessage(notice),
                    _shell.Host is null ? null : Integration.SessionDeepLink.Create(notice.SessionId, _shell.Host.ProjectPath),
                    WindowsActionsFor(notice));
        }
        catch (Exception error) { result = new(false, "系统通知未送达，已回退应用内提示：" + error.GetBaseException().Message); }
        if (_shell.IsClosed || !_windowsNoticeKeys.Contains(notice.Key)) return;
        if (notice.Key == _shell.Notifications.LatestPrompt?.Key) ViewModel.WindowsDeliveryStatus = result.Status;
        if (!result.Delivered) _windowsFallbackKeys.Add(notice.Key);
        RefreshNotificationChannel();
    }

    internal void SynchronizeAuxiliaryPageVisibility()
    {
        if (_shell.Notifications is null) return;
        _shell.Notifications.IsOpen = _shell.NotificationsView.IsEffectivelyVisible;
    }

    internal void RefreshNotificationFocus()
    { if (!_shell.IsClosed) _shell.Notifications?.SetWindowFocused(_shell.Window.IsActive || _shell.FloatingDock.Windows.Values.Any(host => host.Window.IsActive)); }
}
