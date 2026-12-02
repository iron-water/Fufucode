using System.Globalization;
using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

internal static class FuiPluginsWorkbench
{
    internal const string Title = "插件管理";
    internal const string ListFooter = "↑↓ 选择 · Enter 详情 · Esc 关闭";
    internal const string DetailFooter = "↑↓ 选择 · Space 切换 · Enter 执行 · Esc 关闭";
    internal const string PanelFooter = "↑↓ 选择 · Enter 执行/查看 · Esc 关闭";
    internal const string ChoiceFooter = "↑↓ 选择 · Enter 应用 · Esc 关闭";
    internal const string EmptyUnavailable = "当前会话未提供插件管理能力。";
    internal const string EmptyPlugins = "当前没有可显示的插件条目。";

    internal enum PluginGroupKind
    {
        Enabled,
        EnabledHostViewOnly,
        Disabled,
        NotInstalled,
        LoadError
    }

    internal sealed record PluginEntry(
        PluginDefinition Definition,
        PluginState State,
        PluginRuntimeSnapshot? Snapshot,
        string? LoadError,
        bool IsHostViewOnly,
        bool HasPhysicalPayload,
        bool HasDistributionPayload,
        IReadOnlyList<PluginSettingsSection> SettingsSections,
        IReadOnlyList<PluginDataPanel> DataPanels)
    {
        internal bool IsInstalled => State.IsInstalled;
        internal bool IsEnabled => State.IsEnabled;
        internal bool CanInstall => !IsInstalled && (Definition.IsEmbedded || HasDistributionPayload);
        internal bool CanUpdate => IsInstalled && !Definition.IsCoreBuiltin && !Definition.IsEmbedded && HasDistributionPayload;
        internal bool CanEnable => IsInstalled && !IsEnabled;
        internal bool CanDisable => IsInstalled && IsEnabled && !Definition.IsCoreBuiltin;
        internal bool CanUninstall => IsInstalled && !Definition.IsCoreBuiltin;

        internal PluginGroupKind Group =>
            !string.IsNullOrWhiteSpace(LoadError) ? PluginGroupKind.LoadError
            : IsInstalled && IsEnabled && IsHostViewOnly ? PluginGroupKind.EnabledHostViewOnly
            : IsInstalled && IsEnabled ? PluginGroupKind.Enabled
            : IsInstalled ? PluginGroupKind.Disabled
            : PluginGroupKind.NotInstalled;

        internal string StatusBadge => Group switch
        {
            PluginGroupKind.LoadError => "加载异常",
            PluginGroupKind.EnabledHostViewOnly => "已启用 · 仅桌面端",
            PluginGroupKind.Enabled when Definition.IsCoreBuiltin => "已启用 · 核心内置",
            PluginGroupKind.Enabled => "已启用",
            PluginGroupKind.Disabled => "已停用",
            PluginGroupKind.NotInstalled when CanInstall => "未安装 · 可安装",
            _ => "未安装 · 缺载荷"
        };
    }

    internal static IReadOnlyList<PluginEntry> InspectAll(PluginPackageManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var snapshots = manager.GetActivePluginSnapshots()
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var hostViewOnlyIds = manager.GetHostViewOnlyPluginIds()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var entries = new List<PluginEntry>(PluginMarketplaceCatalog.All.Count);
        foreach (var def in PluginMarketplaceCatalog.All)
        {
            if (!PluginPackageManager.IsOffered(def, manager.Layout.Root))
                continue;
            entries.Add(InspectCore(manager, def, snapshots, hostViewOnlyIds));
        }
        return entries;
    }

    internal static PluginEntry? InspectOne(PluginPackageManager manager, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(manager);
        if (string.IsNullOrWhiteSpace(pluginId)) return null;
        var def = PluginMarketplaceCatalog.Find(pluginId.Trim());
        if (def is null) return null;

        var snapshots = manager.GetActivePluginSnapshots()
            .ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var hostViewOnlyIds = manager.GetHostViewOnlyPluginIds()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return InspectCore(manager, def, snapshots, hostViewOnlyIds);
    }

