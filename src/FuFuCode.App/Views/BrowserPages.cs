using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuFuCode.App.Features.BrowserExperience;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Features.Shortcuts;

namespace FuFuCode.App.Views;

/// <summary>浏览器页：创建内置浏览器页、打开链接、注册浏览器动作与按键转发。</summary>
internal sealed class BrowserPages(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    private Views.BrowserView? _browserActionTarget;
    private Views.BrowserView? BrowserActionTarget => _browserActionTarget ??
        FindBrowser(_shell.Overlays.OverlayReturnFocus ?? _shell.Window.FocusManager?.GetFocusedElement() as Control) ??
        (_shell.WorkbenchPages.ContainsKey("browser") ? _shell.WorkbenchPages["browser"].Content as Views.BrowserView : null);
    private static Views.BrowserView? FindBrowser(Control? control) => control as Views.BrowserView ??
        control?.GetVisualAncestors().OfType<Views.BrowserView>().FirstOrDefault();
    /// <summary>
    /// 在右侧 Workbench 的内置浏览器打开一个地址；浏览器不可用时返回 false，由调用方退回系统浏览器。
    /// 返回 true 只表示导航已发起，不等待页面加载完成。
    /// </summary>
    internal bool OpenUrlInBrowser(string url)
    {
        if (!BuiltInBrowserSupport.IsSupportedOnCurrentOs || string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            _shell.Dock.OpenDockPage("browser", DockZone.Right);
            if (!_shell.WorkbenchPages.ContainsKey("browser")) return false;
            if (_shell.WorkbenchPages["browser"].Content is not Views.BrowserView view) return false;

            view.ViewModel.AddressText = url;
            if (view.ViewModel.NavigateCommand.CanExecute(null)) view.ViewModel.NavigateCommand.Execute(null);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal Views.BrowserView CreateBrowserPage()
    {
        _shell.Browser.EnsureBrowserStores();
        var view = new Views.BrowserView(_shell.Browser.BrowserBookmarks, _shell.Browser.BrowserHistory, _shell.Browser.BrowserDownloads);
        view.NativeShortcutHandler = (key, modifiers) => RouteNativeBrowserShortcut(view, key, modifiers);
        view.ChatReferenceRequested += (_, reference) => _shell.Browser.OnChatReferenceRequested(view, reference);
        view.ViewModel.FullViewChanged += (_, full) => _shell.SetBrowserFullView(full);
        // BRW-1：新页面立即读取当前浏览器设置（显示完整网址 + Agent 控制门禁），不等下一次设置变化。
        if (_shell.Browser.SettingsHost?.ViewModel is { } settings)
        {
            _shell.Browser.ApplyLatestBrowserSettings(view);
        }
        return view;
    }
    internal void RegisterBrowserActions()
    {
        foreach (var entry in BrowserSurfaceActions.Catalog)
        {
            var id = entry.Id;
            _shell.Register(id, entry.Title, "浏览器", "", entry.Description,
                () => { BrowserSurfaceActions.TryExecute(BrowserActionTarget, id); return Task.CompletedTask; },
                () => BrowserSurfaceActions.GetDisabledReason(BrowserActionTarget, id));
        }
    }
    private bool RouteNativeBrowserShortcut(Views.BrowserView view, uint virtualKey, KeyModifiers modifiers)
    {
        if (_shell.Shortcuts.Manager is null || _shell.Shortcuts.Page?.IsRecording == true) return false;
        var matches = _shell.Shortcuts.Actions.Where(a => a.Scope == ShortcutScope.Browser &&
            _shell.Shortcuts.Manager.EffectiveGestures(a).Any(g => BrowserVirtualKeys.Of(g.Key) == virtualKey && g.Modifiers == modifiers)).ToArray();
        if (matches.Length == 0)
        {
            // Suppress WebView2's old defaults when that gesture has been rebound/disabled.
            return BrowserSurfaceActions.Catalog.SelectMany(a => ShortcutDefaults.DefaultGestures(a.Id))
                .Any(g => BrowserVirtualKeys.Of(g.Key) == virtualKey && g.Modifiers == modifiers);
        }
        Dispatcher.UIThread.Post(async () =>
        {
            if (matches.Length > 1) { _shell.ViewModel?.Timeline.AddNotification("浏览器快捷键冲突，请在设置中修改。"); return; }
            var prior = _browserActionTarget; _browserActionTarget = view;
            try { await _shell.Actions.ExecuteAsync(matches[0].Id); }
            finally { _browserActionTarget = prior; }
        });
        return true;
    }
}

internal static class BrowserVirtualKeys
{
    internal static uint Of(Key key)
    {
        if (key >= Key.A && key <= Key.Z) return (uint)(0x41 + key - Key.A);
        if (key >= Key.D0 && key <= Key.D9) return (uint)(0x30 + key - Key.D0);
        if (key >= Key.F1 && key <= Key.F24) return (uint)(0x70 + key - Key.F1);
        if (key >= Key.NumPad0 && key <= Key.NumPad9) return (uint)(0x60 + key - Key.NumPad0);
        return key switch { Key.Back => 8, Key.Tab => 9, Key.Return => 13, Key.Escape => 27, Key.Space => 32,
            Key.PageUp => 33, Key.PageDown => 34, Key.End => 35, Key.Home => 36, Key.Left => 37, Key.Up => 38,
            Key.Right => 39, Key.Down => 40, Key.Insert => 45, Key.Delete => 46, Key.OemPlus => 187,
            Key.OemMinus => 189, Key.OemComma => 188, Key.OemPeriod => 190, _ => key.ToString() switch {
                "OemSemicolon" or "Oem1" => 186, "OemQuestion" or "Oem2" => 191, "OemTilde" or "Oem3" => 192,
                "OemOpenBrackets" or "Oem4" => 219, "OemPipe" or "Oem5" => 220, "OemCloseBrackets" or "Oem6" => 221,
                "OemQuotes" or "Oem7" => 222, "OemBackslash" or "Oem102" => 226, "Multiply" => 106, "Add" => 107,
                "Subtract" => 109, "Decimal" => 110, "Divide" => 111, "NumLock" => 144, "Scroll" => 145,
                "CapsLock" or "Capital" => 20, "Pause" => 19, "PrintScreen" => 44, _ => 0 } };
    }
}
