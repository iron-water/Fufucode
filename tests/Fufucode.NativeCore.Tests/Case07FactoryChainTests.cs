using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.NativeCore.Tests;

/// <summary>Case 07: kernel subagent true same-turn parallelism, batch tasks[], nesting without deadlock, and Plan mode.</summary>
internal static class Case07FactoryChainTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("07");
        try
        {
            var builtin = new ProductionToolDispatcher(root);
            await using var mcp = McpManager.Create([]);
            IPureToolDispatcher capabilities = new McpGatewayDispatcher(
                new SkillAwareDispatcher(builtin, SkillRegistry.Discover(root, root)), mcp);

            await using var runtime = new SubagentRuntime(
                new NoNetwork(), capabilities, null, root, root,
                hooks: new SubagentHostHooks { LiveCapabilities = () => builtin.Capabilities.ToArray() });
            var engine = new PureCSharpAgentEngine(capabilities, new NoNetwork()) { Primitives = builtin };
            engine.Mode = PermissionMode.Plan;
            runtime.ParentMode = () => engine.Mode;

            checks.Check(runtime.IsActive, "kernel subagent runtime is active by default");
            checks.Check(builtin.Mode == PermissionMode.Plan, "Plan mode propagates to builtin dispatcher");
            checks.Check(SubagentPolicy.Default is { MaxConcurrency: null, MaxDepth: null, MaxBatchSize: null } &&
                         !runtime.ToolDefinition.ParametersJsonSchema.Contains("\"maxItems\""),
                "default SubagentPolicy imposes no concurrency, depth, or batch size limits");
            var descriptor = runtime.BuildDescriptor();
            checks.Check(descriptor is { Source: ToolSource.Meta, Origin: "kernel", Trust: TrustTier.Kernel, Detachable: true, TracksOwnCheckpoints: true } &&
                         descriptor.PlanSafeFor(new PureToolCall("sa_ro", "subagent", "{\"agent\":\"explore\",\"prompt\":\"读\"}")) &&
                         !descriptor.PlanSafeFor(new PureToolCall("sa_rw_check", "subagent", "{\"workspace\":\"shared_rw\",\"prompt\":\"写\"}")),
                "subagent registers as Kernel Meta, Detachable, TracksOwnCheckpoints, and PlanSafeFor distinguishes read vs write");

            var plan = await capabilities.DispatchAsync(new PureToolCall("plan", "update_plan",
                "{\"steps\":[{\"title\":\"factory-chain-proof\",\"status\":\"in_progress\"}]}"));
            checks.Check(plan.Success, "plan update through dispatcher");
            checks.Check(engine.CurrentPlanSnippet?.Contains("factory-chain-proof") == true, "plan snippet propagation");
            var blocked = await capabilities.DispatchAsync(new PureToolCall("write", "write_file", "{}"));
            checks.Check(!blocked.Success && blocked.Content.Contains("Plan"), "Plan blocks mutation before argument validation");

            var planRw = await runtime.DispatchAsync(new PureToolCall("sa_rw", "subagent",
                "{\"workspace\":\"shared_rw\",\"prompt\":\"写文件\"}"));
            checks.Check(!planRw.Success && planRw.Content.Contains("Plan"),
                "Plan mode rejects shared_rw subagent while keeping subagent visible for read-only work");

            await TestSameTurnParallelismAndDeadlockFreedomAsync(checks, root);
            await TestSubagentConcurrencyIdentityAsync(checks, root);
            await TestBackgroundAsyncAndMultiTurnFollowUpAsync(checks, root);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private static async Task TestSameTurnParallelismAndDeadlockFreedomAsync(Checks checks, string root)
    {
        // 1) 同回合两个 subagent 在 KernelScheduler 中真正并发启动（同步栅栏证明无 Barrier 串行化）。
        var barrier = new BarrierClient(expected: 2);
        await using var parallelRuntime = new SubagentRuntime(
            barrier, new ProductionToolDispatcher(root), "m", root, root,
            policyProvider: () => SubagentPolicy.Default with { MaxConcurrency = 4 });

        var scheduler = new KernelScheduler();
        var desc = parallelRuntime.BuildDescriptor();
        var calls = new[]
        {
            new PureToolCall("c1", "subagent", "{\"agent\":\"explore\",\"prompt\":\"alpha\"}"),
            new PureToolCall("c2", "subagent", "{\"agent\":\"explore\",\"prompt\":\"beta\"}"),
        };
        var results = await scheduler.RunAsync(calls, _ => desc, root, parallelRuntime.DispatchAsync,
            new LoopOptions(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(results.Length == 2 && results.All(r => r.Success) && barrier.OverlapObserved,
            "same-turn subagent calls execute truly in parallel inside KernelScheduler (no Unknown Barrier)");

        // 2) CustomClaim 区分只读/隔离 vs shared_rw/worktree+apply。
        var roClaim = desc.Claim(new PureToolCall("r1", "subagent", "{\"workspace\":\"shared_ro\",\"prompt\":\"x\"}"), root);
        var wtClaim = desc.Claim(new PureToolCall("r2", "subagent", "{\"workspace\":\"worktree\",\"prompt\":\"x\"}"), root);
        var rwClaim = desc.Claim(new PureToolCall("r3", "subagent", "{\"workspace\":\"shared_rw\",\"prompt\":\"x\"}"), root);
        var applyClaim = desc.Claim(new PureToolCall("r4", "subagent", "{\"workspace\":\"worktree\",\"apply\":true,\"prompt\":\"x\"}"), root);
        checks.Check(roClaim.Access == ResourceAccess.Read && wtClaim.Access == ResourceAccess.Read &&
                     rwClaim.Access == ResourceAccess.Barrier && applyClaim.Access == ResourceAccess.Barrier,
            "CustomClaim keeps read/isolated parallel and puts Barrier only on shared_rw or worktree+apply");

        // 3) OMP 风格 tasks[] 批量并行 + 顶层共享 context（同模型 "m" 直接一次并发 12 项，
        // 证明 subagent 层与 NativeAgentLoop 均已无默认 4 / 8 并发与批跑上限）。
        var batchBarrier = new BarrierClient(expected: 12);
        await using var batchRuntime = new SubagentRuntime(
            batchBarrier, new ProductionToolDispatcher(root), "m", root, root);
        var twelveTasks = string.Join(",", Enumerable.Range(1, 12).Select(i =>
            $$"""{ "description": "项{{i}}", "prompt": "任务 {{i}}" }"""));
        var batchRes = await batchRuntime.DispatchAsync(new PureToolCall("b1", "subagent",
            $$"""
            {
              "context": "共享背景：接口位于 src/Api.cs",
              "tasks": [{{twelveTasks}}]
            }
            """)).WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(batchRes.Success && batchBarrier.OverlapObserved &&
                     batchRes.Content.Contains("12/12 成功") &&
                     batchBarrier.SeenPrompts.All(p => p.Contains("src/Api.cs")),
            "batch tasks[] runs 12 same-model tasks concurrently by default (no 4/8 subagent or model pool cap)");

        // 3c) 默认无嵌套深度上限：depth 0 -> 1 -> 2 -> 3（3 层嵌套，超过原 MaxDepth=2）顺利通过。
        await using var deepRuntime = new SubagentRuntime(
            new ScriptedConcurrencyClient(), new ProductionToolDispatcher(root), "m", root, root);
        var deepRes = await deepRuntime.DispatchAsync(new PureToolCall("d0", "subagent",
            """{"tools":["read_file","subagent"],"prompt":"deep-nest:3"}"""))
            .WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(deepRes.Success && deepRes.Content.Contains("depth-done:0"),
            "default policy allows nesting beyond old MaxDepth=2 limit");

        // 3b) 用户策略收紧 MaxBatchSize 时依然精确拦截并在 Schema 体现 maxItems。
        await using var cappedBatchRuntime = new SubagentRuntime(
            new NoNetwork(), new ProductionToolDispatcher(root), "m", root, root,
            policyProvider: () => SubagentPolicy.Default with { MaxBatchSize = 2 });
        var overBatch = await cappedBatchRuntime.DispatchAsync(new PureToolCall("b2", "subagent",
            """{"tasks":[{"prompt":"1"},{"prompt":"2"},{"prompt":"3"}]}"""));
        checks.Check(!overBatch.Success && overBatch.Content.Contains("超过当前策略上限") &&
                     cappedBatchRuntime.ToolDefinition.ParametersJsonSchema.Contains("\"maxItems\": 2"),
            "user-tightened MaxBatchSize enforces cap and emits maxItems in schema");

        // 4) MaxConcurrency=1 且嵌套派发：父子代理让出槽位，不死锁。
        var nestedClient = new ScriptedConcurrencyClient();
        await using var tightRuntime = new SubagentRuntime(
            nestedClient, new ProductionToolDispatcher(root), "m", root, root,
            policyProvider: () => SubagentPolicy.Default with { MaxConcurrency = 1, MaxDepth = 2 });
        var tightRes = await tightRuntime.DispatchAsync(new PureToolCall("n1", "subagent",
            """{"name":"lead","tools":["read_file","subagent"],"prompt":"nest-test"}"""))
            .WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(tightRes.Success && tightRes.Content.Contains("lead finished"),
            "nested subagent yields parent concurrency slot and never deadlocks even with MaxConcurrency=1");
    }

    private static async Task TestSubagentConcurrencyIdentityAsync(Checks checks, string root)
    {
        var testDir = Path.Combine(root, "subagent-concurrency");
        Directory.CreateDirectory(testDir);
        var agentDir = Path.Combine(testDir, ".fumo", "agents");
        Directory.CreateDirectory(agentDir);
        await File.WriteAllTextAsync(Path.Combine(agentDir, "explore.md"),
            "---\nname: explore\ndescription: 探索\ntools: read_file\nworkspace: shared_ro\n---\n只读。");
        await File.WriteAllTextAsync(Path.Combine(agentDir, "writer.md"),
            "---\nname: writer\ndescription: 写入\ntools:\n  - write_file\n  - read_file\nworkspace: worktree\n---\n写入。");
        await File.WriteAllTextAsync(Path.Combine(agentDir, "lead.md"),
            "---\nname: lead\ndescription: 嵌套领导\ntools: subagent\nworkspace: shared_ro\n---\n组织。");

        var agents = AgentRegistry.Discover(testDir, testDir);
        var client = new ScriptedConcurrencyClient();
        var dispatcher = new ProductionToolDispatcher(testDir);
        using var runner = new SubagentRunner(agents, client, dispatcher, "m", testDir, projectRoot: testDir, userHome: testDir);

        var progressEvents = new ConcurrentBag<SubagentProgress>();
        runner.Progress = progressEvents.Add;

        var results = await Task.WhenAll(
            runner.RunAsync(new SubagentTaskSpec("任务 alpha", Agent: "explore"), CancellationToken.None),
            runner.RunAsync(new SubagentTaskSpec("任务 beta", Agent: "explore"), CancellationToken.None),
            runner.RunAsync(new SubagentTaskSpec("任务 gamma", Agent: "explore"), CancellationToken.None));

        checks.Check(results.All(r => r.Success), "并发 read 子代理全部执行成功");
        var jobIds = results.Select(r => r.JobId).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToArray();
        checks.Check(jobIds.Length == 3, "并发子代理各自获得唯一独立的 JobId");
        for (var i = 0; i < results.Length; i++)
        {
            var id = results[i].JobId!;
            var runEvents = progressEvents.Where(e => e.JobId == id).ToList();
            checks.Check(runEvents.Any(e => e.Kind == "started") && runEvents.Any(e => e.Kind == "completed"),
                $"并发任务 {i} 上报 started 与 completed 且携带独立 JobId");
        }

        // 嵌套子代理：ParentJobId 透传到 SubagentProgress；shared_ro 嵌套不能提权为 shared_rw。
        var leadResult = await runner.RunAsync(new SubagentTaskSpec("nest-test", Agent: "lead"), CancellationToken.None);
        checks.Check(leadResult.Success, "嵌套 lead 代理执行成功");
        var childEvents = progressEvents.Where(e => e.ParentJobId == leadResult.JobId).ToList();
        checks.Check(childEvents.Count > 0 && childEvents.All(e => e.JobId != leadResult.JobId),
            "嵌套子代理进度事件携带真实 ParentJobId 且拥有独立 JobId");
        var escalateResult = await runner.RunAsync(new SubagentTaskSpec("escalate-test", Agent: "lead"), CancellationToken.None);
        checks.Check(escalateResult.Success &&
                     escalateResult.ToolTrace?.Any(t => t.Tool == "subagent" && !t.Success) == true &&
                     escalateResult.Content.Contains("denied"),
            "shared_ro 子代理嵌套调用不能提权到 shared_rw");

        // 并发 worktree 子代理补丁文件隔离，且 Dispose 后会话临时目录自动清理。
        var gitRepo = Path.Combine(testDir, "git-repo");
        Directory.CreateDirectory(gitRepo);
        if (RunGit(gitRepo, "init") && RunGit(gitRepo, "config user.email test@example.com") &&
            RunGit(gitRepo, "config user.name Test"))
        {
            await File.WriteAllTextAsync(Path.Combine(gitRepo, "base.txt"), "base");
            if (RunGit(gitRepo, "add .") && RunGit(gitRepo, "commit -m init"))
            {
                var artifactDir = Path.Combine(testDir, "session-patches");
                string patch1, patch2;
                using (var patchRunner = new SubagentRunner(agents, client, new ProductionToolDispatcher(gitRepo),
                           "m", gitRepo, artifactDirectory: artifactDir))
                {
                    var patchResults = await Task.WhenAll(
                        patchRunner.RunAsync(new SubagentTaskSpec("patch-alpha", Agent: "writer", Workspace: SubagentWorkspace.Worktree), CancellationToken.None),
                        patchRunner.RunAsync(new SubagentTaskSpec("patch-beta", Agent: "writer", Workspace: SubagentWorkspace.Worktree), CancellationToken.None));

                    checks.Check(patchResults.All(r => r.Success && r.Workspace == SubagentWorkspace.Worktree), "并发 worktree 子代理均成功");
                    checks.Check(patchResults[0].JobId != patchResults[1].JobId, "并发 worktree JobId 独立");
                    patch1 = patchResults[0].PatchPath!;
                    patch2 = patchResults[1].PatchPath!;
                    checks.Check(patch1 != patch2 && File.Exists(patch1) && File.Exists(patch2),
                        "并发补丁文件各自独立存在于会话私有目录");
                    var diff1 = await File.ReadAllTextAsync(patch1);
                    var diff2 = await File.ReadAllTextAsync(patch2);
                    checks.Check(diff1.Contains("alpha.txt") && diff2.Contains("beta.txt"),
                        "并发 worktree 补丁内容互不覆盖");
                }
                checks.Check(!Directory.Exists(artifactDir) && !File.Exists(patch1) && !File.Exists(patch2),
                    "runner Dispose 自动清理会话私有补丁目录，无 %TEMP% 泄漏");
            }
        }
    }

    private static async Task TestBackgroundAsyncAndMultiTurnFollowUpAsync(Checks checks, string root)
    {
        static string ExtractJobId(string content)
        {
            var m = Regex.Match(content, @"jobId:\s*([a-f0-9]+)");
            return m.Success ? m.Groups[1].Value : throw new InvalidOperationException("未找到 jobId: " + content);
        }

        // 1) AllowBackground=false 时 Schema 裁剪后台字段与动作，保留 send 多轮追问，并拒绝 background=true。
        await using (var noBg = new SubagentRuntime(
            new NoNetwork(), new ProductionToolDispatcher(root), "m", root, root,
            policyProvider: () => SubagentPolicy.Default with { AllowBackground = false }))
        {
            var schema = noBg.ToolDefinition.ParametersJsonSchema;
            checks.Check(!schema.Contains("\"background\"") && !schema.Contains("\"wait\"") && schema.Contains("\"send\""),
                "AllowBackground=false strips background/wait fields while retaining send follow-up");
            var denied = await noBg.DispatchAsync(new PureToolCall("bg-deny", "subagent",
                """{"prompt":"hello","background":true}"""));
            checks.Check(!denied.Success && denied.Content.Contains("禁止后台异步"),
                "AllowBackground=false rejects background=true");
        }

        // 2) 同步完成后多轮追问（send）：完整保留首轮 System+User+Assistant 前缀，并更新 read_result。
        var historyClient = new FollowUpRecordingClient();
        await using (var syncRt = new SubagentRuntime(historyClient, new ProductionToolDispatcher(root), "m", root, root))
        {
            var t1 = await syncRt.DispatchAsync(new PureToolCall("s1", "subagent",
                """{"agent":"explore","prompt":"第一轮问题：ALPHA"}"""));
            checks.Check(t1.Success && t1.Content.Contains("reply-1"), "sync turn 1 succeeds");
            var jobId = ExtractJobId(t1.Content);

            var t2 = await syncRt.DispatchAsync(new PureToolCall("s2", "subagent",
                $$"""{"action":"send","jobId":"{{jobId}}","prompt":"第二轮追问：BETA"}"""));
            checks.Check(t2.Success && t2.Content.Contains("turn: 2") && t2.Content.Contains("reply-2"),
                "send follow-up on completed sync subagent runs turn 2");
            checks.Check(historyClient.Requests.Count == 2 &&
                         historyClient.Requests[1].Messages.Count == 4 &&
                         historyClient.Requests[1].Messages[0].Content == historyClient.Requests[0].Messages[0].Content &&
                         historyClient.Requests[1].Messages[1].Content.Contains("ALPHA") &&
                         historyClient.Requests[1].Messages[2].Content == "reply-1" &&
                         historyClient.Requests[1].Messages[3].Content.Contains("BETA"),
                "send follow-up preserves exact prior System/User/Assistant prefix for cache reuse");

            var page = await syncRt.DispatchAsync(new PureToolCall("r2", "subagent",
                $$"""{"action":"read_result","jobId":"{{jobId}}","section":"report"}"""));
            checks.Check(page.Success && page.Content.Contains("reply-2"),
                "read_result reflects latest turn after send follow-up");

            // 作用域隔离：嵌套子代理不能向父级兄弟线程 send。
            var isoClient = new ScopeProbeClient(jobId);
            await using var isoRt = new SubagentRuntime(isoClient, new ProductionToolDispatcher(root), "m", root, root);
            var parentJob = ExtractJobId((await isoRt.DispatchAsync(new PureToolCall("p0", "subagent",
                """{"prompt":"seed-parent"}"""))).Content);
            isoClient.TargetJobId = parentJob;
            var childAttempt = await isoRt.DispatchAsync(new PureToolCall("c0", "subagent",
                """{"tools":["read_file","subagent"],"prompt":"probe-scope"}"""));
            checks.Check(childAttempt.Success && childAttempt.Content.Contains("blocked"),
                "nested child subagent cannot send to parent-owned sibling thread");
        }

        // 3) background=true + status + wait(不重复发通知) + stop + send 恢复。
        var gate1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = new ConcurrentBag<NativeSubagentNotification>();
        var gatedClient = new GatedAsyncClient(gate1Started, gate1Release);
        await using (var bgRt = new SubagentRuntime(gatedClient, new ProductionToolDispatcher(root), "m", root, root))
        {
            bgRt.OnBackgroundCompleted = notifications.Add;
            var launched = await bgRt.DispatchAsync(new PureToolCall("bg1", "subagent",
                """{"description":"长任务","prompt":"gate-wait","background":true}"""));
            checks.Check(launched.Success && launched.Content.Contains("status: running"),
                "background=true returns immediately with running jobId");
            var jobId = ExtractJobId(launched.Content);
            await gate1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var status = await bgRt.DispatchAsync(new PureToolCall("st1", "subagent",
                $$"""{"action":"status","jobId":"{{jobId}}"}"""));
            checks.Check(status.Success && status.Content.Contains("running"), "status reports running background job");

            // 运行中 send 投递插队纠偏消息（在首轮模型完成后自动续跑消费，绝不丢失）。
            var steerRes = await bgRt.DispatchAsync(new PureToolCall("str1", "subagent",
                $$"""{"action":"send","jobId":"{{jobId}}","prompt":"mid-run-steer"}"""));
            checks.Check(steerRes.Success && steerRes.Content.Contains("纠偏消息"),
                "send to running background subagent queues steering message immediately");

            var waitTask = bgRt.DispatchAsync(new PureToolCall("w1", "subagent",
                $$"""{"action":"wait","jobId":"{{jobId}}"}"""));
            await Task.Delay(50);
            gate1Release.TrySetResult();
            var waited = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(waited.Success && waited.Content.Contains("steered:mid-run-steer"),
                "late steering message is drained cleanly and wait returns final card");
            checks.Check(notifications.IsEmpty,
                "active wait suppresses duplicate OnBackgroundCompleted wakeup notification");

            // stop 取消运行中后台任务，不发唤醒通知，且保留历史可后续 send 恢复。
            var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gatedClient.ResetGate(stopStarted, stopHold);
            var launched2 = await bgRt.DispatchAsync(new PureToolCall("bg2", "subagent",
                """{"prompt":"gate-stop","background":true}"""));
            var jobId2 = ExtractJobId(launched2.Content);
            await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopped = await bgRt.DispatchAsync(new PureToolCall("sp1", "subagent",
                $$"""{"action":"stop","jobId":"{{jobId2}}"}""")).WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(stopped.Success && stopped.Content.Contains(jobId2),
                "stop cancels running background subagent cleanly");
            checks.Check(notifications.IsEmpty, "stopped background subagent does not trigger wakeup notification");

            // 后台批跑 tasks[] 无人 wait 时触发 OnBackgroundCompleted 通知。
            var batchNotified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifiedCount = 0;
            bgRt.OnBackgroundCompleted = n =>
            {
                notifications.Add(n);
                if (Interlocked.Increment(ref notifiedCount) >= 2) batchNotified.TrySetResult();
            };
            var bgBatch = await bgRt.DispatchAsync(new PureToolCall("bgb", "subagent",
                """{"background":true,"context":"shared","tasks":[{"prompt":"fast-1"},{"prompt":"fast-2"}]}"""));
            checks.Check(bgBatch.Success && bgBatch.Content.Contains("已后台异步启动 2 个子代理"),
                "background=true supports batch tasks[]");
            await batchNotified.Task.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(notifiedCount == 2, "unawaited background tasks emit OnBackgroundCompleted notifications");
        }

        // 4) 端到端 NativeCSharpChatSession 空闲自动唤醒 + LastUserPrompt 排除内部通知。
        var dataRoot = Path.Combine(root, "wakeup-data");
        var projRoot = Path.Combine(root, "wakeup-proj");
        Directory.CreateDirectory(projRoot);
        var settings = new AppSettingsStore(new AppDataLayout(dataRoot));
        var bgGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wakeupSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnSettledCount = 0;
        var turn1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionModel = new AutoWakeupSessionModel(bgGate, wakeupSeen);

        await using (var session = (NativeCSharpChatSession)NativeSessionFactory.Create(
            settings, "wakeup-sess", projRoot,
            skills: SkillRegistry.DiscoverLive(projRoot, dataRoot),
            mcp: McpManager.Create([]),
            host: new("chat", projRoot)))
        {
            await session.ReplaceModelClientAsync(sessionModel, "offline-m", null, false);
            session.Event += (_, e) =>
            {
                if (e is SessionEvent.TurnSettled)
                {
                    var n = Interlocked.Increment(ref turnSettledCount);
                    if (n == 1) turn1Done.TrySetResult();
                    if (n == 2) turn2Done.TrySetResult();
                }
            };
            await session.SendAsync("真实用户请求：启动后台探索");
            await turn1Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(session.Activity == SessionActivity.Idle, "parent turn 1 settles idle while background subagent runs");

            // 放行后台子代理，验证空闲父会话自动唤醒到第 2 轮。
            bgGate.TrySetResult();
            var wokenMsg = await wakeupSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await turn2Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            checks.Check(wokenMsg.Contains("<subagent_notification") && wokenMsg.Contains("bg-finding-42"),
                "idle NativeCSharpChatSession auto-wakes with <subagent_notification> when background subagent finishes");
            checks.Check(session.LastUserPrompt == "真实用户请求：启动后台探索",
                "LastUserPrompt excludes internal <subagent_notification> wakeup messages");
        }

        // 5) worktree 子代理多轮 send 续聊：自动从 baseHead 还原上一轮补丁并产出累计补丁。
        var wtRepo = Path.Combine(root, "wt-followup-repo");
        Directory.CreateDirectory(wtRepo);
        if (RunGit(wtRepo, "init") && RunGit(wtRepo, "config user.email test@example.com") &&
            RunGit(wtRepo, "config user.name Test"))
        {
            await File.WriteAllTextAsync(Path.Combine(wtRepo, "base.txt"), "base");
            if (RunGit(wtRepo, "add .") && RunGit(wtRepo, "commit -m init"))
            {
                var wtClient = new WorktreeFollowUpClient();
                await using var wtRt = new SubagentRuntime(
                    wtClient, new ProductionToolDispatcher(wtRepo), "m", wtRepo, wtRepo);
                var r1 = await wtRt.DispatchAsync(new PureToolCall("wt1", "subagent",
                    """{"agent":"general","workspace":"worktree","prompt":"wt-step-1"}"""));
                checks.Check(r1.Success && r1.Content.Contains("first.txt"), "worktree turn 1 creates first.txt patch");
                var wtJobId = ExtractJobId(r1.Content);

                var r2 = await wtRt.DispatchAsync(new PureToolCall("wt2", "subagent",
                    $$"""{"action":"send","jobId":"{{wtJobId}}","prompt":"wt-step-2"}"""));
                checks.Check(r2.Success && r2.Content.Contains("turn: 2") &&
                             wtClient.SawFirstFileInTurn2 &&
                             r2.Content.Contains("first.txt") && r2.Content.Contains("second.txt"),
                    "worktree send follow-up restores prior patch and emits cumulative diff");
            }
        }
    }

    private sealed class FollowUpRecordingClient : IPureModelClient
    {
        public List<PureModelRequest> Requests { get; } = [];
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(new PureModelRequest(request.Messages.ToArray(), request.ToolNames.ToArray(), request.ModelId));
            return Task.FromResult(PureModelResponse.FromText($"reply-{Requests.Count}"));
        }
    }

    private sealed class ScopeProbeClient(string initialTarget) : IPureModelClient
    {
        public string TargetJobId { get; set; } = initialTarget;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var last = request.Messages[^1];
            var first = request.Messages.FirstOrDefault(m => m.Role == PureAgentRole.User)?.Content ?? "";
            if (first.Contains("probe-scope"))
            {
                if (last.Role == PureAgentRole.Tool)
                    return Task.FromResult(PureModelResponse.FromText(last.Content.Contains("未找到") ? "blocked" : "leaked:" + last.Content));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("sp", "subagent",
                    $$"""{"action":"send","jobId":"{{TargetJobId}}","prompt":"hijack"}""")]));
            }
            return Task.FromResult(PureModelResponse.FromText("parent-ok"));
        }
    }

    private sealed class GatedAsyncClient(TaskCompletionSource started, TaskCompletionSource release) : IPureModelClient
    {
        private TaskCompletionSource _started = started;
        private TaskCompletionSource _release = release;
        public void ResetGate(TaskCompletionSource s, TaskCompletionSource r) { _started = s; _release = r; }

        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var lastUser = request.Messages.Last(m => m.Role == PureAgentRole.User).Content;
            if (lastUser.Contains("mid-run-steer"))
                return PureModelResponse.FromText("steered:mid-run-steer");
            if (lastUser.Contains("gate-wait") || lastUser.Contains("gate-stop"))
            {
                _started.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return PureModelResponse.FromText("gate-done");
            }
            return PureModelResponse.FromText("fast-ok:" + lastUser);
        }
    }

    private sealed class AutoWakeupSessionModel(TaskCompletionSource bgGate, TaskCompletionSource<string> wakeupSeen) : IPureModelClient
    {
        private int _parentCalls;
        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var last = request.Messages[^1];
            var sys = request.Messages.FirstOrDefault(m => m.Role == PureAgentRole.System)?.Content ?? "";
            if (sys.Contains("只读探索子代理"))
            {
                await bgGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return PureModelResponse.FromText("bg-finding-42");
            }
            var n = Interlocked.Increment(ref _parentCalls);
            if (n == 1)
            {
                return PureModelResponse.FromToolCalls([new PureToolCall("bg-call", "subagent",
                    """{"agent":"explore","prompt":"find-42","background":true}""")]);
            }
            if (n == 2 && last.Role == PureAgentRole.Tool)
                return PureModelResponse.FromText("已派发后台探索，先结束本轮。");
            var lastUser = request.Messages.Last(m => m.Role == PureAgentRole.User).Content;
            wakeupSeen.TrySetResult(lastUser);
            return PureModelResponse.FromText("已收到后台通知并整合。");
        }
    }

    private sealed class WorktreeFollowUpClient : IPureModelClient
    {
        public bool SawFirstFileInTurn2 { get; private set; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var last = request.Messages[^1];
            if (request.Messages.Any(m => m.Role == PureAgentRole.User && m.Content.Contains("wt-step-2")))
            {
                if (last.Role == PureAgentRole.Tool && last.Content.Contains("from-turn-1"))
                {
                    SawFirstFileInTurn2 = true;
                    return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("w2", "write_file",
                        """{"path":"second.txt","content":"from-turn-2"}""")]));
                }
                if (last.Role == PureAgentRole.Tool)
                    return Task.FromResult(PureModelResponse.FromText("turn-2-done"));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("r1", "read_file",
                    """{"path":"first.txt"}""")]));
            }
            if (last.Role == PureAgentRole.Tool)
                return Task.FromResult(PureModelResponse.FromText("turn-1-done"));
            return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("w1", "write_file",
                """{"path":"first.txt","content":"from-turn-1"}""")]));
        }
    }

    private static bool RunGit(string workingDirectory, string arguments)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = System.Diagnostics.Process.Start(psi)!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    private sealed class BarrierClient(int expected) : IPureModelClient
    {
        private int _entered;
        private readonly TaskCompletionSource _allEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool OverlapObserved { get; private set; }
        public ConcurrentBag<string> SeenPrompts { get; } = [];

        public async Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            var user = request.Messages.Last(m => m.Role == PureAgentRole.User).Content;
            SeenPrompts.Add(user);
            if (Interlocked.Increment(ref _entered) >= expected)
            {
                OverlapObserved = true;
                _allEntered.TrySetResult();
            }
            await _allEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            return PureModelResponse.FromText("ok:" + user);
        }
    }

    private sealed class ScriptedConcurrencyClient : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var last = request.Messages[^1];
            var firstUser = request.Messages.FirstOrDefault(m => m.Role == PureAgentRole.User)?.Content ?? "";
            if (firstUser.Contains("patch-alpha"))
            {
                if (last.Role == PureAgentRole.Tool) return Task.FromResult(PureModelResponse.FromText("alpha patched"));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("p1", "write_file", "{\"path\":\"alpha.txt\",\"content\":\"content alpha\"}")]));
            }
            if (firstUser.Contains("patch-beta"))
            {
                if (last.Role == PureAgentRole.Tool) return Task.FromResult(PureModelResponse.FromText("beta patched"));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("p2", "write_file", "{\"path\":\"beta.txt\",\"content\":\"content beta\"}")]));
            }
            if (firstUser.Contains("deep-nest:"))
            {
                var idx = firstUser.IndexOf("deep-nest:", StringComparison.Ordinal) + "deep-nest:".Length;
                var rem = int.Parse(new string(firstUser[idx..].TakeWhile(char.IsDigit).ToArray()));
                if (rem <= 0) return Task.FromResult(PureModelResponse.FromText("depth-done:0"));
                if (last.Role == PureAgentRole.Tool) return Task.FromResult(PureModelResponse.FromText(last.Content));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall($"dn{rem}", "subagent",
                    $$"""{"tools":["read_file","subagent"],"prompt":"deep-nest:{{rem - 1}}"}""")]));
            }
            if (firstUser.Contains("nest-test"))
            {
                if (last.Role == PureAgentRole.Tool) return Task.FromResult(PureModelResponse.FromText("lead finished"));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("n1", "subagent", "{\"agent\":\"explore\",\"prompt\":\"nested-read\"}")]));
            }
            if (firstUser.Contains("escalate-test"))
            {
                if (last.Role == PureAgentRole.Tool)
                    return Task.FromResult(PureModelResponse.FromText(last.Content.Contains("不允许") ? "denied" : "unexpected-allow:" + last.Content));
                return Task.FromResult(PureModelResponse.FromToolCalls([new PureToolCall("e1", "subagent", "{\"workspace\":\"shared_rw\",\"prompt\":\"try-write\"}")]));
            }
            return Task.FromResult(PureModelResponse.FromText("完成：" + (last.Content ?? "ok")));
        }
    }

    private sealed class NoNetwork : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Model/API access prohibited");
    }
}
