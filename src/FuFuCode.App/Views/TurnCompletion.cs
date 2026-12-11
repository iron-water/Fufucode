using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Views;

/// <summary>回合结束后的收尾：首轮自动命名会话、定时任务回合结算。</summary>
internal sealed class TurnCompletion(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal string? ActiveScheduledId { get; set; }
    internal async void OnCustomizedTurnSettled(MainViewModel vm)
    {
        if (_shell.IsClosed || !ReferenceEquals(_shell.ViewModel, vm)) return;
        if (ActiveScheduledId is { } id)
        {
            ActiveScheduledId = null;
            try { _shell.Schedules.ActiveScheduleStore?.Update(id, t => t with { State = vm.Session.LastOutcome?.ToString().ToLowerInvariant() ?? "unknown" }); }
            catch (Exception error) { vm.Timeline.AddNotification("计划任务终态保存失败：" + error.Message); }
        }
        if (_shell.Customization is null || !_shell.Customization.Current.AutoReadReplies || vm.Session.LastOutcome != SessionOutcome.Completed) return;
        // 门禁：服务只由已启用的语音朗读扩展提供，未启用时静默跳过。
        if (_shell.ActiveSpeech is not { } speech) return;
        try { await speech.SpeakAsync(Views.MessageActionsView.MessageText(vm.Timeline.Entries.OfType<AssistantMessageViewModel>().LastOrDefault())); }
        catch (Exception error) { vm.Timeline.AddNotification("朗读失败：" + error.Message); }
    }

    /// <summary>
    /// 首轮对话结束后的自动取名：
    /// 用户亲手改过名字则永不覆盖；只尝试一次；子代理不可用或失败时退回机械截取首条 prompt。
    /// </summary>
    internal async Task NameSessionAfterFirstTurnAsync(MainViewModel vm)
    {
        if (_shell.Host is null || _shell.IsClosed || !ReferenceEquals(_shell.ViewModel, vm)) return;
        var metadata = _shell.Host.Manager.Metadata;
        var id = _shell.Host.Current.Session.Id;
        var presentation = SessionPresentation.Load(metadata, id);
        if (presentation.NameUserSet || presentation.NameAutoAttempted) return;

        var first = SessionTitles.FirstUserText(_shell.Host.CurrentTranscript());
        if (string.IsNullOrWhiteSpace(first)) return;

        // 立刻记账：即使用户在取名期间改名，也不会被稍后的结果覆盖。
        SessionPresentation.Save(metadata, id, presentation with { NameAutoAttempted = true });
        var mode = _shell.Customization?.Current.SessionNaming ?? "subagent";

        string? name = null;
        if (mode == "subagent" && _shell.Host.Chat is FuFuCode.Core.Hosting.RemoteChatSession { Backend: BackendId.NativeCSharp } remoteChat)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var reply = await remoteChat.GenerateTitleAsync(first, string.Empty, null, cts.Token);
                name = SessionTitles.SanitizeGenerated(reply);
            }
            catch (OperationCanceledException) { name = null; }
            catch (Exception) { name = null; }
        }
        else if (mode == "subagent" && _shell.Host.Chat is FuFuCode.Core.Backend.NativeCSharpChatSession { Subagents: { } subagents })
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var reply = await subagents.RunUtilityAsync(SessionTitles.NamingPrompt(first), cts.Token);
                name = SessionTitles.SanitizeGenerated(reply);
            }
            catch (OperationCanceledException) { name = null; }
            catch (Exception) { name = null; }
        }

        name ??= SessionTitles.Mechanical(first);
        // 取名期间用户已改名/归档/切换：放弃自动结果。
        var latest = SessionPresentation.Load(metadata, id);
        if (latest.NameUserSet || latest.Archived || _shell.Host.Current.Session.Id != id || _shell.IsClosed) return;

        try
        {
            await _shell.Host.RenameCurrentAsync(name);
            SessionPresentation.Save(metadata, id, SessionPresentation.Load(metadata, id) with { NameAutoAttempted = true });
            _shell.Sessions.RefreshSessionList();
        }
        catch (Exception error)
        {
            // 取名只是显示优化，失败不打扰用户；下一次回合不会再重试。
            _ = error;
        }
    }
}
