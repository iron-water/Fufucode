namespace Fufucode.Core.Backend;

public sealed partial class WorkspaceService
{
    public static void FinishLegacyChatMigration(string dataRoot)
    {
        var legacy = Path.Combine(WorkspaceFiles.Full(dataRoot), "workspace-views");
        if (!Directory.Exists(legacy)) return;
        WorkspaceFiles.NoLinks(legacy);
        var cache = Path.Combine(legacy, "bases");
        // Do not reclaim an unknown directory. Old baselines are detached repositories named after HEAD.
        if (Directory.EnumerateFileSystemEntries(legacy).Any(p => !WorkspaceFiles.Comparer.Equals(p, cache))) return;
        if (Directory.Exists(cache))
        {
            WorkspaceFiles.NoLinks(cache);
            var bases = Directory.GetFileSystemEntries(cache);
            foreach (var basis in bases)
            {
                var id = Path.GetFileName(basis);
                if (id.Length is not (40 or 64) || !id.All(char.IsAsciiHexDigit) || !Directory.Exists(basis)) return;
                var head = Path.Combine(basis, ".git", "HEAD");
                WorkspaceFiles.NoLinks(head);
                if (!File.Exists(head) || File.ReadAllText(head).Trim() != id) return;
            }
            foreach (var basis in bases) WorkspaceFiles.DeleteTree(basis);
            Directory.Delete(cache);
        }
        Directory.Delete(legacy);
    }
    // The original remains intact until the verified copy, shadow index, DB row and adoption marker are durable.
    // An interrupted transfer always retries the same destination; no persisted session log is rewritten.
    public async Task MigrateChatAsync(string oldView, string projectId, string sourceId, string sourcePath, Action<string> bind, CancellationToken ct)
    {
        var legacy = Path.Combine(Pool.DataRoot, "workspace-views"); oldView = WorkspaceFiles.Full(oldView);
        if (!WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(oldView), legacy) || !Guid.TryParseExact(Path.GetFileName(oldView), "N", out _)) throw new IOException("无法识别旧 Chat 视图：" + oldView);
        WorkspaceFiles.NoLinks(oldView); using var lease = await Pool.Enter(ct);
        var journal = Path.Combine(legacy, Path.GetFileName(oldView) + ".migration.json");
        var dest = File.Exists(journal) ? WorkspaceFiles.Read<string>(journal) : Path.Combine(Pool.Views, WorkspaceFiles.Id());
        WorkspaceFiles.Direct(dest, Pool.Views);
        if (!File.Exists(journal)) WorkspaceFiles.Save(journal, dest);
        if (!File.Exists(Metadata(dest)))
        {
            var git = Path.Combine(oldView, ".git"); bool linked = File.Exists(git); WorkspaceFiles.NoLinks(git);
            var common = WorkspaceFiles.Full(await WorkspaceGit.Text(null, oldView, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct));
            var privateGit = WorkspaceFiles.Full(await WorkspaceGit.Text(null, oldView, ["rev-parse", "--absolute-git-dir"], ct));
            var commit = WorkspaceGit.Oid(await WorkspaceGit.Text(null, oldView, ["rev-parse", "HEAD"], ct));
            var stage = Pool.Stage(); try
            {
                var payload = Path.Combine(stage, "tree");
                WorkspaceFiles.Clone(oldView, payload, Pool, ct, new(oldView, dest), physical: true);
                if (Directory.Exists(dest)) Pool.Retire(dest, Pool.Views);
                Directory.Move(payload, dest);
            }
            finally { Pool.Retire(stage, Pool.Staging); }
            var record = new WorkspaceRecord(new(sourcePath, sourceId, commit, null, dest), "chat", linked ? "git" : "refs", sourcePath, linked ? common : Path.Combine(sourcePath, ".git"), new(linked ? privateGit : Path.Combine(dest, ".git")), [], true);
            WorkspaceFiles.Save(Metadata(dest), record);
        }
        var r = Lookup(dest)!;
        if (r.Provider == "git") await WorkspaceGit.Run(r.SourceGit, sourcePath, ["worktree", "repair", dest], ct);
        var before = ShadowGitHistory.RepositoryPath(oldView, Pool.DataRoot); var after = ShadowGitHistory.RepositoryPath(dest, Pool.DataRoot);
        WorkspaceFiles.NoLinks(before); WorkspaceFiles.NoLinks(after);
        if (Directory.Exists(before)) Directory.Move(before, after);
        if (Directory.Exists(after))
        {
            await WorkspaceGit.Run(after, dest, ["config", "core.worktree", dest], ct);
            if (Directory.Exists(Path.Combine(after, "worktrees")))
            {
                await WorkspaceGit.Run(after, dest, ["worktree", "repair"], ct);
                foreach (var file in Directory.GetFiles(Pool.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f))))
                {
                    var child = WorkspaceFiles.Read<WorkspaceRecord>(file); if (child.Provider == "git" && WorkspaceFiles.Comparer.Equals(child.SourceGit, before))
                        WorkspaceFiles.Save(file, child with { SourceGit = after, Materialization = child.Materialization with { GitDirectory = Path.Combine(after, Path.GetRelativePath(before, child.Materialization.GitDirectory)) } });
                }
            }
        }
        bind(dest);
        if (Directory.Exists(oldView)) WorkspaceFiles.DeleteTree(oldView);
        File.Delete(journal);
    }
}
