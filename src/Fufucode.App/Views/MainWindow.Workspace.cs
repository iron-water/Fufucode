using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Abstractions;
using Fufucode.App.Infrastructure;
using Fufucode.App.Infrastructure.Browser;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.Library;
using Fufucode.App.Features.Plugins;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Fufucode.App;

public partial class MainWindow
{
    /// <summary>布局间隙保持 8px；透明命中区覆盖两侧，避免扩大永久空隙。</summary>
    internal const double DockSplitterSize = 8;
    internal const double DockSplitterHitSize = 24;

    private WorkbenchLayoutState _dockLayout = new();
    private readonly WorkbenchPageRegistry _workbenchPages = new();
    private Features.Plugins.PluginWorkspacePageHost? _pluginPageHost;
    private IWorkspacePage? _terminalPage;
    private bool _terminalPageVisible;
    private BuiltInModuleViewModel _browserModule = null!;
    private BuiltInModuleViewModel _libraryModule = null!;
    private BuiltInModuleViewModel _localReviewModule = null!;
    private LibraryService? _libraryService;
    private BrowserPageState? _browserPageState;
    private DockZone? _browserDormantZone;
    private bool _modulePreferencesCanWrite = true;
    private readonly WorkspacePanelView WorkspacePanel = new();
    private readonly OverviewView _overview = new();
    private readonly Grid _parkedPages = new() { IsVisible = false };
    private IChatSession? _workspaceSession;
    private string? _layoutContext;

    private bool _browserFullView;

    /// <summary>
    /// 浏览器全宽查看：右栏临时横跨整个工作区（左导航栏保留），不移动到别的宿主，
    /// 因此 WebView2 controller 不重建、DOM/历史保留。退出时走正常布局恢复。
    /// </summary>
    private void SetBrowserFullView(bool full)
    {
        if (_browserFullView == full) return;
        _browserFullView = full;
        Dock.ApplyWorkspaceLayout(snap: true);
    }
    private bool _resizingDock;
    private bool _syncingDockState;
    private bool _leftDrawerOpen;
    private bool _rightDrawerOpen;
    private Control? _rightReturnFocus;
    private bool _drawerWasVisible;
    private Control? _drawerReturnFocus;
    internal bool IsRightDrawerForTesting { get; private set; }
    internal IWorkspacePage? TerminalPageForTesting => _terminalPage;
    internal bool TerminalPluginAvailableForTesting => _terminalPage is not null;
    internal double RightPreferenceForTesting => _dockLayout.RightWidth;
    internal WorkbenchLayoutState DockLayoutForTesting => _dockLayout;
    internal Control PageForTesting(string id) => _workbenchPages[id].Content;
    internal BuiltInModuleViewModel BrowserModuleForTesting => _browserModule;
    internal BuiltInModuleViewModel LibraryModuleForTesting => _libraryModule;
    internal BuiltInModuleViewModel LocalReviewModuleForTesting => _localReviewModule;
    internal bool PageAvailableForTesting(string id) => CanOpenDockPage(id);

    // Resolve synchronously at click time, never after an asynchronous session switch.
    internal string AcceptLibraryCitation(string text)
    {
        if (_vm is not { IsChatPage: true } target || string.IsNullOrWhiteSpace(text))
            return "引用已复制；请先打开目标主聊天会话，再生成引用。";
        var applied = target.Input.ApplyExternalText(text);
        var message = applied
            ? "资料引用已插入当前主聊天草稿，尚未发送。"
            : "当前主聊天已有草稿；资料引用已保存为待恢复文本，未覆盖草稿。";
        target.Timeline.AddNotification(message);
        _chatPage.Input.Focus();
        return message;
    }

