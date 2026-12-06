using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.Extensions.Terminal;
using Fufucode.Extensions.Terminal.Features.TerminalExperience;
using Fufucode.Extensions.Terminal.Infrastructure;
using Fufucode.Extensions.Terminal.ViewModels;
using Fufucode.Extensions.Terminal.Views;

namespace Fufucode.App.Terminal.Tests;

internal static partial class Program
{
    private static T Complete<T>(Task<T> task)
    {
        WaitFor(() => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Func<bool> condition, int milliseconds = 5000)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.ElapsedMilliseconds > milliseconds) throw new TimeoutException("Terminal check did not complete.");
            using var slice = new CancellationTokenSource(15);
            Dispatcher.UIThread.MainLoop(slice.Token);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void RunNativeExperienceChecks()
    {
        RunThemeChecks();
        RunSessionLifecycleChecks();
        RunPasteAndKeyboardChecks();
        RunMouseChecks();
    }

    private static void RunThemeChecks()
    {
        using var harness = new Harness();
        harness.Ready();
        harness.Window.RequestedThemeVariant = ThemeVariant.Light;
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { Theme = "follow" });
        harness.Tab.Buffer.Append("\u001bcD\u001b[31mR\u001b[38;2;222;227;236mT\u001b[mN\u001b[7mV\u001b[m");
        harness.Ready();
        var cells = harness.Tab.Snapshot.Lines[0];
        Check(harness.Surface.ColorScheme == TerminalColorScheme.Light, "terminal-follows-light-window");
        Check(cells[0].Foreground == TerminalColor.Default && cells[2].Foreground == TerminalColor.Rgb(0xDEE3EC),
            "terminal-distinguishes-default-from-identical-rgb");
        Check(harness.Surface.ResolveColor(cells[0]) == 0x383A42 && harness.Surface.ResolveBackground(cells[0]) == 0xFAFAFA &&
              harness.Surface.ResolveColor(cells[1]) == 0xE45649 && harness.Surface.ResolveColor(cells[2]) == 0xDEE3EC,
            "terminal-light-resolves-default-ansi-and-literal-rgb");
        Check(cells[3].Foreground == TerminalColor.Default && harness.Surface.ResolveColor(cells[4]) == 0xFAFAFA &&
              harness.Surface.ResolveBackground(cells[4]) == 0x383A42, "terminal-light-reset-and-reverse");
        Check(harness.Input.Foreground is ISolidColorBrush { Color: var fg } && fg == Color.Parse("#383A42") &&
              harness.OutputScroller.Background is ISolidColorBrush { Color: var bg } && bg == Color.Parse("#FAFAFA"),
            "terminal-light-draft-and-scroller-match-output");
        var snapshot = harness.Tab.Snapshot;
        harness.Window.RequestedThemeVariant = ThemeVariant.Dark;
        harness.Ready();
        Check(harness.Surface.ColorScheme == TerminalColorScheme.Dark && ReferenceEquals(snapshot, harness.Tab.Snapshot) &&
              harness.Surface.ResolveColor(cells[1]) == 0xE06C75, "terminal-live-theme-switch-keeps-existing-output");
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { Theme = "light", FontSize = 16 });
        harness.Ready();
        Check(harness.Surface.ColorScheme == TerminalColorScheme.Light && harness.Input.FontSize == 16 && harness.Surface.FontSizeDip == 16,
            "terminal-explicit-light-and-live-font-setting");
        harness.Window.RequestedThemeVariant = ThemeVariant.Light;
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { Theme = "dark" });
        harness.Ready();
        Check(harness.Surface.ColorScheme == TerminalColorScheme.Dark, "terminal-explicit-dark-overrides-light-window");

        var colors = new TerminalBuffer(20, 3);
        colors.Append("\u001b[38;5;196;48;5;232mX\u001b[39;49mY\u001b[31mR");
        var before = colors.Snapshot();
        Check(before.Lines[0][0].Foreground == TerminalColor.Indexed(196) &&
              TerminalColorScheme.Light.Resolve(before.Lines[0][0].Foreground) == 0xFF0000 &&
              TerminalColorScheme.Light.Resolve(before.Lines[0][0].Background, true) == 0x080808 &&
              before.Lines[0][1].Foreground == TerminalColor.Default && before.Lines[0][1].Background == TerminalColor.Default,
            "terminal-256-colors-and-default-reset");
        colors.Append("\u001b]4;1;#123456;196;#654321\u001b\\");
        var overridden = colors.Snapshot();
        Check(TerminalColorScheme.Light.Resolve(before.Lines[0][2].Foreground, overrides: overridden.PaletteOverrides) == 0x123456 &&
              TerminalColorScheme.Dark.Resolve(before.Lines[0][0].Foreground, overrides: overridden.PaletteOverrides) == 0x654321 &&
              before.PaletteOverrides?.Count == 0, "terminal-osc4-recolors-existing-cells-with-immutable-snapshot");
        colors.Append("\u001b]104;1\a");
        Check(TerminalColorScheme.Light.Resolve(before.Lines[0][2].Foreground, overrides: colors.Snapshot().PaletteOverrides) == 0xE45649,
            "terminal-osc104-restores-theme-palette");
        colors.Append("\u001b[?1049h\u001b[H\u001b[32mALT");
        Check(TerminalColorScheme.Light.Resolve(colors.Snapshot().Lines[0][0].Foreground) == 0x50A14F,
            "terminal-alternate-screen-has-theme-aware-colors");
        colors.Append("\u001b[?1049l");
        Check(RowText(colors.Snapshot(), 0) == "XYR", "terminal-theme-work-keeps-primary-screen");

        using var session = new LifecycleSession();
        using var tab = new TerminalTabViewModel(1, false, () => session);
        tab.Buffer.Append("Q\u001b[2mQ");
        var surface = new TerminalScreenControl { Session = tab };
        var drawing = new DrawingGroup();
        using (var context = drawing.Open()) surface.Render(context);
        Check(surface.CachedTextCount == 2, "terminal-dim-and-normal-text-have-distinct-cache-entries");
        surface.ApplyColorScheme(TerminalColorScheme.Light);
        Check(surface.CachedTextCount == 0, "terminal-theme-switch-invalidates-text-cache");

        harness.Surface.Focus();
        harness.Tab.Buffer.Append("\u001b[5 q");
        harness.Ready();
        Check(harness.Surface.CursorTimerRunning, "terminal-focused-blinking-cursor-starts-timer");
        harness.Tab.Buffer.Append("\u001b[6 q");
        Check(!harness.Surface.CursorTimerRunning, "terminal-steady-cursor-stops-timer");
        harness.Tab.Buffer.Append("\u001b[5 q");
        harness.View.IsVisible = false;
        WaitFor(() => !harness.Surface.CursorTimerRunning);
        Check(!harness.Surface.CursorTimerRunning, "terminal-hidden-page-stops-cursor-timer");
        harness.View.IsVisible = true;
        harness.Surface.Focus();
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { BlinkCursor = false });
        Check(!harness.Surface.CursorTimerRunning, "terminal-blink-preference-is-effective");
        harness.Ready();

        var columns = harness.Tab.Buffer.Columns;
        harness.Press(Key.OemPlus, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.Equal);
        WaitFor(() => harness.Tab.Buffer.Columns < columns);
        var zoomed = harness.Tab.Buffer.Columns;
        harness.Press(Key.D0, RawInputModifiers.Control, PhysicalKey.Digit0);
        WaitFor(() => harness.Tab.Buffer.Columns == columns && harness.Input.FontSize == harness.View.CurrentSettings.FontSize);
        Check(zoomed < columns && harness.Tab.Buffer.Columns == columns && harness.Input.FontSize == harness.View.CurrentSettings.FontSize,
            "terminal-ctrl-shift-plus-and-ctrl-zero-reset-to-configured-font");

        Window? dialog = null;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((opened, _) =>
        {
            if (opened.Title == "终端设置") dialog = opened;
        });
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { Theme = "dark" });
        harness.View.FindControl<Button>("SettingsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => dialog is not null);
        Check(dialog!.Title == "终端设置" && dialog.ActualThemeVariant == ThemeVariant.Dark &&
              harness.Window.ActualThemeVariant == ThemeVariant.Light, "terminal-settings-dialog-keeps-independent-theme");
        dialog.Height = 340;
        harness.Ready();
        var apply = dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == "应用");
        var position = apply.TranslatePoint(default, dialog);
        Check(apply.IsEffectivelyVisible && position is { } point && point.Y + apply.Bounds.Height <= dialog.ClientSize.Height + 1 &&
              dialog.GetVisualDescendants().OfType<ScrollViewer>().Any(view => view.Extent.Height > view.Viewport.Height),
            "terminal-small-settings-dialog-scrolls-with-visible-actions");
        dialog.Close(false);
        harness.Ready();
    }

    private static void RunSessionLifecycleChecks()
    {
        var sessions = new List<LifecycleSession>();
        using var dock = new TerminalDockViewModel(sessionFactory: () => { var s = new LifecycleSession(); sessions.Add(s); return s; });
        dock.Show();
        var tab = dock.SelectedTab!;
        sessions[0].OutputCallback?.Invoke("FIRST");
        Dispatcher.UIThread.RunJobs();
        sessions[0].Exit();
        Dispatcher.UIThread.RunJobs();
        Check(sessions[0].Starts == 1 && !tab.IsRunning, "terminal-exit-marks-tab-stopped");

        tab.Buffer.Append("\u001b[?1049h\u001b[?2004h\u001b[?1000h\u001b]2;OLD\a");
        var staleOutput = sessions[0].OutputCallback;
        var staleExit = sessions[0].ExitCallback;
        tab.Restart();
        staleOutput?.Invoke("STALE");
        staleExit?.Invoke(99, "stale error");
        Dispatcher.UIThread.RunJobs();
        Check(sessions.Count == 2 && sessions[0].Disposals == 1 && sessions[1].Starts == 1 && tab.IsRunning &&
              !tab.Buffer.PlainText.Contains("STALE", StringComparison.Ordinal) && !tab.Buffer.AlternateScreen &&
              !tab.Buffer.BracketedPaste && !tab.Buffer.MouseTracking && tab.ShellTitle.Length == 0,
            "terminal-restart-ignores-old-callbacks-and-resets-modes");
        var currentOutput = sessions[1].OutputCallback;
        tab.Dispose();
        currentOutput?.Invoke("AFTER DISPOSE");
        Dispatcher.UIThread.RunJobs();
        Check(sessions[1].Disposals == 1 && !tab.Buffer.PlainText.Contains("AFTER DISPOSE", StringComparison.Ordinal),
            "terminal-dispose-unsubscribes-current-session");

        var failure = new LifecycleSession { FailStart = true };
        var retry = new LifecycleSession();
        var attempt = 0;
        using (var retryTab = new TerminalTabViewModel(1, false, () => attempt++ == 0 ? failure : retry))
        {
            retryTab.Start(Environment.CurrentDirectory);
            Check(!retryTab.IsRunning && retryTab.StatusText == "启动失败", "terminal-start-failure-is-recoverable");
            retryTab.Restart();
            Check(retryTab.IsRunning && failure.Disposals == 1 && retry.Starts == 1, "terminal-retry-after-failed-start-uses-new-instance");
        }

        using (var page = new TerminalDockPage())
        {
            page.SetProject(Environment.CurrentDirectory, true);
            page.Show();
            page.SetProject(AppContext.BaseDirectory, true);
            var second = (TerminalDockViewModel)page.View.DataContext!;
            Check(!second.HasTabs && second.IsVisible, "terminal-project-switch-keeps-visibility-without-starting-shell");
            page.ApplySettings(page.Settings with { FontSize = 17, Theme = "light", ScrollbackLines = 21 });
            Check(second.Settings.FontSize == 17 && second.Settings.ScrollbackLines == 21 && second.Settings.Theme == "light",
                "terminal-page-settings-update-inactive-container-new-tabs");
        }

        Check(TerminalSettings.Default.Theme == "follow" &&
              (TerminalSettings.Default with { Theme = "LIGHT" }).Normalize().Theme == "light" &&
              (TerminalSettings.Default with { Theme = null! }).Normalize().Theme == "follow",
            "terminal-theme-setting-default-and-normalization");
    }

    private static void RunPasteAndKeyboardChecks()
    {
        using var harness = new Harness();
        harness.Ready();
        var confirmations = 0;
        harness.Surface.ConfirmMultilinePaste = () => { confirmations++; return Task.FromResult(false); };
        harness.ClipboardReader = () => "single line";
        Check(Complete(harness.Surface.PasteToShellAsync()) && confirmations == 0 && harness.Session.Writes[^1] == "single line",
            "terminal-single-line-paste-needs-no-confirmation");
        harness.Surface.Focus();
        harness.Press(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.V);
        harness.Ready();
        Check(harness.Session.Writes[^1] == "single line" && harness.Session.Writes.Count == 2 && harness.Tab.InputText.Length == 0,
            "terminal-ctrl-shift-v-reaches-shell-not-draft");
        harness.ClipboardReader = () => "one\ntwo";
        var writes = harness.Session.Writes.Count;
        harness.View.FindControl<MenuItem>("ContextPasteShellItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        harness.Ready();
        harness.Surface.Focus();
        harness.Press(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.V);
        harness.Ready();
        Check(confirmations == 2 && harness.Session.Writes.Count == writes, "terminal-keyboard-menu-share-multiline-confirmation");
        Check(TerminalPaste.Normalize("a\0\u001b\u0003\t\r\nb\r\u009b") == "a\t\nb\n" &&
              TerminalPaste.Encode("a\nb", true) == "\u001b[200~a\nb\u001b[201~", "terminal-paste-filters-controls-before-wrapping");

        var read = new TaskCompletionSource<string?>();
        harness.Surface.ClipboardReaderForTesting = () => read.Task;
        var pending = harness.Surface.PasteToShellAsync();
        harness.Dock.CreateTerminal();
        read.SetResult("late paste");
        Check(!Complete(pending) && harness.Session.Writes.Count == writes, "terminal-pending-direct-paste-cancels-on-tab-switch");
        var tab = harness.Tab;
        var readAfterClose = new TaskCompletionSource<string?>();
        harness.Surface.ClipboardReaderForTesting = () => readAfterClose.Task;
        pending = harness.Surface.PasteToShellAsync();
        harness.Dock.CloseTerminal(tab);
        readAfterClose.SetResult("closed tab paste");
        Check(!Complete(pending), "terminal-pending-direct-paste-cancels-on-close");

        var lifecycle = new LifecycleSession();
        var replacement = new LifecycleSession();
        var idx = 0;
        using var restartTab = new TerminalTabViewModel(1, false, () => idx++ == 0 ? lifecycle : replacement);
        restartTab.Start(Environment.CurrentDirectory);
        var restartSurface = new TerminalScreenControl { Session = restartTab };
        var confirm = new TaskCompletionSource<bool>();
        restartSurface.ClipboardReaderForTesting = () => Task.FromResult<string?>("a\nb");
        restartSurface.ConfirmMultilinePaste = () => confirm.Task;
        pending = restartSurface.PasteToShellAsync();
        lifecycle.Exit();
        restartTab.Restart();
        confirm.SetResult(true);
        Check(!Complete(pending) && replacement.Writes.Count == 0 && lifecycle.Writes.Count == 0,
            "terminal-paste-confirmation-cannot-send-to-restarted-shell");

        Check(TerminalKeySequences.Encode(Key.Up, KeyModifiers.Control, false) == "\u001b[1;5A" &&
              TerminalKeySequences.Encode(Key.Left, KeyModifiers.Control | KeyModifiers.Shift, false) == "\u001b[1;6D" &&
              TerminalKeySequences.Encode(Key.F1, KeyModifiers.None, false) == "\u001bOP" &&
              TerminalKeySequences.Encode(Key.F12, KeyModifiers.None, false) == "\u001b[24~" &&
              TerminalKeySequences.Encode(Key.Tab, KeyModifiers.Shift, false) == "\u001b[Z" &&
              TerminalKeySequences.Encode(Key.A, KeyModifiers.Control | KeyModifiers.Alt, false) is null,
            "terminal-modified-navigation-function-and-altgr-keys");
        harness.Surface.Focus();
        harness.Tab.Buffer.Append("\u001b[?1h");
        harness.Press(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp);
        Check(harness.Session.Writes[^1] == "\u001bOA", "terminal-application-cursor-keys-reach-shell");

        var reports = new TerminalBuffer(20, 6);
        reports.Append("\u001b[2;3H\u001b[6n\u001b[5n\u001b[c\u001b[>c\u001b[31mtext");
        Check(reports.TakePendingResponse() == "\u001b[2;3R\u001b[0n\u001b[?1;2c\u001b[>0;276;0c" &&
              reports.TakePendingResponse().Length == 0, "terminal-multiple-device-replies-survive-later-csi");
        reports.Append("\u001b[?1006h");
        Check(!reports.MouseTracking && reports.Snapshot().MouseSgrEncoding, "terminal-mouse-encoding-does-not-enable-tracking");
        reports.Append("\u001b[?1000h\u001b[?1006l");
        Check(reports.MouseTracking && reports.MouseMode == 1000 && !reports.Snapshot().MouseSgrEncoding,
            "terminal-mouse-tracking-is-independent-of-encoding");

        var opened = 0;
        harness.View.LinkLauncherForTesting = _ => { opened++; return Task.FromResult(true); };
        Check(Complete(harness.View.OpenLinkAsync("https://example.com/")) && opened == 1 &&
              !Complete(harness.View.OpenLinkAsync("file:///C:/Windows/notepad.exe")), "terminal-links-open-only-explicit-web-targets");
        harness.View.ApplyDisplaySettings(harness.View.CurrentSettings with { OpenLinks = false, ConfirmClose = false });
        Check(!Complete(harness.View.OpenLinkAsync("https://example.com/")) && opened == 1, "terminal-open-links-preference-is-effective");
        var closePrompts = 0;
        harness.View.ConfirmCloseForTesting = _ => { closePrompts++; return Task.FromResult(false); };
        var countBeforeClose = harness.Dock.Tabs.Count;
        var closing = harness.View.CloseSelectedAsync();
        WaitFor(() => closing.IsCompleted);
        Check(harness.Dock.Tabs.Count == countBeforeClose - 1 && closePrompts == 0, "terminal-confirm-close-disabled-closes-running-tab");
    }

    private static void RunMouseChecks()
    {
        using var harness = new Harness();
        WaitFor(() => harness.Tab.Buffer.Rows > 12);
        harness.Tab.Buffer.Append("\u001bc");
        for (var row = 0; row < 80; row++) harness.Tab.Buffer.Append($"mouse row {row}\r\n");
        harness.Tab.Buffer.Append("\u001b[?1002h\u001b[?1006h");
        harness.Ready();
        var history = harness.Tab.Snapshot.Lines.Length - harness.Tab.Buffer.Rows;
        Point Cell(int column, int row) => harness.PointOnSurface(
            TerminalScreenControl.OriginX + column * harness.Surface.CellWidth + 2,
            TerminalScreenControl.OriginY + (history + row) * harness.Surface.CellHeight + 2);
        var start = Cell(2, 1);
        var end = Cell(3, 1);
        var writes = harness.Session.Writes.Count;
        harness.Window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        harness.Window.MouseMove(end, RawInputModifiers.None);
        harness.Window.MouseUp(end, MouseButton.Left, RawInputModifiers.Shift);
        Check(harness.Session.Writes.Skip(writes).SequenceEqual(new[] { "\u001b[<0;3;2M", "\u001b[<32;4;2M", "\u001b[<0;4;2m" }),
            "terminal-sgr-mouse-drag-uses-live-screen-coordinates-and-paired-release");
        harness.Tab.Buffer.Append("\u001b[?1003h");
        harness.Window.MouseMove(start, RawInputModifiers.None);
        Check(harness.Session.Writes[^1] == "\u001b[<35;3;2M", "terminal-any-event-mouse-reports-unpressed-motion");
        harness.Tab.Buffer.Append("\u001b[?1000h\u001b[?1006l");
        harness.Window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        harness.Window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);
        Check(harness.Session.Writes[^2] == "\u001b[M #\"" && harness.Session.Writes[^1] == "\u001b[M##\"",
            "terminal-legacy-mouse-encoding-remains-available");
        writes = harness.Session.Writes.Count;
        harness.Window.MouseDown(start, MouseButton.Left, RawInputModifiers.Shift);
        harness.Window.MouseMove(end, RawInputModifiers.Shift);
        harness.Window.MouseUp(end, MouseButton.Left, RawInputModifiers.Shift);
        Check(harness.Session.Writes.Count == writes && harness.Tab.OutputSelection.HasText, "terminal-shift-keeps-selection-with-application-mouse");
    }

    private sealed class LifecycleSession : ITerminalSession
    {
        public event Action<string>? Output;
        public event Action<int?, string?>? Exited;
        public Action<string>? OutputCallback => Output;
        public Action<int?, string?>? ExitCallback => Exited;
        public bool IsRunning { get; private set; }
        public bool FailStart { get; init; }
        public int Starts { get; private set; }
        public int Disposals { get; private set; }
        public List<string> Writes { get; } = new();
        public void Start(string workingDirectory, int columns, int rows)
        {
            Starts++;
            if (FailStart) throw new IOException("test start failure");
            IsRunning = true;
        }
        public void Write(string text) => Writes.Add(text);
        public void Resize(int columns, int rows) { }
        public void Exit() { IsRunning = false; Exited?.Invoke(0, null); }
        public void Dispose() { Disposals++; IsRunning = false; }
    }
}
