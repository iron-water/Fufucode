namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private const string SettingsGroupPrefix = "settings-group:";
    private const string SettingsCategoryPrefix = "settings-cat:";
    private const string SettingsBackValue = "settings-back";
    private const string SettingsMetaPrefix = "settings-meta:";
    private const string RenderPresetPrefix = "render-preset:";
    private const string RenderExtPrefix = "render-ext:";
    private const string RenderProbeDoctorValue = "render-probe:doctor";
    private string? _keyCaptureAction;
    private string? _settingsCategory;
    private Fufucode.Core.AppSettingsStore? _lazyAppSettings;
    private Fufucode.Core.Security.SecurityPolicyStore? _lazySecurityStore;
    private Fufucode.Core.FumoSettings _ephemeralFumoSettings = new();
    private Fufucode.Core.Security.SecuritySettings _ephemeralSecuritySettings = new();

    private sealed record InlineEditSession(
        string Kind,
        string Title,
        string Hint,
        string? SettingKey,
        string? ReturnQuery,
        ComposerDraftState SavedDraft,
        string? ReturnCategory = null);

    private InlineEditSession? _inlineEdit;
    internal bool IsInlineEditing => _inlineEdit is not null;

    private void BeginSettingEdit(FuiSettingDefinition definition, string returnQuery, string? returnCategory = null)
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
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginFumoSettingEdit(FuiFumoSettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentFumoSettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "fumo-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginSecuritySettingEdit(FuiSecuritySettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentSecuritySettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "security-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private Fufucode.Core.AppSettingsStore? TryGetAppSettingsStore()
    {
        if (_active is IFuiAppSettingsSession appSession)
            return appSession.AppSettings;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
            return _lazyAppSettings ??= new Fufucode.Core.AppSettingsStore(new Fufucode.Core.AppDataLayout(_dataRoot));
        return null;
    }

    private string? EffectiveDataRoot() => TryGetAppSettingsStore()?.DataRoot ?? _dataRoot;

    private Fufucode.Core.Security.SecurityPolicyStore? TryGetSecurityPolicyStore()
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        return _lazySecurityStore ??= new Fufucode.Core.Security.SecurityPolicyStore(root);
    }

    private Fufucode.Core.Security.SecuritySettings CurrentSecuritySettings()
    {
        if (TryGetSecurityPolicyStore() is { } store)
        {
            try { return store.Current; }
            catch (Fufucode.Core.Security.SecurityPolicyException) { return new Fufucode.Core.Security.SecuritySettings(); }
        }
        return _ephemeralSecuritySettings;
    }

    private bool ApplySecuritySettings(Func<Fufucode.Core.Security.SecuritySettings, Fufucode.Core.Security.SecuritySettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetSecurityPolicyStore() is { } store)
                store.Update(change);
            else
                _ephemeralSecuritySettings = change(_ephemeralSecuritySettings);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or Fufucode.Core.Security.SecurityPolicyException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private Fufucode.Core.FumoSettings CurrentFumoSettings()
    {
        if (TryGetAppSettingsStore() is { } store)
        {
            store.ReloadIfChanged();
            return store.Current.Fumo ?? new Fufucode.Core.FumoSettings();
        }
        return _ephemeralFumoSettings;
    }

    private bool ApplyFumoSettings(Func<Fufucode.Core.FumoSettings, Fufucode.Core.FumoSettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    var next = change(settings.Fumo ?? new Fufucode.Core.FumoSettings());
                    return settings with { Fumo = next == new Fufucode.Core.FumoSettings() ? null : next };
                });
            }
            else
            {
                _ephemeralFumoSettings = change(_ephemeralFumoSettings);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }

        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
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

    private void CancelInlineEdit(bool reopenSettings = true)
    {
        if (_inlineEdit is not { } edit) return;
        _inlineEdit = null;
        _composer.ImportDraft(edit.SavedDraft);
        _status = "已取消编辑";
        if (reopenSettings && edit.Kind is "setting" or "fumo-setting" or "security-setting")
            OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, edit.SettingKey);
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
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, definition.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "fumo-setting" when edit.SettingKey is { } fumoKey && FuiFumoSettingsCatalog.Find(fumoKey) is { } fumoDef:
                try
                {
                    var preview = fumoDef.Apply(CurrentFumoSettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, fumoDef.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "security-setting" when edit.SettingKey is { } secKey && FuiSecuritySettingsCatalog.Find(secKey) is { } secDef:
                try
                {
                    var preview = secDef.Apply(CurrentSecuritySettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, secDef.Key);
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
            case "render-max":
                ApplyRenderPresetAndNotify("max", reopenCategory: null);
                return;
            case "render" or "rendering" or "渲染":
                if (parts.Length == 1) OpenSettings(categoryId: "rendering");
                else ApplyRenderPresetAndNotify(parts[1], reopenCategory: null);
                return;
            case "checkpoints" or "shadow-git":
                if (parts.Length == 1) OpenSettings(categoryId: FuiFumoSettingsCatalog.CategoryId);
                else ApplyConfigSet(Fufucode.Core.SettingKeys.FumoCheckpoints, parts[1]);
                return;
            default:
                if (parts.Length == 1 && FuiFumoSettingsCatalog.IsCategoryAlias(trimmed))
                {
                    OpenSettings(categoryId: FuiFumoSettingsCatalog.CategoryId);
                    return;
                }
                if (parts.Length == 1 && FuiSecuritySettingsCatalog.IsSecurityCategoryAlias(trimmed))
                {
                    OpenSettings(categoryId: FuiSecuritySettingsCatalog.SecurityCategoryId);
                    return;
                }
                if (parts.Length == 1 && FuiSettingCatalog.FindCategory(trimmed) is { } cat)
                {
                    OpenSettings(categoryId: cat.Id);
                    return;
                }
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
                var appSettingsPath = TryGetAppSettingsStore() is { } appStore
                    ? Path.Combine(appStore.DataRoot, "settings.json")
                    : null;
                Info(FuiConfigGuide.BuildOverviewSummary(_settingsStore.Path, _settings, appSettingsPath, CurrentFumoSettings()));
                return;
            case "path":
                var copied = _clipboard.CopyText(_settingsStore.Path);
                Info($"FUI 配置文件路径：{_settingsStore.Path}" + (copied.Success ? "（已复制）" : ""));
                return;
            case "reload":
                var reloaded = _settingsStore.Reload();
                if (!reloaded.Ok) { Error(reloaded.Error ?? "配置重载失败。"); return; }
                TryGetAppSettingsStore()?.ReloadIfChanged();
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
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            Fufucode.Core.FumoSettings preview;
            try { preview = fumoDef.Apply(CurrentFumoSettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}");
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            Fufucode.Core.Security.SecuritySettings preview;
            try { preview = secDef.Apply(CurrentSecuritySettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}");
            return;
        }
        if (Fufucode.Core.Security.SecurityPolicyKeys.IsKnown(key))
        {
            Fufucode.Core.Security.SecuritySettings preview;
            try { preview = Fufucode.Core.Security.SecurityPolicyKeys.Apply(CurrentSecuritySettings(), key, value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{key}：{value}");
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

    private void OpenSettings(string query = "", string? categoryId = null, string? selectedValue = null)
    {
        var isFumoCategory = FuiFumoSettingsCatalog.IsCategoryAlias(categoryId);
        var isSecurityCategory = !isFumoCategory && FuiSecuritySettingsCatalog.IsSecurityCategoryAlias(categoryId);
        var category = !isFumoCategory && !isSecurityCategory && !string.IsNullOrWhiteSpace(categoryId)
            ? FuiSettingCatalog.FindCategory(categoryId)
            : null;
        var resolvedCategoryId = isFumoCategory
            ? FuiFumoSettingsCatalog.CategoryId
            : isSecurityCategory
                ? FuiSecuritySettingsCatalog.SecurityCategoryId
                : category?.Id;
        _settingsCategory = resolvedCategoryId;

        var title = isFumoCategory
            ? $"设置 › {FuiFumoSettingsCatalog.CategoryTitle}"
            : isSecurityCategory
                ? $"设置 › {FuiSecuritySettingsCatalog.SecurityCategoryTitle}"
                : category is not null ? $"设置 › {category.Title}" : "设置";
        var choices = isFumoCategory
            ? BuildFumoCategoryChoices()
            : isSecurityCategory
                ? BuildSecurityCategoryChoices()
                : category is not null
                    ? SettingsCategoryChoices(category)
                    : string.IsNullOrWhiteSpace(query)
                        ? SettingsHubChoices()
                        : SettingsSearchChoices();
        var footer = resolvedCategoryId is not null
            ? "←→ 滑条/选项微调 · Space 开关 · Esc/Backspace 返回设置主页"
            : "Enter 进入二级菜单 · 直接输入关键词跨分类搜索全部配置 · 再点⚙收起";

        OpenPicker("settings", title, choices, query,
            new FuiPickerOptions(
                Detail: choice => choice.Detail ??
                    (FuiSettingCatalog.Find(choice.Value) is { } definition
                        ? FuiSettingCatalog.Description(definition)
                        : FuiFumoSettingsCatalog.Find(choice.Value)?.Detail),
                GroupHeader: choice => choice.Value.StartsWith(SettingsGroupPrefix, StringComparison.Ordinal),
                PreserveOrder: true,
                Footer: footer),
            selectedValue: selectedValue);
        // OpenPicker does not know _settingsCategory; preserve it after OpenPicker's CloseCompletion/setup.
        _settingsCategory = resolvedCategoryId;
    }

    private void RefreshSettingsRootChoices()
    {
        if (_picker is null || _pickerAction != "settings" || _settingsCategory is not null) return;
        var hasQuery = !string.IsNullOrWhiteSpace(_picker.View.Query);
        _picker.ReplaceChoices(hasQuery ? SettingsSearchChoices() : SettingsHubChoices());
        Dirty = true;
    }

    private IReadOnlyList<FuiChoice> CurrentSettingsChoices()
    {
        if (_settingsCategory == FuiFumoSettingsCatalog.CategoryId)
            return BuildFumoCategoryChoices();
        if (_settingsCategory == FuiSecuritySettingsCatalog.SecurityCategoryId)
            return BuildSecurityCategoryChoices();
        if (_settingsCategory is { Length: > 0 } catId && FuiSettingCatalog.FindCategory(catId) is { } cat)
            return SettingsCategoryChoices(cat);
        if (_picker is not null && !string.IsNullOrWhiteSpace(_picker.View.Query))
            return SettingsSearchChoices();
        return SettingsHubChoices();
    }

    private IReadOnlyList<FuiChoice> SettingsHubChoices()
    {
        var categories = FuiSettingCatalog.ResolveCategories();
        var choices = new List<FuiChoice>(categories.Count + 8)
        {
            new(SettingsGroupPrefix + "分类", "设置分类")
        };
        var fumoInserted = false;
        void AddFumoAndSecurityCategories()
        {
            if (fumoInserted) return;
            fumoInserted = true;
            var secCurrent = CurrentSecuritySettings();
            var preview = $"{FuiFumoSettingsCatalog.CategoryPreview(CurrentFumoSettings())} · {FuiSecuritySettingsCatalog.KernelExtrasPreview(secCurrent)}";
            choices.Add(new(
                SettingsCategoryPrefix + FuiFumoSettingsCatalog.CategoryId,
                FuiFumoSettingsCatalog.CategoryTitle,
                preview,
                SearchText: "fumo kernel 内核 影子 git 检查点 checkpoints shell 超时 联网搜索 写入隔离 沙箱 模型授权 子代理"));
            var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? Fufucode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
            choices.Add(new(
                SettingsCategoryPrefix + FuiSecuritySettingsCatalog.SecurityCategoryId,
                FuiSecuritySettingsCatalog.SecurityCategoryTitle,
                FuiSecuritySettingsCatalog.SecurityCategoryPreview(secCurrent, alwaysAllowCount),
                SearchText: "security safety 安全 安全中心 安全策略 拦截 脱敏 注入 审计 放行"));
        }
        foreach (var cat in categories)
        {
            if (cat.Id == "keys") AddFumoAndSecurityCategories();
            var preview = FuiSettingCatalog.CategoryPreview(cat, _settings);
            choices.Add(new(
                SettingsCategoryPrefix + cat.Id,
                cat.Title,
                $"{cat.Description}\n当前：{preview}\n包含 {cat.SettingKeys.Count} 项配置 · Enter 进入二级菜单，或直接打字跨分类搜索",
                SearchText: $"{cat.Id} {cat.Title} {cat.Description}"));
        }
        AddFumoAndSecurityCategories();
        choices.Add(new(SettingsGroupPrefix + "配置管理", "配置管理"));
        choices.Add(new(SettingsMetaPrefix + "show", "查看全部生效配置", $"配置文件：{_settingsStore.Path}"));
        choices.Add(new(SettingsMetaPrefix + "reload", "从磁盘热重载配置", "外部编辑 fui/settings.json 与 settings.json 后立即热加载"));
        choices.Add(new(SettingsMetaPrefix + "reset", "恢复全部默认配置", "打开确认对话框，将全部设置与快捷键恢复默认"));
        return choices;
    }

    private IReadOnlyList<FuiChoice> BuildFumoCategoryChoices()
    {
        var current = CurrentFumoSettings();
        var sec = CurrentSecuritySettings();
        var choices = new List<FuiChoice>(FuiFumoSettingsCatalog.Definitions.Count + FuiSecuritySettingsCatalog.KernelDefinitions.Count + 8)
        {
            new(SettingsBackValue, "← 返回设置主菜单"),
            new(SettingsGroupPrefix + "运行与检查点", "运行与检查点")
        };
        foreach (var def in FuiFumoSettingsCatalog.Definitions)
            choices.Add(FuiFumoSettingsCatalog.BuildChoice(current, def));
        string? lastSection = null;
        foreach (var def in FuiSecuritySettingsCatalog.KernelDefinitions)
        {
            if (!string.Equals(lastSection, def.Section, StringComparison.Ordinal))
            {
                choices.Add(new(SettingsGroupPrefix + def.Section, def.Section));
                lastSection = def.Section;
            }
            choices.Add(FuiSecuritySettingsCatalog.BuildChoice(sec, def));
        }
        return choices;
    }

    private IReadOnlyList<FuiChoice> BuildSecurityCategoryChoices()
    {
        var sec = CurrentSecuritySettings();
        var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? Fufucode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
        var choices = new List<FuiChoice>(FuiSecuritySettingsCatalog.SecurityDefinitions.Count + 10)
        {
            new(SettingsBackValue, "← 返回设置主菜单")
        };
        string? lastSection = null;
        foreach (var def in FuiSecuritySettingsCatalog.SecurityDefinitions)
        {
            if (!string.Equals(lastSection, def.Section, StringComparison.Ordinal))
            {
                choices.Add(new(SettingsGroupPrefix + def.Section, def.Section));
                lastSection = def.Section;
            }
            choices.Add(FuiSecuritySettingsCatalog.BuildChoice(sec, def));
        }
        choices.Add(new(SettingsGroupPrefix + "规则与放行", "规则与放行"));
        choices.Add(new(FuiSecuritySettingsCatalog.ActionPrefix + "load-presets",
            $"载入常用敏感路径预设  当前 {sec.FileRules.Count} 条"));
        choices.Add(new(FuiSecuritySettingsCatalog.ActionPrefix + "clear-always-allow",
            $"清空始终允许放行表  当前 {alwaysAllowCount} 条"));
        choices.Add(new(FuiSecuritySettingsCatalog.ActionPrefix + "reset-security",
            "重置安全策略为默认"));
        return choices;
    }

    private IReadOnlyList<FuiChoice> SettingsCategoryChoices(FuiSettingCatalog.FuiSettingCategory category)
    {
        var choices = new List<FuiChoice>(category.SettingKeys.Count + 12)
        {
            new(SettingsBackValue, "← 返回设置主菜单", "按 Esc 或空搜索时按 Backspace 返回设置首页")
        };

        if (category.Id == "rendering")
        {
            choices.Add(new(SettingsGroupPrefix + "渲染预设", "渲染能力一键预设"));
            choices.AddRange(BuildRenderPresetChoices());

            choices.Add(new(SettingsGroupPrefix + "本机引擎与图表扩展", "本机引擎与图表扩展"));
            choices.AddRange(BuildRenderExtensionAndProbeChoices());

            choices.Add(new(SettingsGroupPrefix + "渲染参数", "渲染参数细调"));
            foreach (var key in category.SettingKeys)
            {
                if (FuiSettingCatalog.Find(key) is { } def)
                    choices.Add(BuildSettingChoice(def));
            }
            return choices;
        }

        string? lastGroup = null;
        foreach (var key in category.SettingKeys)
        {
            if (FuiSettingCatalog.Find(key) is not { } def) continue;
            if (!string.Equals(lastGroup, def.Group, StringComparison.Ordinal))
            {
                choices.Add(new(SettingsGroupPrefix + def.Group, def.Group));
                lastGroup = def.Group;
            }
            choices.Add(BuildSettingChoice(def));
        }
        return choices;
    }

    private IReadOnlyList<FuiChoice> SettingsSearchChoices()
    {
        var choices = new List<FuiChoice>(FuiSettingCatalog.Definitions.Count + FuiSettingCatalog.Groups.Length + 6)
        {
            new(SettingsGroupPrefix + "渲染预设", "渲染能力一键预设")
        };
        choices.AddRange(BuildRenderPresetChoices());
        foreach (var group in FuiSettingCatalog.Groups)
        {
            var definitions = FuiSettingCatalog.Definitions.Where(item => item.Group == group).ToArray();
            if (definitions.Length == 0) continue;
            choices.Add(new(SettingsGroupPrefix + group, group));
            foreach (var definition in definitions)
                choices.Add(BuildSettingChoice(definition));
        }
        foreach (var extra in FuiSettingCatalog.Definitions.Where(item => !FuiSettingCatalog.Groups.Contains(item.Group, StringComparer.Ordinal)))
            choices.Add(BuildSettingChoice(extra));
        var fumoCurrent = CurrentFumoSettings();
        choices.Add(new(SettingsGroupPrefix + FuiFumoSettingsCatalog.CategoryTitle, "FUMO 内核"));
        foreach (var def in FuiFumoSettingsCatalog.Definitions)
            choices.Add(FuiFumoSettingsCatalog.BuildChoice(fumoCurrent, def));
        var secCurrent = CurrentSecuritySettings();
        foreach (var def in FuiSecuritySettingsCatalog.KernelDefinitions)
            choices.Add(FuiSecuritySettingsCatalog.BuildChoice(secCurrent, def));
        choices.Add(new(SettingsGroupPrefix + FuiSecuritySettingsCatalog.SecurityCategoryTitle, FuiSecuritySettingsCatalog.SecurityCategoryTitle));
        foreach (var def in FuiSecuritySettingsCatalog.SecurityDefinitions)
            choices.Add(FuiSecuritySettingsCatalog.BuildChoice(secCurrent, def));
        return choices;
    }

    private FuiChoice BuildSettingChoice(FuiSettingDefinition definition)
    {
        var value = FuiSettingCatalog.GroupValue(_settings, definition);
        var editable = definition.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
        var restart = definition.RestartRequired ? " · 需新进程" : "";
        return new FuiChoice(
            definition.Key,
            $"{definition.Label}  {value}{editable}{restart}",
            FuiSettingCatalog.Description(definition),
            SearchText: $"{definition.Key} {definition.Group} {definition.Label} {value}")
        {
            Control = BuildSettingControl(_settings, definition)
        };
    }

    private IReadOnlyList<FuiChoice> BuildRenderPresetChoices()
    {
        var inactiveDiagrams = 0;
        if (_active is IFuiExtensionSession extSession)
        {
            inactiveDiagrams = extSession.Extensions.List()
                .Count(e => e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase) &&
                            (!e.Enabled || e.Phase != Fufucode.Core.Extensions.ExtensionPhase.Active));
        }
        var maxOn = FuiSettingCatalog.IsRenderMaxEnabled(_settings) && inactiveDiagrams == 0;
        var maxLabel = _job?.Id == "settings-render-ext"
            ? "◐ 一键解锁全部渲染能力  正在启用图表扩展…"
            : maxOn
                ? "● 一键解锁全部渲染能力  已全开"
                : inactiveDiagrams > 0
                    ? $"✦ 一键解锁全部渲染能力（将同步启用 {inactiveDiagrams} 项图表扩展）"
                    : "✦ 一键解锁全部渲染能力";
        return
        [
            new(RenderPresetPrefix + "max",
                maxLabel,
                "同步开启：Sixel/自动图形 + 行内高清公式 + 语义彩色公式 + TikZ 自动回退本机 TeX + 印刷标点 + 标题自动编号 + 代码行号 + OSC 8 超链接，并自动启用/重加载 Draw.io 与 PlantUML 图表扩展。",
                SearchText: "render max 解锁全部 渲染能力 sixel tikz typst drawio plantuml"),
            new(RenderPresetPrefix + "balanced",
                "◐ 平衡推荐模式",
                "日常混排推荐：自动 Sixel + 简单行内公式走 Unicode/复杂公式走图形 + 显式颜色 + TikZ 自动回退 + 代码行号。",
                SearchText: "render balanced 平衡 默认 渲染"),
            new(RenderPresetPrefix + "minimal",
                "○ 纯文本轻量模式",
                "适合极慢 SSH 或低配终端：关闭 Sixel 图形、行内纯字符公式、单色公式、关闭标点/编号修饰。",
                SearchText: "render minimal 轻量 纯文本")
        ];
    }

    private IReadOnlyList<FuiChoice> BuildRenderExtensionAndProbeChoices()
    {
        var items = new List<FuiChoice>(4);
        var updatingDiagrams = _job?.Id == "settings-render-ext";
        if (_active is IFuiExtensionSession extSession)
        {
            var diagramExts = extSession.Extensions.List()
                .Where(e => e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var ext in diagramExts)
            {
                var isActive = ext.Enabled && ext.Phase == Fufucode.Core.Extensions.ExtensionPhase.Active;
                var statusNote = updatingDiagrams
                    ? "正在启用并加载扩展…"
                    : ext.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed
                        ? $"加载失败：{ext.Error}"
                        : isActive
                            ? "已安装并激活（Space/Enter/点击开关可停用）"
                            : ext.Enabled
                                ? $"已勾选启用，状态：{ext.Phase}"
                                : "已内置安装但未启用（Space/Enter/点击开关可立即启用）";
                items.Add(new(
                    RenderExtPrefix + ext.Id,
                    $"{ext.Manifest.Name} ({ext.Id})",
                    $"{ext.Manifest.Description}\n状态：{statusNote}",
                    SearchText: $"{ext.Id} {ext.Manifest.Name} 图表 扩展 渲染")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Toggle,
                        BoolValue: ext.Enabled && ext.Phase != Fufucode.Core.Extensions.ExtensionPhase.Failed,
                        SettingKey: RenderExtPrefix + ext.Id)
                });
            }
            if (diagramExts.Length == 0)
            {
                items.Add(new(
                    RenderPresetPrefix + "max",
                    "Draw.io / PlantUML 扩展（点击重新扫描并启用）",
                    "未在扩展目录中发现 diagram.* 扩展；请确认 ext/diagram.drawio 与 ext/diagram.plantuml 已部署，或点此触发重新扫描。",
                    SearchText: "diagram drawio plantuml 扩展 扫描"));
            }
        }
        var termShort = FuiDoctor.ShortTerminalLabel(_terminal, TerminalState());
        var typstReady = TypstRaster.DetectBinary() is not null ? "已就绪" : "未安装";
        var texReady = ExternalTexRaster.DetectToolchain().IsAvailable ? "已就绪" : "未安装";
        items.Add(new(
            RenderProbeDoctorValue,
            $"✚ 能力探针  {termShort} · Typst {typstReady} · TeX {texReady}",
            "点击运行完整实时 /doctor 检查 Sixel 握手、本机 Typst/TeX 工具链与全部扩展详情。\n提示：安装 typst 可解锁 ```typst/CeTZ；安装 tectonic(或xelatex)+dvisvgm 可解锁完整 TikZ T2。",
            SearchText: "probe doctor sixel typst tex 探针 诊断"));
        return items;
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
                "auto-title-interval" => new(FuiChoiceControlKind.Slider, NumericValue: settings.AutoTitleInterval,
                    Min: 1, Max: 20, Step: 1, CoarseStep: 2,
                    ValueLabel: settings.AutoTitleInterval == 1 ? "每轮" : $"每{settings.AutoTitleInterval}轮",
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
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: _settingsCategory);
            return true;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
            return AdjustFumoSettingInline(fumoDef, direction, coarse, sliderRatio);
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
            return AdjustSecuritySettingInline(secDef, direction);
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
        if (IsSoundSettingKey(definition.Key))
            PreviewSound(definition.Read(_settings));
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustFumoSettingInline(FuiFumoSettingDefinition def, int direction, bool coarse, double? sliderRatio)
    {
        var current = CurrentFumoSettings();
        Fufucode.Core.FumoSettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = def.Apply(current, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice when def.Options.Count > 0:
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + def.Options.Count) % def.Options.Count;
                next = def.Apply(current, def.Options[nextIdx].Value);
                break;

            case FuiSettingKind.Number when FuiFumoSettingsCatalog.BuildControl(current, def) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                else
                    raw = slider.NumericValue + (coarse ? slider.CoarseStep : slider.Step) * Math.Sign(direction == 0 ? 1 : direction);
                var snapped = Math.Clamp(
                    slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                next = def.Apply(current, Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;

            default:
                return false;
        }

        if (!ApplyFumoSettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustSecuritySettingInline(FuiSecuritySettingDefinition def, int direction)
    {
        var current = CurrentSecuritySettings();
        Fufucode.Core.Security.SecuritySettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var curBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var target = direction == 0 ? !curBool : direction > 0;
                if (target == curBool) return false;
                next = def.Apply(current, target ? "true" : "false");
                break;
            case FuiSettingKind.Choice when def.Options.Count > 0:
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var step = direction == 0 ? 1 : direction > 0 ? 1 : -1;
                var nextIdx = (idx + step + def.Options.Count) % def.Options.Count;
                next = def.Apply(current, def.Options[nextIdx].Value);
                break;
            default:
                return false;
        }
        if (!ApplySecuritySettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private void HandleSecurityAction(string action, string query, string? categoryId)
    {
        switch (action)
        {
            case "load-presets":
                ApplySecuritySettings(s =>
                {
                    var existing = new HashSet<string>(s.FileRules.Select(r => r.Pattern), StringComparer.OrdinalIgnoreCase);
                    var added = Fufucode.Core.Security.SecuritySettings.SensitiveFileRulePresets
                        .Where(r => !existing.Contains(r.Pattern)).ToArray();
                    return added.Length == 0 ? s : s with { FileRules = s.FileRules.Concat(added).ToArray() };
                }, "已载入常用敏感路径预设");
                break;
            case "clear-always-allow":
                if (EffectiveDataRoot() is { Length: > 0 } root)
                {
                    Fufucode.Core.Security.ApprovalRuleStore.Clear(root);
                    Info("已清空始终允许放行表");
                }
                break;
            case "reset-security":
                ApplySecuritySettings(_ => new Fufucode.Core.Security.SecuritySettings(), "已重置安全策略为默认");
                break;
            default:
                return;
        }
        OpenSettings(query, categoryId);
    }

    private bool HandlePickerControlClick(PickerControlHit hit, int chatCol, out bool startSliderDrag, double? timestampMs = null)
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
            case PickerControlHitKind.DetailOption when hit.SettingKey.StartsWith("effort:", StringComparison.Ordinal):
                return HandleModelEffortDetailClick(hit.SettingKey["effort:".Length..], timestampMs);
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

    private void OpenBorderColor() => OpenBorderColorPaletteDialog();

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
        InvalidateWorkspaceStatusCache();
        var settings = _settings;
        var terminal = _terminal;
        var runtimeState = TerminalState();
        var environment = FuiTerminalDetector.EnvironmentDictionary();
        var projectPath = _active.Project;
        var local = new FuiDoctorLocalContext(
            SettingsPath: _settingsStore.Path,
            SettingsLoadIssue: _settingsStore.LoadIssue,
            ClipboardStatus: FuiDoctor.ProbeClipboardSummary(_clipboard),
            TranscriptLineCount: _lines.Count,
            AttachmentCount: _attachments.Count,
            ActiveAgentJobs: _agentActivity.RunningCount,
            BackgroundCommandCount: _backgroundCommands.Count);

        if (_active is IFuiDoctorSession doctorSession)
        {
            Begin("doctor", async ct =>
            {
                var live = await doctorSession.CollectDoctorSnapshotAsync(ct).ConfigureAwait(false);
                var report = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live, local);
                return new Result(Action: new(report));
            }, cancellable: true);
            return;
        }

        var syncReport = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live: null, local);
        Info(syncReport);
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

    private void SettingSelected(string key, string query, string? categoryId = null)
    {
        if (key == SettingsBackValue)
        {
            OpenSettings(selectedValue: !string.IsNullOrWhiteSpace(categoryId) ? SettingsCategoryPrefix + categoryId : null);
            return;
        }
        if (key.StartsWith(SettingsCategoryPrefix, StringComparison.Ordinal))
        {
            OpenSettings(categoryId: key[SettingsCategoryPrefix.Length..]);
            return;
        }
        if (key.StartsWith(SettingsMetaPrefix, StringComparison.Ordinal))
        {
            ApplyConfigChoice(key[SettingsMetaPrefix.Length..]);
            return;
        }
        if (key.StartsWith(RenderPresetPrefix, StringComparison.Ordinal))
        {
            ApplyRenderPresetAndNotify(key[RenderPresetPrefix.Length..], reopenCategory: categoryId ?? "rendering");
            return;
        }
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: categoryId ?? "rendering");
            return;
        }
        if (key == RenderProbeDoctorValue)
        {
            Doctor();
            return;
        }
        if (key.StartsWith(FuiSecuritySettingsCatalog.ActionPrefix, StringComparison.Ordinal))
        {
            HandleSecurityAction(key[FuiSecuritySettingsCatalog.ActionPrefix.Length..], query, categoryId);
            return;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            if (fumoDef.Kind == FuiSettingKind.Number)
            {
                BeginFumoSettingEdit(fumoDef, query, categoryId);
                return;
            }
            var preview = FuiFumoSettingsCatalog.Cycle(CurrentFumoSettings(), fumoDef);
            if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, fumoDef.Key);
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            if (secDef.Kind is FuiSettingKind.Number or FuiSettingKind.Text)
            {
                BeginSecuritySettingEdit(secDef, query, categoryId);
                return;
            }
            var preview = FuiSecuritySettingsCatalog.Cycle(CurrentSecuritySettings(), secDef);
            if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, secDef.Key);
            return;
        }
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
        if (IsSoundSettingKey(key))
        {
            OpenSoundPicker(definition, categoryId ?? "notifications");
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
                BeginSettingEdit(definition, query, categoryId);
                return;
            default:
                var next = FuiSettingCatalog.Cycle(_settings, definition);
                ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                OpenSettings(query, categoryId, definition.Key);
                return;
        }
    }

    private void ApplyRenderPresetAndNotify(string preset, string? reopenCategory)
    {
        FuiSettings next;
        try
        {
            next = FuiSettingCatalog.ApplyRenderPreset(_settings, preset);
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        var presetLabel = preset.Trim().ToLowerInvariant() switch
        {
            "max" or "full" or "all" => "已一键解锁全部渲染能力（Sixel/自动图形 · 高清行内公式 · 语义配色 · TikZ TeX 回退 · 标点/编号/行号 · OSC 8 超链接）",
            "balanced" or "default" => "已切换为平衡推荐渲染模式",
            "minimal" or "text" or "lite" => "已切换为纯文本轻量模式",
            _ => "已应用渲染预设"
        };
        ApplySettings(next, presetLabel, preserveScroll: true);

        var isMax = preset.Trim().ToLowerInvariant() is "max" or "full" or "all";
        if (isMax && _active is IFuiExtensionSession extSession)
        {
            var listedDiagrams = extSession.Extensions.List()
                .Where(e => e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var needsExtensionWork = listedDiagrams.Length == 0 ||
                listedDiagrams.Any(e => !e.Enabled || e.Phase != Fufucode.Core.Extensions.ExtensionPhase.Active);
            if (needsExtensionWork && _job is null)
            {
                Begin("settings-render-ext", async ct =>
                {
                    if (listedDiagrams.Length == 0)
                        await extSession.Extensions.RescanAsync(ct).ConfigureAwait(false);
                    var targets = extSession.Extensions.List()
                        .Where(e => e.Id.StartsWith("diagram.", StringComparison.OrdinalIgnoreCase) &&
                                    (!e.Enabled || e.Phase != Fufucode.Core.Extensions.ExtensionPhase.Active))
                        .ToArray();
                    if (targets.Length == 0)
                    {
                        return new Result(Action: new("未在扩展根目录找到可启用的 diagram.* 扩展（请确认 ext/diagram.drawio 与 ext/diagram.plantuml 已部署）。"));
                    }
                    var activeNames = new List<string>(targets.Length);
                    var failedNotes = new List<string>();
                    foreach (var ext in targets)
                    {
                        await extSession.Extensions.SetEnabledAsync(ext.Id, true, ct).ConfigureAwait(false);
                        var after = extSession.Extensions.Status(ext.Id);
                        if (after?.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed)
                        {
                            await extSession.Extensions.RetryAsync(ext.Id, ct).ConfigureAwait(false);
                            after = extSession.Extensions.Status(ext.Id);
                        }
                        if (after?.Phase == Fufucode.Core.Extensions.ExtensionPhase.Active)
                            activeNames.Add(ext.Id);
                        else
                            failedNotes.Add($"{ext.Id}({after?.Error ?? after?.Phase.ToString() ?? "未知状态"})");
                    }
                    var parts = new List<string>(2);
                    if (activeNames.Count > 0) parts.Add($"已同步启用图表扩展：{string.Join("、", activeNames)}");
                    if (failedNotes.Count > 0) parts.Add($"启用异常：{string.Join("；", failedNotes)}");
                    return new Result(Action: new(string.Join(" · ", parts)));
                }, cancellable: true);
            }
        }

        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderPresetPrefix + preset.Trim().ToLowerInvariant());
    }

    private void ToggleRenderExtension(string extensionId, string? reopenCategory)
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            Error("当前会话未挂载扩展运行时。");
            return;
        }
        var current = extSession.Extensions.Status(extensionId);
        if (current is null)
        {
            Error($"未找到扩展：{extensionId}");
            return;
        }
        var targetEnable = !(current.Enabled && current.Phase != Fufucode.Core.Extensions.ExtensionPhase.Failed);
        if (_job is not null)
        {
            Error("上一项操作尚未结束。");
            return;
        }
        Begin("settings-render-ext", async ct =>
        {
            await extSession.Extensions.SetEnabledAsync(extensionId, targetEnable, ct).ConfigureAwait(false);
            if (targetEnable && current.Phase == Fufucode.Core.Extensions.ExtensionPhase.Failed)
                await extSession.Extensions.RetryAsync(extensionId, ct).ConfigureAwait(false);
            var label = $"{current.Manifest.Name} ({extensionId}) 已{(targetEnable ? "启用" : "停用")}";
            return new Result(Action: new(label));
        }, cancellable: true);
        if (reopenCategory is not null)
            OpenSettings(categoryId: reopenCategory, selectedValue: RenderExtPrefix + extensionId);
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

    private static bool IsSoundSettingKey(string key) =>
        key is "sound-complete" or "sound-attention" or "sound-error" or "sound-background";

    private void OpenSoundPicker(FuiSettingDefinition definition, string? returnCategory)
    {
        var current = definition.Read(_settings);
        var choices = FuiAudioPlayer.Presets.Select(preset =>
        {
            var isCur = string.Equals(preset.Id, current, StringComparison.OrdinalIgnoreCase);
            var label = isCur ? $"● {preset.Label} ({preset.Id}) · 当前" : $"○ {preset.Label} ({preset.Id})";
            return new FuiChoice(preset.Id, label, preset.Description, SearchText: $"{preset.Id} {preset.Label} {preset.Description}");
        }).ToArray();
        _settingsCategory = returnCategory;
        OpenPicker("sound-pick:" + definition.Key, $"{definition.Label}（点击或移动即可试听）", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 移动试听 · 点击/Space 试听 · Enter 保存并返回 · Esc 取消"),
            selectedValue: current);
    }

    private void ApplySoundPickerChoice(string settingKey, string presetId)
    {
        if (FuiSettingCatalog.Find(settingKey) is not { } definition) return;
        var next = FuiSettingCatalog.Set(_settings, definition, presetId);
        ApplySettings(next, null);
        PreviewSound(presetId);
        _status = $"{definition.Label}：{FuiAudioPlayer.LabelFor(presetId)}";
        OpenSettings(categoryId: "notifications", selectedValue: settingKey);
    }

    private void MaybePreviewSelectedSound()
    {
        if (_picker is not null && _pickerAction is { Length: > 0 } act &&
            act.StartsWith("sound-pick:", StringComparison.Ordinal) &&
            _picker.Current is { } current)
        {
            PreviewSound(current.Value);
        }
    }

    private void PreviewSound(string? timbreId)
    {
        if (string.IsNullOrWhiteSpace(timbreId) || string.Equals(timbreId, FuiAudioPlayer.OffId, StringComparison.OrdinalIgnoreCase))
            return;
        try { _soundPlayer?.Invoke(timbreId, false); }
        catch (Exception) { }
    }

    private string ProjectShortName()
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        return string.IsNullOrWhiteSpace(name) ? _active.Project : name;
    }

    private void PlayNotificationSound(FuiNotificationEventKind kind, bool synchronous = false)
    {
        var timbre = FuiAudioPlayer.SoundIdFor(_settings, kind);
        if (timbre == FuiAudioPlayer.OffId) return;
        if (FuiTerminalDetector.NotificationsDisabled(FuiTerminalDetector.EnvironmentDictionary())) return;
        var now = Environment.TickCount64;
        if (_lastSoundTickByKind.TryGetValue(kind, out var last) && now - last < 1200)
            return;
        _lastSoundTickByKind[kind] = now;
        try { _soundPlayer?.Invoke(timbre, synchronous); }
        catch (Exception) { }
    }

    private void NotifyEvent(FuiNotificationEventKind kind, string body)
    {
        PlayNotificationSound(kind);
        try { _notification?.Invoke(_settings, "FUI", body); }
        catch (Exception)
        {
            // Notification delivery never changes the turn outcome or interrupts the UI loop.
        }
    }

    private void NotifyTurn(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome is not (FuiTurnOutcome.Completed or FuiTurnOutcome.Failed)) return;
        var project = ProjectShortName();
        var body = turn.Outcome == FuiTurnOutcome.Completed
            ? $"{project} · 回合已完成"
            : $"{project} · 回合失败" +
              (string.IsNullOrWhiteSpace(turn.Summary) ? "" : " · " + TerminalText.SingleLine(turn.Summary));
        var kind = turn.Outcome == FuiTurnOutcome.Completed
            ? FuiNotificationEventKind.Complete
            : FuiNotificationEventKind.Error;
        NotifyEvent(kind, body);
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