    private static PluginEntry InspectCore(
        PluginPackageManager manager,
        PluginDefinition def,
        IReadOnlyDictionary<string, PluginRuntimeSnapshot> snapshots,
        HashSet<string> hostViewOnlyIds)
    {
        var state = manager.StateStore.GetState(def.Id);
        snapshots.TryGetValue(def.Id, out var snapshot);
        var isHostViewOnly = state.IsInstalled && state.IsEnabled &&
            (snapshot?.IsHostViewOnly == true || hostViewOnlyIds.Contains(def.Id));
        var hasPhysical = def.IsCoreBuiltin || def.IsEmbedded || manager.HasPhysicalPayload(def.Id);
        var hasDistribution = !def.IsCoreBuiltin && !def.IsEmbedded &&
            PluginPackageManager.FindDistributionPayload(def.Id, manager.Layout.Root) is not null;
        var loadError = state.IsInstalled && state.IsEnabled && snapshot is null &&
            manager.LoadErrors.TryGetValue(def.Id, out var err) && !string.IsNullOrWhiteSpace(err)
            ? err
            : null;
        var settings = PluginSettingsRegistry.GetForPlugin(def.Id);
        var panels = PluginDataPanelRegistry.GetForPlugin(def.Id);
        return new PluginEntry(def, state, snapshot, loadError, isHostViewOnly, hasPhysical, hasDistribution, settings, panels);
    }

