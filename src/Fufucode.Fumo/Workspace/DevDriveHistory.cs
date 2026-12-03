using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Fufucode.Core.Backend;

internal sealed record WorkspaceBase(string Key, string Commit, string Git, string Repository, string Objects, string? DerivedFrom,
    string AutoCrlf, string Eol, string[] Dependencies, DateTimeOffset CreatedUtc, DateTimeOffset UsedUtc, long Bytes, int Clones = 0, double CloneSeconds = 0, int Rotations = 0);

public sealed class DevDriveHistory : IWorkspaceForkProvider
{
    public string Name => "refs";
    public async Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild b, CancellationToken ct)
    {
        if (!b.Pool.Support.Supported) throw new PlatformNotSupportedException(b.Pool.Support.Reason);
        // ReFS only runs on Windows, where a path cannot contain a newline. Ask Git once for both
        // paths; linked worktrees must still resolve to the common object store.
        var paths = (await WorkspaceGit.Text(b.GitDirectory, b.Request.Repository,
            ["rev-parse", "--path-format=absolute", "--git-common-dir", "--git-path", "objects"], ct)).Split('\n');
        if (paths.Length != 2) throw new InvalidDataException("Git 未返回来源仓库与对象目录。");
        var common = WorkspaceFiles.Full(paths[0].TrimEnd('\r'));
        var objects = WorkspaceFiles.Full(paths[1]);
        if (!Directory.Exists(objects)) throw new IOException("找不到来源对象库：" + objects);
        string crlf = "", eol = "";
        var config = await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository,
            ["config", "-z", "--get-regexp", @"^core\.(autocrlf|eol)$"], ct, userConfig: true, missingOk: true);
        foreach (var kv in Encoding.UTF8.GetString(config).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // --get-regexp returns config in precedence order, with LF between the key and its value.
            int sep = kv.IndexOf('\n');
            var keyName = sep < 0 ? kv : kv[..sep]; var value = sep < 0 ? "" : kv[(sep + 1)..];
            if (keyName == "core.autocrlf") crlf = value; else if (keyName == "core.eol") eol = value;
        }
        var hashes = b.Dependencies.Select(d => d.Hash).ToArray();
        var key = WorkspaceFiles.Hash(JsonSerializer.Serialize(new { git = WorkspaceFiles.Key(common), b.Commit, crlf, eol, hashes }));
        var item = Path.Combine(b.Pool.Bases, key[..10]); var meta = Path.Combine(item, "entry.json"); var tree = Path.Combine(item, "tree");
        WorkspaceBase entry;
        if (File.Exists(meta)) { entry = WorkspaceFiles.Read<WorkspaceBase>(meta); if (entry.Key != key) throw new IOException("基线短 ID 冲突。"); }
        else
        {
            var scratch = b.Pool.Stage(); var work = Path.Combine(scratch, "tree");
            WorkspaceFiles.Save(Path.Combine(scratch, "pin.json"), new PendingPin(common, b.Request.Repository, b.Commit));
            await WorkspaceCache.PinAsync(b.Pool, common, b.Request.Repository, b.Commit, ct);
            try
            {
                var relatives = WorkspaceCache.Bases(b.Pool).Where(e => WorkspaceFiles.Comparer.Equals(e.Git, common) && e.AutoCrlf == crlf && e.Eol == eol && e.Dependencies.SequenceEqual(hashes)).OrderByDescending(e => e.UsedUtc).ToArray();
                WorkspaceBase? parent = null;
                foreach (var e in relatives)
                {
                    if (!Directory.Exists(e.Objects)) continue; parent ??= e;
                    try { await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository, ["merge-base", "--is-ancestor", e.Commit, b.Commit], ct); parent = e; break; }
                    catch (WorkspaceGitException error) when (error.Code == 1) { /* Not an ancestor; keep the most recent reachable fallback. */ }
                }
                if (parent is null) { await Checkout(b, work, ct, objects, crlf, eol); await WorkspaceDependencies.Inject(b, work, tree, ct); }
                else
                {
                    var basis = WorkspaceCache.Tree(b.Pool, parent);
                    bool saturated = WorkspaceFiles.Clone(basis, work, basis, tree, b.Pool.Support.ClusterBytes, b.Pool.Options.SmallFileBytes, ct);
                    await WorkspaceGit.Run(Path.Combine(work, ".git"), work, ["checkout", "--detach", b.Commit], ct);
                    WorkspaceCache.CountClone(b.Pool, parent, saturated);
                }
                entry = new(key, b.Commit, common, b.Request.Repository, objects, parent?.Commit, crlf, eol, hashes, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, WorkspaceCache.Size(work));
                WorkspaceFiles.Save(Path.Combine(scratch, "entry.json"), entry); Directory.Move(scratch, item);
            }
            catch { await WorkspaceCache.UnpinIfUnused(b.Pool, common, b.Request.Repository, b.Commit); throw; }
            finally { b.Pool.Retire(scratch, b.Pool.Staging); }
        }
        var alt = Path.Combine(tree, ".git", "objects", "info", "alternates");
        if (!WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Full(File.ReadAllText(alt).TrimEnd('\n', '\r')), objects))
            File.WriteAllText(alt, objects.Replace('\\', '/') + "\n");
        var start = Stopwatch.GetTimestamp();
        var warm = Directory.EnumerateDirectories(b.Pool.Warm, key[..10] + "-*").FirstOrDefault();
        bool overflow = false;
        if (warm is null) overflow = WorkspaceFiles.Clone(tree, b.ViewRoot, tree, b.ViewRoot, b.Pool.Support.ClusterBytes, b.Pool.Options.SmallFileBytes, ct);
        else { Directory.Move(warm, b.ViewRoot); WorkspaceCache.RebaseLinks(b.ViewRoot, warm, b.ViewRoot); }
        entry = entry with { UsedUtc = DateTimeOffset.UtcNow, CloneSeconds = warm is null ? Stopwatch.GetElapsedTime(start).TotalSeconds : entry.CloneSeconds };
        WorkspaceCache.CountClone(b.Pool, entry, overflow);
        int k = Math.Min(b.Pool.Options.WarmCount, b.Request.Concurrency);
        if (k > 0 && entry.Clones > 0 && entry.CloneSeconds > 3) WorkspaceCache.Refill(b.Pool, key, k);
        return new(Path.Combine(b.ViewRoot, ".git"), key);
    }
    internal static async Task Checkout(WorkspaceBuild b, string work, CancellationToken ct, string? objects = null, string? crlf = null, string? eol = null)
    {
        Directory.CreateDirectory(work); var git = Path.Combine(work, ".git");
        await WorkspaceGit.Run(git, work, ["init", "--template=", "--object-format=" + (b.Commit.Length == 64 ? "sha256" : "sha1")], ct);
        objects ??= await WorkspaceGit.Text(b.GitDirectory, b.Request.Repository, ["rev-parse", "--path-format=absolute", "--git-path", "objects"], ct);
        await File.WriteAllTextAsync(Path.Combine(git, "objects", "info", "alternates"), WorkspaceFiles.Full(objects).Replace('\\', '/') + "\n", ct);
        foreach (var (name, value) in new[] { ("core.autocrlf", crlf), ("core.eol", eol) })
        { var v = value ?? Encoding.UTF8.GetString(await WorkspaceGit.Run(b.GitDirectory, b.Request.Repository, ["config", "--get", name], ct, userConfig: true, missingOk: true)).Trim(); if (v.Length != 0) await WorkspaceGit.Run(git, work, ["config", name, v], ct); }
        await WorkspaceGit.Run(git, work, ["config", "core.longpaths", "true"], ct);
        var attrs = await WorkspaceGit.Text(b.GitDirectory, b.Request.Repository, ["rev-parse", "--path-format=absolute", "--git-path", "info/attributes"], ct);
        if (File.Exists(attrs)) { Directory.CreateDirectory(Path.Combine(git, "info")); File.Copy(attrs, Path.Combine(git, "info", "attributes")); }
        await WorkspaceGit.Run(git, work, ["checkout", "--detach", b.Commit], ct);
    }
    public Task RemoveAsync(WorkspacePool pool, WorkspaceRecord r, CancellationToken ct) { pool.Retire(r.Identity.ViewRoot, pool.Views); return Task.CompletedTask; }
}
internal sealed record PendingPin(string Git, string Repository, string Commit);
