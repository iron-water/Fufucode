// 隔离存档：原 tests/Fufucode.Daemon.Tests/Program.cs 的第三方后端经 FumoHost 执行与异构盲审用例（2026-12-09 随可选后端移出）。

    // 4. Third-party backend execution & heterogeneous blind review via FumoHost (zero NativeCSharpChatSession casts!).
    var thirdPartyRoot = Fixture.NewRoot("graph-3p");
    try
    {
        var extDir = Directory.CreateDirectory(Path.Combine(thirdPartyRoot, "ext")).FullName;
        var backendExtDir = Directory.CreateDirectory(Path.Combine(extDir, "fake-3p-backend")).FullName;
        File.WriteAllText(Path.Combine(backendExtDir, "manifest.json"), """
            { "sdk": 2, "id": "fixture.backend-claude", "version": "1.0.0", "name": "Fake 3P Backend", "category": "backend", "enabledByDefault": true, "fumo": "Stub.dll" }
            """);
        var dataDir = Directory.CreateDirectory(Path.Combine(thirdPartyRoot, "data")).FullName;
        var repoDir = Directory.CreateDirectory(Path.Combine(thirdPartyRoot, "repo")).FullName;
        File.WriteAllText(Path.Combine(repoDir, "a.txt"), "hello\n");
        await GitAsync(repoDir, "init");
        await GitAsync(repoDir, "add", ".");
        await GitAsync(repoDir, "commit", "-m", "init");

        var thirdPartyLayout = new AppDataLayout(dataDir);
        var fakeFactory = new FakeExternalBackendFactory(BackendId.Claude, "claude-sonnet-4", "heterogeneous-review-pass");
        await using var thirdPartyHost = await HostRuntime.StartAsync(new(thirdPartyLayout)
        {
            ExtensionRoots = [extDir],
            ExtensionFactories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["fixture.backend-claude"] = () => [new ExternalBackendFixtureExtension(fakeFactory)],
            },
            ClaudeExecutablePath = typeof(FakeExternalBackendFactory).Assembly.Location,
            SchedulePollInterval = TimeSpan.Zero,
        });

        var thirdPartyExecutor = new GraphNativeExecutor(thirdPartyLayout, _ => null) { StartHostForTesting = false };
        var reviewResult = await ((IGraphIndependentReviewer)thirdPartyExecutor).ReviewAsync(
            new GraphIndependentReviewRun("t-1", "rev-1", "claude-sonnet-4", "Review this diff", 5, repoDir, Backend: "claude"),
            CancellationToken.None);
        Assert(reviewResult.Status == "Completed" &&
               reviewResult.Output.Contains("heterogeneous-review-pass", StringComparison.Ordinal) &&
               reviewResult.ModelUsage?.Model == "claude-sonnet-4" &&
               fakeFactory.OpenCount == 1,
            $"第三方后端异构独立盲审应经 FumoHost 完成且无 NativeCSharpChatSession 强转（status={reviewResult.Status}, out={reviewResult.Output}, model={reviewResult.ModelUsage?.Model}, opens={fakeFactory.OpenCount}）");

        // Also execute a full Graph ticket on the 3rd-party backend and verify it receives the isolated workspace view as working directory.
        var thirdPartyMeta = new DesktopMetadataStore(thirdPartyLayout);
        var thirdPartyProj = thirdPartyMeta.GetOrCreateProject(repoDir);
        using var thirdPartyGraph = new GraphProjectService(thirdPartyLayout.Root, thirdPartyExecutor);
        thirdPartyGraph.SetProject(thirdPartyProj.Id, repoDir);
        await thirdPartyGraph.SaveOptionsAsync(thirdPartyGraph.ReadOptions() with { Backend = "claude", Model = "claude-sonnet-4" });
        thirdPartyGraph.SetPurpose("Execute ticket on third-party backend");
        var thirdPartyTicket = thirdPartyGraph.CreateTicket("3p-exec", "run on claude", [], ["done"]);
        await thirdPartyGraph.RunTicketAsync(thirdPartyTicket.Id, CancellationToken.None);
        await thirdPartyGraph.WaitForIdleAsync(CancellationToken.None);
        var thirdPartySnap = thirdPartyGraph.ReadSnapshot();
        var thirdPartyRun = thirdPartySnap.Runs.Last(r => r.TicketId == thirdPartyTicket.Id);
        Assert(thirdPartyRun.Status == "Completed" && fakeFactory.OpenCount == 2 &&
               fakeFactory.LastWorkingDirectory is { Length: > 0 } &&
               !string.Equals(Path.GetFullPath(fakeFactory.LastWorkingDirectory), Path.GetFullPath(repoDir), StringComparison.OrdinalIgnoreCase),
            $"第三方后端工单执行应经 FumoHost 完成并隔离在任务视图目录（status={thirdPartyRun.Status}, opens={fakeFactory.OpenCount}, cwd={fakeFactory.LastWorkingDirectory}）");
    }
    finally { Fixture.TryDelete(thirdPartyRoot); }

    internal sealed class ExternalBackendFixtureExtension(IBackendSessionFactory factory) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            scope.AddBackend(factory);
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeExternalBackendFactory(BackendId backend, string modelId, string replyText) : IBackendSessionFactory
    {
        public BackendId Backend => backend;
        public int OpenCount { get; private set; }
        public string? LastWorkingDirectory { get; private set; }

        public Task<BackendSessionOpenResult> OpenAsync(BackendSessionOpenRequest request, CancellationToken cancellationToken = default)
        {
            OpenCount++;
            LastWorkingDirectory = request.ProjectPath;
            var chat = new FakeExternalChatSession(modelId, replyText);
            var coordinator = new FakeExternalCoordinator(backend, chat);
            return Task.FromResult(new BackendSessionOpenResult(coordinator, chat, [], false, "ext-" + request.SessionId));
        }
    }

    internal sealed class FakeExternalChatSession(string modelId, string replyText) : IChatSession
    {
        private string _model = modelId;
        public SessionConnection Connection => SessionConnection.Connected;
        public SessionActivity Activity { get; private set; } = SessionActivity.Idle;
        public SessionOutcome? LastOutcome { get; private set; }
        public string? CurrentModel => _model;
        public bool CanSend => Activity == SessionActivity.Idle;
        public bool CanStop => Activity != SessionActivity.Idle;
        public int QueuedCount => 0;
        public event EventHandler<SessionEvent>? Event;

        public void SetModel(string model) => _model = model;

        public Task SendAsync(string text, CancellationToken cancellationToken = default)
        {
            Activity = SessionActivity.Running;
            Event?.Invoke(this, new SessionEvent.ActivityChanged(SessionActivity.Running));
            var msgId = "ext-msg-" + Guid.NewGuid().ToString("N")[..8];
            var usage = new UsageInfo { InputTokens = 12, OutputTokens = 8 };
            Event?.Invoke(this, new SessionEvent.MessageStarted(msgId, MessageRole.Assistant, _model, 1));
            Event?.Invoke(this, new SessionEvent.TextAppended(msgId, 0, replyText));
            var final = new ChatMessage(msgId, MessageRole.Assistant, _model, [new TextBlock(replyText)], usage, true);
            Event?.Invoke(this, new SessionEvent.MessageFinished(msgId, final, usage));
            LastOutcome = SessionOutcome.Completed;
            Activity = SessionActivity.Idle;
            Event?.Invoke(this, new SessionEvent.ActivityChanged(SessionActivity.Idle));
            Event?.Invoke(this, new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal sealed class FakeExternalCoordinator(BackendId backend, FakeExternalChatSession chat) : ISessionCoordinator
    {
        public BackendId Backend => backend;
        public BackendCapabilities Capabilities => BackendCapabilities.For(backend);
        public SessionSnapshot Snapshot { get; } = new(null, ConnectionState.Connected, ActivityState.Idle,
            TaskResult.Unknown, [], [], null, [], [], [], null, SessionFaultKind.None,
            ApprovalAvailability.Unavailable, null);
        public SessionHistory History { get; } = new();
        public event Action<SessionSnapshot>? SnapshotChanged { add { } remove { } }
        public event Action<SessionHistory>? HistoryChanged { add { } remove { } }
        public event Action<RpcResponse>? CommandCompleted { add { } remove { } }
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived { add { } remove { } }
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed { add { } remove { } }
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => [];
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Unavailable;
        public string? ApprovalDiagnostic => null;
        public bool IsInIdleMaintenance => false;
        public bool CanSendPrompt => true;
        public RpcProcessExit? LastProcessExit => null;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CloseAsync() => Task.CompletedTask;
        public Task SendPromptAsync(string text, PromptDelivery delivery = PromptDelivery.Immediate,
            TimeSpan? timeout = null, CancellationToken ct = default, IReadOnlyList<PiPromptImage>? images = null) =>
            chat.SendAsync(text, ct);
        public Task StopAsync(CancellationToken ct = default) => chat.StopAsync(ct);
        public Task<RpcResponse> QueryStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "get_state", true, JsonSerializer.SerializeToElement(new { model = new { id = chat.CurrentModel } }), null));
        public Task<RpcResponse> QueryAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "get_available_models", true, JsonSerializer.SerializeToElement(new { models = new[] { new { id = chat.CurrentModel, name = chat.CurrentModel } } }), null));
        public Task<RpcResponse> SetModelAsync(string provider, string modelId, CancellationToken ct = default)
        {
            chat.SetModel(modelId);
            return Task.FromResult(new RpcResponse("fake", "set_model", true, null, null));
        }
        public Task<RpcResponse> SetThinkingLevelAsync(string level, CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "set_thinking_level", true, null, null));
        public Task<ThinkingLevelAvailability> QueryThinkingLevelsAsync(CancellationToken ct = default) =>
            Task.FromResult(new ThinkingLevelAvailability(["off"], "off", chat.CurrentModel));
        public Task<RpcResponse> QueryCommandsAsync(CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "get_commands", true, JsonSerializer.SerializeToElement(new { commands = Array.Empty<object>() }), null));
        public Task<RpcResponse> QueryEntriesAsync(string? since = null, CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "get_entries", true, JsonSerializer.SerializeToElement(new { entries = Array.Empty<object>(), leafId = (string?)null }), null));
        public Task<RpcResponse> SetSessionNameAsync(string name, CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "set_session_name", true, null, null));
        public Task<RpcResponse> ForkAsync(string entryId, CancellationToken ct = default) =>
            Task.FromResult(new RpcResponse("fake", "fork", false, null, "unsupported"));
        public Task SetExecutionModeAsync(string mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response, CancellationToken ct = default) => Task.CompletedTask;
        public void RestoreHistory(SessionHistory history, bool previousRunInterrupted) { }
        public IDisposable BeginIdleMaintenance() => new NoopDisposable();
        public SessionUsageReport GetUsage() => new(
            new UsageTotals(1, new UsageCounter(12, 12, 1, 0), new UsageCounter(8, 8, 1, 0),
                new UsageCounter(0, 0, 1, 0), new UsageCounter(0, 0, 1, 0), new UsageCounter(20, 20, 1, 0)),
            [], 0);
        public ValueTask DisposeAsync() => chat.DisposeAsync();
        private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
    }
