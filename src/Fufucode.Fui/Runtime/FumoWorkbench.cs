using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession
{
    public async Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _operations.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return action switch
            {
                "resume" => SessionChoices(includeMissing: false, allProjects: true),
                "resume-all" => SessionChoices(includeMissing: true, allProjects: true),
                "tree" => SessionChoices(includeMissing: true, allProjects: false),
                "fork" => await ForkChoicesAsync(ct),
                "move" => MoveTargetChoices(),
                "skills" => BuildRuntimeCatalog().SkillChoices(),
                "capabilities" => BuildRuntimeCatalog().CapabilityChoices(),
                "model" => (await ModelsAsync(ct))
                    .OrderByDescending(m => string.Equals(m.Id, Model, StringComparison.Ordinal))
                    .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m =>
                {
                    var currentEffort = m.Id == Model
                        ? ThinkingLevel
                        : ResolvePreferredEffort(m);
                    IReadOnlyList<string> efforts = m.Reasoning.Count == 0
                        ? FuiThinkingLevels.All
                        : FuiThinkingLevels.OrderWithOff(m.Reasoning);
                    var effortLines = efforts.Select(level =>
                        (string.Equals(level, currentEffort, StringComparison.OrdinalIgnoreCase) ? "● " : "○ ") +
                        FuiThinkingLevels.Format(level));
                    var facts = new[]
                    {
                        m.Id == Model ? "当前模型" : null,
                        m.ContextLength is > 0 ? FuiProviderSetup.CompactTokens(m.ContextLength.Value) + " context" : null,
                        m.Reasoning.Count == 0 ? "端点未声明；FUMO 支持低/中/高/很高/最高" : null
                    }.Where(value => value is not null);
                    return new FuiChoice(
                        m.Id,
                        m.Name,
                        "EFFORT\n" + string.Join("\n", effortLines) + "\n\n" + m.Id +
                        (facts.Any() ? "\n" + string.Join(" · ", facts) : ""),
                        SearchText: m.Id + "\n" + m.Name,
                        Efforts: m.Reasoning,
                        CurrentEffort: currentEffort,
                        ContextLength: m.ContextLength);
                }).ToArray(),
                "thinking" => await ThinkingChoicesAsync(ct),
                "mode" => ModeChoices(),
                _ => throw new ArgumentException($"没有选择器：{action}")
            };
        }
        finally { _operations.Release(); }
    }

    public async Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        await _operations.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (action is "queue" or "steer") return await DeliverAsync(action, argument, ct);
            if (action == "usage")
            {
                Empty(argument, action);
                // A live tool loop can alter in-memory history. Query its atomic persisted checkpoint rather
                // than race the worker or fabricate counters from incomplete streaming content.
                var active = _workerPending;
                var saved = ReadOnlySessionReport.Load(_project.Manager.Layout, Project, Id);
                return new(FuiTranscript.Usage(saved.History, active));
            }
            // Native BeginIdleMaintenance atomically reserves the session against a later submit. Check the
            // chat too: the worker may have accepted a prompt but not yet published ActivityChanged.
            using var idle = ReserveIdle();
            switch (action)
            {
                case "new":
                    Empty(argument, action);
                    return new(Replacement: await OpenSelectedAsync(_project, Project, null, ct));
                case "resume":
                {
                    var id = Required(argument, "会话 ID");
                    if (id == Id) return new("已在当前会话。");
                    var target = SelectSession(_project.Manager, Project, id, false, allowOtherProjects: true)!;
                    var targetProject = _project.Manager.Metadata.GetProject(target.ProjectId).Path;
                    var trust = _project.Manager.GetProjectTrustStatus(targetProject);
                    if (trust.RequiresDecision)
                        throw new InvalidOperationException($"目标项目尚未确认信任，请先以该项目启动或信任：{targetProject}");
                    if (!string.Equals(targetProject, Project, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        await _project.Extensions.SetProjectAsync(targetProject);
                    return new(Replacement: await OpenSelectedAsync(_project, targetProject, target, ct));
                }
                case "tree":
                {
                    var id = Required(argument, "会话 ID");
                    if (id == Id) return new("已在当前会话。");
                    var target = SelectSession(_project.Manager, Project, id, false, allowOtherProjects: true)!;
                    if (!SessionChoices(includeMissing: true).Any(s => s.Value == target.Id)) throw new InvalidOperationException("会话不属于当前分叉树。");
                    return new(Replacement: await OpenSelectedAsync(_project, _project.Manager.Metadata.GetProject(target.ProjectId).Path, target, ct));
                }
                case "fork":
                    var entry = Required(argument, "分叉点 ID");
                    var fork = await _project.Manager.ForkAsync(_session, entry, ct);
                    // Core copies history/model into a new native session but not thinking or permission mode.
                    // Never silently upgrade a read-only parent, nor carry its elevated execution mode into a new session.
                    var child = await AttachAsync(_project, fork.Session, false, true, ct, async () =>
                    {
                        var parentThinking = await _session.Coordinator.QueryThinkingLevelsAsync(ct);
                        if (parentThinking.CurrentLevel is { } level)
                            RequireSuccess(await fork.Session.Coordinator.SetThinkingLevelAsync(level, ct));
                        if (fork.Session.Chat is not IExecutionModeSession childModes)
                            throw new InvalidOperationException("分叉无法确认原生权限模式。");
                        var mode = (_session.Chat as IExecutionModeSession)?.ExecutionMode == "plan" ? "plan" : childModes.ExecutionMode;
                        await childModes.SetExecutionModeAsync(mode, ct);
                    });
                    return new(Replacement: child);
                case "move":
                    return await ExecuteMoveAsync(argument, ct);
                case "rename":
                    var name = Required(argument, "名称");
                    await _session.RenameAsync(name, ct);
                    try
                    {
                        var pres = SessionPresentation.Load(_project.Manager.Metadata, Id);
                        SessionPresentation.Save(_project.Manager.Metadata, Id, pres with { NameUserSet = true, NameAutoAttempted = true });
                    }
                    catch { }
                    return new($"会话名称：{_session.Session.Name}");
                case "export":
                    var path = await FuiTranscript.ExportAsync(await SnapshotAsync(ct), _session, _project.Manager.Layout, argument, ct);
                    return new(path);
                case "model":
                {
                    var model = Required(argument, "模型 ID");
                    var catalogModel = (await ModelsAsync(ct)).FirstOrDefault(m => m.Id == model)
                        ?? throw new ArgumentException($"端点目录没有模型：{model}");
                    var targetEffort = ResolvePreferredEffort(catalogModel);
                    var prevModel = Model;
                    var prevEffort = ThinkingLevel;
                    try
                    {
                        RequireSuccess(await _session.Coordinator.SetModelAsync("fumo", model, ct));
                        if (Model != model) throw new InvalidOperationException("FUMO 未确认模型变更。");
                        RequireSuccess(await _session.Coordinator.SetThinkingLevelAsync(targetEffort, ct));
                        if ((await _session.Coordinator.QueryThinkingLevelsAsync(ct)).CurrentLevel != targetEffort)
                            throw new InvalidOperationException("FUMO 未确认思考等级变更。");
                        await SaveSettingsAsync(ct);
                        PersistDefaultModelAndEffort(model, targetEffort);
                        return new($"模型：{model} · effort {FuiThinkingLevels.Format(targetEffort)}");
                    }
                    catch
                    {
                        if (!string.IsNullOrWhiteSpace(prevModel))
                            try { await _session.Coordinator.SetModelAsync("fumo", prevModel, CancellationToken.None); } catch { }
                        if (!string.IsNullOrWhiteSpace(prevEffort))
                            try { await _session.Coordinator.SetThinkingLevelAsync(prevEffort, CancellationToken.None); } catch { }
                        throw;
                    }
                }
                case "model-effort":
                {
                    var modelEffort = Required(argument, "模型 ID 与 effort").Split('\n', 2, StringSplitOptions.None);
                    if (modelEffort.Length != 2 || string.IsNullOrWhiteSpace(modelEffort[1]))
                        throw new ArgumentException("模型与 effort 参数不完整。");
                    var nextModel = modelEffort[0].Trim();
                    var nextEffort = FuiThinkingLevels.Normalize(modelEffort[1]);
                    if (!(await ModelsAsync(ct)).Any(m => m.Id == nextModel))
                        throw new ArgumentException($"端点目录没有模型：{nextModel}");
                    var previousModel = Model;
                    var previousEffort = ThinkingLevel;
                    try
                    {
                        RequireSuccess(await _session.Coordinator.SetModelAsync("fumo", nextModel, ct));
                        if (Model != nextModel) throw new InvalidOperationException("FUMO 未确认模型变更。");
                        if (!(await ThinkingChoicesAsync(ct)).Any(choice => choice.Value == nextEffort))
                            throw new ArgumentException($"此模型不可选的思考等级：{nextEffort}");
                        RequireSuccess(await _session.Coordinator.SetThinkingLevelAsync(nextEffort, ct));
                        if ((await _session.Coordinator.QueryThinkingLevelsAsync(ct)).CurrentLevel != nextEffort)
                            throw new InvalidOperationException("FUMO 未确认思考等级变更。");
                        await SaveSettingsAsync(ct);
                        PersistDefaultModelAndEffort(nextModel, nextEffort);
                        return new($"模型：{nextModel} · effort {FuiThinkingLevels.Format(nextEffort)}");
                    }
                    catch
                    {
                        if (!string.IsNullOrWhiteSpace(previousModel))
                            try { await _session.Coordinator.SetModelAsync("fumo", previousModel, CancellationToken.None); } catch { }
                        if (!string.IsNullOrWhiteSpace(previousEffort))
                            try { await _session.Coordinator.SetThinkingLevelAsync(previousEffort, CancellationToken.None); } catch { }
                        throw;
                    }
                }
                case "thinking":
                    var thinking = FuiThinkingLevels.Normalize(Required(argument, "思考等级"));
                    if (!(await ThinkingChoicesAsync(ct)).Any(c => c.Value == thinking))
                        throw new ArgumentException($"此模型不可选的思考等级：{thinking}");
                    RequireSuccess(await _session.Coordinator.SetThinkingLevelAsync(thinking, ct));
                    if ((await _session.Coordinator.QueryThinkingLevelsAsync(ct)).CurrentLevel != thinking)
                        throw new InvalidOperationException("FUMO 未确认思考等级变更。");
                    await SaveSettingsAsync(ct);
                    if (!string.IsNullOrWhiteSpace(Model))
                        PersistDefaultModelAndEffort(Model, thinking);
                    return new($"思考等级：{FuiThinkingLevels.Format(thinking)}");
                case "reload":
                case "kernel":
                {
                    var kernelArg = argument.Trim();
                    var sendReload = action == "reload" || kernelArg.Length == 0 ||
                                     kernelArg.Equals("reload", StringComparison.OrdinalIgnoreCase);
                    if (!sendReload && !kernelArg.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException($"未知 /kernel 子命令：{kernelArg}。可选：reload、rollback。");
                    if (_session.Chat is not NativeCSharpChatSession seed) throw new NotSupportedException("当前后端不是 FUMO。");
                    await seed.SendAsync(sendReload ? "/reload" : "/kernel rollback", ct);
                    return new("已提交内核指令");
                }
                case "compact":
                {
                    if (_session.Chat is not NativeCSharpChatSession nativeCompact)
                        throw new InvalidOperationException("当前会话不支持手动上下文压缩。");
                    var aggressive = argument.Contains("force", StringComparison.OrdinalIgnoreCase) ||
                                     argument.Contains("aggressive", StringComparison.OrdinalIgnoreCase);
                    var summary = await nativeCompact.CompactContextAsync(aggressive, ct);
                    return new(summary);
                }
                case "mode":
                    var mode = Required(argument, "执行模式").ToLowerInvariant();
                    if (ModeChoices().All(choice => choice.Value != mode))
                        throw new ArgumentException($"未知执行模式：{mode}");
                    if (_session.Chat is not IExecutionModeSession modes)
                        throw new InvalidOperationException("当前 FUMO 会话不支持执行模式。");
                    await modes.SetExecutionModeAsync(mode, ct);
                    if (!string.Equals(modes.ExecutionMode, mode, StringComparison.Ordinal))
                        throw new InvalidOperationException("FUMO 未确认执行模式变更。");
                    await SaveSettingsAsync(ct);
                    return new($"执行模式：{ModeChoices().First(choice => choice.Value == mode).Label}");
                default: throw new ArgumentException($"未知工作台操作：{action}");
            }
        }
        finally { _operations.Release(); }
    }

    private CancellationTokenSource BeginOperation(CancellationToken ct)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _workbenchLifetime.Token);
        }
    }

    private IDisposable ReserveIdle()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_workerPending || _session.Chat.QueuedCount != 0)
                throw new InvalidOperationException("会话仍在运行；请等待结束或先停止。");
            return _session.Coordinator.BeginIdleMaintenance();
        }
    }

    private IReadOnlyList<FuiChoice> MoveTargetChoices()
    {
        var metadata = _project.Manager.Metadata;
        var layout = _project.Manager.Layout;
        var org = SessionOrganizationBridge.Load(metadata);
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var allProjects = SessionOrganizationBridge.OrderProjects(metadata, metadata.ListProjects())
            .Where(p => !SessionOrganizationBridge.IsScratchWorkspace(layout, p.Path) && Directory.Exists(p.Path))
            .ToArray();

        // 按桌面端三级制统计各项目下的已成立会话数（遵循 SessionPlacement 展示归属）。
        var sessionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in metadata.ListAllSessions())
        {
            var effectiveProjectId = org.Sessions.TryGetValue(record.Id, out var placement)
                ? placement.ProjectId
                : record.ProjectId;
            if (string.IsNullOrWhiteSpace(effectiveProjectId)) continue;
            if (SessionArchive.IsArchived(metadata, record, archivedProjects)) continue;
            if (!SessionPresence.IsEstablished(metadata, record)) continue;
            sessionCounts[effectiveProjectId] = sessionCounts.GetValueOrDefault(effectiveProjectId) + 1;
        }

        var choices = new List<FuiChoice>(allProjects.Length + org.Sections.Count + 4);
        var placedIds = new HashSet<string>(StringComparer.Ordinal);

        void AppendProject(ProjectRecord project, ProjectDisplayInfo info, bool archived)
        {
            placedIds.Add(project.Id);
            var isCurrent = string.Equals(project.Id, _session.Project.Id, StringComparison.Ordinal);
            var count = sessionCounts.GetValueOrDefault(project.Id);
            var label = info.Name + (isCurrent ? "  (当前项目)" : archived ? "  (已归档)" : "");
            var detail = string.Join(" · ", new[]
            {
                info.SectionName is { Length: > 0 } s ? $"分区：{s}" : "未分区",
                $"{count} 个会话",
                archived ? "移入后自动取消归档" : null,
                project.Path
            }.Where(v => !string.IsNullOrWhiteSpace(v)));
            var search = string.Join(" ", new[]
            {
                info.Name, info.SectionName, project.Path, info.Folder, project.Id
            }.Where(v => !string.IsNullOrWhiteSpace(v)));
            choices.Add(new FuiChoice("project:" + project.Id, label, detail, SearchText: search));
        }

        // 一级：分区 → 二级：项目（与桌面端 Overview 三级树一致）。
        foreach (var section in org.Sections)
        {
            var inSection = allProjects
                .Where(p => !archivedProjects.Contains(p.Id))
                .Select(p => (Project: p, Info: SessionOrganizationBridge.DescribeProject(org, p)))
                .Where(x => string.Equals(x.Info.SectionId, section.Id, StringComparison.Ordinal))
                .ToArray();
            if (inSection.Length == 0) continue;
            choices.Add(FuiChoiceGroups.Header($"分区 · {section.Name} ({inSection.Length})"));
            foreach (var item in inSection) AppendProject(item.Project, item.Info, archived: false);
        }

        // 未归入分区的活跃项目。
        var unsectioned = allProjects
            .Where(p => !archivedProjects.Contains(p.Id) && !placedIds.Contains(p.Id))
            .Select(p => (Project: p, Info: SessionOrganizationBridge.DescribeProject(org, p)))
            .ToArray();
        if (unsectioned.Length > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"项目 · 未分区 ({unsectioned.Length})"));
            foreach (var item in unsectioned) AppendProject(item.Project, item.Info, archived: false);
        }

        // 已归档项目（移入会自动恢复为活跃项目）。
        var archivedList = allProjects
            .Where(p => archivedProjects.Contains(p.Id) && !placedIds.Contains(p.Id))
            .Select(p => (Project: p, Info: SessionOrganizationBridge.DescribeProject(org, p)))
            .ToArray();
        if (archivedList.Length > 0)
        {
            choices.Add(FuiChoiceGroups.Header($"已归档项目 ({archivedList.Length})"));
            foreach (var item in archivedList) AppendProject(item.Project, item.Info, archived: true);
        }

        return choices;
    }

    private async Task<FuiActionResult> ExecuteMoveAsync(string argument, CancellationToken ct)
    {
        var raw = Required(argument, "目标项目或目录路径");
        string? targetProjectId = null;
        string? targetPath = null;
        var createDirectory = false;

        if (raw.StartsWith("project:", StringComparison.Ordinal))
        {
            targetProjectId = raw["project:".Length..].Trim();
        }
        else if (raw.StartsWith("mkdir:", StringComparison.Ordinal))
        {
            targetPath = raw["mkdir:".Length..].Trim();
            createDirectory = true;
        }
        else if (raw.StartsWith("path:", StringComparison.Ordinal))
        {
            targetPath = raw["path:".Length..].Trim();
        }
        else if (FuiMoveDirectorySource.LooksLikePath(raw))
        {
            targetPath = raw;
        }
        else
        {
            // 非路径形态优先按已有项目显示名/目录名匹配，未命中则按相对目录路径解析（新目录自动建项）。
            var metadata = _project.Manager.Metadata;
            var layout = _project.Manager.Layout;
            var org = SessionOrganizationBridge.Load(metadata);
            var matches = metadata.ListProjects()
                .Where(p => !SessionOrganizationBridge.IsScratchWorkspace(layout, p.Path) && Directory.Exists(p.Path))
                .Where(p =>
                {
                    var info = SessionOrganizationBridge.DescribeProject(org, p);
                    var baseName = Path.GetFileName(p.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    return string.Equals(info.Name, raw, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(baseName, raw, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(p.Id, raw, StringComparison.Ordinal);
                })
                .ToArray();
            if (matches.Length == 1) targetProjectId = matches[0].Id;
            else if (matches.Length > 1)
                throw new InvalidOperationException($"项目名“{raw}”匹配多个项目，请输入完整路径或运行 /move 打开选择器。");
            else targetPath = raw;
        }

        SessionMoveResult moved;
        try
        {
            moved = await _project.Manager.MoveSessionAsync(
                _session, targetProjectId, targetPath, createDirectory, ct);
        }
        catch (ProjectTrustDecisionRequiredException trustError)
        {
            throw new InvalidOperationException($"目标项目尚未确认信任，请先以该项目启动或信任：{trustError.Status.ProjectPath}", trustError);
        }

        await _project.Extensions.SetProjectAsync(moved.TargetProject.Path);
        var hadMessages = CheckPersistedHistory(_project.Manager.Layout, moved.Session.Session);
        var replacement = await AttachAsync(_project, moved.Session, isNew: false, hadMessages, ct);

        var location = moved.TargetSectionName is { Length: > 0 } sec
            ? $"项目「{moved.TargetProjectName}」（分区：{sec}）"
            : $"项目「{moved.TargetProjectName}」";
        var prefix = moved.CreatedProject
            ? $"已自动新建项目「{moved.TargetProjectName}」并移入当前会话"
            : $"已将当前会话移动到{location}";
        var assets = moved.RelocatedAssets > 0 ? $" · 已迁移 {moved.RelocatedAssets} 张图片资产" : "";
        return new FuiActionResult($"{prefix} · {moved.TargetProject.Path}{assets}", Replacement: replacement);
    }

    private IReadOnlyList<FuiChoice> SessionChoices(bool includeMissing, bool allProjects = false)
    {
        var metadata = _project.Manager.Metadata;
        var org = SessionOrganizationBridge.Load(metadata);
        var projects = metadata.ListProjects().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var all = metadata.ListAllSessions();
        var byId = all.ToDictionary(s => s.Id, StringComparer.Ordinal);
        string Family(SessionRecord s)
        {
            HashSet<string> seen = [];
            while (s.ParentSessionId is { } p && seen.Add(s.Id) && byId.TryGetValue(p, out var parent)) s = parent;
            return s.ProjectId;
        }
        var source = allProjects ? all : all.Where(s => Family(s) == Family(_session.Session));

        var items = new List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)>();
        var archivedFallback = new List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)>();

        foreach (var record in source)
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            var sameProject = string.Equals(record.ProjectId, _session.Project.Id, StringComparison.Ordinal);
            projects.TryGetValue(record.ProjectId, out var proj);
            if (allProjects && proj is not null && !Directory.Exists(proj.Path)) continue;
            var projInfo = proj is null ? null : SessionOrganizationBridge.DescribeProject(org, proj);

            var pres = SessionPresentation.Load(metadata, record.Id);
            var isArchived = pres.Archived || archivedProjects.Contains(record.ProjectId);
            var (exists, readable, count, preview) = InspectSessionSummary(record);
            var isLegacyJson = !exists && !string.IsNullOrWhiteSpace(record.FilePath) &&
                record.FilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(record.FilePath);
            var established = count > 0 || pres.HasUserMessage || !string.IsNullOrWhiteSpace(record.Name);

            var fumoDir = Path.Combine(_project.Manager.Layout.ProjectSessionsDirectory(record.ProjectId), "fumo");
            var otherBusy = record.Id != Id && SessionTurnLock.IsBusy(fumoDir, record.Id, out _);
            var entry = (record, proj, projInfo, pres, sameProject, exists, readable, count, preview, otherBusy, isArchived, isLegacyJson);

            if (!includeMissing && record.Id != Id)
            {
                if (!exists || !readable || !established) continue;
                if (isArchived)
                {
                    archivedFallback.Add(entry);
                    continue;
                }
            }

            items.Add(entry);
        }

        // Order: resumable readable sessions ahead of missing/legacy -> active before archived -> current project -> pinned -> most recent.
        List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)> SortEntries(
                IEnumerable<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
                    bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)> list) =>
            allProjects
                ? list
                    .OrderByDescending(x => x.Record.Id == Id)
                    .ThenByDescending(x => x.Exists && x.Readable)
                    .ThenBy(x => x.IsArchived)
                    .ThenByDescending(x => x.SameProject)
                    .ThenByDescending(x => x.Pres.Pinned)
                    .ThenByDescending(x => x.Record.LastOpened)
                    .ToList()
                : list.ToList();

        FuiChoice BuildChoice((SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson) item)
        {
            var record = item.Record;
            var shortId = record.Id.Length <= 8 ? record.Id : record.Id[..8];
            var baseTitle = !string.IsNullOrWhiteSpace(record.Name)
                ? record.Name!
                : item.Preview ?? (item.Exists && item.Readable && item.Count == 0 ? $"空会话 · {shortId}" : $"未命名 · {shortId}");
            var projName = item.ProjInfo?.Name;
            var projTag = item.ProjInfo is { SectionName.Length: > 0 } pi
                ? $"{pi.SectionName}/{pi.Name}"
                : projName;
            var pinPrefix = item.Pres.Pinned ? "★ " : "";
            var label = pinPrefix + baseTitle + (!item.SameProject && projTag is { Length: > 0 } ? $"  [{projTag}]" : "");

            var state = record.Id == Id
                ? (_workerPending ? "当前 · 运行中" : "当前")
                : item.OtherBusy ? "其他端运行中"
                : item.IsLegacyJson ? "旧快照(不可恢复)"
                : !item.Exists ? "空会话"
                : !item.Readable ? "历史不可读"
                : $"{item.Count} 条消息";
            var detail = string.Join(" · ", new[]
            {
                item.IsArchived && record.Id != Id ? "已归档" : null,
                state,
                !item.SameProject ? projTag : null,
                record.LastOpened.ToLocalTime().ToString("g"),
                shortId,
                item.Proj?.Path
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            var search = string.Join(" ", new[]
            {
                record.Name, item.Preview, projName, item.ProjInfo?.SectionName, item.Proj?.Path, record.Id,
                item.IsArchived ? "已归档 archived" : null
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            return new FuiChoice(record.Id, label, detail, record.ParentSessionId, SearchText: search);
        }

        var ordered = SortEntries(items);
        var choices = new List<FuiChoice>(ordered.Count + archivedFallback.Count + 1);
        foreach (var item in ordered)
            choices.Add(BuildChoice(item));

        // If no other active sessions exist, surface readable archived sessions directly inside /resume
        // instead of leaving the user stuck on a single-item 1/1 list.
        var hasOtherActive = ordered.Any(x => x.Record.Id != Id);
        if (!includeMissing && !hasOtherActive && archivedFallback.Count > 0)
        {
            var sortedArchived = SortEntries(archivedFallback);
            choices.Add(FuiChoiceGroups.Header($"已归档会话 ({sortedArchived.Count})"));
            foreach (var item in sortedArchived)
                choices.Add(BuildChoice(item));
        }
        return choices;
    }

    private (bool Exists, bool Readable, int Count, string? Preview) InspectSessionSummary(SessionRecord record)
    {
        var path = NativeSessionFactory.SessionFilePath(_project.Manager.Layout, record.ProjectId, record.Id);
        if (!File.Exists(path)) return (false, false, 0, null);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var parsed = PersistentSessionManager.ParseNativeMessages(stream);
            if (parsed is null) return (true, false, 0, null);
            string? preview = null;
            foreach (var message in parsed.Messages)
            {
                if (message.Role != PureAgentRole.User || string.IsNullOrWhiteSpace(message.Content)) continue;
                if (message.Content.StartsWith("[预算提示]", StringComparison.Ordinal)) continue;
                var line = TerminalText.SingleLine(message.Content).Trim();
                if (line.Length == 0) continue;
                preview = line.Length <= 42 ? line : line[..42] + "…";
                break;
            }
            return (true, true, parsed.Messages.Count, preview);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return (true, false, 0, null);
        }
    }

    private async Task<IReadOnlyList<FuiChoice>> ForkChoicesAsync(CancellationToken ct)
    {
        using var idle = ReserveIdle();
        var history = await SnapshotAsync(ct);
        return history.Entries.Where(e => e.OnCurrentBranch && e.Message?.Role == "user")
            .Select(e => new FuiChoice(e.Id, string.Join(" ", e.Message!.Content.OfType<PiTextBlock>().Select(t => t.Text)) is { Length: > 0 } text
                    ? text : e.Id, e.Id)).Reverse().ToArray();
    }

    private async Task<SessionHistory> SnapshotAsync(CancellationToken ct)
    {
        // Enumerate only for an explicit action. Unlike Coordinator.GetUsage, the entry store preserves null vs zero.
        var response = await _session.Coordinator.QueryEntriesAsync(cancellationToken: ct);
        RequireSuccess(response);
        var history = new SessionHistory();
        history.ApplyEntriesResponse(response.Data ?? throw new InvalidDataException("FUMO 未返回会话历史。"), replace: true);
        return history;
    }

    private sealed record CatalogModel(string Id, string Name, IReadOnlyList<string> Reasoning, long? ContextLength,
        string? DefaultReasoning = null);

    private async Task<IReadOnlyList<CatalogModel>> ModelsAsync(CancellationToken ct)
    {
        var response = await _session.Coordinator.QueryAvailableModelsAsync(ct);
        ct.ThrowIfCancellationRequested();
        RequireSuccess(response);
        if (response.Data is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("端点未返回模型目录。");
        var parsed = models.EnumerateArray().Select(row =>
        {
            var id = row.GetProperty("id").GetString() ?? throw new InvalidDataException("端点目录包含无 ID 的模型。");
            var name = row.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString() : null;
            var levels = row.TryGetProperty("reasoningLevels", out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray() : [];
            var defaultReasoning = row.TryGetProperty("defaultReasoningLevel", out var def) && def.ValueKind == JsonValueKind.String
                ? def.GetString()
                : null;
            long? contextLength = row.TryGetProperty("contextLength", out var context) &&
                context.ValueKind == JsonValueKind.Number && context.TryGetInt64(out var length) && length > 0
                    ? length
                    : null;
            return new CatalogModel(id, name ?? id, levels, contextLength, defaultReasoning);
        }).ToArray();
        var current = parsed.FirstOrDefault(item => string.Equals(item.Id, Model, StringComparison.OrdinalIgnoreCase));
        if (current?.ContextLength is > 0) _statusContextWindow = current.ContextLength.Value;
        return parsed;
    }

    private string ResolvePreferredEffort(CatalogModel catalogModel)
    {
        var saved = _project.Manager.Settings.Current;
        if (string.Equals(saved.SelectedModel, catalogModel.Id, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(saved.ThinkingLevel))
        {
            var remembered = FuiThinkingLevels.Normalize(saved.ThinkingLevel);
            if (remembered == "off" ||
                catalogModel.Reasoning.Count == 0 ||
                catalogModel.Reasoning.Contains(remembered, StringComparer.OrdinalIgnoreCase))
            {
                return remembered;
            }
        }
        return FuiThinkingLevels.ResolveDefault(catalogModel.Reasoning, catalogModel.DefaultReasoning);
    }

    private void PersistDefaultModelAndEffort(string modelId, string effort)
    {
        var normalized = FuiThinkingLevels.Normalize(effort);
        _project.Manager.Settings.Update(settings => settings with
        {
            SelectedModel = modelId,
            Endpoint = settings.Endpoint is { } endpoint ? endpoint with { ModelId = modelId } : settings.Endpoint,
            ThinkingLevel = normalized
        });
    }

    private async Task<IReadOnlyList<FuiChoice>> ThinkingChoicesAsync(CancellationToken ct)
    {
        var native = await _session.Coordinator.QueryThinkingLevelsAsync(ct);
        var selected = (await ModelsAsync(ct)).FirstOrDefault(m => m.Id == Model);
        if (selected is null) throw new InvalidOperationException("当前模型不在端点目录中，无法核对思考等级。");
        return native.Levels.Where(l => l == "off" || selected.Reasoning.Count == 0 || selected.Reasoning.Contains(l, StringComparer.OrdinalIgnoreCase))
            .Select(l => new FuiChoice(
                l,
                FuiThinkingLevels.Format(l),
                l == native.CurrentLevel ? "当前" : selected.Reasoning.Count == 0 && l != "off" ? "端点未声明；FUMO 可请求" : null,
                SearchText: l + " " + FuiThinkingLevels.ChineseLabel(l))).ToArray();
    }

    private IReadOnlyList<FuiChoice> ModeChoices()
    {
        var current = (_session.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual";
        return
        [
            new("plan", "只读规划 · Plan", current == "plan" ? "当前 · 只允许只读工具和 update_plan" : "只读探索与计划；禁止写入和执行命令"),
            new("manual", "请求编辑 · 逐项确认", current == "manual" ? "当前 · 变更工具逐项确认" : "所有变更工具执行前确认"),
            new("auto", "自动批准 · Shell 确认", current == "auto" ? "当前 · 文件变更自动，Shell 确认" : "文件变更自动执行；命令仍需确认"),
            new("full", "完全访问 · 不弹确认", current == "full" ? "当前 · 不受工具确认阻挡" : "不弹工具确认；安全中心显式拒绝仍生效")
        ];
    }

    private async Task SaveSettingsAsync(CancellationToken ct)
    {
        // The native coordinator changes these values in memory; the native serializer (with mode unchanged)
        // also persists on an empty transcript, so switching away immediately does not lose the choice.
        if (_session.Chat is not IExecutionModeSession modes) throw new InvalidOperationException("无法保存原生会话设置。");
        await modes.SetExecutionModeAsync(modes.ExecutionMode, ct);
        using var input = File.OpenRead(_session.Session.FilePath!);
        var saved = PersistentSessionManager.ParseNativeMessages(input);
        var current = await _session.Coordinator.QueryThinkingLevelsAsync(ct);
        if (saved is null || saved.ModelId != Model || saved.ThinkingLevel != current.CurrentLevel)
            throw new IOException("会话设置已在内存变更，但未能确认写入历史文件。");
    }

    private async Task<FuiActionResult> DeliverAsync(string action, string argument, CancellationToken ct)
    {
        if (action == "queue" && string.IsNullOrWhiteSpace(argument))
        {
            var pending = (_session.Chat as IQueuedChatSession)?.PendingQueue ?? throw new InvalidOperationException("FUMO 未提供待发队列。");
            var lines = pending.QueuedTexts.Select((text, i) => $"{(pending.Steering is { } s && i < s.Count && s[i] ? "插话" : "排队")}：{text}")
                .Concat(_session.Coordinator.Snapshot.RecoverableQueue.Select(text => "已取消：" + text)).ToArray();
            return new(lines.Length == 0 ? "队列为空" : string.Join('\n', lines));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(argument);
        Task submitted;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_session.Chat is not NativeCSharpChatSession native)
                throw new InvalidOperationException("FUMO 未提供原生排队和插话入口。");
            if (!_workerPending || !_settling.IsCompleted ||
                native.Activity is not (SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying))
                throw new InvalidOperationException("仅能向运行中的会话排队或插话。");
            // The coordinator marks idle before the worker releases. Use the worker's actual delivery
            // method so a requested steer cannot change into a follow-up during that handoff.
            submitted = action == "steer" ? native.SteerAsync(argument, ct) : native.SendAsync(argument, ct);
        }
        await submitted;
        return new(action == "steer" ? "已提交插话" : "已提交后续消息");
    }

    private static void RequireSuccess(RpcResponse response)
    {
        if (!response.Success) throw new InvalidOperationException(response.Error ?? $"FUMO 拒绝了 {response.Command}。");
    }

    private static string Required(string argument, string what) => !string.IsNullOrWhiteSpace(argument)
        ? argument.Trim() : throw new ArgumentException($"缺少{what}。");

    private static void Empty(string argument, string action)
    {
        if (!string.IsNullOrWhiteSpace(argument)) throw new ArgumentException($"/{action} 不接受参数。");
    }
}
