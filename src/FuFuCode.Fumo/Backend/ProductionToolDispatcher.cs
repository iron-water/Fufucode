using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using FuFuCode.Core.Diagnostics;
using FuFuCode.Core.Shell;
namespace FuFuCode.Core.Backend;

/// <summary>
/// 纯 C# 生产级工具调度器：执行文件读写/编辑、代码正则检索、通配发现、目录浏览与受控命令，
/// 具有工作区路径边界守卫与进程树超时清理，零 Python/Node.js 运行时依赖。
/// </summary>
public sealed partial class ProductionToolDispatcher : IPureToolDispatcher, ICapabilityProvider, IPrimitivesDispatcher
{
    private readonly string _workspaceRoot;
    private readonly string _workspacePrefix;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // 默认检索与遍历时忽略的噪音文件夹
    private static readonly HashSet<string> ExcludedDirectories = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
    {
        ".git", ".claude", "bin", "obj", "node_modules", "out", "artifacts", ".vs", ".idea", ".workbuddy",
        "dist", "target", "coverage", "venv", ".venv", ".next", ".gradle", "__pycache__", ".dart_tool",
        ".pytest_cache", ".mypy_cache", ".terraform", "Pods", "DerivedData", ".next-cache"
    };

    public ProductionToolDispatcher(string? workspaceRoot = null)
    {
        _workspaceRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspaceRoot ?? Environment.CurrentDirectory));
        // 驱动器根（"C:\"）本身已带分隔符，不能再补一个；其余路径统一补一个，
        // 避免根目录带尾分隔符时所有子路径被误判为越界。
        _workspacePrefix = Path.EndsInDirectorySeparator(_workspaceRoot)
            ? _workspaceRoot
            : _workspaceRoot + Path.DirectorySeparatorChar;
    }

    public string WorkspaceRoot => _workspaceRoot;
    /// <summary>记录实际进程的启动与退出，不参与放行决策。</summary>
    public Action<PureToolCall, string, int?>? HostExecutionAudit { get; set; }
    public Security.SecurityPolicyEvaluator? SecurityEvaluator { get; set; }
    /// <summary>覆盖进程级 FUMO 高级设置（测试或独立宿主使用）；null 时读 <see cref="FumoRuntimeSettings"/>。</summary>
    public Func<FumoSettings?>? FumoSettingsProvider { get; set; }
    /// <summary>命令进程使用的环境；null 继承当前进程。见 <see cref="KernelHost.ProcessEnvironment"/>。</summary>
    public IReadOnlyDictionary<string, string>? ProcessEnvironment { get; init; }
    private bool SecurityReadable(string path) => SecurityEvaluator is null ||
        SecurityEvaluator.FileAction(path) == Security.SecurityAction.Allow;

    // 会话级工作区文件索引（对 fff 的可移植借鉴）：避免每次 grep 都重新递归目录。
    // 文件写/编辑/命令执行后失效；另有 30 秒 TTL 兜底外部改动。
    // TTL 内再用根目录 mtime 复核：外部进程在根目录新建/删除文件或子目录会改变它，
    // 只花一次 stat 就能让这些改动立刻可见（深层改动仍由 TTL 兜底）。
    private List<string>? _workspaceFiles;
    private DateTime _workspaceFilesAt;
    private DateTime _workspaceRootStamp;
    private readonly object _workspaceFilesGate = new();

    private string Relative(string fullPath) =>
        Path.GetRelativePath(_workspaceRoot, fullPath).Replace('\\', '/');

    private bool IsWorkspaceRoot(string fullPath) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath)),
        _workspaceRoot,
        PathComparison);

    private void InvalidateWorkspaceIndex()
    {
        lock (_workspaceFilesGate) _workspaceFiles = null;
    }

    /// <summary>
    /// 返回工作区内参与检索的相对路径（正斜杠）。索引在写/编辑/命令后失效，
    /// 并带 30 秒 TTL 兼顾同会话重复 grep；TTL 内额外比对根目录 mtime，
    /// 外部进程在根目录新建/删除条目时立刻重建。
    /// </summary>
    private IReadOnlyList<string> WorkspaceFiles(CancellationToken ct)
    {
        lock (_workspaceFilesGate)
        {
            if (_workspaceFiles is not null &&
                (DateTime.UtcNow - _workspaceFilesAt).TotalSeconds < 30 &&
                WorkspaceRootStamp() == _workspaceRootStamp)
                return _workspaceFiles;

            var files = new List<string>();
            foreach (var (_, relative) in EnumerateDirectoryCandidates(_workspaceRoot, CandidateFilter.All, includeIgnored: false, ct))
                files.Add(relative);

            // 保持磁盘遍历顺序（每层先文件后子目录），与索引为空时的回退枚举、子目录检索一致，cursor 才不随路径漂移。
            _workspaceFiles = files;
            _workspaceFilesAt = DateTime.UtcNow;
            // 索引建立时记录根目录时间戳：扫描期间发生的新建会被下一次 stat 发现并触发重建。
            _workspaceRootStamp = WorkspaceRootStamp();
            return _workspaceFiles;
        }
    }

    /// <summary>根目录 mtime；读取失败视为"已变化"（返回 MinValue 只在索引时间戳也为 MinValue 时相等）。</summary>
    private DateTime WorkspaceRootStamp()
    {
        try { return Directory.GetLastWriteTimeUtc(_workspaceRoot); }
        catch { return DateTime.MinValue; }
    }

    private volatile PermissionMode _mode = PermissionMode.Default;

    /// <summary>当前会话的权限模式（默认 Default）。Plan 模式下禁止修改文件与执行系统命令。</summary>
    public PermissionMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    public sealed record PlanStep(string Title, string Status);
    public sealed record AgentPlan(IReadOnlyList<PlanStep> Steps, string? Notes);

    /// <summary>模型当前维护的结构化计划快照。</summary>
    public AgentPlan? CurrentPlan { get; private set; }

    public string? FormatPlanSnippet()
    {
        var plan = CurrentPlan;
        if (plan is not { Steps.Count: > 0 }) return null;

        var sb = new StringBuilder();
        sb.AppendLine("# 当前执行计划（Task Plan）");
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var mark = plan.Steps[i].Status switch
            {
                "completed" => "[x]",
                "in_progress" => "[>]",
                _ => "[ ]"
            };
            sb.AppendLine($"{mark} 步骤 {i + 1}: {plan.Steps[i].Title} ({plan.Steps[i].Status})");
        }
        if (!string.IsNullOrEmpty(plan.Notes))
            sb.AppendLine($"备注: {plan.Notes}");
        return sb.ToString().TrimEnd();
    }

    public CapabilityDescriptor? DescribeTool(string name) =>
        Registry.Value.TryGetValue(name, out var item) ? item.Descriptor : null;

    private sealed record Primitive(CapabilityDescriptor Descriptor,
        Func<ProductionToolDispatcher, PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
    // 描述符和执行函数由每个原语一起声明；管线没有第二张工具名白名单。
    private static readonly Lazy<IReadOnlyDictionary<string, Primitive>> Registry = new(BuildRegistry);
    private static IReadOnlyDictionary<string, Primitive> BuildRegistry() =>
        new[] { ReadFile, WriteFile, EditFile, ListDir, GrepSearch, GlobFiles, RunCommand, UpdatePlan, AskUser }
            .Select(item => item with { Descriptor = item.Descriptor with { Source = ToolSource.Primitive, Origin = "kernel" } })
            .ToDictionary(item => item.Descriptor.Name, StringComparer.Ordinal);
    public static CapabilityDescriptor Describe(string name) => Registry.Value.TryGetValue(name, out var item)
        ? item.Descriptor : CapabilityDescriptor.External(new(name, "", "{}"));
    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() =>
        Registry.Value.Values.Select(p => p.Descriptor.Definition).ToArray();
    public IEnumerable<Capability> Capabilities => Registry.Value.Values.Select(p => new Capability(p.Descriptor, DispatchAsync));

    /// <summary>是否为内核元工具、保留入口或原生原语名（插件不得同名覆盖）。</summary>
    public static bool IsBuiltinToolName(string toolName) =>
        CapabilityNames.IsMeta(toolName) ||
        Registry.Value.ContainsKey(toolName);

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        // Plan 模式权限守卫：只允许明确只读的原生工具与 update_plan / ask_user。
        // 第三方插件/MCP/子代理无法证明只读，统一按变更性拦截。
        if (Mode == PermissionMode.Plan && !Describe(call.Name).PlanSafe)
        {
            return new PureToolResult(call.Id, false,
                $"【Plan 规划模式拦截】：当前会话处于只读 Plan 模式，禁止执行变更工具 '{call.Name}'。请先使用 update_plan 整理并确认规划，再由用户切换执行模式。");
        }

        HostExecutionAudit?.Invoke(call, "dispatching", null);
        try
        {
            var result = Registry.Value.TryGetValue(call.Name, out var primitive)
                ? await primitive.Execute(this, call, cancellationToken).ConfigureAwait(false)
                : new PureToolResult(call.Id, false, $"未知工具：'{call.Name}'。");
            HostExecutionAudit?.Invoke(call, result.Success ? "completed" : "failed", null);
            return result;
        }
        catch (OperationCanceledException)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "cancelled", null);
            throw;
        }
        catch (Exception ex)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "failed", null);
            using var errorSpan = PerfTracer.Step("tool.error", "tool", call.Name);
            errorSpan.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"工具执行异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 可写工具路径解析：极客模式下普通会话允许写入/编辑工作区外的显式路径（与 <see cref="RunCommand"/> 对齐），
    /// 但仍受安全策略（受管工作树边界、内核私有数据目录底线、文件规则与写入隔离）约束。
    /// </summary>
    private string? ResolveWritablePath(string relativeOrAbsolute, out string error)
    {
        var resolved = ResolveReadablePath(relativeOrAbsolute, _workspaceRoot, out error);
        if (resolved is null) return null;

        // 若绑定了受管工作树边界，即使未外包 SecurityToolDispatcher 也维持工作树内约束。
        if (SecurityEvaluator?.ManagedWorkspaceRoot is not null &&
            (!IsWithinWorkspace(resolved) || !IsWithinWorkspace(ResolveRealPath(resolved))))
        {
            error = $"访问被拒绝：路径 '{relativeOrAbsolute}' 超出受管工作区范围。";
            return null;
        }

        if (SecurityEvaluator?.FileAction(resolved, "write") == Security.SecurityAction.Deny)
        {
            error = $"访问被拒绝：{SecurityEvaluator.DescribeFileDenial(resolved, "write")}";
            return null;
        }

        return resolved;
    }

    /// <summary>
    /// 只读工具的解析：允许工作区外的绝对路径。
    ///
    /// 工作区限制读取不是有效安全边界——run_command 里的 shell 从来不受它约束，
    /// 硬拒只会白烧一轮并把模型教成"被拒就换工具绕"（Codex 同样允许读工作区外，
    /// 锁的是写；Claude Code 明确不把自己当安全边界）；敏感路径与受管边界由安全策略统一裁决。
    /// </summary>
    private static string? ResolveReadablePath(string relativeOrAbsolute, string workspaceRoot, out string error)
    {
        try
        {
            var resolved = Path.GetFullPath(Path.Combine(workspaceRoot, relativeOrAbsolute));
            error = string.Empty;
            return resolved;
        }
        catch (Exception ex)
        {
            error = $"路径无法解析：'{relativeOrAbsolute}'（{ex.Message}）";
            return null;
        }
    }

    private bool IsWithinWorkspace(string path) =>
        path.Equals(_workspaceRoot, PathComparison) ||
        path.StartsWith(_workspacePrefix, PathComparison);

    /// <summary>
    /// 逐级解析符号链接/目录联接。只解析叶子或最近的已存在祖先前不够：
    /// 工作区内若存在 link -&gt; C:\outside，已存在的 link\victim.txt 会绕过检查。
    /// </summary>
    internal static string ResolveRealPath(string path) => KernelPathResolver.ResolveRealPath(path);
}
