using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.App.Integration;
using Fufucode.App.Streaming;
using Fufucode.AutoDev.Graph;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.BrowserRelay;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;
using Fufucode.Daemon;
using Fufucode.Daemon.Tests;

var passed = 0;
var failed = 0;
var filter = args.FirstOrDefault();
var timeout = TimeSpan.FromSeconds(60);

async Task Case(string name, Func<Task> body)
{
    if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
    var clock = Stopwatch.StartNew();
    try
    {
        await body().WaitAsync(timeout);
        passed++;
        Console.WriteLine($"[PASS] {name} ({clock.ElapsedMilliseconds} ms)");
    }
    catch (Exception e)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {e}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("断言失败：" + message);
}

await Case("protocol: every SessionEvent and MessageBlock round-trips", () =>
{
    var tool = new ToolCallBlock("t1", "read_file", """{"path":"a.txt"}""", ToolCallStatus.Completed, "ok", "content", false, 12);
    var message = new ChatMessage("m1", MessageRole.Assistant, "model-x",
        [new TextBlock("answer"), new ThinkingBlock("reasoning"), tool],
        new UsageInfo { InputTokens = 3, OutputTokens = 4, CacheReadTokens = 5, TotalCost = 0.25m }, true);
    SessionEvent[] samples =
    [
        new SessionEvent.MessageStarted("m1", MessageRole.Assistant, "model-x", 3),
        new SessionEvent.BlockStarted("m1", 2, MessageBlockKind.ToolCall, "t1", "read_file"),
        new SessionEvent.TextAppended("m1", 0, "ans"),
        new SessionEvent.ThinkingAppended("m1", 1, "rea"),
        new SessionEvent.ToolCallAppended("m1", 2, "t1", """{"pa"""),
        new SessionEvent.BlockFinished("m1", 2, tool),
        new SessionEvent.ToolCallStatusChanged("m1", 2, "t1", ToolCallStatus.Running, "reading", 7),
        new SessionEvent.MessageFinished("m1", message, message.CumulativeUsage),
        new SessionEvent.TurnSettled(SessionOutcome.Completed, "done"),
        new SessionEvent.SessionError(SessionErrorKind.ModelFailed, "boom", "req-1"),
        new SessionEvent.ActivityChanged(SessionActivity.Running),
        new SessionEvent.ConnectionChanged(SessionConnection.Connected),
        new SessionEvent.QueueChanged(2, ["a", "b"]) { Steering = [true, false] },
        new SessionEvent.QueueCleared(["a"]),
        new SessionEvent.SubagentUpdated("job-1", "explore", "progress", "half", "job-0"),
    ];
    var declared = typeof(SessionEvent).GetNestedTypes(BindingFlags.Public).Count(t => t.IsSubclassOf(typeof(SessionEvent)));
    Assert(samples.Select(s => s.GetType()).Distinct().Count() == declared, $"样例覆盖全部 {declared} 种事件");
    foreach (var sample in samples)
    {
        var first = JsonSerializer.Serialize<SessionEvent>(sample, HostProtocol.Json);
        var back = JsonSerializer.Deserialize<SessionEvent>(first, HostProtocol.Json)!;
        Assert(back.GetType() == sample.GetType(), $"{sample.GetType().Name} 类型保持");
        Assert(JsonSerializer.Serialize(back, HostProtocol.Json) == first, $"{sample.GetType().Name} 往返一致");
    }
    var entry = new TimelineEntry { Id = "m1", Kind = TimelineEntryKind.AssistantMessage, Message = message };
    var entryJson = JsonSerializer.Serialize(entry, HostProtocol.Json);
    var entryBack = JsonSerializer.Deserialize<TimelineEntry>(entryJson, HostProtocol.Json)!;
    Assert(entryBack.Message!.Blocks[2] is ToolCallBlock { DurationMs: 12 }, "时间线条目里的工具块保持类型与字段");
    return Task.CompletedTask;
});

await Case("endpoint: one host per data root, endpoint removed on exit", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var endpoint = HostEndpointFile.Read(fixture.Layout);
    Assert(endpoint is not null && endpoint.Pid == Environment.ProcessId && endpoint.Port == fixture.Runtime.Port, "端点指向本宿主");
    var second = false;
    try { await HostRuntime.StartAsync(new(fixture.Layout) { ExtensionRoots = [] }); }
    catch (HostAlreadyRunningException) { second = true; }
    Assert(second, "同一数据根第二个宿主被拒绝");
    await fixture.StopAsync();
    Assert(HostEndpointFile.Read(fixture.Layout) is null, "退出后端点文件消失");
    using var relock = HostInstanceLock.TryAcquire(fixture.Layout);
    Assert(relock is not null, "退出后锁可重新获取");
});

await Case("handshake: wrong token, browser origin and protocol mismatch are refused", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var endpoint = HostEndpointFile.Read(fixture.Layout)!;
    var uri = new Uri($"ws://127.0.0.1:{endpoint.Port}{HostProtocol.Path}");

    async Task<bool> RefusedAsync(Action<ClientWebSocketOptions> configure)
    {
        using var socket = new ClientWebSocket();
        configure(socket.Options);
        try { await socket.ConnectAsync(uri, CancellationToken.None); return false; }
        catch (WebSocketException) { return true; }
    }

    Assert(await RefusedAsync(o => o.SetRequestHeader("Authorization", "Bearer wrong")), "错误令牌被拒");
    Assert(await RefusedAsync(o =>
    {
        o.SetRequestHeader("Authorization", "Bearer " + endpoint.Token);
        o.SetRequestHeader("Origin", "https://example.invalid");
    }), "带 Origin 的浏览器页面被拒");

    using var raw = new ClientWebSocket();
    raw.Options.SetRequestHeader("Authorization", "Bearer " + endpoint.Token);
    await raw.ConnectAsync(uri, CancellationToken.None);
    var hello = JsonSerializer.SerializeToUtf8Bytes(new HostRequest(1, HostProtocol.Ops.Hello,
        HostProtocol.ToElement(new HostHello(HostProtocol.Version + 1, "old"))), HostProtocol.Json);
    await raw.SendAsync(hello, WebSocketMessageType.Text, true, CancellationToken.None);
    var buffer = new byte[64 * 1024];
    var received = await raw.ReceiveAsync(buffer, CancellationToken.None);
    var reply = JsonSerializer.Deserialize<HostMessage>(buffer.AsSpan(0, received.Count), HostProtocol.Json)!;
    Assert(reply.Ok == false && reply.Error!.Contains("协议版本", StringComparison.Ordinal), "协议不一致的 hello 被拒");
    var closing = await raw.ReceiveAsync(buffer, CancellationToken.None);
    Assert(closing.MessageType == WebSocketMessageType.Close, "随后连接被关闭");
});

await Case("two clients see the same frame sequence for one turn", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    await using var b = await fixture.ConnectAsync("window-b");
    var info = await fixture.CreateSessionAsync(a);
    var subA = await Subscribe(a, info.Id);
    var subB = await Subscribe(b, info.Id);
    Assert(subA.Snapshot is not null && subB.Snapshot is not null && subA.Epoch == subB.Epoch, "首次订阅给快照");

    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "hi"));
    var framesA = await ReadUntilSettledAsync(a, info.Id);
    var framesB = await ReadUntilSettledAsync(b, info.Id);
    await WaitIdleAsync(a, info.Id);
    await Task.Delay(200);
    framesA.AddRange(Drain(a, info.Id));
    framesB.AddRange(Drain(b, info.Id));

    AssertContiguous(framesA, subA.Seq + 1, "A");
    AssertContiguous(framesB, subB.Seq + 1, "B");
    Assert(framesA.Count == framesB.Count, $"两端帧数一致（{framesA.Count} / {framesB.Count}）");
    for (var i = 0; i < framesA.Count; i++)
        Assert(framesA[i].Seq == framesB[i].Seq && framesA[i].Payload.GetRawText() == framesB[i].Payload.GetRawText(),
            $"第 {i} 帧两端相同");
    Assert(framesA.Count(f => Kind(f) == nameof(SessionEvent.TextAppended)) >= 3, "流式增量逐段到达");
    Assert(AssistantText(framesA) == "Hello world", "最终助手消息完整");
    var sent = framesA.Single(f => f.Type == HostProtocol.Frames.Sent);
    Assert(HostProtocol.Read<HostSent>(sent.Payload) is { Client: "window-a", Text: "hi" }, "sent 帧标出发送端");
});

await Case("session keeps running after every client leaves; reconnect replays the gap", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Model.Hold = hold.Task;
    string sessionId;
    string epoch;
    long lastSeen;
    await using (var a = await fixture.ConnectAsync("terminal-1"))
    {
        var info = await fixture.CreateSessionAsync(a);
        sessionId = info.Id;
        var sub = await Subscribe(a, info.Id);
        epoch = sub.Epoch;
        await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "long job"));
        var seen = await ReadUntilAsync(a, info.Id, f => Kind(f) == nameof(SessionEvent.TextAppended));
        lastSeen = seen[^1].Seq;
    }
    // 回合仍卡在模型流中途，此时没有任何客户端。
    hold.SetResult();
    await using var observer = await fixture.ConnectAsync("observer");
    await WaitIdleAsync(observer, sessionId);
    var live = (await observer.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null)).Sessions;
    Assert(live.Any(s => s.Id == sessionId), "无人订阅时宿主仍持有会话");

    await using var again = await fixture.ConnectAsync("terminal-1");
    var resumed = await Subscribe(again, sessionId, epoch, lastSeen);
    Assert(resumed.Snapshot is null && resumed.Replayed == resumed.Seq - lastSeen, "同一装载按序号补发而不是给快照");
    var replay = new List<HostFrame>();
    for (var i = 0; i < resumed.Replayed; i++) replay.Add(await again.Frames.ReadAsync());
    AssertContiguous(replay, lastSeen + 1, "补发");
    Assert(replay[^1].Seq == resumed.Seq, "补发到订阅时的最新序号");
    var settled = replay.Where(f => Kind(f) == nameof(SessionEvent.TurnSettled))
        .Select(f => HostProtocol.Read<SessionEvent>(f.Payload)).OfType<SessionEvent.TurnSettled>().SingleOrDefault();
    Assert(settled is { Outcome: SessionOutcome.Completed }, $"断开期间回合正常完成而不是被发送端断开打断（{settled?.Outcome}）");
    Assert(AssistantText(replay) == "Hello world",
        $"断开期间完成的助手消息完整（实为「{AssistantText(replay)}」；帧：{string.Join(",", replay.Select(f => Kind(f) ?? f.Type))}）");
});

await Case("stale epoch gets a snapshot with the full timeline", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("a");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "first question"));
    await ReadUntilSettledAsync(a, info.Id);
    await WaitIdleAsync(a, info.Id);

    await using var b = await fixture.ConnectAsync("b");
    var sub = await Subscribe(b, info.Id, "not-this-epoch", 3);
    Assert(sub.Snapshot is not null, "epoch 不符给快照");
    AssertTimeline(sub.Snapshot!, "first question", "Hello world");
    Assert(sub.Snapshot!.State.Activity == SessionActivity.Idle, "快照状态与序号一致");
});

await Case("host restart restores the session from disk", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    string sessionId;
    string oldEpoch;
    long oldSeq;
    await using (var a = await fixture.ConnectAsync("a"))
    {
        var info = await fixture.CreateSessionAsync(a);
        sessionId = info.Id;
        var sub = await Subscribe(a, info.Id);
        oldEpoch = sub.Epoch;
        await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "remember me"));
        oldSeq = (await ReadUntilSettledAsync(a, info.Id))[^1].Seq;
        await WaitIdleAsync(a, info.Id);
    }
    await fixture.RestartAsync();
    await using var b = await fixture.ConnectAsync("b");
    var restored = await Subscribe(b, sessionId, oldEpoch, oldSeq);
    Assert(restored.Snapshot is not null && restored.Epoch != oldEpoch, "新宿主换了装载标识并给快照");
    AssertTimeline(restored.Snapshot!, "remember me", "Hello world");

    await b.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(sessionId, "still there?"));
    var frames = await ReadUntilSettledAsync(b, sessionId);
    AssertContiguous(frames, restored.Seq + 1, "重启后");
    Assert(AssistantText(frames) == "Hello world", "重启后的会话可以继续对话");
});

await Case("fork: points are user messages; the child is live and the native parent stays usable", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("a");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    foreach (var text in new[] { "first question", "second question" })
    {
        await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, text));
        await ReadUntilSettledAsync(a, info.Id);
        await WaitIdleAsync(a, info.Id);
    }
    var points = await a.RequestAsync<SessionForkPoint[]>(HostProtocol.Ops.ForkPoints, new HostSessionArgs(info.Id));
    Assert(points.Select(p => p.Text).SequenceEqual(["second question", "first question"]),
        $"分叉点是当前分支的用户消息、新的在前（{string.Join(" | ", points.Select(p => p.Text))}）");

    var fork = await a.RequestAsync<HostForkResult>(HostProtocol.Ops.Fork, new HostForkArgs(info.Id, points[0].EntryId));
    Assert(fork.ParentSessionId == info.Id && fork.Session.Id != info.Id && fork.ForkEntryId == points[0].EntryId, "分叉结果指向新会话");
    var live = (await a.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null)).Sessions;
    Assert(live.Any(s => s.Id == fork.Session.Id) && live.Any(s => s.Id == info.Id), "子会话由宿主持有，原生父会话仍在");
    var listed = await a.RequestAsync<HostSessionInfo[]>(HostProtocol.Ops.List, new HostListArgs());
    Assert(listed.Any(s => s.Id == fork.Session.Id), "会话列表含分叉出的会话");

    var child = await Subscribe(a, fork.Session.Id);
    AssertTimeline(child.Snapshot!, "first question", "Hello world");
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(fork.Session.Id, "child turn"));
    Assert(AssistantText(await ReadUntilSettledAsync(a, fork.Session.Id)) == "Hello world", "子会话可以继续对话");
    await WaitIdleAsync(a, fork.Session.Id);
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "parent turn"));
    Assert(AssistantText(await ReadUntilSettledAsync(a, info.Id)) == "Hello world", "父会话可以继续对话");

    var missing = false;
    try { await a.RequestAsync(HostProtocol.Ops.Fork, new HostForkArgs(info.Id, "native_" + Guid.NewGuid().ToString("N"))); }
    catch (HostRequestException) { missing = true; }
    Assert(missing, "不存在的分叉点被拒绝");
});

