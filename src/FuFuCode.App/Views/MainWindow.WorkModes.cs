using System;
using System.Collections.Generic;
using System.Linq;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;

namespace FuFuCode.App;

public partial class MainWindow
{
    // Settings and auxiliary pages inherit the development mode they were opened from.
    private AppPage WorkMode => _vm?.CurrentPage is AppPage.Chat or AppPage.Graph
        ? _vm.CurrentPage : _vm?.IsSettingsPage == true && _settingsReturnPage is AppPage.Chat or AppPage.Graph
            ? _settingsReturnPage : Graph.LastWorkMode;

    private bool DockPageAllowedInMode(string id)
    {
        if (id == "graph-structure") return false;
        if (Graph.GraphEntryPending) return id is "overview" or "notifications";
        if (WorkMode == AppPage.Graph)
            return id is "overview" or "notifications" or "sidechat" ||
                Graph.GraphEnabled && Graph.Workspace is not null && (id is "graph-properties" or "graph-tickets" or "graph-history");
        return !id.StartsWith("graph-", StringComparison.Ordinal) ||
            Graph.GraphEnabled && Graph.Workspace is not null && id == "graph-minimap";
    }

    private bool CanOpenDockPage(string id) => _workbenchPages.ContainsKey(id) && DockPageAllowedInMode(id);
    private IEnumerable<Views.WorkbenchPage> ModePages => _workbenchPages.Values.Where(page => DockPageAllowedInMode(page.Id));

    private static string DockPageActionId(string id) => id switch
    {
        "graph.properties" => "graph-properties", "graph.tickets" => "graph-tickets",
        "graph.history" => "graph-history", "graph.minimap" => "graph-minimap",
        _ => id.StartsWith("page.", StringComparison.Ordinal) ? id[5..] : id.Split('.')[0]
    };
    private bool IsDockPageAction(string id) => _workbenchPages.KnownPageIds.Contains(DockPageActionId(id));

    private string? ModeActionUnavailable(string id)
    {
        if (IsDockPageAction(id) && !DockPageAllowedInMode(DockPageActionId(id))) return "此页面不属于当前工作模式";
        if (id == "session.new" && WorkMode == AppPage.Graph && !Graph.GraphEnabled) return "Graph 模式已停用";
        if (id == "session.side" && Graph.GraphEntryPending) return "请先选择图所属的项目";
        if (id.StartsWith("graph.", StringComparison.Ordinal) && Graph.GraphEntryPending)
            return "请先选择图所属的项目";
        if (id.StartsWith("graph.", StringComparison.Ordinal) && id != "graph.minimap" && WorkMode != AppPage.Graph)
            return "此操作仅在 Graph 模式可用";
        if (id.StartsWith("session.", StringComparison.Ordinal) && id is not ("session.new" or "session.side") && WorkMode == AppPage.Graph)
            return "此操作仅在 Chat 模式可用";
        return null;
    }

    internal void RefreshModeLayoutForTesting() => Dock.RenderDockPages();

    private void RefreshWorkModeSurfaces()
    {
        _customization?.NotifyPagesChanged();
        _actions.RefreshCapabilities();
        if (_customization is not null) Appearance.BuildActionSurfaces(_customization.Current);
        Sessions.RefreshSessionList();
        RenderOverview();
    }
}
