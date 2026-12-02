namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private string _browseFilter = "";
    private IReadOnlyList<FuiChoice>? _moveBaseChoices;
    private void Commands() => OpenPicker("commands", "命令", FuiCommands.All.Select(FuiCommands.Choice).ToArray());

    private void OpenPicker(string id, string title, IReadOnlyList<FuiChoice> choices, string query = "",
        FuiPickerOptions? options = null, string? selectedValue = null)
    {
        if (id is "attach" or "preview" or "diff") { query = _browseFilter; _browseFilter = ""; }
        CloseCompletion();
        _pickerAction = id;
        _moveBaseChoices = id == "move" ? choices : null;
        _picker = new(title, choices, query, currentTreeSession: id == "tree" ? _active.Id : null, options);
        if (id == "move" && !string.IsNullOrWhiteSpace(query)) RefreshMovePickerChoices();
        if (!string.IsNullOrWhiteSpace(selectedValue))
        {
            var idx = -1;
            for (var i = 0; i < choices.Count; i++)
            {
                if (string.Equals(choices[i].Value, selectedValue, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (idx >= 0) _picker.SelectIndex(idx);
        }
        Dirty = true;
    }

    private void ClosePicker()
    {
        _picker = null; _pickerAction = null; _browseFilter = ""; _mentionStart = -1;
        _moveBaseChoices = null;
        _outlineGeneration = -1;
        _pendingLargePasteToken = null;
        CloseCompletion();
    }

    private FuiOverlay? Overlay()
    {
        if (_approvals.Count != 0) return null;
        if (_picker is not null) return _picker.View;
        if (CompletionOverlay() is { } completion) return completion;
        return null;
    }

    private bool WorkbenchKey(ConsoleKeyInfo key, int pageSize)
    {
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (_picker is null && key.Key == ConsoleKey.Tab &&
            FuiKeyChord.Normalize(key.Modifiers) == ConsoleModifiers.Shift)
        {
            CyclePermissionMode();
            return true;
        }
        if (_picker is not null)
        {
            if (key.Key == ConsoleKey.Escape || ctrl && key.Key == ConsoleKey.C) { ClosePicker(); return true; }
            if (_pickerAction == "transcript" && key.Key == ConsoleKey.Tab)
            {
                CycleTranscriptFilter(key.Modifiers.HasFlag(ConsoleModifiers.Shift));
                return true;
            }
            if (_pickerAction == "capabilities" && key.Key == ConsoleKey.Tab)
            {
                CycleCapabilityFilter(!key.Modifiers.HasFlag(ConsoleModifiers.Shift));
                return true;
            }
            if (_pickerAction == "outline" && key.Key == ConsoleKey.F5)
            {
                RefreshOutline(force: true);
                return true;
            }
            if (_pickerAction == "move" && key.Key == ConsoleKey.Tab && key.Modifiers == 0)
            {
                if (_picker.Current is { } current && FuiMoveDirectorySource.TryExtractDrillPath(current) is { Length: > 0 } dir)
                {
                    var sep = Path.DirectorySeparatorChar;
                    var nextQuery = dir.EndsWith(sep) ? dir : dir + sep;
                    _picker.SetQuery(nextQuery);
                    RefreshMovePickerChoices();
                }
                return true;
            }
            if (key.Key == ConsoleKey.Enter && (key.Modifiers == 0 || key.Modifiers == ConsoleModifiers.Control))
            {
                AcceptPickerCurrent();
            }
            else if (_pickerAction is "settings" or "status-segments" or "plugin-detail" &&
                     _picker.Current is { Control: not null } controlled &&
                     ((key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow &&
                       (_picker.View.Query.Length == 0 || key.Modifiers.HasFlag(ConsoleModifiers.Shift))) ||
                      (key.Key == ConsoleKey.Spacebar && _picker.View.Query.Length == 0 &&
                       controlled.Control.Kind is FuiChoiceControlKind.Toggle or FuiChoiceControlKind.Checkbox)))
            {
                var dir = key.Key == ConsoleKey.LeftArrow ? -1 : key.Key == ConsoleKey.RightArrow ? 1 : 0;
                AdjustSettingInline(controlled.Control.SettingKey ?? controlled.Value, dir,
                    coarse: key.Modifiers.HasFlag(ConsoleModifiers.Shift));
            }
            else
            {
                var beforeQuery = _pickerAction == "move" ? _picker.View.Query : null;
                _picker.Edit(key, Math.Max(1, pageSize));
                if (_pickerAction == "move" && _picker.View.Query != beforeQuery)
                    RefreshMovePickerChoices();
            }
            return true;
        }
        if (_job is { } job)
        {
            if ((key.Key == ConsoleKey.Escape || ctrl && key.Key == ConsoleKey.C) && job.Cancellable)
            { job.Lifetime.Cancel(); ClosePicker(); return true; }
            if (ctrl && key.Key == ConsoleKey.C && _busy) { Stop(); return true; }
            if (job.Id == "send-files" || _mentionStart >= 0)
            {
                // The user can still edit a pending @ mention or file submission. An edit supersedes
                // the read that was prepared against the old text/caret.
                var revision = _composer.Revision;
                var cursorBefore = _composer.Cursor;
                _composer.Edit(key);
                if (_composer.Revision != revision || _composer.Cursor != cursorBefore)
                {
                    job.Lifetime.Cancel();
                    ClosePicker();
                }
                return true;
            }
        }
        if (ctrl && key.Key == ConsoleKey.R)
        {
            if (_job is not null) return true;
            Run(FuiCommands.Get("history")!, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.Commands))
        {
            if (_job is not null) return true;
            Commands();
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.SearchTranscript))
        {
            if (_job is not null) return true;
            Run(FuiCommands.Get("find")!, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleTools))
        {
            if (_job is not null) return true;
            ToggleDetailedTools();
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CompactTools))
        {
            if (_job is not null) return true;
            ToggleCompactTools();
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleThinking))
        {
            if (_job is not null) return true;
            ToggleSetting("show-thinking");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.SwitchModel))
        {
            if (_job is not null) return true;
            if (FuiCommands.Get("model") is { } cmd && CanRun(cmd)) Run(cmd, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CycleThinking))
        {
            if (_job is not null) return true;
            if (FuiCommands.Get("thinking") is { } cmd && CanRun(cmd)) Run(cmd, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ResumeSession))
        {
            if (_job is not null) return true;
            if (FuiCommands.Get("resume") is { } cmd && CanRun(cmd)) Run(cmd, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.NewSession))
        {
            if (_job is not null) return true;
            if (FuiCommands.Get("new") is { } cmd && CanRun(cmd)) Run(cmd, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.MoveSession))
        {
            if (_job is not null) return true;
            if (FuiCommands.Get("move") is { } cmd && CanRun(cmd)) Run(cmd, "");
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.OpenSettings))
        {
            if (_job is not null) return true;
            OpenSettings();
            return true;
        }
        if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CyclePlanDock))
        {
            if (_job is not null) return true;
            ToggleSetting("plan-dock");
            return true;
        }
        if (!ctrl && key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.Key == ConsoleKey.V)
        {
            if (_job is not null) return true;
            Run(FuiCommands.Get("paste-image")!, "");
            return true;
        }
        if (!ctrl && !key.Modifiers.HasFlag(ConsoleModifiers.Shift) &&
            key.Modifiers.HasFlag(ConsoleModifiers.Alt) && key.Key == ConsoleKey.UpArrow)
        {
            if (_job is not null || _busyPrompt is not null) return true;
            TryDequeueLastBusyPrompt();
            return true;
        }
        if (key.Key != ConsoleKey.Tab || key.Modifiers != 0 || _job is not null) return false;
        var text = _composer.Text;
        if (text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal) && !text.Any(char.IsWhiteSpace))
        {
            var matches = FuiCommands.All.Where(c => c.Id.StartsWith(text[1..], StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1) Complete(matches[0]);
            else if (matches.Length != 0) OpenPicker("complete", "补全命令", matches.Select(FuiCommands.Choice).ToArray());
            return true;
        }
        int end = _composer.Cursor, start = end;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        if (start == end || text[start] != '@') return false;
        var path = text[(start + 1)..end].Replace('\\', '/');
        var slash = path.LastIndexOf('/');
        _mentionStart = start;
        Browse("attach", slash < 0 ? "." : path[..(slash + 1)], path[(slash + 1)..]);
        return true;
    }

    private void CyclePermissionMode()
    {
        if (_busy || _job is not null || _approvals.Count != 0)
        {
            _status = "当前回合或后台操作运行中，不能切换权限";
            Dirty = true;
            return;
        }
        CloseCompletion();
        var current = (_active as IFuiStatusProvider)?.ExecutionMode ??
            (_active as IFuiPlanSession)?.ExecutionMode;
        var next = FuiPermissionModes.Next(current);
        Run(FuiCommands.Get("mode")!, next);
    }

    private void Complete(FuiCommand c) => _composer.Replace("/" + c.Id + (c.NeedsText ? " " : ""));

    private void Accept(string action, FuiChoice choice, string query = "")
    {
        switch (action)
        {
            case "complete": Complete(FuiCommands.Get(choice.Value)!); return;
            case "commands":
                var c = FuiCommands.Get(choice.Value)!;
                if (!CanRun(c)) return;
                if (c.NeedsText)
                {
                    if (_composer.Text.Length != 0 && c.Id != "steer") { Error("请先发送或清空草稿，再输入命令参数。"); return; }
                    _composer.Replace("/" + c.Id + " " + _composer.Text);
                }
                else if (c.Id == "queue" && _busy && _composer.Text.Length != 0)
                    _composer.Replace("/queue " + _composer.Text); // Offer follow-up editing; choosing the palette item never sends a draft.
                else Run(c, "");
                return;
            case "find":
                if (int.TryParse(choice.Value, out var index) && (uint)index < (uint)_lines.Count)
                {
                    _scrollTarget = index;
                    if (_lines[index].Kind == "thinking" && !_showThinking) SetSetting("show-thinking", "true", announce: false);
                    if (_lines[index].Kind == "tool") SetSetting("expand-tools", "detailed", announce: false);
                }
                return;
            case "settings": SettingSelected(choice.Value, query); return;
            case "config": ApplyConfigChoice(choice.Value); return;
            case "status-segments":
                ApplySettings(FuiStatusSegmentCatalog.Toggle(_settings, choice.Value), null);
                OpenStatusSegments();
                return;
            case "theme":
                SetSetting("theme", choice.Value, announce: true);
                return;
            case "terminal":
                Info(choice.Label + (choice.Detail is null ? "" : "\n" + choice.Detail));
                return;
            case "keys" when FuiKeyBindingCatalog.Find(choice.Value) is not null:
                BeginKeyCapture(choice.Value);
                return;
            case "large-paste":
                ApplyLargePasteChoice(choice.Value);
                return;
            case "panel":
                ApplyPanelPickerChoice(choice.Value);
                return;
            case "title-model":
                ApplyTitleModel(choice.Value);
                return;
            case "help":
                if (FuiCommands.Get(choice.Value) is { } helpCmd)
                {
                    var insert = "/" + helpCmd.Id + (helpCmd.Argument.Length > 0 ? " " : "");
                    _composer.Replace(insert, insert.Length);
                    RefreshCompletionAfterEdit();
                }
                return;
            case "history":
                if (_composer.FindHistoryDraft(choice.Value) is { } draft) _composer.ImportDraft(draft);
                else _composer.Replace(choice.Value);
                return;
            case "skills": _composer.Replace("/" + choice.Value.TrimStart('/') + " " + _composer.Text); return;
            case "capabilities":
            case "extensions":
            case "mcp":
                Info(choice.Detail ?? choice.Label);
                return;
            case "plugins": AcceptPluginListChoice(choice); return;
            case "plugin-detail": AcceptPluginDetailChoice(choice); return;
            case "plugin-setting-choice": AcceptPluginSettingChoice(choice); return;
            case "plugin-panel": AcceptPluginPanelChoice(choice); return;
            case "agents": ShowAgentDetail(choice); return;
            case "jobs": ShowJobDetail(choice); return;
            case "connect": ConnectChoice(choice); return;
            case "model": BeginModelEffort(choice); return;
            case "model-effort": ApplyModelEffort(choice); return;
            case "context": ContextChoice(choice); return;
            case "plan" or "todo": JumpToPlan(choice); return;
            case "links":
                if (!TuiHyperlinkPolicy.IsSafeUrl(choice.Value)) { Error("该链接目标不是可复制的 HTTP(S) URL。"); return; }
                OpenPicker("links-copy", "链接目标", [new(choice.Value, "复制 URL", choice.Value)],
                    options: new FuiPickerOptions(Detail: item => item.Detail ?? item.Value, PreserveOrder: true));
                return;
            case "links-copy":
                var copied = _clipboard.CopyText(choice.Value);
                if (copied.Success) Info("已复制链接\n" + choice.Value);
                else Error("复制链接失败：" + (copied.Error ?? "未知原因"));
                return;
            case "outline":
            case "transcript": LocateTranscriptChoice(choice); return;
            case "copy": CopyChoice(choice); return;
            case "resume-all":
                if (FuiCommands.Get("resume") is { } resumeCmd)
                {
                    if (DeferSessionCommand(resumeCmd, choice.Value)) return;
                    if (CanRun(resumeCmd, choice.Value)) Run(resumeCmd, choice.Value);
                }
                return;
            default:
                if (FuiCommands.Get(action) is { } command)
                {
                    if (DeferSessionCommand(command, choice.Value)) return;
                    if (CanRun(command, choice.Value)) Run(command, choice.Value);
                }
                return;
        }
    }

    private void RefreshMovePickerChoices()
    {
        if (_picker is null || _pickerAction != "move" || _moveBaseChoices is null) return;
        var dynamicChoices = FuiMoveDirectorySource.BuildDynamicChoices(
            _picker.View.Query, _active.Project, _moveBaseChoices);
        _picker.ReplaceChoices(dynamicChoices);
        Dirty = true;
    }

    private bool AcceptPickerCurrent()
    {
        if (_picker is null) return false;
        var id = _pickerAction!;
        var current = _picker.Current;
        if (current is null)
        {
            if (id == "move" && !string.IsNullOrWhiteSpace(_picker.View.Query))
            {
                var typedPath = _picker.View.Query.Trim();
                ClosePicker();
                Accept(id, new FuiChoice(typedPath, typedPath), typedPath);
                return true;
            }
            return false;
        }
        var mention = _mentionStart;
        var pasteToken = _pendingLargePasteToken;
        var query = id == "settings" ? _picker.View.Query : "";
        ClosePicker();
        if (id == "attach") _mentionStart = mention;
        if (id == "large-paste") _pendingLargePasteToken = pasteToken;
        Accept(id, current, query);
        return true;
    }
}