    /// <summary>
    /// 浏览器引用/标注进入当前主聊天草稿：与资料库引用同一套“不覆盖已有草稿”语义。
    /// 标注截图先真实落盘，再由聊天附件读取；发送失败如实提示，不伪造成功。
    /// </summary>
    internal async Task<string> AcceptBrowserReferenceAsync(BrowserChatReference reference)
    {
        if (_vm is not { IsChatPage: true } target)
            return "网页引用已复制；请先打开目标主聊天会话，再生成引用。";
        var imageMarkdown = string.Empty;
        if (reference.ImagePath is { Length: > 0 } path)
        {
            try { target.Input.AddAttachment(await AttachedFile.LoadAsync(path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                target.Timeline.AddNotification("标注截图附加失败：" + error.Message);
            }
            // 聊天时间线渲染 Markdown：用绝对路径引用，用户消息气泡里直接能看到标注截图。
            imageMarkdown = "\n\n![网页标注](" + path.Replace("\\", "/") + ")";
        }
        var applied = target.Input.ApplyExternalText(reference.Text + imageMarkdown);
        var message = applied
            ? "网页内容已插入当前主聊天草稿，尚未发送。"
            : "当前主聊天已有草稿；网页内容已保存为待恢复文本，未覆盖草稿。";
        target.Timeline.AddNotification(message);
        _chatPage.Input.Focus();
        return message;
    }

    private void InitializeWorkspaceShell()
    {
        Dock.LeftDockMotion = new(SidebarBorder, LeftPanelSplitter, (extent, gap) =>
        {
            ShellGrid.ColumnDefinitions[0].Width = new GridLength(extent);
            ShellGrid.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.RightDockMotion = new(RightPanelBorder, RightPanelSplitter, (extent, gap) =>
        {
            WorkspaceShell.ColumnDefinitions[2].Width = new GridLength(extent);
            WorkspaceShell.ColumnDefinitions[1].Width = new GridLength(gap);
        });
        Dock.BottomDockMotion = new(TerminalBorder, TerminalSplitter, (extent, gap) =>
        {
            WorkspaceShell.RowDefinitions[2].Height = new GridLength(extent);
            WorkspaceShell.RowDefinitions[1].Height = new GridLength(gap);
        });
        Closed += (_, _) =>
        {
            Dock.LeftDockMotion.Dispose();
            Dock.RightDockMotion.Dispose();
            Dock.BottomDockMotion.Dispose();
        };
        ShellGrid.Children.Add(_parkedPages);
        var (files, changes) = WorkspacePanel.TakeDockPages();
        Add("overview", "会话", "AppsList", _overview);
        _overview.DataContextChanged += (_, _) => RenderOverview();
        Add("files", "文件", "Folder", files);
        Add("changes", "变更", "Branch", changes);
        // 浏览器、资料库、本地审查归 App 内建（D3），通过可选页面注册表管理生命周期。
        _workbenchPages.RegisterOptional("browser", "浏览器", "Globe", "builtin.browser",
            BrowserPages.CreateBrowserPage, control => (control as IDisposable)?.Dispose());
        _workbenchPages.RegisterOptional("library", "资料库", "Library", "builtin.library",
            CreateLibraryPage, control => (control as Features.Library.LibraryPageView)?.Detach());
        _workbenchPages.RegisterOptional("local-review", "本地审查", "Branch", "builtin.local-review",
            LocalReview.CreateLocalReviewPage, control => (control as Features.LocalReview.LocalReviewPageView)?.Detach());
        _browserModule = new("builtin.browser", "浏览器", Modules.SetBrowserModuleEnabled);
        _libraryModule = new("builtin.library", "资料库", Modules.SetLibraryModuleEnabled);
        _localReviewModule = new("builtin.local-review", "本地审查", LocalReview.SetLocalReviewModuleEnabled);
        Add("sidechat", "侧聊", "Chat", SideChat.CreateSideChatHost());
        WorkspacePanel.PreviewRequested += () => Dock.OpenDockPage("files", DockZone.Right);
        foreach (var dock in Dock.Docks())
        {
            dock.Catalog = _workbenchPages.Values.ToArray();
            dock.OpenRequested += Dock.MoveDockPage;
            dock.MoveRequested += Dock.MoveDockPage;
            dock.SelectRequested += id => Dock.OpenDockPage(id, dock.Zone);
            dock.CloseRequested += Dock.CloseDockPage;
            dock.FloatPageRequested += id => FloatingDock.FloatDockPage(id);
            dock.FloatRegionRequested += () => FloatingDock.FloatDockRegion(dock.Zone);
            dock.PinRequested += id =>
            {
                if (!_dockLayout.PinnedPages.Remove(id)) _dockLayout.PinnedPages.Add(id);
                Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions();
            };
            dock.ReorderRequested += (id, index) => { _dockLayout.Reorder(id, index); Dock.RenderDockPages(); Dock.SaveWorkspaceDimensions(); };
            dock.HideRequested += Dock.ToggleDock;
            dock.DragPositionChanged += Dock.UpdateDockDropTargetFromScreen;
            dock.PageDragged += Dock.DropDockPageAtScreen;
        }
        LeftDock.Zone = DockZone.Left; RightDock.Zone = DockZone.Right; BottomDock.Zone = DockZone.Bottom;
        Opened += (_, _) =>
        {
            Core.Diagnostics.StartupProbe.Mark("window.opened.docks", "native window shown; re-rendering docks");
            Dock.RenderDockPages();
        };
        SizeChanged += (_, _) => Dock.ApplyWorkspaceLayout(snap: true);
        _chatPage.FindControl<Border>("ComposerCard")!.SizeChanged += (_, e) =>
        {
            if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) > 0.5 && !_resizingDock)
                Dispatcher.UIThread.Post(() => Dock.ApplyWorkspaceLayout());
        };
        foreach (var splitter in new[] { LeftPanelSplitter, RightPanelSplitter, TerminalSplitter })
        {
            splitter.DragStarted += (_, _) => Dock.BeginDockResize();
            splitter.DragCompleted += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
            splitter.PointerCaptureLost += (_, _) =>
            {
                if (!_resizingDock) return;
                Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout();
            };
            splitter.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down) Dock.BeginDockResize();
            }, RoutingStrategies.Tunnel);
            splitter.KeyUp += (_, _) => { Dock.CaptureWorkspaceDimensions(); _resizingDock = false; Dock.ApplyWorkspaceLayout(); };
        }
        AddHandler(KeyDownEvent, OnWorkspaceKeyDown, RoutingStrategies.Tunnel);
        Dock.RenderDockPages();

