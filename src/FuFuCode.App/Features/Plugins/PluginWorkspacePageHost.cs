using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Extensions;
using FuFuCode.App.Integration;
using FuFuCode.App.Views;
using FuFuCode.Core.Extensions;

namespace FuFuCode.App.Features.Plugins;

/// <summary>
/// 把 <see cref="AppExtensionHost.Pages"/> 中已激活扩展贡献的停靠工作页接入当前窗口停靠区。
/// 运行时归进程级 <see cref="AppExtensionHost"/> 所有；本宿主只为当前窗口登记与撤回页面实例。
/// </summary>
internal sealed class PluginWorkspacePageHost : IDisposable
{
    private readonly AppExtensionHost _host;
    private readonly WorkbenchPageRegistry _pages;
    private readonly Dictionary<string, IWorkspacePage> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<bool> _useMock;
    private string? _projectPath;
    private bool _started;
    private bool _disposed;

    public PluginWorkspacePageHost(WorkbenchPageRegistry pages, Func<bool> useMock, AppExtensionHost host)
    {
        _pages = pages ?? throw new ArgumentNullException(nameof(pages));
        _useMock = useMock ?? throw new ArgumentNullException(nameof(useMock));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _host.Pages.Changed += OnContributionsChanged;
        _host.Composers.Changed += OnComposerContributionsChanged;
    }

    /// <summary>页面集合变化（扩展启停）。在 UI 线程触发；宿主应重新渲染停靠区并清理布局。</summary>
    public event Action? PagesChanged;

    /// <summary>输入栏贡献变化（扩展启停）。在 UI 线程触发；宿主应刷新输入栏菜单。</summary>
    public event Action? ComposerContributionsChanged;

    public IReadOnlyDictionary<string, IWorkspacePage> ActivePages => _active;

    /// <summary>底层进程级扩展运行时。</summary>
    public ExtensionRuntime Runtime => _host.Runtime;

    /// <summary>页面构造失败原因（按扩展 ID）；成功时不存在。</summary>
    public IReadOnlyDictionary<string, string> LoadErrors => _loadErrors;

    public bool TryGet(string pageId, out IWorkspacePage page)
    {
        foreach (var item in _active.Values)
        {
            if (string.Equals(item.PageId, pageId, StringComparison.Ordinal))
            {
                page = item;
                return true;
            }
        }
        page = null!;
        return false;
    }

    public void Start(string? projectPath)
    {
        if (_started || _disposed) return;
        _started = true;
        _projectPath = projectPath;
        _host.EnsureStarted(projectPath);
        Sync();
    }

    public void SetProject(string? projectPath, bool useMock)
    {
        _projectPath = projectPath;
        _ = _host.Runtime.SetProjectAsync(projectPath);
        foreach (var page in _active.Values) page.SetProject(projectPath, useMock);
    }

    private void OnContributionsChanged()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) Sync();
        else Dispatcher.UIThread.Post(Sync);
    }

    private void OnComposerContributionsChanged()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) ComposerContributionsChanged?.Invoke();
        else Dispatcher.UIThread.Post(() => ComposerContributionsChanged?.Invoke());
    }

    private void Sync()
    {
        if (_disposed) return;
        var entries = _host.Pages.Entries
            .GroupBy(e => e.Item.PageId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var removed = false;
        foreach (var pageId in _active.Keys.ToArray())
            if (!entries.ContainsKey(pageId)) { Remove(pageId); removed = true; }

        var added = false;
        foreach (var (pageId, (extensionId, contribution)) in entries)
        {
            if (_active.ContainsKey(pageId)) continue;
            if (_pages.KnownPageIds.Contains(contribution.PageId, StringComparer.Ordinal)) continue;
            try
            {
                var created = contribution.Create();
                IWorkspacePage page = created switch
                {
                    IWorkspacePage wp => wp,
                    Control control => new ControlWorkspacePage(contribution.PageId, control),
                    _ => throw new InvalidOperationException("页面贡献没有实现宿主工作区页面契约。"),
                };
                page.SetProject(_projectPath, _useMock());
                try
                {
                    _pages.RegisterPlugin(contribution.PageId, contribution.Title, contribution.IconKey,
                        extensionId, page.View, _ => page.Dispose());
                }
                catch (InvalidOperationException error) when (error.Message.Contains("already reserved", StringComparison.Ordinal))
                {
                    _loadErrors[extensionId] = "页面 ID 已由内建宿主保留：" + contribution.PageId;
                    page.Dispose();
                    continue;
                }
                _active[pageId] = page;
                _loadErrors.Remove(extensionId);
                page.StateChanged += OnPageStateChanged;
                added = true;
            }
            catch (Exception error)
            {
                _pages.Unregister(contribution.PageId);
                _loadErrors[extensionId] = error.GetBaseException().Message;
            }
        }
        if (added || removed) PagesChanged?.Invoke();
    }

    private void OnPageStateChanged(object? sender, EventArgs e) => PagesChanged?.Invoke();

    private void Remove(string pageId)
    {
        if (!_active.Remove(pageId, out var page)) return;
        page.StateChanged -= OnPageStateChanged;
        _pages.Unregister(page.PageId); // release 回调负责 Dispose
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Pages.Changed -= OnContributionsChanged;
        _host.Composers.Changed -= OnComposerContributionsChanged;
        foreach (var pageId in _active.Keys.ToArray()) Remove(pageId);
    }
}
