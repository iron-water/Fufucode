namespace FuFuCode.Core.Backend;

public sealed class GitWorktreeProvider : IWorkspaceForkProvider
{
    public string Name => "git";
    public async Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild b, CancellationToken ct)
    {
        await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository, ["worktree", "add", "--detach", "--", b.ViewRoot, b.Commit], ct, userConfig: true);
        var git = await WorkspaceGit.Text(null, b.ViewRoot, ["rev-parse", "--absolute-git-dir"], ct);
        await WorkspaceDependencies.Inject(b, b.ViewRoot, b.ViewRoot, ct); return new(WorkspaceFiles.Full(git));
    }
    public async Task RemoveAsync(WorkspacePool pool, WorkspaceRecord record, CancellationToken ct)
    {
        if (!Directory.Exists(record.Identity.ViewRoot)) return;
        await WorkspaceGit.Run(record.SourceGit, record.Repository, ["worktree", "remove", "--force", "--", record.Identity.ViewRoot], ct);
        if (Directory.Exists(record.Identity.ViewRoot)) pool.Retire(record.Identity.ViewRoot, pool.Views);
    }
}
