namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private const string SettingsGroupPrefix = "settings-group:";
    private string? _keyCaptureAction;

    private sealed record InlineEditSession(
        string Kind,
        string Title,
        string Hint,
        string? SettingKey,
        string? ReturnQuery,
        ComposerDraftState SavedDraft);

    private InlineEditSession? _inlineEdit;
    internal bool IsInlineEditing => _inlineEdit is not null;

    private void BeginSettingEdit(FuiSettingDefinition definition, string returnQuery)
    {
        ClosePicker();
        var rawCurrent = definition.Key == "title-model"
            ? _settings.TitleModel
            : definition.Read(_settings);
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginRenameEdit()
    {
        if (_active is not IFuiWorkbenchSession)
        {
            Error("当前会话不支持重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再重命名会话。");
            return;
        }
        ClosePicker();
        var current = CurrentSessionTitle ?? "";
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("rename", "重命名会话", "输入新名称后按 Enter 保存，Esc 取消", null, null, savedDraft);
        _composer.Replace(current, current.Length);
        _status = "✎ 重命名会话（Enter 保存 · Esc 取消）";
        Dirty = true;
    }

    private void BeginSteerEdit()
    {
        if (!_busy)
        {
            Error("仅能向运行中的回合插话。");
            return;
        }
        ClosePicker();
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("steer", "插话内容", "输入插话内容后按 Enter 发送，Esc 取消", null, null, savedDraft);
        _composer.Clear();
        _status = "✎ 输入插话内容（Enter 发送 · Esc 取消）";
        Dirty = true;
    }

    private bool HandleInlineEditKey(ConsoleKeyInfo key, int viewportRows)
    {
        if (_inlineEdit is not { } edit) return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (key.Key == ConsoleKey.Escape || (ctrl && key.Key == ConsoleKey.C && !_composer.HasSelection))
        {
            CancelInlineEdit();
            return true;
        }
        if (key.Key == ConsoleKey.Enter && !key.Modifiers.HasFlag(ConsoleModifiers.Alt))
        {
            SubmitInlineEdit();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.V)
        {
            PasteClipboardText();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.C && _composer.HasSelection)
        {
            CopyComposerSelection();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.X && _composer.HasSelection)
        {
            CutComposerSelection();
            return true;
        }
        _composer.Edit(key, Math.Max(1, viewportRows - 1));
        Dirty = true;
        return true;
    }

    private void CancelInlineEdit()
    {
        if (_inlineEdit is not { } edit) return;
        _inlineEdit = null;
        _composer.ImportDraft(edit.SavedDraft);
        _status = "已取消编辑";
        if (edit.Kind == "setting")
            OpenSettings(edit.ReturnQuery ?? "");
        Dirty = true;
    }

    private void SubmitInlineEdit()
    {
        if (_inlineEdit is not { } edit) return;
        var raw = (_composer.HasAtoms ? _composer.ExpandText() : _composer.Text).Trim();
        switch (edit.Kind)
        {
            case "setting" when edit.SettingKey is { } key && FuiSettingCatalog.Find(key) is { } definition:
                try
                {
                    var next = FuiSettingCatalog.Set(_settings, definition, raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                    OpenSettings(edit.ReturnQuery ?? "");
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "rename":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "名称为空，未修改";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("rename") is { } renameCmd && CanRun(renameCmd, raw))
                    Run(renameCmd, raw);
                return;
            case "steer":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "插话为空，已取消";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("steer") is { } steerCmd && CanRun(steerCmd, raw))
                    Run(steerCmd, raw);
                return;
            default:
                CancelInlineEdit();
                return;
        }
    }

    private void RunConfigCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenPicker("config", "FUI 配置文件管理",
            [
                new("show", "查看全部配置表", $"当前文件：{_settingsStore.Path}"),
                new("export", "导出带中文注释的配置模板 (.jsonc)", "写入 settings.example.jsonc 方便对照手调"),
                new("reload", "从磁盘热重载 fui/settings.json", "外部编辑器改完后立即生效，无需重启"),
                new("path", "显示并复制配置文件路径", _settingsStore.Path),
                new("settings", "打开交互式设置中心 (/settings)", "分类浏览、切换与直接输入修改"),
                new("reset", "恢复全部默认配置", "将所有 FUI 配置项和快捷键恢复默认")
            ], options: new(PreserveOrder: true, Detail: choice => choice.Detail));
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "show" or "list":
                Info(FuiConfigGuide.BuildOverviewSummary(_settingsStore.Path, _settings));
                return;
            case "path":
                var copied = _clipboard.CopyText(_settingsStore.Path);
                Info($"FUI 配置文件路径：{_settingsStore.Path}" + (copied.Success ? "（已复制）" : ""));
                return;
            case "reload":
                var reloaded = _settingsStore.Reload();
                if (!reloaded.Ok) { Error(reloaded.Error ?? "配置重载失败。"); return; }
                SyncLiveSettingsState(_settingsStore.Current);
                Info($"已从磁盘热重载配置：{_settingsStore.Path}");
                return;
            case "export":
                ExportAnnotatedConfig();
                return;
            case "reset":
                if (parts.Length >= 2 && parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySettings(FuiSettings.Default, "已将全部 FUI 配置恢复为默认值。");
                    return;
                }
                Info("确认恢复默认配置请执行：/config reset confirm");
                return;
            case "set":
                if (parts.Length < 3)
                {
                    Error("用法：/config set <键> <值>（例如 /config set copy-on-select false 或 /config set key.panel-left ctrl+alt+l）");
                    return;
                }
                ApplyConfigSet(parts[1], parts[2]);
                return;
            default:
                Error($"未知 /config 子命令：{verb}。可选：show、path、set、reload、export、reset。");
                return;
        }
    }

    private void ApplyConfigChoice(string value)
    {
        switch (value)
        {
            case "show": RunConfigCommand("show"); break;
            case "export": ExportAnnotatedConfig(); break;
            case "reload": RunConfigCommand("reload"); break;
            case "path": RunConfigCommand("path"); break;
            case "settings": OpenSettings(); break;
            case "reset": ApplySettings(FuiSettings.Default, "已将全部 FUI 配置恢复为默认值。"); break;
        }
    }

    private void ExportAnnotatedConfig()
    {
        var dir = Path.GetDirectoryName(_settingsStore.Path) ?? Path.GetTempPath();
        var examplePath = Path.Combine(dir, "settings.example.jsonc");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(examplePath, FuiConfigGuide.BuildAnnotatedTemplate(_settings));
            var copied = _clipboard.CopyText(examplePath);
            Info($"已导出带中文注释的配置参考模板：\n{examplePath}" + (copied.Success ? "\n（路径已复制）" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error($"导出配置模板失败：{ex.GetBaseException().Message}");
        }
    }

    private void ApplyConfigSet(string key, string value)
    {
        if (key.StartsWith("key.", StringComparison.OrdinalIgnoreCase))
        {
            var actionId = key[4..].Trim().ToLowerInvariant();
            if (!FuiKeyChord.TryParse(value, out var chord, out var parseErr))
            {
                Error($"快捷键格式无效：{parseErr}");
                return;
            }
            if (!FuiKeyBindingCatalog.TrySet(_settings, actionId, chord, out var nextKeys, out var bindErr))
            {
                Error($"快捷键设置失败：{bindErr}");
                return;
            }
            var actionLabel = FuiKeyBindingCatalog.Find(actionId)?.Label ?? actionId;
            ApplySettings(nextKeys, $"{actionLabel}：{chord.Format()}（已保存）");
            return;
        }
        if (FuiSettingCatalog.Find(key) is not { } def)
        {
            Error($"未知配置键：{key}。运行 /config show 查看全部键名。");
            return;
        }
        try
        {
            var next = FuiSettingCatalog.Set(_settings, def, value);
            ApplySettings(next, $"{def.Label}：{FuiSettingCatalog.GroupValue(next, def)}");
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
        }
    }

    private void OpenSettings(string query = "") =>
        OpenPicker("settings", "设置", SettingsChoices(), query,
            new FuiPickerOptions(
                Detail: choice => FuiSettingCatalog.Find(choice.Value) is { } definition
                    ? FuiSettingCatalog.Description(definition)
                    : null,
                GroupHeader: choice => choice.Value.StartsWith(SettingsGroupPrefix, StringComparison.Ordinal),
                PreserveOrder: true));

    private IReadOnlyList<FuiChoice> SettingsChoices()
    {
        var choices = new List<FuiChoice>(FuiSettingCatalog.Definitions.Count + FuiSettingCatalog.Groups.Length);
        foreach (var group in FuiSettingCatalog.Groups)
        {
            var definitions = FuiSettingCatalog.Definitions.Where(item => item.Group == group).ToArray();
            if (definitions.Length == 0) continue;
            choices.Add(new(SettingsGroupPrefix + group, group));
            choices.AddRange(definitions.Select(definition =>
            {
                var value = FuiSettingCatalog.GroupValue(_settings, definition);
                var editable = definition.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
                var restart = definition.RestartRequired ? " · 需新进程" : "";
                return new FuiChoice(definition.Key,
                    $"{definition.Label}  {value}{editable}{restart}",
                    FuiSettingCatalog.Detail(definition.Key));
            }));
        }
        return choices;
    }

    private void OpenStatusSegments()
    {
        var choices = FuiStatusSegmentCatalog.All.Select(segment =>
        {
            var enabled = _settings.StatusSegments.Contains(segment.Id, StringComparer.Ordinal);
            return new FuiChoice(segment.Id, $"{(enabled ? "✓" : "·")} {segment.Label}",
                enabled ? "已显示" : "已隐藏");
        }).ToArray();
        OpenPicker("status-segments", "设置 · 状态分段", choices,
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true));
    }

    private void OpenTheme()
    {
        var current = _settings.Theme;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("theme")!)
            .OrderBy(option => option.Value == current ? 0 : 1)
            .Select(option => new FuiChoice(option.Value,
                option.Value == current ? $"{option.Label} · 当前" : option.Label))
            .ToArray();
        OpenPicker("theme", "主题", choices);
    }

    private FuiTerminalRuntimeState TerminalState()
    {
        if (_terminalState is not null) return _terminalState;
        var codePage = Console.OutputEncoding.CodePage;
        return new(0, 0, codePage, codePage, Console.OutputEncoding.WebName,
            false, false, "未知（未连接 TerminalSurface）", TuiTheme.FromEnvironment(_settings.Theme),
            _dataRoot ?? "未知");
    }

    private void OpenTerminalPanel()
    {
        var state = TerminalState();
        OpenPicker("terminal", "终端", FuiDoctor.TerminalChoices(_settings, _terminal, state,
            FuiTerminalDetector.EnvironmentDictionary()));
    }

    private void Doctor()
    {
        var environment = FuiTerminalDetector.EnvironmentDictionary();
        var report = FuiDoctor.Format(_settings, _terminal, TerminalState(), environment);
        if (_settingsStore.LoadIssue is { Length: > 0 } issue) report = issue + "\n\n" + report;
        Info(report);
    }

    private void OpenKeys()
    {
        var choices = FuiKeyBindingCatalog.All.Select(action =>
        {
            var key = FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, action.Id, out var chord, out _)
                ? chord.Format() : "无效";
            return new FuiChoice(action.Id, $"{action.Label}  {key}", action.Description);
        }).ToArray();
        OpenPicker("keys", "按键", choices, options: new FuiPickerOptions(
            Detail: choice => FuiKeyBindingCatalog.Find(choice.Value)?.Description,
            PreserveOrder: true));
    }

    private void SettingSelected(string key, string query)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        if (key == "title-model")
        {
            OpenTitleModel("");
            return;
        }
        switch (definition.Kind)
        {
            case FuiSettingKind.MultiSelect:
                OpenStatusSegments();
                return;
            case FuiSettingKind.KeyBinding when definition.KeyAction is { } action:
                BeginKeyCapture(action);
                return;
            case FuiSettingKind.Number:
            case FuiSettingKind.Text:
                BeginSettingEdit(definition, query);
                return;
            default:
                var next = FuiSettingCatalog.Cycle(_settings, definition);
                ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                OpenSettings(query);
                return;
        }
    }

    private void ToggleSetting(string key, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Cycle(_settings, definition);
        ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}",
            preserveScroll: preserveScroll || key is "expand-tools" or "show-thinking",
            anchorRow: anchorRow);
    }

    private void ToggleDetailedTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "detailed" ? "collapsed" : "detailed",
            announce: true, preserveScroll: true);

    private void ToggleCompactTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "compact" ? "collapsed" : "compact",
            announce: true, preserveScroll: true);

    private void SetSetting(string key, string value, bool announce, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Set(_settings, definition, value);
        ApplySettings(next, announce ? $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}" : null,
            preserveScroll: preserveScroll, anchorRow: anchorRow);
    }

    private void ApplySettings(FuiSettings next, string? notice, bool preserveScroll = false, int? anchorRow = null)
    {
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "设置未保存。");
            return;
        }
        SyncLiveSettingsState(_settingsStore.Current);
        if (preserveScroll)
        {
            RequestScrollAnchor(anchorRow);
            if (notice is { Length: > 0 }) _status = notice;
            return;
        }
        if (notice is { Length: > 0 }) Info(notice);
    }

    private void SyncLiveSettingsState(FuiSettings updated)
    {
        var vimChanged = _settings.VimMode != updated.VimMode;
        _settings = updated;
        var toolGlobalChanged = _expandTools != _settings.ExpandTools ||
            _detailedTools != string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _expandTools = _settings.ExpandTools;
        _detailedTools = string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _showThinking = _settings.ShowThinking;
        _planDockMode = _settings.PlanDockMode;
        _sidePanelOpen = _settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(_settings.SidePanelId);
        _sidePanelRatio = _settings.SidePanelRatio;
        _sidePanelTimeline = _settings.SidePanelTimeline;
        _rightPanelOpen = _settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(_settings.RightPanelId);
        _rightPanelRatio = _settings.RightPanelRatio;
        _rightPanelTimeline = _settings.RightPanelTimeline;
        if (!_sidePanelOpen) _sidePanelFocused = false;
        if (!_rightPanelOpen) _rightPanelFocused = false;
        if (toolGlobalChanged) _toolOverrides.Clear();
        if (vimChanged)
        {
            _composer.SetVimEnabled(_settings.VimMode);
            CloseCompletion();
        }
        if (_settings.EmojiAutocomplete != "auto") CloseCompletion();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void BeginKeyCapture(string action)
    {
        if (FuiKeyBindingCatalog.Find(action) is not { } definition)
        {
            Error($"未知按键动作：{action}");
            return;
        }
        ClosePicker();
        _keyCaptureAction = action;
        _status = "等待按键";
        Info($"按下“{definition.Label}”的新按键；Esc 取消。");
        Dirty = true;
    }

    private void CaptureKey(ConsoleKeyInfo key)
    {
        var action = _keyCaptureAction!;
        if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
        {
            _keyCaptureAction = null;
            _status = "就绪";
            Info("按键绑定未修改。");
            return;
        }
        if (MouseInput.IsRoutedKey(key.Key)) return;
        if (!FuiKeyChord.TryFromKey(key, out var chord, out var shapeError))
        {
            Error($"按键未绑定：{shapeError}");
            return;
        }
        if (!FuiKeyBindingCatalog.TrySet(_settings, action, chord, out var next, out var error))
        {
            Error($"按键未绑定：{error}");
            return;
        }

        var name = FuiKeyBindingCatalog.Find(action)!.Label;
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "按键设置未保存。");
            return;
        }
        _settings = _settingsStore.Current;
        _keyCaptureAction = null;
        _status = "就绪";
        Info($"{name}：{chord.Format()}（已保存）");
        Dirty = true;
    }

    private void NotifyTurn(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome is not (FuiTurnOutcome.Completed or FuiTurnOutcome.Failed)) return;
        var body = turn.Outcome == FuiTurnOutcome.Completed
            ? $"{Path.GetFileName(_active.Project)} · 回合已完成"
            : $"{Path.GetFileName(_active.Project)} · 回合失败" +
              (string.IsNullOrWhiteSpace(turn.Summary) ? "" : " · " + TerminalText.SingleLine(turn.Summary));
        try { _notification?.Invoke(_settings, "FUI", body); }
        catch (Exception)
        {
            // Notification delivery never changes the turn outcome or interrupts the UI loop.
        }
    }

    private IReadOnlyList<string> StatusSegments()
    {
        var provider = _active as IFuiStatusProvider;
        var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        if (project.Length == 0) project = _active.Project;
        var snapshot = new FuiStatusLine.Snapshot(project, _active.Model ?? "未配置",
            provider?.RuntimeLabel ?? "FUMO", provider?.QueuedCount ?? 0,
            _agentActivity.RunningCount, _agentActivity.Jobs.Count, provider?.UsageSummary,
            provider?.ThinkingLevel, provider?.ExecutionMode, provider?.ContextWindow);
        var value = FuiStatusLine.Segments(_settings, snapshot);
        return value.Length == 0 ? [] : [value];
    }

    private bool IsKeyBoundToAnyAction(ConsoleKeyInfo key) =>
        FuiKeyBindingCatalog.All.Any(action => FuiKeyBindingCatalog.Matches(_settings, key, action.Id));

    private string CommandKeyHint =>
        FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, FuiKeyBindingCatalog.Commands, out var chord, out _)
            ? chord.FormatDisplay() : "Ctrl+P";
}