await Case("idle sessions unload after the grace period and load again on demand", async () =>
{
    await using var fixture = await Fixture.CreateAsync(TimeSpan.FromMilliseconds(150));
    await using var a = await fixture.ConnectAsync("a");
    var info = await fixture.CreateSessionAsync(a);
    var first = await Subscribe(a, info.Id);
    await a.RequestAsync(HostProtocol.Ops.Unsubscribe, new HostSessionArgs(info.Id));
    var unloaded = false;
    for (var i = 0; i < 100 && !unloaded; i++)
    {
        await Task.Delay(50);
        unloaded = (await a.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null)).Sessions.All(s => s.Id != info.Id);
    }
    Assert(unloaded, "闲置会话被卸载");
    var sawClosed = await ReadUntilAsync(a, info.Id, f => f.Type == HostProtocol.Frames.Closed, TimeSpan.FromMilliseconds(300))
        .ContinueWith(t => t.IsCompletedSuccessfully);
    Assert(!sawClosed, "已退订的连接收不到卸载帧");
    var second = await Subscribe(a, info.Id, first.Epoch, first.Seq);
    Assert(second.Snapshot is not null && second.Epoch != first.Epoch, "重新装载换了 epoch 并给快照");
});

await Case("shutdown waits for running work unless forced", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Model.Hold = hold.Task;
    await using var a = await fixture.ConnectAsync("a");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "busy"));
    await fixture.Model.FirstChunkSent.Task;
    var refused = false;
    try { await a.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs()); }
    catch (HostRequestException e) when (e.Error == "busy") { refused = true; }
    Assert(refused && !fixture.Runtime.StopRequested.IsCompleted, "有回合在跑时普通退出被拒");
    await a.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs(Force: true));
    await fixture.Runtime.StopRequested.WaitAsync(TimeSpan.FromSeconds(5));
    hold.SetResult();
});

await Case("create: mode, model and thinking are applied and saved before any client sees the session", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    var info = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full", Model: "main-chat-model", ThinkingLevel: "high"));
    var sub = await Subscribe(a, info.Id);
    var state = sub.Snapshot!.State;
    Assert(state.ExecutionMode == "full" && state.Model == "main-chat-model" && state.ThinkingLevel == "high",
        $"快照状态带上新建参数：{state.ExecutionMode}/{state.Model}/{state.ThinkingLevel}");
    var file = fixture.Runtime.Hub.Manager.Metadata.GetSession(info.Id).FilePath;
    Assert(file is not null && File.Exists(file), "新建会话已落盘");
    await fixture.RestartAsync();
    await using var b = await fixture.ConnectAsync("window-b");
    var restored = await Subscribe(b, info.Id);
    Assert(restored.Snapshot!.State.ExecutionMode == "full" && restored.Snapshot.State.ThinkingLevel == "high", "重启后设置仍在");
});

await Case("state: mode and thinking changes publish one state frame to every subscriber and persist", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    await using var b = await fixture.ConnectAsync("window-b");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    await Subscribe(b, info.Id);
    var models = await a.RequestAsync<IReadOnlyList<HostModel>>(HostProtocol.Ops.Models, new HostSessionArgs(info.Id));
    Assert(models.Any(m => m.Id == "main-chat-model"), "模型目录来自端点");
    var afterMode = await a.RequestAsync<HostSessionState>(HostProtocol.Ops.SetMode, new HostTextArgs(info.Id, "plan"));
    Assert(afterMode.ExecutionMode == "plan", "应答带回新状态");
    var seenByB = await ReadUntilAsync(b, info.Id, f => f.Type == HostProtocol.Frames.State &&
        HostProtocol.Read<HostSessionState>(f.Payload).ExecutionMode == "plan");
    Assert(seenByB.Count > 0, "另一个客户端收到状态帧");
    await a.RequestAsync(HostProtocol.Ops.SetThinking, new HostTextArgs(info.Id, "medium"));
    await ReadUntilAsync(b, info.Id, f => f.Type == HostProtocol.Frames.State &&
        HostProtocol.Read<HostSessionState>(f.Payload).ThinkingLevel == "medium");
    var refused = false;
    try { await a.RequestAsync(HostProtocol.Ops.SetMode, new HostTextArgs(info.Id, "yolo")); }
    catch (HostRequestException) { refused = true; }
    Assert(refused, "未知模式被拒");
    await fixture.RestartAsync();
    await using var c = await fixture.ConnectAsync("window-c");
    var restored = await Subscribe(c, info.Id);
    Assert(restored.Snapshot!.State.ExecutionMode == "plan" && restored.Snapshot.State.ThinkingLevel == "medium", "重启后仍是改后的设置");
});

await Case("workbench: rename marks user-set names; history and inspect answer from the live session", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "first question"));
    await ReadUntilSettledAsync(a, info.Id);
    await WaitIdleAsync(a, info.Id);
    var renamed = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Rename, new HostRenameArgs(info.Id, "Renamed", true));
    Assert(renamed.Name == "Renamed", "应答带回新名称");
    var presentation = SessionPresentation.Load(fixture.Runtime.Hub.Manager.Metadata, info.Id);
    Assert(presentation.NameUserSet && presentation.NameAutoAttempted, "用户命名后不再自动起名");
    await ReadUntilAsync(a, info.Id, f => f.Type == HostProtocol.Frames.State &&
        HostProtocol.Read<HostSessionState>(f.Payload).Title == "Renamed");
    var history = await a.RequestAsync<HostHistory>(HostProtocol.Ops.History, new HostSessionArgs(info.Id));
    Assert(history.Native.Any(m => m.Role == PureAgentRole.User && m.Content.Contains("first question")), "历史含用户消息");
    Assert(history.FilePath is not null && File.Exists(history.FilePath), "历史带会话文件路径");
    var inspection = await a.RequestAsync<HostInspection>(HostProtocol.Ops.Inspect, new HostSessionArgs(info.Id));
    Assert(inspection.Round is not null, "检查带回本轮上下文快照");
    var unknown = false;
    try { await a.RequestAsync(HostProtocol.Ops.Kernel, new HostKernelArgs(info.Id, "explode")); }
    catch (HostRequestException) { unknown = true; }
    Assert(unknown, "未知内核指令被拒");
});

await Case("kernel timeline: generations and workspace checkpoints are listed; restore is undoable and tells the model", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    var info = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
    await Subscribe(a, info.Id);
    var file = Path.Combine(fixture.ProjectDirectory, "timeline.txt");
    fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = file, content = "written by tool" })));
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "write the file"));
    await ReadUntilSettledAsync(a, info.Id);
    await WaitIdleAsync(a, info.Id);
    Assert(File.ReadAllText(file) == "written by tool", "工具写入落盘");

    var timeline = await a.RequestAsync<HostKernelTimeline>(HostProtocol.Ops.KernelTimeline, new HostSessionArgs(info.Id));
    Assert(timeline.CheckpointsAvailable, $"工作区检查点可用（{timeline.UnavailableReason}）");
    Assert(timeline.Generations.Count == 1 && timeline.CurrentGeneration == timeline.Generations[0].Generation, "首代");
    var before = timeline.Checkpoints.LastOrDefault(c => c.Kind == "before" && c.ToolName == "write_file");
    Assert(before is not null && timeline.Checkpoints.Any(c => c.Kind == "checkpoint" && c.ToolName == "write_file"),
        "工具写入前后的检查点带工具名");

    var restore = await a.RequestAsync<HostCheckpointRestore>(HostProtocol.Ops.RestoreCheckpoint,
        new HostRestoreCheckpointArgs(info.Id, before!.Id));
    Assert(!File.Exists(file), "还原到写入前，文件消失");
    Assert(restore.Notice.Contains("仅还原工作区文件"), "还原应答如实说明范围");
    var after = await a.RequestAsync<HostKernelTimeline>(HostProtocol.Ops.KernelTimeline, new HostSessionArgs(info.Id));
    Assert(after.Checkpoints.Any(c => c.Kind == "restore-point" && c.Id == restore.UndoCheckpointId) &&
           after.Checkpoints.Last().Kind == "restored", "还原前现场与还原都记入时间线");

    await a.RequestAsync<HostCheckpointRestore>(HostProtocol.Ops.RestoreCheckpoint,
        new HostRestoreCheckpointArgs(info.Id, restore.UndoCheckpointId));
    Assert(File.ReadAllText(file) == "written by tool", "还原到撤销点即撤销这次还原");

    var foreign = false;
    try
    {
        await a.RequestAsync(HostProtocol.Ops.RestoreCheckpoint,
            new HostRestoreCheckpointArgs(info.Id, "0123456789abcdef0123456789abcdef01234567"));
    }
    catch (HostRequestException) { foreign = true; }
    Assert(foreign, "不属于本会话的检查点被拒");

    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "what changed?"));
    await ReadUntilSettledAsync(a, info.Id);
    await WaitIdleAsync(a, info.Id);
    Assert(System.Text.RegularExpressions.Regex.Unescape(fixture.Model.Requests.ToArray()[^1]).Contains("用户已把工作区还原到检查点"),
        "下一次请求告知模型工作区已还原");

    await a.RequestAsync(HostProtocol.Ops.Kernel, new HostKernelArgs(info.Id, "reload"));
    await ReadUntilSettledAsync(a, info.Id);
    await WaitIdleAsync(a, info.Id);
    var reloaded = await a.RequestAsync<HostKernelTimeline>(HostProtocol.Ops.KernelTimeline, new HostSessionArgs(info.Id));
    Assert(reloaded.Generations.Count == 2 && reloaded.CurrentGeneration == reloaded.Generations[1].Generation &&
           reloaded.Generations[1].Reason == "reload", "换代后时间线多一代并带原因");
});

await Case("images: read_file in a host session transcodes non-native formats and downsizes oversized images", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    var info = await fixture.CreateSessionAsync(a);
    await Subscribe(a, info.Id);
    const int width = 3000, height = 10;
    var row = width * 3;
    var bmp = new byte[54 + row * height];
    "BM"u8.CopyTo(bmp);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), 24);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), row * height);
    for (var i = 54; i < bmp.Length; i += 3) { bmp[i] = 0x30; bmp[i + 1] = 0x90; bmp[i + 2] = 0xe0; }
    File.WriteAllBytes(Path.Combine(fixture.ProjectDirectory, "wide.bmp"), bmp);
    fixture.Model.ToolCalls.Enqueue(("read_file", JsonSerializer.Serialize(new { path = "wide.bmp" })));
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "look at the picture"));
    await ReadUntilSettledAsync(a, info.Id);
    var followUp = System.Text.RegularExpressions.Regex.Unescape(fixture.Model.Requests.ToArray()[^1]);
    Assert(!followUp.Contains("没有图片转码器"), "宿主注入了图片转码器");
    Assert(followUp.Contains("image/png · 2048x7 px") && followUp.Contains("已从 3000x10 缩放"),
        "BMP 转成 PNG，超宽图等比缩到 2048 并带回原始尺寸");

    var png = Convert.ToBase64String([137, 80, 78, 71, 13, 10, 26, 10]);
    var (attached, hashes) = HubSession.NormalizeImages(
        [new ChatImage(png, "image/png"), new ChatImage(Convert.ToBase64String(bmp), "image/bmp")], ["sha-png", "sha-bmp"]);
    Assert(attached[0].Data == png && hashes![0] == "sha-png", "原生格式附件原样透传并保留哈希");
    Assert(attached[1].MimeType == "image/png" && hashes![1] is null &&
           Convert.FromBase64String(attached[1].Data).AsSpan(0, 4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
        "BMP 附件在宿主转成 PNG，哈希作废");
    var broken = false;
    try { HubSession.NormalizeImages([new ChatImage(Convert.ToBase64String("not an image"u8.ToArray()), "image/tiff")], null); }
    catch (InvalidOperationException error) { broken = error.Message.Contains("无法转码"); }
    Assert(broken, "解不开的附件如实报错");
});

await Case("environment: tool commands run with the environment of the client that opened the session", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var a = await fixture.ConnectAsync("window-a");
    const string name = "FUMOHOST_ENV_PROBE";
    Assert(Environment.GetEnvironmentVariable(name) is null, "宿主进程本身没有探针变量");
    var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
    environment[name] = "probe-from-client-a";
    var info = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full", Environment: environment));
    await Subscribe(a, info.Id);
    var command = OperatingSystem.IsWindows()
        ? JsonSerializer.Serialize(new { command = $"echo %{name}%", shell = "cmd" })
        : JsonSerializer.Serialize(new { command = $"echo ${name}", shell = "sh" });
    fixture.Model.ToolCalls.Enqueue(("run_command", command));
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "run the probe"));
    await ReadUntilSettledAsync(a, info.Id);
    Assert(fixture.Model.Requests.Count >= 2, "工具结果送回了模型");
    var followUp = fixture.Model.Requests.ToArray()[^1];
    Assert(followUp.Contains("probe-from-client-a", StringComparison.Ordinal), "命令输出里是客户端环境的值");
});

