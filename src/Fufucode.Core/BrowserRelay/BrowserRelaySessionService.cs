using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core.Approvals;
using Fufucode.Core.Backend;
using Fufucode.Core.Security;

namespace Fufucode.Core.BrowserRelay;

/// <summary>
/// 无 UI 依赖的会话、工作区、审批与 Git 差异桥接层：
/// 把 Fufucode.Core 的真实能力（PersistentSessionManager / DesktopMetadataStore / SharedApprovalGate /
/// ChangeRangeQuery / DiffQuery）投影为 HTTP JSON 与真增量 seq 事件流，供 App、FUI 与 Chrome 扩展平级复用。
/// </summary>
public sealed class BrowserRelaySessionService : IAsyncDisposable
{
    private const int RingCapacity = 512;

    private readonly AppDataLayout _layout;
    private readonly DesktopMetadataStore _metadata;
    private readonly PersistentSessionManager? _ownedManager;
    private readonly PersistentSessionManager _manager;
    private readonly ConcurrentDictionary<string, TrackedSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ChannelWriter<BrowserRelayStreamFrame>> _globalListeners = new();
    private long _globalSeq;
    private bool _disposed;

    public BrowserRelaySessionService(
        AppDataLayout layout,
        PersistentSessionManager? manager = null,
        Func<string?>? activeSessionIdAccessor = null,
        Func<string, PersistentSession?>? hostSessionResolver = null,
        Func<string?>? activeProjectPathAccessor = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _metadata = new DesktopMetadataStore(_layout);
        if (manager is null)
        {
            _ownedManager = new PersistentSessionManager(string.Empty, string.Empty, _layout);
            _manager = _ownedManager;
        }
        else
        {
            _manager = manager;
        }
        ActiveSessionIdAccessor = activeSessionIdAccessor;
        HostSessionResolver = hostSessionResolver;
        ActiveProjectPathAccessor = activeProjectPathAccessor;
    }

    public AppDataLayout Layout => _layout;
    public DesktopMetadataStore Metadata => _metadata;
    public PersistentSessionManager Manager => _manager;
    public Func<string?>? ActiveSessionIdAccessor { get; set; }
    public Func<string, PersistentSession?>? HostSessionResolver { get; set; }
    public Func<string?>? ActiveProjectPathAccessor { get; set; }

    public string WorkspaceTreeJson()
    {
        var org = SessionOrganizationBridge.Load(_metadata);
        var archivedProjects = ProjectArchive.LoadSet(_metadata);
        var activeSessionId = ActiveSessionIdAccessor?.Invoke();
        var projects = _metadata.ListProjects();
        var projectList = new List<object>(projects.Count);
        foreach (var project in projects)
        {
            var info = SessionOrganizationBridge.DescribeProject(org, project);
            var sessions = _metadata.ListSessions(project.Id);
            var sessionList = new List<object>(sessions.Count);
            foreach (var s in sessions)
            {
                var pres = SessionPresentation.Load(_metadata, s.Id);
                var archived = pres.Archived || archivedProjects.Contains(project.Id);
                var live = TryGetLive(s.Id);
                var activity = live?.Session.Chat.Activity.ToString() ?? (s.WasActive ? "Running" : "Idle");
                var pendingCount = live?.Approvals.Pending.Count ?? 0;
                sessionList.Add(new
                {
                    id = s.Id,
                    projectId = s.ProjectId,
                    name = SessionTitles.Display(s),
                    backend = BackendCapabilities.StorageId(s.Backend),
                    backendName = BackendCapabilities.For(s.Backend).Name,
                    lastOpenedUtc = s.LastOpened,
                    archived,
                    pinned = pres.Pinned,
                    established = SessionPresence.IsEstablished(_metadata, s),
                    activity,
                    isActiveHostSession = string.Equals(s.Id, activeSessionId, StringComparison.Ordinal),
                    pendingApprovals = pendingCount,
                    parentSessionId = s.ParentSessionId,
                    forkEntryId = s.ForkEntryId
                });
            }
            projectList.Add(new
            {
                id = project.Id,
                path = project.Path,
                name = info.Name,
                sectionId = info.SectionId,
                sectionName = info.SectionName,
                archived = archivedProjects.Contains(project.Id),
                sessions = sessionList
            });
        }
        return JsonSerializer.Serialize(new
        {
            activeSessionId,
            activeProjectPath = ActiveProjectPathAccessor?.Invoke(),
            sections = org.Sections.Select(s => new { id = s.Id, name = s.Name }).ToArray(),
            projects = projectList
        });
    }

