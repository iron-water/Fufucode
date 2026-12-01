namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private const string DefaultTitleModelChoice = "__default__";
    private const string ManualTitleModelChoice = "__manual__";
    private string? _autoTitleAttemptedSessionId;
    private Task<(string SessionId, string? Title)>? _autoTitleTask;
    private CancellationTokenSource? _autoTitleCts;

    private void CancelAutoTitle()
    {
        try { _autoTitleCts?.Cancel(); } catch (ObjectDisposedException) { }
        _autoTitleCts?.Dispose();
        _autoTitleCts = null;
        _autoTitleTask = null;
    }

    private void MaybeStartAutoTitle(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome != FuiTurnOutcome.Completed) return;
        if (!_settings.AutoTitle) return;
        if (!string.IsNullOrWhiteSpace(CurrentSessionTitle)) return;
        if (_autoTitleAttemptedSessionId == _active.Id) return;
        if (_active is IFuiSessionSyncSession syncCheck && !syncCheck.CanAutoTitle()) return;
        if (_autoTitleTask is { IsCompleted: false }) return;
        if (_active is not IFuiSessionTitleSession titleSession) return;

        var firstUser = _lines.FirstOrDefault(line => line.Kind == "user" && !string.IsNullOrWhiteSpace(line.Text));
        var firstAssistant = _lines.FirstOrDefault(line => line.Kind == "assistant" && !string.IsNullOrWhiteSpace(line.Text));
        if (firstUser is null || firstAssistant is null) return;

        var sessionId = _active.Id;
        var preferredModel = string.IsNullOrWhiteSpace(_settings.TitleModel) ? null : _settings.TitleModel;
        _autoTitleAttemptedSessionId = sessionId;
        (_active as IFuiSessionSyncSession)?.MarkAutoTitleAttempted();
        _autoTitleCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        _autoTitleCts = cts;
        var ct = cts.Token;
        var userText = firstUser.Text;
        var assistantText = firstAssistant.Text;

        _autoTitleTask = Task.Run(async () =>
        {
            try
            {
                var generated = await titleSession.GenerateAutoTitleAsync(userText, assistantText, preferredModel, ct)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(generated)) return (sessionId, (string?)null);
                ct.ThrowIfCancellationRequested();
                await titleSession.RenameSessionAsync(generated, ct).ConfigureAwait(false);
                return (sessionId, generated);
            }
            catch
            {
                // Auto-naming is strictly best-effort and must never fail or disrupt the chat session.
                return (sessionId, (string?)null);
            }
        }, CancellationToken.None);
    }

    private void ObserveAutoTitle()
    {
        if (_autoTitleTask is not { IsCompleted: true } done) return;
        _autoTitleTask = null;
        var cts = _autoTitleCts;
        _autoTitleCts = null;
        cts?.Dispose();
        try
        {
            var (sessionId, title) = done.GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(title) && sessionId == _active.Id)
                Dirty = true;
        }
        catch
        {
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
        ApplySettings(next, $"会话命名模型：{label}");
    }
}
