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

    private void RunSettingsCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenSettings();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "config":
                RunConfigCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "show" or "list" or "path" or "reload" or "export" or "reset" or "set":
                RunConfigCommand(trimmed);
                return;
            case "theme":
                if (parts.Length == 1) OpenTheme();
                else SetSetting("theme", parts[1].ToLowerInvariant(), announce: true, preserveScroll: true);
                return;
            case "border-color" or "border" or "line-color":
                if (parts.Length == 1) OpenBorderColor();
                else ApplyConfigSet("border-color", parts[1]);
                return;
            case "keys":
                OpenKeys();
                return;
            case "title-model":
                OpenTitleModel(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "vim":
                if (parts.Length == 1) ToggleSetting("vim-mode");
                else SetSetting("vim-mode", parts[1], announce: true, preserveScroll: true);
                return;
            case "thoughts":
                if (parts.Length == 1) ToggleSetting("show-thinking");
                else SetSetting("show-thinking", parts[1], announce: true, preserveScroll: true);
                return;
            case "math-syntax" or "math":
                RunMathSyntaxCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "math-size" or "math-scale":
                RunMathSizeCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            default:
                OpenSettings(trimmed);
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
                OpenConfigResetConfirmDialog();
                return;
            case "set":
                if (parts.Length < 3)
                {
                    Error("用法：/settings set <键> <值>（例如 /settings set copy-on-select false 或 /settings set key.panel-left ctrl+alt+l）");
                    return;
                }
                ApplyConfigSet(parts[1], parts[2]);
                return;
            default:
                Error($"未知设置子命令：{verb}。可选：show、path、set、reload、export、reset。");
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
            case "reset": OpenConfigResetConfirmDialog(); break;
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
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知配置键：{key}。运行 /settings show 查看全部键名。");
            return;
        }
        try
        {
            var next = FuiSettingCatalog.Set(_settings, definition, value);
            ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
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
                PreserveOrder: true,
                Footer: "←→ 滑条/选项微调 · Space 开关 · 拖动滑条实时调参 · Enter 切换或手输"));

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
                    FuiSettingCatalog.Detail(definition.Key))
                {
                    Control = BuildSettingControl(_settings, definition)
                };
            }));
        }
        return choices;
    }

    private static FuiChoiceControl? BuildSettingControl(FuiSettings settings, FuiSettingDefinition definition) =>
        definition.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(definition.Read(settings), "true", StringComparison.Ordinal),
                SettingKey: definition.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: definition.Options.FirstOrDefault(o => o.Value == definition.Read(settings))?.Label
                    ?? definition.Read(settings),
                SettingKey: definition.Key),
            FuiSettingKind.Number => definition.Key switch
            {
                "wheel-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.WheelLines,
                    Min: 0, Max: 20, Step: 1, CoarseStep: 5,
                    ValueLabel: settings.WheelLines == 0 ? "自动" : $"{settings.WheelLines}行",
                    SettingKey: definition.Key),
                "timeline-page-size" => new(FuiChoiceControlKind.Slider, NumericValue: settings.TimelinePageSize,
                    Min: 6, Max: 40, Step: 1, CoarseStep: 4,
                    ValueLabel: $"{settings.TimelinePageSize}轮",
                    SettingKey: definition.Key),
                "large-paste-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.LargePasteLines,
                    Min: 20, Max: 2000, Step: 10, CoarseStep: 100,
                    ValueLabel: $"{settings.LargePasteLines}",
                    SettingKey: definition.Key),
                "max-draft-rows" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MaxDraftRows,
                    Min: 2, Max: 16, Step: 1, CoarseStep: 2,
                    ValueLabel: $"{settings.MaxDraftRows}行",
                    SettingKey: definition.Key),
                "left-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.SidePanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.SidePanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "right-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.RightPanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.RightPanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "math-scale" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathScale,
                    Min: 0.4, Max: 2.5, Step: 0.05, CoarseStep: 0.2,
                    ValueLabel: $"{settings.MathScale:0.##}×",
                    SettingKey: definition.Key),
                "math-brightness" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathBrightness,
                    Min: 0.8, Max: 1.6, Step: 0.05, CoarseStep: 0.15,
                    ValueLabel: $"{settings.MathBrightness:0.##}",
                    SettingKey: definition.Key),
                _ => null
            },
            _ => null
        };

    private bool AdjustSettingInline(string key, int direction, bool coarse = false, double? sliderRatio = null)
    {
        if (_pickerAction == "extension-detail")
            return AdjustExtensionSettingInline(key, direction);
        if (_pickerAction == "status-segments")
        {
            ApplySettings(FuiStatusSegmentCatalog.Toggle(_settings, key), null);
            _picker?.ReplaceChoices(StatusSegmentChoices());
            _status = "已更新状态栏分段";
            Dirty = true;
            return true;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition || definition.Apply is null)
            return false;

        FuiSettings next;
        switch (definition.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(definition.Read(_settings), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = definition.Apply(_settings, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice when definition.Options.Count > 0:
                var curVal = definition.Read(_settings);
                var idx = definition.Options.FindIndex(o => o.Value == curVal);
                if (idx < 0) idx = 0;
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + definition.Options.Count) % definition.Options.Count;
                next = definition.Apply(_settings, definition.Options[nextIdx].Value);
                break;

            case FuiSettingKind.Number when BuildSettingControl(_settings, definition) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                {
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                }
                else
                {
                    var step = coarse ? slider.CoarseStep : slider.Step;
                    raw = slider.NumericValue + step * Math.Sign(direction == 0 ? 1 : direction);
                }
                var snapped = Math.Clamp(slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                var formatted = definition.Key is "left-panel-ratio" or "right-panel-ratio"
                    ? $"{Math.Round(snapped):0}%"
                    : slider.Step < 1.0
                        ? Math.Round(snapped, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                        : Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture);
                next = FuiSettingCatalog.Set(_settings, definition, formatted);
                break;

            default:
                return false;
        }

        ApplySettings(next, null);
        _status = $"{definition.Label}：{FuiSettingCatalog.GroupValue(_settings, definition)}";
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(SettingsChoices());
        Dirty = true;
        return true;
    }

    private bool HandlePickerControlClick(PickerControlHit hit, int chatCol, out bool startSliderDrag)
    {
        startSliderDrag = false;
        if (_picker is null) return false;
        _picker.SelectIndex(hit.ItemIndex);
        switch (hit.Kind)
        {
            case PickerControlHitKind.Toggle:
            case PickerControlHitKind.Checkbox:
                return AdjustSettingInline(hit.SettingKey, 0);
            case PickerControlHitKind.ChoicePrev:
            case PickerControlHitKind.SliderMinus:
                return AdjustSettingInline(hit.SettingKey, -1);
            case PickerControlHitKind.ChoiceNext:
            case PickerControlHitKind.SliderPlus:
                return AdjustSettingInline(hit.SettingKey, 1);
            case PickerControlHitKind.SliderTrack:
                startSliderDrag = true;
                var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
                var ratio = (chatCol - hit.StartCol) / (double)span;
                return AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
            default:
                return false;
        }
    }

    private void HandlePickerSliderDrag(PickerControlHit hit, int chatCol)
    {
        if (hit.Kind != PickerControlHitKind.SliderTrack) return;
        var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
        var ratio = (chatCol - hit.StartCol) / (double)span;
        AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
    }

    private IReadOnlyList<FuiChoice> StatusSegmentChoices() =>
        FuiStatusSegmentCatalog.All.Select(segment =>
        {
            var enabled = _settings.StatusSegments.Contains(segment.Id, StringComparer.Ordinal);
            return new FuiChoice(segment.Id, $"{(enabled ? "✓" : "·")} {segment.Label}",
                enabled ? "已显示" : "已隐藏")
            {
                Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: enabled,
                    ValueLabel: segment.Label, SettingKey: segment.Id)
            };
        }).ToArray();

    private void OpenStatusSegments() =>
        OpenPicker("status-segments", "设置 · 状态分段", StatusSegmentChoices(),
            options: new FuiPickerOptions(Detail: choice => choice.Detail, PreserveOrder: true,
                Footer: "Space / 点击复选框开关分段 · Esc 返回"));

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

    private void OpenBorderColor()
    {
        var current = _settings.BorderColor;
        var winRgb = FuiBorderColors.ReadWindowsAccentRgb();
        var choices = new List<FuiChoice>(FuiBorderColors.Presets.Length + 1);
        foreach (var preset in FuiBorderColors.Presets)
        {
            var isCur = string.Equals(current, preset.Id, StringComparison.OrdinalIgnoreCase);
            var hex = preset.Id == FuiBorderColors.WindowsId
                ? (winRgb is { } w ? FuiBorderColors.FormatHex(w) : "回退默认青")
                : FuiBorderColors.FormatHex(preset.DarkActive);
            var label = $"{(isCur ? "● " : "○ ")}{preset.Label} ({hex}){(isCur ? " · 当前" : "")}";
            var detail = preset.Id == FuiBorderColors.WindowsId
                ? $"动态读取本机 Windows DWM 主题色（当前 {hex}）；文字仍保持青/黄主题"
                : $"结构线/边框使用 {preset.Label}（暗色基准 {FuiBorderColors.FormatHex(preset.DarkResting)} / 聚焦 {FuiBorderColors.FormatHex(preset.DarkActive)}）";
            choices.Add(new(preset.Id, label, detail));
        }
        var isCustom = !FuiBorderColors.PresetIds.Contains(current, StringComparer.OrdinalIgnoreCase);
        choices.Add(new("custom",
            isCustom ? $"● 自定义 HEX ({current}) · 当前" : "✎ 自定义 HEX 颜色…",
            "输入任意 #RGB 或 #RRGGBB（例如 #00CC6A、#68737E、#3B82F6）"));
        OpenPicker("border-color", "框线配色", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择 · Enter 立即应用 · Esc 返回"),
            selectedValue: isCustom ? "custom" : current);
    }

    private void RunMathSyntaxCommand(string argument)
    {
        var norm = argument.Trim().ToLowerInvariant();
        if (norm.Length == 0)
        {
            OpenMathSyntax();
            return;
        }
        if (norm == "typ") norm = "typst";
        else if (norm == "tex") norm = "latex";

        if (!FuiSettingCatalog.MathSyntaxValues.Contains(norm, StringComparer.Ordinal))
        {
            Error($"未知公式语法：{argument}。可选：latex、typst。");
            return;
        }
        SetSetting("math-syntax", norm, announce: true);
    }

    private void OpenMathSyntax()
    {
        var current = _settings.MathSyntax;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("math-syntax")!)
            .Select(option => new FuiChoice(
                option.Value,
                option.Value == current ? $"● {option.Label} ({option.Value}) · 当前" : $"○ {option.Label} ({option.Value})",
                option.Value == "typst"
                    ? "使用 Typst 数学语法解析 $...$ 与 $$...$$（本机 typst 编译高清 SVG，缺失时自动回退 Unicode）"
                    : "使用标准 LaTeX 数学语法解析 $...$ 与 $$...$$（默认，内置 2x SSAA 彩色渲染与 \\ce 化学方程式）"))
            .ToArray();
        OpenPicker("math-syntax", "数学公式语法", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式语法 · Enter 立即切换并保存 · Esc 取消"),
            selectedValue: current);
    }

    private void RunMathSizeCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenMathSize();
            return;
        }

        double target;
        switch (trimmed.ToLowerInvariant())
        {
            case "+" or "up" or "larger" or "放大":
                target = Math.Round(Math.Clamp(_settings.MathScale + 0.10, 0.4, 2.5), 2);
                break;
            case "-" or "down" or "smaller" or "缩小":
                target = Math.Round(Math.Clamp(_settings.MathScale - 0.10, 0.4, 2.5), 2);
                break;
            default:
                try
                {
                    target = FuiSettingCatalog.ParseMathScale(trimmed);
                }
                catch (ArgumentException ex)
                {
                    Error(ex.Message);
                    return;
                }
                break;
        }

        SetSetting("math-scale", target.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            announce: true, preserveScroll: true);
    }

    private void OpenMathSize()
    {
        var current = Math.Round(_settings.MathScale, 2);
        var presets = new (string Value, string Label, string Detail)[]
        {
            ("0.6", "0.6× 极小", "紧凑行高占比，适合密排行内公式与多图总览"),
            ("0.75", "0.75× 紧凑", "偏小清晰排版，降低公式视觉突兀感"),
            ("0.85", "0.85× 偏小", "略小于标准默认值，仍保持高可读性"),
            ("1", "1.0× 标准默认", "校准后的正文协调默认字号（100%）"),
            ("1.2", "1.2× 偏大", "适度放大复杂上下标与分式细节"),
            ("1.5", "1.5× 大号", "演示/高分屏放大视图（或用 /math-size <0.4..2.5>）")
        };

        string? selected = null;
        var choices = new List<FuiChoice>(presets.Length + 1);
        foreach (var (value, label, detail) in presets)
        {
            var presetNum = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            var isCur = Math.Abs(current - presetNum) < 0.015;
            if (isCur && selected is null) selected = value;
            choices.Add(new(value, isCur ? $"● {label} · 当前" : $"○ {label}", detail));
        }

        var customLabel = selected is null
            ? $"✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…（当前 {current:0.##}×）"
            : "✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…";
        choices.Add(new("custom", customLabel, "打开公式缩放倍率直接输入框，支持小数倍率、百分比或预设词"));

        OpenPicker("math-size", "数学公式渲染大小", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式大小 · Enter 立即生效并保存 · Esc 取消"),
            selectedValue: selected ?? "custom");
    }

    private FuiTerminalRuntimeState TerminalState()
    {
        if (_terminalState is not null) return _terminalState;
        var codePage = Console.OutputEncoding.CodePage;
        return new(0, 0, codePage, codePage, Console.OutputEncoding.WebName,
            false, false, "未知（未连接 TerminalSurface）", TuiTheme.FromEnvironment(_settings.Theme, requestedBorderColor: _settings.BorderColor),
            _dataRoot ?? "未知");
    }

    private void OpenTerminalPanel()
    {
        var state = TerminalState();
        OpenPicker("terminal", "终端", FuiDoctor.TerminalChoices(_settings, _terminal, state,
            FuiTerminalDetector.EnvironmentDictionary()));
    }

    private void RunDoctorCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            Doctor();
            return;
        }
        if (arg.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            OpenTerminalPanel();
            return;
        }
        Error($"未知 /doctor 参数：{arg}。可选：留空或 terminal。");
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
        if (key == "border-color")
        {
            OpenBorderColor();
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
        if (_extensionStatuses.Count == 0)
            return value.Length == 0 ? [] : [value];
        var extText = string.Join(" · ",
            _extensionStatuses.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Value));
        return value.Length == 0 ? [extText] : [value + " · " + extText];
    }

    private bool IsKeyBoundToAnyAction(ConsoleKeyInfo key) =>
        FuiKeyBindingCatalog.All.Any(action => FuiKeyBindingCatalog.Matches(_settings, key, action.Id));

    private string CommandKeyHint =>
        FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, FuiKeyBindingCatalog.Commands, out var chord, out _)
            ? chord.FormatDisplay() : "Ctrl+P";
}