    public string PastSessionsJson(IReadOnlyList<string>? cwds)
    {
        var projects = _metadata.ListProjects();
        var archivedProjects = ProjectArchive.LoadSet(_metadata);
        HashSet<string>? filter = cwds is { Count: > 0 }
            ? cwds.Where(p => !string.IsNullOrWhiteSpace(p))
                  .Select(AppDataLayout.NormalizeProjectPath)
                  .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        var items = new List<object>();
        foreach (var project in projects)
        {
            if (archivedProjects.Contains(project.Id)) continue;
            if (filter is not null && !filter.Contains(project.Path)) continue;
            var info = SessionOrganizationBridge.DescribeProject(_metadata, project);
            foreach (var session in _metadata.ListSessions(project.Id))
            {
                if (SessionArchive.IsArchived(_metadata, session, archivedProjects)) continue;
                if (!SessionPresence.IsEstablished(_metadata, session)) continue;
                items.Add(new
                {
                    id = session.Id,
                    projectId = project.Id,
                    cwd = project.Path,
                    projectName = info.Name,
                    title = string.IsNullOrWhiteSpace(session.Name) ? null : session.Name,
                    backend = BackendCapabilities.StorageId(session.Backend),
                    modified = session.LastOpened.ToUnixTimeMilliseconds()
                });
            }
        }
        return JsonSerializer.Serialize(items.OrderByDescending(i =>
        {
            var prop = i.GetType().GetProperty("modified")!;
            return (long)prop.GetValue(i)!;
        }).Take(40).ToArray());
    }

