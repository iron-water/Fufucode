using System;
using System.IO;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Features.Plugins;

/// <summary>
/// 设置页的扩展能力查询接缝：把 <see cref="ExtensionRuntime"/> / <see cref="ExtensionStateStore"/>
/// 的实时状态投影成可绑定的布尔值与可读说明，保证未启用扩展不被渲染成可用。
/// </summary>
public static class PluginAccess
{
    /// <summary>Browser Use 扩展 ID。</summary>
    public const string BrowserUsePluginId = "agent.browser-use";

    /// <summary>Computer Use 扩展 ID。</summary>
    public const string ComputerUsePluginId = "agent.computer-use";

    /// <summary>语音朗读服务扩展 ID。</summary>
    public const string SpeechPluginId = "service.speech-synthesis";

    /// <summary>用户定时任务扩展 ID。</summary>
    public const string CronPluginId = "automation.cron";

    /// <summary>未启用时统一使用的提示文案（含扩展管理入口指向）。</summary>
    public const string BrowserUseNotInstalledMessage = "未启用：请在扩展管理中启用 Browser Use 扩展";

    /// <summary>浏览器高级控制（CDP / Browser Use 动作契约）是否真正解锁。</summary>
    public static bool AdvancedControlEnabled(WorkbenchCustomizationViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return IsPluginActive(vm.DataRoot, BrowserUsePluginId);
    }

    /// <summary>电脑操控工具是否真正解锁。</summary>
    public static bool ComputerControlEnabled(WorkbenchCustomizationViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return IsPluginActive(vm.DataRoot, ComputerUsePluginId);
    }

    /// <summary>浏览器控制的真实状态说明；未启用时给出指引。</summary>
    public static string Status(WorkbenchCustomizationViewModel vm) =>
        Describe(vm?.DataRoot, BrowserUsePluginId, "Browser Use 扩展");

    /// <summary>电脑操控的真实状态说明。</summary>
    public static string ComputerStatus(WorkbenchCustomizationViewModel vm) =>
        Describe(vm?.DataRoot, ComputerUsePluginId, "Computer Use 扩展");

    /// <summary>直接查询指定数据根下的扩展是否已发现且已启用。</summary>
    public static bool IsPluginActive(string? dataRoot, string extensionId)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
            return false;
        try
        {
            if (AppExtensionHost.TryGet(dataRoot) is { } host &&
                string.Equals(host.DataRoot, Path.GetFullPath(dataRoot), StringComparison.OrdinalIgnoreCase))
            {
                return host.Runtime.Status(extensionId) is { Enabled: true, Offered: true, Phase: not ExtensionPhase.Failed };
            }
            var catalog = Fufucode.Core.Extensions.ExtensionCatalog.ScanDefault();
            var package = catalog.Find(extensionId);
            if (package is null) return false;
            using var state = new ExtensionStateStore(new AppDataLayout(dataRoot).Root, watch: false);
            return state.IsEnabled(package.Manifest);
        }
        catch
        {
            return false;
        }
    }

    internal static string Describe(string? dataRoot, string extensionId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Directory.Exists(dataRoot))
            return $"未启用：请在扩展管理中启用 {displayName}";
        try
        {
            if (AppExtensionHost.TryGet(dataRoot) is { } host &&
                string.Equals(host.DataRoot, Path.GetFullPath(dataRoot), StringComparison.OrdinalIgnoreCase) &&
                host.Runtime.Status(extensionId) is { } live)
            {
                return live.Phase switch
                {
                    ExtensionPhase.Active => $"已启用：{live.Manifest.Name}（{live.Manifest.Version}）",
                    ExtensionPhase.Waiting => $"等待依赖：{live.Manifest.Name}",
                    ExtensionPhase.Failed => $"加载失败：{live.Error ?? "未知错误"}",
                    ExtensionPhase.Unavailable => $"当前端不可用：{live.Manifest.Name}",
                    _ => $"已停用：请在扩展管理中启用 {live.Manifest.Name}",
                };
            }
            var package = Fufucode.Core.Extensions.ExtensionCatalog.ScanDefault().Find(extensionId);
            if (package is null)
                return $"缺载荷：未在扩展目录找到 {displayName}";
            using var state = new ExtensionStateStore(new AppDataLayout(dataRoot).Root, watch: false);
            return state.IsEnabled(package.Manifest)
                ? $"已启用：{package.Manifest.Name}（{package.Manifest.Version}）"
                : $"已停用：请在扩展管理中启用 {package.Manifest.Name}";
        }
        catch (Exception ex)
        {
            return $"状态读取失败：{ex.Message}";
        }
    }
}
