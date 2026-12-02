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

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

/// <summary>
/// 纯 C# 生产级工具调度器：执行文件读写/编辑、代码正则检索、通配发现、目录浏览与受控命令，
/// 具有工作区路径边界守卫与进程树超时清理，零 Python/Node.js 运行时依赖。
/// </summary>
public sealed partial class ProductionToolDispatcher : IPureToolDispatcher, ICapabilityProvider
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
    private bool SecurityReadable(string path) => SecurityEvaluator is null ||
        SecurityEvaluator.FileAction(path) == Security.SecurityAction.Allow;

    private GitIgnoreMatcher? _ignoreMatcher;
    private DateTime _ignoreStamp;
    private readonly object _ignoreGate = new();

    // 会话级工作区文件索引（对 fff 的可移植借鉴）：避免每次 grep 都重新递归目录。
    // 文件写/编辑/命令执行后失效；另有 30 秒 TTL 兜底外部改动。
    // TTL 内再用根目录 mtime 复核：外部进程在根目录新建/删除文件或子目录会改变它，
    // 只花一次 stat 就能让这些改动立刻可见（深层改动仍由 TTL 兜底）。
    private List<string>? _workspaceFiles;
    private DateTime _workspaceFilesAt;
    private DateTime _workspaceRootStamp;
    private readonly object _workspaceFilesGate = new();

    /// <summary>读取根 .gitignore 与 .git/info/exclude（按修改时间缓存）；无文件时为空匹配器。</summary>
    private GitIgnoreMatcher IgnoreMatcher()
    {
        lock (_ignoreGate)
        {
            var gitignore = Path.Combine(_workspaceRoot, ".gitignore");
            var exclude = Path.Combine(_workspaceRoot, ".git", "info", "exclude");
            var stamp = new[]
                {
                    File.Exists(gitignore) ? File.GetLastWriteTimeUtc(gitignore) : DateTime.MinValue,
                    File.Exists(exclude) ? File.GetLastWriteTimeUtc(exclude) : DateTime.MinValue,
                }
                .Max();
            if (_ignoreMatcher is not null && stamp == _ignoreStamp) return _ignoreMatcher;

            var patterns = new List<string>();
            foreach (var path in new[] { gitignore, exclude })
            {
                if (!File.Exists(path)) continue;
                try { patterns.AddRange(File.ReadLines(path)); }
                catch { }
            }
            _ignoreMatcher = GitIgnoreMatcher.Build(patterns);
            _ignoreStamp = stamp;
            return _ignoreMatcher;
        }
    }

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

            var ignore = IgnoreMatcher();
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(_workspaceRoot);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        var relative = Relative(file);
                        if (!ignore.IsIgnored(relative) && SecurityReadable(file)) files.Add(relative);
                    }
                    foreach (var subDir in Directory.EnumerateDirectories(dir))
                    {
                        var name = Path.GetFileName(subDir);
                        if (ExcludedDirectories.Contains(name) || !SecurityReadable(subDir)) continue;
                        if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (ignore.IsIgnored(Relative(subDir) + "/")) continue;
                        pending.Push(subDir);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // 权限/占用/目录被删除：跳过该目录，不中止整个索引。
                }
            }

            files.Sort(StringComparer.Ordinal);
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

    /// <summary>轻量 .gitignore 匹配：支持注释、取反、目录规则、前导 /、*、**、?。</summary>
    private sealed class GitIgnoreMatcher
    {
        private readonly List<(Regex Regex, bool Negate)> _rules;

        private GitIgnoreMatcher(List<(Regex, bool)> rules) => _rules = rules;

        public static GitIgnoreMatcher Build(IEnumerable<string> lines)
        {
            var rules = new List<(Regex, bool)>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var negate = line.StartsWith('!');
                if (negate) line = line[1..];
                var anchored = line.StartsWith('/');
                if (anchored) line = line[1..];
                if (line.EndsWith('/')) line = line[..^1];
                if (line.Length == 0) continue;

                var body = Regex.Escape(line)
                    .Replace(@"\*\*/", @"(?:.*/)?")
                    .Replace(@"\*\*", @".*")
                    .Replace(@"\*", @"[^/]*")
                    .Replace(@"\?", @"[^/]");
                var prefix = !anchored && !line.Contains('/') ? "(?:.*/)?" : string.Empty;
                try
                {
                    rules.Add((new Regex("^" + prefix + body + "(?:/.*)?$", RegexOptions.NonBacktracking,
                        TimeSpan.FromSeconds(1)), negate));
                }
                catch { }
            }
            return new GitIgnoreMatcher(rules);
        }

        public bool IsIgnored(string relativePath)
        {
            var ignored = false;
            foreach (var (regex, negate) in _rules)
            {
                if (!regex.IsMatch(relativePath)) continue;
                ignored = !negate;
            }
            return ignored;
        }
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

    private sealed record Primitive(CapabilityDescriptor Descriptor,
        Func<ProductionToolDispatcher, PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
    // 描述符和执行函数由每个原语一起声明；管线没有第二张工具名白名单。
    private static readonly Lazy<IReadOnlyDictionary<string, Primitive>> Registry = new(BuildRegistry);
    private static IReadOnlyDictionary<string, Primitive> BuildRegistry() =>
        new[] { ReadFile, WriteFile, EditFile, ListDir, GrepSearch, GlobFiles, RunCommand, UpdatePlan }
            .ToDictionary(item => item.Descriptor.Name, StringComparer.Ordinal);
    public static CapabilityDescriptor Describe(string name) => Registry.Value.TryGetValue(name, out var item)
        ? item.Descriptor : CapabilityDescriptor.External(new(name, "", "{}"));
    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() =>
        Registry.Value.Values.Select(p => p.Descriptor.Definition).ToArray();
    public IEnumerable<Capability> Capabilities => Registry.Value.Values.Select(p => new Capability(p.Descriptor, DispatchAsync));
    public static bool IsPlanSafeTool(string name) => Describe(name).PlanSafe;
    public static bool IsMutatingTool(string name) => Describe(name).ChangesWorkspace;

    /// <summary>是否为原生内置工具名（插件不得同名覆盖）。`skill` 也属于保留名。</summary>
    public static bool IsBuiltinToolName(string toolName) =>
        string.Equals(toolName, SkillRegistry.ToolName, StringComparison.Ordinal) ||
        string.Equals(toolName, McpGatewayDispatcher.ToolName, StringComparison.Ordinal) ||
        string.Equals(toolName, NativeSubagentContract.ToolName, StringComparison.Ordinal) ||
        GetBuiltinToolDefinitions().Any(d => string.Equals(d.Name, toolName, StringComparison.Ordinal));

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        // Plan 模式权限守卫：只允许明确只读的原生工具与 update_plan。
        // 第三方插件/MCP/子代理无法证明只读，统一按变更性拦截。
        if (Mode == PermissionMode.Plan && !IsPlanSafeTool(call.Name))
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
            HostExecutionAudit?.Invoke(call, IsMutatingTool(call.Name) ? "effects-unknown" : "cancelled", null);
            throw;
        }
        catch (Exception ex)
        {
            HostExecutionAudit?.Invoke(call, IsMutatingTool(call.Name) ? "effects-unknown" : "failed", null);
            using var errorSpan = PerfTracer.Step("tool.error", "tool", call.Name);
            errorSpan.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"工具执行异常：{ex.Message}");
        }
    }

    private string? ResolveSafePath(string relativeOrAbsolute, out string error)
    {
        var resolved = Path.GetFullPath(Path.Combine(_workspaceRoot, relativeOrAbsolute));
        if (!IsWithinWorkspace(resolved) || !IsWithinWorkspace(ResolveRealPath(resolved)))
        {
            error = $"访问被拒绝：路径 '{relativeOrAbsolute}' 超出工作区范围。";
            return null;
        }
        error = string.Empty;
        return resolved;
    }

    /// <summary>
    /// 只读工具的解析：允许工作区外的绝对路径。
    ///
    /// 工作区限制读取不是有效安全边界——run_command 里的 shell 从来不受它约束，
    /// 硬拒只会白烧一轮并把模型教成"被拒就换工具绕"（Codex 同样允许读工作区外，
    /// 锁的是写；Claude Code 明确不把自己当安全边界）。写与命令仍走 ResolveSafePath
    /// 的工作区守卫；敏感路径的读权限留给安全中心的规则引擎统一管。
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
    internal static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return full;

        var relative = full[root.Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        var index = 0;
        for (; index < relative.Length; index++)
        {
            var next = Path.Combine(current, relative[index]);
            if (!File.Exists(next) && !Directory.Exists(next)) break;
            current = ResolveOne(next);
        }
        for (; index < relative.Length; index++) current = Path.Combine(current, relative[index]);
        return Path.GetFullPath(current);
    }

    private static string ResolveOne(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        }
        catch
        {
            // 无权限解析链接时保持字面路径；外层仍会做包含判断。
            return path;
        }
    }
}
