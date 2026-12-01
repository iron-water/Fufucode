using Fufucode.Core.Backend;

namespace Fufucode.Core.Security;

/// <summary>
/// run_command 的起始目录。<see cref="Requested"/> 是 cwd 解析出的路径，也是交给进程的工作目录；
/// <see cref="Target"/> 是逐级解析符号链接/目录联接后的实际目录。两者都在工作区内才算工作区内，
/// 所以工作区里指向外部的链接按外部目录处理。
/// </summary>
public sealed record CommandDirectory(string Requested, string Target, bool InWorkspace);

/// <summary>
/// 一次需要用户授权的工作区外起始目录。审批入口展示实际目录、shell 与原始命令；
/// 用户选择本会话允许时调用 <see cref="RequestSessionGrant"/>，否则只批准这一次调用。
/// </summary>
public sealed class CommandDirectoryApproval(string requestedDirectory, string directory, string shell, string command)
{
    /// <summary>确认请求的应答值：批准这次调用，并允许本会话之后在该目录树内启动命令。</summary>
    public const string SessionResponse = "session";

    private volatile bool _sessionGrant;

    public string RequestedDirectory => requestedDirectory;
    /// <summary>实际目录；授权与启动前复核都按它判断。</summary>
    public string Directory => directory;
    public string Shell => shell;
    public string Command => command;
    public bool SessionGrantRequested => _sessionGrant;
    public void RequestSessionGrant() => _sessionGrant = true;
}

/// <summary>
/// 本会话允许启动命令的工作区外目录。授权只决定命令从哪里启动，不限制进程启动后能读写什么，
/// 不是文件系统沙箱。授权按实际目录树匹配：已授权目录里指向别处的链接不继承授权。
/// 授权只存在于内存，随会话对象结束。
/// </summary>
public sealed class CommandDirectoryGrants
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly object _gate = new();
    private readonly List<string> _roots = [];
    private readonly AsyncLocal<OnceApproval?> _once = new();

    private sealed record OnceApproval(string CallId, string Name, string Arguments, string Target);

    /// <summary>按工作区解析 cwd（相对路径以工作区为基准）。路径非法或链接无法解析时抛出。</summary>
    public static CommandDirectory Resolve(string workspaceRoot, string cwd)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var requested = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd, root));
        var target = Path.TrimEndingDirectorySeparator(SecurityPolicyEvaluator.RealPath(requested));
        var realRoot = Path.TrimEndingDirectorySeparator(SecurityPolicyEvaluator.RealPath(root));
        var inWorkspace = IsWithin(requested, root) && (IsWithin(target, root) || IsWithin(target, realRoot));
        return new(requested, target, inWorkspace);
    }

    /// <summary>实际目录 <paramref name="target"/> 是否在本会话授权过的目录树内。</summary>
    public bool Covers(string target)
    {
        target = Path.TrimEndingDirectorySeparator(target);
        lock (_gate) return _roots.Exists(root => IsWithin(target, root));
    }

    /// <summary>允许本会话之后在实际目录 <paramref name="target"/> 的目录树内启动命令。</summary>
    public void Grant(string target)
    {
        target = Path.TrimEndingDirectorySeparator(target);
        lock (_gate)
        {
            if (_roots.Exists(root => IsWithin(target, root))) return;
            _roots.RemoveAll(root => IsWithin(root, target));
            _roots.Add(target);
        }
    }

    /// <summary>
    /// 一次性批准：只在返回的作用域内、只对这次调用与审批时展示的实际目录有效，
    /// 同会话之后的调用（包括参数完全相同的重试）不会复用。
    /// </summary>
    public IDisposable ApproveOnce(PureToolCall call, string target)
    {
        var prior = _once.Value;
        _once.Value = new(call.Id, call.Name, call.ArgumentsJson, Path.TrimEndingDirectorySeparator(target));
        return new Scope(() => _once.Value = prior);
    }

    /// <summary>工作区内、在已授权目录树内，或这次调用被批准时的实际目录此刻仍未变化。</summary>
    public bool Permits(PureToolCall call, CommandDirectory directory) =>
        directory.InWorkspace || Covers(directory.Target) ||
        _once.Value is { } once && once.CallId == call.Id && once.Name == call.Name &&
        once.Arguments == call.ArgumentsJson && string.Equals(once.Target, directory.Target, PathComparison);

    /// <summary>
    /// run_command 启动前的复核：重新解析 cwd，工作区外的目录必须已授权到本会话或已绑定到这次调用。
    /// 没有授权表（受管工作树、子代理工作树、未接安全链的宿主）时工作区外一律拒绝。
    /// 返回交给进程的工作目录；拒绝时返回 null 与原因。
    /// </summary>
    public static string? AuthorizeStart(CommandDirectoryGrants? grants, PureToolCall call, string workspaceRoot,
        string cwd, out string error)
    {
        CommandDirectory directory;
        try { directory = Resolve(workspaceRoot, cwd); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = $"工作目录无法解析：'{cwd}'（{ex.Message}）";
            return null;
        }
        if (!Directory.Exists(directory.Requested))
        {
            error = $"工作目录不存在：'{cwd}'。";
            return null;
        }
        if (grants is null ? !directory.InWorkspace : !grants.Permits(call, directory))
        {
            error = $"访问被拒绝：工作目录 '{cwd}' 在工作区外，未获用户授权。";
            return null;
        }
        error = string.Empty;
        return directory.Requested;
    }

    private static bool IsWithin(string path, string root) =>
        path.Equals(root, PathComparison) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, PathComparison);

    private sealed class Scope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
