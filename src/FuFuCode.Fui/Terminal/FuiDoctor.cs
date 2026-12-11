using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Shell;
using FuFuCode.Core.Updates;

namespace FuFuCode.Fui;

internal sealed record FuiWorkspaceStatus(string DoctorValue, string SidebarLabel, bool IsReFS);

internal sealed record FuiTerminalRuntimeState(
    int Columns,
    int Rows,
    int OriginalCodePage,
    int CurrentCodePage,
    string EncodingName,
    bool BracketedPasteEnabled,
    bool MouseEnabled,
    string SixelState,
    TuiTheme Theme,
    string DataRoot);

internal sealed record FuiDoctorLocalContext(
    string? SettingsPath,
    string? SettingsLoadIssue,
    string? ClipboardStatus,
    int TranscriptLineCount,
    int AttachmentCount,
    int ActiveAgentJobs,
    int BackgroundCommandCount);

internal sealed record FuiDoctorLiveSnapshot(
    DateTimeOffset CollectedAt,
    long ProbeElapsedMs,
    string ProviderName,
    string ApiProtocol,
    string EndpointUrl,
    string EndpointProbeStatus,
    string CredentialStatus,
    string ModelSummary,
    string ContextSummary,
    string VisionCapability,
    string SessionIdentity,
    string SessionActivity,
    string MessageStats,
    string UsageStats,
    string SessionFileStats,
    string TurnLockStatus,
    string DiagnosticLogStats,
    string DatabaseStats,
    string ProjectTrust,
    string DiskFreeSpace,
    string ToolSummary,
    string ExtensionSummary,
    IReadOnlyList<string> ExtensionIssues,
    string McpSummary,
    IReadOnlyList<string> McpIssues,
    string SkillsSummary,
    string SubagentSummary,
    string BrowserRelayStatus,
    string DiagramAndMathStatus,
    string GitStatus,
    string? AppProxyUrl,
    string? HostElevationStatus = null);

internal interface IFuiDoctorSession
{
    Task<FuiDoctorLiveSnapshot> CollectDoctorSnapshotAsync(CancellationToken ct);
}

internal static class FuiDoctor
{
    private readonly record struct DoctorRow(string? Section, string Label, string Value);

