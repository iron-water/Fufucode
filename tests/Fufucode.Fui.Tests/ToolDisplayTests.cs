using System.Text.Json;
using System.Threading.Channels;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class ToolDisplayTests
{
    internal static void Run()
    {
        ViewStates();
        PersistenceAndMigration();
        Bindings();
    }

    private static void ViewStates()
    {
        var cycleStore = FuiSettingsStore.CreateEphemeral();
        var cycle = new TuiController(new Session(), CancellationToken.None, settings: cycleStore);
        Eq(false, cycle.View().ExpandTools, "tool cards default collapsed");
        Eq(false, cycle.View().DetailedTools, "collapsed cards are not detailed");

        Command(cycle, "/tools");
        Eq("compact", cycleStore.Current.ToolDetail, "/tools first state is compact");
        Eq(true, cycle.View().ExpandTools, "compact cards are expanded");
        Eq(false, cycle.View().DetailedTools, "compact cards are not detailed");
        Command(cycle, "/tools");
        Eq("detailed", cycleStore.Current.ToolDetail, "/tools second state is detailed");
        Eq(true, cycle.View().DetailedTools, "detailed cards reach the view");
        Command(cycle, "/tools");
        Eq("collapsed", cycleStore.Current.ToolDetail, "/tools cycles back to collapsed");

        Command(cycle, "/tools detailed");
        Eq("detailed", cycleStore.Current.ToolDetail, "/tools detailed switches directly to detailed");
        Command(cycle, "/tools compact");
        Eq("compact", cycleStore.Current.ToolDetail, "/tools compact switches directly to compact");
        Command(cycle, "/tools collapsed");
        Eq("collapsed", cycleStore.Current.ToolDetail, "/tools collapsed switches directly to collapsed");

        var detailedStore = FuiSettingsStore.CreateEphemeral();
        var detailed = new TuiController(new Session(), CancellationToken.None, settings: detailedStore);
        Key(detailed, ConsoleKey.O, ctrl: true);
        Eq("detailed", detailedStore.Current.ToolDetail, "Ctrl+O selects detailed");
        Eq(true, detailed.View().DetailedTools, "Ctrl+O detailed view");
        Key(detailed, ConsoleKey.O, ctrl: true);
        Eq("collapsed", detailedStore.Current.ToolDetail, "Ctrl+O toggles detailed back to collapsed");
        Eq(false, detailed.View().ExpandTools, "Ctrl+O collapse reaches the view");

        Key(detailed, ConsoleKey.O, ctrl: true);
        Key(detailed, ConsoleKey.H, alt: true);
        Eq("compact", detailedStore.Current.ToolDetail, "Alt+H switches detailed to compact");
        Eq(true, detailed.View().ExpandTools, "compact view stays expanded");
        Eq(false, detailed.View().DetailedTools, "compact view hides detailed sections");
        Key(detailed, ConsoleKey.H, alt: true);
        Eq("collapsed", detailedStore.Current.ToolDetail, "Alt+H toggles compact back to collapsed");
        Key(detailed, ConsoleKey.H, alt: true);
        Eq("compact", detailedStore.Current.ToolDetail, "Alt+H opens compact from collapsed");
    }

    private static void PersistenceAndMigration()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root.FullName, "fui", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """
                {
                  "version": 1,
                  "expandTools": true
                }
                """);
            var legacy = FuiSettingsStore.Load(root.FullName);
            Eq("compact", legacy.Current.ToolDetail, "legacy expandTools=true migrates to compact");
            Eq(true, legacy.Current.ExpandTools, "legacy expandTools alias stays true for compact");

            var update = legacy.Update(settings => settings with { ToolDetail = "detailed" });
            Require(update.Ok, update.Error ?? "tool display update failed");
            var reloaded = FuiSettingsStore.Load(root.FullName);
            Eq("detailed", reloaded.Current.ToolDetail, "tool display persists");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            Eq("detailed", document.RootElement.GetProperty("toolDetail").GetString(),
                "toolDetail JSON field");
            Eq(true, document.RootElement.GetProperty("expandTools").GetBoolean(),
                "legacy expandTools field remains readable");

            var collapse = reloaded.Update(settings => settings with { ExpandTools = false });
            Require(collapse.Ok, collapse.Error ?? "legacy alias update failed");
            Eq("collapsed", reloaded.Current.ToolDetail, "legacy false writes collapsed state");
        }
        finally { root.Delete(true); }
    }

    private static void Bindings()
    {
        Require(FuiKeyBindingCatalog.TryResolve(FuiSettings.Default.Keybindings,
            FuiKeyBindingCatalog.ToggleTools, out var detailed, out _) && detailed.Format() == "ctrl+o",
            "Ctrl+O is the detailed tool binding");
        Require(FuiKeyBindingCatalog.TryResolve(FuiSettings.Default.Keybindings,
            FuiKeyBindingCatalog.CompactTools, out var compact, out _) && compact.Format() == "alt+h",
            "Alt+H is the compact tool binding");
        Require(FuiKeyBindingCatalog.TrySet(FuiSettings.Default, FuiKeyBindingCatalog.CompactTools,
            new(ConsoleKey.J, ConsoleModifiers.Alt), out var settings, out var error),
            error ?? "compact binding remains configurable");
        Require(FuiKeyBindingCatalog.Matches(settings, new('\0', ConsoleKey.J, false, true, false),
            FuiKeyBindingCatalog.CompactTools), "rebound compact key is matched");
    }

    private static void Command(TuiController ui, string command)
    {
        Type(ui, command);
        Key(ui, ConsoleKey.Enter, ctrl: true);
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var c in text) ui.Key(new(c, (ConsoleKey)0, false, false, false), 20, 80, 10);
    }

    private static void Key(TuiController ui, ConsoleKey key, bool ctrl = false, bool alt = false,
        bool shift = false) =>
        ui.Key(new('\0', key, shift, alt, ctrl), 20, 80, 10);

    private static DirectoryInfo NewRoot()
    {
        var basePath = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(basePath, "fui-tools-" + Guid.NewGuid().ToString("N")));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private sealed class Session : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();

        public string Project => @"C:\fixture\fui";
        public string Id => "tool-display";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
