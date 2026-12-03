using System.Security.Cryptography;
using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>索引、引用和对象都在数据根。还原只处理影子 Git 已跟踪的路径，不使用 clean 或用户的索引。</summary>
public sealed class ShadowGitHistory : IWorkspaceHistory
{
    public string Root { get; }
    public string Repository { get; }
    public IWorkspaceHistory Forks { get; }
    public WorkspaceCaps Caps => WorkspaceCaps.Checkpoint | WorkspaceCaps.Restore;
    public const string RestoreNotice = "仅还原工作区文件；进程、数据库服务和外部服务状态不会还原。";
    public ShadowGitHistory(string root, string dataRoot)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("不能将用户 Git 元数据目录绑定为工作区。");
        var key = OperatingSystem.IsWindows() ? Root.ToUpperInvariant() : Root;
        Repository = Path.Combine(Path.GetFullPath(dataRoot), "workspace-history", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        var relative = Path.GetRelativePath(Root, Repository);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("影子历史数据根不能位于受跟踪的工作区内。");
        Forks = DevDriveHistory.Select(Root, Path.Combine(Path.GetFullPath(dataRoot), "workspace-views"), Repository);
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
        CheckLayout(ct);
        await Initialize(ct);
        try { await Git(ct, "add", "--all", "--", "."); }
        catch (IOException error) when (error.Message.Contains("does not have a commit checked out", StringComparison.OrdinalIgnoreCase))
        { throw new NotSupportedException("工作区含未提交的嵌套 Git 仓库，无法建立完整检查点。", error); }
        var staged = await Git(ct, "ls-files", "--stage", "-z");
        if (staged.Split('\0').Any(line => line.StartsWith("160000 ", StringComparison.Ordinal)))
            throw new NotSupportedException("工作区含嵌套 Git 仓库；不能建立或还原不完整的检查点。");
        var tree = await Git(ct, "write-tree");
        var head = await Git(ct, "for-each-ref", "--format=%(objectname)", "refs/heads/history");
        var before = head.Length == 0 ? null : head;
        string[] args = before is null ? [] : ["-p", before];
        var id = await Git(ct, ["commit-tree", tree, .. args, "-m", "FUMO checkpoint"]);
        await Git(ct, "update-ref", "refs/heads/history", id, before ?? new string('0', id.Length));
        return id;
    }
    // 在 git add 识别 gitlink 之前停下：只看目录项，不读取根或嵌套仓库的 .git 内容。
    private void CheckLayout(CancellationToken ct)
    {
        var todo = new Stack<string>(); todo.Push(Root);
        while (todo.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    if (directory != Root) throw new NotSupportedException("工作区含嵌套 Git 仓库，无法建立完整检查点：" + directory);
                    continue;
                }
                if (entry is not DirectoryInfo) continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new NotSupportedException("工作区含目录链接，不能保证只快照本工作区：" + entry.FullName);
                todo.Push(entry.FullName);
            }
        }
    }
    public async Task<string> CheckpointAsync(CancellationToken ct)
    { using var lease = await LockAsync(ct); return await Capture(ct); }

    /// <summary>给新分叉复制祖先对象；用户已有的目标目录必须与所选检查点完全一致。</summary>
    public async Task SeedForkAsync(ShadowGitHistory source, string checkpoint, CancellationToken ct)
    {
        WorkspaceGit.Oid(checkpoint);
        using var lease = await LockAsync(ct);
        await Initialize(ct);
        CheckLayout(ct);
        await Git(ct, "fetch", "--no-tags", "--no-write-fetch-head", source.Repository, checkpoint);
        await Git(ct, "add", "--all", "--", ".");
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
    public Task<IWorkspaceView> ForkAsync(string from, CancellationToken ct) => throw new NotSupportedException("请使用 worktree 分叉提供者。");
    public Task<GitCandidate> PublishAsync(IWorkspaceView view, CancellationToken ct) => throw new NotSupportedException();
}
