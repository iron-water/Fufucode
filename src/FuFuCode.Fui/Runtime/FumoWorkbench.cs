using System.Collections.Concurrent;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class FumoTuiSession
{
    public async Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        return action switch
        {
            "resume" => await SessionChoicesAsync(includeMissing: false, allProjects: true, ct),
            "resume-all" => await SessionChoicesAsync(includeMissing: true, allProjects: true, ct),
            "tree" => await SessionChoicesAsync(includeMissing: true, allProjects: false, ct),
            "fork" => (await FuiHostCalls.Run(() => _remote.ForkPointsAsync(ct)))
                .Select(p => new FuiChoice(p.EntryId, p.Text, p.EntryId)).ToArray(),
            "move" => MoveTargetChoices(),
            "skills" => (await ReadRuntimeCatalogAsync(ct)).SkillChoices(),
            "capabilities" => (await ReadRuntimeCatalogAsync(ct)).CapabilityChoices(),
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

    public async Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        ct = operation.Token;
        if (action is "queue" or "steer") return await DeliverAsync(action, argument, ct);
        if (action == "usage")
        {
            Empty(argument, action);
            // 回合进行中只统计已落盘的历史，不拿流式内容拼凑计数。
            var saved = ReadOnlySessionReport.Load(_runtime.Layout, Project, Id);
            return new(FuiTranscript.Usage(saved.History, _workerPending));
        }
        switch (action)
        {
            case "new":
                Empty(argument, action);
                EnsureIdleForSwitch();
                return new(Replacement: await OpenSelectedAsync(_runtime, Project, null, ct, clientId: _remote.ClientId));
            case "resume":
            {
                var id = Required(argument, "会话 ID");
                EnsureIdleForSwitch();
                if (id == Id) return new("已在当前会话。");
                var target = SelectSession(_runtime, Project, id, false, allowOtherProjects: true)!;
                var targetProject = _runtime.Metadata.GetProject(target.ProjectId).Path;
                if (!SameProject(targetProject, Project)) await _runtime.Extensions.SetProjectAsync(targetProject);
                return new(Replacement: await OpenSelectedAsync(_runtime, targetProject, target, ct, clientId: _remote.ClientId));
            }
            case "tree":
            {
                var id = Required(argument, "会话 ID");
                EnsureIdleForSwitch();
                if (id == Id) return new("已在当前会话。");
                var target = SelectSession(_runtime, Project, id, false, allowOtherProjects: true)!;
                if (!(await SessionChoicesAsync(includeMissing: true, allProjects: false, ct)).Any(s => s.Value == target.Id))
                    throw new InvalidOperationException("会话不属于当前分叉树。");
                return new(Replacement: await OpenSelectedAsync(_runtime, _runtime.Metadata.GetProject(target.ProjectId).Path, target, ct, clientId: _remote.ClientId));
            }
            case "fork":
            {
                var entry = Required(argument, "分叉点 ID");
                var fork = await FuiHostCalls.Run(() => _remote.ForkAsync(entry, ct));
                return new(Replacement: await OpenByIdAsync(fork.Session.Id, ct));
            }
            case "move":
                return await ExecuteMoveAsync(argument, ct);
            case "rename":
            {
                var name = Required(argument, "名称");
                var info = await FuiHostCalls.Run(() => _remote.RenameAsync(name, userSet: true, ct));
                return new($"会话名称：{info.Name}");
            }
            case "export":
            {
                var history = await FuiHostCalls.Run(() => _remote.HistoryAsync(ct));
                var title = SessionTitle;
                return new(await FuiTranscript.ExportAsync(history, Id, title, Project, _runtime.Layout, argument, ct));
            }
            case "model":
            {
                var model = Required(argument, "模型 ID");
                var catalogModel = (await ModelsAsync(ct)).FirstOrDefault(m => m.Id == model)
                    ?? throw new ArgumentException($"端点目录没有模型：{model}");
                var effort = ResolvePreferredEffort(catalogModel);
                await FuiHostCalls.Run(() => _remote.SetModelAsync(model, effort, ct));
                PersistDefaultModelAndEffort(model, effort);
                return new($"模型：{model} · effort {FuiThinkingLevels.Format(effort)}");
            }
            case "model-effort":
            {
                var modelEffort = Required(argument, "模型 ID 与 effort").Split('\n', 2, StringSplitOptions.None);
                if (modelEffort.Length != 2 || string.IsNullOrWhiteSpace(modelEffort[1]))
                    throw new ArgumentException("模型与 effort 参数不完整。");
                var model = modelEffort[0].Trim();
                var effort = FuiThinkingLevels.Normalize(modelEffort[1]);
                if (!(await ModelsAsync(ct)).Any(m => m.Id == model))
                    throw new ArgumentException($"端点目录没有模型：{model}");
                await FuiHostCalls.Run(() => _remote.SetModelAsync(model, effort, ct));
                PersistDefaultModelAndEffort(model, effort);
                return new($"模型：{model} · effort {FuiThinkingLevels.Format(effort)}");
            }
            case "thinking":
            {
                var thinking = FuiThinkingLevels.Normalize(Required(argument, "思考等级"));
                if (!(await ThinkingChoicesAsync(ct)).Any(c => c.Value == thinking))
                    throw new ArgumentException($"此模型不可选的思考等级：{thinking}");
                await FuiHostCalls.Run(() => _remote.SetThinkingAsync(thinking, ct));
                if (!string.IsNullOrWhiteSpace(Model)) PersistDefaultModelAndEffort(Model, thinking);
                return new($"思考等级：{FuiThinkingLevels.Format(thinking)}");
            }
            case "reload":
            case "kernel":
            {
                var kernelArg = argument.Trim();
                var reload = action == "reload" || kernelArg.Length == 0 ||
                             kernelArg.Equals("reload", StringComparison.OrdinalIgnoreCase);
                if (!reload && !kernelArg.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"未知 /kernel 子命令：{kernelArg}。可选：reload、rollback。");
                await FuiHostCalls.Run(() => _remote.KernelAsync(reload ? "reload" : "rollback", ct));
                return new("已提交内核指令");
            }
            case "compact":
            {
                var aggressive = argument.Contains("force", StringComparison.OrdinalIgnoreCase) ||
                                 argument.Contains("aggressive", StringComparison.OrdinalIgnoreCase);
                return new(await FuiHostCalls.Run(() => _remote.CompactAsync(aggressive, ct)));
            }
            case "mode":
            {
                var mode = Required(argument, "执行模式").ToLowerInvariant();
                if (ModeChoices().All(choice => choice.Value != mode))
                    throw new ArgumentException($"未知执行模式：{mode}");
                await FuiHostCalls.Run(() => _remote.SetModeAsync(mode, ct));
                return new($"执行模式：{ModeChoices().First(choice => choice.Value == mode).Label}");
            }
            default: throw new ArgumentException($"未知工作台操作：{action}");
        }
    }

    /// <summary>切换到别的会话前要求本会话空闲，与改模型等工作台操作一致。</summary>
    private void EnsureIdleForSwitch()
    {
        lock (_gate)
            if (_workerPending || _remote.State.Busy)
                throw new InvalidOperationException("会话仍在运行；请等待结束或先停止。");
    }

    /// <summary>订阅宿主里已有的会话（分叉出的子会话、移动后的同一会话），本窗口沿用同一份客户端运行时。</summary>
    private async Task<FumoTuiSession> OpenByIdAsync(string sessionId, CancellationToken ct)
    {
        var remote = await FuiHostCalls.Run(() => RemoteSession.OpenAsync(_runtime.RemoteForTab(_remote.ClientId), sessionId, ct));
        try { return new FumoTuiSession(remote, _runtime); }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    private static bool SameProject(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private IReadOnlyList<FuiChoice> MoveTargetChoices()
    {
        var metadata = _runtime.Metadata;
        var layout = _runtime.Layout;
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
            var isCurrent = string.Equals(project.Id, _remote.Info.ProjectId, StringComparison.Ordinal);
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
            var metadata = _runtime.Metadata;
            var layout = _runtime.Layout;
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

        // 宿主卸载旧位置的实例、按新位置重新装载同一会话 ID；本窗口订阅新装载的那一份。
        var moved = await FuiHostCalls.Run(() => _remote.MoveAsync(targetProjectId, targetPath, createDirectory, ct));
        await _runtime.Extensions.SetProjectAsync(moved.TargetProjectPath);
        var replacement = await OpenByIdAsync(moved.Session.Id, ct);

        var location = moved.TargetSectionName is { Length: > 0 } sec
            ? $"项目「{moved.TargetProjectName}」（分区：{sec}）"
            : $"项目「{moved.TargetProjectName}」";
        var prefix = moved.CreatedProject
            ? $"已自动新建项目「{moved.TargetProjectName}」并移入当前会话"
            : $"已将当前会话移动到{location}";
        var assets = moved.RelocatedAssets > 0 ? $" · 已迁移 {moved.RelocatedAssets} 张图片资产" : "";
        return new FuiActionResult($"{prefix} · {moved.TargetProjectPath}{assets}", Replacement: replacement);
    }

    private async Task<IReadOnlyList<FuiChoice>> SessionChoicesAsync(bool includeMissing, bool allProjects, CancellationToken ct)
    {
        // 宿主里正在跑的会话，以及仍由其他端（桌面端）按回合锁持有的会话，都标成「其他端运行中」。
        var hostBusy = (await LiveSessionsAsync(_runtime, ct)).Where(s => s.Busy).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        return SessionChoices(includeMissing, allProjects, hostBusy);
    }

    private sealed record UncachedSessionInspect(int CandidateIndex, string SessionId, string FilePath, long Length, long LastWriteTicksUtc);

    // Cache valid & invalid .jsonl summaries by (Length, LastWriteTimeUtc.Ticks) in RAM and desktop.db so /resume avoids re-scanning unchanged multi-MB logs.
    private static readonly ConcurrentDictionary<string, SessionSummaryEntry> SummaryCache = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<FuiChoice> SessionChoices(bool includeMissing, bool allProjects, IReadOnlySet<string> hostBusy)
    {
        var metadata = _runtime.Metadata;
        var org = SessionOrganizationBridge.Load(metadata);
        var projects = metadata.ListProjects().ToDictionary(p => p.Id, StringComparer.Ordinal);
        var archivedProjects = ProjectArchive.LoadSet(metadata);
        var presentations = SessionPresentation.LoadAll(metadata);
        var all = metadata.ListAllSessions();
        var byId = all.ToDictionary(s => s.Id, StringComparer.Ordinal);
        string Family(SessionRecord s)
        {
            HashSet<string> seen = [];
            while (s.ParentSessionId is { } p && seen.Add(s.Id) && byId.TryGetValue(p, out var parent)) s = parent;
            return s.ProjectId;
        }
        var current = byId.GetValueOrDefault(Id);
        var source = allProjects || current is null ? all : all.Where(s => Family(s) == Family(current));

        var projectExists = new Dictionary<string, bool>(projects.Count, StringComparer.Ordinal);
        bool ProjectDirectoryExists(ProjectRecord proj)
        {
            if (!projectExists.TryGetValue(proj.Id, out var exists))
            {
                exists = Directory.Exists(proj.Path);
                projectExists[proj.Id] = exists;
            }
            return exists;
        }

        var candidates = new List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo,
            SessionPresentation Pres, bool SameProject, bool IsArchived, string JsonlPath, bool Exists,
            SessionSummaryEntry Summary)>();
        var uncached = new List<UncachedSessionInspect>();
        Dictionary<string, SessionSummaryEntry>? persistedSummaries = null;
        var persistedDirty = false;

        foreach (var record in source)
        {
            if (record.Backend != BackendId.NativeCSharp) continue;
            var sameProject = string.Equals(record.ProjectId, _remote.Info.ProjectId, StringComparison.Ordinal);
            projects.TryGetValue(record.ProjectId, out var proj);
            if (allProjects && proj is not null && !ProjectDirectoryExists(proj)) continue;
            var projInfo = proj is null ? null : SessionOrganizationBridge.DescribeProject(org, proj);

            var pres = presentations.GetValueOrDefault(record.Id) ?? new();
            var isArchived = pres.Archived || archivedProjects.Contains(record.ProjectId);

            var jsonlPath = NativeSessionFactory.SessionFilePath(_runtime.Layout, record.ProjectId, record.Id);
            var info = new FileInfo(jsonlPath);
            var exists = info.Exists;
            SessionSummaryEntry summary = new(0, 0, false, 0, null);
            if (exists)
            {
                var length = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (SummaryCache.TryGetValue(jsonlPath, out var memCached) &&
                    memCached.Length == length && memCached.LastWriteTicksUtc == ticks)
                {
                    summary = memCached;
                }
                else
                {
                    persistedSummaries ??= SessionSummaryCache.Load(metadata);
                    if (persistedSummaries.TryGetValue(record.Id, out var diskCached) &&
                        diskCached.Length == length && diskCached.LastWriteTicksUtc == ticks)
                    {
                        summary = diskCached;
                        SummaryCache[jsonlPath] = diskCached;
                    }
                    else
                    {
                        uncached.Add(new(candidates.Count, record.Id, jsonlPath, length, ticks));
                    }
                }
            }
            else
            {
                SummaryCache.TryRemove(jsonlPath, out _);
            }

            candidates.Add((record, proj, projInfo, pres, sameProject, isArchived, jsonlPath, exists, summary));
        }

        if (uncached.Count == 1)
        {
            var u = uncached[0];
            var inspected = InspectSessionSummaryFile(u.FilePath, u.Length, u.LastWriteTicksUtc);
            candidates[u.CandidateIndex] = candidates[u.CandidateIndex] with { Summary = inspected };
            (persistedSummaries ??= SessionSummaryCache.Load(metadata))[u.SessionId] = inspected;
            persistedDirty = true;
        }
        else if (uncached.Count > 1)
        {
            var inspectedResults = new SessionSummaryEntry[uncached.Count];
            Parallel.For(0, uncached.Count, i =>
            {
                var u = uncached[i];
                inspectedResults[i] = InspectSessionSummaryFile(u.FilePath, u.Length, u.LastWriteTicksUtc);
            });
            persistedSummaries ??= SessionSummaryCache.Load(metadata);
            for (var i = 0; i < uncached.Count; i++)
            {
                var idx = uncached[i].CandidateIndex;
                candidates[idx] = candidates[idx] with { Summary = inspectedResults[i] };
                persistedSummaries[uncached[i].SessionId] = inspectedResults[i];
            }
            persistedDirty = true;
        }

        if (persistedDirty && persistedSummaries is not null)
        {
            var pruned = new Dictionary<string, SessionSummaryEntry>(persistedSummaries.Count, StringComparer.Ordinal);
            foreach (var (id, entry) in persistedSummaries)
                if (byId.ContainsKey(id)) pruned[id] = entry;
            SessionSummaryCache.Save(metadata, pruned);
        }

        var items = new List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)>(candidates.Count);
        var archivedFallback = new List<(SessionRecord Record, ProjectRecord? Proj, ProjectDisplayInfo? ProjInfo, SessionPresentation Pres, bool SameProject,
            bool Exists, bool Readable, int Count, string? Preview, bool OtherBusy, bool IsArchived, bool IsLegacyJson)>();

        foreach (var candidate in candidates)
        {
            var record = candidate.Record;
            var pres = candidate.Pres;
            var exists = candidate.Exists;
            var readable = candidate.Summary.Readable;
            var count = candidate.Summary.Count;
            var preview = candidate.Summary.Preview;
            var established = count > 0 || pres.HasUserMessage || !string.IsNullOrWhiteSpace(record.Name);

            if (!includeMissing && record.Id != Id && (!exists || !readable || !established))
                continue;

            var isLegacyJson = !exists && !string.IsNullOrWhiteSpace(record.FilePath) &&
                record.FilePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(record.FilePath);

            var fumoDir = Path.Combine(_runtime.Layout.ProjectSessionsDirectory(record.ProjectId), "fumo");
            var otherBusy = record.Id != Id && (hostBusy.Contains(record.Id) || SessionTurnLock.IsBusy(fumoDir, record.Id, out _));
            var entry = (record, candidate.Proj, candidate.ProjInfo, pres, candidate.SameProject, exists, readable, count, preview, otherBusy, candidate.IsArchived, isLegacyJson);

            if (!includeMissing && record.Id != Id && candidate.IsArchived)
            {
                archivedFallback.Add(entry);
                continue;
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

    private static SessionSummaryEntry InspectSessionSummaryFile(string path, long length, long lastWriteTicksUtc)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            var parsed = KernelEventLog.InspectSummary(stream, IsPreviewContentCandidate);
            string? preview = null;
            if (parsed.FirstUserText is { Length: > 0 } rawPreview)
            {
                var line = TerminalText.SingleLine(rawPreview).Trim();
                if (line.Length > 0) preview = line.Length <= 42 ? line : line[..42] + "…";
            }
            var summary = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: true, parsed.MessageCount, preview);
            SummaryCache[path] = summary;
            return summary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            var invalid = new SessionSummaryEntry(length, lastWriteTicksUtc, Readable: false, 0, null);
            SummaryCache[path] = invalid;
            return invalid;
        }
    }

    private static bool IsPreviewContentCandidate(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;
        if (content.StartsWith("[预算提示]", StringComparison.Ordinal)) return false;
        if (NativeCSharpChatSession.IsBackgroundNotificationNote(content)) return false;
        if (NativeCSharpChatSession.IsContextDeltaNote(content)) return false;
        return TerminalText.SingleLine(content).Trim().Length > 0;
    }

    private async Task<IReadOnlyList<HostModel>> ModelsAsync(CancellationToken ct) =>
        await FuiHostCalls.Run(() => _remote.ModelsAsync(ct));

    private string ResolvePreferredEffort(HostModel catalogModel)
    {
        var saved = _runtime.Settings.Current;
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
        _runtime.Settings.Update(settings => settings with
        {
            SelectedModel = modelId,
            Endpoint = settings.Endpoint is { } endpoint ? endpoint with { ModelId = modelId } : settings.Endpoint,
            ThinkingLevel = normalized
        });
    }

    private async Task<IReadOnlyList<FuiChoice>> ThinkingChoicesAsync(CancellationToken ct)
    {
        var levels = await FuiHostCalls.Run(() => _remote.ThinkingLevelsAsync(ct));
        var selected = (await ModelsAsync(ct)).FirstOrDefault(m => m.Id == Model)
            ?? throw new InvalidOperationException("当前模型不在端点目录中，无法核对思考等级。");
        return levels.Levels.Where(l => l == "off" || selected.Reasoning.Count == 0 || selected.Reasoning.Contains(l, StringComparer.OrdinalIgnoreCase))
            .Select(l => new FuiChoice(
                l,
                FuiThinkingLevels.Format(l),
                l == levels.CurrentLevel ? "当前" : selected.Reasoning.Count == 0 && l != "off" ? "端点未声明；FUMO 可请求" : null,
                SearchText: l + " " + FuiThinkingLevels.ChineseLabel(l))).ToArray();
    }

    private IReadOnlyList<FuiChoice> ModeChoices()
    {
        var current = _remote.State.ExecutionMode ?? "manual";
        return
        [
            new("plan", "只读规划 · Plan", current == "plan" ? "当前 · 只允许只读工具和 update_plan" : "只读探索与计划；禁止写入和执行命令"),
            new("manual", "请求编辑 · 逐项确认", current == "manual" ? "当前 · 变更工具逐项确认" : "所有变更工具执行前确认"),
            new("auto", "自动批准 · Shell 确认", current == "auto" ? "当前 · 文件变更自动，Shell 确认" : "文件变更自动执行；命令仍需确认"),
            new("full", "完全访问 · 不弹确认", current == "full" ? "当前 · 不受工具确认阻挡" : "不弹工具确认；安全中心显式拒绝仍生效")
        ];
    }

    private async Task<FuiActionResult> DeliverAsync(string action, string argument, CancellationToken ct)
    {
        if (action == "queue" && string.IsNullOrWhiteSpace(argument))
        {
            var state = _remote.State;
            var lines = state.Queue.Select(q => $"{(q.Steering ? "插话" : "排队")}：{q.Text}")
                .Concat(state.RecoverableQueue.Select(text => "已取消：" + text)).ToArray();
            return new(lines.Length == 0 ? "队列为空" : string.Join('\n', lines));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(argument);
        await SubmitAsync(argument, action == "steer" ? HostDelivery.Steer : HostDelivery.FollowUp, null, null, null, ct);
        return new(action == "steer" ? "已提交插话" : "已提交后续消息");
    }

    private static string Required(string argument, string what) => !string.IsNullOrWhiteSpace(argument)
        ? argument.Trim() : throw new ArgumentException($"缺少{what}。");

    private static void Empty(string argument, string action)
    {
        if (!string.IsNullOrWhiteSpace(argument)) throw new ArgumentException($"/{action} 不接受参数。");
    }
}
