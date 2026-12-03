using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>分叉只产出独立 worktree 与二进制补丁；绝不合并、切换或提交用户分支。</summary>
public sealed class GitWorktreeProvider(string repository, string viewsDirectory, string? gitDirectory = null) : IWorkspaceHistory
{
    public WorkspaceCaps Caps => WorkspaceCaps.Fork | WorkspaceCaps.Publish;
    private readonly string _git = gitDirectory ?? Path.Combine(repository, ".git");
    public async Task<IWorkspaceView> ForkAsync(string from, CancellationToken ct)
    {
        var commit = await WorkspaceGit.Text(_git, repository, ["rev-parse", "--verify", "--end-of-options", (from == "HEAD" ? from : WorkspaceGit.Oid(from)) + "^{commit}"], ct);
        var root = Directory.CreateDirectory(Path.GetFullPath(viewsDirectory)).FullName;
        var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
        await WorkspaceGit.Run(_git, repository, ["worktree", "add", "--detach", path, WorkspaceGit.Oid(commit)], ct);
        return new View(this, path, commit);
    }
    public async Task<GitCandidate> PublishAsync(IWorkspaceView view, CancellationToken ct)
    {
        if (view is not View v || v.Owner != this) throw new ArgumentException("工作区视图不属于此提供者。");
        // 只使用我们自己创建的 worktree 的管理目录，不信任视图里可修改的 .git 指针。
        var common = await WorkspaceGit.Text(_git, repository, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        var privateGit = Path.Combine(common, "worktrees", Path.GetFileName(v.Root));
        await WorkspaceGit.Run(privateGit, v.Root, ["add", "--all", "--", "."], ct);
        var patch = await WorkspaceGit.Run(privateGit, v.Root, ["diff", "--cached", "--binary", "--no-ext-diff", "--no-textconv", v.BaseCommit, "--"], ct);
        var names = await WorkspaceGit.Run(privateGit, v.Root, ["diff", "--cached", "--name-only", "-z", v.BaseCommit, "--"], ct);
        return new(v.BaseCommit, patch, Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries));
    }
    private sealed class View(GitWorktreeProvider owner, string path, string commit) : IWorkspaceView
    {
        internal GitWorktreeProvider Owner => owner;
        public string Root => path;
        public string BaseCommit => commit;
        public async ValueTask DisposeAsync() => await owner.RemoveAsync(path);
    }
    private async Task RemoveAsync(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) != Path.GetFullPath(viewsDirectory) || !Guid.TryParseExact(Path.GetFileName(path), "N", out _))
            throw new IOException("拒绝移除非托管 worktree。");
        await WorkspaceGit.Run(_git, repository, ["worktree", "remove", "--force", path], CancellationToken.None);
    }
    public Task<string> CheckpointAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task RestoreAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> DiffAsync(string from, string to, CancellationToken ct) => throw new NotSupportedException();
}
