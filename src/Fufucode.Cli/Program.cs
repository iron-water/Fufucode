using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;
using Fufucode.Core.Imports;

namespace Fufucode.Cli;

public static class Program
{
    private const int UsageError = 2;
    private const int RuntimeError = 3;

    /// <summary>测试接缝：进程内 <c>HostRuntime</c> 测试时设为 false，避免额外拉起外部 <c>FumoHost</c> 进程。</summary>
    internal static bool StartHostForTesting { get; set; } = true;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var dataRoot = ReadAppDataArgument(args);
            var startupLayout = new AppDataLayout(dataRoot);
            Fufucode.Core.Runtimes.ToolchainEnvironment.ApplyToProcess(startupLayout);
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync("工具链 PATH 注入失败：" + error.Message);
        }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var options = CliOptions.Parse(args);
            if (options.Help)
            {
                await Console.Out.WriteLineAsync(options.Command switch { "graph" => CliGraphCommands.Usage, "browser-relay" => CliBrowserRelayCommands.Usage, "host" => CliHostCommands.Usage, "update" => CliUpdateCommands.Usage, _ => CliOptions.Usage });
                return 0;
            }

            if (options.Command == "chat" && options.Arguments.Count > 0 && !options.LiteralArguments &&
                options.Arguments[0].StartsWith("--", StringComparison.Ordinal) &&
                !options.Arguments.SequenceEqual(["--continue"]))
                throw new ArgumentException("Invalid chat option or missing prompt.");

            string? pipedInput = null;
            if (Console.IsInputRedirected && options.Command is "" or "chat")
            {
                var expectStdin = options.Arguments.Count == 0;
                pipedInput = await ReadPipedStdinAsync(cancellation.Token, expectStdin);
            }

            // `fufucode` 与 `fufucode chat` 都应接受管道输入；只判断无参数形式会漏掉显式 chat。
            if (options.Command is "" or "chat" && options.Arguments.Count == 0 &&
                !string.IsNullOrWhiteSpace(pipedInput))
                return await ChatAsync(options with { Command = "chat" }, pipedInput, cancellation.Token);

            if (options.Command.Length == 0) return await RunReplAsync(options, cancellation.Token);
            if (options.Command == "chat" && options.Arguments.Count == 0 && (options.SessionId is not null || options.Continue))
            {
                if (!string.IsNullOrWhiteSpace(pipedInput))
                    return await ChatAsync(options, pipedInput, cancellation.Token);
                return await RunReplAsync(options, cancellation.Token);
            }
            if (options.Command == "chat" && !options.LiteralArguments && options.Arguments.SequenceEqual(["--continue"]))
                return await RunReplAsync(options with { Continue = true }, cancellation.Token);
            if (options.Command == "chat" && options.Arguments.Count > 0)
            {
                if (!options.LiteralArguments && options.Arguments[0].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Invalid chat option or missing prompt.");
                var prompt = string.Join(' ', options.Arguments);
                if (!string.IsNullOrWhiteSpace(pipedInput))
                    prompt = $"{prompt}\n\n[Piped Input]:\n{pipedInput}";
                return await ChatAsync(options, prompt, cancellation.Token);
            }
            return await ExecuteCommandAsync(options, null, cancellation.Token);
        }
        catch (OperationCanceledException) { return 130; }
        catch (ArgumentException error) { await Console.Error.WriteLineAsync(error.Message); return UsageError; }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.GetBaseException().Message);
            return RuntimeError;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            await CliExtensionHost.DisposeAsync();
        }
    }

    private static async Task<int> ExecuteCommandAsync(CliOptions options, RemoteAppSession? active,
        CancellationToken cancellationToken)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var args = options.Arguments;
        switch (options.Command)
        {
            case "open": return OpenGui(options);
            case "status": return await CliStatusCommands.RunAsync(options, Console.Out, cancellationToken);
            case "commands": return await CommandsCommandAsync(active, options, cancellationToken);
            case "backends": return await CliBackendCommands.RunAsync(options, Console.Out, cancellationToken);
            case "changes": return await CliReportCommands.ChangesAsync(options, Console.Out, cancellationToken);
            case "usage": return await CliReportCommands.UsageAsync(options, Console.Out);
            case "graph": return await CliGraphCommands.RunAsync(options, Console.Out, cancellationToken);
            case "browser-relay": return await CliBrowserRelayCommands.RunAsync(options, Console.Out, cancellationToken);
            case "host": return await CliHostCommands.RunAsync(options, Console.Out, cancellationToken);
            case "update": return await CliUpdateCommands.RunAsync(options, Console.Out, cancellationToken);
            case "ui":
                // 无头预览始终使用 mock 会话；REPL 里也可以直接调用。
                return await CliUiCommands.RunAsync(args, Console.Out, Console.Error, cancellationToken);
            case "sessions" when args.SequenceEqual(["list"]): return ListSessions(options);
            case "sessions" when (args.Count is 2 or 3) && args[0] == "show":
                var showMode = args.Count == 3 ? args[2] : null;
                if (showMode is not null and not ("--live" or "--offline"))
                    throw new ArgumentException("Usage: sessions show <id> [--live|--offline].");
                // REPL 查看当前活动会话时默认走实时状态；独立命令默认离线，避免抢租约。
                var liveShow = showMode == "--live" || (showMode is null && active?.Session.Id == args[1]);
                if (!liveShow)
                {
                    await CliSessionCommands.ShowOfflineAsync(layout, options.ProjectPath, args[1],
                        options.Json, Console.Out);
                }
                else if (active?.Session.Id == args[1])
                {
                    await active.RefreshHistoryAsync(cancellationToken);
                    await CliSessionCommands.ShowAsync(active, options.Json, Console.Out);
                }
                else
                {
                    await using var shown = await OpenSessionAsync(options with { SessionId = args[1] },
                        cancellationToken);
                    await CliSessionCommands.ShowAsync(shown, options.Json, Console.Out);
                }
                return 0;
            case "sessions" when args.Count == 3 && args[0] == "fork":
            {
                var sourceId = args[1];
                var entryId = args[2];
                var metadata = new DesktopMetadataStore(layout);
                CliSessionCommands.RequireProject(metadata, options.ProjectPath, sourceId);
                await using var source = await OpenSessionAsync(options with { SessionId = sourceId }, cancellationToken);
                var forked = await source.Remote.ForkAsync(entryId, cancellationToken);
                await Console.Out.WriteLineAsync(options.Json
                    ? JsonSerializer.Serialize(new
                    {
                        id = forked.Session.Id,
                        parentSessionId = forked.ParentSessionId,
                        forkEntryId = forked.ForkEntryId
                    })
                    : $"Forked {forked.ParentSessionId} at {forked.ForkEntryId} -> {forked.Session.Id}");
                return 0;
            }
            case "sessions" when args.Count >= 2 && args[0] == "export":
                var exportFormat = "md";
                string? exportPath = null;
                for (var index = 2; index < args.Count; index++)
                {
                    switch (args[index])
                    {
                        case "--format" when index + 1 < args.Count:
                            exportFormat = args[++index]; break;
                        case "-o" or "--output" when index + 1 < args.Count:
                            exportPath = args[++index]; break;
                        default:
                            throw new ArgumentException(
                                "Usage: sessions export <id> [--format md|json] [-o <path>].");
                    }
                }
                return await CliSessionCommands.ExportAsync(layout, options.ProjectPath, args[1],
                    exportFormat, exportPath, options.Json, Console.Out, cancellationToken);
            case "sessions" when args.Count == 3 && args[0] == "rename":
                // 活动会话或宿主中已装载的会话经 FumoHost 改名，让各订阅端实时同步；未装载会话直接更新元数据，不拉起宿主。
                if (active?.Session.Id == args[1])
                {
                    await active.RenameAsync(args[2], cancellationToken);
                    await CliSessionCommands.PrintRenamedAsync(active.Session.Id, args[2], options.Json, Console.Out);
                }
                else
                {
                    var metadata = new DesktopMetadataStore(layout);
                    CliSessionCommands.RequireProject(metadata, options.ProjectPath, args[1]);
                    var renamedInHost = false;
                    if (HostEndpointFile.Read(layout) is not null)
                    {
                        try
                        {
                            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-rename") { StartHost = false });
                            var status = await client.StatusAsync(cancellationToken).ConfigureAwait(false);
                            if (status.Sessions.Any(s => string.Equals(s.Id, args[1], StringComparison.Ordinal)))
                            {
                                await client.RenameSessionAsync(args[1], args[2], userSet: true, cancellationToken).ConfigureAwait(false);
                                await CliSessionCommands.PrintRenamedAsync(args[1], args[2], options.Json, Console.Out);
                                renamedInHost = true;
                            }
                        }
                        catch (HostUnavailableException) { }
                    }
                    if (!renamedInHost)
                        await CliSessionCommands.RenameAsync(layout, options.ProjectPath, args[1], args[2],
                            options.Json, Console.Out);
                }
                return 0;
            case "sessions" when args.Count == 2 && args[0] == "delete":
                await CliSessionCommands.DeleteAsync(layout, options.ProjectPath, args[1], options.Json, Console.Out);
                return 0;
            case "sessions" when args.Count >= 1 && args[0] == "import-claude":
                return await ImportClaudeAsync(layout, options, args);
            case "settings":
                await CliSettingsCommands.RunAsync(args, new AppSettingsStore(layout), Credentials(layout), options.Json, Console.Out, cancellationToken);
                return 0;
            case "models" when args.SequenceEqual(["list"]) || args.SequenceEqual(["thinking"]) ||
                (args.Count == 2 && args[0] == "set") || (args.Count == 2 && args[0] == "thinking"):
                if (args.Count == 2 && args[0] == "set" && string.IsNullOrWhiteSpace(args[1]))
                    throw new ArgumentException("Model name cannot be empty.");
                if (args.SequenceEqual(["thinking"])) return await ThinkingCommandAsync(active, options, cancellationToken);
                if (args.Count == 2 && args[0] == "thinking")
                    return await SetThinkingCommandAsync(active, options, args[1], cancellationToken);
                if (active is not null) return await ModelCommandAsync(active, options, cancellationToken);
                await using (var session = await OpenSessionAsync(options, cancellationToken, allowNew: true))
                    return await ModelCommandAsync(session, options, cancellationToken);
            case "pi-extensions":
                // list is metadata-only; reject bad arity before runtime discovery.
                if (args.SequenceEqual(["list"]))
                    return await CliMaintenanceCommands.RunExtensionsAsync(layout, options.ProjectPath, args, options.Json,
                        Console.Out, cancellationToken: cancellationToken);
                if (args.Count != 2 || args[0] is not ("enable" or "disable"))
                    throw new ArgumentException("Usage: pi-extensions list | enable <path> | disable <path>.");
                var manager = CreateManager(options);
                return await CliMaintenanceCommands.RunExtensionsAsync(layout, options.ProjectPath, args, options.Json,
                    Console.Out, manager, options.SessionId, cancellationToken);
            case "diag":
                return await CliMaintenanceCommands.RunDiagnosticsAsync(layout, args, options.Json, Console.Out, cancellationToken);
            case "runtime":
                return await CliRuntimeCommands.RunAsync(options, Console.Out, cancellationToken);
            case "extensions" or "ext":
                return await CliExtensionCommands.RunAsync(options, Console.Out, cancellationToken);
            case "approve":
                if (active is not null && (options.SessionId is null || options.SessionId == active.Session.Id))
                    await CliApprovalCommands.ExecuteAsync(active.Chat, args, options.Json, Console.Out, cancellationToken);
                else
                    await CliApprovalCommands.ExecuteRemoteAsync(layout, options.SessionId, args, options.Json, Console.Out, cancellationToken);
                return 0;
            default: throw new ArgumentException("Unsupported or incomplete command. Run 'fufucode --help'.");
        }
    }

    private static ICredentialResolver Credentials(AppDataLayout layout) =>
        new LocalMagpieCredentialResolver(layout);

    private static int ListSessions(CliOptions options)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var metadata = new DesktopMetadataStore(layout);
        // sessions list is a read-only query: it reports the canonical project path without
        // registering the project, so an unopened directory stays out of the metadata store.
        var canonical = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        var project = metadata.TryGetProject(canonical);
        var sessions = project is null ? [] : metadata.ListSessions(project.Id);
        if (options.Json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(sessions.Select(session => new
            {
                id = session.Id, name = session.Name, projectId = session.ProjectId,
                project = project?.Path ?? canonical, backend = BackendCapabilities.StorageId(session.Backend),
                lastOpenedUtc = session.LastOpened, active = session.WasActive
            })));
        }
        else if (sessions.Count == 0) Console.Out.WriteLine("No sessions for this project.");
        else foreach (var session in sessions)
            Console.Out.WriteLine($"{session.Id}  {BackendCapabilities.StorageId(session.Backend),-6}  {(session.Name ?? "(unnamed)")}  {session.LastOpened.ToLocalTime():g}{(session.WasActive ? "  [interrupted]" : "")}");
        return 0;
    }

    /// <summary>
    /// 把 Claude Code 的历史会话导入本机 Fufucode 会话库。
    /// 默认只扫描 <c>%USERPROFILE%\.claude\projects</c>；原始 jsonl 只读，重复执行幂等。
    /// </summary>
    private static async Task<int> ImportClaudeAsync(AppDataLayout layout, CliOptions options,
        IReadOnlyList<string> args)
    {
        var sources = new List<string>();
        var dryRun = false;
        var includeSubagents = false;
        var force = false;
        var all = false;
        for (var index = 1; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--from" when index + 1 < args.Count:
                    sources.Add(args[++index]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--include-subagents":
                    includeSubagents = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--all":
                    all = true;
                    break;
                default:
                    throw new ArgumentException(
                        "Usage: sessions import-claude [--from <dir>]... [--all] [--dry-run] [--include-subagents] [--force] [--project <path>] [--json].");
            }
        }

        // 默认只收当前项目之下的历史；--from/--all 表示用户显式要别处的会话。
        string? scope = null;
        if (options.ProjectSpecified) scope = options.ProjectPath;
        else if (!all && sources.Count == 0) scope = options.ProjectPath;
        var importOptions = new ClaudeImportOptions(
            SourceDirectories: sources.Count > 0 ? sources : null,
            // 只有显式 --project 才把整批历史挂到同一个项目；默认项目目录不代表用户选择。
            ProjectPath: options.ProjectSpecified ? options.ProjectPath : null,
            DryRun: dryRun, IncludeSubagents: includeSubagents, Force: force, ScopePath: scope);
        var metadata = new DesktopMetadataStore(layout);
        var report = ClaudeCodeSessionImport.Run(layout, metadata, importOptions);
        if (report.Entries.Count == 0)
        {
            if (options.Json) await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { entries = Array.Empty<object>() }));
            else await Console.Out.WriteLineAsync("No Claude Code transcripts found.");
            return 0;
        }

        if (options.Json)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
            {
                dryRun, imported = report.Imported, skipped = report.Skipped, failed = report.Failed,
                entries = report.Entries.Select(entry => new
                {
                    transcript = entry.TranscriptPath, id = entry.SessionId, project = entry.ProjectPath,
                    originalProject = entry.OriginalProjectPath, messages = entry.MessageCount,
                    bytes = entry.Bytes, status = entry.Status, detail = entry.Detail
                })
            }));
        }
        else
        {
            foreach (var entry in report.Entries)
                await Console.Out.WriteLineAsync(
                    $"{entry.Status,-8} {entry.MessageCount,6} msg  {entry.SessionId ?? "-",-34}  {entry.ProjectPath ?? "-"}" +
                    (entry.Detail is { Length: > 0 } detail ? $"  ({detail})" : ""));
            await Console.Out.WriteLineAsync(
                $"{(dryRun ? "[dry-run] " : "")}imported {report.Imported}, skipped {report.Skipped}, failed {report.Failed}.");
        }
        return report.Failed == 0 ? 0 : RuntimeError;
    }

    private static async Task<int> ThinkingCommandAsync(RemoteAppSession? active, CliOptions options, CancellationToken cancellationToken)
    {
        var session = active;
        var owned = session is null ? await OpenSessionAsync(options, cancellationToken, allowNew: true) : null;
        try
        {
            var target = (session ?? owned)!;
            var availability = await target.Coordinator.QueryThinkingLevelsAsync(cancellationToken);
            var current = target.Remote.State.ThinkingLevel ?? availability.CurrentLevel;
            if (options.Json)
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                { levels = availability.Levels, current, model = target.Chat.CurrentModel }));
            else
            {
                await Console.Out.WriteLineAsync("Available thinking levels: " + string.Join(", ", availability.Levels));
                await Console.Out.WriteLineAsync("Current level: " + (current ?? "unknown"));
            }
            return 0;
        }
        finally { if (owned is not null) await owned.DisposeAsync(); }
    }

    /// <summary>列出当前后端真实可用的命令/工具（内置、插件、MCP、子代理、技能）。</summary>
    private static async Task<int> CommandsCommandAsync(RemoteAppSession? active, CliOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Arguments.Count > 0) throw new ArgumentException("Usage: fufucode commands [--json].");
        var owns = active is null;
        var session = active ?? await OpenSessionAsync(options, cancellationToken, allowNew: true);
        try
        {
            var response = await session.Coordinator.QueryCommandsAsync(cancellationToken);
            if (!response.Success || response.Data is not { } data)
                throw new RpcException($"get_commands failed: {response.Error}");
            var commands = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("commands", out var list)
                ? list : data;
            if (options.Json) { await Console.Out.WriteLineAsync(commands.GetRawText()); return 0; }
            if (commands.ValueKind != JsonValueKind.Array)
            {
                await Console.Out.WriteLineAsync(commands.GetRawText());
                return 0;
            }
            foreach (var item in commands.EnumerateArray())
            {
                var name = ReadString(item, "name") ?? "(unnamed)";
                var source = ReadString(item, "source") ?? "-";
                var description = ReadString(item, "description") ?? "";
                await Console.Out.WriteLineAsync($"{name,-36} {source,-10} {description}");
            }
            return 0;
        }
        finally { if (owns) await session.DisposeAsync(); }
    }

    private static async Task<int> SetThinkingCommandAsync(RemoteAppSession? active, CliOptions options,
        string level, CancellationToken cancellationToken)
    {
        var owns = active is null;
        var session = active ?? await OpenSessionAsync(options, cancellationToken, allowNew: true);
        try
        {
            var response = await session.Coordinator.SetThinkingLevelAsync(level, cancellationToken);
            if (!response.Success)
                throw new RpcException($"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 拒绝思考等级 '{level}'：{response.Error}");
            // 与 GUI 一致：确认后写入应用默认，后续会话继续使用。
            new AppSettingsStore(new AppDataLayout(options.AppDataRoot))
                .Update(current => current with { ThinkingLevel = level });
            if (options.Json) await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { thinkingLevel = level, saved = true }));
            else await Console.Out.WriteLineAsync($"{level} (saved as thinking level)");
            return 0;
        }
        finally { if (owns) await session.DisposeAsync(); }
    }

    private static async Task<int> ModelCommandAsync(RemoteAppSession session, CliOptions options, CancellationToken cancellationToken)
    {
        if (options.Arguments[0] == "set")
        {
            await CliSettingsCommands.SetModelAsync(session, new AppSettingsStore(new AppDataLayout(options.AppDataRoot)),
                options.Arguments[1], options.Json, Console.Out, cancellationToken);
            return 0;
        }
        var response = await session.Coordinator.QueryAvailableModelsAsync(cancellationToken);
        if (!response.Success || response.Data is not { } data)
            throw new RpcException($"get_available_models failed: {response.Error}");
        if (options.Json) Console.Out.WriteLine(data.GetRawText());
        else PrintModels(data);
        return 0;
    }

    private static void PrintModels(JsonElement data)
    {
        var models = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("models", out var list) ? list : data;
        if (models.ValueKind != JsonValueKind.Array) { Console.Out.WriteLine(models.GetRawText()); return; }
        foreach (var model in models.EnumerateArray())
        {
            var provider = ReadString(model, "provider");
            var id = ReadString(model, "id") ?? ReadString(model, "modelId") ?? "(unknown model)";
            Console.Out.WriteLine(provider is null ? id : $"{provider}/{id}");
        }
    }

    private static async Task<int> ChatAsync(CliOptions options, string prompt, CancellationToken cancellationToken)
    {
        using var input = new CliInputReader(Console.In);
        await using var session = await OpenSessionAsync(options, cancellationToken, allowNew: true);
        await ApplySessionOverridesAsync(session, options, cancellationToken);
        if (options.Detach)
        {
            var delivery = session.Remote.State.Busy ? HostDelivery.FollowUp : HostDelivery.Immediate;
            await session.Remote.SendAsync(prompt, delivery, cancellationToken: cancellationToken);
            if (options.Json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    sessionId = session.Session.Id,
                    detached = true,
                    delivery = delivery.ToString().ToLowerInvariant(),
                    model = session.Chat.CurrentModel
                }));
            }
            else
            {
                await Console.Out.WriteLineAsync($"Detached turn on session {session.Session.Id} (FumoHost continues in background).");
            }
            return 0;
        }
        var result = await CliChatRunner.RunAsync(session.Chat, session.Chat, prompt, options.Json,
            Console.Out, input, cancellationToken, autoApprove: options.AutoApprove);
        return ExitCode(result);
    }

    private static async Task<int> RunReplAsync(CliOptions options, CancellationToken cancellationToken)
    {
        using var input = new CliInputReader(Console.In);
        RemoteAppSession? session = null;
        try
        {
            session = await OpenSessionAsync(options, cancellationToken, allowNew: true);
            await ApplySessionOverridesAsync(session, options, cancellationToken);
            if (!options.Json) await Console.Error.WriteLineAsync($"Fufucode CLI · {session.Chat.CurrentModel ?? "model unavailable"} · /exit to quit; /help for commands");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!options.Json) { await Console.Error.WriteAsync("> "); await Console.Error.FlushAsync(cancellationToken); }
                var line = await input.ReadLineAsync(cancellationToken);
                if (line is null || line is "/exit" or "/quit") break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                var first = line.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0].TrimStart('/');
                if (first is "sessions" or "models" or "settings" or "pi-extensions" or "extensions" or "ext" or "diag" or "approve"
                    or "changes" or "usage" or "help" or "open" or "status" or "commands" or "backends" or "ui" or "host")
                {
                    if (first == "help") { await Console.Error.WriteLineAsync(CliOptions.Usage); continue; }
                    var forkTokens = CliCommandLine.Split(line.TrimStart().TrimStart('/'));
                    if (first == "sessions" && forkTokens.Length == 3 && forkTokens[1] == "fork")
                    {
                        if (session is null) throw new ArgumentException("sessions fork needs the current session.");
                        var forked = await session.Remote.ForkAsync(forkTokens[2], cancellationToken);
                        var next = await OpenSessionAsync(options with { SessionId = forked.Session.Id, NewSession = false, Backend = null }, cancellationToken);
                        await session.DisposeAsync();
                        session = next;
                        options = options with { SessionId = forked.Session.Id };
                        await Console.Out.WriteLineAsync(options.Json
                            ? JsonSerializer.Serialize(new { id = forked.Session.Id,
                                parentSessionId = forked.ParentSessionId, forkEntryId = forked.ForkEntryId })
                            : $"Forked {forked.ParentSessionId} at {forked.ForkEntryId} -> {forked.Session.Id}");
                        continue;
                    }
                    var tokens = CliCommandLine.Split(line.TrimStart().TrimStart('/'));
                    var command = options with { Command = tokens[0], Arguments = tokens.Skip(1).ToArray(), SessionId = session?.Session.Id ?? options.SessionId };
                    var reopen = first == "pi-extensions" && tokens.Length == 3 && tokens[1] is "enable" or "disable";
                    var deletingCurrent = first == "sessions" && tokens.Length == 3 && tokens[1] == "delete" && tokens[2] == session?.Session.Id;
                    if (reopen || deletingCurrent)
                    {
                        await session!.DisposeAsync(); session = null;
                    }
                    await ExecuteCommandAsync(command, session, cancellationToken);
                    if (deletingCurrent) options = options with { SessionId = null };
                    if (reopen || deletingCurrent)
                    {
                        session = await OpenSessionAsync(options, cancellationToken,
                            allowNew: deletingCurrent);
                        await ApplySessionOverridesAsync(session, options, cancellationToken);
                    }
                    continue;
                }
                if (session is null)
                {
                    session = await OpenSessionAsync(options, cancellationToken, allowNew: true);
                    await ApplySessionOverridesAsync(session, options, cancellationToken);
                }
                if (line.TrimStart().StartsWith("/chat ", StringComparison.Ordinal) ||
                    line.TrimStart().StartsWith("/chat\t", StringComparison.Ordinal))
                    line = line.TrimStart()[5..].TrimStart();
                if (string.IsNullOrWhiteSpace(line)) throw new ArgumentException("chat needs a prompt.");
                var result = await CliChatRunner.RunAsync(session.Chat, session.Chat,
                    line, options.Json, Console.Out, input, cancellationToken, autoApprove: options.AutoApprove);
                if (ExitCode(result) != 0) return ExitCode(result);
            }
            return 0;
        }
        finally { if (session is not null) await session.DisposeAsync(); }
    }

    private static async Task<string?> ReadPipedStdinAsync(CancellationToken cancellationToken, bool expectStdin = true)
    {
        if (!Console.IsInputRedirected) return null;
        try
        {
            if (!expectStdin)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
                var text = await Console.In.ReadToEndAsync(linked.Token);
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            else
            {
                var text = await Console.In.ReadToEndAsync(cancellationToken);
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 单次运行参数必须通过 <c>FumoHost</c> 统一协调器落到当前后端；不能只对 FUMO 生效后静默忽略。
    /// 权限模式无法真正应用时直接失败，避免用户以为在只读计划模式下却仍可写文件。
    /// </summary>
    private static async Task ApplySessionOverridesAsync(RemoteAppSession session, CliOptions options,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.ModelOverride))
        {
            if (session.Session.Backend == BackendId.NativeCSharp)
            {
                await session.Remote.SetModelAsync(options.ModelOverride, null, cancellationToken);
            }
            else
            {
                var (provider, modelId) = SessionModelPreference.Parse(options.ModelOverride);
                var response = await session.Coordinator.SetModelAsync(provider, modelId, cancellationToken);
                if (!response.Success)
                    throw new RpcException($"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 拒绝模型 '{options.ModelOverride}'：{response.Error}");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.PermissionMode))
        {
            var mode = options.PermissionMode.Trim().ToLowerInvariant();
            var normalized = mode == "default" ? "manual" : mode;
            var supported = session.Chat.SupportsExecutionModes;
            // default/manual 不改变权限，后端无实现时按现状继续；plan/auto/full 必须真正生效。
            if (!supported && mode is not ("default" or "manual"))
                throw new InvalidOperationException(
                    $"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 不支持执行模式 '{mode}'；" +
                    "为免以可写权限运行，已在发送前终止。");
            if (supported)
                await session.Remote.SetModeAsync(normalized, cancellationToken);
        }

        if (options.MaxIterations is { } maxIter && maxIter > 0)
        {
            await session.Remote.SetMaxIterationsAsync(maxIter, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(options.ThinkingLevel))
        {
            var response = await session.Coordinator.SetThinkingLevelAsync(options.ThinkingLevel, cancellationToken);
            if (!response.Success)
                throw new RpcException($"后端拒绝思考等级 '{options.ThinkingLevel}'：{response.Error}");
        }
    }

    private static int OpenGui(CliOptions options)
    {
        var targetPath = options.Arguments.Count > 0
            ? Path.GetFullPath(options.Arguments[0])
            : options.ProjectPath;
        if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            throw new DirectoryNotFoundException($"Target path does not exist: {targetPath}");

        var app = CliUiCommands.ResolveApp();
        var start = new System.Diagnostics.ProcessStartInfo(app)
        {
            UseShellExecute = true,
        };
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add(targetPath);
        if (options.Backend is { } backend)
        {
            start.ArgumentList.Add("--backend");
            start.ArgumentList.Add(BackendCapabilities.StorageId(backend));
        }
        if (options.SessionId is not null)
        {
            start.ArgumentList.Add("--session");
            start.ArgumentList.Add(options.SessionId);
        }
        System.Diagnostics.Process.Start(start);
        Console.Out.WriteLine($"Opened Fufucode GUI for: {targetPath}");
        return 0;
    }

    private static int ExitCode(CliChatResult result) => result.FailureExitCode ?? (result.Outcome switch
    {
        Fufucode.App.Abstractions.SessionOutcome.Completed => 0,
        Fufucode.App.Abstractions.SessionOutcome.Truncated => 2,
        Fufucode.App.Abstractions.SessionOutcome.Interrupted => 130,
        _ => RuntimeError
    });

    /// <summary>
    /// 全部 CLI 对话 / REPL / models / commands / sessions --live 会话统一经 <c>FumoHost</c> 打开与新建，
    /// 共享 H6 全局并发与 Token 池，消除与 FUI/App 并发写 <c>desktop.db</c> / <c>events.jsonl</c> 的隐患。
    /// </summary>
    private static async Task<RemoteAppSession> OpenSessionAsync(CliOptions options,
        CancellationToken cancellationToken, bool allowNew = false)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var metadata = new DesktopMetadataStore(layout);
        var projectPath = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        var remoteOptions = new RemoteSessionOptions(layout, "cli")
        {
            CheckpointsMode = options.CheckpointsMode,
            StartHost = StartHostForTesting,
        };

        RemoteSession remote;
        if (allowNew && (options.NewSession || options.Backend is not null))
        {
            if (options.SessionId is not null)
                throw new ArgumentException("--new/--backend cannot be combined with --session.");
            var backend = ResolveBackend(layout, options);
            remote = await RemoteSession.CreateAsync(remoteOptions, new HostCreateArgs(
                projectPath,
                Backend: BackendCapabilities.StorageId(backend),
                MaxIterations: options.MaxIterations), cancellationToken).ConfigureAwait(false);
        }
        else if (options.SessionId is { Length: > 0 } id)
        {
            CliSessionCommands.RequireProject(metadata, projectPath, id);
            remote = await RemoteSession.OpenAsync(remoteOptions, id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var project = metadata.GetOrCreateProject(projectPath);
            var sessions = metadata.ListSessions(project.Id);
            var existing = sessions.FirstOrDefault(s =>
                s.Backend == BackendId.NativeCSharp || CliBackendCommands.Probe(layout, s.Backend).Available);
            if (existing is not null)
            {
                remote = await RemoteSession.OpenAsync(remoteOptions, existing.Id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var backend = ResolveBackend(layout, options);
                remote = await RemoteSession.CreateAsync(remoteOptions, new HostCreateArgs(
                    projectPath,
                    Backend: BackendCapabilities.StorageId(backend),
                    MaxIterations: options.MaxIterations), cancellationToken).ConfigureAwait(false);
            }
        }
        return new RemoteAppSession(remote, metadata);
    }

    /// <summary>启动早期读取 --app-data，用于注入用户安装的工具链目录。</summary>
    private static string? ReadAppDataArgument(string[] args)
    {
        for (var index = 0; index + 1 < args.Length; index++)
        {
            if (args[index] is "--app-data" or "--data-root") return args[index + 1];
        }
        return null;
    }

    /// <summary>新建会话的后端：显式 --backend > 全局默认；不可用时如实报错，不回退其它引擎。</summary>
    private static BackendId ResolveBackend(AppDataLayout layout, CliOptions options)
    {
        var preferred = new BackendPreferenceStore(layout).DefaultBackend switch
        {
            EngineId.Pi => BackendId.Pi,
            EngineId.Omp => BackendId.Omp,
            EngineId.Codex => BackendId.Codex,
            EngineId.Dsh => BackendId.Dsh,
            EngineId.Claude => BackendId.Claude,
            _ => BackendId.NativeCSharp,
        };
        var requested = options.Backend ?? preferred;
        var probe = CliBackendCommands.Probe(layout, requested);
        if (probe.Available) return requested;
        var name = BackendCapabilities.For(requested).Name;
        var reason = string.IsNullOrWhiteSpace(probe.Reason) ? "未安装或未启用对应后端扩展" : probe.Reason;
        throw new InvalidOperationException($"后端 {name} 当前不可用：{reason}");
    }

    private static PersistentSessionManager CreateManager(CliOptions options)
    {
        // 默认后端是 FUMO 原生内核，不需要 Pi 运行时；仅在显式给出 --pi-node/--pi-cli
        // 或持久偏好指向 Pi/OMP 时才解析外部运行时，缺文件也不再阻止 CLI 启动。
        var layout = new AppDataLayout(options.AppDataRoot);
        var preference = new Fufucode.Core.Backend.BackendPreferenceStore(layout).DefaultBackend;
        var needsExternal = options.PiNodePath is not null || options.PiCliPath is not null ||
            options.Backend == BackendId.Pi ||
            preference is Fufucode.Core.Backend.EngineId.Pi or Fufucode.Core.Backend.EngineId.Omp;
        var (node, cli) = needsExternal
            ? TryResolveRuntime(options)
            : (string.Empty, string.Empty);
        return new PersistentSessionManager(node, cli, layout);
    }

    private static (string Node, string Cli) TryResolveRuntime(CliOptions options)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        // 开发布局：仓库自带 runtime/ 优先，与其它后端的“仓库内置”层对等。
        for (var cursor = new DirectoryInfo(AppContext.BaseDirectory); cursor is not null; cursor = cursor.Parent)
        {
            var candidateNode = Path.Combine(cursor.FullName, "runtime", "node", "node.exe");
            var candidateCli = Path.Combine(cursor.FullName, "runtime", "pi", "node_modules", "@earendil-works",
                "pi-coding-agent", "dist", "bundle", "cli.js");
            if (File.Exists(candidateNode) && File.Exists(candidateCli))
                return (Path.GetFullPath(candidateNode), Path.GetFullPath(candidateCli));
        }
        // 显式参数 > 统一运行时目录（系统 Node/Pi 或插件自带的 runtime/）。
        var detection = Fufucode.Core.Runtimes.ToolchainCatalog.Detect(layout, "pi");
        string? node = options.PiNodePath ?? detection.ManagedPath ?? detection.SystemPath;
        string? cli = options.PiCliPath ?? detection.ScriptPath;
        // 找不到时返回空路径：Pi 后端会在真正需要时给出明确错误；FUMO 路径不受影响。
        return (node is not null && File.Exists(node) ? Path.GetFullPath(node) : string.Empty,
                cli is not null && File.Exists(cli) ? Path.GetFullPath(cli) : string.Empty);
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

public sealed record CliOptions(string Command, IReadOnlyList<string> Arguments, bool Json, bool Help,
    string ProjectPath, string? SessionId, string? AppDataRoot, string? PiNodePath, string? PiCliPath,
    bool LiteralArguments = false,
    bool AutoApprove = false,
    string? ModelOverride = null,
    string? PermissionMode = null,
    bool Continue = false,
    int? MaxIterations = null,
    string? ThinkingLevel = null,
    BackendId? Backend = null,
    bool NewSession = false,
    /// <summary>用户是否显式给了 --project；默认项目目录不能当成显式指定。</summary>
    bool ProjectSpecified = false,
    /// <summary>本次运行的影子 Git 检查点覆写（auto / on / off）。</summary>
    string? CheckpointsMode = null,
    /// <summary>提交提示后立即退出，让 <c>FumoHost</c> 在后台继续执行回合。</summary>
    bool Detach = false)
{
    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat", "sessions", "models", "settings", "pi-extensions", "extensions", "ext", "diag", "approve",
        "changes", "usage", "ui", "open", "runtime",
        "status", "commands", "backends", "graph", "browser-relay", "host", "update"
    };

    public const string Usage = """
        Fufucode command line

        Usage:
          fufucode [prompt] [options]
          fufucode chat <prompt> [options]
          fufucode status [--json]
          fufucode commands [--json]
          fufucode backends list | use <id> [--json]
          fufucode open [path] [--session ID] [--backend ID]
          fufucode sessions list | show <id> [--live|--offline] | fork <id> <entryId> | export <id> [--format md|json] [-o <path>] | rename <id> <name> | delete <id> [options]
          fufucode sessions import-claude [--from <dir>]... [--all] [--dry-run] [--include-subagents] [--force] [options]
          fufucode approve [--session <id>] list | accept <id> [value] | reject <id> [--json]
          fufucode models list | set <provider/modelId> | thinking [level] [options]
          fufucode settings get [key] | set <key> <value> [options]
          fufucode pi-extensions list | enable <path> | disable <path> [options]
          fufucode diag export [path] [options]
          fufucode runtime status [id] | install <id> --from <zip|url> [--sha256 HEX] | remove <id>
          fufucode extensions [status] | enable <id> | disable <id> | reset <id>   (alias: ext)
          fufucode changes list [--scope workspace|session] [options]
          fufucode changes diff <path> [--context N] [options]
          fufucode usage show [options]
          fufucode graph help
          fufucode browser-relay install|sync|status|pair|devices|serve|native-host
          fufucode host status|start|stop|restart|log|autostart [--json]
          fufucode update [check | apply] [--from <zip|tar.gz|url>] [--component all|fui|host|cli|app] [--installer] [--json]
          fufucode ui snapshot | screenshot <new.png> | invoke <action> [--allow-action]
          fufucode ui click|focus|toggle <automation-id> | set <automation-id> <value> --allow-action
                     [--page chat|extensions|settings] [--skin NAME] [--theme NAME]
                     [--settings-category ID] [--settings-page ID] [--settings-scroll N]
                     [--settings-anchor TEXT] [--shortcuts-group TEXT] [--results DIR] [--timeout SEC] [--ui-app PATH]

        Chat & Session Options:
          --new                                            Start a new conversation instead of resuming
          --backend <fumo|pi|omp|claude|codex|dsh>         Backend for a new conversation
          -c, --continue                                   Continue the most recent conversation
          -r, --resume [id]                                Resume conversation by ID (or recent if omitted)
          -m, --model <provider/modelId>                   Temporarily override model for this run
          -y, --yes, --auto-approve                        Auto-approve tool execution (non-interactive / script safe)
          -d, --detach                                     Submit turn to FumoHost and exit immediately while host runs in background
          --plan                                           Run in read-only planning mode
          --permission-mode <default|plan|auto|full>       Execution permission mode
          --max-iterations, --max-turns <N>                Optional per-turn iteration budget (default: unlimited)
          --thinking, --thinking-level <level>             Thinking level (off|low|medium|high|max)
          --checkpoints <auto|on|off>                      Override shadow Git checkpoints mode for this run
          --no-checkpoints                                 Disable shadow Git checkpoints for this run
          --project PATH                                   Project working directory (default: current directory)
          --session ID                                     Specific session ID
          --json                                           Output machine-readable JSON
          --help, -h                                       Show this help message

        Piping Examples:
          git diff | fufucode "explain this diff"
          cat error.log | fufucode -y "fix the error"

        In the current chat/REPL process:
          approve list | accept <id> [value] | reject <id>
          sessions fork <entryId>
        REPL commands may use /sessions, /models, /settings, /extensions, /diag, /approve,
        /changes, /usage, /status, /commands, /open.
        """;

    public static CliOptions Parse(string[] args)
    {
        var json = false; var help = false; var literal = false;
        var autoApprove = false; var continueLast = false; var detach = false;
        string? project = null, session = null, data = null, node = null, cli = null;
        string? modelOverride = null, permissionMode = null;
        int? maxIterations = null; string? thinkingLevel = null;
        BackendId? backend = null; var newSession = false; var projectSpecified = false;
        string? checkpointsMode = null;
        var positional = new List<string>();
        void SetCheckpoints(string raw)
        {
            if (checkpointsMode is not null)
                throw new ArgumentException("Duplicate or conflicting --checkpoints / --no-checkpoints option.");
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Missing value for --checkpoints.");
            checkpointsMode = FumoSettings.NormalizeCheckpointsMode(raw);
        }
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--") { literal = true; positional.AddRange(args.Skip(index + 1)); break; }
            switch (args[index])
            {
                case "--json": json = true; break;
                case "--help" or "-h": help = true; break;
                case "--project": project = RequireValue(args, ref index); projectSpecified = true; break;
                case "--session": session = RequireValue(args, ref index); break;
                case "--resume" or "-r":
                    if (index + 1 < args.Length && !args[index + 1].StartsWith('-'))
                        session = RequireValue(args, ref index);
                    else
                        continueLast = true;
                    break;
                case "--continue" or "-c": continueLast = true; break;
                case "-y" or "--yes" or "--auto-approve" or "--dangerously-skip-permissions":
                    autoApprove = true; break;
                case "-d" or "--detach":
                    detach = true; break;
                case "-m" or "--model":
                    modelOverride = RequireValue(args, ref index); break;
                case "--plan":
                    permissionMode = "plan"; break;
                case "--permission-mode":
                    permissionMode = RequireValue(args, ref index); break;
                case "--max-iterations" or "--max-turns":
                    if (int.TryParse(RequireValue(args, ref index), out var mi) && mi > 0)
                        maxIterations = mi;
                    break;
                case "--thinking" or "--thinking-level":
                    thinkingLevel = RequireValue(args, ref index);
                    break;
                case "--new":
                    newSession = true; break;
                case "--backend":
                    backend = ParseBackend(RequireValue(args, ref index)); break;
                case "--no-checkpoints":
                    SetCheckpoints(FumoSettings.CheckpointsOff); break;
                case "--checkpoints":
                    SetCheckpoints(RequireValue(args, ref index)); break;
                case string opt when opt.StartsWith("--checkpoints=", StringComparison.Ordinal):
                    SetCheckpoints(opt["--checkpoints=".Length..]); break;
                case "--app-data" or "--data-root": data = RequireValue(args, ref index); break;
                case "--pi-node": node = RequireValue(args, ref index); break;
                case "--pi-cli": cli = RequireValue(args, ref index); break;
                default: positional.Add(args[index]); break;
            }
        }
        string command;
        IReadOnlyList<string> commandArgs;
        if (positional.Count == 0)
        {
            command = "";
            commandArgs = [];
        }
        else if (KnownCommands.Contains(positional[0]))
        {
            command = positional[0];
            commandArgs = positional.Skip(1).ToArray();
        }
        else
        {
            command = "chat";
            commandArgs = positional.ToArray();
        }
        if (session is not null && (string.IsNullOrWhiteSpace(session) ||
            session.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-')))
            throw new ArgumentException("Invalid session ID.");
        if (newSession && session is not null)
            throw new ArgumentException("--new cannot be combined with --session/--resume.");
        if (newSession && continueLast)
            throw new ArgumentException("--new cannot be combined with --continue.");
        if (backend is not null && session is not null)
            throw new ArgumentException("--backend only applies to a new conversation; omit --session/--resume.");
        return new CliOptions(command, commandArgs, json, help,
            Path.GetFullPath(project ?? Environment.CurrentDirectory), session, data, node, cli, literal,
            autoApprove, modelOverride, permissionMode, continueLast, maxIterations, thinkingLevel,
            backend, newSession, projectSpecified, checkpointsMode, detach);
    }

    private static BackendId ParseBackend(string value)
    {
        try { return BackendCapabilities.Parse(value); }
        catch (InvalidOperationException error) { throw new ArgumentException(error.Message, nameof(value)); }
    }

    private static string RequireValue(string[] args, ref int index) =>
        ++index < args.Length ? args[index] : throw new ArgumentException($"Missing value for {args[index - 1]}.");
}