await Case("approval: goes to the client that started the turn, then to anyone once it leaves", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var a = await fixture.ConnectAsync("window-a");
    await using var b = await fixture.ConnectAsync("window-b");
    var info = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "manual"));
    await Subscribe(a, info.Id);
    await Subscribe(b, info.Id);
    var command = OperatingSystem.IsWindows()
        ? JsonSerializer.Serialize(new { command = "echo approved-run", shell = "cmd" })
        : JsonSerializer.Serialize(new { command = "echo approved-run", shell = "sh" });
    fixture.Model.ToolCalls.Enqueue(("run_command", command));
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "needs approval"));
    var first = (await ReadUntilAsync(b, info.Id, f => f.Type == HostProtocol.Frames.Approval))[^1];
    var approval = HostProtocol.Read<HostApproval>(first.Payload);
    Assert(approval.Target == "window-a", $"待批项指向发起回合的客户端，实为 {approval.Target ?? "(任意)"}");
    await a.DisposeAsync();
    var reopened = HostProtocol.Read<HostApproval>(
        (await ReadUntilAsync(b, info.Id, f => f.Type == HostProtocol.Frames.Approval))[^1].Payload);
    Assert(reopened.ApprovalId == approval.ApprovalId && reopened.Target is null, "发起者离开后转为任一客户端可批");
    var decided = await b.RequestAsync<HostApprovalClosed>(HostProtocol.Ops.Approve,
        new HostApproveArgs(info.Id, approval.ApprovalId, "approve"));
    Assert(decided.Approved && decided.Accepted, "另一个客户端的批准生效");
    var rest = await ReadUntilSettledAsync(b, info.Id);
    Assert(rest.Any(f => f.Type == HostProtocol.Frames.ApprovalClosed), "全体收到关闭帧");
    Assert(fixture.Model.Requests.ToArray()[^1].Contains("approved-run", StringComparison.Ordinal), "批准后命令真的执行了");
});

await Case("remote: RemoteSession mirrors state and streams a turn in frame order", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var options = fixture.RemoteOptions("window-a");
    await using var remote = await RemoteSession.CreateAsync(options,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
    Assert(remote.State.ExecutionMode == "full" && !remote.State.Busy, "打开即有状态镜像");
    await using var watcher = await RemoteSession.OpenAsync(fixture.RemoteOptions("window-b"), remote.Id);
    await remote.SendAsync("hi");
    var seen = await ReadUpdatesUntilAsync(watcher, u => u is RemoteUpdate.Event { Value: SessionEvent.TurnSettled });
    Assert(seen.OfType<RemoteUpdate.Sent>().Single().Value.Client == options.ClientName, "另一端看到是谁发的");
    var text = seen.OfType<RemoteUpdate.Event>().Select(u => u.Value).OfType<SessionEvent.MessageFinished>()
        .Last(m => m.FinalMessage.Role == MessageRole.Assistant).FinalMessage;
    Assert(string.Concat(text.Blocks.OfType<TextBlock>().Select(b => b.Text)) == "Hello world", "另一端收到完整回复");
    await WaitStateAsync(watcher, s => !s.Busy && s.Activity == SessionActivity.Idle);
    Assert(remote.State.Activity == SessionActivity.Idle, "发送端的镜像也回到空闲");
    var history = await remote.HistoryAsync();
    Assert(history.Native.Any(m => m.Role == PureAgentRole.User && m.Content == "hi"), "历史经宿主读回");
    Assert(remote.State.Usage is { AssistantMessageCount: 1 }, $"状态带用量：{remote.State.Usage}");
    var facts = await remote.RuntimeAsync();
    Assert(facts.DeclaredTools?.Contains("read_file") == true, "运行时事实列出本轮声明的工具");
    Assert(facts.Extensions.Count == 0 && facts.ExtensionTools.Count == 0, "测试宿主不加载扩展");
    Assert(string.Equals(facts.Trust.ProjectPath, AppDataLayout.NormalizeProjectPath(fixture.ProjectDirectory),
        StringComparison.OrdinalIgnoreCase), $"信任状态针对会话项目：{facts.Trust.ProjectPath}");
    Assert(facts.LastResult == "Completed", $"上次结果：{facts.LastResult}");
});

await Case("remote: dynamic capabilities honor project trust and allow explicit scoped saves", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var project = fixture.ProjectDirectory;
    var skillFolder = Path.Combine(project, ".fumo", "skills", "project-review");
    var scriptFolder = Path.Combine(project, ".fumo", "tools");
    Directory.CreateDirectory(skillFolder);
    Directory.CreateDirectory(scriptFolder);
    await File.WriteAllTextAsync(Path.Combine(skillFolder, "SKILL.md"), "---\nname: project-review\ndescription: Review\n---\nCheck the diff.");
    var manifest = """{"name":"project_probe","description":"Probe","parameters":{"type":"object"},"language":"json","source":"{\"constant\":true}"}""";
    await File.WriteAllTextAsync(Path.Combine(scriptFolder, "project_probe.json"), manifest);
    var manager = fixture.Runtime.Hub.Manager;
    Assert(manager.GetProjectTrustStatus(project).RequiresDecision, "FUMO 技能和脚本文件触发信任确认");
    manager.SetProjectTrustDecision(project, ProjectTrustDecision.DoNotTrust);

    await using var remote = await RemoteSession.CreateAsync(fixture.RemoteOptions("window-a"),
        new HostCreateArgs(project, Trust: false, ExecutionMode: "full"));
    var denied = await remote.RuntimeAsync();
    Assert(denied.Trust.Decision == ProjectTrustDecision.DoNotTrust &&
        denied.Skills.All(skill => skill.Name != "project-review") &&
        denied.DeclaredTools?.Contains("project_probe") == false, "拒绝信任后项目技能与脚本不进入能力路由");
    Assert(denied.DynamicCapabilities?.Any(item => item is { Kind: DynamicCapabilityKind.Script, Status: "blocked" }) == true &&
        denied.DynamicCapabilities.Any(item => item is { Kind: DynamicCapabilityKind.Skill, Status: "blocked" }),
        "目录展示被信任拦截的来源");

    await remote.SetProjectTrustAsync(ProjectTrustDecision.Trust);
    var trusted = await remote.RuntimeAsync();
    Assert(trusted.Skills.Any(skill => skill.Name == "project-review") &&
        trusted.DeclaredTools?.Contains("project_probe") == true, "现有会话按更新的决定加载动态能力");

    var sessionMount = "{\"action\":\"mount\",\"tool\":" + manifest.Replace("project_probe", "session_probe", StringComparison.Ordinal) + "}";
    fixture.Model.ToolCalls.Enqueue(("script", sessionMount));
    await remote.SendAsync("mount the session probe");
    await ReadUpdatesUntilAsync(remote, update => update is RemoteUpdate.Event { Value: SessionEvent.TurnSettled });
    await WaitStateAsync(remote, state => !state.Busy);
    var mounted = await remote.RuntimeAsync();
    Assert(mounted.DynamicCapabilities?.Any(item => item is { Name: "session_probe", Scope: "session", CanSave: true }) == true,
        "会话条目提供显式保存操作");
    await remote.ManageDynamicAsync(DynamicCapabilityKind.Script, DynamicCapabilityAction.SaveProject, "session_probe", "session");
    var saved = await remote.RuntimeAsync();
    Assert(File.Exists(Path.Combine(scriptFolder, "session_probe.json")) &&
        saved.DynamicCapabilities?.Any(item => item is { Name: "session_probe", Scope: "project", Status: "shadowed" }) == true,
        "显式保存到项目受逐项目信任约束，并保留会话覆盖");
    await remote.ManageDynamicAsync(DynamicCapabilityKind.Script, DynamicCapabilityAction.Remove, "session_probe", "session");
    var removed = await remote.RuntimeAsync();
    Assert(removed.DynamicCapabilities?.Any(item => item is { Name: "session_probe", Scope: "project", Status: "active" }) == true,
        "移除会话覆盖后，落盘的项目来源接管");
    await remote.SetProjectTrustAsync(ProjectTrustDecision.DoNotTrust);
    var revoked = await remote.RuntimeAsync();
    Assert(revoked.Skills.All(skill => skill.Name != "project-review") &&
        revoked.DeclaredTools?.Contains("session_probe") == false, "撤销信任卸载现有项目来源");
});

await Case("remote: survives a host restart and resynchronises from a snapshot", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    await using var remote = await RemoteSession.CreateAsync(fixture.RemoteOptions("window-a"),
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true));
    await remote.SendAsync("before restart");
    await ReadUpdatesUntilAsync(remote, u => u is RemoteUpdate.Event { Value: SessionEvent.TurnSettled });
    await WaitStateAsync(remote, s => !s.Busy);
    await fixture.RestartAsync();
    var resync = await ReadUpdatesUntilAsync(remote, u => u is RemoteUpdate.Connection { Connected: true });
    Assert(resync.OfType<RemoteUpdate.Connection>().First() is { Connected: false }, "先报告断开");
    var snapshot = resync.OfType<RemoteUpdate.Resynced>().Single().Snapshot;
    AssertTimeline(snapshot, "before restart", "Hello world");
    Assert(remote.Snapshot == snapshot, "本地快照换成重同步的那份");
    await remote.SendAsync("after restart");
    await ReadUpdatesUntilAsync(remote, u => u is RemoteUpdate.Event { Value: SessionEvent.TurnSettled });
});

await Case("h3/h4: RemoteChatSession streams across app windows and FUI, routes approval, first answer wins", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var metadata = new DesktopMetadataStore(fixture.Layout);
    var fuiOpt = fixture.RemoteOptions("fui") with { ClientId = "t1" };
    var appWin1Opt = fixture.RemoteOptions("app") with { ClientId = "win-1" };
    var appWin2Opt = fixture.RemoteOptions("app") with { ClientId = "win-2" };

    var fui = await RemoteSession.CreateAsync(fuiOpt,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "manual"));
    await using var appWin1 = new RemoteAppSession(await RemoteSession.OpenAsync(appWin1Opt, fui.Id), metadata);
    await using var appWin2 = new RemoteAppSession(await RemoteSession.OpenAsync(appWin2Opt, fui.Id), metadata);

    var win1Texts = new List<string>();
    var win1Settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var win2Settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    appWin1.Chat.Event += (_, e) =>
    {
        if (e is SessionEvent.TextAppended t) lock (win1Texts) win1Texts.Add(t.Delta);
        if (e is SessionEvent.TurnSettled) win1Settled.TrySetResult();
    };
    appWin2.Chat.Event += (_, e) =>
    {
        if (e is SessionEvent.TurnSettled) win2Settled.TrySetResult();
    };

    // 1. FUI sends -> both App windows observe live streaming events
    await fui.SendAsync("cross-client hello");
    await Task.WhenAll(win1Settled.Task, win2Settled.Task).WaitAsync(TimeSpan.FromSeconds(15));
    await WaitStateAsync(fui, s => !s.Busy);
    lock (win1Texts) Assert(string.Concat(win1Texts).Contains("Hello", StringComparison.Ordinal), "App win-1 收到实时流式输出");
    Assert(appWin1.Chat.LastUserPrompt == "cross-client hello", "RemoteChatSession 跟踪最后一条用户消息");

    // 2. FUI starts a tool turn needing approval -> only FUI gets it; App win-1/win-2 stay quiet until FUI leaves
    var win1GotApproval = new TaskCompletionSource<ExtensionUiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
    var win2GotApproval = new TaskCompletionSource<ExtensionUiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
    var win1ClosedApproval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var win2ClosedApproval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var win1Done2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    appWin1.Chat.ExtensionUiRequestReceived += req => win1GotApproval.TrySetResult(req);
    appWin2.Chat.ExtensionUiRequestReceived += req => win2GotApproval.TrySetResult(req);
    appWin1.Chat.ExtensionUiRequestClosed += _ => win1ClosedApproval.TrySetResult();
    appWin2.Chat.ExtensionUiRequestClosed += _ => win2ClosedApproval.TrySetResult();
    appWin1.Chat.Event += (_, e) => { if (e is SessionEvent.TurnSettled) win1Done2.TrySetResult(); };

    var command = OperatingSystem.IsWindows()
        ? JsonSerializer.Serialize(new { command = "echo h4-cross-approved", shell = "cmd" })
        : JsonSerializer.Serialize(new { command = "echo h4-cross-approved", shell = "sh" });
    fixture.Model.ToolCalls.Enqueue(("run_command", command));
    await fui.SendAsync("fui-needs-app-approval");

    var fuiApproval = (await ReadUpdatesUntilAsync(fui, u => u is RemoteUpdate.Approval))
        .OfType<RemoteUpdate.Approval>().Last().Value;
    Assert(fuiApproval.Target == fui.ClientName, $"审批应只指向 FUI，实为 {fuiApproval.Target}");
    await Task.Delay(150);
    Assert(!win1GotApproval.Task.IsCompleted && !win2GotApproval.Task.IsCompleted,
        "发起端 FUI 在线时 App 窗口不得弹出审批");

    // Disconnect FUI -> both App windows receive broadcast approval
    await fui.DisposeAsync();
    var req1 = await win1GotApproval.Task.WaitAsync(TimeSpan.FromSeconds(10));
    var req2 = await win2GotApproval.Task.WaitAsync(TimeSpan.FromSeconds(10));
    Assert(req1.Method == "confirm" && req2.Method == "confirm", "App 双窗均收到转交的 confirm 审批");

    // Win-1 approves -> both windows dismiss dialog & tool runs (first answer wins)
    await appWin1.Chat.RespondToExtensionUiAsync(req1, PiExtensionUiResponse.Confirm(true));
    await Task.WhenAll(win1ClosedApproval.Task, win2ClosedApproval.Task, win1Done2.Task).WaitAsync(TimeSpan.FromSeconds(15));
    Assert(fixture.Model.Requests.ToArray()[^1].Contains("h4-cross-approved", StringComparison.Ordinal),
        "App 批准后 FUI 发起的命令真的执行了");
});

await Case("h3: session.restart unloads idle session and resyncs RemoteChatSession", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var metadata = new DesktopMetadataStore(fixture.Layout);
    await using var app = new RemoteAppSession(
        await RemoteSession.CreateAsync(fixture.RemoteOptions("app") with { ClientId = "win-r" },
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full")),
        metadata);
    var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Chat.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); };
    await app.Chat.SendAsync("before session restart");
    await settled.Task.WaitAsync(TimeSpan.FromSeconds(15));
    await WaitStateAsync(app.Remote, s => !s.Busy);

    var resynced = new TaskCompletionSource<HostSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    app.Chat.Resynced += snap => resynced.TrySetResult(snap);
    await app.Remote.RestartAsync();
    var snap = await resynced.Task.WaitAsync(TimeSpan.FromSeconds(15));
    AssertTimeline(snap, "before session restart", "Hello world");
});

