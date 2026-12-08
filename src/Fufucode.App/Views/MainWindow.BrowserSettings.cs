using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Fufucode.App.Features.BrowserExperience;
using Fufucode.App.Features.ExternalBrowser;
using Fufucode.App.Features.Plugins;
using Fufucode.App.Infrastructure;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core.Backend;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;
using Fufucode.Core;

namespace Fufucode.App;

public partial class MainWindow
{
    private BrowserSettingsHost _browserSettings = null!;
    private BrowserBookmarkStore? _browserBookmarks;
    private BrowserHistoryStore? _browserHistory;
    private BrowserDownloadHistory? _browserDownloads;
    private WebView2BrowserUseBridge? _wiredBridge;
    private IDisposable? _browserBridgeAttachment;
    private readonly SemaphoreSlim _externalBrowserLifecycle = new(1, 1);
    private readonly CancellationTokenSource _browserControlLifetime = new();
    private bool _browserControlDisposed;
    private BrowserSettings _lastBrowserSettings = BrowserSettings.Default;
    internal BrowserSettingsViewModel BrowserSettingsForTesting => _browserSettings.ViewModel;

    private bool IsBrowserUsePluginEnabled => !_browserControlDisposed &&
        _extensionHost?.IsExtensionAvailable(PluginAccess.BrowserUsePluginId) == true;

    private void InitializeBrowserSettings()
    {
        var root = _browserSettingsRoot();
        _browserSettings = new BrowserSettingsHost(root);
        EnsureBrowserStores();
        MigrateLegacyBrowserSettings();
        _browserSettings.ViewModel.Changed += ApplyBrowserSettings;
        _settingsPage.AttachBrowserSettings(_browserSettings.ViewModel);
        WireBrowserUseBridge();
        ApplyBrowserSettings(_browserSettings.ViewModel.CurrentSettings);
    }

    private void WireBrowserUseBridge()
    {
        // 桥本身不保留 BrowserView；每次工具调用重新寻找仍挂载的可见页面。
        _wiredBridge = new WebView2BrowserUseBridge(ResolveBrowserControlView, () =>
        {
            var settings = _browserSettings.Store?.Current ?? BrowserSettings.Default;
            return new BrowserSettingsGate(IsBrowserUsePluginEnabled && settings.BrowserUseEnabled, settings.EnableFullCdpAccess);
        }) { ApprovalHandler = ApproveBrowserAgentActionAsync };
    }

    private void AttachBrowserBridgeToExtensionHost()
    {
        if (_extensionHost is null || _wiredBridge is null) return;
        _browserBridgeAttachment?.Dispose();
        _browserBridgeAttachment = _extensionHost.AttachBrowserBridge(_wiredBridge);
    }

    private BrowserView? ResolveBrowserControlView()
    {
        if (_browserControlDisposed) return null;
        var views = BrowserViews().ToList();
        return views.FirstOrDefault(view => view.IsEffectivelyVisible) ?? views.FirstOrDefault();
    }

