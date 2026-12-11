using System.Diagnostics;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using FuFuCode.Core.Shell;

namespace FuFuCode.NativeCore.Tests;

/// <summary>
/// Case 19: run_command starting directories outside the workspace. A directory grant authorizes where a
/// command starts, not what it touches; every rejection must happen before a process is launched.
/// </summary>
internal static class Case19CommandDirectoryTests
{
    private static readonly string ShellId = OperatingSystem.IsWindows() ? CommandShells.Cmd : CommandShells.Sh;
    private static readonly string PrintDirectory = OperatingSystem.IsWindows() ? "cd" : "pwd";
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static int _ids;

    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("19");
        var links = new List<string>();
        try
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var sub = Directory.CreateDirectory(Path.Combine(workspace, "sub")).FullName;
            var sibling = Directory.CreateDirectory(Path.Combine(root, "sibling-repo")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(sibling, "nested")).FullName;
            var workspacePrefix = Directory.CreateDirectory(Path.Combine(root, "repo-evil")).FullName;
            var siblingPrefix = Directory.CreateDirectory(Path.Combine(root, "sibling-repo-evil")).FullName;
            var denied = Directory.CreateDirectory(Path.Combine(root, "denied")).FullName;
            var data = Path.Combine(root, "data");
            var store = new SecurityPolicyStore(data);
            // %TEMP% lives under AppData; clear the default path rules so only the directory scope is measured.
            store.Update(s => s with { Enabled = true, FileRules = [], CommandRules = [new(PrintDirectory, SecurityAction.Allow)] });
            var audit = new SecurityAuditStore(data);