await Case("h5: headless extensions, declarative settings/panels, diagrams, project focus & zero-client cron", async () =>
{
    var root = Fixture.NewRoot("h5");
    var layout = new AppDataLayout(Path.Combine(root, "data"));
    var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
    var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
    var otherProject = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
    var extDir = Directory.CreateDirectory(Path.Combine(extRoot, "fixture-host-ext")).FullName;
    File.WriteAllText(Path.Combine(extDir, "manifest.json"), JsonSerializer.Serialize(new
    {
        sdk = 2,
        id = "fixture.host",
        name = "宿主测试扩展",
        version = "1.0.0",
        category = "automation",
        enabledByDefault = true,
        fumo = "FixtureHost.dll",
    }));

    var scheduleStore = new InMemoryScheduleStore();
    var settingValue = "initial";
    var actionRuns = 0;
    string? seenProject = null;
    var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
    {
        ["fixture.host"] = () =>
        [
            new HostFixtureExtension(scheduleStore,
                () => settingValue,
                v => settingValue = v,
                () => $"ran-{++actionRuns}",
                p => seenProject = p)
        ]
    };

    await using var model = new FakeModelServer();
    var cred = "FUMOHOST_H5_" + Guid.NewGuid().ToString("N");
    Environment.SetEnvironmentVariable(cred, "loopback-fixture");
    new AppSettingsStore(layout).Update(s => s with
    {
        Endpoint = new CompatibleEndpoint("loopback", model.BaseUrl, "main-chat-model", cred, Api: ModelApi.OpenAiCompletions),
    });

    try
    {
        await using var runtime = await HostRuntime.StartAsync(new(layout)
        {
            ExtensionRoots = [extRoot],
            ExtensionFactories = factories,
            SchedulePollInterval = TimeSpan.FromMilliseconds(40),
        });
        var opts = new RemoteSessionOptions(layout, "fui") { StartHost = false };
        var hostClient = new RemoteHostClient(opts);

        var listed = await hostClient.ListExtensionsAsync();
        Assert(listed.Extensions.Any(e => e.Id == "fixture.host" && e.Phase == ExtensionPhase.Active),
            "宿主激活了无头扩展");

        // Declarative settings read/write over RPC
        var sections = await hostClient.ExtensionSettingsAsync("fixture.host");
        Assert(sections.Single().Fields.Single().Value == "initial", "读取声明式设置初值");
        var updated = await hostClient.WriteExtensionSettingAsync("fixture.host", "demo", "mode", "fast");
        Assert(updated.Single().Fields.Single().Value == "fast" && settingValue == "fast", "写入声明式设置生效");

        // Declarative data panel & action over RPC
        var panels = await hostClient.ExtensionPanelsAsync("fixture.host");
        Assert(panels.Single().PanelId == "status" && panels.Single().Actions.Single().Id == "ping", "读取声明式面板");
        var actionOut = await hostClient.RunExtensionPanelActionAsync("fixture.host", "status", "ping");
        Assert(actionOut == "ran-1", "执行面板动作返回真实结果");

        // Diagram renderer over RPC
        var diagInfo = await hostClient.DiagramsAsync();
        Assert(diagInfo.Any(d => d.ExtensionId == "fixture.host" && d.Fences.Contains("fake-diag")), "列举图表渲染器");
        var diagRes = await hostClient.RenderDiagramAsync(new("fake-diag", "A->B"));
        Assert(diagRes.Supported && diagRes.Ok && Encoding.UTF8.GetString(Convert.FromBase64String(diagRes.DataBase64!)) == "svg:A->B",
            "经宿主渲染图表");

        // Enable/disable/reset lifecycle
        var disabled = await hostClient.SetExtensionEnabledAsync("fixture.host", false);
        Assert(disabled.Extensions.Single(e => e.Id == "fixture.host").Phase == ExtensionPhase.Disabled, "停用扩展");
        var reset = await hostClient.ResetExtensionAsync("fixture.host");
        Assert(reset.Extensions.Single(e => e.Id == "fixture.host").Phase == ExtensionPhase.Active, "重置回到默认启用");

        // Create session, verify active project propagation, then disconnect ALL clients
        string sessionId;
        await using (var sess = await RemoteSession.CreateAsync(opts, new HostCreateArgs(project, Trust: true, ExecutionMode: "full")))
        {
            sessionId = sess.Id;
            await hostClient.SetExtensionProjectAsync(otherProject);
            Assert(seenProject == otherProject, "extensions.setProject 同步到 ExtensionContext.Project");
            await hostClient.FocusSessionAsync(sessionId);
            Assert(runtime.Hub.FocusedSessionId == sessionId &&
                   string.Equals(runtime.Extensions.Project.Path, project, StringComparison.OrdinalIgnoreCase),
                "session.focus 记录最近聚焦会话并切回该项目");
        }

        // Zero connected clients: enqueue an already-due AutoRun scheduled task and confirm FumoHost executes it!
        Assert(runtime.Status().Sessions.All(s => s.Subscribers == 0), "当前无任何在线客户端");
        scheduleStore.Save([new ScheduledTaskItem("cron-1", sessionId, DateTimeOffset.UtcNow.AddSeconds(-1), "cron hello", AutoRun: true)]);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline &&
               scheduleStore.Tasks.FirstOrDefault(t => t.Id == "cron-1")?.State != "accepted")
            await Task.Delay(30);
        Assert(scheduleStore.Tasks.Single().State == "accepted",
            $"零客户端时定时任务应被宿主认领并派发，实为 {scheduleStore.Tasks.Single().State} ({scheduleStore.Tasks.Single().Error})");

        // Wait for the turn to settle while still zero clients connected
        while (DateTime.UtcNow < deadline && runtime.Hub.AnyBusy) await Task.Delay(30);
        Assert(!runtime.Hub.AnyBusy, "定时任务回合已完成");

        await using var reopened = await RemoteSession.OpenAsync(opts, sessionId);
        AssertTimeline(reopened.Snapshot, "cron hello", "Hello world");
    }
    finally
    {
        Environment.SetEnvironmentVariable(cred, null);
        Fixture.TryDelete(root);
    }
});

await Case("h6: global resource pool enforces MaxConcurrentTurns across clients and reuses workspace views", async () =>
{
    var root = Fixture.NewRoot("h6");
    var layout = new AppDataLayout(Path.Combine(root, "data"));
    var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
    await RunGitAsync(project, "init");
    await RunGitAsync(project, "config", "user.email", "test@example.com");
    await RunGitAsync(project, "config", "user.name", "Test");
    File.WriteAllText(Path.Combine(project, "README.md"), "h6\n");
    await RunGitAsync(project, "add", ".");
    await RunGitAsync(project, "commit", "-m", "init");

    await using var model = new FakeModelServer();
    var cred = "FUMOHOST_H6_" + Guid.NewGuid().ToString("N");
    Environment.SetEnvironmentVariable(cred, "loopback-fixture");
    new AppSettingsStore(layout).Update(s => s with
    {
        Endpoint = new CompatibleEndpoint("loopback", model.BaseUrl, "main-chat-model", cred, Api: ModelApi.OpenAiCompletions),
    });

    try
    {
        await using var runtime = await HostRuntime.StartAsync(new(layout)
        {
            ExtensionRoots = [],
            MaxConcurrentTurns = 1,
            TokenBudget = 1_000_000,
        });
        var appOpts = new RemoteSessionOptions(layout, "app") { ClientId = "win-1", StartHost = false };
        var fuiOpts = new RemoteSessionOptions(layout, "fui") { ClientId = "t1", StartHost = false };
        var hostClient = new RemoteHostClient(appOpts);

        await using var s1 = await RemoteSession.CreateAsync(appOpts, new HostCreateArgs(project, Trust: true, ExecutionMode: "full"));
        await using var s2 = await RemoteSession.CreateAsync(fuiOpts, new HostCreateArgs(project, Trust: true, ExecutionMode: "full"));

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Hold = hold.Task;
        await s1.SendAsync("turn-one");
        await model.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Second client submits on a different session while MaxConcurrentTurns = 1 -> waits in host pool!
        var s2Send = s2.SendAsync("turn-two");
        HostResourceSnapshot? snap = null;
        var waitDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < waitDeadline)
        {
            snap = await hostClient.ResourcesAsync();
            if (snap.ActiveTurns == 1 && snap.WaitingTurns == 1) break;
            await Task.Delay(25);
        }
        Assert(snap is { MaxConcurrentTurns: 1, ActiveTurns: 1, WaitingTurns: 1 },
            $"并发上限应挡住第二个会话：{snap}");
        Assert(!s2Send.IsCompleted, "s2 在 s1 释放全局槽位前不得进入执行");

        hold.SetResult();
        await s2Send.WaitAsync(TimeSpan.FromSeconds(15));
        await WaitStateAsync(s1, s => !s.Busy);
        await WaitStateAsync(s2, s => !s.Busy);

        var finalSnap = await hostClient.ResourcesAsync();
        Assert(finalSnap.PeakConcurrentTurns == 1 && finalSnap.ActiveTurns == 0 && finalSnap.WaitingTurns == 0,
            $"峰值并发应严格为 1 且结束后归零：{finalSnap}");

        // Workspace pool reuse across clients (no duplicate clone/worktree)
        var lease1 = await hostClient.AcquireWorkspaceAsync(new(project, "HEAD", "task-a", Trusted: true));
        Assert(!lease1.Reused && Directory.Exists(lease1.ViewRoot), "首次获取创建新视图");
        await hostClient.ReleaseWorkspaceAsync(lease1.LeaseId, reusable: true);

        var fuiHostClient = new RemoteHostClient(fuiOpts);
        var lease2 = await fuiHostClient.AcquireWorkspaceAsync(new(project, "HEAD", "task-b", Trusted: true));
        Assert(lease2.Reused && string.Equals(lease2.ViewRoot, lease1.ViewRoot, StringComparison.OrdinalIgnoreCase),
            "归还后的工作区视图应直接复用，不重复克隆");
        await fuiHostClient.ReleaseWorkspaceAsync(lease2.LeaseId, reusable: false);

        var wsSnap = await hostClient.ResourcesAsync();
        Assert(wsSnap.WorkspaceCreates == 1 && wsSnap.WorkspaceReuses == 1 && wsSnap.ActiveWorkspaces == 0,
            $"工作区池统计异常：{wsSnap}");
    }
    finally
    {
        Environment.SetEnvironmentVariable(cred, null);
        Fixture.TryDelete(root);
    }
});

