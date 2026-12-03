namespace Fufucode.Core.Backend;

internal static class WorkspaceCache
{
    internal static string Tree(WorkspacePool p, WorkspaceBase e) => Path.Combine(p.Bases, e.Key[..10], "tree");
    internal static IEnumerable<WorkspaceBase> Bases(WorkspacePool p) => Directory.EnumerateDirectories(p.Bases).Select(v => Path.Combine(v, "entry.json")).Where(File.Exists).Select(WorkspaceFiles.Read<WorkspaceBase>);
    internal static long Size(string root) => new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }).Sum(f => f.Length);
    internal static void CountClone(WorkspacePool p, WorkspaceBase e, bool overflow)
    {
        var meta = Path.Combine(p.Bases, e.Key[..10], "entry.json"); e = e with { Clones = overflow ? p.Options.RotationLimit : e.Clones + 1 }; WorkspaceFiles.Save(meta, e);
        if (e.Clones < p.Options.RotationLimit) return;
        Background(async () =>
        {
            using var lease = await p.Enter(default); if (!File.Exists(meta)) return; var current = WorkspaceFiles.Read<WorkspaceBase>(meta);
            if (current.Clones < p.Options.RotationLimit) return;
            var old = Tree(p, current); var s = p.Stage(); var fresh = Path.Combine(s, "fresh"); var replaced = Path.Combine(s, "old");
            try
            {
                WorkspaceFiles.Clone(old, fresh, old, old, 0, 0, default); WorkspaceFiles.Save(Path.Combine(s, "rotate.json"), e.Key[..10]); Directory.Move(old, replaced);
                try { Directory.Move(fresh, old); } catch { Directory.Move(replaced, old); throw; }
                WorkspaceFiles.Save(meta, current with { Clones = 0, Rotations = current.Rotations + 1 });
            }
            finally { if (Directory.Exists(old)) p.Retire(s, p.Staging); }
        });
    }
    internal static void Refill(WorkspacePool p, string key, int k) => Background(async () =>
    {
        using var lease = await p.Enter(default);
        var meta = Path.Combine(p.Bases, key[..10], "entry.json"); if (!File.Exists(meta)) return;
        for (int i = Directory.GetDirectories(p.Warm, key[..10] + "-*").Length; i < k; i++)
        {
            var e = WorkspaceFiles.Read<WorkspaceBase>(meta); var tree = Tree(p, e); var target = Path.Combine(p.Warm, key[..10] + "-" + WorkspaceFiles.Id()); var scratch = p.Stage();
            try { bool max = WorkspaceFiles.Clone(tree, scratch, tree, target, p.Support.ClusterBytes, p.Options.SmallFileBytes, default); Directory.Move(scratch, target); CountClone(p, e, max); } finally { p.Retire(scratch, p.Staging); }
        }
    });
    internal static void RebaseLinks(string root, string oldRoot, string newRoot)
    {
        foreach (var e in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (e.LinkTarget is { } dest)
            {
                if (!Path.IsPathFullyQualified(dest) || !WorkspaceFiles.Within(dest, oldRoot)) continue;
                WorkspaceFiles.Repoint(e, Path.GetFullPath(Path.GetRelativePath(oldRoot, dest), newRoot));
            }
            else if (e is DirectoryInfo d) RebaseLinks(d.FullName, oldRoot, newRoot);
        }
    }
    private static void Background(Func<Task> f) => _ = Task.Run(async () => { try { await f(); } catch (Exception e) { System.Diagnostics.Trace.TraceWarning("工作区维护：" + e.Message); } });
    private static string Pin(WorkspacePool p, string commit) => "refs/fumo/pins/" + commit + "/" + WorkspaceFiles.Hash(WorkspaceFiles.Key(p.Root));
    internal static async Task PinAsync(WorkspacePool p, string git, string repository, string commit, CancellationToken ct)
    {
        var common = await WorkspaceGit.Text(git, repository, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        using var lease = await WorkspaceFiles.LockAsync(Path.Combine(common, "fumo-base-refs.lock"), ct);
        await WorkspaceGit.Run(git, repository, ["update-ref", Pin(p, commit), commit], ct);
        await WorkspaceGit.Run(git, repository, ["update-ref", "refs/fumo/bases/" + commit, commit], ct);
    }
    internal static async Task UnpinIfUnused(WorkspacePool p, string git, string repository, string commit)
    {
        if (!Directory.Exists(git) || Bases(p).Any(e => WorkspaceFiles.Comparer.Equals(e.Git, git) && e.Commit == commit)) return;
        if (!Directory.Exists(repository)) repository = git;
        var common = await WorkspaceGit.Text(git, repository, ["rev-parse", "--path-format=absolute", "--git-common-dir"], default);
        using var lease = await WorkspaceFiles.LockAsync(Path.Combine(common, "fumo-base-refs.lock"), default);
        await WorkspaceGit.Run(git, repository, ["update-ref", "-d", Pin(p, commit)], default);
        if ((await WorkspaceGit.Text(git, repository, ["for-each-ref", "--count=1", "--format=%(objectname)", "refs/fumo/pins/" + commit + "/"], default)).Length == 0)
            await WorkspaceGit.Run(git, repository, ["update-ref", "-d", "refs/fumo/bases/" + commit], default);
    }
    internal static async Task Trim(WorkspacePool p, CancellationToken ct)
    {
        var records = Directory.GetFiles(p.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f))).Select(WorkspaceFiles.Read<WorkspaceRecord>).ToArray();
        var active = records.Select(r => r.Materialization.BaseKey).ToHashSet(); var bases = Bases(p).OrderBy(e => e.UsedUtc).ToList();
        var usedDependencies = records.SelectMany(r=>r.Dependencies).Select(d=>d.Hash[..10]).ToHashSet();
        var deps = Directory.GetDirectories(p.Dependencies).Where(d => File.Exists(Path.Combine(d, "entry.json"))).Select(d => new { Path = d, Stamp = File.GetLastWriteTimeUtc(Path.Combine(d, "entry.json")), Bytes = File.Exists(Path.Combine(d, "size")) ? long.Parse(File.ReadAllText(Path.Combine(d, "size"))) : SaveSize(d) }).OrderBy(d => d.Stamp).ToList();
        var db = deps.Sum(d => d.Bytes); var bb = bases.Sum(e => e.Bytes); long budget = p.BudgetBytes;
        foreach (var e in bases.Where(e => !active.Contains(e.Key)))
        {
            if (bb + db <= budget || bb < budget / 2) break; ct.ThrowIfCancellationRequested();
            foreach (var warm in Directory.EnumerateDirectories(p.Warm, e.Key[..10] + "-*")) Directory.Move(warm, Path.Combine(p.Staging, WorkspaceFiles.Id()));
            p.Retire(Path.Combine(p.Bases, e.Key[..10]), p.Bases); bb -= e.Bytes; await UnpinIfUnused(p, e.Git, e.Repository, e.Commit);
        }
        foreach (var d in deps.Where(d=>!usedDependencies.Contains(Path.GetFileName(d.Path)))) { if (bb + db <= budget) break; p.Retire(d.Path, p.Dependencies); db -= d.Bytes; }
        static long SaveSize(string d) { long size = Size(d); File.WriteAllText(Path.Combine(d, "size"), size.ToString()); return size; }
    }
}