    private void OnBrowserPluginStateChanged()
    {
        if (_browserControlDisposed) return;
        void Apply() { if (!_browserControlDisposed) ApplyBrowserSettings(_browserSettings.ViewModel.CurrentSettings); }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    private void EnsureBrowserStores()
    {
        var root = _browserSettingsRoot();
        _browserBookmarks ??= BrowserBookmarkStore.ForRoot(root);
        _browserHistory ??= BrowserHistoryStore.ForRoot(root);
        if (_browserDownloads is not null) return;
        try { _browserDownloads = new BrowserDownloadHistory(root); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _vm?.Timeline.AddNotification("下载历史不可用：" + error.Message);
        }
    }

    private string _browserSettingsRoot() => Program.SelfTestMode
        ? Program.SelfTestDataRoot ?? Path.Combine(Path.GetTempPath(), "fufucode-selftest-appdata")
        : _options.CreateAppDataLayout().Root;

    private void ApplyBrowserSettings(BrowserSettings settings)
    {
        if (_closed || _browserControlDisposed) return;
        _lastBrowserSettings = settings.Normalize();
        foreach (var view in BrowserViews()) ApplyLatestBrowserSettings(view);
        _ = ApplyExternalBrowserSettingsAsync();
    }

    private void ApplyLatestBrowserSettings(BrowserView view)
    {
        var enabled = IsBrowserUsePluginEnabled;
        var settings = enabled ? _lastBrowserSettings : _lastBrowserSettings with { BrowserUseEnabled = false };
        view.ViewModel.ApplyShowFullUrl(settings.ShowFullUrl);
        view.ApplyAgentControl(settings, _browserSettings?.Store, _browserSettings?.ViewModel);
        view.SetAgentApprovalHandler(enabled ? ApproveBrowserAgentActionAsync : null);
    }

    /// <summary>H7：外部浏览器网关由 FumoHost 单端口统一托管，桌面端只同步凭证并查询宿主状态，不再自起重复监听。</summary>
    private async Task ApplyExternalBrowserSettingsAsync()
    {
        await _externalBrowserLifecycle.WaitAsync();
        try
        {
            var settings = _browserSettings.Store?.Current ?? BrowserSettings.Default;
            if (!IsBrowserUsePluginEnabled || !settings.ExternalBrowserEnabled)
            {
                ReportExternalBrowserOnUi("未启动", 0, false, string.Empty, null);
                return;
            }
            EnsureExternalBrowserIdentity();
            settings = _browserSettings.Store?.Current ?? settings;

            var remoteHost = _host?.Host ?? new Fufucode.Core.Hosting.RemoteHostClient(
                new Fufucode.Core.Hosting.RemoteSessionOptions(new AppDataLayout(_browserSettingsRoot()), "app")
                {
                    StartHost = false,
                });

            Fufucode.Core.Hosting.HostBrowserRelayStatus? hostStatus = null;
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
                _browserSettingsRoot(), hostStatus.Port, settings.ExternalBrowserPin);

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
            _vm?.Timeline.AddNotification("外部浏览器设置同步失败：" + error.Message);
            ReportExternalBrowserOnUi("同步失败：" + error.Message, 0, false, string.Empty, null);
        }
        finally { _externalBrowserLifecycle.Release(); }
    }

    private string _externalBrowserExtensionPath = string.Empty;

    private void EnsureExternalBrowserIdentity()
    {
        if (_browserSettings.Store is not { } store) return;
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
            _browserSettings.ViewModel.ReportExternalBrowser(text, port, connected, extPath, status);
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
        if (_browserSettings is not null) _browserSettings.ViewModel.Changed -= ApplyBrowserSettings;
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
            if (_closed || _browserControlDisposed || cancellationToken.IsCancellationRequested) { completion.TrySetResult(false); return; }
            try
            {
                var payload = System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    title = "智能体浏览器动作确认",
                    message = $"{request.Action} → {request.Host}\n{request.Address}\n\n允许本次操作？",
                });
                var uiRequest = new Fufucode.Core.ExtensionUiRequest(Guid.NewGuid(), Guid.NewGuid().ToString("N"), "confirm",
                    payload, DateTimeOffset.UtcNow, WebView2BrowserUseBridge.ApprovalTimeout);
                window = new ExtensionUiDialogWindow(uiRequest, (_, response) =>
                {
                    completion.TrySetResult(!cancellationToken.IsCancellationRequested && response.Confirmed == true);
                    return Task.CompletedTask;
                });
                window.Closed += (_, _) => completion.TrySetResult(false);
                if (IsVisible) window.Show(this); else window.Show();
            }
            catch (Exception error)
            {
                _vm?.Timeline.AddNotification("浏览器动作确认卡片打开失败：" + error.Message);
                completion.TrySetResult(false);
            }
        });
        return await completion.Task.ConfigureAwait(false);
    }

    private void OnChatReferenceRequested(BrowserView view, BrowserChatReference reference) => _ = AcceptBrowserReferenceAsync(reference);

    private void MigrateLegacyBrowserSettings()
    {
        if (_browserSettings.Store is not { } store || store.Exists || _customization is not { } customization) return;
        try
        {
            var legacy = BrowserSettings.FromLegacy(customization.Current);
            store.Save(legacy with { BrowserUseEnabled = false }); // 旧模型默认 true 不代表用户显式授权控制。
            _browserSettings.ViewModel.Attach(_browserSettingsRoot());
        }
        catch (Exception error)
        {
            _vm?.Timeline.AddNotification("浏览器设置迁移失败（保留默认值）：" + error.GetBaseException().Message);
        }
    }

    private IEnumerable<BrowserView> BrowserViews()
    {
        if (_workbenchPages.ContainsKey("browser") && _workbenchPages["browser"].Content is BrowserView page) yield return page;
        if (WorkspacePanel is not { } panel) yield break;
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