await Case("h7: unified browser relay supports concurrent browsers, exclusive agent claim, focus collect & native pipe", async () =>
{
    var root = Fixture.NewRoot("h7-relay");
    var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
    var layout = new AppDataLayout(Path.Combine(root, "data"));
    try
    {
        await using var runtime = await HostRuntime.StartAsync(new(layout)
        {
            ExtensionRoots = [],
            SchedulePollInterval = TimeSpan.Zero,
            BrowserRelayEnabled = true,
            BrowserRelayPort = 0,
            BrowserRelayAutoApprove = true,
        });
        var opts = new RemoteSessionOptions(layout, "app") { StartHost = false, ClientId = "win-1" };
        var hostClient = new RemoteHostClient(opts);

        var status0 = await hostClient.BrowserRelayStatusAsync();
        Assert(status0.Running && status0.Port > 0 && status0.Browsers.Count == 0,
            $"宿主统一浏览器网关应已监听：{status0}");
        var endpoints = BrowserRelayEndpointRegistry.ListAliveEndpoints(layout);
        Assert(endpoints.Any(e => e.HostType == "host" && e.Port == status0.Port),
            "宿主应向 BrowserRelayEndpointRegistry 登记 host 端点");

        // 1. 6-digit pairing + device list + revoke
        var pair = await hostClient.BrowserRelayPairAsync();
        Assert(pair.Code.Length == 6 && pair.Port == status0.Port, $"配对码异常：{pair}");
        using var http = new HttpClient();
        using var pairResp = await http.PostAsync($"http://127.0.0.1:{status0.Port}/api/pair",
            new StringContent(JsonSerializer.Serialize(new { code = pair.Code, label = "Chrome-A" }), Encoding.UTF8, "application/json"));
        pairResp.EnsureSuccessStatusCode();
        using var pairDoc = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync());
        var tokenA = pairDoc.RootElement.GetProperty("token").GetString()!;
        var deviceA = pairDoc.RootElement.GetProperty("deviceId").GetString()!;

        var devices = await hostClient.BrowserRelayDevicesAsync();
        Assert(devices.Any(d => d.DeviceId == deviceA), "已配对设备应出现在账本中");

        // 2. Two concurrent WebSocket browsers on the SAME fixed host port
        static async Task SendWsTextAsync(ClientWebSocket ws, string text) =>
            await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        static async Task<string> RecvWsTextAsync(ClientWebSocket ws, TimeSpan limit)
        {
            using var cts = new CancellationTokenSource(limit);
            var buf = new byte[16 * 1024];
            var r = await ws.ReceiveAsync(buf, cts.Token);
            return Encoding.UTF8.GetString(buf, 0, r.Count);
        }

        using var wsA = new ClientWebSocket();
        wsA.Options.SetRequestHeader("Authorization", "Bearer " + tokenA);
        await wsA.ConnectAsync(new Uri($"ws://127.0.0.1:{status0.Port}/api/reverse-browser"), CancellationToken.None);
        await SendWsTextAsync(wsA, JsonSerializer.Serialize(new
        {
            t = "handshake",
            clientId = "browser-a",
            browser = "Chrome",
            browserVersion = "131",
            tabCount = 3,
            activeUrl = "https://a.example/",
            capabilities = new[] { "tabs", "cdp" }
        }));

        using var wsB = new ClientWebSocket();
        wsB.Options.SetRequestHeader("Authorization", "Bearer " + tokenA);
        await wsB.ConnectAsync(new Uri($"ws://127.0.0.1:{status0.Port}/api/reverse-browser"), CancellationToken.None);
        await SendWsTextAsync(wsB, JsonSerializer.Serialize(new
        {
            t = "handshake",
            clientId = "browser-b",
            browser = "Edge",
            browserVersion = "131",
            tabCount = 2,
            activeUrl = "https://b.example/",
            capabilities = new[] { "tabs" }
        }));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        HostBrowserRelayStatus status2;
        do
        {
            status2 = await hostClient.BrowserRelayStatusAsync();
            if (status2.Browsers.Count == 2) break;
            await Task.Delay(30);
        } while (DateTimeOffset.UtcNow < deadline);
        Assert(status2.Browsers.Count == 2 && status2.WebSocketConnected,
            $"同一端口应同时在线 2 个浏览器：{status2.Browsers.Count}");

        // 3. One agent per browser: exclusive claim & conflict rejection
        var claim1 = await hostClient.BrowserRelayClaimAsync("agent-1", "browser-a");
        Assert(claim1 is { Ok: true, BrowserId: "browser-a" }, $"agent-1 认领失败：{claim1}");
        var conflict = await hostClient.BrowserRelayClaimAsync("agent-2", "browser-a");
        Assert(!conflict.Ok, "已被 agent-1 占用的 browser-a 必须拒绝 agent-2");
        var claim2 = await hostClient.BrowserRelayClaimAsync("agent-2");
        Assert(claim2 is { Ok: true, BrowserId: "browser-b" }, $"agent-2 自动认领应分到 browser-b：{claim2}");

        var relayServer = runtime.BrowserRelay!.Server;
        var unauthorized = await relayServer.ExecuteAsync("list_tabs", "{}", "browser-a", "agent-2");
        Assert(unauthorized.Contains("占用", StringComparison.Ordinal), $"越权执行应被拒绝：{unauthorized}");

        // 4. Parallel execution across browser-a and browser-b (browser-b finishes while browser-a is held)
        var cmdATask = relayServer.ExecuteAsync("list_tabs", "{\"tabGroup\":\"g1\"}", "browser-a", "agent-1");
        var rawCmdA = await RecvWsTextAsync(wsA, TimeSpan.FromSeconds(5));
        using var cmdADoc = JsonDocument.Parse(rawCmdA);
        var cmdAId = cmdADoc.RootElement.GetProperty("id").GetString()!;

        var cmdBTask = relayServer.ExecuteAsync("list_tabs", "{\"tabGroup\":\"g2\"}", "browser-b", "agent-2");
        var rawCmdB = await RecvWsTextAsync(wsB, TimeSpan.FromSeconds(5));
        using var cmdBDoc = JsonDocument.Parse(rawCmdB);
        var cmdBId = cmdBDoc.RootElement.GetProperty("id").GetString()!;
        Assert(!cmdATask.IsCompleted, "browser-a 尚未回执时 browser-b 已收到并发命令");

        await SendWsTextAsync(wsB, JsonSerializer.Serialize(new { t = "result", id = cmdBId, ok = true, result = new { from = "b" } }));
        var resB = await cmdBTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(resB.Contains("\"from\":\"b\"", StringComparison.Ordinal), $"browser-b 返回异常：{resB}");

        await SendWsTextAsync(wsA, JsonSerializer.Serialize(new { t = "result", id = cmdAId, ok = true, result = new { from = "a" } }));
        var resA = await cmdATask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(resA.Contains("\"from\":\"a\"", StringComparison.Ordinal), $"browser-a 返回异常：{resA}");

        Assert((await hostClient.BrowserRelayReleaseAsync("agent-1")).Released, "应能释放 agent-1 占用");
        Assert((await hostClient.BrowserRelayClaimAsync("agent-2", "browser-a")).Ok, "释放后 agent-2 可认领 browser-a");

        // 5. "发送到 Fufucode" (/api/extension/collect) routes to most recently focused session
        await using var c1 = await FumoHostClient.ConnectAsync(layout, "app:1:w1");
        await using var c2 = await FumoHostClient.ConnectAsync(layout, "fui:1:t1");
        var s1Info = await c1.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, new HostCreateArgs(project, Trust: true));
        var s2Info = await c2.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, new HostCreateArgs(project, Trust: true));
        await c1.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(s1Info.Id));
        await c2.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(s2Info.Id));

        static async Task<HostFrame> WaitNoticeFrameAsync(FumoHostClient client, string sessionId)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await foreach (var f in client.Frames.ReadAllAsync(cts.Token))
                if (f.Session == sessionId && f.Type == HostProtocol.Frames.Notice)
                    return f;
            throw new InvalidOperationException($"会话 {sessionId} 连接已关闭，未收到 notice 帧");
        }

        await hostClient.FocusSessionAsync(s1Info.Id);
        using (var req1 = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{status0.Port}/api/extension/collect"))
        {
            req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            req1.Content = new StringContent(JsonSerializer.Serialize(new { title = "Doc1", url = "https://a.example/1", content = "alpha" }), Encoding.UTF8, "application/json");
            using var r1 = await http.SendAsync(req1);
            r1.EnsureSuccessStatusCode();
            var body1 = await r1.Content.ReadAsStringAsync();
            Assert(body1.Contains(s1Info.Id, StringComparison.Ordinal), $"collect 应投递到聚焦会话 s1：{body1}");
        }
        var notice1 = await WaitNoticeFrameAsync(c1, s1Info.Id);
        var n1 = HostProtocol.Read<HostNotice>(notice1.Payload);
        Assert(n1.Kind == "browser-collect" && n1.Text.Contains("alpha", StringComparison.Ordinal), $"s1 未收到采集通知：{n1}");

        await hostClient.FocusSessionAsync(s2Info.Id);
        using (var req2 = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{status0.Port}/api/extension/collect"))
        {
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            req2.Content = new StringContent(JsonSerializer.Serialize(new { title = "Doc2", url = "https://b.example/2", content = "beta" }), Encoding.UTF8, "application/json");
            using var r2 = await http.SendAsync(req2);
            r2.EnsureSuccessStatusCode();
            var body2 = await r2.Content.ReadAsStringAsync();
            Assert(body2.Contains(s2Info.Id, StringComparison.Ordinal), $"切焦点后 collect 应投递到 s2：{body2}");
        }
        var notice2 = await WaitNoticeFrameAsync(c2, s2Info.Id);
        var n2 = HostProtocol.Read<HostNotice>(notice2.Payload);
        Assert(n2.Kind == "browser-collect" && n2.Text.Contains("beta", StringComparison.Ordinal), $"s2 未收到采集通知：{n2}");

        // 6. Chrome Native Messaging host pipes directly to FumoHost without instantiating a local session manager
        static byte[] NativeFrame(object obj)
        {
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
            var frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            return frame;
        }
        using var inStream = new MemoryStream();
        inStream.Write(NativeFrame(new { id = "1", action = "ping" }));
        inStream.Write(NativeFrame(new { id = "2", action = "workspaceTree" }));
        inStream.Write(NativeFrame(new { id = "3", action = "listHosts" }));
        inStream.Position = 0;
        using var outStream = new MemoryStream();
        await using (var nativeHost = new BrowserRelayNativeHost(layout, inStream, outStream))
        {
            await nativeHost.RunAsync();
            Assert(!nativeHost.HasLocalSessionService, "连到 FumoHost 时 native-host 不得再建本地会话管理器");
        }
        outStream.Position = 0;
        var nativeReplies = new Dictionary<string, JsonElement>();
        while (outStream.Position + 4 <= outStream.Length)
        {
            var lenBuf = new byte[4];
            outStream.ReadExactly(lenBuf);
            var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            var msgBuf = new byte[len];
            outStream.ReadExactly(msgBuf);
            using var d = JsonDocument.Parse(msgBuf);
            var rid = d.RootElement.GetProperty("id").GetString()!;
            nativeReplies[rid] = d.RootElement.Clone();
        }
        Assert(nativeReplies["1"].GetProperty("data").GetProperty("pipedToHost").GetBoolean(), "ping 应报告 pipedToHost=true");
        Assert(nativeReplies["2"].GetProperty("data").GetProperty("activeSessionId").GetString() == s2Info.Id,
            "workspaceTree 应经宿主管道返回当前聚焦会话 s2");
        Assert(nativeReplies["3"].GetProperty("data").GetProperty("hosts").GetArrayLength() >= 1,
            "listHosts 应包含 FumoHost 端点");

        // Revoke device via host RPC
        Assert((await hostClient.BrowserRelayRevokeDeviceAsync(deviceA)).Ok, "应能吊销已配对设备");
        Assert((await hostClient.BrowserRelayDevicesAsync()).All(d => d.DeviceId != deviceA), "吊销后设备应消失");
    }
    finally
    {
        Fixture.TryDelete(root);
    }
});

await Case("h7b: manual mode routes browser relay approvals exclusively to the last-turn owner client", async () =>
{
    var root = Fixture.NewRoot("h7b-owner");
    var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
    var layout = new AppDataLayout(Path.Combine(root, "data"));
    var cred = "FUMOHOST_TEST_H7B_" + Guid.NewGuid().ToString("N");
    await using var model = new FakeModelServer();
    Environment.SetEnvironmentVariable(cred, "loopback-fixture");
    try
    {
        new AppSettingsStore(layout).Update(s => s with
        {
            Endpoint = new CompatibleEndpoint("loopback", model.BaseUrl, "main-chat-model", cred, Api: ModelApi.OpenAiCompletions),
        });
        await using var runtime = await HostRuntime.StartAsync(new(layout)
        {
            ExtensionRoots = [],
            SchedulePollInterval = TimeSpan.Zero,
            BrowserRelayEnabled = true,
            BrowserRelayPort = 0,
            BrowserRelayAutoApprove = false,
        });
        var opts = new RemoteSessionOptions(layout, "app") { StartHost = false, ClientId = "win-1" };
        var hostClient = new RemoteHostClient(opts);
        var status = await hostClient.BrowserRelayStatusAsync();
        var pair = await hostClient.BrowserRelayPairAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{status.Port}/") };
        using var pairResp = await http.PostAsync("/api/pair",
            new StringContent(JsonSerializer.Serialize(new { code = pair.Code, label = "Ext" }), Encoding.UTF8, "application/json"));
        pairResp.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{status.Port}/api/reverse-browser"), CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"handshake\",\"clientId\":\"chrome-1\",\"browser\":\"Chrome\",\"tabCount\":1}"),
            WebSocketMessageType.Text, true, CancellationToken.None);

        await using var cApp = await FumoHostClient.ConnectAsync(layout, "app:1:w1");
        await using var cFui = await FumoHostClient.ConnectAsync(layout, "fui:1:t1");
        var sInfo = await cApp.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(project, Trust: true, ExecutionMode: "manual"));
        await Subscribe(cApp, sInfo.Id);
        await Subscribe(cFui, sInfo.Id);
        await hostClient.FocusSessionAsync(sInfo.Id);

        // 1. App starts a turn -> _turnOwner becomes app:1:w1
        await cApp.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(sInfo.Id, "from app"));
        _ = await ReadUntilSettledAsync(cApp, sInfo.Id);

        // Pre-check in manual mode succeeds without silent block, passing __owner="host-ui";
        // Extension returning needsConfirmation routes Approval exclusively to Target="app:1:w1"
        var relayServer = runtime.BrowserRelay!.Server;
        var execTask = relayServer.ExecuteAsync("click", "{\"selector\":\"#pay\"}");

        var buf = new byte[16 * 1024];
        var recv1 = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var cmd1 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, recv1.Count));
        var cmd1Args = cmd1.RootElement.GetProperty("arguments");
        Assert(cmd1Args.GetProperty("__owner").GetString() == "host-ui", "App 回合应标记 __owner=host-ui");
        Assert(cmd1Args.GetProperty("__preApproved").GetBoolean(), "manual 模式下宿主预审批应放行");

        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = cmd1.RootElement.GetProperty("id").GetString()!,
            ok = true,
            result = new { ok = false, needsConfirmation = true, text = "确认付款" }
        })), WebSocketMessageType.Text, true, CancellationToken.None);

        var approvalFrame = (await ReadUntilAsync(cFui, sInfo.Id, f => f.Type == HostProtocol.Frames.Approval))[^1];
        var approval = HostProtocol.Read<HostApproval>(approvalFrame.Payload);
        Assert(approval.Target == "app:1:w1", $"升级确认应仅指向发起上一轮的 App，实为 {approval.Target}");

        var approved = await cApp.RequestAsync<HostApprovalClosed>(HostProtocol.Ops.Approve,
            new HostApproveArgs(sInfo.Id, approval.ApprovalId, "approve"));
        Assert(approved.Approved, "App 批准应生效");

        var recv2 = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var cmd2 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, recv2.Count));
        Assert(cmd2.RootElement.GetProperty("arguments").GetProperty("__confirmed").GetBoolean(),
            "App 批准后扩展应收到 confirmed 重试");
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = cmd2.RootElement.GetProperty("id").GetString()!,
            ok = true,
            result = new { ok = true }
        })), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert((await execTask).Contains("\"ok\":true"), "确认后点击完成");

        // 2. Extension subscribes & sends prompt -> turn owner switches to browser-extension
        using var sessWs = new ClientWebSocket();
        sessWs.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await sessWs.ConnectAsync(new Uri($"ws://127.0.0.1:{status.Port}/api/sessions/{Uri.EscapeDataString(sInfo.Id)}/events"), CancellationToken.None);
        _ = await sessWs.ReceiveAsync(buf, CancellationToken.None); // initial snapshot

        using (var promptReq = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{Uri.EscapeDataString(sInfo.Id)}/prompt"))
        {
            promptReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            promptReq.Content = new StringContent("{\"text\":\"from extension\"}", Encoding.UTF8, "application/json");
            using var pr = await http.SendAsync(promptReq);
            pr.EnsureSuccessStatusCode();
        }
        var extLive = runtime.Hub.FindLive(sInfo.Id)!;
        Assert(extLive.OnlineTurnOwner == HubSession.BrowserExtensionClient,
            $"扩展发消息后归属应切为 browser-extension，实为 {extLive.OnlineTurnOwner}");

        // Next relay command marks __owner=browser-extension and does NOT pop on App/FUI
        var extExecTask = relayServer.ExecuteAsync("evaluate", "{\"script\":\"1+1\"}");
        var recv3 = await ws.ReceiveAsync(buf, CancellationToken.None);
        using var cmd3 = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, recv3.Count));
        Assert(cmd3.RootElement.GetProperty("arguments").GetProperty("__owner").GetString() == "browser-extension",
            "扩展接管回合时宿主直接放行给扩展收口确认");
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            t = "result",
            id = cmd3.RootElement.GetProperty("id").GetString()!,
            ok = true,
            result = new { value = 2 }
        })), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert((await extExecTask).Contains("2"), "扩展回合 evaluate 执行成功");

        await sessWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }
    finally
    {
        Environment.SetEnvironmentVariable(cred, null);
        Fixture.TryDelete(root);
    }
});

