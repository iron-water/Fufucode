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
public sealed class ProductionToolDispatcher : IPureToolDispatcher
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
    /// <summary>Live host authority, rechecked after approvals immediately before builtin execution.</summary>
    public Func<string, bool>? HostAuthorization { get; set; }
    public Action<PureToolCall, string, int?>? HostExecutionAudit { get; set; }
    public Security.SecurityPolicyEvaluator? SecurityEvaluator { get; set; }
    public Security.SecurityBackupStore? SecurityBackups { get; set; }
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

    /// <summary>判断工具是否为并发安全（只读无副作用：可多线程并行执行）。</summary>
    public static bool IsConcurrencySafe(string toolName) => toolName switch
    {
        "read_file" or "list_dir" or "grep_search" or "glob_files" => true,
        // 子代理各自持有独立上下文；read 天然只读，patch 的写入被限制在独立 worktree。
        // worktree 创建在运行器内部串行化，因此多次派发可以并行。
        NativeSubagentContract.ToolName => true,
        _ => false,
    };

    /// <summary>判断工具是否具有变更性（文件写/修改或系统命令）。</summary>
    public static bool IsMutatingTool(string toolName) => toolName switch
    {
        "write_file" or "edit_file" or "run_command" => true,
        _ => false,
    };

    /// <summary>
    /// Plan 模式只放行明确只读的原生工具。插件/MCP/子代理等第三方工具
    /// 无法静态证明只读，必须按变更性处理，不能只拦三个内置写工具。
    /// </summary>
    public static bool IsPlanSafeTool(string toolName) => toolName switch
    {
        "read_file" or "list_dir" or "grep_search" or "glob_files" or "update_plan" => true,
        _ => false,
    };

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
        if (HostAuthorization?.Invoke(call.Name) == false)
            return new PureToolResult(call.Id, false, "Host authorization was stopped or revoked.");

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
            var result = call.Name switch
            {
                "read_file" => await ExecuteReadFileAsync(call, cancellationToken).ConfigureAwait(false),
                "write_file" => await ExecuteWriteFileAsync(call, cancellationToken).ConfigureAwait(false),
                "edit_file" => await ExecuteEditFileAsync(call, cancellationToken).ConfigureAwait(false),
                "list_dir" => await Task.Run(() => ExecuteListDir(call), cancellationToken).ConfigureAwait(false),
                "grep_search" => await ExecuteGrepSearchAsync(call, cancellationToken).ConfigureAwait(false),
                "glob_files" => await Task.Run(() => ExecuteGlobFiles(call, cancellationToken), cancellationToken).ConfigureAwait(false),
                "run_command" => await ExecuteRunCommandAsync(call, cancellationToken).ConfigureAwait(false),
                "update_plan" => ExecuteUpdatePlan(call),
                _ => new PureToolResult(call.Id, false, $"未知工具：'{call.Name}'。")
            };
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
    private static string ResolveRealPath(string path)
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

    private async Task<PureToolResult> ExecuteReadFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } rawPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        // OMP 风格行选区：file:10-20、file:10+5（第 10 行再带 5 行）、file:-50、
        // file:5-16,960-973。选区与 offset/limit 二选一，避免两种游标语义冲突。
        var (relPath, selector) = SplitReadSelector(rawPath);
        var hasOffset = doc.RootElement.TryGetProperty("offset", out var offsetElem);
        var hasLimit = doc.RootElement.TryGetProperty("limit", out var limitElem);
        if (selector is not null && (hasOffset || hasLimit))
            return new PureToolResult(call.Id, false, "行选区（path:N 或 path:A-B）不能与 offset/limit 同时使用。");

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        // 二进制文件不读入上下文：检测前缀中的 NUL 字节。
        if (await LooksBinaryAsync(target, ct).ConfigureAwait(false))
        {
            if (Path.GetExtension(target).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".ico" or ".tiff" or ".tif" or ".avif" or ".heic")
                return new PureToolResult(call.Id, false, $"'{relPath}' 是图片文件，read_file 仅支持文本。请提示用户在输入框中使用 @'{relPath}' 或 Ctrl+V 粘贴图片以便模型直接查看。");
            return new PureToolResult(call.Id, false, $"'{relPath}' 看起来是二进制文件，read_file 只读取文本。");
        }

        var offset = 1;
        var limit = 2000;
        if (hasOffset && (!offsetElem.TryGetInt32(out offset) || offset < 1))
            return new PureToolResult(call.Id, false, "参数 'offset' 必须是大于 0 的整数。");
        if (hasLimit && (!limitElem.TryGetInt32(out limit) || limit < 1))
            return new PureToolResult(call.Id, false, "参数 'limit' 必须是大于 0 的整数。");
        limit = Math.Min(limit, 5000);

        if (selector is not null)
            return await ExecuteReadSelectionAsync(call, target, relPath, selector, ct).ConfigureAwait(false);

        // 兼容未提供 offset/limit 时的纯文本返回契约：整文件读取按行有界返回。
        // 以前这里会整篇返回，再由 Agent 循环从中间硬截断——既切断行边界，也不给续读指引。
        // 现在在工具层按行边界截断并显式给出下一次 offset，模型可以直接续读。
        if (!hasOffset && !hasLimit)
        {
            var fileInfo = new FileInfo(target);
            if (fileInfo.Length > 10 * 1024 * 1024)
                return new PureToolResult(call.Id, false,
                    $"文件大于 10MB，请使用 offset/limit 分页读取：'{relPath}'。");
            try
            {
                // UTF-8 的字符数不会超过字节数：文件在上限内时必然不会截断，
                // 直接读原文即可，既保留原始换行字节，也避免扫描两遍。
                if (fileInfo.Length <= FullReadCharLimit)
                {
                    await using var stream = new FileStream(target, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite, bufferSize: 8192, useAsync: true);
                    using var strictReader = new StreamReader(stream, new UTF8Encoding(false, true),
                        detectEncodingFromByteOrderMarks: true);
                    return new PureToolResult(call.Id, true,
                        await strictReader.ReadToEndAsync(ct).ConfigureAwait(false));
                }

                var full = new StringBuilder();
                var readLines = 0;
                var truncated = false;
                using (var reader = new StreamReader(target, new UTF8Encoding(false, true),
                           detectEncodingFromByteOrderMarks: true))
                {
                    while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                    {
                        if (full.Length + line.Length > FullReadCharLimit)
                        {
                            // 单行本身就超过整读上限时，返回“前 0 行 + offset 1”会让模型无限重试；
                            // 必须明确告知改用分页或命令处理。
                            if (readLines == 0)
                                return new PureToolResult(call.Id, false,
                                    $"第 1 行长度超过整读上限（{line.Length} 字符）。" +
                                    "请使用 offset/limit 分页读取，或用 run_command 处理该行。");
                            truncated = true;
                            break;
                        }
                        full.AppendLine(line);
                        readLines++;
                    }
                }

                if (!truncated)
                    return new PureToolResult(call.Id, true, full.ToString());

                full.Append($"\n[文件较长，已按行截断到前 {readLines} 行。使用 offset: {readLines + 1} 继续读取]");
                return new PureToolResult(call.Id, true, full.ToString());
            }
            catch (DecoderFallbackException)
            {
                return new PureToolResult(call.Id, false,
                    $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），请改用 run_command 处理。");
            }
        }

        var sb = new StringBuilder();
        var lineNo = 0;
        var emitted = 0;
        var hasMore = false;
        using (var reader = new StreamReader(target, new UTF8Encoding(false, true),
                   detectEncodingFromByteOrderMarks: true))
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                lineNo++;
                if (lineNo < offset) continue;
                if (emitted >= limit)
                {
                    hasMore = true;
                    break;
                }
                emitted++;
                // 分页同样必须截断超长单行：整读分支会指引模型"改用 offset/limit 分页"，
                // 若分页原样吐出 60K 字符的单行，等于把整读要防的上下文爆炸换了条路放行。
                // 截断口径与行选区分支一致（MaxPagedLineChars + 明确标注），行号游标照常前进。
                var text = line.Length > MaxPagedLineChars
                    ? line[..MaxPagedLineChars] + $" …[本行共 {line.Length} 字符，已截断]"
                    : line;
                sb.Append(lineNo).Append('\t').AppendLine(text);
            }
        }

        if (lineNo == 0)
            return new PureToolResult(call.Id, true, "（文件为空）");
        if (emitted == 0)
        {
            // 越界不再简单报错：模型多半是照着截断提示猜的行号。钳回文件末尾并给出
            // 有效区间，让它当轮就能读到最后几行确认边界，省掉一次往返。
            var from = Math.Max(1, Math.Min(lineNo, 200));
            var tailSb = new StringBuilder();
            var tailFrom = lineNo - from + 1;
            var skipped = 0;
            using (var reader = new StreamReader(target, new UTF8Encoding(false, true),
                       detectEncodingFromByteOrderMarks: true))
            {
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    skipped++;
                    if (skipped < tailFrom) continue;
                    tailSb.Append(skipped).Append('\t').AppendLine(line);
                }
            }
            return new PureToolResult(call.Id, true,
                $"[offset {offset} 超出文件总行数（共 {lineNo} 行），已自动返回最后 {from} 行：]\n" +
                tailSb.ToString().TrimEnd('\r', '\n'));
        }

        var lastRead = offset + emitted - 1;
        if (hasMore)
            sb.Append($"\n[已读取至第 {lastRead} 行。使用 offset: {lastRead + 1} 继续查看]");

        // 只去掉 AppendLine 引入的末尾换行，保留每一行原有的尾部空白。
        return new PureToolResult(call.Id, true, sb.ToString().TrimEnd('\r', '\n'));
    }

    // 分页读取时单行最多返回的字符数；超出部分标注截断，保证行号游标仍能前进。
    private const int MaxPagedLineChars = 8 * 1024;

    // 单次整文件读取的字符上限：按行边界截断，避免把超长文件整篇塞进上下文后
    // 再被循环层从中间切断。必须明显小于 NativeAgentLoop 的 64KiB 工具结果预算，
    // 否则工具层刚排好的行边界又会被循环层二次截断，续读提示也会被切掉。
    private const int FullReadCharLimit = 48 * 1024;

    private static async Task<bool> LooksBinaryAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[8192];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            bufferSize: 4096, useAsync: true);
        var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (read == 0) return false;

        // UTF-16/UTF-32 文本天然含 NUL 字节：先按 BOM 判定为文本，否则大量合法的
        // Windows 文本文件会被当成二进制拒绝，而 write_file/edit_file 却明确支持它们。
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
            return false;
        if (read >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            return false;

        return buffer.AsSpan(0, read).Contains((byte)0);
    }

    /// <summary>
    /// 按 BOM 严格识别可编辑文本的编码；无法识别的非 UTF-8 文本返回 null，
    /// 由调用方拒绝编辑，避免把 GBK/ANSI 文件静默写坏。
    /// </summary>
    private static (string Text, Encoding Encoding)? TryDecodeEditable(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true, true).GetString(bytes, 3, bytes.Length - 3), new UTF8Encoding(true));
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), Encoding.Unicode);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), Encoding.BigEndianUnicode);
        try
        {
            return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// 写盘前守卫（对应 SWE-agent ACI 的 linter）：JSON 目标必须是可解析的结构。
    /// 直接把坏 JSON 写进磁盘，会让模型在后续回合拿到一个自己造成的、更难定位的错误；
    /// 在写盘前拒绝并指出行号，成本更低。允许注释与尾随逗号，避免误伤 JSONC 配置。
    /// </summary>
    private static string? ValidateStructuredText(string target, string content)
    {
        if (!target.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(content)) return null;
        try
        {
            using var _ = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            return null;
        }
        catch (JsonException error)
        {
            var line = error.LineNumber is { } number ? $"第 {number + 1} 行" : "未知位置";
            return $"写入被拒绝：'{Path.GetFileName(target)}' 的内容不是合法 JSON（{line}）。" +
                   $"请修正后再写盘，原始错误：{error.Message}";
        }
    }

    // 同进程所有会话共享；外部编辑器/进程不参与此锁，原子替换并非跨进程 CAS。
    private static readonly object PathLocksGate = new();
    private static readonly Dictionary<string, PathLock> PathLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class PathLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private sealed class PathLease(string path, PathLock entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            // 幂等：重复 Dispose 不能二次 Release 或把引用计数减成负数。
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            entry.Semaphore.Release();
            ReleasePathReference(path, entry);
        }
    }

    private static void ReleasePathReference(string path, PathLock entry)
    {
        lock (PathLocksGate)
        {
            if (--entry.Users != 0) return;
            PathLocks.Remove(path);
            entry.Semaphore.Dispose();
        }
    }

    private static async Task<IDisposable> AcquirePathAsync(string target, CancellationToken ct)
    {
        var path = ResolveRealPath(target);
        PathLock entry;
        lock (PathLocksGate)
        {
            if (!PathLocks.TryGetValue(path, out entry!)) PathLocks[path] = entry = new PathLock();
            entry.Users++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new PathLease(path, entry);
        }
        catch
        {
            ReleasePathReference(path, entry);
            throw;
        }
    }

    private async Task WriteAllTextAtomicAsync(string target, string content, Encoding encoding,
        CancellationToken ct)
    {
        if (SecurityEvaluator is { } evaluator)
        {
            var policy = evaluator.Store.Current;
            if (policy.Enabled)
            {
                if (evaluator.FileAction(target, "write") == Security.SecurityAction.Deny)
                    throw new UnauthorizedAccessException("安全策略禁止写入。");
                if (policy.BackupEnabled)
                    (SecurityBackups ?? throw new IOException("安全备份服务不可用，已停止写入。")).Capture(target, policy);
            }
        }
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await File.WriteAllTextAsync(temp, content, encoding, ct).ConfigureAwait(false);
            File.Move(temp, target, overwrite: true);
            InvalidateWorkspaceIndex();
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private async Task<PureToolResult> ExecuteWriteFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } relPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        if (!doc.RootElement.TryGetProperty("content", out var contentElem) ||
            contentElem.ValueKind != JsonValueKind.String || contentElem.GetString() is not { } content)
            return new PureToolResult(call.Id, false, "缺少必需参数 'content'（字符串）。");

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 覆盖已有文件时沿用其原编码与 BOM，避免把 UTF-16/BOM 文件写成 UTF-8。
        var encoding = Encoding.UTF8;
        if (File.Exists(target))
        {
            var existing = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
            if (existing is { } decoded) encoding = decoded.Encoding;
        }

        if (ValidateStructuredText(target, content) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, content, encoding, ct).ConfigureAwait(false);
        return new PureToolResult(call.Id, true, $"已成功写入文件 '{relPath}'（{content.Length} 字符）。");
    }

    private async Task<PureToolResult> ExecuteEditFileAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("path", out var pathElem) || pathElem.GetString() is not { } relPath)
            return new PureToolResult(call.Id, false, "缺少必需参数 'path'。");

        if (doc.RootElement.TryGetProperty("edits", out var editsElem))
            return await ExecuteBatchEditAsync(call, editsElem, relPath, ct).ConfigureAwait(false);

        if (!doc.RootElement.TryGetProperty("old_string", out var oldElem) || oldElem.GetString() is not { } oldStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'old_string'。");

        if (!doc.RootElement.TryGetProperty("new_string", out var newElem) || newElem.GetString() is not { } newStr)
            return new PureToolResult(call.Id, false, "缺少必需参数 'new_string'。");

        var replaceAll = doc.RootElement.TryGetProperty("replace_all", out var repElem) && repElem.ValueKind == JsonValueKind.True;

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        if (oldStr.Length == 0)
            return new PureToolResult(call.Id, false, "old_string 不能为空。");

        var decodedFile = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
        if (decodedFile is null)
            return new PureToolResult(call.Id, false,
                $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），为避免损坏文件已拒绝编辑。");
        var (rawContent, fileEncoding) = decodedFile.Value;

        // 换行符按文件真实字节匹配：依次尝试原样 / LF / CRLF 三种候选，选中第一个命中者，
        // 替换时使用同风格的新文本。这样均匀 CRLF、均匀 LF、以及混合换行文件都不会被整体改写。
        var lfOld = oldStr.Replace("\r\n", "\n");
        var lfNew = newStr.Replace("\r\n", "\n");
        var crlfOld = lfOld.Replace("\n", "\r\n");
        var crlfNew = lfNew.Replace("\n", "\r\n");

        string? chosenOld = null;
        string? chosenNew = null;
        foreach (var (candidateOld, candidateNew) in new[]
                 {
                     (oldStr, newStr),
                     (lfOld, lfNew),
                     (crlfOld, crlfNew),
                 })
        {
            if (candidateOld.Length == 0 || !rawContent.Contains(candidateOld, StringComparison.Ordinal)) continue;
            chosenOld = candidateOld;
            chosenNew = candidateNew;
            break;
        }

        if (chosenOld is null)
            return new PureToolResult(call.Id, false, $"在 '{relPath}' 中未找到匹配的 old_string。请使用 read_file 确认最新内容。");

        if (string.Equals(chosenOld, chosenNew, StringComparison.Ordinal))
            return new PureToolResult(call.Id, false, "old_string 与 new_string 完全相同，无需替换。");

        var count = 0;
        var idx = 0;
        while ((idx = rawContent.IndexOf(chosenOld, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += chosenOld.Length;
        }

        if (count > 1 && !replaceAll)
        {
            var lineNumbers = FindLineNumbers(rawContent, chosenOld);
            var lineHint = lineNumbers.Count > 0 ? $"（在第 {string.Join("、", lineNumbers.Take(5))} 行）" : "";
            return new PureToolResult(call.Id, false, $"在 '{relPath}' 中找到 {count} 处匹配{lineHint}。请提供更多上下文行使其唯一，或设置 replace_all: true。");
        }

        var replacedContent = replaceAll
            ? rawContent.Replace(chosenOld, chosenNew!, StringComparison.Ordinal)
            : ReplaceFirst(rawContent, chosenOld, chosenNew!);
        if (ValidateStructuredText(target, replacedContent) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = BuildEditPreview(rawContent, chosenOld, chosenNew!);
        var msg = $"已成功更新 '{relPath}'（替换了 {count} 处）。";
        if (!string.IsNullOrEmpty(preview)) msg += $"\n{preview}";
        return new PureToolResult(call.Id, true, msg);
    }

    private static readonly Regex ReadSelectorPattern = new(
        @"^(?<path>.+):(?<sel>-?\d+(?:[-+]\d+)?(?:,-?\d+(?:[-+]\d+)?)*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static (string Path, string? Selector) SplitReadSelector(string raw)
    {
        var match = ReadSelectorPattern.Match(raw);
        if (!match.Success) return (raw, null);
        var path = match.Groups["path"].Value;
        return string.IsNullOrWhiteSpace(path) ? (raw, null) : (path, match.Groups["sel"].Value);
    }

    private async Task<PureToolResult> ExecuteReadSelectionAsync(PureToolCall call, string target, string relPath,
        string selector, CancellationToken ct)
    {
        var info = new FileInfo(target);
        if (info.Length > 10 * 1024 * 1024)
            return new PureToolResult(call.Id, false,
                $"文件大于 10MB，请缩小选区：'{relPath}:{selector}'。");

        var lines = new List<string>();
        try
        {
            using var reader = new StreamReader(target, new UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: true);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                lines.Add(line);
        }
        catch (DecoderFallbackException)
        {
            return new PureToolResult(call.Id, false,
                $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），请改用 run_command 处理。");
        }

        if (lines.Count == 0) return new PureToolResult(call.Id, true, "（文件为空）");
        if (!TryParseReadRanges(selector, lines.Count, out var ranges, out var rangeError))
            return new PureToolResult(call.Id, false, rangeError);

        var sb = new StringBuilder();
        foreach (var (start, end) in ranges)
        {
            if (ranges.Count > 1) sb.AppendLine($"--- 第 {start}-{end} 行 ---");
            for (var lineNo = start; lineNo <= end; lineNo++)
            {
                var line = lines[lineNo - 1];
                var text = line.Length > MaxPagedLineChars
                    ? line[..MaxPagedLineChars] + $" …[本行共 {line.Length} 字符，已截断]"
                    : line;
                sb.Append(lineNo).Append('\t').AppendLine(text);
            }
        }
        var totalChars = lines.Sum(line => (long)line.Length + 1);
        sb.Append($"[文件共 {lines.Count} 行，{totalChars} 字符]");
        return new PureToolResult(call.Id, true, sb.ToString().TrimEnd('\r', '\n'));
    }

    private static bool TryParseReadRanges(string selector, int totalLines,
        out List<(int Start, int End)> ranges, out string error)
    {
        ranges = new List<(int, int)>();
        error = string.Empty;
        foreach (var token in selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int start;
            int end;
            if (token.StartsWith('-') && int.TryParse(token[1..], out var tail))
            {
                if (tail <= 0) { error = $"选区 '{token}' 无效：行数必须大于 0。"; return false; }
                start = Math.Max(1, totalLines - tail + 1);
                end = totalLines;
            }
            else if (token.Contains('+', StringComparison.Ordinal))
            {
                var parts = token.Split('+');
                if (parts.Length != 2 || !int.TryParse(parts[0], out start) ||
                    !int.TryParse(parts[1], out var extra) || start < 1 || extra < 0)
                { error = $"选区 '{token}' 无效：格式应为 A+C。"; return false; }
                end = start + extra;
            }
            else if (token.Contains('-', StringComparison.Ordinal))
            {
                var parts = token.Split('-');
                if (parts.Length != 2 || !int.TryParse(parts[0], out start) ||
                    !int.TryParse(parts[1], out end) || start < 1 || end < start)
                { error = $"选区 '{token}' 无效：格式应为 A-B 且 A<=B。"; return false; }
            }
            else if (int.TryParse(token, out var single) && single >= 1)
            {
                start = end = single;
            }
            else
            {
                error = $"选区 '{token}' 无效：支持 N、A-B、A+C、-N，可用逗号组合。";
                return false;
            }

            if (start > totalLines || end > totalLines)
            {
                error = $"选区 {start}-{end} 超出文件总行数（共 {totalLines} 行）。";
                return false;
            }
            ranges.Add((start, Math.Min(end, totalLines)));
        }

        if (ranges.Count == 0) { error = "至少需要一个行选区。"; return false; }
        return true;
    }

    /// <summary>
    /// 批量编辑：所有锚点都先对原始文件求值，再检查替换区间是否重叠，最后从后往前应用。
    /// 这样前一条编辑不会让后一条的 old_string 失效；任何一条失败都不会写盘。
    /// </summary>
    private async Task<PureToolResult> ExecuteBatchEditAsync(PureToolCall call, JsonElement editsElem,
        string relPath, CancellationToken ct)
    {
        if (editsElem.ValueKind != JsonValueKind.Array || editsElem.GetArrayLength() == 0)
            return new PureToolResult(call.Id, false, "edits 必须是非空数组。");
        if (editsElem.GetArrayLength() > 20)
            return new PureToolResult(call.Id, false, "单次最多提交 20 条编辑。");

        var edits = new List<(int Index, string Old, string New, bool ReplaceAll)>();
        var index = 0;
        foreach (var edit in editsElem.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, $"edits[{index}] 必须是对象。");
            if (!edit.TryGetProperty("old_string", out var oldElem) ||
                oldElem.GetString() is not { Length: > 0 } oldStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少非空 old_string。");
            if (!edit.TryGetProperty("new_string", out var newElem) ||
                newElem.GetString() is not { } newStr)
                return new PureToolResult(call.Id, false, $"edits[{index}] 缺少 new_string。");
            var replaceAll = edit.TryGetProperty("replace_all", out var repElem) &&
                             repElem.ValueKind == JsonValueKind.True;
            edits.Add((index++, oldStr, newStr, replaceAll));
        }

        var target = ResolveSafePath(relPath, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);
        using var pathLease = await AcquirePathAsync(target, ct).ConfigureAwait(false);
        if (!File.Exists(target))
            return new PureToolResult(call.Id, false, $"文件不存在：'{relPath}'。");

        var decodedFile = TryDecodeEditable(await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false));
        if (decodedFile is null)
            return new PureToolResult(call.Id, false,
                $"'{relPath}' 不是 UTF-8/UTF-16 文本（可能是 GBK/ANSI 编码），为避免损坏文件已拒绝编辑。");
        var (rawContent, fileEncoding) = decodedFile.Value;

        var ranges = new List<(int Start, int Length, string NewText, int EditIndex)>();
        var applied = new List<(string Old, string New)>();
        foreach (var edit in edits)
        {
            var lfOld = edit.Old.Replace("\r\n", "\n");
            var lfNew = edit.New.Replace("\r\n", "\n");
            var crlfOld = lfOld.Replace("\n", "\r\n");
            var crlfNew = lfNew.Replace("\n", "\r\n");

            string? chosenOld = null;
            string? chosenNew = null;
            foreach (var (candidateOld, candidateNew) in new[]
                     {
                         (edit.Old, edit.New),
                         (lfOld, lfNew),
                         (crlfOld, crlfNew),
                     })
            {
                if (candidateOld.Length == 0 ||
                    !rawContent.Contains(candidateOld, StringComparison.Ordinal)) continue;
                chosenOld = candidateOld;
                chosenNew = candidateNew;
                break;
            }

            if (chosenOld is null)
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 在 '{relPath}' 中未找到匹配的 old_string。请使用 read_file 确认最新内容。");
            if (string.Equals(chosenOld, chosenNew, StringComparison.Ordinal))
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 的 old_string 与 new_string 完全相同，无需替换。");

            var starts = new List<int>();
            var cursor = 0;
            while ((cursor = rawContent.IndexOf(chosenOld, cursor, StringComparison.Ordinal)) >= 0)
            {
                starts.Add(cursor);
                cursor += chosenOld.Length;
            }

            if (starts.Count > 1 && !edit.ReplaceAll)
            {
                var lineNumbers = FindLineNumbers(rawContent, chosenOld);
                var lineHint = lineNumbers.Count > 0
                    ? $"（在第 {string.Join("、", lineNumbers.Take(5))} 行）"
                    : "";
                return new PureToolResult(call.Id, false,
                    $"edits[{edit.Index}] 在 '{relPath}' 中找到 {starts.Count} 处匹配{lineHint}。" +
                    "请提供更多上下文行使其唯一，或设置 replace_all: true。");
            }

            foreach (var start in starts)
                ranges.Add((start, chosenOld.Length, chosenNew!, edit.Index));
            applied.Add((chosenOld, chosenNew!));
        }

        var ordered = ranges.OrderBy(range => range.Start).ToArray();
        for (var i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].Start < ordered[i - 1].Start + ordered[i - 1].Length)
                return new PureToolResult(call.Id, false,
                    $"edits[{ordered[i - 1].EditIndex}] 与 edits[{ordered[i].EditIndex}] 的替换范围重叠，" +
                    "请拆成互不重叠的编辑。");
        }

        long replacedLength = rawContent.Length;
        foreach (var range in ordered)
            replacedLength += (long)range.NewText.Length - range.Length;
        if (replacedLength > int.MaxValue)
            return new PureToolResult(call.Id, false,
                $"编辑结果将超过 {int.MaxValue} 个字符，已拒绝以免截断 '{relPath}'。");

        var replacement = new StringBuilder((int)replacedLength);
        var copiedThrough = 0;
        foreach (var range in ordered)
        {
            replacement.Append(rawContent, copiedThrough, range.Start - copiedThrough);
            replacement.Append(range.NewText);
            copiedThrough = range.Start + range.Length;
        }
        replacement.Append(rawContent, copiedThrough, rawContent.Length - copiedThrough);
        var replacedContent = replacement.ToString();

        if (ValidateStructuredText(target, replacedContent) is { } invalid)
            return new PureToolResult(call.Id, false, invalid);

        FileChangeJournal.Capture(call.Id, target);
        await WriteAllTextAtomicAsync(target, replacedContent, fileEncoding, ct).ConfigureAwait(false);

        var preview = new StringBuilder();
        foreach (var (oldText, newText) in applied.Take(3))
        {
            var item = BuildEditPreview(rawContent, oldText, newText);
            if (item.Length > 0) preview.AppendLine().Append(item);
        }

        var message = $"已成功更新 '{relPath}'（{edits.Count} 条编辑，共替换 {ranges.Count} 处）。";
        if (preview.Length > 0) message += "\n" + preview.ToString().Trim();
        return new PureToolResult(call.Id, true, message);
    }

    private static List<int> FindLineNumbers(string text, string pattern)
    {
        var lines = new List<int>();
        var lineNo = 1;
        var idx = 0;
        var textLen = text.Length;
        var patLen = Math.Max(1, pattern.Length);
        while (idx < textLen)
        {
            var matchIdx = text.IndexOf(pattern, idx, StringComparison.Ordinal);
            if (matchIdx < 0) break;
            while (idx < matchIdx)
            {
                if (text[idx] == '\n') lineNo++;
                idx++;
            }
            lines.Add(lineNo);
            idx += patLen;
        }
        return lines;
    }

    private static string BuildEditPreview(string original, string oldStr, string newStr)
    {
        var pos = original.IndexOf(oldStr, StringComparison.Ordinal);
        if (pos < 0) return string.Empty;

        var lineNo = 1;
        for (var i = 0; i < pos; i++) if (original[i] == '\n') lineNo++;

        var oldLines = oldStr.Replace("\r\n", "\n").Split('\n');
        var newLines = newStr.Replace("\r\n", "\n").Split('\n');

        var sb = new StringBuilder();
        sb.AppendLine($"@@ 第 {lineNo} 行附近变更 @@");
        foreach (var line in oldLines.Take(5)) sb.AppendLine($"- {line}");
        if (oldLines.Length > 5) sb.AppendLine($"- ... (其余 {oldLines.Length - 5} 行)");
        foreach (var line in newLines.Take(5)) sb.AppendLine($"+ {line}");
        if (newLines.Length > 5) sb.AppendLine($"+ ... (其余 {newLines.Length - 5} 行)");
        return sb.ToString().TrimEnd();
    }

    private static string ReplaceFirst(string text, string search, string replace)
    {
        var pos = text.IndexOf(search, StringComparison.Ordinal);
        if (pos < 0) return text;
        return text[..pos] + replace + text[(pos + search.Length)..];
    }

    private PureToolResult ExecuteListDir(PureToolCall call)
    {
        var relPath = ".";
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } p)
                relPath = p;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        var target = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (target is null) return new PureToolResult(call.Id, false, error);

        if (!Directory.Exists(target))
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");

        const int limit = 500;
        var entries = Directory.GetFileSystemEntries(target)
            .OrderBy(entry => Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)
            .Take(limit + 1)
            .ToArray();

        var lines = new List<string>(Math.Min(entries.Length, limit));
        foreach (var entry in entries.Take(limit))
        {
            if (!SecurityReadable(entry)) continue;
            var isDir = Directory.Exists(entry);
            lines.Add((isDir ? "[DIR]  " : "[FILE] ") + Path.GetFileName(entry));
        }
        if (entries.Length > limit)
            lines.Add($"[列表已截断，仅显示前 {limit} 项]");

        return new PureToolResult(call.Id, true, string.Join("\n", lines));
    }

    private async Task<PureToolResult> ExecuteGrepSearchAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("pattern", out var patElem) || patElem.GetString() is not { } pattern || string.IsNullOrEmpty(pattern))
            return new PureToolResult(call.Id, false, "缺少必需参数 'pattern'。");

        var relPath = ".";
        if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } p)
            relPath = p;

        string? globPattern = null;
        if (doc.RootElement.TryGetProperty("glob", out var globElem) && globElem.GetString() is { } g)
            globPattern = g;

        var caseSensitive = doc.RootElement.TryGetProperty("case_sensitive", out var csElem) && csElem.ValueKind == JsonValueKind.True;

        var contextLines = 0;
        if (doc.RootElement.TryGetProperty("context_lines", out var clElem) && clElem.TryGetInt32(out var cl) && cl > 0)
            // 上限 20：足够覆盖一个完整函数体，同时仍受 max_matches 与输出预算约束。
            contextLines = Math.Clamp(cl, 0, 20);

        var maxMatches = 100;
        if (doc.RootElement.TryGetProperty("max_matches", out var mmElem) && mmElem.TryGetInt32(out var mm) && mm > 0)
            maxMatches = Math.Min(mm, 1000);

        // 保留旧的文件偏移；常规续页用游标，不跳过文件内的剩余命中。
        var offset = 0;
        if (doc.RootElement.TryGetProperty("offset", out var offElem) && offElem.TryGetInt32(out var off) && off > 0)
            offset = off;

        GrepSearchPage.Cursor? cursor = null;
        if (doc.RootElement.TryGetProperty("cursor", out var cursorElem))
        {
            if (offset != 0) return new PureToolResult(call.Id, false, "cursor 不能和非零 offset 同时使用。");
            if (cursorElem.ValueKind != JsonValueKind.String ||
                !GrepSearchPage.Cursor.TryParse(cursorElem.GetString(), out var next))
                return new PureToolResult(call.Id, false, "cursor 无效；请传入上页的 next_cursor 字符串。");
            cursor = next;
        }

        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) return new PureToolResult(call.Id, false, error);

        var singleFile = File.Exists(targetDir);
        if (!singleFile && !Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"路径不存在：'{relPath}'。");

        GrepSearchPage page;
        try
        {
            page = new GrepSearchPage(pattern, caseSensitive, maxMatches, contextLines, offset, cursor);
        }
        catch (ArgumentException ex)
        {
            return new PureToolResult(call.Id, false, $"正则表达式无效：{ex.Message}");
        }

        var globRegex = string.IsNullOrEmpty(globPattern) ? null : BuildWildcardRegex(globPattern);
        if (ReferenceEquals(globRegex, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的 glob 模式：'{globPattern}'。");

        try
        {
            await Task.Run(() =>
            {
                if (!singleFile && !IsWorkspaceRoot(targetDir))
                {
                    // 非根路径直接扫描目标子树。工作区根索引在大型主目录下会触碰所有
                    // 兄弟目录，既拖慢 scoped 查询，也让索引 TTL 产生子目录假阴性。
                    SearchDirectoryRecursive(targetDir, globRegex, page, IgnoreMatcher(), ct);
                    return;
                }

                var indexed = SearchIndexedFiles(targetDir, globRegex, page, ct, singleFile);
                if (!singleFile && !indexed)
                {
                    // 根目录没有可索引文件时仍做一次真实枚举，保证空/刚创建的
                    // 工作区不会被误报为不存在的搜索范围。
                    SearchDirectoryRecursive(targetDir, globRegex, page, IgnoreMatcher(), ct);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (RegexMatchTimeoutException)
        {
            return new PureToolResult(call.Id, false,
                "正则匹配超时（灾难性回溯），搜索已中止。请简化正则表达式后重试。");
        }

        if (page.CursorNotReached)
            return new PureToolResult(call.Id, false, "cursor 已失效或不在本次检索范围内；请从第一页重新搜索。");
        if (page.BudgetError)
            return new PureToolResult(call.Id, false, "路径或上下文过长，无法在输出预算内返回一条命中。请减少 context_lines 或使用较短路径。");
        return new PureToolResult(call.Id, true, page.Format());
    }

    /// <summary>
    /// 按 30 秒 TTL 的工作区索引检索。返回 false 表示目标子树在索引里**完全没有条目**
    /// （目录是索引建立之后才出现/写入的，比如 run_command 或外部进程刚生成的文件）：
    /// 此时索引给不出可信的"跳过了哪些大文件"，调用方必须回退磁盘真实枚举，
    /// 否则"未找到匹配项"是假阴性。前缀判定在 glob 过滤之前，避免 glob 无命中被误判为目录缺失。
    /// </summary>
    private bool SearchIndexedFiles(string targetDir, Regex? globRegex, GrepSearchPage page,
        CancellationToken ct, bool singleFile = false)
    {
        var prefix = Relative(targetDir).TrimEnd('/');
        if (prefix == ".") prefix = string.Empty;
        var prefixWithSeparator = prefix.Length == 0 ? string.Empty : prefix + "/";
        var inScope = 0;

        // Explicit file searches must not build/enumerate the whole workspace index.
        foreach (var relative in singleFile ? new[] { Relative(targetDir) } : WorkspaceFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (page.Done) break;
            if (!singleFile && prefixWithSeparator.Length > 0 &&
                !relative.StartsWith(prefixWithSeparator, StringComparison.Ordinal)) continue;
            inScope++;

            var fileName = Path.GetFileName(relative);
            if (globRegex is not null &&
                !WildcardMatches(globRegex, fileName) && !WildcardMatches(globRegex, relative))
                continue;

            var full = Path.Combine(_workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!SecurityReadable(full)) continue;
            page.Scan(full, relative, ct);
        }

        return inScope > 0;
    }

    private void SearchDirectoryRecursive(string currentDir, Regex? globRegex, GrepSearchPage page,
        GitIgnoreMatcher ignore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (page.Done) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Done) return;

                if (!SecurityReadable(file)) continue;
                var fileName = Path.GetFileName(file);
                var relative = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                if (ignore.IsIgnored(relative)) continue;
                if (globRegex is not null &&
                    !WildcardMatches(globRegex, fileName) && !WildcardMatches(globRegex, relative))
                    continue;

                page.Scan(file, relative, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (RegexMatchTimeoutException) { throw; }
        catch
        {
            // 目录在遍历中被删除或权限变化：停止该目录，继续其它分支。
            return;
        }

        try
        {
            foreach (var subDir in Directory.EnumerateDirectories(currentDir).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (page.Done) return;

                var dirName = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(dirName) || !SecurityReadable(subDir)) continue;
                // 不跟随目录符号链接/联接，避免扫描到工作区外或形成环。
                if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ignore.IsIgnored(Relative(subDir) + "/")) continue;

                SearchDirectoryRecursive(subDir, globRegex, page, ignore, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (RegexMatchTimeoutException) { throw; }
        catch { }
    }

    private PureToolResult ExecuteGlobFiles(PureToolCall call, CancellationToken ct)
    {
        using var span = PerfTracer.Step("tool.glob", "tool", "glob_files");
        var relPath = ".";
        var pattern = "*";
        var maxResults = 100;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("pattern", out var patElem) && patElem.GetString() is { } p && !string.IsNullOrWhiteSpace(p))
                pattern = p;
            if (doc.RootElement.TryGetProperty("path", out var pathElem) && pathElem.GetString() is { } path)
                relPath = path;
            if (doc.RootElement.TryGetProperty("max_results", out var mrElem) && mrElem.TryGetInt32(out var mr) && mr > 0)
                maxResults = Math.Min(mr, 1000);
        }
        catch (JsonException ex)
        {
            span.Fail("invalid_arguments");
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        span.Tag("path", relPath);
        span.Tag("pattern", pattern);
        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var error);
        if (targetDir is null) { span.Fail("path_rejected"); return new PureToolResult(call.Id, false, error); }

        if (!Directory.Exists(targetDir))
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'。");

        var globRegex = BuildWildcardRegex(pattern);
        if (ReferenceEquals(globRegex, NeverMatch))
            return new PureToolResult(call.Id, false, $"无效的通配符模式：'{pattern}'。");

        var matched = new List<string>();
        {
            using var scanSpan = PerfTracer.Step("tool.glob.scan");
            if (IsWorkspaceRoot(targetDir))
            {
                foreach (var relative in WorkspaceFiles(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (matched.Count >= maxResults) break;
                    if (!SecurityReadable(Path.Combine(_workspaceRoot, relative))) continue;
                    var fileName = Path.GetFileName(relative);
                    if (WildcardMatches(globRegex, fileName) || WildcardMatches(globRegex, relative))
                        matched.Add(relative);
                }
            }
            else
            {
                // 指定子目录时只枚举该子树；不先构建工作区根索引。
                EnumerateGlobRecursive(targetDir, globRegex, maxResults, matched, IgnoreMatcher(), ct);
            }
            matched.Sort(StringComparer.Ordinal);
            scanSpan.Tag("matched", matched.Count);
            scanSpan.Tag("truncated", matched.Count >= maxResults);
        }

        if (matched.Count == 0)
            return new PureToolResult(call.Id, true, "未找到匹配文件。");

        var output = string.Join("\n", matched);
        if (matched.Count >= maxResults)
            output +=
                $"\n[已达到最大数量（{maxResults} 条），列表被截断。收窄方式：让 pattern 更具体（如 src/**/*.cs）、" +
                "指定更小的 path，或提高 max_results 后重试]";

        return new PureToolResult(call.Id, true, output);
    }

    private void EnumerateGlobRecursive(string currentDir, Regex? regex, int maxResults, List<string> results, GitIgnoreMatcher ignore, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (results.Count >= maxResults) return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) return;

                var fileName = Path.GetFileName(file);
                var rel = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                if (!SecurityReadable(file)) continue;
                if (ignore.IsIgnored(rel)) continue;
                if (WildcardMatches(regex, fileName) || WildcardMatches(regex, rel))
                {
                    results.Add(rel);
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(currentDir))
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxResults) return;

                var dirName = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(dirName) || !SecurityReadable(subDir)) continue;
                if (new DirectoryInfo(subDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (ignore.IsIgnored(Relative(subDir) + "/")) continue;

                EnumerateGlobRecursive(subDir, regex, maxResults, results, ignore, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    private static readonly Regex NeverMatch = new("[^\\s\\S]", RegexOptions.None, TimeSpan.FromSeconds(1));

    /// <summary>预编译通配符正则；null 表示匹配任意路径，NeverMatch 表示模式非法。</summary>
    private static Regex? BuildWildcardRegex(string pattern)
    {
        if (pattern is "*" or "**/*" or "**") return null;
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace(@"\*\*/", @"(?:.*/)?")
            .Replace(@"\*\*", @".*")
            .Replace(@"\*", @"[^/\\]*")
            .Replace(@"\?", ".") + "$";
        var options = RegexOptions.NonBacktracking;
        if (OperatingSystem.IsWindows()) options |= RegexOptions.IgnoreCase;
        try { return new Regex(regexPattern, options, TimeSpan.FromSeconds(1)); }
        catch { return NeverMatch; }
    }

    private static bool WildcardMatches(Regex? regex, string input) => regex is null || regex.IsMatch(input);

    private async Task<PureToolResult> ExecuteRunCommandAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (!doc.RootElement.TryGetProperty("command", out var cmdElem) || cmdElem.GetString() is not { } cmd)
            return new PureToolResult(call.Id, false, "缺少必需参数 'command'。");

        var workingDirectory = _workspaceRoot;
        if (doc.RootElement.TryGetProperty("cwd", out var cwdElem) && cwdElem.ValueKind == JsonValueKind.String &&
            cwdElem.GetString() is { Length: > 0 } relativeCwd)
        {
            // 工作区外的起始目录须已授权到本会话或由审批绑定到这次调用；此处是启动前的最后复核。
            var resolved = Security.CommandDirectoryGrants.AuthorizeStart(SecurityEvaluator?.CommandDirectories, call,
                _workspaceRoot, relativeCwd, out var cwdError);
            if (resolved is null) return new PureToolResult(call.Id, false, cwdError);
            workingDirectory = resolved;
        }

        var fumo = FumoSettingsProvider?.Invoke() ?? FumoRuntimeSettings.Current;
        // 构建/测试命令经常超过 2 分钟；默认值来自 设置 → 高级（默认 300 秒）。
        var timeoutSeconds = Math.Clamp(fumo.CommandTimeoutSeconds, 1, FumoSettings.MaxCommandTimeoutSeconds);
        if (doc.RootElement.TryGetProperty("timeout_seconds", out var timeoutElem) &&
            timeoutElem.TryGetInt32(out var requestedTimeout) && requestedTimeout > 0)
            // 上限 3600 秒：完整构建/测试套件可能远超 10 分钟，600 秒的硬顶会误杀正常任务。
            timeoutSeconds = Math.Clamp(requestedTimeout, 1, FumoSettings.MaxCommandTimeoutSeconds);

        // 模型可按次指定 shell；否则用设置中的默认解释器（未设置时 pwsh 7 → Windows PowerShell → cmd）。
        string? requestedShell = null;
        if (doc.RootElement.TryGetProperty("shell", out var shellElem) && shellElem.ValueKind == JsonValueKind.String &&
            shellElem.GetString() is { Length: > 0 } shellId)
            requestedShell = shellId;
        var shell = CommandShells.Resolve(requestedShell ?? fumo.Shell, out var shellError);
        if (shell is null) return new PureToolResult(call.Id, false, $"无法启动命令解释器：{shellError}");

        string? tempScript;
        ProcessStartInfo psi;
        try
        {
            (psi, tempScript) = CommandShells.CreateStartInfo(shell, cmd, workingDirectory,
                new CommandShellLaunchOptions(fumo.LoadShellProfile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PureToolResult(call.Id, false, $"无法准备命令脚本：{ex.Message}");
        }
        try
        {
            return await RunShellProcessAsync(call, psi, cmd, shell, workingDirectory, timeoutSeconds, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<PureToolResult> RunShellProcessAsync(PureToolCall call, ProcessStartInfo psi, string cmd,
        ResolvedCommandShell shell, string workingDirectory, int timeoutSeconds, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi };
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var span = PerfTracer.Step("tool.process", "tool", "run_command");
        span.Tag("command", cmd);
        span.Tag("shell", shell.Kind.Id);
        span.Tag("cwd", workingDirectory);
        span.Tag("timeoutSeconds", timeoutSeconds);

        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            span.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"进程启动失败：{ex.Message}");
        }
        try { HostExecutionAudit?.Invoke(call, "process-started", process.Id); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        span.Tag("startMs", (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

        // 有界读取：只保留头部 32KB 与尾部 32KB，中间内容边读边丢弃（仍需排空管道，防止子进程因管道写满而卡死）。
        var stdoutTask = ReadHeadTailAsync(process.StandardOutput, CommandOutputHeadChars, CommandOutputTailChars, linkedCts.Token);
        var stderrTask = ReadHeadTailAsync(process.StandardError, CommandOutputHeadChars, CommandOutputTailChars, linkedCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception terminationError)
                {
                    throw new IOException("MANAGED_PROCESS_TERMINATION_UNKNOWN: process tree termination was not confirmed.", terminationError);
                }
                timedOut = true;
            }
        }

        if (ct.IsCancellationRequested) { span.Cancel(); throw new OperationCanceledException(ct); }

        var stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        var stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);

        span.Tag("exitCode", timedOut ? -1 : process.ExitCode);
        span.Tag("timedOut", timedOut);
        span.Tag("stdoutBytes", stdout.TotalChars);
        span.Tag("stderrBytes", stderr.TotalChars);
        span.Tag("dropped", stdout.Dropped || stderr.Dropped);
        // 性能页只带一个有界头部（tag 上限 256 字符），完整输出仍在工具结果里。
        if (Head(stdout.Head, 220) is { Length: > 0 } stdoutHead) span.Tag("stdoutHead", stdoutHead);
        if (Head(stderr.Head, 220) is { Length: > 0 } stderrHead) span.Tag("stderrHead", stderrHead);
        if (timedOut) span.Fail("timeout");
        else if (process.ExitCode != 0) span.Tag("ok", false);

        // 命令可能改动了工作区：文件索引必须失效。
        InvalidateWorkspaceIndex();
        if (timedOut)
        {
            var partial = BuildCommandOutput(-1, stdout, stderr);
            return new PureToolResult(call.Id, false,
                $"命令执行超时（超过 {timeoutSeconds} 秒）已被强行终止。\n" + partial);
        }

        var output = BuildCommandOutput(process.ExitCode, stdout, stderr);
        return new PureToolResult(call.Id, process.ExitCode == 0, output);
    }

    private const int CommandOutputHeadChars = 32 * 1024;
    private const int CommandOutputTailChars = 32 * 1024;

    private static string Head(string value, int limit) => value.Length <= limit ? value : value[..limit];

    private readonly record struct CapturedOutput(string Head, string Tail, bool Dropped, long TotalChars);

    /// <summary>
    /// 读取命令输出：头部累积到 headLimit；其后内容进入尾部环形缓冲（tailLimit），溢出时丢弃最旧的尾部字符。
    /// 只统计总长度，不保留中间内容，内存上限约 headLimit + tailLimit。
    /// </summary>
    private static async Task<CapturedOutput> ReadHeadTailAsync(StreamReader reader, int headLimit, int tailLimit,
        CancellationToken ct)
    {
        var head = new StringBuilder(capacity: Math.Min(headLimit, 8192));
        var tail = new CircularCharBuffer(tailLimit);
        var buffer = new char[8192];
        long total = 0;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                var toHead = Math.Min(read, headLimit - head.Length);
                if (toHead > 0) head.Append(buffer, 0, toHead);
                if (toHead < read) tail.Append(buffer.AsSpan(toHead, read - toHead));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return new CapturedOutput(head.ToString(), tail.ToString(), total > (long)headLimit + tailLimit, total);
    }

    private static async Task<CapturedOutput> SafeReadAsync(Task<CapturedOutput> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return new CapturedOutput(string.Empty, string.Empty, false, 0); }
    }

    private static string BuildCommandOutput(int exitCode, CapturedOutput stdout, CapturedOutput stderr)
    {
        var outText = FormatCapturedOutput(stdout, 30 * 1024);
        var errText = FormatCapturedOutput(stderr, 10 * 1024);
        if (stdout.Dropped) outText += "\n[标准输出超过 64KB，中间内容已丢弃]";
        if (stderr.Dropped) errText += "\n[标准错误超过 64KB，中间内容已丢弃]";
        var code = exitCode < 0 ? "aborted" : exitCode.ToString();
        return $"ExitCode: {code}\nSTDOUT:\n{outText}\nSTDERR:\n{errText}".Trim();
    }

    /// <summary>把“头部 + 尾部”的有界快照格式化成与 <see cref="TruncateOutput"/> 相同形状的显示文本。</summary>
    private static string FormatCapturedOutput(CapturedOutput captured, int maxChars)
    {
        // 未超出 head+tail 容量时，两段拼起来就是完整输出。
        if (captured.TotalChars <= captured.Head.Length + captured.Tail.Length)
            return TruncateOutput(captured.Head + captured.Tail, maxChars);

        var head = new StringBuilder();
        var used = 0;
        foreach (var line in captured.Head.Split('\n').Take(50))
        {
            if (used + line.Length + 1 > maxChars * 2 / 3) break;
            head.Append(line).Append('\n');
            used += line.Length + 1;
        }

        var tail = new StringBuilder();
        used = 0;
        foreach (var line in captured.Tail.Split('\n').TakeLast(100).Reverse())
        {
            if (used + line.Length + 1 > maxChars / 3) break;
            tail.Insert(0, line + "\n");
            used += line.Length + 1;
        }

        // 中部是否还删过环形缓冲之外的字符，无法得知行数；用字符数给出折叠量。
        var omitted = captured.TotalChars - captured.Head.Length - captured.Tail.Length;
        return head + $"\n... [中间内容已折叠截断（总输出 {captured.TotalChars} 字符，折叠 {omitted} 字符）] ...\n\n" + tail;
    }

    private static string TruncateOutput(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;

        // 不切分整串：逐行扫描，先收集头部，再从末尾反向收集尾部。
        var head = new StringBuilder();
        var used = 0;
        var lineCount = 0;
        var headDone = false;
        var pos = 0;
        // 与旧实现一致：只考虑前 50 行（含空行），超出字符预算即停止。
        while (pos <= text.Length)
        {
            var newline = text.IndexOf('\n', pos);
            var end = newline < 0 ? text.Length : newline;
            lineCount++;
            var lineLength = end - pos;
            if (!headDone)
            {
                if (lineCount > 50 || used + lineLength + 1 > maxChars * 2 / 3) headDone = true;
                else
                {
                    head.Append(text, pos, lineLength).Append('\n');
                    used += lineLength + 1;
                }
            }
            if (newline < 0) break;
            pos = newline + 1;
        }

        if (lineCount <= 150)
            return text[..SafeSliceLength(text, maxChars)] + $"\n... [已截断，总长度 {text.Length} 字符] ...";

        var tail = new StringBuilder();
        used = 0;
        // 与旧实现（Split('\n') 后 TakeLast(100)）一致：以换行结尾时末尾空行也算一行。
        // 从最后一行向前逐行扫描（不切分整串），先限定最后至多 100 行，再按字符预算保留。
        var lineStart = text.Length;
        if (lineStart > 0 && text[^1] != '\n')
        {
            var lastNewline = text.LastIndexOf('\n');
            lineStart = lastNewline < 0 ? 0 : lastNewline + 1;
        }
        var lineEnd = text.Length;
        for (var examined = 0; examined < 100; examined++)
        {
            var lineLength = lineEnd - lineStart;
            if (used + lineLength + 1 > maxChars / 3) break;
            tail.Insert(0, '\n');
            tail.Insert(0, text.AsSpan(lineStart, lineLength));
            used += lineLength + 1;
            if (lineStart == 0) break;
            var newline = lineStart - 1;
            lineEnd = newline;
            lineStart = newline == 0 ? 0 : text.LastIndexOf('\n', newline - 1) + 1;
        }

        var omitted = lineCount - 150;
        return head + $"\n... [中间 {omitted} 行已折叠截断（总输出 {text.Length} 字符）] ...\n\n" + tail;
    }

    /// <summary>固定容量字符环形缓冲：追加 O(1)，溢出时丢弃最旧字符，只保留最近 tailLimit 个字符。</summary>
    private sealed class CircularCharBuffer(int capacity)
    {
        private readonly char[] _buffer = new char[capacity];
        private int _start;
        private int _count;

        public void Append(ReadOnlySpan<char> source)
        {
            while (!source.IsEmpty)
            {
                // 保留最近 capacity 个字符：先丢弃放不下的最旧字符，再写入。
                var overflow = _count + source.Length - capacity;
                var drop = overflow > 0 ? Math.Min(overflow, _count) : 0;
                _start = (_start + drop) % capacity;
                _count -= drop;

                var take = Math.Min(source.Length, capacity - _count);
                var write = (_start + _count) % capacity;
                var first = Math.Min(take, capacity - write);
                source[..first].CopyTo(_buffer.AsSpan(write, first));
                if (take > first) source.Slice(first, take - first).CopyTo(_buffer);
                _count += take;
                source = source[take..];
            }
        }

        public override string ToString()
        {
            if (_count == 0) return string.Empty;
            var first = Math.Min(_count, capacity - _start);
            return first == _count
                ? new string(_buffer, _start, _count)
                : string.Concat(_buffer.AsSpan(_start, first), _buffer.AsSpan(0, _count - first));
        }
    }

    private static int SafeSliceLength(string text, int length)
    {
        if (length <= 0) return 0;
        if (length >= text.Length) return text.Length;
        // 不要劈开代理对。
        return char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
    }

    private PureToolResult ExecuteUpdatePlan(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (!doc.RootElement.TryGetProperty("steps", out var stepsElem) || stepsElem.ValueKind != JsonValueKind.Array)
                return new PureToolResult(call.Id, false, "缺少必需参数 'steps' 数组。");

            if (stepsElem.GetArrayLength() > 50)
                return new PureToolResult(call.Id, false, "计划步骤过多，最多允许 50 个。");

            var steps = new List<PlanStep>();
            var inProgressCount = 0;
            foreach (var step in stepsElem.EnumerateArray())
            {
                if (!step.TryGetProperty("title", out var titleElem) || titleElem.GetString() is not { Length: > 0 } title)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含非空 'title'。");
                if (title.Length > 200)
                    return new PureToolResult(call.Id, false, "步骤标题过长，最多 200 字符。");

                if (!step.TryGetProperty("status", out var statusElem) || statusElem.GetString() is not { } rawStatus)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含 'status'。");
                var status = rawStatus.ToLowerInvariant();

                if (status is not ("pending" or "in_progress" or "completed"))
                    return new PureToolResult(call.Id, false, $"无效的状态 '{status}'，仅支持 pending / in_progress / completed。");

                if (status == "in_progress") inProgressCount++;
                steps.Add(new PlanStep(title, status));
            }

            if (inProgressCount > 1)
                return new PureToolResult(call.Id, false, "同时最多只能有 1 个步骤处于 'in_progress' 状态。");

            string? notes = null;
            if (doc.RootElement.TryGetProperty("notes", out var notesElem) && notesElem.GetString() is { } n)
                notes = n;

            CurrentPlan = new AgentPlan(steps, notes);

            var sb = new StringBuilder();
            sb.AppendLine("[计划已更新]");
            for (var i = 0; i < steps.Count; i++)
            {
                var icon = steps[i].Status switch
                {
                    "completed" => "[x]",
                    "in_progress" => "[>]",
                    _ => "[ ]"
                };
                sb.AppendLine($"{icon} {i + 1}. {steps[i].Title} ({steps[i].Status})");
            }
            if (!string.IsNullOrEmpty(notes))
                sb.AppendLine($"备注: {notes}");

            return new PureToolResult(call.Id, true, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"更新计划失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 原生内置工具的完整 JSON Schema 契约列表。
    /// 结果在进程内只构建一次：每轮请求与模型客户端都会读取它，
    /// 重复分配既浪费 GC，也让同一会话的工具前缀无法保持引用稳定。
    /// </summary>
    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() => BuiltinDefinitions;

    private static readonly PureToolDefinition[] BuiltinDefinitions =
    [
        new("read_file",
            "已知路径直接读文本，改前先读。独立文件可同轮并行读取。按行分页（带行号）或在路径后选行（:N、:A-B、:A+C、:-N、:1-3,8），二选一。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "相对或绝对文件路径" },
                    "offset": { "type": "integer", "description": "起始行，1 起" },
                    "limit": { "type": "integer", "description": "分页行数，默认 2000，上限 5000" }
                },
                "required": ["path"]
            }
            """),
        new("write_file",
            "新建或整篇覆盖文件，自动建父目录。已有文件的局部修改用 edit_file。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "content": { "type": "string" }
                },
                "required": ["path", "content"]
            }
            """),
        new("edit_file",
            "精确替换，成功返回落盘 diff，适配 CRLF/LF。用 old_string/new_string 或批量 edits（二选一）。用相邻原文使锚点唯一，仅全部替换时用 replace_all。批量最多 20 条，均匹配原文件，不得重叠，失败不写盘。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string" },
                    "old_string": { "type": "string" },
                    "new_string": { "type": "string" },
                    "replace_all": { "type": "boolean" },
                    "edits": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "old_string": { "type": "string" },
                                "new_string": { "type": "string" },
                                "replace_all": { "type": "boolean" }
                            },
                            "required": ["old_string", "new_string"]
                        }
                    }
                },
                "required": ["path"]
            }
            """),
        new("list_dir",
            "列出目录直接子项，不递归。已知路径无需先列目录；按名找用 glob_files，按内容找用 grep_search。",
            """
            {
                "type": "object",
                "properties": {
                    "path": { "type": "string", "description": "目录，默认工作区根" }
                }
            }
            """),
        new("grep_search",
            "按正则搜索单文件或目录（遵守 .gitignore），返回文件、行号和上下文，页内按命中数排序。若有 next_cursor，用原查询参数及 cursor 续页（可续查同一文件），直到成功结果不再返回 next_cursor。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string" },
                    "path": { "type": "string", "description": "文件或目录，默认工作区根" },
                    "glob": { "type": "string", "description": "如 *.cs" },
                    "case_sensitive": { "type": "boolean", "description": "默认 false" },
                    "context_lines": { "type": "integer", "description": "前后各 0–20 行，默认 0" },
                    "max_matches": { "type": "integer", "description": "每页命中行数上限，默认 100；也可能因输出预算提前分页" },
                    "cursor": { "type": "string", "description": "上页返回的 next_cursor；保持搜索参数和文件不变" },
                    "offset": { "type": "integer", "description": "旧参数：跳过的命中文件数，默认 0。续页请用 cursor，非零 offset 不能与之同用" }
                },
                "required": ["pattern"]
            }
            """),
        new("glob_files",
            "递归按通配符找文件，遵守 .gitignore，返回相对路径。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": "string", "description": "如 **/*.cs" },
                    "path": { "type": "string", "description": "起始目录，默认工作区根" },
                    "max_results": { "type": "integer", "description": "默认 100" }
                },
                "required": ["pattern"]
            }
            """),
        new("run_command",
            "执行构建、测试等 shell 命令，返回退出码和输出头尾。超时终止进程树。读写优先用文件工具。",
            """
            {
                "type": "object",
                "properties": {
                    "command": { "type": "string" },
                    "cwd": { "type": "string", "description": "起始目录，相对路径按工作区解析；工作区外的目录需用户授权" },
                    "shell": { "type": "string", "enum": ["pwsh", "powershell", "cmd", "git-bash", "sh", "bash"], "description": "省略时用系统提示中的默认 shell；只在需要其他语法时指定" },
                    "timeout_seconds": { "type": "integer", "description": "1–3600，省略时用设置中的默认值" }
                },
                "required": ["command"]
            }
            """),
        new("update_plan",
            "更新多步任务计划；最多一项 in_progress，完成一步即更新。",
            """
            {
                "type": "object",
                "properties": {
                    "steps": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "title": { "type": "string" },
                                "status": { "type": "string", "enum": ["pending", "in_progress", "completed"] }
                            },
                            "required": ["title", "status"]
                        }
                    },
                    "notes": { "type": "string" }
                },
                "required": ["steps"]
            }
            """)
    ];
}
