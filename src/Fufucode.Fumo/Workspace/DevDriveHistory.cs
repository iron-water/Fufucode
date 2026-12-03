using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>不可变 Git 基线只签出一次，同一检查点的后续分叉在同卷复制区块；发布始终产生标准 Git 二进制补丁。</summary>
public sealed class DevDriveHistory(string repository, string viewsDirectory, string? gitDirectory = null) : IWorkspaceHistory
{
    private readonly string _git = gitDirectory ?? Path.Combine(repository, ".git");
    public WorkspaceCaps Caps => DevDriveBlocks.Probe(viewsDirectory).Supported ? WorkspaceCaps.Fork | WorkspaceCaps.Publish : 0;
    public static IWorkspaceHistory Select(string repo, string views, string? git = null) =>
        DevDriveBlocks.Probe(Path.GetDirectoryName(Path.GetFullPath(views))!).Supported ? new DevDriveHistory(repo, views, git) : new GitWorktreeProvider(repo, views, git);

    public async Task<IWorkspaceView> ForkAsync(string from, CancellationToken ct)
    {
        var support = DevDriveBlocks.Probe(Path.GetDirectoryName(Path.GetFullPath(viewsDirectory))!);
        if (!support.Supported) throw new PlatformNotSupportedException(support.Reason);
        var id = await WorkspaceGit.Text(_git, repository, ["rev-parse", "--verify", "--end-of-options", (from == "HEAD" ? from : WorkspaceGit.Oid(from)) + "^{commit}"], ct);
        WorkspaceGit.Oid(id);
        var pool = Directory.CreateDirectory(Path.GetFullPath(viewsDirectory)).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(pool, "bases")).FullName;
        string basis = Path.Combine(cache, id);
        if (!Directory.Exists(basis))
        {
            var temp = Path.Combine(cache, Guid.NewGuid().ToString("N"));
            try
            {
                await Materialize(temp, id, ct);
                try { Directory.Move(temp, basis); } catch (IOException) when (Directory.Exists(basis)) { /* 同一检查点已由另一进程发布。 */ }
            }
            finally { Release(cache, temp); }
        }
        var target = Path.Combine(pool, Guid.NewGuid().ToString("N"));
        try
        {
            Clone(basis, target, support.ClusterBytes, ct);
            return new View(this, target, id);
        }
        catch { Release(pool, target); throw; }
    }
    private async Task Materialize(string temp, string id, CancellationToken ct)
    {
        Directory.CreateDirectory(temp); var local = Path.Combine(temp, ".git");
        await WorkspaceGit.Run(local, temp, ["init", "--template="], ct);
        await WorkspaceGit.Run(local, temp, ["config", "core.autocrlf", "false"], ct);
        await WorkspaceGit.Run(local, temp, ["fetch", "--no-tags", "--no-write-fetch-head", _git, id], ct);
        await WorkspaceGit.Run(local, temp, ["checkout", "--detach", id], ct);
    }
    private static void Clone(string source, string target, uint cluster, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new NotSupportedException("不克隆链接或重解析点：" + entry.FullName);
            var dest = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo) Clone(entry.FullName, dest, cluster, ct); else DevDriveBlocks.Copy(entry.FullName, dest, cluster, ct);
        }
    }
    public async Task<GitCandidate> PublishAsync(IWorkspaceView view, CancellationToken ct)
    {
        if (view is not View v || v.Provider != this) throw new ArgumentException("视图归属不匹配。");
        var local = Path.Combine(v.Root, ".git"); if (!Directory.Exists(local) || new DirectoryInfo(local).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("候选仓库结构已变化。");
        await WorkspaceGit.Run(local, v.Root, ["add", "--all", "--", "."], ct);
        var patch = await WorkspaceGit.Run(local, v.Root, ["diff", "--cached", "--binary", "--no-ext-diff", "--no-textconv", v.BaseCommit, "--"], ct);
        var names = await WorkspaceGit.Run(local, v.Root, ["diff", "--cached", "--name-only", "-z", v.BaseCommit, "--"], ct);
        return new(v.BaseCommit, patch, Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries));
    }
    private sealed class View(DevDriveHistory provider, string path, string id) : IWorkspaceView
    { internal DevDriveHistory Provider => provider; public string Root => path; public string BaseCommit => id;
        public ValueTask DisposeAsync() { provider.Close(path); return ValueTask.CompletedTask; } }
    private void Close(string path) => Release(Path.GetFullPath(viewsDirectory), path);
    private static void Release(string parent, string path)
    {
        if (!Directory.Exists(path)) return;
        if (!Guid.TryParseExact(Path.GetFileName(path), "N", out _) || Path.GetDirectoryName(Path.GetFullPath(path)) != parent ||
            new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("拒绝清理非托管视图。");
        foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (f.Attributes.HasFlag(FileAttributes.ReadOnly)) f.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(path, true);
    }
    public Task<string> CheckpointAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task RestoreAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> DiffAsync(string from, string to, CancellationToken ct) => throw new NotSupportedException();
}