await Case("h8: HostLauncher resolves current.txt layouts, HostLog rotates at runtime & autostart renders unit", async () =>
{
    var root = Fixture.NewRoot("h8-ops");
    try
    {
        var exeName = HostProtocol.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : "");

        // 1. Native host stub + current.txt pointing to versions/<id>/FumoHost.dll
        var stubHostDir = Directory.CreateDirectory(Path.Combine(root, "stub-host")).FullName;
        var stubExe = Path.Combine(stubHostDir, exeName);
        var stubVerDir = Directory.CreateDirectory(Path.Combine(stubHostDir, "versions", "r-20261208")).FullName;
        File.WriteAllBytes(stubExe, [1]);
        File.WriteAllBytes(Path.Combine(stubVerDir, "FumoHost.dll"), [2]);
        File.WriteAllText(Path.Combine(stubHostDir, "current.txt"), @"versions\r-20261208\FumoHost.dll");
        Assert(string.Equals(HostLauncher.ResolveHostDirectory(stubHostDir, exeName), Path.GetFullPath(stubExe), StringComparison.OrdinalIgnoreCase),
            "host.c 存根布局应解析到 host/FumoHost.exe");

        // 2. Version-id directory under versions/<id>/FumoHost[.exe]
        var verHostDir = Directory.CreateDirectory(Path.Combine(root, "ver-host")).FullName;
        var verBin = Path.Combine(Directory.CreateDirectory(Path.Combine(verHostDir, "versions", "v2")).FullName, exeName);
        File.WriteAllBytes(verBin, [3]);
        File.WriteAllText(Path.Combine(verHostDir, "current.txt"), "v2");
        Assert(string.Equals(HostLauncher.ResolveHostDirectory(verHostDir, exeName), Path.GetFullPath(verBin), StringComparison.OrdinalIgnoreCase),
            "versions/<id> 布局应解析到版本目录内的可执行文件");

        // 3. Runtime log rotation in HostLog (no restart required)
        var logLayout = new AppDataLayout(Path.Combine(root, "log-data"));
        var log = new HostLog(logLayout, maxBytes: 1024);
        var chunk = new string('x', 300);
        for (var i = 0; i < 8; i++) log.Write($"line-{i} {chunk}");
        Assert(File.Exists(log.RotatedFilePath), "运行期超过上限后必须轮换 host.log.1");
        Assert(new FileInfo(log.FilePath).Length <= 1024, $"轮换后当前 host.log 不应超限：{new FileInfo(log.FilePath).Length}");

        // 4. Opt-in autostart naming, command line and systemd unit template (never mutates user OS config)
        var customEntry = HostAutostart.EntryNameFor(logLayout);
        Assert(customEntry.StartsWith("FumoHost.", StringComparison.Ordinal) && customEntry.Length == "FumoHost.".Length + 8,
            $"非默认数据根应生成独立自启项名：{customEntry}");
        var cmdLine = HostAutostart.BuildCommandLine(stubExe, logLayout);
        Assert(cmdLine.Contains("--app-data", StringComparison.Ordinal) && cmdLine.Contains(logLayout.Root, StringComparison.Ordinal),
            $"自启命令行异常：{cmdLine}");
        var unit = HostAutostart.BuildSystemdUserUnit(stubExe, logLayout);
        Assert(unit.Contains("[Service]", StringComparison.Ordinal) && unit.Contains("Restart=on-failure", StringComparison.Ordinal) &&
               unit.Contains("--app-data", StringComparison.Ordinal),
            $"systemd unit 模板异常：{unit}");
        Assert(!HostAutostart.GetStatus(logLayout).Enabled, "默认情况下不得自动启用登录自启");
    }
    finally
    {
        Fixture.TryDelete(root);
    }
});

await Case("snapshot: preserves running and completed tool status on unfinalized message across cold resume", async () =>
{
    // 1. MessageRebuilder updates unfinalized BlockBuilder entries on ToolCallStatusChanged (not only finalized Final).
    var rebuilder = new MessageRebuilder();
    rebuilder.Apply(new SessionEvent.MessageStarted("m1", MessageRole.Assistant, "test-model", 0));
    rebuilder.Apply(new SessionEvent.BlockStarted("m1", 0, MessageBlockKind.ToolCall, "call_0", "run_command"));
    rebuilder.Apply(new SessionEvent.BlockStarted("m1", 1, MessageBlockKind.ToolCall, "tc_1", "run_command"));
    rebuilder.Apply(new SessionEvent.BlockStarted("m1", 2, MessageBlockKind.ToolCall, "tc_2", "run_command"));
    rebuilder.Apply(new SessionEvent.ToolCallAppended("m1", 0, "call_0", "{\"command\":\"echo a\"}"));
    rebuilder.Apply(new SessionEvent.ToolCallAppended("m1", 1, "tc_1", "{\"command\":\"echo b\"}"));
    rebuilder.Apply(new SessionEvent.ToolCallAppended("m1", 2, "tc_2", "{\"command\":\"echo c\"}"));
    rebuilder.Apply(new SessionEvent.ToolCallStatusChanged("m1", 0, "tc_real_0", ToolCallStatus.Completed, "ok-out", 42));
    rebuilder.Apply(new SessionEvent.ToolCallStatusChanged("m1", 1, "tc_1", ToolCallStatus.Running, null));
    var rebuilt = rebuilder.Timeline.Single().Message!;
    Assert(!rebuilt.IsComplete, "工具未全部结束前消息仍未封口");
    var b0 = (ToolCallBlock)rebuilt.Blocks[0];
    var b1 = (ToolCallBlock)rebuilt.Blocks[1];
    var b2 = (ToolCallBlock)rebuilt.Blocks[2];
    Assert(b0 is { ToolCallId: "tc_real_0", Status: ToolCallStatus.Completed, StatusText: null, Output: "ok-out", IsErrorOutput: false, DurationMs: 42 },
        $"已完成流式工具块应保留终态与输出：{b0}");
    Assert(b1.Status == ToolCallStatus.Running, $"执行中工具块不得退回 Pending：{b1.Status}");
    Assert(b2.Status == ToolCallStatus.Pending, $"尚未派发的工具块应保持 Pending：{b2.Status}");

    // 2. End-to-end: disconnect while run_command is Running in FumoHost; cold resume snapshot reports Running.
    await using var fixture = await Fixture.CreateAsync();
    var a = await fixture.ConnectAsync("window-a");
    var info = await a.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
        new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"));
    await Subscribe(a, info.Id);
    var holdCmd = OperatingSystem.IsWindows()
        ? JsonSerializer.Serialize(new { command = "ping -n 30 127.0.0.1 >nul", shell = "cmd" })
        : JsonSerializer.Serialize(new { command = "sleep 30", shell = "sh" });
    fixture.Model.ToolCalls.Enqueue(("run_command", holdCmd));
    await a.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(info.Id, "run long cmd"));
    using (var waitRunning = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    {
        await foreach (var f in a.Frames.ReadAllAsync(waitRunning.Token))
        {
            if (f.Session == info.Id && f.Type == HostProtocol.Frames.Event &&
                HostProtocol.Read<SessionEvent>(f.Payload) is SessionEvent.ToolCallStatusChanged { Status: ToolCallStatus.Running })
                break;
        }
    }
    await a.DisposeAsync();

    await using var b = await fixture.ConnectAsync("window-b");
    var sub = await b.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(info.Id));
    Assert(sub.Snapshot is not null && sub.Snapshot.State.Busy, "冷恢复时宿主会话仍应处于运行中");
    var liveAssistant = sub.Snapshot!.Timeline.Select(e => e.Message)
        .LastOrDefault(m => m is { Role: MessageRole.Assistant, IsComplete: false });
    Assert(liveAssistant is not null, "冷恢复快照应包含未封口的助手消息");
    var liveTool = liveAssistant!.Blocks.OfType<ToolCallBlock>().FirstOrDefault(t => t.ToolName == "run_command");
    Assert(liveTool is { Status: ToolCallStatus.Running },
        $"冷恢复快照里正在执行的命令应为 Running，实为 {liveTool?.Status}");

    await b.RequestAsync(HostProtocol.Ops.Stop, new HostSessionArgs(info.Id));
    await ReadUntilSettledAsync(b, info.Id);
});

await Case("closure-app-ext: face-only runtime skips fumo parts and FumoHost proxies schedules, speech and backends", async () =>
{
    var root = Fixture.NewRoot("face-only-ext");
    try
    {
        var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
        var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;

        // 1. Face-only ExtensionRuntime (LoadFumoParts = false, WatchState = false, ActivationFilter = faces.app only)
        //    must NEVER activate pure-fumo extensions and must NEVER load fumo parts of dual extensions.
        var pureFumoDir = Directory.CreateDirectory(Path.Combine(extRoot, "pure-fumo")).FullName;
        File.WriteAllText(Path.Combine(pureFumoDir, "manifest.json"), """
            { "sdk": 2, "id": "fixture.pure-fumo", "version": "1.0.0", "name": "Pure Fumo", "category": "tool", "enabledByDefault": true, "fumo": "Missing.dll" }
            """);
        var dualDir = Directory.CreateDirectory(Path.Combine(extRoot, "dual")).FullName;
        File.WriteAllText(Path.Combine(dualDir, "manifest.json"), """
            { "sdk": 2, "id": "fixture.dual", "version": "1.0.0", "name": "Dual", "category": "workspace", "enabledByDefault": true, "fumo": "MissingFumo.dll", "faces": { "app": "MissingApp.dll" } }
            """);

        var pureFumoActivated = 0;
        var dualFaceActivated = 0;
        await using (var appRuntime = new ExtensionRuntime(new()
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            LoadFumoParts = false,
            WatchState = false,
            ActivationFilter = p => p.Manifest.FaceAssembly(ExtensionFaces.App) is not null,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["fixture.pure-fumo"] = () => [new CountingFixtureExtension(() => Interlocked.Increment(ref pureFumoActivated))],
                ["fixture.dual"] = () => [new CountingFixtureExtension(() => Interlocked.Increment(ref dualFaceActivated))],
            },
        }))
        {
            await appRuntime.StartAsync(projectPath: null);
            Assert(!appRuntime.IsWatchEnabled && !appRuntime.LoadsFumoParts, "face-only 运行时关闭文件监视与 fumo 部件加载");
            Assert(pureFumoActivated == 0, "纯 fumo 扩展不得在 App 端激活");
            Assert(dualFaceActivated == 1, "带 faces.app 的扩展在 App 端正常激活");
        }

        // Also verify real StartLockedAsync skips MissingFumo.dll (absent) when LoadFumoParts = false and goes straight to faces.app.
        File.WriteAllBytes(Path.Combine(dualDir, "MissingApp.dll"), [0x01, 0x02]);
        await using (var realLoadCheck = new ExtensionRuntime(new()
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.App,
            Roots = [extRoot],
            LoadFumoParts = false,
            WatchState = false,
            ActivationFilter = p => p.Manifest.FaceAssembly(ExtensionFaces.App) is not null,
        }))
        {
            await realLoadCheck.StartAsync(projectPath: null);
            var dualStatus = realLoadCheck.Status("fixture.dual");
            Assert(dualStatus is { Phase: ExtensionPhase.Failed } &&
                   !dualStatus.Error!.Contains("扩展程序集不存在", StringComparison.Ordinal),
                $"LoadFumoParts=false 时应跳过不存在的 fumo 部件，直接尝试加载 faces.app（实际错误：{dualStatus?.Error}）");
        }

        // 2. FumoHost serves schedules, speech, and availableBackends over WS RPC.
        var hostExtRoot = Directory.CreateDirectory(Path.Combine(root, "host-ext")).FullName;
        var servicesDir = Directory.CreateDirectory(Path.Combine(hostExtRoot, "services")).FullName;
        File.WriteAllText(Path.Combine(servicesDir, "manifest.json"), """
            { "sdk": 2, "id": "fixture.host-services", "version": "1.0.0", "name": "Host Services", "category": "service", "enabledByDefault": true, "fumo": "Stub.dll" }
            """);
        var speechFixture = new FakeSpeechService();
        var scheduleFixture = new InMemoryScheduleStore();
        var hostLayout = new AppDataLayout(Directory.CreateDirectory(Path.Combine(root, "host-data")).FullName);
        await using var hostRuntime = await HostRuntime.StartAsync(new(hostLayout)
        {
            ExtensionRoots = [hostExtRoot],
            ExtensionFactories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["fixture.host-services"] = () => [new HostServicesFixtureExtension(scheduleFixture, speechFixture)],
            },
            SchedulePollInterval = TimeSpan.Zero,
        });

        var hostClient = new RemoteHostClient(new RemoteSessionOptions(hostLayout, "app-ext") { StartHost = false });

        var remoteSchedules = new RemoteScheduleStore(hostClient);
        var item = new ScheduledTaskItem("task-1", "s-1", DateTimeOffset.UtcNow.AddMinutes(5), "ping", AutoRun: false);
        remoteSchedules.Mutate(tasks => [.. tasks, item]);
        Assert(remoteSchedules.Tasks.Count == 1 && remoteSchedules.Tasks[0].Id == "task-1", "RemoteScheduleStore 应经 FumoHost 保存并回读计划任务");
        Assert(remoteSchedules.TryClaim("task-1", "ready") && remoteSchedules.Tasks[0].State == "ready", "RemoteScheduleStore.TryClaim 应经 FumoHost 原子更新");

        var remoteSpeech = new RemoteSpeechService(hostClient);
        var initialSpeech = await hostClient.SpeechStatusAsync();
        Assert(initialSpeech.Available && initialSpeech.Status == "就绪", "host.speech.status 应返回宿主语音扩展状态");
        remoteSpeech.ApplyStatus(initialSpeech);
        await remoteSpeech.SpeakAsync("你好世界");
        Assert(speechFixture.LastSpoken == "你好世界", "RemoteSpeechService.SpeakAsync 应通过 FumoHost 调用无头语音扩展");
        await remoteSpeech.PauseAsync();
        Assert(remoteSpeech.IsPaused && speechFixture.IsPaused, "PauseAsync 应同步到宿主语音扩展");
        await remoteSpeech.ResumeAsync();
        Assert(!remoteSpeech.IsPaused && !speechFixture.IsPaused, "ResumeAsync 应同步到宿主语音扩展");
        remoteSpeech.Stop();
        Assert(speechFixture.StopCount == 1, "Stop 应通过 FumoHost 停止朗读");
    }
    finally { Fixture.TryDelete(root); }
});

