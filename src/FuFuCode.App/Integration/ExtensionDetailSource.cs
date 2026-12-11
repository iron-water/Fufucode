using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Integration;

/// <summary>设置项来自哪一侧：宿主（<c>fumo</c> 部件）或本进程（<c>faces.app</c> 部件）。写回走同一侧。</summary>
public enum ExtensionDetailOrigin { Host, Local }

public sealed record ExtensionDetailField(
    ExtensionDetailOrigin Origin,
    string Namespace,
    string Key,
    string Label,
    ExtensionSettingKind Kind,
    string Value,
    IReadOnlyList<string> Choices,
    double? Min,
    double? Max,
    double? Step);

public sealed record ExtensionDetailSection(string Namespace, string Title, IReadOnlyList<ExtensionDetailField> Fields);

public sealed record ExtensionDetailAction(ExtensionDetailOrigin Origin, string PanelId, string Id, string Label);

public sealed record ExtensionDetailPanel(
    ExtensionDetailOrigin Origin,
    string PanelId,
    string Title,
    IReadOnlyList<ExtensionPanelMetric> Metrics,
    IReadOnlyList<string> Rows,
    IReadOnlyList<ExtensionDetailAction> Actions);

/// <summary>一个扩展的设置分区与状态面板；<see cref="HostError"/> 为宿主侧读取失败的原因（本地部分照常给出）。</summary>
public sealed record ExtensionDetail(
    IReadOnlyList<ExtensionDetailSection> Sections,
    IReadOnlyList<ExtensionDetailPanel> Panels,
    string? HostError);

/// <summary>
/// 设置 → 扩展 → 某扩展 的数据来源。无头部件的设置与面板只活在 <c>FumoHost</c>，经宿主协议读写；
/// App 端部件贡献的设置与面板在本进程运行时里，直接调用。两侧合并成同一形状，写回与动作按来源分派。
/// </summary>
public sealed class ExtensionDetailSource(RemoteHostClient? host, ExtensionRuntime? local)
{
    /// <summary>自测/预览不连宿主：只读本进程运行时。</summary>
    public static RemoteHostClient? HostFor(AppExtensionHost? extensions) =>
        extensions is null || Program.SelfTestMode ? null : extensions.HostClient;

    public async Task<ExtensionDetail> LoadAsync(string id, bool hostSide, CancellationToken cancellationToken = default)
    {
        var sections = new List<ExtensionDetailSection>();
        var panels = new List<ExtensionDetailPanel>();
        string? hostError = null;
        if (hostSide && host is not null)
        {
            try
            {
                foreach (var section in await host.ExtensionSettingsAsync(id, cancellationToken).ConfigureAwait(false))
                    sections.Add(new(section.Namespace, section.Title, section.Fields.Select(f => new ExtensionDetailField(
                        ExtensionDetailOrigin.Host, section.Namespace, f.Key, f.Label, f.Kind, f.Value,
                        f.Choices ?? [], f.Min, f.Max, f.Step)).ToArray()));
                foreach (var panel in await host.ExtensionPanelsAsync(id, cancellationToken).ConfigureAwait(false))
                    panels.Add(new(ExtensionDetailOrigin.Host, panel.PanelId, panel.Title, panel.Metrics, panel.Rows,
                        panel.Actions.Select(a => new ExtensionDetailAction(ExtensionDetailOrigin.Host, panel.PanelId, a.Id, a.Label)).ToArray()));
            }
            catch (Exception error) when (error is HostUnavailableException or HostRequestException or TimeoutException)
            {
                hostError = error.Message;
            }
        }
        if (local is not null)
        {
            foreach (var section in local.Settings.For(id))
                sections.Add(new(section.Namespace, section.Title, section.Fields.Select(f => new ExtensionDetailField(
                    ExtensionDetailOrigin.Local, section.Namespace, f.Key, f.Label, f.Kind, ReadSafely(f),
                    f.Choices ?? [], f.Min, f.Max, f.Step)).ToArray()));
            foreach (var panel in local.Panels.For(id))
            {
                var snapshot = panel.BuildSnapshot();
                panels.Add(new(ExtensionDetailOrigin.Local, panel.PanelId, snapshot.Title, snapshot.Metrics, snapshot.Rows,
                    snapshot.Actions.Select(a => new ExtensionDetailAction(ExtensionDetailOrigin.Local, panel.PanelId, a.Id, a.Label)).ToArray()));
            }
        }
        return new(sections, panels, hostError);
    }

    public async Task WriteAsync(string id, ExtensionDetailField field, string value, CancellationToken cancellationToken = default)
    {
        if (field.Origin == ExtensionDetailOrigin.Host)
        {
            if (host is null) throw new InvalidOperationException("FumoHost 未连接。");
            await host.WriteExtensionSettingAsync(id, field.Namespace, field.Key, value, cancellationToken).ConfigureAwait(false);
            return;
        }
        var target = local?.Settings.For(id)
            .Where(s => s.Namespace == field.Namespace)
            .SelectMany(s => s.Fields)
            .FirstOrDefault(f => f.Key == field.Key)
            ?? throw new InvalidOperationException($"设置项 {field.Namespace}.{field.Key} 已不存在。");
        await target.WriteValueAsync(value, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> RunAsync(string id, ExtensionDetailAction action, CancellationToken cancellationToken = default)
    {
        if (action.Origin == ExtensionDetailOrigin.Host)
        {
            if (host is null) throw new InvalidOperationException("FumoHost 未连接。");
            return await host.RunExtensionPanelActionAsync(id, action.PanelId, action.Id, cancellationToken).ConfigureAwait(false);
        }
        var panel = local?.Panels.For(id).FirstOrDefault(p => p.PanelId == action.PanelId)
            ?? throw new InvalidOperationException($"面板 {action.PanelId} 已不存在。");
        var target = panel.BuildSnapshot().Actions.FirstOrDefault(a => a.Id == action.Id)
            ?? throw new InvalidOperationException($"动作 {action.Id} 已不存在。");
        return await target.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string ReadSafely(ExtensionSettingField field)
    {
        try { return field.ReadValue(); }
        catch (Exception error) { return "读取失败：" + error.Message; }
    }
}
