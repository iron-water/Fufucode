using System.Globalization;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal static class FuiExtensionsWorkbench
{
    internal const string Title = "扩展管理";
    internal const string ListFooter = "↑↓ 选择 · Enter 详情 · Esc 关闭";
    internal const string DetailFooter = "↑↓ 选择 · Space 切换 · Enter 执行 · Esc 关闭";
    internal const string PanelFooter = "↑↓ 选择 · Enter 执行/查看 · Esc 关闭";
    internal const string ChoiceFooter = "↑↓ 选择 · Enter 应用 · Esc 关闭";
    internal const string EmptyUnavailable = "当前会话未提供扩展管理能力。";
    internal const string EmptyExtensions = "当前没有可显示的扩展条目。";

    internal enum ExtensionGroupKind
    {
        Active,
        Waiting,
        DesktopOnly,
        Disabled,
        Failed
    }

    internal sealed record ExtensionEntry(
        ExtensionStatus Status,
        int ToolCount,
        IReadOnlyList<ExtensionSettingsSection> SettingsSections,
        IReadOnlyList<ExtensionPanel> Panels)
    {
        internal ExtensionManifest Manifest => Status.Manifest;
        internal string Id => Status.Id;
        internal bool IsEnabled => Status.Enabled;
        internal bool IsDesktopOnly => !Status.Offered;
        internal string? Error => Status.Error;
        internal bool CanEnable => !Status.Enabled;
        internal bool CanDisable => Status.Enabled;
        internal bool CanReset => Status.ExplicitChoice;
        internal bool CanRetry => Status.Phase == ExtensionPhase.Failed;

        internal ExtensionGroupKind Group => Status.Phase switch
        {
            ExtensionPhase.Failed => ExtensionGroupKind.Failed,
            ExtensionPhase.Active => ExtensionGroupKind.Active,
            ExtensionPhase.Waiting => ExtensionGroupKind.Waiting,
            ExtensionPhase.Unavailable => ExtensionGroupKind.DesktopOnly,
            _ => ExtensionGroupKind.Disabled
        };

        internal string StatusBadge => Status.Phase switch
        {
            ExtensionPhase.Failed => "加载异常",
            ExtensionPhase.Active => "已启用",
            ExtensionPhase.Waiting => "等待依赖",
            ExtensionPhase.Unavailable => Status.Enabled ? "已启用 · 仅桌面端" : "已停用 · 仅桌面端",
            _ => "已停用"
        };
    }

    internal static IReadOnlyList<ExtensionEntry> InspectAll(ExtensionRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var toolCounts = runtime.Tools.ByExtension
            .GroupBy(item => item.ExtensionId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return runtime.List()
            .Select(status => new ExtensionEntry(
                status,
                toolCounts.GetValueOrDefault(status.Id),
                runtime.Settings.For(status.Id),
                runtime.Panels.For(status.Id)))
            .ToArray();
    }

    internal static ExtensionEntry? InspectOne(ExtensionRuntime runtime, string extensionId)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (string.IsNullOrWhiteSpace(extensionId)) return null;
        var status = runtime.Status(extensionId.Trim());
        if (status is null) return null;
        var toolCount = runtime.Tools.ByExtension.Count(item =>
            string.Equals(item.ExtensionId, status.Id, StringComparison.OrdinalIgnoreCase));
        return new ExtensionEntry(
            status,
            toolCount,
            runtime.Settings.For(status.Id),
            runtime.Panels.For(status.Id));
    }

    internal static IReadOnlyList<FuiChoice> BuildListChoices(ExtensionRuntime runtime)
    {
        var entries = InspectAll(runtime);
        var scanErrors = runtime.Catalog.Errors;
        if (entries.Count == 0 && scanErrors.Count == 0) return [];

        var groups = new (ExtensionGroupKind Kind, string Label)[]
        {
            (ExtensionGroupKind.Active, "已启用"),
            (ExtensionGroupKind.Waiting, "等待依赖"),
            (ExtensionGroupKind.DesktopOnly, "仅桌面端"),
            (ExtensionGroupKind.Disabled, "已停用"),
            (ExtensionGroupKind.Failed, "加载异常")
        };

        var choices = new List<FuiChoice>(entries.Count + scanErrors.Count + groups.Length + 1);
        foreach (var (kind, label) in groups)
        {
            var items = entries.Where(e => e.Group == kind)
                .OrderBy(e => e.Manifest.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Manifest.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (items.Length == 0) continue;

            choices.Add(FuiChoiceGroups.Header($"{label} · {items.Length}"));
            foreach (var entry in items)
            {
                var glyph = StateGlyph(entry.Group, entry.IsEnabled);
                var manifest = entry.Manifest;
                choices.Add(new FuiChoice(
                    manifest.Id,
                    $"{glyph} {manifest.Name} · {entry.StatusBadge}",
                    BuildSummaryDetail(entry),
                    SearchText: $"{manifest.Id}\n{manifest.Name}\n{entry.StatusBadge}\n{CategoryLabel(manifest.Category)}"));
            }
        }

        if (scanErrors.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"清单异常 · {scanErrors.Count}"));
            foreach (var err in scanErrors)
            {
                var slug = Path.GetFileName(err.Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                choices.Add(new FuiChoice(
                    "scan-error:" + err.Directory,
                    $"× {slug} · 清单无效",
                    $"目录  {err.Directory}\n异常  {err.Error}",
                    SearchText: $"{slug}\n{err.Directory}\n{err.Error}"));
            }
        }

        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildDetailChoices(ExtensionEntry entry)
    {
        var manifest = entry.Manifest;
        var choices = new List<FuiChoice>();
        var summary = BuildSummaryDetail(entry);

        choices.Add(FuiChoiceGroups.Header("概况"));
        choices.Add(new FuiChoice(
            "info",
            $"状态  {entry.StatusBadge}",
            summary,
            SearchText: $"{manifest.Id}\n{manifest.Name}\n{entry.StatusBadge}"));

        if (!string.IsNullOrWhiteSpace(entry.Error))
        {
            choices.Add(new FuiChoice(
                "error",
                $"异常  {TerminalText.SingleLine(entry.Error)}",
                entry.Error,
                SearchText: entry.Error));
        }

        var actions = new List<FuiChoice>(4);
        if (entry.CanEnable) actions.Add(new("action:enable", "▸ 启用", $"启用 {manifest.Name} ({manifest.Id})\n{summary}"));
        if (entry.CanDisable) actions.Add(new("action:disable", "▸ 停用", $"停用 {manifest.Name} ({manifest.Id})\n{summary}"));
        if (entry.CanRetry) actions.Add(new("action:retry", "▸ 重试激活", $"重试 {manifest.Name} ({manifest.Id})\n{summary}"));
        if (entry.CanReset) actions.Add(new("action:reset", "▸ 恢复默认", $"撤销显式启停，恢复清单默认 ({(manifest.EnabledByDefault ? "启用" : "停用")})"));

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

        if (entry.Panels.Count > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"面板 · {entry.Panels.Count}"));
            foreach (var panel in entry.Panels)
            {
                choices.Add(new FuiChoice(
                    "panel:" + panel.PanelId,
                    $"◫ {panel.Title}",
                    $"面板  {panel.PanelId}",
                    SearchText: $"{panel.PanelId}\n{panel.Title}"));
            }
        }

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new FuiChoice("back", "← 扩展列表", $"返回 {Title}"));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildPanelChoices(
        ExtensionEntry entry,
        ExtensionPanel panel,
        out ExtensionPanelSnapshot snapshot)
    {
        snapshot = panel.BuildSnapshot()
            ?? new ExtensionPanelSnapshot(panel.Title, [], [], []);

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
        choices.Add(new FuiChoice("back", $"← 返回 {entry.Manifest.Name}", entry.Id));
        return choices;
    }

    internal static string SettingKey(ExtensionSettingsSection section, ExtensionSettingField field) =>
        $"setting:{section.Namespace}.{field.Key}";

    internal static bool TryFindSetting(
        ExtensionEntry entry,
        string choiceValue,
        out ExtensionSettingsSection section,
        out ExtensionSettingField field)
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

    internal static async Task<string> ExecuteLifecycleActionAsync(
        ExtensionRuntime runtime,
        string verb,
        string rawExtensionId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (string.Equals(verb, "rescan", StringComparison.OrdinalIgnoreCase))
        {
            await runtime.RescanAsync(ct).ConfigureAwait(false);
            return $"已重新扫描扩展目录（共 {runtime.Catalog.All.Count} 个）";
        }

        var id = ResolveExtensionId(runtime, rawExtensionId);
        var current = runtime.Status(id)!;
        var manifest = current.Manifest;

        switch (verb.ToLowerInvariant())
        {
            case "enable":
                if (current.Enabled && current.Phase != ExtensionPhase.Failed)
                    return $"扩展已处于启用状态：{manifest.Name} ({manifest.Id})";
                await runtime.SetEnabledAsync(manifest.Id, true, ct).ConfigureAwait(false);
                if (current.Phase == ExtensionPhase.Failed)
                    await runtime.RetryAsync(manifest.Id, ct).ConfigureAwait(false);
                break;

            case "disable":
                if (!current.Enabled)
                    return $"扩展已处于停用状态：{manifest.Name} ({manifest.Id})";
                await runtime.SetEnabledAsync(manifest.Id, false, ct).ConfigureAwait(false);
                break;

            case "reset":
                runtime.State.Reset(manifest.Id);
                await runtime.RetryAsync(manifest.Id, ct).ConfigureAwait(false);
                break;

            case "retry":
                await runtime.RetryAsync(manifest.Id, ct).ConfigureAwait(false);
                break;

            default:
                throw new ArgumentException($"未知扩展操作：{verb}");
        }

        var updated = InspectOne(runtime, manifest.Id);
        return FormatLifecycleNotice(verb, manifest, updated);
    }

    internal static string ResolveExtensionId(ExtensionRuntime runtime, string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
            throw new ArgumentException("缺少扩展 ID。");
        var trimmed = rawId.Trim();
        var package = runtime.Catalog.Find(trimmed)
            ?? throw new ArgumentException($"未知扩展 '{trimmed}'。");
        return package.Id;
    }

    internal static string ValidateSettingValue(ExtensionSettingField field, string rawValue)
    {
        ArgumentNullException.ThrowIfNull(field);
        var value = rawValue ?? "";
        if (field.Kind == ExtensionSettingKind.Number)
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

    internal static string ReadSettingDisplay(ExtensionSettingField field)
    {
        var raw = ReadSettingRaw(field, out var err);
        if (err is not null) return $"读取失败 ({err})";
        return field.Kind == ExtensionSettingKind.Toggle
            ? (IsTruthy(raw) ? "开" : "关")
            : raw;
    }

    internal static string ReadSettingRaw(ExtensionSettingField field, out string? error)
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

    internal static string FormatRange(ExtensionSettingField field)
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

    internal static string BuildSummaryDetail(ExtensionEntry entry)
    {
        var manifest = entry.Manifest;
        var author = string.IsNullOrWhiteSpace(manifest.Author) ? "未知" : manifest.Author;
        var lines = new List<string>
        {
            $"名称  {manifest.Name}",
            $"标识  {manifest.Id}",
            $"状态  {entry.StatusBadge}{(entry.Status.ExplicitChoice ? "（显式）" : "（默认）")}",
            $"版本  {manifest.Version} · 分类 {CategoryLabel(manifest.Category)} · 作者 {author}"
        };

        var settingCount = entry.SettingsSections.Sum(s => s.Fields.Count);
        var panelCount = entry.Panels.Count;

        if (entry.IsDesktopOnly)
        {
            lines.Add("宿主  仅桌面端视图部件（FUI 未加载）");
        }
        else if (entry.Status.IsActive)
        {
            lines.Add($"能力  工具 {entry.ToolCount} · 设置 {settingCount} · 面板 {panelCount}");
        }
        else
        {
            lines.Add($"目录  {entry.Status.Package.Directory}");
        }

        if (manifest.Requires.Count > 0)
            lines.Add($"依赖  {string.Join(" · ", manifest.Requires)}");

        if (!string.IsNullOrWhiteSpace(entry.Error))
            lines.Add($"异常  {entry.Error}");

        if (manifest.Permissions.Count > 0)
            lines.Add($"权限  {string.Join(" · ", manifest.Permissions)}");

        return string.Join('\n', lines);
    }

    private static FuiChoice BuildSettingChoice(ExtensionSettingsSection section, ExtensionSettingField field)
    {
        var raw = ReadSettingRaw(field, out var readError);
        var settingKey = SettingKey(section, field);
        var boolVal = IsTruthy(raw);
        var display = readError is not null
            ? "读取失败"
            : field.Kind == ExtensionSettingKind.Toggle
                ? (boolVal ? "开" : "关")
                : raw;
        var editable = field.Kind is ExtensionSettingKind.Number or ExtensionSettingKind.Text ? " ✎" : "";

        FuiChoiceControl? control = field.Kind switch
        {
            ExtensionSettingKind.Toggle when readError is null =>
                new(FuiChoiceControlKind.Toggle, BoolValue: boolVal, SettingKey: settingKey),
            ExtensionSettingKind.Choice when readError is null && field.Choices is { Count: > 0 } =>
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

    private static string FormatLifecycleNotice(string verb, ExtensionManifest manifest, ExtensionEntry? updated)
    {
        if (updated is { Error.Length: > 0 })
            return $"{manifest.Name} ({manifest.Id}) 加载异常：{updated.Error}";

        var verbLabel = verb.ToLowerInvariant() switch
        {
            "enable" => "已启用",
            "disable" => "已停用",
            "reset" => "已恢复默认",
            "retry" => "已重试",
            _ => verb
        };
        if (updated is { IsDesktopOnly: true })
            return $"{verbLabel}（仅桌面端 · FUI 未加载视图部件）：{manifest.Name} ({manifest.Id})";
        return $"{verbLabel}：{manifest.Name} ({manifest.Id})";
    }

    private static string StateGlyph(ExtensionGroupKind group, bool enabled) => group switch
    {
        ExtensionGroupKind.Active => "●",
        ExtensionGroupKind.Waiting => "◌",
        ExtensionGroupKind.DesktopOnly => enabled ? "◈" : "○",
        ExtensionGroupKind.Disabled => "○",
        ExtensionGroupKind.Failed => "×",
        _ => "·"
    };

    private static string CategoryLabel(string category) => category.ToLowerInvariant() switch
    {
        ExtensionCategories.Backend => "后端引擎",
        ExtensionCategories.Agent => "智能体能力",
        ExtensionCategories.Service => "后台服务",
        ExtensionCategories.Automation => "自动化",
        ExtensionCategories.Workspace => "工作区",
        ExtensionCategories.Tool => "工具扩展",
        _ => "工具扩展"
    };

    private static string FieldKindLabel(ExtensionSettingKind kind) => kind switch
    {
        ExtensionSettingKind.Toggle => "开关",
        ExtensionSettingKind.Choice => "单选",
        ExtensionSettingKind.Number => "数值",
        ExtensionSettingKind.Text => "文本",
        _ => kind.ToString()
    };

    private static string FormatNumber(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9
            ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("0.####", CultureInfo.InvariantCulture);
}