await Case("closure-cli: CLI chat, --detach, H6 resource pool & cross-process fufucode approve via FumoHost", async () =>
{
    await using var fixture = await Fixture.CreateAsync();
    var oldStart = Fufucode.Cli.Program.StartHostForTesting;
    var oldIn = Console.In;
    var oldOut = Console.Out;
    var oldErr = Console.Error;
    Fufucode.Cli.Program.StartHostForTesting = false;
    try
    {
        async Task<(int Code, string Out, string Err)> RunCliAsync(params string[] cliArgs)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Console.SetIn(TextReader.Null);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var code = await Fufucode.Cli.Program.Main(cliArgs);
            return (code, stdout.ToString(), stderr.ToString());
        }

        // 1. CLI chat routes through FumoHost and accounts in H6 HostResourcePool while live-streaming to a concurrent subscriber.
        await using var observer = await fixture.ConnectAsync("fui-observer");
        var created = await fixture.CreateSessionAsync(observer);
        await Subscribe(observer, created.Id);

        fixture.Model.Chunks = ["cli-via-host", "-ok"];
        var chatRun = await RunCliAsync("chat", "--session", created.Id, "--project", fixture.ProjectDirectory,
            "--app-data", fixture.Layout.Root, "--json", "hello from cli");
        Assert(chatRun.Code == 0 && chatRun.Out.Contains("cli-via-host-ok", StringComparison.Ordinal),
            $"CLI chat 应经 FumoHost 完成并返回输出（code={chatRun.Code}, err={chatRun.Err}, out={chatRun.Out}）");

        var observedFrames = await ReadUntilSettledAsync(observer, created.Id);
        Assert(observedFrames.Any(f => f.Type == HostProtocol.Frames.Sent), "并发订阅者应实时看到 CLI 发送的帧");

        var resources = await observer.RequestAsync<HostResourceSnapshot>(HostProtocol.Ops.Resources, null);
        Assert(resources.PeakConcurrentTurns >= 1 && resources.TotalInputTokens > 0 && resources.TotalOutputTokens > 0,
            $"CLI chat 应计入 H6 全局资源池（peak={resources.PeakConcurrentTurns}, in={resources.TotalInputTokens}, out={resources.TotalOutputTokens}）");

        // 2. CLI chat --detach returns immediately while FumoHost holds and completes the turn in the background.
        var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Hold = holdGate.Task;
        fixture.Model.Chunks = ["detached-", "bg-reply"];
        var detached = await RunCliAsync("chat", "--detach", "--session", created.Id, "--project", fixture.ProjectDirectory,
            "--app-data", fixture.Layout.Root, "--json", "run detached");
        Assert(detached.Code == 0 && detached.Out.Contains("\"detached\":true", StringComparison.Ordinal),
            $"CLI --detach 应提交后立刻返回（code={detached.Code}, err={detached.Err}, out={detached.Out}）");
        await fixture.Model.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        holdGate.TrySetResult();
        fixture.Model.Hold = null;
        await ReadUntilSettledAsync(observer, created.Id);

        // 3. Cross-process `fufucode approve list` & `fufucode approve accept <id>` approves a pending App/FUI tool call.
        await using var appClient = await fixture.ConnectAsync("app-window");
        var approvalSession = await appClient.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "manual"));
        await Subscribe(appClient, approvalSession.Id);
        var markerFile = Path.Combine(fixture.ProjectDirectory, "cli-approved.txt");
        fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = markerFile, content = "approved-by-cli" })));
        fixture.Model.Chunks = ["written-ok"];
        await appClient.RequestAsync(HostProtocol.Ops.Send, new HostSendArgs(approvalSession.Id, "write marker"));

        HostApproval? pendingApproval = null;
        using (var waitApproval = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await foreach (var f in appClient.Frames.ReadAllAsync(waitApproval.Token))
            {
                if (f.Session == approvalSession.Id && f.Type == HostProtocol.Frames.Approval)
                {
                    pendingApproval = HostProtocol.Read<HostApproval>(f.Payload);
                    break;
                }
            }
        }
        Assert(pendingApproval is not null, "App 会话应挂起待批工具调用");

        var listRun = await RunCliAsync("approve", "list", "--app-data", fixture.Layout.Root, "--json");
        Assert(listRun.Code == 0 && listRun.Out.Contains(pendingApproval!.ApprovalId, StringComparison.Ordinal) &&
               listRun.Out.Contains(approvalSession.Id, StringComparison.Ordinal),
            $"独立 fufucode approve list 应列出跨进程待批项（code={listRun.Code}, err={listRun.Err}, out={listRun.Out}）");

        var acceptRun = await RunCliAsync("approve", "accept", pendingApproval!.ApprovalId, "--app-data", fixture.Layout.Root, "--json");
        Assert(acceptRun.Code == 0 && acceptRun.Out.Contains("\"accepted\":true", StringComparison.Ordinal),
            $"独立 fufucode approve accept 应跨进程批准（code={acceptRun.Code}, err={acceptRun.Err}, out={acceptRun.Out}）");

        await ReadUntilSettledAsync(appClient, approvalSession.Id);
        Assert(File.Exists(markerFile) && File.ReadAllText(markerFile) == "approved-by-cli",
            "跨进程 CLI 批准后工具应真实执行并落盘");
    }
    finally
    {
        Console.SetIn(oldIn);
        Console.SetOut(oldOut);
        Console.SetError(oldErr);
        Fufucode.Cli.Program.StartHostForTesting = oldStart;
    }
});

await Case("closure-autodev: GraphNativeExecutor & blind review run via FumoHost, account in H6 pool, stream live & support 3rd-party backends", async () =>
{
    await using var fixture = await Fixture.CreateAsync();

    // 1. Initialize a real git repo in fixture.ProjectDirectory so Graph WorkspaceService forks a real view.
    static async Task GitAsync(string cwd, params string[] gitArgs)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "-c", "user.name=Test", "-c", "user.email=test@localhost" }.Concat(gitArgs))
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0) throw new InvalidOperationException("git failed: " + err);
    }

    File.WriteAllText(Path.Combine(fixture.ProjectDirectory, "README.md"), "# demo\n");
    await GitAsync(fixture.ProjectDirectory, "init");
    await GitAsync(fixture.ProjectDirectory, "add", ".");
    await GitAsync(fixture.ProjectDirectory, "commit", "-m", "init");

    var metadata = new DesktopMetadataStore(fixture.Layout);
    var project = metadata.GetOrCreateProject(fixture.ProjectDirectory);
    GraphProjectService? graphService = null;
    var executor = new GraphNativeExecutor(
        fixture.Layout,
        req => new GraphToolHandler(graphService!, req.ProjectPath, req.Identity))
    {
        StartHostForTesting = false,
    };
    using var service = new GraphProjectService(fixture.Layout.Root, executor);
    graphService = service;
    service.SetProject(project.Id, fixture.ProjectDirectory);
    service.SetPurpose("Verify Graph execution via FumoHost");
    var ticket = service.CreateTicket("graph-via-host", "inspect graph and write artifact", [], ["artifact written"]);

    // Queue a delegated graph_read tool call, then a write_file in the isolated view, then hold final reply so FUI/App can observe live!
    var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Model.ToolCalls.Enqueue(("graph_read", """{"full":false}"""));
    fixture.Model.ToolCalls.Enqueue(("write_file", JsonSerializer.Serialize(new { path = "graph-host-out.txt", content = "from-fumohost" })));
    fixture.Model.Chunks = ["graph-", "via-", "fumohost"];
    fixture.Model.Hold = holdGate.Task;

    var runTask = service.RunTicketAsync(ticket.Id, CancellationToken.None);

    // 2. While the Graph ticket is running inside FumoHost, a second FUI/App client discovers it in host.status and observes live frames!
    await using var watcher = await fixture.ConnectAsync("fui-graph-watcher");
    HostLiveSession? liveGraphSession = null;
    for (var i = 0; i < 120 && liveGraphSession is null; i++)
    {
        var status = await watcher.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null);
        liveGraphSession = status.Sessions.FirstOrDefault(s => s.Busy);
        if (liveGraphSession is null) await Task.Delay(50);
    }
    Assert(liveGraphSession is not null, "FUI/App 应能在 host.status 中实时看到运行中的 Graph 工单会话");
    await Subscribe(watcher, liveGraphSession!.Id);
    holdGate.TrySetResult();
    fixture.Model.Hold = null;

    var watchedFrames = await ReadUntilSettledAsync(watcher, liveGraphSession.Id);
    Assert(watchedFrames.Any(f => Kind(f) == nameof(SessionEvent.TextAppended)),
        "旁观端应实时收到 Graph 工单的流式输出帧");

    await runTask;
    await service.WaitForIdleAsync(CancellationToken.None);

    var snap = service.ReadSnapshot();
    var lastRun = snap.Runs.Last(r => r.TicketId == ticket.Id);
    Assert(lastRun.Status == "Completed" && lastRun.SessionId == liveGraphSession.Id,
        $"Graph 工单应经 FumoHost 完成并记录真实宿主会话 ID（status={lastRun.Status}, detail={lastRun.Detail}）");
    var receiptEntry = snap.Entries.Last(e => e.TicketId == ticket.Id && e.Kind == "run-result");
    using (var receiptDoc = JsonDocument.Parse(receiptEntry.Text))
    {
        Assert(receiptDoc.RootElement.TryGetProperty("candidateManifestPath", out var cp) &&
               cp.ValueKind == JsonValueKind.String && File.Exists(cp.GetString()),
            $"Graph 工单经 FumoHost 执行后应生成真实候选清单（receipt={receiptEntry.Text}）");
    }
    Assert(snap.Entries.Any(e => e.Kind == "workspace-checkpoint"),
        "Graph 工单应经 FumoHost Checkpoint 帧实时记录工作区每轮检查点");

    // 3. Verify H6 global resource pool accurately accounts for the Graph ticket turn & tokens.
    var poolSnap = await watcher.RequestAsync<HostResourceSnapshot>(HostProtocol.Ops.Resources, null);
    Assert(poolSnap.PeakConcurrentTurns >= 1 && poolSnap.TotalInputTokens > 0 && poolSnap.TotalOutputTokens > 0,
        $"Graph 工单回合应真实计入 H6 全局并发与 Token 池（peak={poolSnap.PeakConcurrentTurns}, in={poolSnap.TotalInputTokens}, out={poolSnap.TotalOutputTokens}）");
});

await Case("process: client starts FumoHost on demand and stops it", async () =>
{
    var executable = Path.Combine(AppContext.BaseDirectory,
        HostProtocol.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : ""));
    Assert(File.Exists(executable), "测试输出里有 FumoHost 可执行文件");
    var root = Fixture.NewRoot("process");
    var previous = Environment.GetEnvironmentVariable(Fufucode.Core.Extensions.ExtensionCatalog.RootVariable);
    Environment.SetEnvironmentVariable(Fufucode.Core.Extensions.ExtensionCatalog.RootVariable, Path.Combine(root, "no-extensions"));
    try
    {
        var layout = new AppDataLayout(Path.Combine(root, "data"));
        await using (var client = await HostLauncher.ConnectOrStartAsync(layout, "launcher-test", executable, TimeSpan.FromSeconds(45)))
        {
            Assert(client.Welcome.Pid != Environment.ProcessId && client.Welcome.DataRoot == layout.Root, "连上的是新启动的宿主进程");
            using var process = Process.GetProcessById(client.Welcome.Pid);
            await client.RequestAsync(HostProtocol.Ops.Shutdown, new HostShutdownArgs());
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert(process.ExitCode == 0, "宿主正常退出");
        }
        Assert(HostEndpointFile.Read(layout) is null, "宿主退出后端点文件消失");
    }
    finally
    {
        Environment.SetEnvironmentVariable(Fufucode.Core.Extensions.ExtensionCatalog.RootVariable, previous);
        Fixture.TryDelete(root);
    }
});

