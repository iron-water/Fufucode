using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>索引、引用和对象都在数据根。还原只处理影子 Git 已跟踪的路径，不使用 clean 或用户的索引。</summary>
public sealed class ShadowGitHistory : IWorkspaceHistory
{
    public string Root { get; }
    public string Repository { get; }
    public WorkspaceService Workspaces { get; }
    public ShadowCheckpointLimits Limits { get; }
    private readonly HashSet<string> shared;
    private readonly string[] addPaths;
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore;
    public const string RestoreNotice = "仅还原工作区文件；进程、数据库服务和外部服务状态不会还原。";
    public static string RepositoryPath(string root, string dataRoot) => Path.Combine(Path.GetFullPath(dataRoot), "workspace-history", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WorkspaceFiles.Key(root)))));

    /// <summary>
    /// 按优先级（宿主启动参数 > 项目 .fumo/workspace.json > 全局 FumoSettings）解析影子 Git 检查点策略并尝试创建历史存储。
    /// 关闭或目录/配置不满足条件时返回 false 与明确原因，不抛异常中断会话。
    /// </summary>
    public static bool TryCreateConfigured(string workspaceRoot, string projectRoot, string dataRoot,
        string? globalMode, string? hostOverrideMode,
        out ShadowGitHistory? history, out string? unavailableReason,
        WorkspaceService? workspaces = null)
    {
        history = null;
        string? normalizedHost = null;
        if (!string.IsNullOrWhiteSpace(hostOverrideMode))
        {
            try { normalizedHost = FumoSettings.NormalizeCheckpointsMode(hostOverrideMode); }
            catch (ArgumentException ex) { unavailableReason = ex.Message; return false; }
        }
        if (normalizedHost == FumoSettings.CheckpointsOff)
        {
            unavailableReason = "影子 Git 检查点已关闭（由启动参数禁用）。";
            return false;
        }

        WorkspaceConfiguration projectConfig;
        try
        {
            projectConfig = LoadProjectConfiguration(workspaceRoot, projectRoot);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            unavailableReason = ".fumo/workspace.json 配置无效：" + ex.Message;
            return false;
        }

        string effectiveMode;
        string disabledSource;
        if (normalizedHost is not null)
        {
            effectiveMode = normalizedHost;
            disabledSource = "由启动参数禁用";
        }
        else if (!string.IsNullOrWhiteSpace(projectConfig.Checkpoints))
        {
            effectiveMode = projectConfig.Checkpoints;
            disabledSource = "由项目 .fumo/workspace.json 禁用";
        }
        else
        {
            try { effectiveMode = FumoSettings.NormalizeCheckpointsMode(globalMode); }
            catch (ArgumentException ex) { unavailableReason = ex.Message; return false; }
            disabledSource = "由全局设置禁用";
        }

        if (effectiveMode == FumoSettings.CheckpointsOff)
        {
            unavailableReason = $"影子 Git 检查点已关闭（{disabledSource}）。";
            return false;
        }

        var defaultLimits = effectiveMode == FumoSettings.CheckpointsOn
            ? ShadowCheckpointLimits.Unlimited
            : ShadowCheckpointLimits.DefaultFor(workspaceRoot);
        var limits = new ShadowCheckpointLimits(
            projectConfig.CheckpointMaxFiles ?? defaultLimits.MaxFiles,
            projectConfig.CheckpointMaxTotalBytes ?? defaultLimits.MaxTotalBytes);
        return TryCreate(workspaceRoot, dataRoot, out history, out unavailableReason, workspaces, limits);
    }

    private static WorkspaceConfiguration LoadProjectConfiguration(string workspaceRoot, string projectRoot)
    {
        var workspaceConfigFile = Path.Combine(workspaceRoot, ".fumo", "workspace.json");
        if (File.Exists(workspaceConfigFile))
            return WorkspaceConfiguration.Load(workspaceRoot);
        if (!string.IsNullOrWhiteSpace(projectRoot) &&
            !WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(workspaceRoot), WorkspaceFiles.Full(projectRoot)))
        {
            var projectConfigFile = Path.Combine(projectRoot, ".fumo", "workspace.json");
            if (File.Exists(projectConfigFile))
                return WorkspaceConfiguration.Load(projectRoot);
        }
        return new WorkspaceConfiguration();
    }

    /// <summary>校验目录是否允许启用影子 Git 检查点；允许时返回 null，否则返回明确原因。</summary>
    public static string? DiagnoseRoot(string root, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(root)) return "工作区目录为空。";
        var fullRoot = WorkspaceFiles.Full(root);
        if (fullRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase))
            return "不能将用户 Git 元数据目录绑定为工作区。";
        var pathRoot = Path.GetPathRoot(fullRoot);
        if (!string.IsNullOrEmpty(pathRoot) &&
            WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(pathRoot)))
            return "盘根或文件系统根目录不支持影子检查点。";
        var repo = RepositoryPath(fullRoot, dataRoot);
        if (WorkspaceFiles.Within(repo, fullRoot))
            return "影子历史数据根不能位于受跟踪的工作区内。";
        if (IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.UserProfile))
            return "用户主目录不支持影子检查点。";
        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp) && WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(temp)))
            return "系统临时目录不支持影子检查点。";
        if (IsSystemDirectory(fullRoot))
            return "系统目录不支持影子检查点。";
        return null;
    }

    public static bool TryCreate(string root, string dataRoot, out ShadowGitHistory? history, out string? unavailableReason,
        WorkspaceService? workspaces = null, ShadowCheckpointLimits? limits = null)
    {
        try
        {
            if (DiagnoseRoot(root, dataRoot) is { } issue)
            {
                history = null;
                unavailableReason = issue;
                return false;
            }
            history = new ShadowGitHistory(root, dataRoot, workspaces, limits);
            unavailableReason = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException or NotSupportedException)
        {
            history = null;
            unavailableReason = ex.Message;
            return false;
        }
    }

    public ShadowGitHistory(string root, string dataRoot, WorkspaceService? workspaces = null, ShadowCheckpointLimits? limits = null)
    {
        Root = WorkspaceFiles.Full(root);
        if (DiagnoseRoot(Root, dataRoot) is { } issue)
            throw new ArgumentException(issue);
        Repository = RepositoryPath(Root, dataRoot);
        Workspaces = workspaces ?? new(dataRoot);
        Limits = limits ?? ShadowCheckpointLimits.DefaultFor(Root);
        Limits.Validate();
        shared = new(Workspaces.Lookup(Root)?.Dependencies.SelectMany(d => d.Share) ?? WorkspaceConfiguration.Load(Root).Dependencies?.SelectMany(d => d.Share) ?? [], WorkspaceFiles.Comparer);
        addPaths = WorkspaceDependencies.Pathspec(shared);
    }

    private static bool IsExactSpecialDirectory(string fullRoot, Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder);
        return !string.IsNullOrWhiteSpace(path) && WorkspaceFiles.Comparer.Equals(fullRoot, WorkspaceFiles.Full(path));
    }

    private static bool IsSystemDirectory(string fullRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windows) && WorkspaceFiles.Within(fullRoot, WorkspaceFiles.Full(windows)))
                return true;
            return IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.ProgramFiles) ||
                   IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.ProgramFilesX86) ||
                   IsExactSpecialDirectory(fullRoot, Environment.SpecialFolder.CommonApplicationData);
        }
        return fullRoot is "/etc" or "/usr" or "/var" or "/proc" or "/sys" or "/dev" or "/bin" or "/sbin" or "/lib" or "/boot";
    }
    private Task<string> Git(CancellationToken ct, params string[] args) => WorkspaceGit.Text(Repository, Root, args, ct);

    // 跨 App/FUI 进程串行使用共享的影子索引。锁文件不删除，文件句柄才表示所有权。
    private async Task<FileStream> LockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Repository);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(Path.Combine(Repository, "fumo.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 or 11) { await Task.Delay(30, ct); }
        }
    }
    private async Task Initialize(CancellationToken ct)
    {
        if (File.Exists(Path.Combine(Repository, "fumo-ready"))) return;
        await Git(ct, "init", "--template=", "--initial-branch=history");
        await Git(ct, "config", "core.bare", "false");
        await Git(ct, "config", "core.worktree", Root);
        await Git(ct, "config", "core.autocrlf", "false");
        var info = Directory.CreateDirectory(Path.Combine(Repository, "info")).FullName;
        await File.WriteAllTextAsync(Path.Combine(info, "attributes"), "* -text -filter -ident !eol !working-tree-encoding\n", ct);
        await File.WriteAllTextAsync(Path.Combine(Repository, "fumo-ready"), "1", ct);
    }
    private async Task<string> Capture(CancellationToken ct)
    {
        await Initialize(ct);
        await ShadowLayout.Check(Repository, Root, shared, Limits, ct);
        try { await Git(ct, ["add", "--all", "--", .. addPaths]); }
        catch (IOException error) when (error.Message.Contains("does not have a commit checked out", StringComparison.OrdinalIgnoreCase))
        { throw new NotSupportedException("工作区含未提交的嵌套 Git 仓库，无法建立完整检查点。", error); }
        // Only modes are needed to reject gitlinks. Don't copy and split every filename and OID in the index.
        var modes = await WorkspaceGit.Run(Repository, Root, ["ls-files", "--format=%(objectmode)"], ct);
        if (modes.AsSpan().IndexOf("160000"u8) >= 0) throw new NotSupportedException("工作区含嵌套 Git 仓库；不能建立或还原不完整的检查点。");

        // Our private HEAD is never detached. Have Git write the tree, parent and atomic ref update
        // in one process. Even two identical trees still produce distinct checkpoints in the event log.
        if ((await File.ReadAllTextAsync(Path.Combine(Repository, "HEAD"), ct)).TrimEnd('\r', '\n') != "ref: refs/heads/history")
            throw new IOException("影子仓库 HEAD 未指向历史分支。");
        await Git(ct, "commit", "--quiet", "--allow-empty", "--no-status", "--no-gpg-sign", "-m", "FUMO checkpoint");
        return WorkspaceGit.Oid(await Git(ct, "rev-parse", "--verify", "refs/heads/history^{commit}"));
    }
    public async Task<string> CheckpointAsync(CancellationToken ct)
    { using var lease = await LockAsync(ct); return await Capture(ct); }

    /// <summary>给新分叉复制祖先对象；用户已有的目标目录必须与所选检查点完全一致。</summary>
    public async Task SeedForkAsync(ShadowGitHistory source, string checkpoint, CancellationToken ct)
    {
        WorkspaceGit.Oid(checkpoint);
        using var lease = await LockAsync(ct);
        await Initialize(ct);
        await ShadowLayout.Check(Repository, Root, shared, Limits, ct);
        // Even a local fetch starts upload-pack with a separate configuration. Its object paths
        // include the absolute private data root, not just the short view path on the Dev Drive.
        await Git(ct, "fetch", "--upload-pack=git -c core.longpaths=true upload-pack", "--no-tags", "--no-write-fetch-head", source.Repository, checkpoint);
        await Git(ct, ["add", "--all", "--", .. addPaths]);
        if (await Git(ct, "write-tree") != await Git(ct, "rev-parse", checkpoint + "^{tree}"))
            throw new IOException("目标工作区与分叉检查点不一致；没有覆盖目标文件。");
        var current = await Git(ct, "for-each-ref", "--format=%(objectname)", "refs/heads/history");
        if (current.Length == 0) await Git(ct, "update-ref", "refs/heads/history", checkpoint);
        else
        {
            var merged = await Git(ct, "commit-tree", await Git(ct, "write-tree"), "-p", current, "-p", checkpoint, "-m", "FUMO fork");
            await Git(ct, "update-ref", "refs/heads/history", merged, current);
        }
    }
    public async Task RestoreAsync(string id, CancellationToken ct)
    {
        WorkspaceGit.Oid(id);
        using var lease = await LockAsync(ct);
        var before = await Capture(ct);
        await Git(ct, "merge-base", "--is-ancestor", id, before);
        // 双树合并会拒绝覆盖未跟踪的冲突文件；不删忽略项、嵌套仓库或用户 .git。
        await Git(ct, "read-tree", "-m", "-u", before, id);
    }
    public Task<string> DiffAsync(string from, string to, CancellationToken ct) =>
        Git(ct, "diff", "--no-ext-diff", "--no-textconv", WorkspaceGit.Oid(from), WorkspaceGit.Oid(to), "--");
}
