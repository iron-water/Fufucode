using System.Diagnostics;
using System.Globalization;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal sealed partial class FumoTuiSession : IFuiDoctorSession
{
    private const int DoctorProbeTimeoutMs = 2500;

    public async Task<FuiDoctorLiveSnapshot> CollectDoctorSnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var totalSw = Stopwatch.StartNew();
        var collectedAt = DateTimeOffset.Now;

        var appSettings = _project.Manager.Settings.Current;
        var endpoint = _imageEndpoint ?? appSettings.Endpoint;
        var native = _session.Chat as NativeCSharpChatSession;
        var currentModel = Model ?? endpoint?.ModelId ?? appSettings.SelectedModel;

        // Run network/external probes concurrently with strict per-probe timeouts so /doctor never hangs.
        var endpointProbeTask = ProbeEndpointAndCredentialsAsync(endpoint, currentModel, native, ct);
        var gitProbeTask = ProbeGitWorkspaceAsync(Project, ct);

        // Local real-time snapshots (non-blocking against active turns).
        var sessionStats = CollectSessionAndStorageStats(native);
        var capabilityStats = CollectCapabilityStats(native);

        await Task.WhenAll(endpointProbeTask, gitProbeTask).ConfigureAwait(false);
        var endpointProbe = await endpointProbeTask.ConfigureAwait(false);
        var gitStatus = await gitProbeTask.ConfigureAwait(false);

        var thinkingText = string.IsNullOrWhiteSpace(ThinkingLevel)
            ? "默认"
            : $"{FuiThinkingLevels.ChineseLabel(ThinkingLevel)} ({ThinkingLevel})";
        var modeText = $"{FuiPermissionModes.Label(ExecutionMode)} ({ExecutionMode})";
        var modelSummary = $"{(string.IsNullOrWhiteSpace(currentModel) ? "未配置" : currentModel)} · 思考 {thinkingText} · 权限 {modeText}";

        var contextSummary = FormatContextSummary(ContextTokens, ContextWindow, endpointProbe.CatalogContextLength);

        totalSw.Stop();
        return new FuiDoctorLiveSnapshot(
            CollectedAt: collectedAt,
            ProbeElapsedMs: totalSw.ElapsedMilliseconds,
            ProviderName: string.IsNullOrWhiteSpace(endpoint?.ProviderName) ? "未配置" : endpoint!.ProviderName,
            ApiProtocol: endpoint is null ? "未配置" : endpoint.EffectiveApi,
            EndpointUrl: FuiDoctor.SanitizeUrl(endpoint?.BaseUrl),
            EndpointProbeStatus: endpointProbe.ReachabilitySummary,
            CredentialStatus: endpointProbe.CredentialSummary,
            ModelSummary: modelSummary,
            ContextSummary: contextSummary,
            VisionCapability: endpointProbe.VisionSummary,
            SessionIdentity: sessionStats.Identity,
            SessionActivity: sessionStats.Activity,
            MessageStats: sessionStats.Messages,
            UsageStats: sessionStats.Usage,
            SessionFileStats: sessionStats.SessionFile,
            TurnLockStatus: sessionStats.TurnLock,
            DiagnosticLogStats: sessionStats.DiagnosticLog,
            DatabaseStats: sessionStats.Database,
            ProjectTrust: sessionStats.ProjectTrust,
            DiskFreeSpace: sessionStats.DiskFree,
            ToolSummary: capabilityStats.Tools,
            ExtensionSummary: capabilityStats.Extensions,
            ExtensionIssues: capabilityStats.ExtensionIssues,
            McpSummary: capabilityStats.Mcp,
            McpIssues: capabilityStats.McpIssues,
            SkillsSummary: capabilityStats.Skills,
            SubagentSummary: capabilityStats.Subagents,
            BrowserRelayStatus: capabilityStats.BrowserRelay,
            DiagramAndMathStatus: capabilityStats.DiagramAndMath,
            GitStatus: gitStatus,
            AppProxyUrl: appSettings.ProxyUrl);
    }

    private sealed record EndpointProbeResult(
        string CredentialSummary,
        string ReachabilitySummary,
        string VisionSummary,
        long? CatalogContextLength);

    private async Task<EndpointProbeResult> ProbeEndpointAndCredentialsAsync(
        CompatibleEndpoint? endpoint,
        string? currentModel,
        NativeCSharpChatSession? native,
        CancellationToken ct)
    {
        if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.BaseUrl))
        {
            return new("未配置端点", "未配置端点 BaseUrl", "未知（未配置端点）", null);
        }

        string? apiKey = null;
        string credentialSummary;
        var envVar = endpoint.ApiKeyEnvironmentVariable;
        try
        {
            using var credCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            credCts.CancelAfter(DoctorProbeTimeoutMs);
            apiKey = await _project.Credentials.ResolveAsync(envVar, credCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(envVar))
                credentialSummary = string.IsNullOrWhiteSpace(apiKey)
                    ? "免密/本地端点（未指定环境变量）"
                    : $"已解析（长度 {apiKey.Length}，明文已隐藏）";
            else if (!string.IsNullOrWhiteSpace(apiKey))
                credentialSummary = $"{envVar} · 已解析（长度 {apiKey.Length}，明文已隐藏）";
            else
                credentialSummary = $"{envVar} · 未配置 / 未找到";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            credentialSummary = $"{(string.IsNullOrWhiteSpace(envVar) ? "凭据" : envVar)} · 解析超时（>{DoctorProbeTimeoutMs}ms）";
        }
        catch (Exception ex)
        {
            credentialSummary = $"{(string.IsNullOrWhiteSpace(envVar) ? "凭据" : envVar)} · 异常（{TerminalText.SingleLine(ex.GetBaseException().Message)}）";
        }

        long? catalogContextLength = null;
        bool? catalogSupportsImages = null;
        string reachabilitySummary;
        var sw = Stopwatch.StartNew();
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(DoctorProbeTimeoutMs);
            using var catalog = new ModelCatalogClient();
            var entries = await catalog.ListAsync(endpoint.BaseUrl, apiKey, probeCts.Token, endpoint.Api)
                .ConfigureAwait(false);
            sw.Stop();
            var matched = string.IsNullOrWhiteSpace(currentModel)
                ? null
                : entries.FirstOrDefault(e => string.Equals(e.Id, currentModel, StringComparison.OrdinalIgnoreCase));
            catalogContextLength = matched?.ContextLength;
            catalogSupportsImages = matched?.SupportsImages;
            var matchNote = string.IsNullOrWhiteSpace(currentModel)
                ? "未选定模型"
                : matched is not null
                    ? "当前模型已命中"
                    : "当前模型未在目录列出";
            reachabilitySummary = $"可达 · {sw.ElapsedMilliseconds}ms · 目录返回 {entries.Count} 个模型 · {matchNote}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            reachabilitySummary = $"超时（>{DoctorProbeTimeoutMs}ms）";
        }
        catch (Exception ex)
        {
            sw.Stop();
            reachabilitySummary = $"异常 · {sw.ElapsedMilliseconds}ms · {TerminalText.SingleLine(ex.GetBaseException().Message)}";
        }

        var visionSummary = FormatVisionSummary(catalogSupportsImages, CanSendImages, native?.CanSendImages);
        return new(credentialSummary, reachabilitySummary, visionSummary, catalogContextLength);
    }

    private static string FormatVisionSummary(bool? catalogSupportsImages, bool sessionAllowsImages, bool? nativeSupportsImages)
    {
        if (catalogSupportsImages == true)
            return sessionAllowsImages ? "支持（目录声明支持 · 会话已启用）" : "支持（目录声明支持）";
        if (catalogSupportsImages == false)
            return "不支持（端点目录声明不含图片输入）";
        if (sessionAllowsImages)
            return "支持（会话已启用；目录未显式声明模态）";
        if (nativeSupportsImages == true)
            return "支持（原生会话已开启）";
        return "未知（目录未声明图片模态）";
    }

    private static string FormatContextSummary(long? tokens, long? window, long? catalogWindow)
    {
        var effectiveWindow = window is > 0 ? window : catalogWindow;
        var parts = new List<string>(3);
        if (effectiveWindow is > 0)
        {
            var used = tokens ?? 0;
            var pct = Math.Clamp((double)used / effectiveWindow.Value * 100.0, 0, 999);
            parts.Add($"{used:N0} / {effectiveWindow.Value:N0} ({pct:0.1}%)");
        }
        else if (tokens is >= 0)
        {
            parts.Add($"已用 {tokens.Value:N0} · 窗口未知");
        }
        else
        {
            parts.Add("未知（尚无回合用量）");
        }
        if (catalogWindow is > 0 && window is > 0 && catalogWindow.Value != window.Value)
            parts.Add($"目录声明 {catalogWindow.Value:N0}");
        return string.Join(" · ", parts);
    }

    private sealed record SessionStorageStats(
        string Identity,
        string Activity,
        string Messages,
        string Usage,
        string SessionFile,
        string TurnLock,
        string DiagnosticLog,
        string Database,
        string ProjectTrust,
        string DiskFree);

    private SessionStorageStats CollectSessionAndStorageStats(NativeCSharpChatSession? native)
    {
        var title = string.IsNullOrWhiteSpace(_session.Session.Name) ? "(未命名)" : TerminalText.SingleLine(_session.Session.Name);
        var forkNote = _session.Session.IsFork ? $" · 分叉自 {_session.Session.ParentSessionId}" : "";
        var identity = $"{title} · #{_session.Session.Id}{forkNote}";

        var activityLabel = (native?.Activity ?? SessionActivity.Idle) switch
        {
            SessionActivity.Running => "运行中",
            SessionActivity.Compacting => "压缩中",
            SessionActivity.Retrying => "重试中",
            _ => _workerPending ? "启动中" : "空闲"
        };
        var lastResult = _session.Coordinator.Snapshot.LastResult.ToString();
        var activity = $"{activityLabel} · 排队 {QueuedCount} · 上次结果 {lastResult}";

        string messages;
        try
        {
            var branch = _session.History.CurrentBranchMessages;
            var userCount = branch.Count(m => m.Role == "user");
            var assistantCount = branch.Count(m => m.Role == "assistant");
            var toolCalls = branch.Sum(m => m.Content.OfType<PiToolCallBlock>().Count());
            var thinking = branch.Sum(m => m.Content.OfType<PiThinkingBlock>().Count());
            messages = $"当前分支 {branch.Count} 条（用户 {userCount} · 助手 {assistantCount} · 工具调用 {toolCalls} · 思考块 {thinking}）· 树节点 {_session.History.Entries.Count}";
        }
        catch (Exception ex)
        {
            messages = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        string usage;
        try
        {
            var report = _session.Coordinator.GetUsage();
            var s = report.Session;
            if (s.AssistantMessageCount == 0)
            {
                usage = "尚无模型用量";
            }
            else
            {
                static string Fmt(UsageCounter c) => c.Value is { } v
                    ? v.ToString("N0", CultureInfo.InvariantCulture)
                    : c.KnownSubtotal is { } sub ? $"≥{sub:N0}" : "?";
                usage = $"回合 {report.Turns.Count} · 助手 {s.AssistantMessageCount} · 输入 {Fmt(s.Input)} · 输出 {Fmt(s.Output)} · 缓存读 {Fmt(s.CacheRead)} · 缓存写 {Fmt(s.CacheWrite)} · 总计 {Fmt(s.TotalTokens)}";
            }
        }
        catch (Exception ex)
        {
            usage = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        var sessionFilePath = _session.Session.FilePath;
        string sessionFile;
        string turnLock;
        if (string.IsNullOrWhiteSpace(sessionFilePath))
        {
            sessionFile = "尚未落盘（空会话）";
            turnLock = "空闲（未落盘）";
        }
        else
        {
            try
            {
                if (File.Exists(sessionFilePath))
                {
                    var fi = new FileInfo(sessionFilePath);
                    var assetsNote = "";
                    var assetsDir = sessionFilePath + ".assets";
                    if (Directory.Exists(assetsDir))
                    {
                        var assetFiles = new DirectoryInfo(assetsDir).GetFiles();
                        var assetBytes = assetFiles.Sum(f => f.Length);
                        assetsNote = $" · 附件 {assetFiles.Length} 个 ({FuiDoctor.FormatBytes(assetBytes)})";
                    }
                    sessionFile = $"{FuiDoctor.FormatBytes(fi.Length)} · 更新于 {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}{assetsNote} · {sessionFilePath}";
                }
                else
                {
                    sessionFile = $"文件尚未创建 · {sessionFilePath}";
                }
            }
            catch (Exception ex)
            {
                sessionFile = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
            }

            try
            {
                var dir = Path.GetDirectoryName(sessionFilePath);
                if (!string.IsNullOrWhiteSpace(dir) && SessionTurnLock.IsBusy(dir, _session.Session.Id, out var holder))
                    turnLock = string.IsNullOrWhiteSpace(holder) ? "被占用（未知持有者）" : $"被占用（{TerminalText.SingleLine(holder)}）";
                else
                    turnLock = "空闲";
            }
            catch (Exception ex)
            {
                turnLock = "探测失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
            }
        }

        string diagnosticLog;
        try
        {
            var diagPath = _session.DiagnosticFilePath;
            if (!string.IsNullOrWhiteSpace(diagPath) && File.Exists(diagPath))
            {
                var dfi = new FileInfo(diagPath);
                diagnosticLog = $"{FuiDoctor.FormatBytes(dfi.Length)} · {diagPath}";
            }
            else
            {
                diagnosticLog = string.IsNullOrWhiteSpace(diagPath) ? "无" : $"尚未写入 · {diagPath}";
            }
        }
        catch (Exception ex)
        {
            diagnosticLog = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        string database;
        try
        {
            var meta = _project.Manager.Metadata;
            var dbPath = meta.DatabasePath;
            var dbSize = File.Exists(dbPath) ? FuiDoctor.FormatBytes(new FileInfo(dbPath).Length) : "未创建";
            var projects = meta.ListProjects();
            var allSessions = meta.ListAllSessions();
            var archivedProjects = ProjectArchive.LoadSet(meta);
            var presentations = SessionPresentation.LoadAll(meta);
            var archivedCount = allSessions.Count(s => SessionArchive.IsArchived(presentations, s, archivedProjects));
            var activeCount = allSessions.Count - archivedCount;
            database = $"desktop.db {dbSize} · {projects.Count} 个项目 · {allSessions.Count} 个会话（活跃 {activeCount} / 归档 {archivedCount}）";
        }
        catch (Exception ex)
        {
            database = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        string projectTrust;
        try
        {
            var trust = _project.Manager.GetProjectTrustStatus(Project);
            var decision = trust.Decision switch
            {
                ProjectTrustDecision.Trust => "已信任",
                ProjectTrustDecision.DoNotTrust => "已拒绝",
                _ => "未决定"
            };
            projectTrust = trust.ProtectedResources.Count == 0
                ? $"{decision}（无项目级可扩展资源）"
                : $"{decision}（项目级资源 {trust.ProtectedResources.Count} 项）";
        }
        catch (Exception ex)
        {
            projectTrust = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        var diskFree = FormatDiskSummary(_project.Manager.Metadata.DatabasePath, Project);
        return new(identity, activity, messages, usage, sessionFile, turnLock, diagnosticLog, database, projectTrust, diskFree);
    }

    private static string FormatDiskSummary(string dataPath, string projectPath)
    {
        var entries = new List<string>(2);
        string? dataRoot = null;
        if (TryFormatDrive(dataPath, "数据卷", out var dataLine, out dataRoot))
            entries.Add(dataLine);
        var projRoot = Path.GetPathRoot(projectPath);
        if (!string.IsNullOrWhiteSpace(projRoot) &&
            !string.Equals(projRoot, dataRoot, StringComparison.OrdinalIgnoreCase) &&
            TryFormatDrive(projectPath, "项目卷", out var projLine, out _))
        {
            entries.Add(projLine);
        }
        return entries.Count == 0 ? "未知" : string.Join(" · ", entries);
    }

    private static bool TryFormatDrive(string path, string label, out string formatted, out string? root)
    {
        formatted = "";
        root = null;
        try
        {
            root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root)) return false;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return false;
            var driveName = root.TrimEnd('\\', '/');
            formatted = $"{label} {driveName} 剩余 {FuiDoctor.FormatBytes(drive.AvailableFreeSpace)} / {FuiDoctor.FormatBytes(drive.TotalSize)} ({drive.DriveFormat})";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed record CapabilityStats(
        string Tools,
        string Extensions,
        IReadOnlyList<string> ExtensionIssues,
        string Mcp,
        IReadOnlyList<string> McpIssues,
        string Skills,
        string Subagents,
        string BrowserRelay,
        string DiagramAndMath);

    private CapabilityStats CollectCapabilityStats(NativeCSharpChatSession? native)
    {
        string toolsSummary;
        string extensionsSummary;
        var extensionIssues = new List<string>();
        try
        {
            var catalog = BuildRuntimeCatalog();
            var builtinCount = ProductionToolDispatcher.GetBuiltinToolDefinitions().Count;
            var extToolCount = _project.Extensions.Tools.ByExtension.Count;
            var declaredCount = native?.DeclaredTools.Count ?? catalog.Capabilities.Count(c => c.Kind == FuiCapabilityKind.Tool);
            toolsSummary = $"内置 {builtinCount} · 扩展 {extToolCount} · 当前声明 {declaredCount}" +
                (catalog.PlanMode ? "（Plan 模式已过滤写工具）" : "");

            var allExt = _project.Extensions.List();
            var activeExt = allExt.Count(e => e.Phase == ExtensionPhase.Active);
            var desktopOnly = catalog.LoadedExtensions.Count(e => e.IsDesktopOnly);
            var failed = catalog.ExtensionFailures.Count;
            extensionsSummary = $"已启用 {activeExt} / 共 {allExt.Count}" +
                (desktopOnly > 0 ? $"（仅桌面端 {desktopOnly}）" : "") +
                (failed > 0 ? $" · 失败 {failed}" : "");

            foreach (var failure in catalog.ExtensionFailures)
                extensionIssues.Add($"{failure.Id}：{TerminalText.SingleLine(failure.Reason)}");
        }
        catch (Exception ex)
        {
            toolsSummary = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
            extensionsSummary = "读取失败";
        }

        string mcpSummary;
        var mcpIssues = new List<string>();
        try
        {
            var mcp = native?.Mcp;
            if (mcp is null)
            {
                mcpSummary = "未初始化";
            }
            else
            {
                var statuses = mcp.ListStatuses();
                var connected = statuses.Count(s => s.Connected);
                var inFlight = statuses.Sum(s => s.InFlight);
                var trust = mcp.TrustProjectConfig ? "开" : "关";
                if (statuses.Count == 0)
                {
                    mcpSummary = $"0 个服务器 · 项目配置信任 {trust}";
                }
                else
                {
                    var items = statuses
                        .Take(6)
                        .Select(s =>
                        {
                            var st = !s.Config.Enabled ? "停用"
                                : s.Connected ? (s.InFlight > 0 ? $"已连({s.InFlight}在途)" : "已连")
                                : "待连";
                            return $"{s.Config.Name}[{s.Config.Transport}:{st}]";
                        });
                    var more = statuses.Count > 6 ? $" …+{statuses.Count - 6}" : "";
                    mcpSummary = $"共 {statuses.Count} 个 · 已连 {connected} · 在途 {inFlight} · 项目信任 {trust}（{string.Join(" · ", items)}{more}）";
                }
                foreach (var err in mcp.ConfigErrors)
                    mcpIssues.Add(TerminalText.SingleLine(err));
            }
        }
        catch (Exception ex)
        {
            mcpSummary = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        var skillsCount = native?.Skills?.All.Count ?? 0;
        var skillsSummary = $"已加载 {skillsCount} 个";

        string subagentsSummary;
        try
        {
            var rtActive = native?.Subagents is { IsActive: true };
            var defCount = rtActive ? native!.Subagents!.Agents.Count : 0;
            var jobs = native?.ListSubagentJobs() ?? [];
            var running = jobs.Count(j => j.State == "running");
            var completed = jobs.Count(j => j.State == "completed");
            var failed = jobs.Count(j => j.State == "failed");
            var stopped = jobs.Count(j => j.State is "stopped" or "incomplete");
            subagentsSummary = $"运行时 {(rtActive ? "激活" : "未激活")} · 定义 {defCount} 个 · 作业 运行 {running} / 完成 {completed} / 失败 {failed} / 中断 {stopped}";
        }
        catch (Exception ex)
        {
            subagentsSummary = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        string relaySummary;
        try
        {
            var rs = _project.Relay.Status;
            var extEnabled = _project.Relay.IsExternalBrowserEnabled?.Invoke() == true ? "开" : "关";
            if (!rs.Running)
            {
                relaySummary = $"未启动 · 外部浏览器开关 {extEnabled}";
            }
            else
            {
                var conn = rs.Connected
                    ? (_project.Relay.HasWebSocketExtension ? "扩展已连 (WS)" : "扩展已连 (HTTP)")
                    : "扩展未连";
                var browser = !string.IsNullOrWhiteSpace(rs.BrowserName)
                    ? $" · {rs.BrowserName} {rs.BrowserVersion} ({rs.TabCount} 标签)"
                    : "";
                var err = !string.IsNullOrWhiteSpace(rs.LastError)
                    ? $" · 最近错误：{TerminalText.SingleLine(rs.LastError)}"
                    : "";
                relaySummary = $"运行中 · 127.0.0.1:{rs.Port} · {conn}{browser} · 外部浏览器 {extEnabled}{err}";
            }
        }
        catch (Exception ex)
        {
            relaySummary = "读取失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        string diagramAndMath;
        try
        {
            ExternalTexRaster.DetectToolchain(forceRefresh: true);
            var diagrams = FuiDiagramHost.Default.GetActiveRendererSummary();
            var tex = ExternalTexRaster.GetDiagnosticSummary();
            diagramAndMath = $"图表 {diagrams} · 外部 TeX：{tex}";
        }
        catch (Exception ex)
        {
            diagramAndMath = "探测失败（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }

        return new(toolsSummary, extensionsSummary, extensionIssues, mcpSummary, mcpIssues,
            skillsSummary, subagentsSummary, relaySummary, diagramAndMath);
    }

    private static async Task<string> ProbeGitWorkspaceAsync(string projectPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            return "目录不存在";
        try
        {
            using var gitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            gitCts.CancelAfter(DoctorProbeTimeoutMs);
            var token = gitCts.Token;

            var reportTask = ChangeRangeQuery.WorkspaceAsync(projectPath, token);
            var branchTask = RunGitShortAsync(projectPath, ["rev-parse", "--abbrev-ref", "HEAD"], token);
            var commitTask = RunGitShortAsync(projectPath, ["rev-parse", "--short", "HEAD"], token);
            await Task.WhenAll(reportTask, branchTask, commitTask).ConfigureAwait(false);

            var report = await reportTask.ConfigureAwait(false);
            if (!report.Available)
                return report.Error == "not-a-git-worktree" ? "非 Git 仓库" : $"不可用（{report.Error ?? "未知错误"}）";

            var branch = await branchTask.ConfigureAwait(false) ?? "HEAD";
            var commit = await commitTask.ConfigureAwait(false);
            var headTag = string.IsNullOrWhiteSpace(commit) ? branch : $"{branch} @ {commit}";

            if (report.Files.Count == 0)
                return $"{headTag} · 工作区干净";

            var modified = report.Files.Count(f => f.Kind is "modified" or "renamed" or "copied");
            var added = report.Files.Count(f => f.Kind == "added");
            var deleted = report.Files.Count(f => f.Kind == "deleted");
            var untracked = report.Files.Count(f => f.Kind == "untracked");
            var plusLines = report.Files.Sum(f => f.AddedLines ?? 0);
            var minusLines = report.Files.Sum(f => f.RemovedLines ?? 0);

            var breakdown = new List<string>(4);
            if (modified > 0) breakdown.Add($"M {modified}");
            if (added > 0) breakdown.Add($"A {added}");
            if (deleted > 0) breakdown.Add($"D {deleted}");
            if (untracked > 0) breakdown.Add($"? {untracked}");
            var lineStat = (plusLines > 0 || minusLines > 0) ? $" · +{plusLines}/-{minusLines}" : "";
            return $"{headTag} · {report.Files.Count} 个变更（{string.Join(" · ", breakdown)}{lineStat}）";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"探测超时（>{DoctorProbeTimeoutMs}ms）";
        }
        catch (Exception ex)
        {
            return "不可用（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }
    }

    private static async Task<string?> RunGitShortAsync(string workingDirectory, string[] args, CancellationToken ct)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo("git")
                {
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
            if (!process.Start()) return null;
            var stdout = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0) return null;
            var trimmed = stdout.Trim();
            return trimmed.Length == 0 ? null : trimmed;
        }
        catch
        {
            return null;
        }
    }
}
