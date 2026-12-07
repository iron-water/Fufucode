using System.Diagnostics;
using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

/// <summary>用真正的 Chat 宿主、影子 Git 和 shell 验证两份历史；模型只负责给出固定调用。</summary>
internal static class Case05HistoryIdentityTests
{
    public static async Task RunAsync(Checks check)
    {
        await WirePrefixTests.RunAsync(check);
        await GenerationPolicy(check);
        var temp = TestTemp.Create("dual-log");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp, "work")).FullName;
            var data = new AppDataLayout(Path.Combine(temp, "data"));
            await ReversibleCompaction(check, root, data.Root);
            if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(root)!).DriveFormat != "ReFS")
            {
                var support = DevDriveSupport.Probe(root);
                check.Check(!support.Supported && support.Reason.Contains("ReFS"), "Windows 卷探测：" + support.Reason);
                await check.ThrowsAsync<ArgumentException>(() => Task.Run(() => WorkspacePool.Configure(data.Root,new(Root:Path.Combine(temp,"views")))), "显式 Dev Drive 根拒绝 NTFS");
            }
            await Git(root, "init", "-q");
            await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "ignored.txt\n");
            await File.WriteAllTextAsync(Path.Combine(root, "source.txt"), "before\r\n");
            await File.WriteAllTextAsync(Path.Combine(root, "removed.txt"), "restore me");
            await File.WriteAllTextAsync(Path.Combine(root, "ignored.txt"), "keep");
            await Git(root, "add", "--", "source.txt");
            var index = await File.ReadAllBytesAsync(Path.Combine(root, ".git", "index"));
            var manager = new PersistentSessionManager("", "", data, requireApprovalBridge: false);
            manager.SetProjectTrustDecision(root, ProjectTrustDecision.Trust);
            var record = manager.Metadata.CreateSession(manager.Metadata.GetOrCreateProject(root), "kernel", BackendId.NativeCSharp);
            await using var session = await manager.ResumeAsync(record.Id);
            var chat = (NativeCSharpChatSession)session.Chat;
            var model = new Script();
            await chat.ReplaceModelClientAsync(model, "offline", null, false);
            await chat.SetExecutionModeAsync("full");
            await Turn(chat, "first");
            var events = chat.KernelEvents.Read();
            var before = events.SingleOrDefault(e => e.Kind == "before" && e.Call?.Id == "shell") ??
                throw new InvalidOperationException("shell 未建立前置检查点：" + string.Join("; ", events
                    .Where(e => e.Kind == "history-unavailable" || e.Result is { Success: false } || e.Message?.Role == PureAgentRole.Tool)
                    .Select(e => e.Detail ?? e.Result?.Content ?? e.Message?.Content)));
            var after = events.Single(e => e.Kind == "checkpoint" && e.Call?.Id == "shell");
            check.Check(File.Exists(Path.Combine(root, "created.txt")) && after.Checkpoint != before.Checkpoint &&
                events.All(e => e.Call?.Id != "read" || e.Kind != "checkpoint"), "命令改动真实落盘，副作用后拍照，只读不拍照");
            check.Check((await chat.WorkspaceTimeline!.History.DiffAsync(before.Checkpoint!, after.Checkpoint!, default)).Contains("created.txt") &&
                chat.TerminalFacts.External.Contains("shell") && chat.TerminalFacts.ProcessesWithoutObservedExit.Count == 0, "检查点差异及真实进程终态");
            var original = await File.ReadAllBytesAsync(session.Session.FilePath!);
            var renderer = new ContextRenderer();
            var rendered = JsonSerializer.SerializeToUtf8Bytes(renderer.Render(events));
            await Turn(chat, "second");
            var longer = await File.ReadAllBytesAsync(session.Session.FilePath!);
            check.Check(longer.Length > original.Length && longer.AsSpan(0, original.Length).SequenceEqual(original), "追加回合不改动已有日志的任何字节");
            var prior = renderer.Render(events);
            check.Check(JsonSerializer.SerializeToUtf8Bytes(model.Last!.Messages.Take(prior.Count)).SequenceEqual(rendered) &&
                JsonSerializer.SerializeToUtf8Bytes(new ContextRenderer().Render(KernelEventLog.Parse(new MemoryStream(original)))).SequenceEqual(rendered),
                "同一代请求前缀与从磁盘重放的消息逐字节相同");
            var fork = await manager.ForkAsync(session, "event:" + after.Sequence);
            await using var child = fork.Session;
            check.Check(child.Project.Path != root && File.Exists(Path.Combine(child.Project.Path, "created.txt")), "从所选事件分叉独立工作区和对话");
            await chat.ReplayAsync(before.Sequence, default);
            check.Check(!File.Exists(Path.Combine(root, "created.txt")) && await File.ReadAllTextAsync(Path.Combine(root, "removed.txt")) == "restore me" && await File.ReadAllTextAsync(Path.Combine(root, "source.txt")) == "before\r\n" &&
                await File.ReadAllTextAsync(Path.Combine(root, "ignored.txt")) == "keep" && File.Exists(Path.Combine(child.Project.Path, "created.txt")),
                "先还原检查点再重放，保留忽略文件、原始换行及子工作区");
            var finalIndex = await File.ReadAllBytesAsync(Path.Combine(root, ".git", "index"));
            check.Check(index.AsSpan().SequenceEqual(finalIndex), "用户 Git 索引逐字节未变");
            var oldGeneration = chat.KernelEvents.Read()[^1].Generation;
            await Turn(chat, "/reload");
            check.Check(chat.KernelEvents.Read()[^1].Generation > oldGeneration && model.Calls == 3, "手动换代不经过模型");
            var nested=Directory.CreateDirectory(Path.Combine(root,"nested")); await Git(nested.FullName,"init","-q");
            await check.ThrowsAsync<NotSupportedException>(() => chat.WorkspaceTimeline.History.CheckpointAsync(default), "不读取嵌套仓库、拒绝不完整检查点");

            await DegradedTimelineChecksAsync(check, temp);
        }
        finally { TestTemp.Delete(temp); }
    }

    private static async Task DegradedTimelineChecksAsync(Checks check, string temp)
    {
        // 1. 启动期降级：数据根位于工作区内（模拟在用户主目录启动 fui）时不再崩退，普通写入工具与 recall 仍可用。
        var homeLike = Directory.CreateDirectory(Path.Combine(temp, "home-like")).FullName;
        var insideData = new AppDataLayout(Path.Combine(homeLike, "appdata"));
        var homeSettings = new AppSettingsStore(insideData);
        await using var homeChat = (NativeCSharpChatSession)NativeSessionFactory.Create(homeSettings, "home-degraded", homeLike);
        check.Check(homeChat.WorkspaceTimeline is { IsAvailable: false, UnavailableReason.Length: > 0 },
            "数据根位于工作区内时启动不崩退，工作区时间线诚实标为不可用");
        await homeChat.ReplaceModelClientAsync(new WriteOnceScript("hello.txt", "ok"), "offline", null, false);
        await homeChat.SetExecutionModeAsync("full");
        await Turn(homeChat, "write without shadow git");
        check.Check(File.Exists(Path.Combine(homeLike, "hello.txt")) &&
            homeChat.KernelEvents.Read().Count(e => e.Kind == "history-unavailable") == 1,
            "启动期降级后写工具正常执行，且 history-unavailable 只记一次");
        var wsTool = homeChat.WorkspaceTimeline!.Tools().Single(t => t.Descriptor.Name == WorkspaceTimeline.ToolName);
        var wsResult = await wsTool.Execute(new("ws-1", WorkspaceTimeline.ToolName, """{"action":"restore","id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}"""), default);
        check.Check(!wsResult.Success && wsResult.Content.Contains("未启用检查点", StringComparison.Ordinal),
            "降级会话调用 workspace restore 返回结构化不可用提示");

        // 2. 运行期降级：工作区存在未忽略的嵌套 Git 仓库时，EnsureBaseline / RunTrackedAsync 诚实降级而不打爆写工具。
        var nestedWork = Directory.CreateDirectory(Path.Combine(temp, "nested-degraded")).FullName;
        var nestedSub = Directory.CreateDirectory(Path.Combine(nestedWork, "subrepo")).FullName;
        await Git(nestedSub, "init", "-q");
        var nestedData = new AppDataLayout(Path.Combine(temp, "nested-degraded-data"));
        var nestedSettings = new AppSettingsStore(nestedData);
        await using var nestedChat = (NativeCSharpChatSession)NativeSessionFactory.Create(nestedSettings, "nested-degraded", nestedWork);
        check.Check(nestedChat.WorkspaceTimeline is { IsAvailable: true }, "嵌套仓库工作区先正常启动会话");
        await nestedChat.ReplaceModelClientAsync(new WriteOnceScript("after-degrade.txt", "written"), "offline", null, false);
        await nestedChat.SetExecutionModeAsync("full");
        await Turn(nestedChat, "write in workspace with nested repo");
        check.Check(File.Exists(Path.Combine(nestedWork, "after-degrade.txt")) &&
            nestedChat.WorkspaceTimeline is { IsAvailable: false } &&
            nestedChat.KernelEvents.Read().Count(e => e.Kind == "history-unavailable") == 1,
            "运行期遇嵌套仓库自动降级为无检查点模式，不阻断写工具且不重复记录");

        // 全局 FumoSettings.Checkpoints=off 时不建影子仓库且写工具照常工作；KernelHost.CheckpointsMode=on 可按次覆盖启用。
        var optWork = Directory.CreateDirectory(Path.Combine(temp, "opt-out-work")).FullName;
        var optData = Path.Combine(temp, "opt-out-data");
        var optSettings = new AppSettingsStore(new AppDataLayout(optData));
        optSettings.Update(s => s with { Fumo = new FumoSettings(Checkpoints: FumoSettings.CheckpointsOff) });
        await using (var offChat = (NativeCSharpChatSession)NativeSessionFactory.Create(optSettings, "opt-off", optWork))
        {
            check.Check(offChat.WorkspaceTimeline is { IsAvailable: false } &&
                offChat.WorkspaceTimeline.UnavailableReason?.Contains("全局设置", StringComparison.Ordinal) == true &&
                !Directory.Exists(ShadowGitHistory.RepositoryPath(optWork, optData)),
                "全局 checkpoints=off 时 NativeSessionFactory 跳过影子 Git 且不创建影子库");
            await offChat.ReplaceModelClientAsync(new WriteOnceScript("off-write.txt", "ok"), "offline", null, false);
            await offChat.SetExecutionModeAsync("full");
            await Turn(offChat, "write without shadow git");
            check.Check(File.ReadAllText(Path.Combine(optWork, "off-write.txt")) == "ok",
                "关闭影子 Git 时写工具照常完成");
        }
        await using (var overrideOnChat = (NativeCSharpChatSession)NativeSessionFactory.Create(
            optSettings, "opt-host-on", optWork, host: new KernelHost("cli", optWork) { CheckpointsMode = FumoSettings.CheckpointsOn }))
        {
            check.Check(overrideOnChat.WorkspaceTimeline is { IsAvailable: true },
                "KernelHost.CheckpointsMode=on 可按次覆盖全局 checkpoints=off");
        }
    }

    private sealed class WriteOnceScript(string fileName, string content) : IPureModelClient
    {
        private int _calls;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken token = default) =>
            Task.FromResult(++_calls == 1
                ? PureModelResponse.FromToolCalls([new("w1", "write_file", JsonSerializer.Serialize(new { path = fileName, content }))])
                : PureModelResponse.FromText("done"));
    }

    private static async Task ReversibleCompaction(Checks check, string root, string data)
    {
        var engine = new PureCSharpAgentEngine(modelClient: new Summary());
        var messages = Enumerable.Range(0, 24).Select(i => new PureAgentMessage(i % 2 == 0 ? PureAgentRole.User : PureAgentRole.Assistant,
            "ORIGINAL_" + i + "_" + new string('x', 120))).ToArray();
        engine.RestoreHistory(messages);
        var original = engine.Events.Read().Single(e => e.Message?.EntryId == messages[1].EntryId);
        var compact = await engine.CompactNowAsync("offline", aggressive: true);
        check.Check(compact.Compacted && !engine.GetState().History!.Any(m => m.EntryId == messages[1].EntryId) &&
            engine.GetState().History!.Any(m => m.Content.Contains("recall from=")), "摘要换代保留可寻址的原文区间");
        var recall = new WorkspaceTimeline(new(root, data), engine.Events).Tools().Single(t => t.Descriptor.Name == "recall");
        var fetched = await recall.Execute(new("fetch", "recall", JsonSerializer.Serialize(new { from = original.Sequence, to = original.Sequence })), default);
        check.Check(fetched.Success && fetched.Content.Contains(messages[1].Content, StringComparison.Ordinal) &&
            engine.Events.Read().Single(e => e.Sequence == original.Sequence) == original, "压缩不动事件；通过 recall 工具可取回相同原文");
    }

    private static async Task GenerationPolicy(Checks check)
    {
        var engine = new PureCSharpAgentEngine(modelClient: new Summary());
        var request = new PureModelRequest([new(PureAgentRole.System, "seed"), new(PureAgentRole.User, "turn")], [], "offline");
        await engine.RunTurnAsync(request);
        var authority = new ModelAuthority(() => ModelGrant.Renderer, ModelGrant.All);
        engine.StageRenderer(new Candidate(), authority);
        await engine.RunTurnAsync(request);
        check.Check(engine.GetState().History![0].Content == "seed", "候选渲染不能提前改写本代前缀");
        engine.ReloadGeneration();
        check.Check(engine.GetState().History![0].Content == "candidate" && new ContextRenderer().Render(engine.Events.Read())[0].Content == "candidate", "换代保存实际候选投影，重放不执行插件");
        engine.RollbackGeneration();
        check.Check(engine.GetState().History![0].Content == "seed", "回退恢复默认投影，消息原文仍在");
        engine.StageRenderer(new Candidate(true), authority); engine.ReloadGeneration();
        check.Check(engine.GetState().History![0].Content == "seed" && engine.Events.Read().Any(e => e.Kind == "renderer-rejected"), "抛错策略不能损坏下一代历史");
    }
    private sealed class Candidate(bool fail = false) : IContextRenderer
    {
        public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events) => fail ? throw new InvalidOperationException("fixture") :
            new ContextRenderer().Render(events).Select(m => m.Role == PureAgentRole.System ? m with { Content = "candidate" } : m).ToArray();
    }

    private sealed class Summary : IPureModelClient
    { public Task<PureModelResponse> GenerateAsync(PureModelRequest r, CancellationToken ct = default) => Task.FromResult(PureModelResponse.FromText("summary")); }

    private static async Task Turn(NativeCSharpChatSession chat, string input)
    {
        var end = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? _, SessionEvent e) { if (e is SessionEvent.TurnSettled done) end.TrySetResult(done); }
        chat.Event += Observe;
        try { await chat.SendAsync(input); var result = await end.Task.WaitAsync(TimeSpan.FromSeconds(45));
            if (result.Outcome != SessionOutcome.Completed) throw new InvalidOperationException(result.ToString()); }
        finally { chat.Event -= Observe; }
    }
    private static async Task Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!; await git.WaitForExitAsync();
        if (git.ExitCode != 0) throw new IOException("git fixture failed");
    }
    private sealed class Script : IPureModelClient
    {
        internal int Calls;
        internal PureModelRequest? Last;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken token = default)
        {
            Last = request;
            return Task.FromResult(++Calls == 1 ? PureModelResponse.FromToolCalls([
                new("read", "read_file", """{"path":"source.txt"}"""),
                new("shell", "run_command", JsonSerializer.Serialize(new { shell = OperatingSystem.IsWindows() ? "cmd" : "sh",
                    command = OperatingSystem.IsWindows() ? "echo changed>source.txt & echo new>created.txt & del removed.txt" : "echo changed > source.txt; echo new > created.txt; rm removed.txt" }))]) : PureModelResponse.FromText("done"));
        }
    }
}