            ResolutionBoundaries(checks, workspace);
            await DefaultAndWorkspaceAsync(checks, workspace, sub, store, audit);
            await OutsideApprovalAsync(checks, workspace, sibling, workspacePrefix, store, audit);
            await SessionGrantAsync(checks, workspace, sibling, nested, siblingPrefix, store, audit);
            await PolicyDenialAsync(checks, workspace, sibling, denied, data, store, audit);
            await ManagedAndDisabledAsync(checks, workspace, sub, sibling, store, audit);
            await LinksAsync(checks, root, workspace, store, audit, links);
            await SiblingGitRepositoryAsync(checks, workspace, root, store, audit);
            await NativeSessionFlowAsync(checks, workspace, sibling, store, audit);
        }
        finally
        {
            foreach (var link in links)
                try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
            TestTemp.Delete(root);
        }
    }

    private static void ResolutionBoundaries(Checks checks, string workspace)
    {
        checks.Check(CommandDirectoryGrants.Resolve(workspace, "sub").InWorkspace &&
                     CommandDirectoryGrants.Resolve(workspace, ".").InWorkspace &&
                     CommandDirectoryGrants.Resolve(workspace, Path.Combine("..", "repo", "sub")).InWorkspace,
            "relative cwd resolves against the workspace");
        checks.Check(!CommandDirectoryGrants.Resolve(workspace, Path.Combine("..", "repo-evil")).InWorkspace &&
                     !CommandDirectoryGrants.Resolve(workspace, workspace + "-evil").InWorkspace,
            "sibling-prefix directory is outside the workspace");
    }

    private static async Task DefaultAndWorkspaceAsync(Checks checks, string workspace, string sub,
        SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var chain = Chain.Create(workspace, store, audit);
        checks.Check(RanIn(await chain.RunAsync(Command(null), null, ordinary: false), workspace),
            "default call starts in the workspace");
        var gate = new Gate(approve: true);
        var inside = await chain.RunAsync(Command("sub"), gate);
        checks.Check(RanIn(inside, sub) && gate.Directories.Single() is null,
            "in-workspace cwd runs without a directory approval");
        var plain = new ProductionToolDispatcher(workspace);
        checks.Check(RanIn(await plain.DispatchAsync(Command("sub")), sub),
            "dispatcher without a security chain still runs inside the workspace");
    }

    private static async Task OutsideApprovalAsync(Checks checks, string workspace, string sibling,
        string workspacePrefix, SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var chain = Chain.Create(workspace, store, audit);
        var prefixGate = new Gate(approve: false);
        var prefixed = await chain.RunAsync(Command(Path.Combine("..", "repo-evil")), prefixGate);
        checks.Check(!prefixed.Success && prefixGate.Directories.Single() is { } prefix &&
                     SamePath(prefix.Directory, workspacePrefix) && chain.Launched.Count == 0,
            "sibling-prefix cwd asks and a rejection launches nothing");

        var none = await chain.RunAsync(Command(sibling), null, ordinary: true);
        checks.Check(!none.Success && chain.Launched.Count == 0, "missing approval handler fails before launch");

        var once = new Gate(approve: true);
        var first = Command(sibling);
        var ran = await chain.RunAsync(first, once);
        checks.Check(RanIn(ran, sibling), "approved command runs in the sibling repository");
        checks.Check(once.Directories.Single() is { } shown && SamePath(shown.Directory, sibling) &&
                     shown.Command == PrintDirectory && shown.Shell == CommandShells.Find(ShellId)!.DisplayName &&
                     once.Required.Single(),
            "approval carries the resolved directory, shell and exact command as a required approval");
        checks.Check(!chain.Grants!.Covers(sibling), "allow once records no session grant");
        checks.Check(RanIn(await chain.RunAsync(Command(null), null, ordinary: false), workspace),
            "next call without cwd still starts in the original workspace");

        var launched = chain.Launched.Count;
        var retryGate = new Gate(approve: false);
        var retry = await chain.RunAsync(first with { Id = "retry-" + first.Id }, retryGate);
        checks.Check(!retry.Success && retryGate.Directories.Single() is not null && chain.Launched.Count == launched,
            "a one-time approval is not reused by a retry with the same arguments");
        var replay = await chain.Production.DispatchAsync(first);
        checks.Check(!replay.Success && replay.Content.Contains("未获用户授权") && chain.Launched.Count == launched,
            "a one-time approval does not outlive its call");
        checks.Check(SecurityToolDispatcher.PendingDirectoryApproval is null, "approval context does not leak to the caller");
    }

    private static async Task SessionGrantAsync(Checks checks, string workspace, string sibling, string nested,
        string siblingPrefix, SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var chain = Chain.Create(workspace, store, audit);
        var grant = new Gate(approve: true, session: true);
        checks.Check(RanIn(await chain.RunAsync(Command(sibling), grant), sibling) && chain.Grants!.Covers(sibling),
            "session answer runs the call and grants the directory tree");

        var treeGate = new Gate(approve: true);
        var tree = await chain.RunAsync(Command(nested), treeGate);
        checks.Check(RanIn(tree, nested) && treeGate.Directories.Single() is null && !treeGate.Required.Single(),
            "session grant removes the directory prompt inside the tree");
        checks.Check(RanIn(await chain.RunAsync(Command(sibling), null, ordinary: false), sibling),
            "granted directory with an allowed command needs no prompt");

        var launched = chain.Launched.Count;
        var unapproved = await chain.RunAsync(Command(sibling, "echo granted"), null, ordinary: false);
        checks.Check(!unapproved.Success && chain.Launched.Count == launched,
            "session grant does not skip command approval");
        var commandGate = new Gate(approve: true);
        var command = await chain.RunAsync(Command(sibling, "echo granted"), commandGate);
        checks.Check(command.Success && command.Content.Contains("granted") &&
                     commandGate.Directories.Single() is null && commandGate.Required.Single(),
            "command approval is still asked, without a directory part");

        var prefixGate = new Gate(approve: false);
        var prefixed = await chain.RunAsync(Command(siblingPrefix), prefixGate);
        checks.Check(!prefixed.Success && prefixGate.Directories.Single() is { } shown &&
                     SamePath(shown.Directory, siblingPrefix) && !chain.Grants!.Covers(siblingPrefix),
            "session grant does not cover a sibling-prefix directory");

        var other = Chain.Create(workspace, store, audit);
        var otherGate = new Gate(approve: false);
        var foreign = await other.RunAsync(Command(sibling), otherGate);
        checks.Check(!foreign.Success && otherGate.Directories.Single() is not null && other.Launched.Count == 0,
            "session grant does not reach another session");

        store.Update(s => s with { FileRules = [new("**/sibling-repo/**", SecurityAction.Ask, SecurityAction.Ask, SecurityAction.Ask)] });
        try
        {
            launched = chain.Launched.Count;
            var ruled = await chain.RunAsync(Command(sibling), null, ordinary: false);
            checks.Check(!ruled.Success && chain.Launched.Count == launched,
                "session grant does not remove an existing path confirmation rule");
            var ruleGate = new Gate(approve: true);
            checks.Check(RanIn(await chain.RunAsync(Command(sibling), ruleGate), sibling) &&
                         ruleGate.Directories.Single() is null && ruleGate.Required.Single(),
                "path confirmation is asked without a second directory part");
        }
        finally { store.Update(s => s with { FileRules = [] }); }
    }

    private static async Task PolicyDenialAsync(Checks checks, string workspace, string sibling, string denied,
        string data, SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var chain = Chain.Create(workspace, store, audit);
        checks.Check(RanIn(await chain.RunAsync(Command(sibling), new Gate(approve: true, session: true)), sibling),
            "grant before policy denial");
        var launched = chain.Launched.Count;

        store.Update(s => s with { CommandRules = [new(PrintDirectory, SecurityAction.Deny)] });
        try
        {
            var gate = new Gate(approve: true, session: true);
            var result = await chain.RunAsync(Command(sibling), gate);
            checks.Check(!result.Success && gate.Directories.Count == 0 && chain.Launched.Count == launched,
                "explicit command deny wins over a session grant before approval and launch");
        }
        finally { store.Update(s => s with { CommandRules = [new(PrintDirectory, SecurityAction.Allow)] }); }

        store.Update(s => s with { FileRules = [new("**/denied/**", SecurityAction.Deny, SecurityAction.Deny, SecurityAction.Deny)] });
        try
        {
            var gate = new Gate(approve: true, session: true);
            var result = await chain.RunAsync(Command(denied), gate);
            checks.Check(!result.Success && gate.Directories.Count == 0 && !chain.Grants!.Covers(denied) &&
                         chain.Launched.Count == launched,
                "explicit path deny cannot be approved or granted");
        }
        finally { store.Update(s => s with { FileRules = [] }); }

        var hostGate = new Gate(approve: true, session: true);
        var host = await chain.RunAsync(Command(data), hostGate);
        checks.Check(!host.Success && hostGate.Directories.Count == 0 && chain.Launched.Count == launched,
            "host-denied data root stays denied");
    }

    private static async Task ManagedAndDisabledAsync(Checks checks, string workspace, string sub, string sibling,
        SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var managed = Chain.Create(workspace, store, audit, managed: true);
        var gate = new Gate(approve: true, session: true);
        var escape = await managed.RunAsync(Command(sibling), gate);
        checks.Check(!escape.Success && escape.Content.Contains("受管工作树") && gate.Directories.Count == 0 &&
                     managed.Launched.Count == 0,
            "managed worktree escape fails before approval and launch");
        checks.Check(RanIn(await managed.RunAsync(Command("sub"), null, ordinary: false), sub),
            "managed worktree still runs inside");

        store.Update(s => s with { Enabled = false });
        try
        {
            var chain = Chain.Create(workspace, store, audit);
            var none = await chain.RunAsync(Command(sibling), null, ordinary: false);
            var disabledGate = new Gate(approve: false);
            var rejected = await chain.RunAsync(Command(sibling), disabledGate);
            checks.Check(!none.Success && !rejected.Success && disabledGate.Directories.Single() is not null &&
                         disabledGate.Required.Single() && chain.Launched.Count == 0,
                "directory authorization still applies with the security center off");
        }
        finally { store.Update(s => s with { Enabled = true }); }
    }

    private static async Task LinksAsync(Checks checks, string root, string workspace, SecurityPolicyStore store,
        SecurityAuditStore audit, List<string> links)
    {
        var outside = Directory.CreateDirectory(Path.Combine(root, "link-target")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "link-elsewhere")).FullName;
        var link = Path.Combine(workspace, "link-out");
        if (!TryLink(link, outside, links))
        {
            Console.WriteLine("SKIP case19 links: neither symbolic links nor junctions can be created here");
            return;
        }

        var chain = Chain.Create(workspace, store, audit);
        var gate = new Gate(approve: false);
        var viaLink = await chain.RunAsync(Command("link-out"), gate);
        checks.Check(!viaLink.Success && gate.Directories.Single() is { } shown && SamePath(shown.Directory, outside) &&
                     SamePath(shown.RequestedDirectory, link) && chain.Launched.Count == 0,
            "in-workspace link to the outside does not inherit the workspace scope");

        Task<bool> Swap(PureToolCall call, CancellationToken ct)
        {
            Directory.Delete(link);
            return Task.FromResult(TryLink(link, elsewhere, links));
        }
        var swapped = await chain.RunGatedAsync(Command("link-out"), Swap);
        checks.Check(!swapped.Success && swapped.Content.Contains("未获用户授权") && chain.Launched.Count == 0,
            "link re-pointed after approval fails the pre-launch recheck");

        Directory.Delete(link);
        TryLink(link, outside, links);
        // Windows reports the literal link path as the working directory; POSIX pwd may print the target.
        var granted = await chain.RunAsync(Command("link-out"), new Gate(approve: true, session: true));
        checks.Check(RanIn(granted, link) || RanIn(granted, outside), "approved link starts the command through the link");
        checks.Check(chain.Grants!.Covers(outside) && !chain.Grants.Covers(link),
            "grant is recorded for the resolved target, not the link path");

        var escape = Path.Combine(outside, "escape");
        if (!TryLink(escape, elsewhere, links))
        {
            Console.WriteLine("SKIP case19 nested link: cannot create a second link");
            return;
        }
        var escapeGate = new Gate(approve: false);
        var escaped = await chain.RunAsync(Command(escape), escapeGate);
        checks.Check(!escaped.Success && escapeGate.Directories.Single() is { } target &&
                     SamePath(target.Directory, elsewhere),
            "link inside a granted tree does not inherit the grant");
    }

    private static async Task SiblingGitRepositoryAsync(Checks checks, string workspace, string root,
        SecurityPolicyStore store, SecurityAuditStore audit)
    {
        var repository = Directory.CreateDirectory(Path.Combine(root, "sibling-git")).FullName;
        if (!TryGit(repository, "init", "-q"))
        {
            Console.WriteLine("SKIP case19 git: git is not available");
            return;
        }
        store.Update(s => s with { CommandRules = [.. s.CommandRules, new("git status", SecurityAction.Allow)] });
        var chain = Chain.Create(workspace, store, audit);
        var status = await chain.RunAsync(Command(repository, "git status --short --branch"), new Gate(approve: true));
        checks.Check(status.Success && status.Content.Contains("##"),
            "git status --short --branch runs in an approved sibling repository");
    }

    private static async Task NativeSessionFlowAsync(Checks checks, string workspace, string sibling,
        SecurityPolicyStore store, SecurityAuditStore audit)
    {
        {
            var chain = Chain.Create(workspace, store, audit);
            using var session = chain.Session(Command(sibling), Command(null));
            await session.SetExecutionModeAsync("manual");
            var payloads = new List<JsonElement>();
            session.ExtensionUiRequestReceived += request =>
            {
                payloads.Add(request.Payload.Clone());
                var offered = request.Payload.TryGetProperty("allowSession", out var allow) && allow.ValueKind == JsonValueKind.True;
                _ = session.RespondToExtensionUiAsync(request, offered
                    ? PiExtensionUiResponse.WithValue(CommandDirectoryApproval.SessionResponse)
                    : PiExtensionUiResponse.Confirm(true));
            };
            await DriveAsync(session);
            var results = ToolResults(session);
            checks.Check(results.Length == 2 && RanIn(results[0], sibling) && RanIn(results[1], workspace),
                "native session runs in the sibling after approval, then back in the workspace");
            checks.Check(payloads.Count == 2 && payloads[0] is var first &&
                         first.GetProperty("securityRequired").GetBoolean() &&
                         first.GetProperty("allowSession").GetBoolean() &&
                         SamePath(first.GetProperty("directory").GetString()!, sibling) &&
                         first.GetProperty("command").GetString() == PrintDirectory &&
                         first.GetProperty("shell").GetString() == CommandShells.Find(ShellId)!.DisplayName &&
                         first.GetProperty("message").GetString()!.Contains(sibling, PathComparison),
                "native approval shows directory, shell and command and offers the session grant");
            checks.Check(!payloads[1].TryGetProperty("allowSession", out _) && chain.Grants!.Covers(sibling),
                "session answer is recorded and the follow-up asks only for the command");
        }
        {
            // FUI and the connection plugins answer through the shared gate.
            var chain = Chain.Create(workspace, store, audit);
            using var session = chain.Session(Command(sibling), Command(sibling));
            await session.SetExecutionModeAsync("manual");
            using var gate = new SharedApprovalGate(session);
            var offered = new List<bool>();
            var decisions = new List<SharedApprovalResolution>();
            var answering = new List<Task>();
            gate.Requested += request =>
            {
                offered.Add(request.AllowSession);
                answering.Add(Task.Run(async () =>
                {
                    decisions.Add(await gate.DecideForSessionAsync(request.ApprovalId, "test"));
                    if (!request.AllowSession) decisions.Add(await gate.DecideAsync(request.ApprovalId, true, "test"));
                }));
            };
            await DriveAsync(session);
            await Task.WhenAll(answering).WaitAsync(TimeSpan.FromSeconds(10));
            var results = ToolResults(session);
            checks.Check(offered.SequenceEqual([true, false]) && decisions.Count == 3 && decisions[0].Accepted &&
                         chain.Grants!.Covers(sibling) &&
                         results.Length == 2 && RanIn(results[0], sibling) && RanIn(results[1], sibling),
                "shared gate session decision grants the directory; the next call asks only for the command");
            checks.Check(decisions.Count == 3 && !decisions[1].Accepted && decisions[1].Message == "该审批不能授权到本会话。" &&
                         decisions[2].Accepted,
                "shared gate refuses a session decision on an approval that does not offer one, leaving it open");
        }
        {
            var chain = Chain.Create(workspace, store, audit);
            using var session = chain.Session(Command(sibling));
            await session.SetExecutionModeAsync("manual");
            await DriveAsync(session);
            checks.Check(chain.Launched.Count == 0 && ToolResults(session).Single().Contains("人工确认"),
                "native session without an approval listener does not launch");
        }
        {
            var chain = Chain.Create(workspace, store, audit);
            using var session = chain.Session(Command(sibling));
            await session.SetExecutionModeAsync("full");
            var dialogs = 0;
            session.ExtensionUiRequestReceived += _ => dialogs++;
            await DriveAsync(session);
            checks.Check(dialogs == 0 && RanIn(ToolResults(session).Single(), sibling) && !chain.Grants!.Covers(sibling),
                "full access approves the outside directory once without a session grant");
        }
        {
            var chain = Chain.Create(workspace, store, audit);
            using var session = chain.Session(Command(sibling));
            await session.SetExecutionModeAsync("plan");
            var dialogs = 0;
            session.ExtensionUiRequestReceived += _ => dialogs++;
            await DriveAsync(session);
            checks.Check(dialogs == 0 && chain.Launched.Count == 0, "Plan mode still blocks run_command before approval");
        }
    }

    private static PureToolCall Command(string? cwd, string? command = null)
    {
        var arguments = new Dictionary<string, object>
        {
            ["command"] = command ?? PrintDirectory, ["shell"] = ShellId, ["timeout_seconds"] = 60
        };
        if (cwd is not null) arguments["cwd"] = cwd;
        return new("c19-" + Interlocked.Increment(ref _ids), "run_command", JsonSerializer.Serialize(arguments));
    }

    private static bool RanIn(PureToolResult result, string directory) => result.Success && RanIn(result.Content, directory);

    private static bool RanIn(string content, string directory)
    {
        var start = content.IndexOf("STDOUT:\n", StringComparison.Ordinal);
        var end = content.IndexOf("\nSTDERR:", StringComparison.Ordinal);
        return content.StartsWith("ExitCode: 0", StringComparison.Ordinal) && start >= 0 && end > start &&
               SamePath(content[(start + "STDOUT:\n".Length)..end].Trim(), directory);
    }

    private static bool SamePath(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), PathComparison);

    private static string[] ToolResults(NativeCSharpChatSession session) => session.GetHistoryMessages()
        .Where(message => message.Role == PureAgentRole.Tool).Select(message => message.Content).ToArray();

    private static async Task DriveAsync(NativeCSharpChatSession session)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Event += (_, value) => { if (value is SessionEvent.TurnSettled) settled.TrySetResult(); };
        await session.SendAsync("go");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>Symbolic link when permitted; otherwise a Windows directory junction, which needs no privilege.</summary>
    private static bool TryLink(string link, string target, List<string> links)
    {
        links.Add(link);
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (!OperatingSystem.IsWindows()) return false;
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit(15_000);
        return Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null;
    }

    private static bool TryGit(string directory, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            return process.WaitForExit(30_000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>One session's real chain: production dispatcher behind the security dispatcher, with launch auditing.</summary>
    private sealed class Chain
    {
        public required ProductionToolDispatcher Production { get; init; }
        public required SecurityToolDispatcher Security { get; init; }
        public required CommandDirectoryGrants? Grants { get; init; }
        public List<string> Launched { get; } = [];

        public static Chain Create(string workspace, SecurityPolicyStore store, SecurityAuditStore audit, bool managed = false)
        {
            var grants = managed ? null : new CommandDirectoryGrants();
            var evaluator = new SecurityPolicyEvaluator(store, workspace)
            {
                ManagedWorkspaceRoot = managed ? workspace : null, CommandDirectories = grants
            };
            var production = new ProductionToolDispatcher(workspace) { SecurityEvaluator = evaluator };
            var chain = new Chain
            {
                Production = production, Security = new SecurityToolDispatcher(production, evaluator, audit), Grants = grants
            };
            production.HostExecutionAudit = (call, state, _) =>
            {
                if (state == "process-started") lock (chain.Launched) chain.Launched.Add(call.Id);
            };
            return chain;
        }

        public Task<PureToolResult> RunAsync(PureToolCall call, Gate? gate, bool ordinary = true) =>
            RunGatedAsync(call, gate is null ? null : gate.AskAsync, ordinary);

        public Task<PureToolResult> RunGatedAsync(PureToolCall call,
            Func<PureToolCall, CancellationToken, Task<bool>>? gate, bool ordinary = true) =>
            Security.ExecuteCheckedAsync(call, gate, ordinary, () => null, CancellationToken.None);

        public NativeCSharpChatSession Session(params PureToolCall[] calls) =>
            new(new PureCSharpAgentEngine(Security, new ScriptedModel(calls)), sessionId: "case19-" + Guid.NewGuid().ToString("N"),
                modelId: "m", supportsImages: false, workspaceRoot: Production.WorkspaceRoot);
    }

    /// <summary>Simulated approval answers; records what each approval was shown.</summary>
    private sealed class Gate(bool approve, bool session = false)
    {
        public List<CommandDirectoryApproval?> Directories { get; } = [];
        public List<bool> Required { get; } = [];

        public Task<bool> AskAsync(PureToolCall call, CancellationToken ct)
        {
            var pending = SecurityToolDispatcher.PendingDirectoryApproval;
            Directories.Add(pending);
            Required.Add(SecurityToolDispatcher.SecurityApprovalRequired);
            if (approve && session) pending?.RequestSessionGrant();
            return Task.FromResult(approve);
        }
    }

    private sealed class ScriptedModel(IReadOnlyList<PureToolCall> calls) : IPureModelClient
    {
        private int _next;

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _next) - 1;
            return Task.FromResult(index < calls.Count
                ? PureModelResponse.FromToolCalls([calls[index]])
                : PureModelResponse.FromText("done"));
        }
    }
}
