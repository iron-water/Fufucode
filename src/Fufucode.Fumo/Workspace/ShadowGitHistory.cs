using System.Security.Cryptography;
using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>索引、引用和对象都在数据根。还原只处理影子 Git 已跟踪的路径，不使用 clean 或用户的索引。</summary>
public sealed class ShadowGitHistory : IWorkspaceHistory
{
    public string Root { get; }
    public string Repository { get; }
    public WorkspaceService Workspaces { get; }
    private readonly HashSet<string> shared;
    private readonly string[] addPaths;
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore;
    public const string RestoreNotice = "仅还原工作区文件；进程、数据库服务和外部服务状态不会还原。";
    public static string RepositoryPath(string root, string dataRoot) => Path.Combine(Path.GetFullPath(dataRoot), "workspace-history", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WorkspaceFiles.Key(root)))));
    public ShadowGitHistory(string root, string dataRoot, WorkspaceService? workspaces = null)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("不能将用户 Git 元数据目录绑定为工作区。");
        Repository = RepositoryPath(Root, dataRoot);
        var relative = Path.GetRelativePath(Root, Repository);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("影子历史数据根不能位于受跟踪的工作区内。");
        Workspaces = workspaces ?? new(dataRoot);
        shared = new(Workspaces.Lookup(Root)?.Dependencies.SelectMany(d => d.Share) ?? WorkspaceConfiguration.Load(Root).Dependencies?.SelectMany(d => d.Share) ?? [], WorkspaceFiles.Comparer);
        addPaths = WorkspaceDependencies.Pathspec(shared);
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
        await ShadowLayout.Check(Repository, Root, shared, ct);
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
        await ShadowLayout.Check(Repository, Root, shared, ct);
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