        void Add(string id, string title, string icon, Control control) => _workbenchPages.RegisterCore(id, title, icon, control);
    }

    /// <summary>
    /// 从会话里的变更卡跳到变更面板：切到"本次会话"口径、刷新，并尽量选中被点的文件。
    /// 路径可能是工具入参里的绝对路径，也可能是项目相对路径，这里统一归一化后再匹配。
    /// </summary>
    internal async Task ShowTurnChangesAsync(string? path)
    {
        Dock.OpenDockPage("changes", DockZone.Right);
        if (_vm is not { } vm) return;
        var panel = vm.WorkspacePanel;
        if (panel.SelectedScope != WorkspaceChangeScope.SessionWrites)
            panel.SelectedScope = WorkspaceChangeScope.SessionWrites;
        await panel.RefreshChangesAsync();
        if (string.IsNullOrWhiteSpace(path)) return;

        var slash = path.Replace('\\', '/');
        var relative = slash;
        var project = Path.GetFullPath(panel.ProjectPath).Replace('\\', '/').TrimEnd('/');
        if (slash.StartsWith(project + "/", StringComparison.OrdinalIgnoreCase))
            relative = slash[(project.Length + 1)..];
        panel.SelectedChange = panel.Changes.FirstOrDefault(file =>
            string.Equals(file.Path, relative, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(file.FullPath.Replace('\\', '/'), slash, StringComparison.OrdinalIgnoreCase));
    }

    internal static void DetachWorkbenchControl(Control control)
    {
        if (control.Parent is ContentControl cc && ReferenceEquals(cc.Content, control)) cc.Content = null;
        else if (control.Parent is Panel panel) panel.Children.Remove(control);
    }

    /// <summary>收起状态的停靠区没有可见边界，拖拽时用工作区边缘这段宽度承接。</summary>
    internal const double DockEdgeDropWidth = 72;

    private void SetBrowserOcclusion(bool value)
    {
        foreach (var page in _workbenchPages.Values)
            foreach (var browser in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(page.Content).OfType<BrowserViewHost>())
                if (ReferenceEquals(TopLevel.GetTopLevel(browser), this)) browser.SetOccluded(value);
    }

    private void OnPluginPageStateChanged(object? sender, EventArgs e)
    {
        _actions.RefreshCapabilities();
        if (_terminalPage is null || _terminalPageVisible == _terminalPage.IsVisible) return;
        _terminalPageVisible = _terminalPage.IsVisible;
        if (_syncingDockState || FloatingDock.RenderingDockPages) return;
        // A selection, shell exit or clipboard capability change is not a request to open a page.
        var placed = _dockLayout.Find("terminal") is not null || _dockLayout.FindFloating("terminal") is not null;
        if (_terminalPageVisible && !placed) Dock.OpenDockPage("terminal", DockZone.Bottom);
        else if (!_terminalPageVisible && placed) Dock.CloseDockPage("terminal");
    }

    /// <summary>纯开关不重建页签或搬移页面；三区共用同一显隐刷新路径。</summary>
    private int _dockContentFreezeGeneration;

    private void OnWorkspaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (Views.TableLightboxOverlay.IsOpen(this)) return;
        if (e.Key == Key.Escape && Dock.Docks().Select(dock => dock.CancelDrag()).ToArray().Any(canceled => canceled))
        { Dock.UpdateDockDropTarget(null); e.Handled = true; return; }
        if (Overlays.HandleGlobalShortcut(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _leftDrawerOpen) { Dock.ToggleDock(DockZone.Left); e.Handled = true; }
        else if (e.Key == Key.Escape && IsRightDrawerForTesting && _rightDrawerOpen) { Dock.ToggleDock(DockZone.Right); e.Handled = true; }
    }

    private void ToggleTheme_Click(object? sender, RoutedEventArgs e)
    {
        // 明暗主题和设置页“主题”必须是同一份外观主题：统一写 ui.json，再由 Appearance.ApplyCustomization
        // 落到窗口与应用级。此前这里写 AppSettings.Theme，会被 Appearance.ApplyCustomization 用外观主题
        // 立即覆盖（窗口被钉在旧变体、应用级被重置成跟随系统），表现为“切了又弹回去”。
        if (_customization is null) return;
        var next = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? "light" : "dark";
        _customization.Change(settings => settings with { Theme = next });
    }
    private void RestoreFocus(Control? control) => Dispatcher.UIThread.Post(() => { if (!_closed && control?.IsEffectivelyVisible == true) control.Focus(); });
}
