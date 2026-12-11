using System.Threading.Channels;

namespace FuFuCode.Fui.Tests;

internal static class PermissionModeTests
{
    internal static async Task RunAsync()
    {
        var session = new ModeSession();
        var controller = new TuiController(session, CancellationToken.None);
        Press(controller, Shift: true);
        await Until(() => { controller.Update(); return session.Mode == FuiPermissionModes.AutoApprove; },
            () => $"status={controller.View().Status}; mode={session.Mode}; actions={string.Join(',', session.Actions)}");
        Check(controller.View().StatusSegments!.Single().Contains("自动批准", StringComparison.Ordinal),
            "Shift+Tab status shows the automatic approval label");

        await Task.Delay(25);
        controller.Update();
        Press(controller, Shift: true);
        await Until(() => { controller.Update(); return session.Mode == FuiPermissionModes.FullAccess; },
            () => $"status={controller.View().Status}; mode={session.Mode}; actions={string.Join(',', session.Actions)}");
        await Task.Delay(25);
        controller.Update();
        Press(controller, Shift: true);
        await Until(() => { controller.Update(); return session.Mode == FuiPermissionModes.RequestEdit; },
            () => $"status={controller.View().Status}; mode={session.Mode}; actions={string.Join(',', session.Actions)}");
        Check(session.Actions.SequenceEqual(
            [FuiPermissionModes.AutoApprove, FuiPermissionModes.FullAccess, FuiPermissionModes.RequestEdit]),
            "Shift+Tab cycles request-edit, automatic approval and full access");

        Check(FuiPermissionModes.Label("manual") == "请求编辑" &&
              FuiPermissionModes.Label("auto") == "自动批准" &&
              FuiPermissionModes.Label("full") == "完全访问",
            "permission mode labels match the user contract");
    }

    private static void Press(TuiController controller, bool Shift = false) =>
        controller.Key(new('\t', ConsoleKey.Tab, Shift, false, false), 16, 0, 6);

    private static async Task Until(Func<bool> condition, Func<string>? detail = null)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(5);
        }
        Check(condition(), "permission mode did not change: " + (detail?.Invoke() ?? ""));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class ModeSession : ITuiSession, IFuiWorkbenchSession, IFuiStatusProvider
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => @"C:\fixture\fui";
        public string Id => "permissions";
        public string? Model => "fixture";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? ExecutionMode { get; private set; } = FuiPermissionModes.RequestEdit;
        public string Mode => ExecutionMode!;
        public List<string> Actions { get; } = [];

        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            if (action != "mode") throw new InvalidOperationException("unexpected action " + action);
            Actions.Add(argument);
            ExecutionMode = argument;
            return Task.FromResult(new FuiActionResult("权限：" + FuiPermissionModes.Label(argument)));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
