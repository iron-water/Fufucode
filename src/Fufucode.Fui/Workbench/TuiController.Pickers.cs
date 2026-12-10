namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private string _browseFilter = "";
    private IReadOnlyList<FuiChoice>? _moveBaseChoices;
    private int _pickerDetailScroll;
    private void Commands() => OpenPicker("commands", "命令",
        FuiCommands.All.Select(FuiCommandDocs.BuildSlashChoice).ToArray(),
        options: new(Kind: FuiOverlayKind.Slash,
            Footer: "Enter 执行 · ↑↓ 选命令 · Shift/Alt+↑↓ 或滚轮滚右屏 · Esc 关闭"));

    private void OpenPicker(string id, string title, IReadOnlyList<FuiChoice> choices, string query = "",
        FuiPickerOptions? options = null, string? selectedValue = null)
    {
        if (id is "attach" or "preview") { query = _browseFilter; _browseFilter = ""; }
        CloseCompletion();
        _pickerAction = id;
        _pickerDetailScroll = 0;
        _moveBaseChoices = id == "move" ? choices : null;
        _picker = new(title, choices, query, currentTreeSession: id == "tree" ? _active.Id : null, options);
        if (id == "move" && !string.IsNullOrWhiteSpace(query)) RefreshMovePickerChoices();
        if (!string.IsNullOrWhiteSpace(selectedValue))
        {
            var visibleChoices = _picker.View.Items;
            var idx = -1;
            for (var i = 0; i < visibleChoices.Count; i++)
            {
                if (string.Equals(visibleChoices[i].Value, selectedValue, StringComparison.Ordinal))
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
        _picker = null; _pickerAction = null; _settingsCategory = null; _browseFilter = ""; _mentionStart = -1;
        _pickerDetailScroll = 0;
        _helpScroll = 0;
        _moveBaseChoices = null;
        _outlineGeneration = -1;
        _pendingLargePasteToken = null;
        ClearModelEffortPreview();
        CloseCompletion();
    }

    private FuiOverlay? Overlay()
    {
        if (_approvals.Count != 0) return null;
        if (_picker is not null)
        {
            var view = _picker.View;
            if (_pickerAction is ("capabilities" or "mcp" or "skills") && view.Items.Count > 0 &&
                view.Items[view.Selected] is { } choice)
            {
                if (_pickerAction == "skills" && choice.DynamicCapability is { } entry &&
                    !FuiRuntimeCatalogWorkbench.CanInvokeSkill(entry))
                    view = view with { Footer = FuiRuntimeCatalogWorkbench.McpFooter };
                if (CanManageDynamicCapability(choice))
                    view = view with { Footer = "F2 管理 · " + view.Footer };
            }
            if (_pickerAction == "help")
                return view with { DetailScroll = _helpScroll };
            if (_pickerAction == "model" &&
                _previewedEffortLevel is { Length: > 0 } previewLevel &&
                view.Items.Count > 0 &&
                view.Selected >= 0 && view.Selected < view.Items.Count &&
                string.Equals(view.Items[view.Selected].Value, _previewedEffortModel, StringComparison.Ordinal))
            {
                return view with { DetailSelectedOption = previewLevel, DetailScroll = _pickerDetailScroll };
            }
            return _pickerDetailScroll == 0 ? view : view with { DetailScroll = _pickerDetailScroll };
        }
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
            if (ctrl && key.Key == ConsoleKey.C) { ClosePicker(); return true; }
            if (key.Key == ConsoleKey.Escape)
            {
                if (_pickerAction is { Length: > 0 } soundAct && soundAct.StartsWith("sound-pick:", StringComparison.Ordinal))
                {
                    var keyName = soundAct["sound-pick:".Length..];
                    OpenSettings(categoryId: "notifications", selectedValue: keyName);
                    return true;
                }
                if (_pickerAction == "settings" && _settingsCategory is not null)
                {
                    var prev = _settingsCategory;
                    OpenSettings(selectedValue: SettingsCategoryPrefix + prev);
                    return true;
                }
                ClosePicker();
                return true;
            }
            if (_pickerAction == "settings" && _settingsCategory is not null &&
                key.Key == ConsoleKey.Backspace && key.Modifiers == 0 && _picker.View.Query.Length == 0)
            {
                var prev = _settingsCategory;
                OpenSettings(selectedValue: SettingsCategoryPrefix + prev);
                return true;
            }
            if (_pickerAction == "transcript" && key.Key == ConsoleKey.Tab)
            {
                CycleTranscriptFilter(key.Modifiers.HasFlag(ConsoleModifiers.Shift));
                return true;
            }
            if (_pickerAction is ("capabilities" or "mcp" or "skills") && key.Key == ConsoleKey.F2 &&
                key.Modifiers == 0 && _picker.Current is { } capability && CanManageDynamicCapability(capability))
            {
                OpenDynamicCapabilityActions(capability);
                return true;
            }
            if (_pickerAction == "capabilities" && key.Key == ConsoleKey.Tab)
            {
                CycleCapabilityFilter(!key.Modifiers.HasFlag(ConsoleModifiers.Shift));
                return true;
            }
            if (_pickerAction is "resume" or "resume-all" && key.Key == ConsoleKey.Tab && key.Modifiers == 0)
            {
                var showAll = _pickerAction == "resume";
                ClosePicker();
                if (FuiCommands.Get("resume") is { } resumeCmd && CanRun(resumeCmd, showAll ? "all" : ""))
                    Run(resumeCmd, showAll ? "all" : "");
                return true;
            }
            if (_pickerAction == "transcript" && key.Key == ConsoleKey.F5)
            {
                RefreshTranscript(force: true);
                return true;
            }
            if (_pickerAction == "jobs" && _active is IFuiSubagentControlSession)
            {
                if ((key.Key == ConsoleKey.F2 && key.Modifiers == 0) ||
                    (ctrl && key.Key == ConsoleKey.R))
                {
                    TriggerSelectedJobResume();
                    return true;
                }
                if ((key.Key == ConsoleKey.F3 && key.Modifiers == 0) ||
                    (ctrl && key.Key == ConsoleKey.X))
                {
                    TriggerSelectedJobStop();
                    return true;
                }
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
            var pickerMods = FuiKeyChord.Normalize(key.Modifiers);
            if ((pickerMods == ConsoleModifiers.Alt || pickerMods == ConsoleModifiers.Shift) &&
                key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.PageUp or ConsoleKey.PageDown)
            {
                var maxDetail = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 0);
                var step = key.Key switch
                {
                    ConsoleKey.UpArrow => -1,
                    ConsoleKey.DownArrow => 1,
                    ConsoleKey.PageUp => -5,
                    _ => 5
                };
                _pickerDetailScroll = Math.Clamp(_pickerDetailScroll + step, 0, maxDetail);
                return true;
            }
            if (key.Key == ConsoleKey.Enter && (key.Modifiers == 0 || key.Modifiers == ConsoleModifiers.Control))
            {
                AcceptPickerCurrent();
            }
            else if (_pickerAction == "model" &&
                     key.Key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow &&
                     (_picker.View.Query.Length == 0 || key.Modifiers.HasFlag(ConsoleModifiers.Shift)))
            {
                CycleModelEffortPreview(key.Key == ConsoleKey.LeftArrow ? -1 : 1);
            }
            else if (_pickerAction is "settings" or "status-segments" or "extension-detail" &&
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
            else if (_pickerAction is { Length: > 0 } soundPickAct &&
                     soundPickAct.StartsWith("sound-pick:", StringComparison.Ordinal) &&
                     key.Key == ConsoleKey.Spacebar && _picker.View.Query.Length == 0)
            {
                MaybePreviewSelectedSound();
            }
            else
            {
                var beforeQuery = _pickerAction is "move" or "settings" ? _picker.View.Query : null;
                var beforeSelected = _picker.View.Selected;
                _picker.Edit(key, Math.Max(1, pageSize));
                if (_picker.View.Selected != beforeSelected)
                    _pickerDetailScroll = 0;
                if (_pickerAction == "move" && _picker.View.Query != beforeQuery)
                    RefreshMovePickerChoices();
                else if (_pickerAction == "settings" && _settingsCategory is null && beforeQuery is not null &&
                         (beforeQuery.Length == 0) != (_picker.View.Query.Length == 0))
                    RefreshSettingsRootChoices();
                else if (_pickerAction is { Length: > 0 } soundAct2 &&
                         soundAct2.StartsWith("sound-pick:", StringComparison.Ordinal) &&
                         _picker.View.Selected != beforeSelected)
                    MaybePreviewSelectedSound();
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
            Run(FuiCommands.Get("transcript")!, "");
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
            Run(FuiCommands.Get("paste")!, "");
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
            case "settings": SettingSelected(choice.Value, query); return;
            case "config": ApplyConfigChoice(choice.Value); return;
            case "status-segments":
                ApplySettings(FuiStatusSegmentCatalog.Toggle(_settings, choice.Value), null);
                OpenStatusSegments();
                return;
            case "theme":
                SetSetting("theme", choice.Value, announce: true);
                return;
            case "border-color":
                if (choice.Value == "custom")
                    BeginSettingEdit(FuiSettingCatalog.Find("border-color")!, "border-color");
                else
                    SetSetting("border-color", choice.Value, announce: true, preserveScroll: true);
                return;
            case "math-syntax":
                SetSetting("math-syntax", choice.Value, announce: true);
                return;
            case "math-size":
                if (choice.Value == "custom")
                    BeginSettingEdit(FuiSettingCatalog.Find("math-scale")!, "math-scale");
                else
                    SetSetting("math-scale", choice.Value, announce: true, preserveScroll: true);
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
            case "tab":
                ApplyTabPickerChoice(choice.Value);
                return;
            case "panel":
                ApplyPanelPickerChoice(choice.Value);
                return;
            case "tools-hub":
                AcceptToolsHubChoice(choice.Value);
                return;
            case "title-model":
                ApplyTitleModel(choice.Value);
                return;
            case "rename-mode":
                if (choice.Value == "ai") TriggerManualAiRename();
                else BeginRenameEdit();
                return;
            case var soundPick when soundPick.StartsWith("sound-pick:", StringComparison.Ordinal):
                ApplySoundPickerChoice(soundPick["sound-pick:".Length..], choice.Value);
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
            case "skills":
                if (choice.DynamicCapability is not { } skill)
                    _composer.Replace("/" + choice.Value.TrimStart('/') + " " + _composer.Text);
                else if (FuiRuntimeCatalogWorkbench.CanInvokeSkill(skill))
                    _composer.Replace("/skill:" + skill.Name + " " + _composer.Text);
                else
                    Info(choice.Detail ?? choice.Label);
                return;
            case "capabilities" when choice.ProjectTrustDecision is { } decision:
                OpenProjectTrustConfirmation(decision, query);
                return;
            case "capabilities":
            case "mcp":
                Info(choice.Detail ?? choice.Label);
                return;
            case "extensions": AcceptExtensionListChoice(choice); return;
            case "extension-detail": AcceptExtensionDetailChoice(choice); return;
            case "extension-setting-choice": AcceptExtensionSettingChoice(choice); return;
            case "extension-panel": AcceptExtensionPanelChoice(choice); return;
            case "jobs": ShowJobDetail(choice); return;
            case "connect": ConnectChoice(choice); return;
            case "model": BeginModelEffort(choice); return;
            case "model-effort": ApplyModelEffort(choice); return;
            case "context": ContextChoice(choice); return;
            case "plan": JumpToPlan(choice); return;
            case "transcript": LocateTranscriptChoice(choice); return;
            case "copy": CopyChoice(choice); return;
            case "detach": RunDetach(choice.Value); return;
            case "preview": RunPreview(choice.Value); return;
            case "tree":
                RunTreeSwitch(choice.Value);
                return;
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

    private void OpenToolsHub()
    {
        var choices = new List<FuiChoice>(FuiSidePanelCatalog.All.Length + 4);
        foreach (var desc in FuiSidePanelCatalog.All)
        {
            var detail = desc.Id switch
            {
                "info" => "查看当前会话摘要、环境健康与快捷入口",
                "plan" => "查看当前会话的计划与待办步骤列表",
                "agents" => "查看运行中与历史子代理任务列表与详情",
                "jobs" => "查看并管理后台作业与异步命令",
                "context" => "查看上下文窗口用量、附件与压缩/清理选项",
                "changes" => "查看当前工作区 Git diff 与修改文件",
                _ => $"打开 {desc.Title} 视图"
            };
            choices.Add(new(desc.Id, $"{desc.Icon} {desc.Title}", detail));
        }
        choices.Add(new("doctor", "✚ 实时诊断 (/doctor)",
            "实时探测模型端点连通与延迟、凭据、会话存储与磁盘、扩展/MCP、Git 工作区、进程资源与终端能力"));
        choices.Add(FuiChoiceGroups.Header("侧边栏"));
        choices.Add(new("panel-left",
            _sidePanelOpen ? "◧ 收起左侧栏" : "◧ 展开左侧栏",
            "快捷键 Alt+L · 固定在左侧持续查看会话信息、计划、上下文与变更"));
        choices.Add(new("panel-right",
            _rightPanelOpen ? "◨ 收起右侧栏" : "◨ 展开右侧栏",
            "快捷键 Alt+R · 固定在右侧同时对照第二个工作区面板"));
        OpenPicker("tools-hub", "工具", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择 · Enter 打开视图（无需展开侧边栏）· Esc 返回"));
    }

    private void AcceptToolsHubChoice(string id)
    {
        switch (id)
        {
            case "doctor":
                RunDoctorCommand("");
                return;
            case "panel-left":
                HandleAltL();
                return;
            case "panel-right":
                HandleAltR();
                return;
            default:
                var desc = FuiSidePanelCatalog.Find(id);
                if (desc is not null)
                    TriggerUiAction(desc.FullscreenCommand);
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
        var query = id is "settings" or "capabilities" ? _picker.View.Query : "";
        var settingsCategory = id == "settings" ? _settingsCategory : null;
        var previewedEffort = id == "model" &&
            string.Equals(_previewedEffortModel, current.Value, StringComparison.Ordinal)
            ? _previewedEffortLevel
            : null;
        ClosePicker();
        if (id == "attach") _mentionStart = mention;
        if (id == "large-paste") _pendingLargePasteToken = pasteToken;
        if (id == "model" && !string.IsNullOrWhiteSpace(previewedEffort))
        {
            ApplyModelAndEffortDirect(current, previewedEffort);
            return true;
        }
        if (id == "settings")
        {
            SettingSelected(current.Value, query, settingsCategory);
            return true;
        }
        Accept(id, current, query);
        return true;
    }
}
