using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;

namespace Fufucode.App.Integration;

/// <summary>A repair ticket has its own reusable view. Neither model commands nor the write sandbox are rooted in the integration journal directory.</summary>
internal static class GraphWorkspaceRepair
{
    private static async Task<string> Snapshot(string work, string directory, CancellationToken ct)
    {
        Directory.CreateDirectory(directory); var index = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".index");
        try
        {
            await ManagedDevelopmentWorkspace.Git(work, ["read-tree", "HEAD"], ct, index);
            await ManagedDevelopmentWorkspace.Git(work, [..await ManagedGitIntegration.ValidationGitOptions(work,ct),"add", "-A", "--", "."], ct, index);
            return (await ManagedDevelopmentWorkspace.Git(work, ["write-tree"], ct, index)).Text.Trim();
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
    }
    internal static async Task<string> Basis(AppDataLayout layout, GraphIntegrationRepairBinding repair, CancellationToken ct)
    {
        var tree = await Snapshot(repair.WorktreePath, Path.Combine(layout.Root, "auto-dev", "repair-indexes"), ct);
        var sha = (await ManagedDevelopmentWorkspace.Git(repair.WorktreePath, ["-c", "user.name=FUMO", "-c", "user.email=fumo@localhost", "commit-tree", tree, "-p", "HEAD", "-m", "FUMO integration repair snapshot"], ct)).Text.Trim();
        return sha;
    }
    internal static async Task Finish(AppDataLayout layout, GraphIntegrationRepairBinding repair, WorkspaceView view, Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized()) throw new UnauthorizedAccessException();
        var tx = await ManagedGitIntegration.LoadAsync(repair.JournalPath, ct);
        if (tx.CandidateCommit != repair.CandidateCommit || tx.WorktreePath != repair.WorktreePath || tx.Status is not (ManagedIntegrationStatus.Conflict or ManagedIntegrationStatus.Interrupted or ManagedIntegrationStatus.Prepared)) throw new InvalidDataException("修复事务绑定已变化。");
        var dir = Path.Combine(layout.Root, "auto-dev", "repair-indexes");
        var before = (await ManagedDevelopmentWorkspace.Git(tx.RepositoryPath, ["rev-parse", view.BaseCommit + "^{tree}"], ct)).Text.Trim();
        if (await Snapshot(tx.WorktreePath, dir, ct) != before) throw new IOException("集成树在修复期间发生变化，未覆盖。");
        var correction = await view.PublishAsync(ct); var version = await WorkspaceCandidate.CreateAsync(tx.RepositoryPath, correction, dir, ct);
        // Never finalize conflict markers or an empty, still-unresolved conflict.
        await ManagedDevelopmentWorkspace.Git(tx.RepositoryPath, ["diff", "--check", tx.BaseCommit, version.Commit, "--"], ct);
        if (!authorized()) throw new UnauthorizedAccessException();
        await ManagedDevelopmentWorkspace.Git(tx.WorktreePath, ["restore", "--source=" + version.Commit, "--staged", "--worktree", "--", "."], ct);
        await ManagedDevelopmentWorkspace.Git(tx.WorktreePath, ["-c", "user.name=FUMO", "-c", "user.email=fumo@localhost", "-c", "core.hooksPath=", "-c", "commit.gpgSign=false", "commit", "--allow-empty", "-m", "FUMO integrated repair"], ct);
        await ManagedGitIntegration.RefreshPreparedAsync(tx, ct);
    }
}
