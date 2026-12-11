namespace FuFuCode.Core.Extensions;

// 声明式设置、数据面板与交互原语：纯数据契约，各端用通用渲染显示，扩展不写界面。

public enum ExtensionSettingKind
{
    Toggle,
    Choice,
    Number,
    Text,
}

public sealed record ExtensionSettingField(
    string Key,
    string Label,
    ExtensionSettingKind Kind,
    Func<string> ReadValue,
    Func<string, CancellationToken, ValueTask> WriteValueAsync,
    IReadOnlyList<string>? Choices = null,
    double? Min = null,
    double? Max = null,
    double? Step = null);

public sealed record ExtensionSettingsSection(
    string Namespace,
    string Title,
    IReadOnlyList<ExtensionSettingField> Fields);

public sealed record ExtensionPanelMetric(string Label, string Value);

public sealed record ExtensionPanelAction(
    string Id,
    string Label,
    Func<CancellationToken, ValueTask<string>> ExecuteAsync);

public sealed record ExtensionPanelSnapshot(
    string Title,
    IReadOnlyList<ExtensionPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<ExtensionPanelAction> Actions);

public sealed record ExtensionPanel(
    string PanelId,
    string Title,
    Func<ExtensionPanelSnapshot> BuildSnapshot);

public enum NoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>宿主无关的交互原语：App、FUI、无头宿主各自实现。</summary>
public interface IExtensionInteraction
{
    Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct = default);
    Task<bool> ConfirmAsync(string title, string message, CancellationToken ct = default);
    Task<string?> InputAsync(string title, string? placeholder = null, string? initialValue = null, CancellationToken ct = default);
    Task<string?> EditAsync(string title, string? prefill = null, CancellationToken ct = default);
    void Notify(string message, NoticeLevel level = NoticeLevel.Info);
    void SetStatus(string key, string? text);
}
