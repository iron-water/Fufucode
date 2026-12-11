using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core;

namespace FuFuCode.App.SelfTest;

/// <summary>Run on the headless dispatcher: global action, A8 snapshot, preference and reliable notification behavior.</summary>
public static class CrossGlobalSelfTest
{
    public static async Task RunAsync(Action<string> pass, Action<string> fail)
    {
        void Check(bool condition, string description)
        {
            if (condition) pass("W5-R3 跨区全局：" + description);
            else fail("W5-R3 跨区全局：" + description);
        }

        var actionRuns = 0;
        var gated = true;
        var registry = new AppActionRegistry();
        registry.Register(new("files", "打开文件", "工作视图", "Ctrl+P", "浏览当前项目文件",
            () => { actionRuns++; return Task.CompletedTask; }, () => gated ? "项目尚未就绪" : null));
        registry.Register(new("settings", "打开设置", "导航", "", "外观与运行偏好", () => Task.CompletedTask));
        using (var palette = new CommandPaletteViewModel(registry))
        {
            var closeCount = 0;
            palette.CloseRequested += () => closeCount++;
            palette.Open();
            Check(palette.Items.Count == 2 && palette.Items.Count(item => item.ShowGroupHeader) == 2,
                "可用动作分组，禁用动作仍保留说明");
            palette.SearchText = "Ctrl+P";
            Check(palette.Items.Count == 1 && palette.SelectedItem?.Id == "files" &&
                palette.SelectedItem.DisabledReason == "项目尚未就绪", "搜索匹配实际快捷键且可读禁用原因");
            await palette.ExecuteSelectedCommand.ExecuteAsync(null);
            Check(actionRuns == 0 && palette.IsOpen && palette.Feedback == "项目尚未就绪" &&
                !registry.GetCommand("files").CanExecute(null), "面板和共享按钮能力门一致，禁用动作不执行");
            gated = false;
            registry.RefreshCapabilities();
            await palette.ExecuteSelectedCommand.ExecuteAsync(null);
            Check(actionRuns == 1 && !palette.IsOpen && closeCount == 1, "Enter对应命令执行后关闭并请求焦点返回");
            await registry.GetCommand("files").ExecuteAsync(null);
            var result = await registry.ExecuteAsync("files");
            Check(actionRuns == 3 && result.Executed, "按钮、快捷键和面板共用注册执行路径");
            palette.Open();
            var first = palette.SelectedItem;
            palette.MoveSelection(-1);
            palette.MoveSelection(1);
            Check(ReferenceEquals(first, palette.SelectedItem), "上下选择可往返，选择对象与行对应");
            palette.SearchText = "no-match";
            Check(palette.HasNoMatches && palette.SelectedItem is null, "无匹配为空态，不伪执行");
        }

        using (var palette = new CommandPaletteViewModel(registry))
        {
            string? openedSession = null, openedSetting = null;
            palette.SessionSource = () =>
            [
                new CommandPaletteItemViewModel("session-a", "修复登录", "会话", "FUMO · 刚刚", "",
                    null, false, false, CommandPaletteItemKind.Session) { SearchText = "登录 login" },
            ];
            palette.SettingSource = () =>
            [
                new CommandPaletteItemViewModel("appearance", "外观", "设置", "基础类", "",
                    null, false, false, CommandPaletteItemKind.Setting) { SearchText = "主题 skin theme" },
            ];
            palette.SessionActivated += id => openedSession = id;
            palette.SettingActivated += id => openedSetting = id;
            palette.Open();
            Check(palette.Items.Count == 4 &&
                palette.Items.Count(item => item.Kind == CommandPaletteItemKind.Session) == 1 &&
                palette.Items.Count(item => item.Kind == CommandPaletteItemKind.Setting) == 1,
                "命令面板合并动作、会话与设置三组结果");
            palette.SearchText = "skin";
            Check(palette.Items.Count == 1 && palette.SelectedItem?.Kind == CommandPaletteItemKind.Setting &&
                palette.SelectedItem.Id == "appearance", "设置搜索词可跨语言命中");
            await palette.ExecuteSelectedCommand.ExecuteAsync(null);
            Check(openedSetting == "appearance" && !palette.IsOpen, "选中设置项后跳转并关闭面板");
            palette.Open();
            palette.SearchText = "修复";
            await palette.ExecuteSelectedCommand.ExecuteAsync(null);
            Check(openedSession == "session-a" && !palette.IsOpen, "选中会话后按会话 ID 激活并关闭面板");
        }

        var fixtureRoot = Path.Combine(Path.GetTempPath(), "fufucode-cross-global-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            var store = new NotificationPreferencesStore(Path.Combine(fixtureRoot, "notification-preferences.json"));
            var preferences = new NotificationPreferencesViewModel(store);
            preferences.SelectedCompletionPolicyIndex = 2;
            preferences.NotifyApprovals = false;
            var reloaded = new NotificationPreferencesViewModel(store);
            Check(reloaded.CompletionPolicy == CompletionNotificationPolicy.Always && !reloaded.NotifyApprovals &&
                preferences.SaveStatusText.Contains("已保存") && !preferences.HasSaveError, "偏好真实落盘后重建保持策略和审批开关");
            var blockedParent = Path.Combine(fixtureRoot, "blocked");
            File.WriteAllText(blockedParent, "fixture");
            var failedPreferences = new NotificationPreferencesViewModel(new NotificationPreferencesStore(
                Path.Combine(blockedParent, "preferences.json")));
            failedPreferences.SelectedCompletionPolicyIndex = 0;
            Check(failedPreferences.SelectedCompletionPolicyIndex == 1 && failedPreferences.HasSaveError &&
                failedPreferences.SaveStatusText.Contains("回退"), "偏好保存失败保留原值与失败说明");
        }
        finally { Directory.Delete(fixtureRoot, true); }

        var shortPaste = new string('a', 800);
        var longPaste = new string('b', ChatPage.MaxEmbeddedPasteChars + 1);
        var shortContext = ChatPage.PastedAttachmentContext(shortPaste, "C:/temp/short.txt");
        var longContext = ChatPage.PastedAttachmentContext(longPaste, "C:/temp/long.txt");
        Check(shortContext.Contains(shortPaste, StringComparison.Ordinal) && !shortContext.Contains("已截断"),
            "短于上限的粘贴完整内嵌，不标截断");
        Check(longContext.Contains("已截断") && longContext.Contains("C:/temp/long.txt") &&
            !longContext.Contains(longPaste, StringComparison.Ordinal),
            "超长粘贴截断并保留完整文件位置");

        var noticePreferences = new NotificationPreferencesViewModel();
        using (var center = new NotificationCenterViewModel(noticePreferences))
        {
            var session = new ScriptedChatSession();
            var generation = Guid.NewGuid();
            center.Attach("session-one", generation, session);
            center.BeginSubmission();
            session.Raise(new SessionEvent.ActivityChanged(SessionActivity.Idle));
            session.Raise(new SessionEvent.MessageFinished("m", new ChatMessage("m", MessageRole.Assistant,
                null, [], null, true), null));
            await center.FlushAsync();
            Check(center.Items.Count == 0, "Idle和最终文本不产生完成通知");
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, "private summary ignored"));
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            await center.FlushAsync();
            Check(center.Items.Count == 1 && center.Items[0].Kind == AppNotificationKind.Completed &&
                center.LatestPrompt is null, "可靠终态同run只提醒一次，焦点内默认局部反馈");
            var originalRow = center.Items[0];
            center.SetWindowFocused(false);
            center.BeginSubmission();
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            await center.FlushAsync();
            Check(center.Items.Count == 2 && center.LatestPrompt?.IsProactive == true, "失焦策略提供页内主动提示");
            center.SetWindowFocused(true);
            noticePreferences.SelectedCompletionPolicyIndex = 0;
            center.SetWindowFocused(false);
            center.BeginSubmission();
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Failed, "secret input is not retained"));
            session.Raise(new SessionEvent.SessionError(SessionErrorKind.ProcessExited, "detail", null));
            await center.FlushAsync();
            Check(center.Items.Count == 3 && center.Items[0].IsFailed && center.LatestPrompt is null &&
                !center.Items[0].Message.Contains("secret"), "不提醒策略保留失败标记，fault和失败终态不双发且不存敏感参数");
            center.BeginSubmission();
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Unknown, null));
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            center.BeginSubmission();
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Interrupted, null));
            await center.FlushAsync();
            Check(center.Items.Count == 3, "Unknown和Interrupted均不发成功通知");
            var rejected = center.BeginSubmission();
            center.CancelSubmission(rejected);
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            await center.FlushAsync();
            Check(center.Items.Count == 3, "拒绝的空闲提交不冒充已执行任务");
            using var payload = JsonDocument.Parse("{}");
            var request = new ExtensionUiRequest(generation, "approval-one", "confirm", payload.RootElement.Clone(),
                DateTimeOffset.Now, TimeSpan.FromMinutes(1));
            center.ObserveApproval(request);
            center.ObserveApproval(request);
            await center.FlushAsync();
            Check(center.PendingActionCount == 1 && center.Items.Count == 4 && center.Items[0].IsApproval,
                "待审批有独立类别、可操作标记并按请求去重");
            noticePreferences.NotifyApprovals = false;
            center.DismissPromptCommand.Execute(null);
            center.ObserveApproval(request with { Id = "approval-muted" });
            await center.FlushAsync();
            Check(center.PendingActionCount == 2 && center.LatestPrompt is null, "关闭审批主动提醒不隐藏待处理事项");
            center.ObserveApproval(request with { Generation = Guid.NewGuid(), Id = "stale-approval" });
            await center.FlushAsync();
            Check(center.Items.Count == 5, "旧连接审批不污染当前代次");
            var other = new ScriptedChatSession();
            center.Attach("session-two", Guid.NewGuid(), other);
            session.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            await center.FlushAsync();
            Check(center.Items.Count == 5 && center.PendingActionCount == 0, "切会话退订旧事件并撤下过期操作标记");
            string? routed = null;
            center.SessionRequested += id => routed = id;
            center.ActivateCommand.Execute(originalRow);
            Check(routed == "session-one" && originalRow.IsRead, "点击按通知所属会话路由，当前会话不会覆盖归属");
            noticePreferences.SelectedCompletionPolicyIndex = 2;
            center.SetWindowFocused(true);
            center.BeginSubmission();
            other.Raise(new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            await center.FlushAsync();
            Check(center.LatestPrompt?.SessionId == "session-two", "总是策略在焦点内仍可显示主动反馈");
            other.Raise(new SessionEvent.ConnectionChanged(SessionConnection.Faulted));
            other.Raise(new SessionEvent.SessionError(SessionErrorKind.ProcessExited, "process detail", null));
            await center.FlushAsync();
            Check(center.Items.Count == 7 && center.Items[0].IsFailed && center.Items[1].IsCompleted,
                "成功终态之后独立连接故障单独显示一次，保留原任务成功记录");

            center.SetFilterCommand.Execute("actionable");
            Check(center.FilteredItems.Count == center.Items.Count(item => item.IsFailed || item.RequiresAction) &&
                center.FilteredItems.All(item => item.IsFailed || item.RequiresAction),
                "失败与待处理过滤只保留可操作或失败通知");
            center.SetFilterCommand.Execute("unread");
            Check(center.FilteredItems.Count == center.Items.Count(item => !item.IsRead) &&
                !center.FilteredItems.Contains(originalRow), "未读过滤排除已读记录");
            center.SetFilterCommand.Execute("all");
            Check(center.FilteredItems.Count == center.Items.Count && center.IsAllFilter,
                "全部过滤恢复完整记录");
        }
    }
}