await Case("ring: byte cap adapts to RAM, evicts oldest frames, and forces snapshot on evicted resume", async () =>
{
    const long GiB = 1024L * 1024 * 1024;
    const long MiB = 1024L * 1024;
    Assert(HubSession.ComputeMaxRingBytes(8 * GiB) == 4 * MiB, "8 GiB 主机环字节上限为 4 MiB");
    Assert(HubSession.ComputeMaxRingBytes(16 * GiB) == 8 * MiB, "16 GiB 主机环字节上限为 8 MiB");
    Assert(HubSession.ComputeMaxRingBytes(32 * GiB) == 16 * MiB, "32 GiB 主机环字节上限为 16 MiB");
    Assert(HubSession.ComputeMaxRingBytes(64 * GiB) == 32 * MiB, "64 GiB 主机环字节上限为 32 MiB");

    await using var fixture = await Fixture.CreateAsync();
    await using var client = await fixture.ConnectAsync("ring-cap");
    var created = await fixture.CreateSessionAsync(client);
    var firstSub = await Subscribe(client, created.Id);
    var live = fixture.Runtime.Hub.FindLive(created.Id);
    Assert(live is not null, "会话已装载到 Hub");
    live!.MaxRingBytes = 4096;

    var payload = new string('x', 1400);
    for (var i = 0; i < 6; i++) live.EmitNotice("mem-probe", $"{i}:{payload}");

    var (count, bytes) = live.RingStatsForTesting;
    Assert(count >= 1 && count < 6 && bytes <= 4096,
        $"超出字节预算后应淘汰最早帧并保留最新帧（count={count}, bytes={bytes}）");

    // 断线后尝试从已淘汰的序号续订：应回落为完整快照而非漏帧补发。
    await using var resumer = await fixture.ConnectAsync("ring-cap-resume");
    var resumed = await Subscribe(resumer, created.Id, firstSub.Epoch, firstSub.Seq);
    Assert(resumed.Snapshot is not null && resumed.Replayed == 0,
        $"续订点被字节预算淘汰后应返回快照（snapshot={resumed.Snapshot is not null}, replayed={resumed.Replayed}）");
});

await Case("elevation: HostWelcome, HostStatus and RemoteSession report host elevation accurately", async () =>
{
    var previous = HostElevation.IsElevatedOverrideForTesting;
    try
    {
        HostElevation.IsElevatedOverrideForTesting = () => true;
        await using var elevatedFixture = await Fixture.CreateAsync();
        await using var client = await elevatedFixture.ConnectAsync("elev-probe");
        Assert(client.Welcome.IsElevated, "HostWelcome.IsElevated 应反映高权限宿主");
        var status = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null);
        Assert(status.IsElevated, "HostStatus.IsElevated 应反映高权限宿主");

        await using var remote = await RemoteSession.CreateAsync(
            new RemoteSessionOptions(elevatedFixture.Layout, "elev-remote") { StartHost = false },
            new HostCreateArgs(elevatedFixture.ProjectDirectory, Trust: true));
        Assert(remote.HostIsElevated, "RemoteSession.HostIsElevated 应反映高权限宿主");
        Assert(remote.HostPid == client.Welcome.Pid, "RemoteSession.HostPid 应与握手一致");
        Assert(remote.HostEpoch == client.Welcome.HostEpoch, "RemoteSession.HostEpoch 应与握手一致");
    }
    finally
    {
        HostElevation.IsElevatedOverrideForTesting = previous;
    }
});

Console.WriteLine($"Daemon tests: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

static Task<HostSubscribeResult> Subscribe(FumoHostClient client, string sessionId, string? epoch = null, long since = 0) =>
    client.RequestAsync<HostSubscribeResult>(HostProtocol.Ops.Subscribe, new HostSubscribeArgs(sessionId, epoch, since));

static string? Kind(HostFrame frame) =>
    frame.Type == HostProtocol.Frames.Event && frame.Payload.TryGetProperty("$kind", out var kind) ? kind.GetString() : null;

static async Task<List<HostFrame>> ReadUntilAsync(FumoHostClient client, string sessionId, Func<HostFrame, bool> done,
    TimeSpan? limit = null)
{
    var frames = new List<HostFrame>();
    using var timeout = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(30));
    while (true)
    {
        var frame = await client.Frames.ReadAsync(timeout.Token);
        if (frame.Session != sessionId) continue;
        frames.Add(frame);
        if (done(frame)) return frames;
    }
}

static Task<List<HostFrame>> ReadUntilSettledAsync(FumoHostClient client, string sessionId) =>
    ReadUntilAsync(client, sessionId, f => Kind(f) == nameof(SessionEvent.TurnSettled));

static List<HostFrame> Drain(FumoHostClient client, string sessionId)
{
    var frames = new List<HostFrame>();
    while (client.Frames.TryRead(out var frame))
        if (frame.Session == sessionId) frames.Add(frame);
    return frames;
}

static async Task WaitIdleAsync(FumoHostClient client, string sessionId)
{
    HostLiveSession? last = null;
    for (var i = 0; i < 300; i++)
    {
        var status = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null);
        last = status.Sessions.FirstOrDefault(s => s.Id == sessionId);
        if (last is { Busy: false, Activity: SessionActivity.Idle }) return;
        await Task.Delay(50);
    }
    throw new TimeoutException($"会话没有回到空闲：{last}");
}

static async Task<List<RemoteUpdate>> ReadUpdatesUntilAsync(RemoteSession session, Func<RemoteUpdate, bool> done)
{
    var updates = new List<RemoteUpdate>();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    while (true)
    {
        var update = await session.Updates.ReadAsync(timeout.Token);
        updates.Add(update);
        if (done(update)) return updates;
    }
}

static async Task WaitStateAsync(RemoteSession session, Func<HostSessionState, bool> done)
{
    for (var i = 0; i < 300 && !done(session.State); i++) await Task.Delay(50);
    Assert(done(session.State), $"状态没有到位：{session.State}");
}

static void AssertContiguous(IReadOnlyList<HostFrame> frames, long first, string label)
{
    Assert(frames.Count > 0, label + " 收到帧");
    for (var i = 0; i < frames.Count; i++)
        Assert(frames[i].Seq == first + i, $"{label} 第 {i} 帧序号应为 {first + i}，实为 {frames[i].Seq}");
    Assert(frames.Select(f => f.Epoch).Distinct().Count() == 1, label + " 帧属于同一装载");
}

static string AssistantText(IEnumerable<HostFrame> frames) => frames
    .Where(f => Kind(f) == nameof(SessionEvent.MessageFinished))
    .Select(f => HostProtocol.Read<SessionEvent>(f.Payload))
    .OfType<SessionEvent.MessageFinished>()
    .Where(m => m.FinalMessage.Role == MessageRole.Assistant)
    .Select(m => string.Concat(m.FinalMessage.Blocks.OfType<TextBlock>().Select(b => b.Text)))
    .LastOrDefault() ?? "";

static void AssertTimeline(HostSnapshot snapshot, string user, string assistant)
{
    var messages = snapshot.Timeline.Where(e => e.Message is not null).Select(e => e.Message!).ToArray();
    Assert(messages.Any(m => m.Role == MessageRole.User && m.Blocks.OfType<TextBlock>().Any(b => b.Text.Contains(user))),
        $"快照含用户消息「{user}」");
    Assert(messages.Any(m => m.Role == MessageRole.Assistant &&
                             string.Concat(m.Blocks.OfType<TextBlock>().Select(b => b.Text)) == assistant),
        $"快照含助手消息「{assistant}」");
}

static async Task RunGitAsync(string workingDirectory, params string[] args)
{
    var psi = new ProcessStartInfo("git")
    {
        WorkingDirectory = workingDirectory,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    foreach (var arg in args) psi.ArgumentList.Add(arg);
    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to launch git");
    var stderr = await proc.StandardError.ReadToEndAsync();
    await proc.WaitForExitAsync();
    if (proc.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
}

namespace Fufucode.Daemon.Tests
{
    internal sealed class InMemoryScheduleStore : IScheduleStore
    {
        private readonly Lock _gate = new();
        private List<ScheduledTaskItem> _tasks = [];
        public IReadOnlyList<ScheduledTaskItem> Tasks { get { lock (_gate) return _tasks.ToArray(); } }
        public string? LoadError => null;
        public void Reload() { }
        public void Save(IReadOnlyList<ScheduledTaskItem> tasks) { lock (_gate) _tasks = [.. tasks]; }
        public bool TryClaim(string id, string state)
        {
            lock (_gate)
            {
                var idx = _tasks.FindIndex(t => t.Id == id && t.State == "pending");
                if (idx < 0) return false;
                _tasks[idx] = _tasks[idx] with { State = state };
                return true;
            }
        }
        public void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit)
        {
            lock (_gate)
            {
                var idx = _tasks.FindIndex(t => t.Id == id);
                if (idx >= 0) _tasks[idx] = edit(_tasks[idx]);
            }
        }
        public void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit)
        {
            lock (_gate) _tasks = [.. edit(_tasks.ToArray())];
        }
    }

    internal sealed class HostFixtureExtension(
        IScheduleStore scheduleStore,
        Func<string> readSetting,
        Action<string> writeSetting,
        Func<string> runAction,
        Action<string?> onProject) : IExtension
    {
        public IReadOnlyList<Type> Provides => [typeof(IScheduleStore)];

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.Provide(scheduleStore);
            onProject(scope.Context.Project.Path);
            void Handler(string? path) => onProject(path);
            scope.Context.Project.Changed += Handler;
            scope.OnDispose(() => { scope.Context.Project.Changed -= Handler; return ValueTask.CompletedTask; });
            scope.Contribute(new ExtensionSettingsSection("demo", "演示设置",
            [
                new ExtensionSettingField("mode", "模式", ExtensionSettingKind.Choice, readSetting,
                    (v, _) => { writeSetting(v); return ValueTask.CompletedTask; }, ["initial", "fast"])
            ]));
            scope.Contribute(new ExtensionPanel("status", "状态面板", () => new ExtensionPanelSnapshot(
                "状态",
                [new ExtensionPanelMetric("任务", scheduleStore.Tasks.Count.ToString())],
                ["row-1"],
                [new ExtensionPanelAction("ping", "Ping", _ => ValueTask.FromResult(runAction()))])));
            scope.AddDiagramRenderer(new DiagramRenderer(["fake-diag"], [".fdiag"], req =>
                new DiagramRenderResult(true, "image/svg+xml", Encoding.UTF8.GetBytes("svg:" + req.SourceText), null)));
            return Task.CompletedTask;
        }
    }

    /// <summary>每个用例独立的数据根、项目目录、假模型与进程内宿主。</summary>
    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly string _credential;
        private readonly TimeSpan _idle;

        private Fixture(string root, TimeSpan idle)
        {
            Root = root;
            _idle = idle;
            ProjectDirectory = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            Layout = new AppDataLayout(Path.Combine(root, "data"));
            Model = new FakeModelServer();
            _credential = "FUMOHOST_TEST_" + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable(_credential, "loopback-fixture");
            new AppSettingsStore(Layout).Update(s => s with
            {
                Endpoint = new CompatibleEndpoint("loopback", Model.BaseUrl, "main-chat-model", _credential,
                    Api: ModelApi.OpenAiCompletions),
            });
        }

        public string Root { get; }
        public string ProjectDirectory { get; }
        public AppDataLayout Layout { get; }
        public FakeModelServer Model { get; }
        public HostRuntime Runtime { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(TimeSpan? idle = null)
        {
            var fixture = new Fixture(NewRoot("host"), idle ?? TimeSpan.FromMinutes(5));
            await fixture.StartAsync();
            return fixture;
        }

        public static string NewRoot(string label)
        {
            var parent = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } configured
                ? configured
                : Path.GetTempPath();
            return Directory.CreateDirectory(Path.Combine(parent, $"fumohost-{label}-{Guid.NewGuid():N}"[..28])).FullName;
        }

        private async Task StartAsync() =>
            Runtime = await HostRuntime.StartAsync(new(Layout) { IdleGrace = _idle, ExtensionRoots = [] });

        public Task StopAsync() => Runtime.DisposeAsync().AsTask();

        public async Task RestartAsync()
        {
            await StopAsync();
            await StartAsync();
        }

        public Task<FumoHostClient> ConnectAsync(string client) => FumoHostClient.ConnectAsync(Layout, client);

        /// <summary>只连进程内宿主，不拉起外部进程（重启期间重连会一直等进程内宿主回来）。</summary>
        public RemoteSessionOptions RemoteOptions(string kind) =>
            new(Layout, kind) { StartHost = false, ReconnectDelay = TimeSpan.FromMilliseconds(100) };

        public Task<HostSessionInfo> CreateSessionAsync(FumoHostClient client) =>
            client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create, new HostCreateArgs(ProjectDirectory, Trust: true));

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await Model.DisposeAsync();
            Environment.SetEnvironmentVariable(_credential, null);
            TryDelete(Root);
        }

        public static void TryDelete(string root)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (!Directory.Exists(root)) return;
                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(root, true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
            }
        }
    }

    internal sealed class CountingFixtureExtension(Action onActivate) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            onActivate();
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeSpeechService : ISpeechService
    {
        public bool IsSpeaking { get; private set; }
        public bool IsPaused { get; private set; }
        public int Rate { get; set; }
        public int Volume { get; set; } = 100;
        public string Status { get; private set; } = "就绪";
        public string? LastSpoken { get; private set; }
        public int StopCount { get; private set; }
        public event Action? Changed;

        public Task SpeakAsync(string text)
        {
            LastSpoken = text;
            IsSpeaking = true;
            IsPaused = false;
            Status = "正在朗读";
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task PauseAsync()
        {
            IsPaused = true;
            Status = "已暂停";
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task ResumeAsync()
        {
            IsPaused = false;
            Status = "正在朗读";
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public void Stop()
        {
            StopCount++;
            IsSpeaking = false;
            IsPaused = false;
            Status = "已停止";
            Changed?.Invoke();
        }

        public void Dispose() { }
    }

    internal sealed class HostServicesFixtureExtension(IScheduleStore schedules, ISpeechService speech) : IExtension
    {
        public IReadOnlyList<Type> Provides => [typeof(IScheduleStore), typeof(ISpeechService)];

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.Provide(schedules);
            scope.Provide(speech);
            return Task.CompletedTask;
        }
    }
}
