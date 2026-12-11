using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using FuFuCode.App.Features.BrowserExperience;
using FuFuCode.App.Features.ExternalBrowser;
using FuFuCode.App.Features.Plugins;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Infrastructure.Browser;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core.Backend;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Extensions;
using FuFuCode.Core;

namespace FuFuCode.App.Views;

/// <summary>内置浏览器的设置、书签/历史/下载存储、智能体浏览器桥与外部浏览器网关状态。</summary>
internal sealed class BrowserControl(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal BrowserSettingsHost SettingsHost { get; set; } = null!;
    internal BrowserBookmarkStore? BrowserBookmarks { get; set; }
    internal BrowserHistoryStore? BrowserHistory { get; set; }
    internal BrowserDownloadHistory? BrowserDownloads { get; set; }
    private WebView2BrowserUseBridge? _wiredBridge;
    private IDisposable? _browserBridgeAttachment;
    private readonly SemaphoreSlim _externalBrowserLifecycle = new(1, 1);
    private readonly CancellationTokenSource _browserControlLifetime = new();
    private bool _browserControlDisposed;
    private BrowserSettings _lastBrowserSettings = BrowserSettings.Default;
    internal BrowserSettingsViewModel BrowserSettingsForTesting => SettingsHost.ViewModel;

    private bool IsBrowserUsePluginEnabled => !_browserControlDisposed &&
        _shell.ExtensionHostState?.IsExtensionAvailable(PluginAccess.BrowserUsePluginId) == true;

    internal void InitializeBrowserSettings()
    {
        var root = BrowserSettingsRoot();
        SettingsHost = new BrowserSettingsHost(root);
        EnsureBrowserStores();
        MigrateLegacyBrowserSettings();
        SettingsHost.ViewModel.Changed += ApplyBrowserSettings;
        _shell.SettingsPage.AttachBrowserSettings(SettingsHost.ViewModel);
        WireBrowserUseBridge();
        ApplyBrowserSettings(SettingsHost.ViewModel.CurrentSettings);
    }

    private void WireBrowserUseBridge()
    {
        // 桥本身不保留 BrowserView；每次工具调用重新寻找仍挂载的可见页面。
        _wiredBridge = new WebView2BrowserUseBridge(ResolveBrowserControlView, () =>
        {
            var settings = SettingsHost.Store?.Current ?? BrowserSettings.Default;
            return new BrowserSettingsGate(IsBrowserUsePluginEnabled && settings.BrowserUseEnabled, settings.EnableFullCdpAccess);
        }) { ApprovalHandler = ApproveBrowserAgentActionAsync };
    }

    internal void AttachBrowserBridgeToExtensionHost()
    {
        if (_shell.ExtensionHostState is null || _wiredBridge is null) return;
        _browserBridgeAttachment?.Dispose();
        _browserBridgeAttachment = _shell.ExtensionHostState.AttachBrowserBridge(_wiredBridge);
    }

    private BrowserView? ResolveBrowserControlView()
    {
        if (_browserControlDisposed) return null;
        var views = BrowserViews().ToList();
        return views.FirstOrDefault(view => view.IsEffectivelyVisible) ?? views.FirstOrDefault();
    }

    internal void OnBrowserPluginStateChanged()
    {
        if (_browserControlDisposed) return;
        void Apply() { if (!_browserControlDisposed) ApplyBrowserSettings(SettingsHost.ViewModel.CurrentSettings); }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    internal void EnsureBrowserStores()
    {
        var root = BrowserSettingsRoot();
        BrowserBookmarks ??= BrowserBookmarkStore.ForRoot(root);
        BrowserHistory ??= BrowserHistoryStore.ForRoot(root);
        if (BrowserDownloads is not null) return;
        try { BrowserDownloads = new BrowserDownloadHistory(root); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _shell.ViewModel?.Timeline.AddNotification("下载历史不可用：" + error.Message);
        }
    }

    internal string BrowserSettingsRoot() => Program.SelfTestMode
        ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
        : _shell.Options.CreateAppDataLayout().Root;

    private void ApplyBrowserSettings(BrowserSettings settings)
    {
        if (_shell.IsClosed || _browserControlDisposed) return;
        _lastBrowserSettings = settings.Normalize();
        foreach (var view in BrowserViews()) ApplyLatestBrowserSettings(view);
        _ = ApplyExternalBrowserSettingsAsync();
    }

    internal void ApplyLatestBrowserSettings(BrowserView view)
    {
        var enabled = IsBrowserUsePluginEnabled;
        var settings = enabled ? _lastBrowserSettings : _lastBrowserSettings with { BrowserUseEnabled = false };
        view.ViewModel.ApplyShowFullUrl(settings.ShowFullUrl);
        view.ApplyAgentControl(settings, SettingsHost?.Store, SettingsHost?.ViewModel);
        view.SetAgentApprovalHandler(enabled ? ApproveBrowserAgentActionAsync : null);
    }

    /// <summary>H7：外部浏览器网关由 FumoHost 单端口统一托管，桌面端只同步凭证并查询宿主状态，不再自起重复监听。</summary>
    private async Task ApplyExternalBrowserSettingsAsync()
    {
        await _externalBrowserLifecycle.WaitAsync();
        try
        {
            var settings = SettingsHost.Store?.Current ?? BrowserSettings.Default;
            if (!IsBrowserUsePluginEnabled || !settings.ExternalBrowserEnabled)
            {
                ReportExternalBrowserOnUi("未启动", 0, false, string.Empty, null);
                return;
            }
            EnsureExternalBrowserIdentity();
            settings = SettingsHost.Store?.Current ?? settings;

            var remoteHost = _shell.Host?.Host ?? new FuFuCode.Core.Hosting.RemoteHostClient(
                new FuFuCode.Core.Hosting.RemoteSessionOptions(new AppDataLayout(BrowserSettingsRoot()), "app")
                {
                    StartHost = false,
                });

            FuFuCode.Core.Hosting.HostBrowserRelayStatus? hostStatus = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_browserControlLifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                hostStatus = await remoteHost.BrowserRelayStatusAsync(timeout.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error)
            {
                ReportExternalBrowserOnUi("宿主未连接：" + error.GetBaseException().Message, 0, false, string.Empty, null);
                return;
            }

            if (_browserControlDisposed) return;
            if (hostStatus is not { Running: true })
            {
                var err = hostStatus?.LastError;
                ReportExternalBrowserOnUi(string.IsNullOrWhiteSpace(err) ? "未启动" : err, 0, false, string.Empty, null);
                return;
            }

            _externalBrowserExtensionPath = ExternalBrowserExtensionInstaller.Ensure(
                BrowserSettingsRoot(), hostStatus.Port, settings.ExternalBrowserPin);

            var primary = hostStatus.Browsers.FirstOrDefault();
            var bridgeStatus = new ExternalBrowserBridgeStatus(
                hostStatus.Running,
                hostStatus.Port,
                hostStatus.Connected,
                primary?.LastSeenUtc,
                hostStatus.LastError)
            {
                ClientId = primary?.BrowserId,
                BrowserName = primary?.BrowserName,
                BrowserVersion = primary?.BrowserVersion,
                ActiveUrl = primary?.ActiveUrl,
                TabCount = primary?.TabCount ?? 0,
                Capabilities = primary?.Capabilities ?? Array.Empty<string>(),
                HandshakeComplete = hostStatus.HandshakeComplete,
            };
            var connText = hostStatus.Browsers.Count > 1
                ? $"已连 {hostStatus.Browsers.Count} 个浏览器"
                : hostStatus.HandshakeComplete
                    ? "扩展已就绪"
                    : hostStatus.Connected
                        ? "扩展已连接"
                        : "等待扩展连接";
            ReportExternalBrowserOnUi(
                $"运行中 · 端口 {hostStatus.Port} · {connText}",
                hostStatus.Port,
                hostStatus.Connected,
                _externalBrowserExtensionPath,
                bridgeStatus);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _shell.ViewModel?.Timeline.AddNotification("外部浏览器设置同步失败：" + error.Message);
            ReportExternalBrowserOnUi("同步失败：" + error.Message, 0, false, string.Empty, null);
        }
        finally { _externalBrowserLifecycle.Release(); }
    }

    private string _externalBrowserExtensionPath = string.Empty;

    private void EnsureExternalBrowserIdentity()
    {
        if (SettingsHost.Store is not { } store) return;
        var current = store.Current;
        var pin = current.ExternalBrowserPin;
        if (pin.Length != 4) pin = Random.Shared.Next(0, 10000).ToString("D4");
        var token = current.ExternalBrowserToken;
        if (string.IsNullOrWhiteSpace(token)) token = Guid.NewGuid().ToString("N");
        if (pin != current.ExternalBrowserPin || token != current.ExternalBrowserToken)
            store.Save(current with { ExternalBrowserPin = pin, ExternalBrowserToken = token });
    }

    private void ReportExternalBrowserOnUi(string text, int port, bool connected, string extPath,
        ExternalBrowserBridgeStatus? status)
    {
        void Apply()
        {
            if (_browserControlDisposed) return;
            SettingsHost.ViewModel.ReportExternalBrowser(text, port, connected, extPath, status);
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>由 MainWindow 关闭入口 await；解除事件并释放窗口级桥接。宿主网关随 FumoHost 常驻。</summary>
    internal async Task DisposeBrowserControlAsync()
    {
        if (_browserControlDisposed) return;
        _browserControlDisposed = true;
        _browserControlLifetime.Cancel();
        _browserBridgeAttachment?.Dispose();
        _browserBridgeAttachment = null;
        if (SettingsHost is not null) SettingsHost.ViewModel.Changed -= ApplyBrowserSettings;
        _wiredBridge = null;
        await _externalBrowserLifecycle.WaitAsync();
        _externalBrowserLifecycle.Release();
    }

    private async Task<bool> ApproveBrowserAgentActionAsync(BrowserApprovalRequest request, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _browserControlLifetime.Token);
        lifetime.CancelAfter(WebView2BrowserUseBridge.ApprovalTimeout);
        cancellationToken = lifetime.Token;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ExtensionUiDialogWindow? window = null;
        using var registration = cancellationToken.Register(() =>
        {
            completion.TrySetResult(false);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => window?.Close());
        });
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_shell.IsClosed || _browserControlDisposed || cancellationToken.IsCancellationRequested) { completion.TrySetResult(false); return; }
            try
            {
                var payload = System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    title = "智能体浏览器动作确认",
                    message = $"{request.Action} → {request.Host}\n{request.Address}\n\n允许本次操作？",
                });
                var uiRequest = new FuFuCode.Core.ExtensionUiRequest(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "confirm",
                    payload, DateTimeOffset.UtcNow, WebView2BrowserUseBridge.ApprovalTimeout);
                window = new ExtensionUiDialogWindow(uiRequest, (_, response) =>
                {
                    completion.TrySetResult(!cancellationToken.IsCancellationRequested && response.Confirmed == true);
                    return Task.CompletedTask;
                });
                window.Closed += (_, _) => completion.TrySetResult(false);
                if (_shell.Window.IsVisible) window.Show(_shell.Window); else window.Show();
            }
            catch (Exception error)
            {
                _shell.ViewModel?.Timeline.AddNotification("浏览器动作确认卡片打开失败：" + error.Message);
                completion.TrySetResult(false);
            }
        });
        return await completion.Task.ConfigureAwait(false);
    }

    internal void OnChatReferenceRequested(BrowserView view, BrowserChatReference reference) => _ = _shell.AcceptBrowserReferenceAsync(reference);

    private void MigrateLegacyBrowserSettings()
    {
        if (SettingsHost.Store is not { } store || store.Exists || _shell.Customization is not { } customization) return;
        try
        {
            var legacy = BrowserSettings.FromLegacy(customization.Current);
            store.Save(legacy with { BrowserUseEnabled = false }); // 旧模型默认 true 不代表用户显式授权控制。
            SettingsHost.ViewModel.Attach(BrowserSettingsRoot());
        }
        catch (Exception error)
        {
            _shell.ViewModel?.Timeline.AddNotification("浏览器设置迁移失败（保留默认值）：" + error.GetBaseException().Message);
        }
    }

    private IEnumerable<BrowserView> BrowserViews()
    {
        if (_shell.WorkbenchPages.ContainsKey("browser") && _shell.WorkbenchPages["browser"].Content is BrowserView page) yield return page;
        if (_shell.WorkspacePanel is not { } panel) yield break;
        BrowserView? preview = null;
        try
        {
            if (Avalonia.Controls.NameScope.GetNameScope(panel) is not null)
                preview = panel.FindControl<BrowserView>(BrowserView.PreviewControlName);
        }
        catch (InvalidOperationException) { }
        if (preview is not null) yield return preview;
    }
}