    internal static string Format(FuiSettings settings, FuiTerminalDetection detection,
        FuiTerminalRuntimeState runtime, IReadOnlyDictionary<string, string?> environment,
        string? projectPath = null,
        FuiDoctorLiveSnapshot? live = null,
        FuiDoctorLocalContext? local = null)
    {
        var shell = ResolveShell();
        var workspace = ResolveWorkspace(runtime.DataRoot, projectPath);
        var build = BuildInfo.ResolveCurrent();
        var assembly = Assembly.GetEntryAssembly() ?? typeof(FuiDoctor).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
                      assembly.GetName().Version?.ToString() ?? "未知";

        var rows = new List<DoctorRow>(64);
        void Section(string title) => rows.Add(new(title, "", ""));
        void Row(string label, string value) => rows.Add(new(null, label, value));

        if (live is not null)
        {
            Section("模型与连接");
            Row("提供商", $"{live.ProviderName}（{live.ApiProtocol}）");
            Row("端点", live.EndpointUrl);
            Row("端点连通", live.EndpointProbeStatus);
            Row("凭据", live.CredentialStatus);
            Row("模型", live.ModelSummary);
            Row("上下文窗口", live.ContextSummary);
            Row("图片输入", live.VisionCapability);

            Section("会话与存储");
            Row("会话", live.SessionIdentity);
            Row("会话状态", live.SessionActivity);
            Row("消息统计", live.MessageStats);
            Row("Token 用量", live.UsageStats);
            Row("会话文件", live.SessionFileStats);
            Row("会话写锁", live.TurnLockStatus);
            Row("诊断日志", live.DiagnosticLogStats);
            Row("元数据索引", live.DatabaseStats);
            Row("项目信任", live.ProjectTrust);
            Row("磁盘空间", live.DiskFreeSpace);

            Section("能力与扩展");
            Row("工具能力", live.ToolSummary);
            Row("扩展状态", live.ExtensionSummary);
            foreach (var issue in live.ExtensionIssues)
                Row("", "× " + issue);
            Row("MCP 服务器", live.McpSummary);
            foreach (var issue in live.McpIssues)
                Row("", "! " + issue);
            Row("技能 (Skills)", live.SkillsSummary);
            Row("子代理与后台", live.SubagentSummary);
            Row("浏览器中继", live.BrowserRelayStatus);
            Row("图表与公式", live.DiagramAndMathStatus);
        }

        Section("进程与环境");
        if (!string.IsNullOrWhiteSpace(projectPath))
            Row("项目目录", projectPath);
        if (live is not null)
            Row("Git 状态", live.GitStatus);
        Row("工作区", workspace.DoctorValue);
        Row("shell", shell);
        Row("data root", runtime.DataRoot);
        Row("FUI build", $"{version} · {build.Commit ?? "无提交标记"} · {build.BuiltAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        Row("操作系统", $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        Row(".NET 运行时", $"{RuntimeInformation.FrameworkDescription} · 进程架构 {RuntimeInformation.ProcessArchitecture}");
        Row("进程状态", CollectProcessSummary());
        Row("权限状态", !string.IsNullOrWhiteSpace(live?.HostElevationStatus)
            ? live.HostElevationStatus
            : $"当前终端 {HostElevation.Label(HostElevation.IsCurrentProcessElevated())}");
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            Row("可执行文件", Environment.ProcessPath);
        Row("网络代理", FormatProxySummary(live?.AppProxyUrl, environment));
        if (local?.ClipboardStatus is { Length: > 0 } clipboard)
            Row("剪贴板", clipboard);
        if (local is not null && live is null)
            Row("界面统计", $"消息 {local.TranscriptLineCount} · 附件 {local.AttachmentCount} · 活跃子代理 {local.ActiveAgentJobs} · 后台命令 {local.BackgroundCommandCount}");

        var settingsValue = settings.Theme + " · border " + settings.BorderColor + " · " +
            string.Join(',', settings.StatusSegments) +
            " · emoji " + settings.EmojiAutocomplete + " · vim " + (settings.VimMode ? "on" : "off") +
            " · math " + settings.MathSyntax + " (" + Math.Round(settings.MathScale * 100) + "%)";
        if (!string.IsNullOrWhiteSpace(local?.SettingsPath))
            settingsValue = local.SettingsPath + " · " + settingsValue;
        Row("settings", settingsValue);
        if (!string.IsNullOrWhiteSpace(local?.SettingsLoadIssue))
            Row("配置告警", local.SettingsLoadIssue);

        Section("终端与图形");
        Row("终端", $"{detection.Profile.Family} · {detection.Transport}");
        Row("尺寸", runtime.Columns > 0 && runtime.Rows > 0 ? $"{runtime.Columns}×{runtime.Rows} cells" : "未知");
        Row("UTF-8", $"code page {runtime.CurrentCodePage}（启动前 {runtime.OriginalCodePage}）· {runtime.EncodingName}");
        Row("bracketed paste", runtime.BracketedPasteEnabled ? "已发送启用；终端应答未探测" : "关闭");
        Row("mouse", runtime.MouseEnabled ? "SGR 1006 + 滚轮" : "关闭");
        Row("Sixel", runtime.SixelState);
        Row("truecolor", runtime.Theme.ColorDepth switch
        {
            TuiColorDepth.TrueColor => "truecolor（环境/终端已知）",
            TuiColorDepth.Ansi256 => "256 色（环境声明）",
            _ => "ANSI 16 色（未声明 truecolor）"
        });
        Row("hyperlinks", FuiTerminalDetector.HyperlinkDecision(settings, detection));
        Row("notifications", FuiTerminalDetector.NotificationDecision(settings, detection, environment));
        Row("multiplexer", detection.Multiplexers.Count == 0 ? "无" :
            string.Join(" → ", detection.Multiplexers.Select(item => item.Name)));
        if (detection.Multiplexers.Count != 0)
        {
            Row("降级", "");
            foreach (var item in FuiTerminalDetector.MultiplexerDegradations(detection))
                Row("", item);
        }
        Row("终端标识", detection.Profile.Evidence);
        Row("说明", live is not null
            ? "以上数据均为实时探针采集；未探测的项目不推断为支持；Sixel/bracketed paste 以实际握手为准。"
            : "未探测的项目不推断为支持；Sixel/bracketed paste 以实际握手为准。");

        var width = rows
            .Where(row => row.Section is null && row.Label.Length != 0)
            .Max(row => TerminalText.Width(row.Label));

        var text = new StringBuilder();
        if (live is not null)
            text.Append($"FUI doctor · 实时快照 {live.CollectedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}（探针 {live.ProbeElapsedMs}ms）\n");
        else
            text.Append("FUI doctor\n");

        var firstSection = true;
        foreach (var row in rows)
        {
            if (row.Section is not null)
            {
                if (!firstSection) text.Append('\n');
                firstSection = false;
                text.Append("── ").Append(row.Section).Append(" ──\n");
                continue;
            }
            var prefix = row.Label.Length == 0
                ? "  "
                : row.Label + new string(' ', Math.Max(0, width - TerminalText.Width(row.Label)) + 2);
            text.Append(prefix).Append(row.Value).Append('\n');
        }

        return TerminalText.Clean(text.ToString()).TrimEnd();
    }

    internal static string ShortTerminalLabel(FuiTerminalDetection detection, FuiTerminalRuntimeState runtime)
    {
        var family = detection.Profile.Family switch
        {
            "Windows Terminal" => "WT",
            "未知终端" => "未知",
            _ => detection.Profile.Family
        };
        var color = runtime.Theme.ColorDepth switch
        {
            TuiColorDepth.TrueColor => "TrueColor",
            TuiColorDepth.Ansi256 => "256色",
            _ => "16色"
        };
        var sixel = runtime.SixelState.Contains("已确认", StringComparison.Ordinal) ? "Sixel✓"
            : runtime.SixelState.Contains("禁用", StringComparison.Ordinal) || runtime.SixelState.Contains("关闭", StringComparison.Ordinal) ? "Sixel关"
            : runtime.SixelState.Contains("不支持", StringComparison.Ordinal) || runtime.SixelState.Contains("未声明", StringComparison.Ordinal) ? "Sixel✗"
            : "Sixel?";
        return $"{family} · {color} · {sixel}";
    }

    internal static string ShortShellLabel()
    {
        try
        {
            var shell = FumoRuntimeSettings.ResolveDefaultShell(out _);
            return shell is null ? "未知" : shell.Kind.DisplayName;
        }
        catch
        {
            return "未知";
        }
    }

    internal static string ShortBuildLabel()
    {
        var build = BuildInfo.ResolveCurrent();
        if (!string.IsNullOrWhiteSpace(build.Commit))
            return build.Commit.Length <= 8 ? build.Commit : build.Commit[..8];
        var assembly = Assembly.GetEntryAssembly() ?? typeof(FuiDoctor).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "dev";
    }

    internal static string ProbeClipboardSummary(IFuiClipboard clipboard)
    {
        try
        {
            var hasText = clipboard.TryReadText(out var text, out _);
            var hasImage = clipboard.HasImage();
            var textPart = hasText ? $"文本 有（{text.Length} 字符）" : "文本 无";
            var imgPart = hasImage ? "图片 有" : "图片 无";
            return $"{textPart} · {imgPart}";
        }
        catch (Exception ex)
        {
            return "不可用（" + TerminalText.SingleLine(ex.GetBaseException().Message) + "）";
        }
    }

    internal static string SanitizeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "未配置";
        var trimmed = raw.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            var builder = new UriBuilder(uri) { UserName = "***", Password = "" };
            return builder.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped);
        }
        return TerminalText.SingleLine(trimmed);
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "未知";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.0} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.1} GB";
    }

    internal static IReadOnlyList<FuiChoice> TerminalChoices(FuiSettings settings, FuiTerminalDetection detection,
        FuiTerminalRuntimeState runtime, IReadOnlyDictionary<string, string?> environment)
    {
        var choices = new List<FuiChoice>
        {
            new("family", "终端", $"{detection.Profile.Family} · {detection.Transport}"),
            new("geometry", "尺寸", runtime.Columns > 0 && runtime.Rows > 0 ? $"{runtime.Columns}×{runtime.Rows} cells" : "未知"),
            new("utf8", "UTF-8 / code page", $"{runtime.EncodingName} · 当前 {runtime.CurrentCodePage} · 启动前 {runtime.OriginalCodePage}"),
            new("paste", "bracketed paste", runtime.BracketedPasteEnabled ? "已发送启用；终端应答未探测" : "关闭"),
            new("mouse", "mouse", runtime.MouseEnabled ? "SGR 1006；滚轮由设置控制" : "关闭"),
            new("sixel", "Sixel", runtime.SixelState),
            new("color", "颜色", runtime.Theme.ColorDepth.ToString()),
            new("links", "hyperlinks", FuiTerminalDetector.HyperlinkDecision(settings, detection)),
            new("notify", "notifications", FuiTerminalDetector.NotificationDecision(settings, detection, environment)),
            new("mux", "multiplexer", detection.Multiplexers.Count == 0 ? "无" :
                string.Join(" → ", detection.Multiplexers.Select(item => item.Name))),
            new("evidence", "标识证据", detection.Profile.Evidence)
        };
        choices.AddRange(detection.Multiplexers.Select(item => new FuiChoice(
            "degrade:" + item.Id, item.Name + " 降级",
            $"通知：{item.NotificationBehavior}；图形：{item.GraphicsBehavior}；链接：{item.HyperlinkBehavior}")));
        return choices;
    }

    internal static FuiWorkspaceStatus ResolveWorkspace(string? dataRoot, string? projectPath = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || dataRoot == "未知" || !Path.IsPathRooted(dataRoot))
            return new("未知", "未知", false);
        try
        {
            var pool = WorkspacePool.For(dataRoot);
            var configured = TryLoadProjectProvider(projectPath);
            var drive = Path.GetPathRoot(pool.Root)?.TrimEnd('\\', '/');
            var refsShort = string.IsNullOrEmpty(drive) ? "ReFS Dev Drive" : $"ReFS ({drive})";
            return FormatWorkspaceStatus(pool, configured, refsShort);
        }
        catch (Exception exception)
        {
            var msg = TerminalText.SingleLine(exception.GetBaseException().Message);
            return new("不可用（" + msg + "）", "不可用", false);
        }
    }

    internal static FuiWorkspaceStatus FormatWorkspaceStatus(WorkspacePool pool, string? projectProvider, string refsShort) =>
        FormatWorkspaceStatus(pool.Support.Supported, pool.Support.Reason, pool.Status, pool.Root, projectProvider, refsShort);

    internal static FuiWorkspaceStatus FormatWorkspaceStatus(bool supported, string reason, string poolStatus,
        string poolRoot, string? projectProvider, string refsShort)
    {
        if (string.Equals(projectProvider, "git", StringComparison.Ordinal))
            return new($"git worktree（项目指定） · {poolRoot}", "git worktree（项目指定）", false);
        if (string.Equals(projectProvider, "refs", StringComparison.Ordinal) && !supported)
            return new($"ReFS 不可用（项目指定） · {reason}", "ReFS 不可用", false);
        if (!string.IsNullOrWhiteSpace(projectProvider) &&
            !string.Equals(projectProvider, "refs", StringComparison.Ordinal))
            return new($"{projectProvider} · {poolRoot}", projectProvider, false);
        if (supported)
            return new($"ReFS Dev Drive · {poolRoot}", refsShort, true);
        return new($"{poolStatus} · {poolRoot}", "git worktree", false);
    }

    private static string CollectProcessSummary()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var uptime = DateTime.Now - proc.StartTime;
            var uptimeText = uptime.TotalDays >= 1
                ? $"{(int)uptime.TotalDays}d {uptime:hh\\:mm\\:ss}"
                : uptime.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
            var ws = FormatBytes(proc.WorkingSet64);
            var gc = FormatBytes(GC.GetTotalMemory(forceFullCollection: false));
            var threads = proc.Threads.Count;
            return $"PID {proc.Id} · 运行 {uptimeText} · 内存 {ws} · 托管堆 {gc} · 线程 {threads}";
        }
        catch
        {
            return $"PID {Environment.ProcessId} · 托管堆 {FormatBytes(GC.GetTotalMemory(false))}";
        }
    }

    private static string FormatProxySummary(string? appProxyUrl, IReadOnlyDictionary<string, string?> environment)
    {
        var items = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(appProxyUrl))
            items.Add("应用配置=" + SanitizeUrl(appProxyUrl));
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY" })
        {
            if (!TryGetEnvIgnoreCase(environment, name, out var val) || string.IsNullOrWhiteSpace(val)) continue;
            items.Add(name + "=" + (name == "NO_PROXY" ? TerminalText.SingleLine(val) : SanitizeUrl(val)));
        }
        return items.Count == 0 ? "直连（未设置代理）" : string.Join(" · ", items);
    }

    private static bool TryGetEnvIgnoreCase(IReadOnlyDictionary<string, string?> env, string key, out string? value)
    {
        if (env.TryGetValue(key, out value) && !string.IsNullOrWhiteSpace(value)) return true;
        if (env.TryGetValue(key.ToLowerInvariant(), out value) && !string.IsNullOrWhiteSpace(value)) return true;
        foreach (var pair in env)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                value = pair.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static string? TryLoadProjectProvider(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Path.IsPathRooted(projectPath))
            return null;
        return WorkspaceConfiguration.Load(projectPath).Provider;
    }

    private static string ResolveShell()
    {
        ResolvedCommandShell? shell;
        string? error;
        try
        {
            shell = FumoRuntimeSettings.ResolveDefaultShell(out error);
        }
        catch (Exception exception)
        {
            shell = null;
            error = exception.GetBaseException().Message;
        }
        if (shell is null) return "未知（" + TerminalText.SingleLine(error ?? "FUMO 未解析") + "）";
        return $"{shell.Kind.DisplayName} · {shell.Executable}" + (shell.IsFallback ? " · 默认不可用，已回退" : "");
    }
}
