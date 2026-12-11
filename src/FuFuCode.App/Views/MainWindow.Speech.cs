using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App;

public partial class MainWindow
{
    /// <summary>
    /// 当前可用的朗读服务：只认扩展激活时登记的实现，未启用时是零副作用替身。
    /// </summary>
    private ISpeechService? ActiveSpeech => _extensionHost?.ActiveSpeechService ?? AppExtensionHost.SpeechOverrideForTesting;

    private ISpeechService Speech => ActiveSpeech ?? NullSpeechService.Instance;

    private bool SpeechInstalled => ActiveSpeech is not null;

    /// <summary>自测接缝：扩展登记变化后手动触发一次投影，验证门禁真的生效。</summary>
    internal void SyncSpeechForTesting() => SyncSpeechService();

    /// <summary>
    /// 扩展启停后重新投影到对话页与动作目录：朗读按钮、菜单项与快捷键随真实状态出现或消失。
    /// </summary>
    private void SyncSpeechService()
    {
        _chatPage.SpeechService = ActiveSpeech;
        _chatPage.RefreshSpeechAvailability();
        _actions.RefreshCapabilities();
        if (!_closed && _customization is not null) Appearance.BuildActionSurfaces(_customization.Current);
    }

    /// <summary>
    /// 朗读设置：一个对话框只做一件事——调语速/音量、控制播放。
    /// 未启用时如实说明并给出扩展管理入口，不渲染任何假装可用的控件。
    /// </summary>
    private async Task ShowSpeechSettingsAsync()
    {
        using var subscription = new SpeechSubscription(Speech);
        var dialog = BuildSpeechSettingsDialog(subscription);
        await SkinDialog.ShowAsync(dialog, this);
    }

    /// <summary>朗读设置的内容与生命周期：展示与自测截图共用这一份构造，不各写一套。</summary>
    internal Window BuildSpeechSettingsDialog(SpeechSubscription subscription) =>
        SpeechSettingsDialog.Create(subscription, ActiveSpeech, _customization, id => _actions.GetCommand(id),
            () => _ = OpenSpeechMarketplaceAsync());

    /// <summary>插件市场 → 后台服务分组：用户从那里安装/卸载语音插件。</summary>
    private async Task OpenSpeechMarketplaceAsync()
    {
        if (_vm is null) return;
        await NavigateWorkspaceAsync(AppPage.Settings);
        _vm.Settings.SelectCategory("marketplace");
        _vm.Settings.OpenPage("marketplace.service");
    }

    /// <summary>扩展唯一管理入口：设置 › 扩展市场。</summary>
    private async Task OpenExtensionMarketAsync()
    {
        if (_vm is null) return;
        await NavigateWorkspaceAsync(AppPage.Settings);
        _vm.Settings.SelectCategory("marketplace");
    }
}
