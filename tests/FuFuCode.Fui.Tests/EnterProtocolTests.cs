using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class EnterProtocolTests
{
    internal static void Run()
    {
        EnhancedEnterParsing();
        ProfilesAndPersistence();
        IdleRouting();
        SlashCompletionRouting();
        BusyRouting();
        KeyboardReporting();
    }

    private static void EnhancedEnterParsing()
    {
        var cases = new (string Sequence, ConsoleModifiers Modifiers)[]
        {
            ("\x1b[13;2u", ConsoleModifiers.Shift),
            ("\x1b[13;5u", ConsoleModifiers.Control),
            ("\x1b[13;6u", ConsoleModifiers.Control | ConsoleModifiers.Shift),
            ("\x1b[27;2;13~", ConsoleModifiers.Shift),
            ("\x1b[27;5;13~", ConsoleModifiers.Control),
            ("\x1b[27;6;13~", ConsoleModifiers.Control | ConsoleModifiers.Shift)
        };
        foreach (var item in cases)
        {
            var key = Parse(item.Sequence);
            Eq(ConsoleKey.Enter, key.Key, item.Sequence + " key");
            Eq(item.Modifiers, key.Modifiers, item.Sequence + " modifiers");
        }
        Eq(ConsoleKey.Escape, Parse("\x1b[27u").Key, "kitty disambiguation preserves bare Escape");
        Eq(ConsoleKey.Tab, Parse("\x1b[9;2u").Key, "kitty disambiguation preserves Shift+Tab");
        Eq(ConsoleModifiers.Shift, Parse("\x1b[9;2u").Modifiers, "Shift+Tab keeps its modifier");
        Eq(ConsoleKey.DownArrow, Parse("\x1b[1;1B").Key, "CSI modifier arrows decode");
        Eq(ConsoleKey.UpArrow, Parse("\x1b[1;1:1A").Key, "CSI event-type arrows decode");
        Eq(ConsoleKey.DownArrow, Parse("\x1bOB").Key, "SS3 arrows decode");
        Eq(ConsoleKey.Tab, Parse("\x1b[Z").Key, "xterm backtab decodes");
        Eq(ConsoleModifiers.Shift, Parse("\x1b[Z").Modifiers, "xterm backtab preserves Shift");

        // Win32 Input Mode (CSI ? 9001 h) disambiguation for Windows Terminal.
        var winShiftEnter = Parse("\x1b[13;28;13;1;16;1_");
        Eq(ConsoleKey.Enter, winShiftEnter.Key, "win32 Shift+Enter key");
        Eq(ConsoleModifiers.Shift, winShiftEnter.Modifiers, "win32 Shift+Enter modifier");
        var winCtrlEnter = Parse("\x1b[13;28;13;1;8;1_");
        Eq(ConsoleKey.Enter, winCtrlEnter.Key, "win32 Ctrl+Enter key");
        Eq(ConsoleModifiers.Control, winCtrlEnter.Modifiers, "win32 Ctrl+Enter modifier");
        var winAltEnter = Parse("\x1b[13;28;13;1;2;1_");
        Eq(ConsoleKey.Enter, winAltEnter.Key, "win32 Alt+Enter key");
        Eq(ConsoleModifiers.Alt, winAltEnter.Modifiers, "win32 Alt+Enter modifier");
    }

    private static void ProfilesAndPersistence()
    {
        Eq(FuiEnterProfiles.IdleNewlineId, FuiSettings.Default.EnterScheme, "default Enter profile is Enter-newline");
        Eq(FuiEnterAction.Newline, FuiEnterProfiles.Resolve(FuiSettings.Default, false, false, false, false),
            "default idle Enter inserts newline");
        Eq(FuiEnterAction.Send, FuiEnterProfiles.Resolve(FuiSettings.Default, false, true, false, false),
            "default idle Ctrl+Enter submits");
        Eq(FuiEnterAction.Newline, FuiEnterProfiles.Resolve(FuiSettings.Default, true, false, false, false),
            "default busy Enter inserts newline");
        Eq(FuiEnterAction.Queue, FuiEnterProfiles.Resolve(FuiSettings.Default, true, false, true, false),
            "default busy Shift+Enter queues");
        Eq(FuiEnterAction.Steer, FuiEnterProfiles.Resolve(FuiSettings.Default, true, true, false, false),
            "default busy Ctrl+Enter steers");
        Eq(FuiEnterAction.Newline, FuiEnterProfiles.Resolve(FuiSettings.Default, true, false, true, true),
            "Alt+Enter always newlines");

        var send = FuiSettings.Default with { EnterScheme = FuiEnterProfiles.IdleSendId };
        Eq(FuiEnterAction.Send, FuiEnterProfiles.Resolve(send, false, false, false, false),
            "Enter-sends idle Enter");
        Eq(FuiEnterAction.Newline, FuiEnterProfiles.Resolve(send, false, false, true, false),
            "Enter-sends idle Shift+Enter is newline");
        Eq(FuiEnterAction.Steer, FuiEnterProfiles.Resolve(send, true, false, false, false),
            "Enter-sends busy Enter is steer");
        Eq(FuiEnterAction.Queue, FuiEnterProfiles.Resolve(send, true, true, false, false),
            "Enter-sends busy Ctrl+Enter is queue");

        var definition = FuiSettingCatalog.Find("enter-scheme");
        Require(definition is { Kind: FuiSettingKind.Choice, Options.Count: 2 },
            "Enter scheme is a two-profile setting");
        Require(FuiCommands.HelpFor(FuiSettings.Default).Contains("Ctrl+Enter 插队", StringComparison.Ordinal) &&
                FuiCommands.HelpFor(FuiSettings.Default).Contains("Shift+Enter 排队", StringComparison.Ordinal),
            "help follows the default Enter profile");
        var selectableStore = FuiSettingsStore.CreateEphemeral();
        var selectable = new TuiController(new BusySession(), CancellationToken.None, settings: selectableStore);
        Type(selectable, "/settings");
        Press(selectable, ConsoleKey.Enter, ctrl: true);
        Type(selectable, "Enter 方案");
        Press(selectable, ConsoleKey.Enter);
        Eq(FuiEnterProfiles.IdleSendId, selectableStore.Current.EnterScheme,
            "settings center cycles to the alternate Enter profile");

        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var update = store.Update(settings => settings with { EnterScheme = FuiEnterProfiles.IdleSendId });
            Require(update.Ok, update.Error ?? "Enter profile update failed");
            var reloaded = FuiSettingsStore.Load(root.FullName);
            Eq(FuiEnterProfiles.IdleSendId, reloaded.Current.EnterScheme, "Enter profile persisted");
            using var document = JsonDocument.Parse(File.ReadAllText(reloaded.Path));
            Eq(FuiEnterProfiles.IdleSendId, document.RootElement.GetProperty("enterScheme").GetString(),
                "Enter profile JSON field");
        }
        finally { root.Delete(true); }
    }

    private static void IdleRouting()
    {
        var defaultSession = new BusySession();
        var defaultUi = new TuiController(defaultSession, CancellationToken.None);
        Type(defaultUi, "line");
        Press(defaultUi, ConsoleKey.Enter);
        Eq("line\n", defaultUi.View().Draft, "default Enter inserts newline");
        Eq(0, defaultSession.Sent.Count, "default Enter does not submit");
        Press(defaultUi, ConsoleKey.Enter, ctrl: true);
        Eq("line\n", defaultSession.Sent.Single(), "default Ctrl+Enter submits");
        Eq("", defaultUi.View().Draft, "sent draft clears after acknowledgement");

        var sendSession = new BusySession();
        var send = new TuiController(sendSession, CancellationToken.None, settings: StoreFor(FuiEnterProfiles.IdleSendId));
        Type(send, "send me");
        Press(send, ConsoleKey.Enter);
        Eq("send me", sendSession.Sent.Single(), "Enter-sends profile sends on Enter");

        var shiftSession = new BusySession();
        var shift = new TuiController(shiftSession, CancellationToken.None, settings: StoreFor(FuiEnterProfiles.IdleSendId));
        Type(shift, "line");
        Press(shift, ConsoleKey.Enter, shift: true);
        Eq("line\n", shift.View().Draft, "Shift+Enter inserts a newline");
        Eq(0, shiftSession.Sent.Count, "Shift+Enter never submits in the idle profile");

        var altSession = new BusySession();
        var alt = new TuiController(altSession, CancellationToken.None);
        Type(alt, "a");
        Press(alt, ConsoleKey.Enter, alt: true);
        Type(alt, "b");
        Press(alt, ConsoleKey.J, ctrl: true);
        Eq("a\nb\n", alt.View().Draft, "Alt+Enter and Ctrl+J remain newline");
        Eq(0, altSession.Sent.Count, "newline chords do not submit");

        var encodedSession = new BusySession();
        var encoded = new TuiController(encodedSession, CancellationToken.None);
        Type(encoded, "reported");
        encoded.Key(Parse("\x1b[13;2u"), 12, 40, 8);
        Eq("reported\n", encoded.View().Draft, "CSI-u Shift+Enter reaches the newline route");
        Eq(0, encodedSession.Sent.Count, "CSI-u Shift+Enter cannot submit");
    }

    private static void SlashCompletionRouting()
    {
        var session = new BusySession();
        var ui = new TuiController(session, CancellationToken.None);
        Type(ui, "/");
        var first = ui.View().Overlay;
        Require(first is { Selected: 0 } && first.Items.Count >= 2 &&
                first.Title.Contains("Tab 补全", StringComparison.Ordinal),
            "slash commands did not open an interactive completion overlay");
        var slashFrame = new TerminalLayout().Arrange(ui.View(), 120, 34);
        Require(slashFrame.Rows.Any(row => row.Text.Contains("输入搜索", StringComparison.Ordinal)) &&
                slashFrame.Rows.Any(row => row.Text.Contains("▸ /commands", StringComparison.Ordinal)),
            "slash completion overlay did not paint its query and selected row");
        Press(ui, ConsoleKey.DownArrow);
        var second = ui.View().Overlay;
        Require(second is { Selected: 1 } && second.Items[second.Selected].Value == "help",
            "Down did not move slash completion");
        Press(ui, ConsoleKey.UpArrow);
        Require(ui.View().Overlay is { Selected: 0 }, "Up did not return slash completion");
        Press(ui, ConsoleKey.Tab);
        Eq("/commands", ui.View().Draft, "Tab accepted the selected slash command");
    }

    private static void BusyRouting()
    {
        var (steerSession, steer) = BusyUi(FuiEnterProfiles.IdleSendId);
        Type(steer, "redirect");
        Press(steer, ConsoleKey.Enter);
        Eq("redirect", steerSession.Steered.Single(), "busy Enter steers");
        Eq("插话已提交", steer.View().Status, "steer acknowledgement is visible");
        Eq("", steer.View().Draft, "steer draft clears after acknowledgement");

        var (shiftSession, shift) = BusyUi(FuiEnterProfiles.IdleSendId);
        Type(shift, "line");
        Press(shift, ConsoleKey.Enter, shift: true);
        Eq("line\n", shift.View().Draft, "busy Shift+Enter stays a newline in Enter-sends");
        Eq(0, shiftSession.Steered.Count, "busy Shift+Enter is not routed to steer");

        var (queueSession, queue) = BusyUi(FuiEnterProfiles.IdleSendId);
        Type(queue, "follow up");
        Press(queue, ConsoleKey.Enter, ctrl: true);
        Eq("follow up", queueSession.Queued.Single(), "busy Ctrl+Enter queues");
        Eq("已排队", queue.View().Status, "queue acknowledgement is visible");

        var (combinedSession, combined) = BusyUi(FuiEnterProfiles.IdleSendId);
        Type(combined, "ctrl shift");
        Press(combined, ConsoleKey.Enter, ctrl: true, shift: true);
        Eq("ctrl shift", combinedSession.Queued.Single(), "busy Ctrl+Shift+Enter still routes to queue");

        var (commandSession, command) = BusyUi(FuiEnterProfiles.IdleSendId);
        Type(command, "/help");
        Press(command, ConsoleKey.Enter);
        Eq(0, commandSession.Steered.Count, "busy slash commands stay local instead of steering");
        Require(command.View().Overlay is { Kind: FuiOverlayKind.Help, Title: FuiHelpOverlay.ModalTitle },
            "busy /help command executes locally and opens help modal");

        var (newlineSteerSession, newlineSteer) = BusyUi(FuiEnterProfiles.IdleNewlineId);
        Type(newlineSteer, "redirect");
        Press(newlineSteer, ConsoleKey.Enter, ctrl: true);
        Eq("redirect", newlineSteerSession.Steered.Single(), "Enter-newline busy Ctrl+Enter steers");

        var (newlineSession, newline) = BusyUi(FuiEnterProfiles.IdleNewlineId);
        Type(newline, "line");
        Press(newline, ConsoleKey.Enter);
        Eq("line\n", newline.View().Draft, "Enter-newline busy Enter inserts");
        Eq(0, newlineSession.Steered.Count + newlineSession.Queued.Count,
            "Enter-newline busy Enter does not steer or queue");

        var (newlineQueueSession, newlineQueue) = BusyUi(FuiEnterProfiles.IdleNewlineId);
        Type(newlineQueue, "follow up");
        Press(newlineQueue, ConsoleKey.Enter, shift: true);
        Eq("follow up", newlineQueueSession.Queued.Single(), "Enter-newline busy Shift+Enter queues");

        var pendingSession = new BusySession();
        var pending = new TuiController(pendingSession, CancellationToken.None);
        BeginBusy(pending, FuiEnterProfiles.IdleNewlineId);
        pendingSession.SteerAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Type(pending, "keep until ack");
        Press(pending, ConsoleKey.Enter, ctrl: true);
        Eq("keep until ack", pending.View().Draft, "draft remains while steer acknowledgement is pending");
        Eq("正在提交插话", pending.View().Status, "pending steer status is explicit");
        pendingSession.SteerAck.SetResult();
        pending.Update();
        Eq("", pending.View().Draft, "draft clears only after the steer acknowledgement");
        Eq("插话已提交", pending.View().Status, "completed steer status is explicit");

        var failedSession = new BusySession { SteerFailure = new InvalidOperationException("steer rejected") };
        var failed = new TuiController(failedSession, CancellationToken.None);
        BeginBusy(failed, FuiEnterProfiles.IdleNewlineId);
        Type(failed, "keep after failure");
        Press(failed, ConsoleKey.Enter, ctrl: true);
        Eq("keep after failure", failed.View().Draft, "failed steer retains the draft");
        Eq("插话失败", failed.View().Status, "failed steer status is explicit");
        Require(failed.View().Lines.Any(line => line.Kind == "error" &&
            line.Text.Contains("steer rejected", StringComparison.Ordinal)), "failed steer displays its real error");

        var plainSession = new PlainSession();
        var plain = new TuiController(plainSession, CancellationToken.None);
        Type(plain, "initial");
        Press(plain, ConsoleKey.Enter, ctrl: true);
        Type(plain, "keep");
        Press(plain, ConsoleKey.Enter, ctrl: true);
        Eq("keep", plain.View().Draft, "missing busy route retains the draft");
        Require(plain.View().Lines.Any(line => line.Kind == "error" &&
            line.Text.Contains("未提供运行中插话", StringComparison.Ordinal)),
            "missing busy route is reported instead of silently ignored");
    }

    private static void KeyboardReporting()
    {
        var kitty = FuiTerminalDetector.Detect(Env(("KITTY_WINDOW_ID", "1")), false, false);
        Eq(TerminalKeyboardProtocols.Kitty, TerminalSurface.KeyboardReportingProtocols(kitty),
            "kitty enables CSI-u reporting");
        Eq("\x1b[>1u", TerminalSurface.KeyboardEnableSequence(TerminalKeyboardProtocols.Kitty),
            "kitty push sequence");
        Eq("\x1b[<u", TerminalSurface.KeyboardRestoreSequence(TerminalKeyboardProtocols.Kitty),
            "kitty pop sequence");

        var windows = FuiTerminalDetector.Detect(Env(("WT_SESSION", "1"), ("TERM_PROGRAM", "Windows_Terminal")),
            true, true);
        Eq(TerminalKeyboardProtocols.Win32Input,
            TerminalSurface.KeyboardReportingProtocols(windows), "Windows Terminal enables Win32Input");
        Eq("\x1b[?9001h", TerminalSurface.KeyboardEnableSequence(TerminalKeyboardProtocols.Win32Input),
            "Win32Input enable sequence");
        Eq("\x1b[?9001l", TerminalSurface.KeyboardRestoreSequence(TerminalKeyboardProtocols.Win32Input),
            "Win32Input restore sequence");
        Eq("\x1b[>4;2m", TerminalSurface.KeyboardEnableSequence(TerminalKeyboardProtocols.ModifyOtherKeys),
            "modifyOtherKeys enable sequence");
        Eq("\x1b[>4;0m", TerminalSurface.KeyboardRestoreSequence(TerminalKeyboardProtocols.ModifyOtherKeys),
            "modifyOtherKeys restore sequence");

        var xterm = FuiTerminalDetector.Detect(Env(("TERM", "xterm-256color")), false, false);
        Eq(TerminalKeyboardProtocols.ModifyOtherKeys, TerminalSurface.KeyboardReportingProtocols(xterm),
            "xterm TERM evidence enables modifyOtherKeys");

        var tmux = FuiTerminalDetector.Detect(Env(("TMUX", "1"), ("TERM_PROGRAM", "WezTerm")), false, false);
        Eq(TerminalKeyboardProtocols.None, TerminalSurface.KeyboardReportingProtocols(tmux),
            "multiplexers do not receive unsafe keyboard mode changes");
        Require(TerminalSurface.RestoreSequence(true, TuiTheme.Unstyled,
                TerminalKeyboardProtocols.ModifyOtherKeys).Contains("\x1b[>4;0m", StringComparison.Ordinal),
            "surface restoration disables modifyOtherKeys");
    }

    private static (BusySession Session, TuiController Ui) BusyUi(string profile)
    {
        var session = new BusySession();
        var ui = new TuiController(session, CancellationToken.None, settings: StoreFor(profile));
        BeginBusy(ui, profile);
        return (session, ui);
    }

    private static void BeginBusy(TuiController ui, string profile)
    {
        Type(ui, "initial");
        Press(ui, ConsoleKey.Enter, ctrl: profile == FuiEnterProfiles.IdleNewlineId);
        Eq(true, ui.View().Busy, "fixture enters busy state");
    }

    private static FuiSettingsStore StoreFor(string profile)
    {
        var store = FuiSettingsStore.CreateEphemeral();
        var result = store.Update(settings => settings with { EnterScheme = profile });
        Require(result.Ok, result.Error ?? "fixture settings update failed");
        return store;
    }

    private static ConsoleKeyInfo Parse(string sequence)
    {
        var parser = new PasteKeys();
        long now = 0;
        foreach (var c in sequence)
        {
            var key = c == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0;
            parser.Feed(new(c, key, false, false, false), ++now);
        }
        return parser.Read() ?? throw new Exception("enhanced Enter sequence did not decode: " + sequence);
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var c in text) ui.Key(new(c, (ConsoleKey)0, false, false, false), 12, 40, 8);
    }

    private static void Press(TuiController ui, ConsoleKey key, bool ctrl = false, bool shift = false,
        bool alt = false) =>
        ui.Key(new('\0', key, shift, alt, ctrl), 12, 40, 8);

    private static DirectoryInfo NewRoot()
    {
        var basePath = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(basePath, "fui-enter-" + Guid.NewGuid().ToString("N")));
    }

    private static IReadOnlyDictionary<string, string?> Env(params (string Key, string Value)[] values) =>
        values.ToDictionary(item => item.Key, item => (string?)item.Value, StringComparer.OrdinalIgnoreCase);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class BusySession : ITuiSession, IFuiBusyPromptSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();

        public string Project => @"C:\fixture\fui";
        public string Id => "enter-protocol";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public List<string> Sent { get; } = [];
        public List<string> Steered { get; } = [];
        public List<string> Queued { get; } = [];
        public TaskCompletionSource? SteerAck { get; set; }
        public Exception? SteerFailure { get; init; }

        public Task SendAsync(string text, CancellationToken ct)
        {
            Sent.Add(text);
            return Task.CompletedTask;
        }

        public Task SteerAsync(string text, CancellationToken ct)
        {
            Steered.Add(text);
            return SteerFailure is null ? SteerAck?.Task ?? Task.CompletedTask : Task.FromException(SteerFailure);
        }

        public Task QueueAsync(string text, CancellationToken ct)
        {
            Queued.Add(text);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PlainSession : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();

        public string Project => @"C:\fixture\fui";
        public string Id => "plain";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public List<string> Sent { get; } = [];

        public Task SendAsync(string text, CancellationToken ct)
        {
            Sent.Add(text);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