    internal static IReadOnlyList<FuiChoice> BuildListChoices(PluginPackageManager manager)
    {
        var entries = InspectAll(manager);
        if (entries.Count == 0) return [];

        var groups = new (PluginGroupKind Kind, string Label)[]
        {
            (PluginGroupKind.Enabled, "已启用"),
            (PluginGroupKind.EnabledHostViewOnly, "已启用 · 仅桌面端"),
            (PluginGroupKind.Disabled, "已停用"),
            (PluginGroupKind.NotInstalled, "未安装"),
            (PluginGroupKind.LoadError, "加载异常")
        };

        var choices = new List<FuiChoice>(entries.Count + groups.Length);
        foreach (var (kind, label) in groups)
        {
            var items = entries.Where(e => e.Group == kind)
                .OrderByDescending(e => kind == PluginGroupKind.NotInstalled && e.CanInstall)
                .ThenBy(e => e.Definition.Category)
                .ThenBy(e => e.Definition.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (items.Length == 0) continue;

            choices.Add(FuiChoiceGroups.Header($"{label} · {items.Length}"));
            foreach (var entry in items)
            {
                var glyph = StateGlyph(entry.Group, entry.CanInstall);
                var def = entry.Definition;
                choices.Add(new FuiChoice(
                    def.Id,
                    $"{glyph} {def.Name} · {entry.StatusBadge}",
                    BuildSummaryDetail(entry),
                    SearchText: $"{def.Id}\n{def.Name}\n{entry.StatusBadge}\n{CategoryLabel(def.Category)}"));
            }
        }
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildDetailChoices(PluginEntry entry)
    {
        var def = entry.Definition;
        var choices = new List<FuiChoice>();
        var summary = BuildSummaryDetail(entry);

        choices.Add(FuiChoiceGroups.Header("概况"));
        choices.Add(new FuiChoice(
            "info",
            $"状态  {entry.StatusBadge}",
            summary,
            SearchText: $"{def.Id}\n{def.Name}\n{entry.StatusBadge}"));

        if (!string.IsNullOrWhiteSpace(entry.LoadError))
        {
            choices.Add(new FuiChoice(
                "error",
                $"异常  {TerminalText.SingleLine(entry.LoadError)}",
                entry.LoadError,
                SearchText: entry.LoadError));
        }

        var actions = new List<FuiChoice>(4);
        if (entry.CanEnable) actions.Add(new("action:enable", "▸ 启用", $"启用 {def.Name} ({def.Id})\n{summary}"));
        if (entry.CanDisable) actions.Add(new("action:disable", "▸ 停用", $"停用 {def.Name} ({def.Id})\n{summary}"));
        if (entry.CanInstall) actions.Add(new("action:install", "▸ 安装", $"安装 {def.Name} ({def.Id})\n{summary}"));
        if (entry.CanUpdate) actions.Add(new("action:update", "▸ 更新", $"更新 {def.Name} ({def.Id})\n{summary}"));
        if (entry.CanUninstall) actions.Add(new("action:uninstall", "▸ 卸载", $"卸载 {def.Name} ({def.Id})\n{summary}"));

        if (actions.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header("操作"));
            choices.AddRange(actions);
        }

        foreach (var section in entry.SettingsSections)
        {
            if (section.Fields.Count == 0) continue;
            choices.Add(FuiChoiceGroups.Header($"设置 · {section.Title}"));
            foreach (var field in section.Fields)
                choices.Add(BuildSettingChoice(section, field));
        }

        if (entry.DataPanels.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"面板 · {entry.DataPanels.Count}"));
            foreach (var panel in entry.DataPanels)
            {
                choices.Add(new FuiChoice(
                    "panel:" + panel.PanelId,
                    $"◫ {panel.Title}",
                    $"面板  {panel.PanelId}",
                    SearchText: $"{panel.PanelId}\n{panel.Title}"));
            }
        }

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new FuiChoice("back", "← 插件列表", $"返回 {Title}"));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildPanelChoices(
        PluginEntry entry,
        PluginDataPanel panel,
        out PluginDataPanelSnapshot snapshot)
    {
        snapshot = panel.BuildSnapshot()
            ?? new PluginDataPanelSnapshot(panel.Title, [], [], []);

        var choices = new List<FuiChoice>();
        if (snapshot.Metrics.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"指标 · {snapshot.Metrics.Count}"));
            for (var i = 0; i < snapshot.Metrics.Count; i++)
            {
                var metric = snapshot.Metrics[i];
                choices.Add(new FuiChoice(
                    $"metric:{i}",
                    $"{metric.Label}  {metric.Value}",
                    $"{metric.Label}: {metric.Value}",
                    SearchText: $"{metric.Label} {metric.Value}"));
            }
        }

        if (snapshot.Rows.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"记录 · {snapshot.Rows.Count}"));
            for (var i = 0; i < snapshot.Rows.Count; i++)
            {
                var row = snapshot.Rows[i];
                choices.Add(new FuiChoice(
                    $"row:{i}",
                    TerminalText.SingleLine(row),
                    row,
                    SearchText: row));
            }
        }

        if (snapshot.Actions.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"动作 · {snapshot.Actions.Count}"));
            foreach (var action in snapshot.Actions)
            {
                choices.Add(new FuiChoice(
                    "action:" + action.Id,
                    $"▸ {action.Label}",
                    $"动作  {action.Id}",
                    SearchText: $"{action.Id}\n{action.Label}"));
            }
        }

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new FuiChoice("refresh", "↻ 刷新快照", $"{panel.Title} · {panel.PanelId}"));
        choices.Add(new FuiChoice("back", $"← 返回 {entry.Definition.Name}", entry.Definition.Id));
        return choices;
    }

    internal static string SettingKey(PluginSettingsSection section, PluginSettingField field) =>
        $"setting:{section.Namespace}.{field.Key}";

    internal static bool TryFindSetting(
        PluginEntry entry,
        string choiceValue,
        out PluginSettingsSection section,
        out PluginSettingField field)
    {
        foreach (var sec in entry.SettingsSections)
        {
            foreach (var f in sec.Fields)
            {
                if (string.Equals(SettingKey(sec, f), choiceValue, StringComparison.OrdinalIgnoreCase))
                {
                    section = sec;
                    field = f;
                    return true;
                }
            }
        }
        section = null!;
        field = null!;
        return false;
    }

    internal static string ExecuteLifecycleAction(
        PluginPackageManager manager,
        Action? refreshTools,
        string verb,
        string rawPluginId)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var id = ResolvePluginId(rawPluginId);
        var def = PluginMarketplaceCatalog.Find(id)!;
        var state = manager.StateStore.GetState(def.Id);

        switch (verb.ToLowerInvariant())
        {
            case "install":
                if (def.IsCoreBuiltin)
                    throw new InvalidOperationException($"核心内置组件 '{def.Name}' ({def.Id}) 不可安装。");
                if (!PluginPackageManager.IsOffered(def, manager.Layout.Root))
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 在当前构建未提供分发载荷。");
                if (state.IsInstalled)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 已安装。");
                if (!def.IsEmbedded && PluginPackageManager.FindDistributionPayload(def.Id, manager.Layout.Root) is null)
                    throw new FileNotFoundException($"插件 '{def.Name}' ({def.Id}) 缺少分发载荷，无法安装。");
                manager.InstallPackage(def.Id);
                break;

            case "update":
                if (def.IsCoreBuiltin || def.IsEmbedded)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 不支持更新操作。");
                if (!state.IsInstalled)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 尚未安装。");
                if (PluginPackageManager.FindDistributionPayload(def.Id, manager.Layout.Root) is null)
                    throw new FileNotFoundException($"插件 '{def.Name}' ({def.Id}) 缺少分发载荷，无法更新。");
                manager.UpdatePackage(def.Id);
                break;

            case "enable":
                if (!state.IsInstalled)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 尚未安装，无法启用。");
                if (state.IsEnabled &&
                    (def.IsCoreBuiltin || def.IsEmbedded ||
                     manager.GetActivePluginSnapshots().Any(s => string.Equals(s.Id, def.Id, StringComparison.OrdinalIgnoreCase))))
                {
                    return $"插件已处于启用状态：{def.Name} ({def.Id})";
                }
                manager.SetPackageEnabled(def.Id, true);
                break;

            case "disable":
                if (def.IsCoreBuiltin)
                    throw new InvalidOperationException($"核心内置组件 '{def.Name}' ({def.Id}) 不可禁用。");
                if (!state.IsInstalled)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 尚未安装。");
                if (!state.IsEnabled)
                    return $"插件已处于停用状态：{def.Name} ({def.Id})";
                manager.SetPackageEnabled(def.Id, false);
                break;

            case "uninstall":
                if (def.IsCoreBuiltin)
                    throw new InvalidOperationException($"核心内置组件 '{def.Name}' ({def.Id}) 不可卸载。");
                if (!state.IsInstalled)
                    throw new InvalidOperationException($"插件 '{def.Name}' ({def.Id}) 尚未安装。");
                manager.UninstallPackage(def.Id);
                break;

            default:
                throw new ArgumentException($"未知插件操作：{verb}");
        }

        refreshTools?.Invoke();
        var updated = InspectOne(manager, def.Id);
        return FormatLifecycleNotice(verb, def, updated);
    }

    internal static string ResolvePluginId(string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            throw new ArgumentException("缺少插件 ID。");
        var trimmed = rawId.Trim();
        var def = PluginMarketplaceCatalog.Find(trimmed)
            ?? throw new ArgumentException($"未知插件 '{trimmed}'。");
        return def.Id;
    }

    internal static string ValidateSettingValue(PluginSettingField field, string rawValue)
    {
        ArgumentNullException.ThrowIfNull(field);
        var value = rawValue ?? "";
        if (field.Kind == PluginSettingFieldKind.Number)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                double.IsNaN(parsed) || double.IsInfinity(parsed))
            {
                throw new ArgumentException($"'{field.Label}' 需要有效数值：{value}");
            }
            if (field.Min is { } min && parsed < min)
                throw new ArgumentException($"'{field.Label}' 不能小于 {FormatNumber(min)}。");
            if (field.Max is { } max && parsed > max)
                throw new ArgumentException($"'{field.Label}' 不能大于 {FormatNumber(max)}。");
        }
        return value;
    }

    internal static string ReadSettingDisplay(PluginSettingField field)
    {
        var raw = ReadSettingRaw(field, out var err);
        if (err is not null) return $"读取失败 ({err})";
        return field.Kind == PluginSettingFieldKind.Toggle
            ? (IsTruthy(raw) ? "开" : "关")
            : raw;
    }

    internal static string ReadSettingRaw(PluginSettingField field, out string? error)
    {
        try
        {
            error = null;
            return field.ReadValue() ?? "";
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return "";
        }
    }

    internal static bool IsTruthy(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);

    internal static string FormatRange(PluginSettingField field)
    {
        var parts = new List<string>(2);
        if (field.Min is not null || field.Max is not null)
        {
            var lo = field.Min is { } min ? FormatNumber(min) : "-∞";
            var hi = field.Max is { } max ? FormatNumber(max) : "+∞";
            parts.Add($"{lo}..{hi}");
        }
        if (field.Step is { } step)
            parts.Add($"步长 {FormatNumber(step)}");
        return string.Join(" · ", parts);
    }

    internal static string BuildSummaryDetail(PluginEntry entry)
    {
        var def = entry.Definition;
        var lines = new List<string>
        {
            $"名称  {def.Name}",
            $"标识  {def.Id}",
            $"状态  {entry.StatusBadge}",
            $"版本  {def.Version} · 分类 {CategoryLabel(def.Category)} · 作者 {def.Author}"
        };

        var settingCount = entry.SettingsSections.Sum(s => s.Fields.Count);
        var panelCount = entry.DataPanels.Count;

        if (entry.IsHostViewOnly)
        {
            lines.Add("宿主  仅桌面端视图适配器（FUI 未加载）");
            if (settingCount > 0 || panelCount > 0)
                lines.Add($"扩展  设置 {settingCount} · 面板 {panelCount}");
        }
        else if (entry.Snapshot is { } snap)
        {
            var contribs = new List<string>();
            if (snap.HasPageContribution) contribs.Add("页面");
            if (snap.HasComposerContribution) contribs.Add("输入栏");
            var extra = contribs.Count == 0 ? "" : " · " + string.Join("/", contribs);
            lines.Add($"能力  工具 {snap.ToolCount} · 设置 {settingCount} · 面板 {panelCount}{extra}");
        }
        else if (!entry.IsInstalled)
        {
            var payload = def.IsEmbedded ? "内嵌" : entry.HasDistributionPayload ? "可安装" : "缺载荷";
            lines.Add($"载荷  {payload}");
        }
        else
        {
            var payload = entry.HasPhysicalPayload ? "已安装" : "缺载荷";
            lines.Add($"载荷  {payload} · 设置 {settingCount} · 面板 {panelCount}");
        }

        if (!string.IsNullOrWhiteSpace(entry.LoadError))
            lines.Add($"异常  {entry.LoadError}");

        if (def.RequiredPermissions.Count > 0)
            lines.Add($"权限  {string.Join(" · ", def.RequiredPermissions)}");

        return string.Join('\n', lines);
    }

    private static FuiChoice BuildSettingChoice(PluginSettingsSection section, PluginSettingField field)
    {
        var raw = ReadSettingRaw(field, out var readError);
        var settingKey = SettingKey(section, field);
        var boolVal = IsTruthy(raw);
        var display = readError is not null
            ? "读取失败"
            : field.Kind == PluginSettingFieldKind.Toggle
                ? (boolVal ? "开" : "关")
                : raw;
        var editable = field.Kind is PluginSettingFieldKind.Number or PluginSettingFieldKind.Text ? " ✎" : "";

        FuiChoiceControl? control = field.Kind switch
        {
            PluginSettingFieldKind.Toggle when readError is null =>
                new(FuiChoiceControlKind.Toggle, BoolValue: boolVal, SettingKey: settingKey),
            PluginSettingFieldKind.Choice when readError is null && field.Choices is { Count: > 0 } =>
                new(FuiChoiceControlKind.Choice, ValueLabel: raw, SettingKey: settingKey),
            _ => null
        };

        var detailLines = new List<string>
        {
            $"键  {section.Namespace}.{field.Key}",
            $"类型  {FieldKindLabel(field.Kind)}",
            $"当前  {(readError is not null ? readError : display)}"
        };
        if (field.Choices is { Count: > 0 })
            detailLines.Add($"可选  {string.Join(" · ", field.Choices)}");
        var range = FormatRange(field);
        if (range.Length > 0)
            detailLines.Add($"范围  {range}");

        return new FuiChoice(
            settingKey,
            $"{field.Label}  {display}{editable}",
            string.Join('\n', detailLines),
            SearchText: $"{section.Title}\n{section.Namespace}\n{field.Key}\n{field.Label}\n{display}")
        {
            Control = control
        };
    }

    private static string FormatLifecycleNotice(string verb, PluginDefinition def, PluginEntry? updated)
    {
        if (updated is { LoadError.Length: > 0 })
            return $"{def.Name} ({def.Id}) 加载异常：{updated.LoadError}";

        var verbLabel = verb.ToLowerInvariant() switch
        {
            "install" => "已安装",
            "update" => "已更新",
            "enable" => "已启用",
            "disable" => "已停用",
            "uninstall" => "已卸载",
            _ => verb
        };
        if (updated is { IsHostViewOnly: true })
            return $"{verbLabel}（仅桌面端 · FUI 未加载视图适配器）：{def.Name} ({def.Id})";
        return $"{verbLabel}：{def.Name} ({def.Id})";
    }

    private static string StateGlyph(PluginGroupKind group, bool canInstall) => group switch
    {
        PluginGroupKind.Enabled => "●",
        PluginGroupKind.EnabledHostViewOnly => "◈",
        PluginGroupKind.Disabled => "○",
        PluginGroupKind.NotInstalled when canInstall => "◌",
        PluginGroupKind.NotInstalled => "·",
        PluginGroupKind.LoadError => "×",
        _ => "·"
    };

    private static string CategoryLabel(PluginCategory category) => category switch
    {
        PluginCategory.BackendEngine => "后端引擎",
        PluginCategory.AgentCapability => "智能体能力",
        PluginCategory.Service => "后台服务",
        PluginCategory.Automation => "自动化",
        PluginCategory.Theme => "皮肤主题",
        PluginCategory.ToolExtension => "工具扩展",
        _ => category.ToString()
    };

    private static string FieldKindLabel(PluginSettingFieldKind kind) => kind switch
    {
        PluginSettingFieldKind.Toggle => "开关",
        PluginSettingFieldKind.Choice => "单选",
        PluginSettingFieldKind.Number => "数值",
        PluginSettingFieldKind.Text => "文本",
        _ => kind.ToString()
    };

    private static string FormatNumber(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);
}
