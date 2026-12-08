namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private FuiCompletionPopup? _completion;
    private string? _completionProject;
    private IReadOnlyList<string>? _completionPaths;
    private long _pendingCompletionRefresh;

    private bool CompletionKey(ConsoleKeyInfo key)
    {
        if (_completion is null || _picker is not null) return false;
        if (key.Key == ConsoleKey.Escape)
        {
            CloseCompletion();
            return true;
        }
        var mods = FuiKeyChord.Normalize(key.Modifiers);
        if (_completion.Kind == FuiCompletionKind.Slash)
        {
            var maxDetail = _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 0;
            if ((mods == ConsoleModifiers.Alt || mods == ConsoleModifiers.Shift) && key.Key == ConsoleKey.UpArrow)
            {
                _completion.ScrollDetail(-1, maxDetail);
                return true;
            }
            if ((mods == ConsoleModifiers.Alt || mods == ConsoleModifiers.Shift) && key.Key == ConsoleKey.DownArrow)
            {
                _completion.ScrollDetail(1, maxDetail);
                return true;
            }
            if ((mods == ConsoleModifiers.Alt || mods == ConsoleModifiers.Shift) && key.Key == ConsoleKey.PageUp)
            {
                _completion.ScrollDetail(-5, maxDetail);
                return true;
            }
            if ((mods == ConsoleModifiers.Alt || mods == ConsoleModifiers.Shift) && key.Key == ConsoleKey.PageDown)
            {
                _completion.ScrollDetail(5, maxDetail);
                return true;
            }
            if (mods == 0 && _completion.Items.Count <= 1 && key.Key == ConsoleKey.PageUp && maxDetail > 0)
            {
                _completion.ScrollDetail(-5, maxDetail);
                return true;
            }
            if (mods == 0 && _completion.Items.Count <= 1 && key.Key == ConsoleKey.PageDown && maxDetail > 0)
            {
                _completion.ScrollDetail(5, maxDetail);
                return true;
            }
        }
        if (key.Key == ConsoleKey.UpArrow && mods == 0) { _completion.Move(-1); return true; }
        if (key.Key == ConsoleKey.DownArrow && mods == 0) { _completion.Move(1); return true; }
        if (key.Key == ConsoleKey.PageUp && mods == 0) { _completion.Move(-5); return true; }
        if (key.Key == ConsoleKey.PageDown && mods == 0) { _completion.Move(5); return true; }
        if (key.Key == ConsoleKey.Tab && mods == 0)
        {
            AcceptCompletion(executeSlash: false);
            return true;
        }
        if (key.Key == ConsoleKey.Enter && mods == 0)
        {
            var typedCmd = _composer.Text.Length > 1 ? FuiCommands.Get(_composer.Text[1..]) : null;
            var exactSlash = _completion.Kind == FuiCompletionKind.Slash &&
                _completion.Current is { } cur &&
                (string.Equals(_composer.Text, "/" + cur.Value, StringComparison.OrdinalIgnoreCase) ||
                 (typedCmd is not null && string.Equals(typedCmd.Id, cur.Value, StringComparison.OrdinalIgnoreCase)));
            AcceptCompletion(executeSlash: exactSlash);
            return true;
        }
        if (key.Key == ConsoleKey.Enter && mods == ConsoleModifiers.Control &&
            _completion.Kind == FuiCompletionKind.Slash)
        {
            AcceptCompletion(executeSlash: true);
            return true;
        }
        if (key.Key == ConsoleKey.Spacebar && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            OpenWordCompletion(announceIfEmpty: true);
            return true;
        }
        if (key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Home or ConsoleKey.End)
            CloseCompletion();
        return false;
    }

    private void OpenWordCompletion(bool announceIfEmpty)
    {
        if (_picker is not null || _approvals.Count != 0 || _job is not null) return;
        var token = WordToken();
        var choices = WordChoices(token);
        CloseCompletion();
        if (choices.Count == 0)
        {
            if (announceIfEmpty) _status = "没有本地词补全候选";
            return;
        }
        _completion = new(FuiCompletionKind.Word, "词补全 · 本地", token.Start, token.End, token.Query, choices);
        Dirty = true;
    }

    private void RefreshCompletionAfterEdit()
    {
        if (_composer.Text.StartsWith('/') &&
            !_composer.Text.StartsWith("//", StringComparison.Ordinal) &&
            !_composer.Text.StartsWith("/skill:", StringComparison.Ordinal) &&
            !_composer.Text.Any(char.IsWhiteSpace))
        {
            RefreshSlashCompletion();
            return;
        }
        if (_completion is { Kind: FuiCompletionKind.Slash }) CloseCompletion();
        if (_completion is { Kind: FuiCompletionKind.Word } word)
        {
            var token = WordToken();
            if (token.Start != word.Start || token.Query.Length == 0)
            {
                CloseCompletion();
                if (_settings.EmojiAutocomplete == "auto") RefreshEmojiCompletion();
                return;
            }
            var choices = WordChoices(token);
            if (choices.Count == 0)
            {
                CloseCompletion();
                return;
            }
            _completion = new(FuiCompletionKind.Word, "词补全 · 本地", token.Start, token.End, token.Query, choices);
            return;
        }

        if (_completion is { Kind: FuiCompletionKind.Emoji })
            RefreshEmojiCompletion();
        else if (_settings.EmojiAutocomplete == "auto")
            RefreshEmojiCompletion();
    }

    private void RefreshSlashCompletion()
    {
        var text = _composer.Text;
        var query = text[1..];
        var previousSelected = _completion is { Kind: FuiCompletionKind.Slash } prev ? prev.Current?.Value : null;
        var previousDetailScroll = _completion is { Kind: FuiCompletionKind.Slash } prev2 ? prev2.DetailScroll : 0;
        var exactAliasTarget = query.Length > 0 ? FuiCommands.Get(query)?.Id : null;
        var matches = query.Length == 0
            ? FuiCommands.All.Select(FuiCommandDocs.BuildSlashChoice).ToArray()
            : FuiCommands.All
                .Where(command =>
                    command.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                    (exactAliasTarget is not null && string.Equals(command.Id, exactAliasTarget, StringComparison.OrdinalIgnoreCase)) ||
                    command.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    command.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(command =>
                    string.Equals(command.Id, query, StringComparison.OrdinalIgnoreCase) ? 0 :
                    command.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 :
                    exactAliasTarget is not null && string.Equals(command.Id, exactAliasTarget, StringComparison.OrdinalIgnoreCase) ? 2 :
                    command.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ? 3 : 4)
                .Select(FuiCommandDocs.BuildSlashChoice)
                .ToArray();
        if (matches.Length == 0)
        {
            if (_completion is { Kind: FuiCompletionKind.Slash }) CloseCompletion();
            return;
        }
        var popup = new FuiCompletionPopup(FuiCompletionKind.Slash, "命令 · Tab 补全", 0, text.Length,
            query, matches);
        popup.RestoreSelection(previousSelected, previousDetailScroll);
        _completion = popup;
        Dirty = true;
    }

    private void RefreshEmojiCompletion()
    {
        if (_settings.EmojiAutocomplete != "auto" ||
            !EmojiShortcodes.TryTrigger(_composer.Text, _composer.Cursor, out var start, out var end, out var query))
        {
            if (_completion is { Kind: FuiCompletionKind.Emoji }) CloseCompletion();
            return;
        }
        var choices = FuiCompletionCatalog.EmojiChoices(query);
        if (choices.Count == 0)
        {
            if (_completion is { Kind: FuiCompletionKind.Emoji }) CloseCompletion();
            return;
        }
        _completion = new(FuiCompletionKind.Emoji, "Emoji 短码 · 本地", start, end, query, choices);
        Dirty = true;
    }

    private CompletionToken WordToken() =>
        FuiCompletionCatalog.TryWordToken(_composer.Text, _composer.Cursor, out var token) ? token : default;

    private IReadOnlyList<FuiChoice> WordChoices(CompletionToken token)
    {
        if (_completionPaths is null || !string.Equals(_completionProject, _active.Project, StringComparison.Ordinal))
        {
            _completionProject = _active.Project;
            try { _completionPaths = Files().CompletionPaths(CancellationToken.None); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _completionPaths = [];
            }
        }
        return FuiCompletionCatalog.WordChoices(token, _lines.Select(line => line.Text),
            _composer.History, _completionPaths);
    }

    private void AcceptCompletion(bool executeSlash = false)
    {
        if (_completion?.Current is not { } choice) { CloseCompletion(); return; }
        var completion = _completion;
        CloseCompletion();
        PrepareComposerMutation();
        if (completion.Kind == FuiCompletionKind.Slash)
        {
            var command = FuiCommands.Get(choice.Value)
                ?? throw new InvalidOperationException("命令补全项不存在：" + choice.Value);
            _composer.Replace("/" + choice.Value + (command.NeedsText ? " " : ""));
            _status = $"已选择 /{choice.Value}";
            if (executeSlash && !command.NeedsText)
            {
                Submit();
                return;
            }
        }
        else
        {
            _composer.ReplaceRange(completion.Start, completion.End, choice.Value);
            _status = completion.Kind == FuiCompletionKind.Emoji
                ? $"已补全 {choice.Value}"
                : $"已补全 {TerminalText.Clip(choice.Value, 36, tail: true)}";
        }
        Dirty = true;
    }

    private void CloseCompletion()
    {
        _pendingCompletionRefresh = 0;
        if (_completion is null) return;
        _completion = null;
        Dirty = true;
    }

    private void ScheduleCompletionRefresh()
    {
        if (_settings.EmojiAutocomplete == "auto") _pendingCompletionRefresh = Environment.TickCount64 + 50;
    }

    private void RefreshPendingCompletion()
    {
        if (_pendingCompletionRefresh == 0 || Environment.TickCount64 < _pendingCompletionRefresh) return;
        _pendingCompletionRefresh = 0;
        if (_completion is null && _settings.EmojiAutocomplete == "auto") RefreshEmojiCompletion();
    }

    private void PrepareComposerMutation()
    {
        if (_job is not { } job || (job.Id != "send-files" && _mentionStart < 0)) return;
        job.Lifetime.Cancel();
        ClosePicker();
    }

    private FuiOverlay? CompletionOverlay() => _completion?.View;
}
