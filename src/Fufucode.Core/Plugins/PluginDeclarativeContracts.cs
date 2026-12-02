using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Plugins;

/// <summary>声明式插件设置项控件类型。</summary>
public enum PluginSettingFieldKind
{
    Toggle,
    Choice,
    Number,
    Text,
}

/// <summary>声明式插件设置项定义（纯数据契约，不写辅助说明）。</summary>
public sealed record PluginSettingField(
    string Key,
    string Label,
    PluginSettingFieldKind Kind,
    Func<string> ReadValue,
    Func<string, CancellationToken, ValueTask> WriteValueAsync,
    IReadOnlyList<string>? Choices = null,
    double? Min = null,
    double? Max = null,
    double? Step = null);

/// <summary>插件注册的设置分组。</summary>
public sealed record PluginSettingsSection(
    string PluginId,
    string Namespace,
    string Title,
    IReadOnlyList<PluginSettingField> Fields);

/// <summary>
/// 插件声明式设置注册表（进程级、线程安全）：宿主据此在 App 与 FUI 中渲染插件设置页。
/// </summary>
public static class PluginSettingsRegistry
{
    private sealed class Entry(string pluginId, PluginSettingsSection section)
    {
        public string PluginId { get; } = pluginId;
        public PluginSettingsSection Section { get; } = section;
    }

    private sealed class Registration(Entry entry) : IDisposable
    {
        public void Dispose()
        {
            bool removed;
            lock (Gate) removed = Entries.Remove(entry);
            if (removed) Changed?.Invoke();
        }
    }

    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = [];

    public static event Action? Changed;

    public static void Register(string pluginId, PluginSettingsSection section) =>
        _ = RegisterCore(pluginId, section);

    internal static IDisposable RegisterScoped(string pluginId, PluginSettingsSection section) =>
        new Registration(RegisterCore(pluginId, section));

    private static Entry RegisterCore(string pluginId, PluginSettingsSection section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(section);

        var entry = new Entry(pluginId, section);
        lock (Gate)
        {
            Entries.RemoveAll(existing =>
                string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Section.Namespace, section.Namespace, StringComparison.OrdinalIgnoreCase));
            Entries.Add(entry);
        }
        Changed?.Invoke();
        return entry;
    }

    public static void Unregister(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        int removed;
        lock (Gate)
        {
            removed = Entries.RemoveAll(entry =>
                string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
        }
        if (removed > 0) Changed?.Invoke();
    }

    public static IReadOnlyList<PluginSettingsSection> GetSections()
    {
        lock (Gate) return Entries.Select(entry => entry.Section).ToArray();
    }

    public static IReadOnlyList<PluginSettingsSection> GetForPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return Array.Empty<PluginSettingsSection>();
        lock (Gate)
        {
            return Entries
                .Where(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Section)
                .ToArray();
        }
    }

    public static void Reset()
    {
        bool hadAny;
        lock (Gate)
        {
            hadAny = Entries.Count > 0;
            Entries.Clear();
        }
        if (hadAny) Changed?.Invoke();
    }
}

/// <summary>数据面板指标项。</summary>
public sealed record PluginPanelMetric(string Label, string Value);

/// <summary>数据面板可执行动作。</summary>
public sealed record PluginPanelAction(
    string Id,
    string Label,
    Func<CancellationToken, ValueTask<string>> ExecuteAsync);

/// <summary>数据面板实时快照。</summary>
public sealed record PluginDataPanelSnapshot(
    string Title,
    IReadOnlyList<PluginPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<PluginPanelAction> Actions);

/// <summary>插件注册的纯数据信息面板。</summary>
public sealed record PluginDataPanel(
    string PluginId,
    string PanelId,
    string Title,
    Func<PluginDataPanelSnapshot> BuildSnapshot);

/// <summary>
/// 插件声明式数据面板注册表（进程级、线程安全）：供 FUI 与宿主面板统一消费插件指标与动作。
/// </summary>
public static class PluginDataPanelRegistry
{
    private sealed class Entry(string pluginId, PluginDataPanel panel)
    {
        public string PluginId { get; } = pluginId;
        public PluginDataPanel Panel { get; } = panel;
    }

    private sealed class Registration(Entry entry) : IDisposable
    {
        public void Dispose()
        {
            bool removed;
            lock (Gate) removed = Entries.Remove(entry);
            if (removed) Changed?.Invoke();
        }
    }

    private static readonly object Gate = new();
    private static readonly List<Entry> Entries = [];

    public static event Action? Changed;

    public static void Register(string pluginId, PluginDataPanel panel) =>
        _ = RegisterCore(pluginId, panel);

    internal static IDisposable RegisterScoped(string pluginId, PluginDataPanel panel) =>
        new Registration(RegisterCore(pluginId, panel));

    private static Entry RegisterCore(string pluginId, PluginDataPanel panel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(panel);

        var entry = new Entry(pluginId, panel);
        lock (Gate)
        {
            Entries.RemoveAll(existing =>
                string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Panel.PanelId, panel.PanelId, StringComparison.OrdinalIgnoreCase));
            Entries.Add(entry);
        }
        Changed?.Invoke();
        return entry;
    }

    public static void Unregister(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        int removed;
        lock (Gate)
        {
            removed = Entries.RemoveAll(entry =>
                string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase));
        }
        if (removed > 0) Changed?.Invoke();
    }

    public static IReadOnlyList<PluginDataPanel> GetPanels()
    {
        lock (Gate) return Entries.Select(entry => entry.Panel).ToArray();
    }

    public static IReadOnlyList<PluginDataPanel> GetForPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return Array.Empty<PluginDataPanel>();
        lock (Gate)
        {
            return Entries
                .Where(entry => string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Panel)
                .ToArray();
        }
    }

    public static void Reset()
    {
        bool hadAny;
        lock (Gate)
        {
            hadAny = Entries.Count > 0;
            Entries.Clear();
        }
        if (hadAny) Changed?.Invoke();
    }
}
