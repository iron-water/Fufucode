using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using Fufucode.App.Features.Shortcuts;

namespace Fufucode.App.Views;

/// <summary>快捷键：绑定加载、动作清单与标签刷新、可配置快捷键的路由。</summary>
internal sealed class ShortcutRouting(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal ShortcutManagerViewModel Manager { get; set; } = null!;
    internal ShortcutsPage Page { get; set; } = null!;
    internal ShortcutAction[] Actions { get; set; } = [];
    private string _shortcutActionSignature = "";
    internal ShortcutManagerViewModel ShortcutsForTesting => Manager;
    internal bool RouteShortcutForTesting(Key key, KeyModifiers modifiers) =>
        _shell.Overlays.HandleGlobalShortcut(new KeyEventArgs { Key = key, KeyModifiers = modifiers });

    internal void InitializeShortcuts()
    {
        var store = new ShortcutBindingsStore(Program.SelfTestDataRoot ?? _shell.Options.CreateAppDataLayout().Root);
        Manager = new(() => store);
        SyncShortcutCatalog();
        Manager.Changed += UpdateShortcutLabels;
        Page = new(Manager) { CompositionProbe = IsShortcutCompositionActive };
        _shell.Actions.Changed += OnShortcutCapabilitiesChanged;
        UpdateShortcutLabels();
    }

    /// <summary>
    /// 动作目录可能因插件页启停而增长/收缩；快捷键目录必须同步重建，
    /// 不能只在启动时投影一次。
    /// </summary>
    private void SyncShortcutCatalog()
    {
        var signature = string.Join("|", _shell.Actions.Actions.Select(action => action.Id).OrderBy(id => id, StringComparer.Ordinal));
        if (signature == _shortcutActionSignature) return;
        _shortcutActionSignature = signature;
        Actions = _shell.Actions.Actions.Select(action => new ShortcutAction(action.Id, action.Title, action.Group,
            ShortcutDefaults.ScopeOf(action.Id), ShortcutDefaults.DefaultGestures(action.Id), action.Description)).ToArray();
        Manager.SetActions(Actions, _shell.Actions.GetDisabledReason);
        UpdateShortcutLabels();
    }

    internal void UpdateShortcutLabels()
    {
        _shell.Actions.UpdateShortcutLabels(Label);
        _shell.TerminalPage?.UpdateShortcutLabels(Label);
        string Label(string id) => Actions.FirstOrDefault(action => action.Id == id) is { } action ? Manager.BindingText(action) : string.Empty;
    }

    internal void OnShortcutCapabilitiesChanged()
    {
        SyncShortcutCatalog();
        foreach (var row in Manager.Rows)
            row.RefreshUnavailable(() => _shell.Actions.GetDisabledReason(row.Id));
    }

    internal bool IsShortcutCompositionActive() => IsShortcutCompositionActive(_shell.Window.FocusManager?.GetFocusedElement() as Control);
    internal static bool IsShortcutCompositionActive(Control? focused) =>
        focused?.GetVisualDescendants()
            .OfType<TextPresenter>().Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText)) == true;

    internal bool RouteConfiguredShortcut(KeyEventArgs e, Control? focused)
    {
        if (Manager is null) return false;
        if (_shell.TerminalPage is { } terminalPage &&
            (ReferenceEquals(focused, terminalPage.View) || focused?.GetVisualAncestors().Any(x => ReferenceEquals(x, terminalPage.View)) == true))
            return TryScope(ShortcutScope.Terminal);
        if (focused is TextBox && TryScope(ShortcutScope.Editor)) return true;
        if (focused?.GetVisualAncestors().Any(x => x is Views.BrowserView) == true && TryScope(ShortcutScope.Browser)) return true;
        if (_shell.ViewModel?.IsChatPage == true && TryScope(ShortcutScope.Chat)) return true;
        return TryScope(ShortcutScope.Global);

        bool TryScope(ShortcutScope scope)
        {
            var candidates = Actions.Where(action => action.Scope == scope &&
                Manager.EffectiveGestures(action).Any(gesture => gesture.Key == e.Key && gesture.Modifiers == e.KeyModifiers)).ToArray();
            if (candidates.Length == 0) return false;
            if (candidates.Length == 1 && candidates[0].Id == "terminal.copy-or-interrupt" && focused is TextBox text &&
                (!ReferenceEquals(text, _shell.TerminalPage?.CommandInput) || !string.IsNullOrEmpty(text.SelectedText))) return false;
            if (candidates.Length > 1)
            {
                _shell.ViewModel?.Timeline.AddNotification("快捷键冲突，请在设置中修改：" + string.Join("、", candidates.Select(action => action.Title)));
                return true;
            }
            _ = _shell.Actions.ExecuteAsync(candidates[0].Id);
            return true;
        }
    }
}
