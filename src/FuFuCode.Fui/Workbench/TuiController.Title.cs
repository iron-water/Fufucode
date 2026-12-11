using System.Diagnostics;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string DefaultTitleModelChoice = "__default__";
    private const string ManualTitleModelChoice = "__manual__";
    private const int MaxConsecutiveAutoTitleFailures = 2;

    private readonly HashSet<string> _autoTitleAttemptedSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _completedTurnsSinceAutoTitle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _autoTitleFailures = new(StringComparer.Ordinal);
    private Task<(string SessionId, string? Title, bool Succeeded, bool Canceled)>? _autoTitleTask;
    private string? _autoTitleRunningSessionId;
    private CancellationTokenSource? _autoTitleCts;
    private bool _pendingAutoTitle;

    private void CancelAutoTitle(string? onlyForSessionId = null)
    {
        if (onlyForSessionId is not null &&
            !string.Equals(_autoTitleRunningSessionId, onlyForSessionId, StringComparison.Ordinal))
            return;
        try { _autoTitleCts?.Cancel(); } catch (ObjectDisposedException) { }
        _autoTitleCts?.Dispose();
        _autoTitleCts = null;
        _autoTitleTask = null;
        _autoTitleRunningSessionId = null;
    }

    private void MaybeStartAutoTitle(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome != FuiTurnOutcome.Completed) return;
        var mode = _settings.AutoTitleMode;
        if (mode is "off" or "semi") return;
        if (_active is not IFuiSessionTitleSession titleSession) return;

        var sessionId = _active.Id;
        var syncSession = _active as IFuiSessionSyncSession;
        var isEveryTurn = string.Equals(mode, "every", StringComparison.OrdinalIgnoreCase);
        var hasTitle = !string.IsNullOrWhiteSpace(titleSession.SessionTitle);

        if (isEveryTurn)
        {
            if (syncSession is { IsNameUserSet: true }) return;
            var interval = Math.Clamp(_settings.AutoTitleInterval, 1, 20);
            if (hasTitle)
            {
                var turns = _completedTurnsSinceAutoTitle.GetValueOrDefault(sessionId) + 1;
                _completedTurnsSinceAutoTitle[sessionId] = turns;
                if (turns < interval) return;
            }
        }
        else
        {
            // 混合模式（默认）：首轮回复后自动起名一次，随后交由人工维护。
            if (hasTitle) return;
            if (_autoTitleAttemptedSessions.Contains(sessionId)) return;
            if (syncSession is not null && !syncSession.CanAutoTitle()) return;
            if (_autoTitleFailures.GetValueOrDefault(sessionId) >= MaxConsecutiveAutoTitleFailures) return;
        }

        if (_autoTitleTask is { IsCompleted: false })
        {
            if (!string.Equals(_autoTitleRunningSessionId, sessionId, StringComparison.Ordinal))
                _pendingAutoTitle = true;
            return;
        }

        var recentLimit = isEveryTurn ? Math.Clamp(_settings.AutoTitleInterval, 3, 6) : 1;
        if (!TryBuildTitleContext(includeRecentTurns: isEveryTurn, recentTurnLimit: recentLimit,
                out var userText, out var assistantText))
            return;

        StartAutoTitleTask(titleSession, syncSession, sessionId, userText, assistantText);
    }

    private void StartAutoTitleTask(
        IFuiSessionTitleSession titleSession,
        IFuiSessionSyncSession? syncSession,
        string sessionId,
        string userText,
        string assistantText)
    {
        _pendingAutoTitle = false;
        var preferredModel = string.IsNullOrWhiteSpace(_settings.TitleModel) ? null : _settings.TitleModel;
        _autoTitleCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _autoTitleCts = cts;
        _autoTitleRunningSessionId = sessionId;
        var ct = cts.Token;

        _autoTitleTask = Task.Run(async () =>
        {
            try
            {
                var generated = await titleSession.GenerateAutoTitleAsync(userText, assistantText, preferredModel, ct)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(generated)) return (sessionId, (string?)null, false, false);
                ct.ThrowIfCancellationRequested();
                // 若在模型生成标题期间用户已经手动重命名，则绝不覆盖用户的标题。
                if (syncSession is { IsNameUserSet: true }) return (sessionId, (string?)null, false, true);
                await titleSession.RenameSessionAsync(generated, ct).ConfigureAwait(false);
                syncSession?.MarkAutoTitleAttempted();
                return (sessionId, generated, true, false);
            }
            catch (OperationCanceledException)
            {
                return (sessionId, (string?)null, false, true);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("FUI auto-title failed for session {0}: {1}", sessionId, ex.GetBaseException().Message);
                // Auto-naming is strictly best-effort and must never fail or disrupt the chat session.
                return (sessionId, (string?)null, false, false);
            }
            finally
            {
                _wake?.Invoke();
            }
        }, CancellationToken.None);
    }

    private void HandleBareRename(bool fromMouse)
    {
        if (_active is not IFuiWorkbenchSession && _active is not IFuiSessionTitleSession)
        {
            Error("当前会话不支持重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再重命名会话。");
            return;
        }

        switch (_settings.AutoTitleMode)
        {
            case "off":
                BeginRenameEdit();
                return;
            case "semi" when !fromMouse:
                TriggerManualAiRename();
                return;
            default:
                OpenRenameMenu();
                return;
        }
    }

    private void OpenRenameMenu()
    {
        if (_active is not IFuiWorkbenchSession && _active is not IFuiSessionTitleSession)
        {
            Error("当前会话不支持重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再重命名会话。");
            return;
        }
        var current = string.IsNullOrWhiteSpace(CurrentSessionTitle) ? "（未命名）" : CurrentSessionTitle;
        var modeLabel = FuiSettingCatalog.AutoTitleModeLabel(_settings.AutoTitleMode, _settings.AutoTitleInterval);
        var manualChoice = new FuiChoice("manual", "✎ 手动输入会话标题",
            $"当前标题：{current}\n手动重命名后会锁定标题，不会被自动命名覆盖。");
        var aiChoice = new FuiChoice("ai", "✦ 让 AI 总结当前对话并重命名",
            $"当前命名模式：{modeLabel}\n根据当前对话上下文由 AI 总结简洁标题并更新标签栏，同时解除手动锁定（快捷命令：/rename auto）。");
        FuiChoice[] choices = string.Equals(_settings.AutoTitleMode, "semi", StringComparison.Ordinal)
            ? [aiChoice, manualChoice]
            : [manualChoice, aiChoice];
        OpenPicker("rename-mode", "重命名会话", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择方式 · Enter 执行 · 也可直接 /rename <标题> 或 /rename auto · Esc 取消"));
    }

    private void TriggerManualAiRename()
    {
        if (_active is not IFuiSessionTitleSession titleSession)
        {
            Error("当前会话不支持 AI 总结重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再执行 AI 总结重命名。");
            return;
        }
        if (!TryBuildTitleContext(includeRecentTurns: true, recentTurnLimit: 4, out var userText, out var assistantText))
        {
            Error("当前会话暂无可总结的对话内容。");
            return;
        }
        CancelAutoTitle(_active.Id);
        var preferredModel = string.IsNullOrWhiteSpace(_settings.TitleModel) ? null : _settings.TitleModel;
        Begin("rename-ai", async ct =>
        {
            var generated = await titleSession.GenerateAutoTitleAsync(userText, assistantText, preferredModel, ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(generated))
                return new Result(Error: "AI 未能生成有效标题，请稍后重试或使用 /rename <标题> 手动命名。");
            await titleSession.RenameSessionByAiAsync(generated, unlockUserSet: true, ct).ConfigureAwait(false);
            return new Result(Action: new($"✦ AI 已总结并重命名会话：{generated}"));
        }, cancellable: true);
    }

    private bool TryBuildTitleContext(bool includeRecentTurns, int recentTurnLimit,
        out string userContext, out string assistantContext)
    {
        if (!includeRecentTurns)
        {
            var firstUser = _lines.FirstOrDefault(line => line.Kind == "user" && !string.IsNullOrWhiteSpace(line.Text));
            var firstAssistant = _lines.FirstOrDefault(line => line.Kind == "assistant" && !string.IsNullOrWhiteSpace(line.Text));
            if (firstUser is null || firstAssistant is null)
            {
                userContext = "";
                assistantContext = "";
                return false;
            }
            userContext = firstUser.Text;
            assistantContext = firstAssistant.Text;
            return true;
        }

        var users = _lines.Where(line => line.Kind == "user" && !string.IsNullOrWhiteSpace(line.Text))
            .Select(line => line.Text.Trim())
            .ToList();
        var assistants = _lines.Where(line => line.Kind == "assistant" && !string.IsNullOrWhiteSpace(line.Text))
            .Select(line => line.Text.Trim())
            .ToList();
        if (users.Count == 0)
        {
            userContext = "";
            assistantContext = "";
            return false;
        }

        // Combine opening intent + recent user prompts so multi-turn drift across X turns is captured cleanly.
        var recentCount = Math.Max(1, recentTurnLimit);
        var selectedUsers = new List<string>(recentCount + 1);
        selectedUsers.Add(ClipSnippet(users[0], 300));
        var tailStart = Math.Max(1, users.Count - recentCount);
        for (var i = tailStart; i < users.Count; i++)
            selectedUsers.Add(ClipSnippet(users[i], 300));
        userContext = string.Join("\n---\n", selectedUsers);
        assistantContext = assistants.Count > 0 ? ClipSnippet(assistants[^1], 600) : "";
        return true;
    }

    private static string ClipSnippet(string text, int maxChars)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxChars ? trimmed : trimmed[..maxChars];
    }

    private void ObserveAutoTitle()
    {
        if (_autoTitleTask is not { IsCompleted: true } done) return;
        _autoTitleTask = null;
        _autoTitleRunningSessionId = null;
        var cts = _autoTitleCts;
        _autoTitleCts = null;
        cts?.Dispose();
        try
        {
            var (sessionId, title, succeeded, canceled) = done.GetAwaiter().GetResult();
            if (succeeded && !string.IsNullOrWhiteSpace(title))
            {
                _autoTitleAttemptedSessions.Add(sessionId);
                _completedTurnsSinceAutoTitle[sessionId] = 0;
                _autoTitleFailures.Remove(sessionId);
                Dirty = true;
            }
            else if (!canceled)
            {
                _autoTitleFailures[sessionId] = _autoTitleFailures.GetValueOrDefault(sessionId) + 1;
            }
        }
        catch
        {
        }

        PumpPendingAutoTitle();
    }

    private void PumpPendingAutoTitle()
    {
        if (_autoTitleTask is { IsCompleted: false }) return;
        if (_pendingAutoTitle)
        {
            _pendingAutoTitle = false;
            MaybeStartAutoTitle(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, null));
            if (_autoTitleTask is { IsCompleted: false }) return;
        }
        if (_tabs.Count <= 1) return;

        var foregroundIndex = _activeTabIndex;
        var pendingIndex = -1;
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (i != foregroundIndex && _tabs[i].PendingAutoTitle)
            {
                pendingIndex = i;
                break;
            }
        }
        if (pendingIndex < 0) return;

        SaveActiveTab(saveDraft: false);
        _drainingBackgroundTab = true;
        try
        {
            _activeTabIndex = pendingIndex;
            LoadTab(_tabs[pendingIndex], loadDraft: false);
            _pendingAutoTitle = false;
            MaybeStartAutoTitle(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, null));
            SaveActiveTab(saveDraft: false);
        }
        finally
        {
            _drainingBackgroundTab = false;
            _activeTabIndex = foregroundIndex;
            LoadTab(_tabs[foregroundIndex], loadDraft: false);
        }
    }

    private void OpenTitleModel(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length > 0)
        {
            if (arg.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("main", StringComparison.OrdinalIgnoreCase))
            {
                ApplyTitleModel("");
                return;
            }
            ApplyTitleModel(arg);
            return;
        }

        if (_active is IFuiWorkbenchSession backend)
        {
            Begin("title-model", async ct =>
            {
                IReadOnlyList<FuiChoice> models;
                try { models = await backend.ChoicesAsync("model", ct); }
                catch { models = []; }
                var list = new List<FuiChoice>(models.Count + 2)
                {
                    new(DefaultTitleModelChoice,
                        "跟随主对话模型" + (string.IsNullOrWhiteSpace(_settings.TitleModel) ? " · 当前" : ""),
                        "默认使用当前会话的主模型自动命名"),
                    new(ManualTitleModelChoice,
                        "✎ 手动输入模型 ID…",
                        "直接输入自定义模型 ID（如 group/deepseek-flash）")
                };
                foreach (var model in models)
                {
                    var isCurrent = string.Equals(model.Value, _settings.TitleModel, StringComparison.OrdinalIgnoreCase);
                    list.Add(model with
                    {
                        Label = isCurrent ? model.Label + " · 当前命名模型" : model.Label
                    });
                }
                if (!string.IsNullOrWhiteSpace(_settings.TitleModel) &&
                    !models.Any(m => m.Value.Equals(_settings.TitleModel, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Insert(1, new(_settings.TitleModel, _settings.TitleModel + " · 当前命名模型", "手动指定的命名模型"));
                }
                return new Result(Choices: list, Title: "会话命名模型");
            }, cancellable: true);
            return;
        }

        var choices = new List<FuiChoice>
        {
            new(DefaultTitleModelChoice,
                "跟随主对话模型" + (string.IsNullOrWhiteSpace(_settings.TitleModel) ? " · 当前" : ""),
                "默认使用当前会话的主模型自动命名"),
            new(ManualTitleModelChoice,
                "✎ 手动输入模型 ID…",
                "直接输入自定义模型 ID")
        };
        if (!string.IsNullOrWhiteSpace(_settings.TitleModel))
            choices.Add(new(_settings.TitleModel, _settings.TitleModel + " · 当前命名模型", "已指定的命名模型"));
        OpenPicker("title-model", "会话命名模型", choices, options: new(PreserveOrder: true));
    }

    private void ApplyTitleModel(string modelId)
    {
        if (modelId == ManualTitleModelChoice)
        {
            if (FuiSettingCatalog.Find("title-model") is { } def)
                BeginSettingEdit(def, "");
            return;
        }
        var normalized = modelId == DefaultTitleModelChoice ? "" : modelId.Trim();
        var next = _settings with { TitleModel = normalized };
        var label = string.IsNullOrWhiteSpace(normalized) ? "跟随主对话模型" : normalized;
        _autoTitleFailures.Clear();
        ApplySettings(next, $"会话命名模型：{label}");
    }
}