    public string RegisterProjectJson(string projectPath)
    {
        var normalized = AppDataLayout.NormalizeProjectPath(projectPath);
        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"项目目录不存在：{normalized}");
        var trust = _manager.GetProjectTrustStatus(normalized);
        if (trust.RequiresDecision)
            _manager.SetProjectTrustDecision(normalized, ProjectTrustDecision.Trust);
        var project = _metadata.GetOrCreateProject(normalized);
        var info = SessionOrganizationBridge.DescribeProject(_metadata, project);
        return JsonSerializer.Serialize(new
        {
            id = project.Id,
            path = project.Path,
            name = info.Name,
            sectionId = info.SectionId,
            sectionName = info.SectionName
        });
    }

    public async Task<string> CreateSessionJsonAsync(string projectIdOrPath, string? backendId, string? name,
        CancellationToken cancellationToken)
    {
        var project = ResolveProject(projectIdOrPath);
        var backend = string.IsNullOrWhiteSpace(backendId) ? _manager.PreferredBackend : BackendCapabilities.Parse(backendId);
        if (!_manager.IsBackendAvailable(backend))
            throw new InvalidOperationException($"后端 '{BackendCapabilities.For(backend).Name}' 未安装或不可用。");
        var trust = _manager.GetProjectTrustStatus(project.Path);
        if (trust.RequiresDecision)
            _manager.SetProjectTrustDecision(project.Path, ProjectTrustDecision.Trust);
        var created = await _manager.CreateAsync(project.Path, name, cancellationToken, backend).ConfigureAwait(false);
        var tracked = TrackOwned(created);
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> PatchSessionJsonAsync(string sessionId, string? name, bool? archived, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(name))
        {
            try { await tracked.Session.RenameAsync(name.Trim(), cancellationToken).ConfigureAwait(false); }
            catch
            {
                _metadata.SetSessionName(sessionId, name.Trim());
            }
            var pres = SessionPresentation.Load(_metadata, sessionId);
            SessionPresentation.Save(_metadata, sessionId, pres with { NameUserSet = true });
        }
        if (archived is { } arch)
        {
            var pres = SessionPresentation.Load(_metadata, sessionId);
            SessionPresentation.Save(_metadata, sessionId, pres with { Archived = arch });
        }
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> ForkSessionJsonAsync(string sessionId, string? entryId, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var targetEntryId = entryId;
        if (string.IsNullOrWhiteSpace(targetEntryId))
            targetEntryId = tracked.Session.History.LeafId ?? tracked.Session.History.Entries.LastOrDefault()?.Id;
        if (string.IsNullOrWhiteSpace(targetEntryId))
            throw new InvalidOperationException("当前会话没有可分叉的历史节点。");
        var forked = await _manager.ForkAsync(tracked.Session, targetEntryId, cancellationToken).ConfigureAwait(false);
        var childTracked = TrackOwned(forked.Session);
        return BuildSnapshotJson(childTracked);
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        var record = _metadata.GetSession(sessionId);
        var project = _metadata.GetProject(record.ProjectId);
        if (_sessions.TryRemove(sessionId, out var tracked))
            await tracked.DisposeAsync().ConfigureAwait(false);
        SessionDeletion.Delete(_layout, _metadata, project.Path, sessionId);
    }

    public async Task<string> GetEntriesJsonAsync(string sessionId, string? beforeId, int limit, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return BuildEntriesPageJson(tracked, beforeId, Math.Clamp(limit, 1, 200));
    }

    public async Task<string> GetSnapshotJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return BuildSnapshotJson(tracked);
    }

    public async Task SendPromptAsync(string sessionId, string text, IReadOnlyList<ChatImage>? images,
        bool steer, bool followUp, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) && (images is null || images.Count == 0))
            throw new ArgumentException("消息不能为空。");
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var chat = tracked.Session.Chat;
        SessionPresence.MarkEstablished(_metadata, sessionId);
        if (images is { Count: > 0 })
        {
            if (chat is not IChatAttachments attach || !attach.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (steer && chat is NativeCSharpChatSession nativeSteer)
            {
                await nativeSteer.SteerWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
                return;
            }
            await attach.SendWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (steer && chat is NativeCSharpChatSession native)
        {
            await native.SteerAsync(text, cancellationToken).ConfigureAwait(false);
            return;
        }
        if ((steer || followUp) && tracked.Session.Coordinator is ChatSessionCoordinator coord)
        {
            await coord.SendPromptAsync(text, steer ? PromptDelivery.Steer : PromptDelivery.FollowUp,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }
        await chat.SendAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await tracked.Session.Chat.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> DequeueLastJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is not NativeCSharpChatSession native ||
            !native.TryDequeueLast(out var text, out var wasSteering, out _))
            return JsonSerializer.Serialize(new { ok = false, message = "当前没有可撤回的待发消息。" });
        return JsonSerializer.Serialize(new { ok = true, text, wasSteering });
    }

    public async Task<string> GetModelsJsonAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var settings = _manager.Settings.Current;
        var models = new List<object>();
        if (settings.Endpoint is { } ep)
        {
            foreach (var m in ep.AvailableModels)
                models.Add(new { provider = ep.ProviderName, id = m, label = m, current = string.Equals(m, ep.ModelId, StringComparison.Ordinal) });
        }
        TrackedSession? tracked = null;
        if (!string.IsNullOrWhiteSpace(sessionId))
            tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        string[] thinkingLevels = ["off", "low", "medium", "high", "xhigh", "max"];
        if (tracked?.Session.Coordinator is ChatSessionCoordinator coord)
        {
            try
            {
                var resp = await coord.QueryAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
                if (resp.Success && resp.Data is { ValueKind: JsonValueKind.Object } data &&
                    data.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    models.Clear();
                    foreach (var item in arr.EnumerateArray())
                    {
                        var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        var prov = item.TryGetProperty("provider", out var pEl) ? pEl.GetString() : "fumo";
                        var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : id;
                        if (!string.IsNullOrWhiteSpace(id))
                            models.Add(new { provider = prov ?? "fumo", id, label = name ?? id });
                    }
                }
            }
            catch { }
        }
        return JsonSerializer.Serialize(new
        {
            currentModel = tracked?.Session.Chat.CurrentModel ?? settings.Endpoint?.ModelId ?? settings.SelectedModel,
            currentThinking = (tracked?.Session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? settings.ThinkingLevel ?? "off",
            thinkingLevels,
            models
        });
    }

    public async Task<string> SetModelJsonAsync(string sessionId, string provider, string modelId, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            native.SetModel(modelId);
            _manager.Settings.Update(s => s with
            {
                SelectedModel = $"{provider}/{modelId}",
                Endpoint = s.Endpoint is { } ep ? ep with { ModelId = modelId } : null
            });
            tracked.PublishStatus();
            return BuildSnapshotJson(tracked);
        }
        var spec = string.IsNullOrWhiteSpace(provider) ? modelId : $"{provider}/{modelId}";
        await SessionModelPreference.ApplyAsync(tracked.Session, _manager.Settings, spec, cancellationToken).ConfigureAwait(false);
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetThinkingLevelJsonAsync(string sessionId, string level, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            native.SetThinkingLevel(level);
            _manager.Settings.Update(s => s with { ThinkingLevel = level });
            tracked.PublishStatus();
            return BuildSnapshotJson(tracked);
        }
        if (tracked.Session.Coordinator is ChatSessionCoordinator coord)
            await coord.SetThinkingLevelAsync(level, cancellationToken).ConfigureAwait(false);
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetExecutionModeJsonAsync(string sessionId, string mode, CancellationToken cancellationToken)
    {
        if (mode is not ("manual" or "auto" or "full"))
            throw new ArgumentException("执行模式必须是 manual / auto / full。");
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is IExecutionModeSession exec)
            await exec.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
        else if (tracked.Session.Coordinator is ChatSessionCoordinator coord)
            await coord.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> CompactAsync(string sessionId, bool aggressive, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            var summary = await native.CompactContextAsync(aggressive, cancellationToken).ConfigureAwait(false);
            tracked.PublishSnapshotEvent();
            return JsonSerializer.Serialize(new { ok = true, summary });
        }
        throw new InvalidOperationException("当前会话后端不支持远程压缩。");
    }

    public async Task<string> RespondUiJsonAsync(string sessionId, string requestId, string? decision,
        string? value, bool cancelled, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (tracked.Session.Chat is not IExtensionUiSession ui)
            throw new InvalidOperationException("当前会话不支持扩展交互审批。");

        // Try SharedApprovalGate first (cross-surface first-wins synchronization!)
        var gatePending = tracked.Approvals.Pending.FirstOrDefault(p =>
            string.Equals(p.ApprovalId, requestId, StringComparison.Ordinal) ||
            string.Equals(p.ToolCallId, requestId, StringComparison.Ordinal));
        if (gatePending is not null && decision is "approve" or "approve-session" or "deny")
        {
            var resolution = decision == "approve-session"
                ? await tracked.Approvals.DecideForSessionAsync(gatePending.ApprovalId, "browser-extension", cancellationToken).ConfigureAwait(false)
                : await tracked.Approvals.DecideAsync(gatePending.ApprovalId, decision == "approve", "browser-extension", cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new
            {
                ok = resolution.Accepted,
                accepted = resolution.Accepted,
                approved = resolution.Approved,
                message = resolution.Message
            });
        }

        var match = ui.PendingExtensionUiRequests.FirstOrDefault(r =>
            string.Equals(r.Id, requestId, StringComparison.Ordinal) ||
            string.Equals($"{r.Generation:N}:{r.Id}", requestId, StringComparison.Ordinal));
        if (match is null)
            return JsonSerializer.Serialize(new { ok = false, accepted = false, message = "交互请求已关闭或不存在。" });

        PiExtensionUiResponse response = cancelled || decision == "deny"
            ? (match.Method == "confirm" ? PiExtensionUiResponse.Confirm(false) : PiExtensionUiResponse.Cancel())
            : decision == "approve"
                ? PiExtensionUiResponse.Confirm(true)
                : value is not null
                    ? PiExtensionUiResponse.WithValue(value)
                    : PiExtensionUiResponse.Cancel();

        await ui.RespondToExtensionUiAsync(match, response, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { ok = true, accepted = true });
    }

    public async Task<string> GetGitChangesJsonAsync(string projectIdOrPath, CancellationToken cancellationToken)
    {
        var project = ResolveProject(projectIdOrPath);
        var report = await ChangeRangeQuery.WorkspaceAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        var visible = report.Files.Where(f => !IsPathSensitive(evaluator, project.Path, f.Path)).ToArray();
        return JsonSerializer.Serialize(new
        {
            projectId = project.Id,
            projectPath = project.Path,
            available = report.Available,
            root = report.Root,
            error = report.Error,
            files = visible.Select(f => new
            {
                path = f.Path,
                oldPath = f.OldPath,
                kind = f.Kind,
                indexStatus = f.IndexStatus,
                worktreeStatus = f.WorktreeStatus,
                exists = f.Exists,
                isBinary = f.IsBinary,
                addedLines = f.AddedLines,
                removedLines = f.RemovedLines
            }).ToArray()
        });
    }

    public async Task<string> GetGitDiffJsonAsync(string projectIdOrPath, string relativePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("缺少 path 参数。");
        var project = ResolveProject(projectIdOrPath);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        if (IsPathSensitive(evaluator, project.Path, relativePath))
            throw new UnauthorizedAccessException("安全策略禁止预览该文件差异。");
        var diff = await DiffQuery.FileAsync(project.Path, relativePath, cancellationToken: cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new
        {
            path = diff.Path,
            oldPath = diff.OldPath,
            isBinary = diff.IsBinary,
            truncated = diff.Truncated,
            error = diff.Error,
            hunks = diff.Hunks.Select(h => new
            {
                header = h.Header,
                oldStart = h.OldStart,
                oldLines = h.OldLines,
                newStart = h.NewStart,
                newLines = h.NewLines,
                lines = h.Lines.Select(l => new { kind = l.Kind.ToString(), text = l.Text }).ToArray()
            }).ToArray()
        });
    }

    public async Task<(IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot, ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Subscription)>
        SubscribeSessionAsync(string sessionId, long? lastSeq, CancellationToken cancellationToken)
    {
        var tracked = await EnsureTrackedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return tracked.Subscribe(lastSeq);
    }

    public (ChannelReader<BrowserRelayStreamFrame> Reader, IDisposable Subscription) SubscribeGlobal()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<BrowserRelayStreamFrame>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _globalListeners[id] = channel.Writer;
        return (channel.Reader, new GlobalSubscription(this, id, channel.Writer));
    }

    private void BroadcastGlobal(string type, object payload)
    {
        var seq = Interlocked.Increment(ref _globalSeq);
        var frame = new BrowserRelayStreamFrame(seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
        foreach (var writer in _globalListeners.Values)
            writer.TryWrite(frame);
    }

    private ProjectRecord ResolveProject(string projectIdOrPath)
    {
        if (string.IsNullOrWhiteSpace(projectIdOrPath))
        {
            var activePath = ActiveProjectPathAccessor?.Invoke();
            if (!string.IsNullOrWhiteSpace(activePath))
                return _metadata.GetOrCreateProject(activePath);
            throw new KeyNotFoundException("未指定项目且当前无活动项目。");
        }
        return _metadata.ListProjects().FirstOrDefault(p => string.Equals(p.Id, projectIdOrPath, StringComparison.Ordinal))
            ?? _metadata.TryGetProject(AppDataLayout.NormalizeProjectPath(projectIdOrPath))
            ?? throw new KeyNotFoundException($"未找到项目：{projectIdOrPath}");
    }

    private TrackedSession? TryGetLive(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var existing)) return existing;
        var hostSession = HostSessionResolver?.Invoke(sessionId);
        if (hostSession is null) return null;
        return _sessions.GetOrAdd(sessionId, _ => new TrackedSession(this, hostSession, ownedByRelay: false));
    }

    private async Task<TrackedSession> EnsureTrackedAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (TryGetLive(sessionId) is { } live) return live;
        var resumed = await _manager.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return TrackOwned(resumed);
    }

    private TrackedSession TrackOwned(PersistentSession session)
    {
        var tracked = new TrackedSession(this, session, ownedByRelay: true);
        if (_sessions.TryAdd(session.Session.Id, tracked))
            return tracked;
        _ = tracked.DisposeAsync();
        return _sessions[session.Session.Id];
    }

    private string BuildSnapshotJson(TrackedSession tracked)
    {
        var s = tracked.Session;
        var messages = MessageBlockMapper.MapTranscript(s.History.CurrentBranchMessages, s.Chat.CurrentModel);
        var page = messages.Skip(Math.Max(0, messages.Count - 30)).ToArray();
        var pending = BuildPendingUiDtos(tracked);
        var queued = (s.Chat as IQueuedChatSession)?.PendingQueue.QueuedTexts ?? [];
        var thinking = (s.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? _manager.Settings.Current.ThinkingLevel ?? "off";
        var execMode = (s.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual";
        var canImages = (s.Chat as IChatAttachments)?.CanSendImages ?? false;
        var usage = s.Coordinator.GetUsage().Session;

        return JsonSerializer.Serialize(new
        {
            seq = tracked.CurrentSeq,
            session = new
            {
                id = s.Session.Id,
                projectId = s.Project.Id,
                projectPath = s.Project.Path,
                projectName = SessionOrganizationBridge.DescribeProject(_metadata, s.Project).Name,
                name = SessionTitles.Display(s.Session),
                backend = BackendCapabilities.StorageId(s.Session.Backend),
                backendName = BackendCapabilities.For(s.Session.Backend).Name,
                model = s.Chat.CurrentModel,
                thinkingLevel = thinking,
                executionMode = execMode,
                canSendImages = canImages,
                connection = s.Chat.Connection.ToString(),
                activity = s.Chat.Activity.ToString(),
                canSend = s.Chat.CanSend,
                canStop = s.Chat.CanStop,
                queuedCount = s.Chat.QueuedCount,
                queuedTexts = queued,
                planSnippet = (s.Chat as NativeCSharpChatSession)?.CurrentPlanSnippet,
                usage = new { input = usage.Input.Value, output = usage.Output.Value, assistantMessages = usage.AssistantMessageCount }
            },
            hasEarlier = messages.Count > 30,
            totalMessages = messages.Count,
            messages = page.Select(MapChatMessageDto).ToArray(),
            pendingUi = pending
        });
    }

    private static string BuildEntriesPageJson(TrackedSession tracked, string? beforeId, int limit)
    {
        var messages = MessageBlockMapper.MapTranscript(tracked.Session.History.CurrentBranchMessages, tracked.Session.Chat.CurrentModel);
        var end = messages.Count;
        if (!string.IsNullOrWhiteSpace(beforeId))
        {
            for (var i = 0; i < messages.Count; i++)
            {
                if (string.Equals(messages[i].Id, beforeId, StringComparison.Ordinal))
                {
                    end = i;
                    break;
                }
            }
        }
        var start = Math.Max(0, end - limit);
        var slice = messages.Skip(start).Take(end - start).Select(MapChatMessageDto).ToArray();
        return JsonSerializer.Serialize(new
        {
            hasEarlier = start > 0,
            total = messages.Count,
            messages = slice
        });
    }

    private static object MapChatMessageDto(ChatMessage msg) => new
    {
        id = msg.Id,
        role = msg.Role == MessageRole.User ? "user" : "assistant",
        model = msg.Model,
        isComplete = msg.IsComplete,
        blocks = msg.Blocks.Select<MessageBlock, object>(b => b switch
        {
            TextBlock t => new { kind = "text", text = t.Text },
            ThinkingBlock th => new { kind = "thinking", text = th.Text },
            ToolCallBlock tc => new
            {
                kind = "toolCall",
                toolCallId = tc.ToolCallId,
                toolName = tc.ToolName,
                inputJson = tc.InputJson,
                status = tc.Status.ToString(),
                statusText = tc.StatusText,
                output = tc.Output,
                isError = tc.IsErrorOutput,
                durationMs = tc.DurationMs
            },
            _ => new { kind = "unknown" }
        }).ToArray()
    };

    private static object[] BuildPendingUiDtos(TrackedSession tracked)
    {
        var ui = tracked.Session.Chat as IExtensionUiSession;
        if (ui is null) return [];
        var list = new List<object>();
        foreach (var req in ui.PendingExtensionUiRequests)
        {
            var id = $"{req.Generation:N}:{req.Id}";
            list.Add(new
            {
                id,
                rawId = req.Id,
                method = req.Method,
                allowSession = SharedApprovalGate.AllowsSession(req),
                receivedAtUtc = req.ReceivedAt,
                payload = req.Payload
            });
        }
        return list.ToArray();
    }

    private static bool IsPathSensitive(SecurityPolicyEvaluator evaluator, string projectRoot, string relativePath)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        if (clean.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("..", StringComparison.Ordinal))
            return true;
        var full = Path.GetFullPath(Path.Combine(projectRoot, relativePath));
        if (!AppDataLayout.IsUnderDirectory(full, projectRoot)) return true;
        var decision = evaluator.Evaluate(new PureToolCall("read_" + Guid.NewGuid().ToString("N")[..6],
            "read_file", JsonSerializer.Serialize(new { path = relativePath })));
        return decision.Action == SecurityAction.Deny;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var tracked in _sessions.Values)
            await tracked.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
        foreach (var writer in _globalListeners.Values)
            writer.TryComplete();
        _globalListeners.Clear();
    }

    private sealed class GlobalSubscription(BrowserRelaySessionService owner, Guid id, ChannelWriter<BrowserRelayStreamFrame> writer) : IDisposable
    {
        public void Dispose()
        {
            owner._globalListeners.TryRemove(id, out _);
            writer.TryComplete();
        }
    }

    private sealed class TrackedSession : IAsyncDisposable
    {
        private readonly BrowserRelaySessionService _owner;
        private readonly PersistentSession _session;
        private readonly bool _ownedByRelay;
        private readonly SharedApprovalGate _approvals;
        private readonly IExtensionUiSession? _ui;
        private readonly Lock _gate = new();
        private readonly LinkedList<BrowserRelayStreamFrame> _ring = new();
        private readonly ConcurrentDictionary<Guid, ChannelWriter<BrowserRelayStreamFrame>> _subscribers = new();
        private long _seq;
        private bool _disposed;

        public TrackedSession(BrowserRelaySessionService owner, PersistentSession session, bool ownedByRelay)
        {
            _owner = owner;
            _session = session;
            _ownedByRelay = ownedByRelay;
            _ui = session.Chat as IExtensionUiSession;
            _approvals = _ui is not null ? SharedApprovalRegistry.For(_ui) : throw new InvalidOperationException("会话缺少 IExtensionUiSession。");
            _session.Chat.Event += OnChatEvent;
            _approvals.Requested += OnApprovalRequested;
            _approvals.Decided += OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived += OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed += OnUiRequestClosed;
            }
            if (_session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged += OnExecutionModeChanged;
        }

        public PersistentSession Session => _session;
        public SharedApprovalGate Approvals => _approvals;
        public bool OwnedByRelay => _ownedByRelay;
        public long CurrentSeq { get { lock (_gate) return _seq; } }

        public (IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot, ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Sub)
            Subscribe(long? lastSeq)
        {
            var id = Guid.NewGuid();
            var ch = Channel.CreateUnbounded<BrowserRelayStreamFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            List<BrowserRelayStreamFrame> catchup = [];
            var needSnapshot = false;
            lock (_gate)
            {
                _subscribers[id] = ch.Writer;
                if (lastSeq is { } seq && seq > 0)
                {
                    var minSeq = _ring.First?.Value.Seq ?? (_seq + 1);
                    if (seq < minSeq - 1) needSnapshot = true;
                    else catchup = _ring.Where(f => f.Seq > seq).ToList();
                }
                else
                {
                    needSnapshot = true;
                }
            }
            return (catchup, needSnapshot, ch.Reader, new Sub(this, id, ch.Writer));
        }

        public void PublishStatus()
        {
            Emit("status", new
            {
                sessionId = _session.Session.Id,
                activity = _session.Chat.Activity.ToString(),
                connection = _session.Chat.Connection.ToString(),
                model = _session.Chat.CurrentModel,
                thinkingLevel = (_session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? "off",
                executionMode = (_session.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual",
                canSend = _session.Chat.CanSend,
                canStop = _session.Chat.CanStop,
                queuedCount = _session.Chat.QueuedCount
            });
        }

        public void PublishSnapshotEvent()
        {
            var snap = JsonDocument.Parse(_owner.BuildSnapshotJson(this)).RootElement.Clone();
            Emit("snapshot", snap);
        }

        private void OnExecutionModeChanged(string _) => PublishStatus();

        private void OnApprovalRequested(SharedApprovalRequest req)
        {
            Emit("uiRequest", new
            {
                id = req.ApprovalId,
                rawId = req.ToolCallId,
                method = "confirm",
                toolName = req.ToolName,
                summary = req.Summary,
                allowSession = req.AllowSession,
                payload = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.ArgsJson) ? "{}" : req.ArgsJson).RootElement
            });
            _owner.BroadcastGlobal("uiRequest", new
            {
                sessionId = _session.Session.Id,
                projectId = _session.Project.Id,
                projectName = SessionOrganizationBridge.DescribeProject(_owner._metadata, _session.Project).Name,
                approvalId = req.ApprovalId,
                summary = req.Summary ?? req.ToolName,
                allowSession = req.AllowSession
            });
        }

        private void OnApprovalDecided(SharedApprovalResolution res)
        {
            Emit("uiRequestClosed", new { id = res.ApprovalId, accepted = res.Accepted, approved = res.Approved, source = res.Source, message = res.Message });
            _owner.BroadcastGlobal("uiRequestClosed", new { sessionId = _session.Session.Id, approvalId = res.ApprovalId });
        }

        private void OnUiRequestReceived(ExtensionUiRequest req)
        {
            if (req.Method == "confirm") return; // Handled by SharedApprovalGate
            Emit("uiRequest", new
            {
                id = $"{req.Generation:N}:{req.Id}",
                rawId = req.Id,
                method = req.Method,
                allowSession = SharedApprovalGate.AllowsSession(req),
                payload = req.Payload
            });
        }

        private void OnUiRequestClosed(ExtensionUiRequest req)
        {
            if (req.Method == "confirm") return;
            Emit("uiRequestClosed", new { id = $"{req.Generation:N}:{req.Id}" });
        }

        private void OnChatEvent(object? sender, SessionEvent e)
        {
            switch (e)
            {
                case SessionEvent.MessageStarted ms:
                    Emit("messageStarted", new { messageId = ms.MessageId, role = ms.Role == MessageRole.User ? "user" : "assistant", model = ms.Model });
                    break;
                case SessionEvent.BlockStarted bs:
                    Emit("blockStarted", new { messageId = bs.MessageId, contentIndex = bs.ContentIndex, kind = bs.Kind.ToString(), toolCallId = bs.ToolCallId, toolName = bs.ToolName });
                    break;
                case SessionEvent.TextAppended ta:
                    Emit("textDelta", new { messageId = ta.MessageId, contentIndex = ta.ContentIndex, delta = ta.Delta });
                    break;
                case SessionEvent.ThinkingAppended th:
                    Emit("thinkingDelta", new { messageId = th.MessageId, contentIndex = th.ContentIndex, delta = th.Delta });
                    break;
                case SessionEvent.ToolCallAppended tc:
                    Emit("toolDelta", new { messageId = tc.MessageId, contentIndex = tc.ContentIndex, toolCallId = tc.ToolCallId, jsonFragment = tc.JsonFragment });
                    break;
                case SessionEvent.ToolCallStatusChanged st:
                    Emit("toolStatus", new { messageId = st.MessageId, contentIndex = st.ContentIndex, toolCallId = st.ToolCallId, status = st.Status.ToString(), statusText = st.StatusText, durationMs = st.DurationMs });
                    break;
                case SessionEvent.BlockFinished bf:
                    Emit("blockFinished", new
                    {
                        messageId = bf.MessageId,
                        contentIndex = bf.ContentIndex,
                        block = bf.FinalBlock switch
                        {
                            TextBlock t => (object)new { kind = "text", text = t.Text },
                            ThinkingBlock th => new { kind = "thinking", text = th.Text },
                            ToolCallBlock tcb => new { kind = "toolCall", toolCallId = tcb.ToolCallId, toolName = tcb.ToolName, inputJson = tcb.InputJson, status = tcb.Status.ToString(), statusText = tcb.StatusText, output = tcb.Output, isError = tcb.IsErrorOutput, durationMs = tcb.DurationMs },
                            _ => new { kind = "unknown" }
                        }
                    });
                    break;
                case SessionEvent.MessageFinished mf:
                    Emit("messageFinished", new { message = MapChatMessageDto(mf.FinalMessage), usage = mf.CumulativeUsage });
                    break;
                case SessionEvent.ActivityChanged ac:
                    PublishStatus();
                    _owner.BroadcastGlobal("sessionActivity", new { sessionId = _session.Session.Id, projectId = _session.Project.Id, activity = ac.Activity.ToString() });
                    break;
                case SessionEvent.ConnectionChanged:
                    PublishStatus();
                    break;
                case SessionEvent.QueueChanged qc:
                    Emit("queueChanged", new { queuedCount = qc.QueuedCount, queuedTexts = qc.QueuedTexts, steering = qc.Steering });
                    break;
                case SessionEvent.QueueCleared qcl:
                    Emit("queueCleared", new { clearedTexts = qcl.ClearedTexts });
                    break;
                case SessionEvent.TurnSettled ts:
                    Emit("turnSettled", new { outcome = ts.Outcome.ToString(), summary = ts.Summary });
                    _owner.BroadcastGlobal("turnSettled", new { sessionId = _session.Session.Id, projectId = _session.Project.Id, outcome = ts.Outcome.ToString(), summary = ts.Summary });
                    break;
                case SessionEvent.SessionError se:
                    Emit("sessionError", new { kind = se.Kind.ToString(), message = se.Message });
                    break;
            }
        }

        private void Emit(string type, object payload)
        {
            if (_disposed) return;
            BrowserRelayStreamFrame frame;
            lock (_gate)
            {
                var seq = ++_seq;
                frame = new BrowserRelayStreamFrame(seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
                _ring.AddLast(frame);
                while (_ring.Count > RingCapacity) _ring.RemoveFirst();
            }
            foreach (var writer in _subscribers.Values)
                writer.TryWrite(frame);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            _session.Chat.Event -= OnChatEvent;
            _approvals.Requested -= OnApprovalRequested;
            _approvals.Decided -= OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived -= OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed -= OnUiRequestClosed;
            }
            if (_session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged -= OnExecutionModeChanged;
            foreach (var w in _subscribers.Values) w.TryComplete();
            _subscribers.Clear();
            if (_ownedByRelay)
                await _session.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class Sub(TrackedSession owner, Guid id, ChannelWriter<BrowserRelayStreamFrame> writer) : IDisposable
        {
            public void Dispose()
            {
                owner._subscribers.TryRemove(id, out _);
                writer.TryComplete();
            }
        }
    }
}
