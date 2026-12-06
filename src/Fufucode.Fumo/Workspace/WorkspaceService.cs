using System.Text;
using Fufucode.Core.Services;

namespace Fufucode.Core.Backend;

public sealed record WorkspaceIdentity(string ProjectPath, string? ProjectId, string? BaseCommit, string? TaskId, string ViewRoot);
public sealed record WorkspaceRequest(string Repository, string ProjectPath, string? ProjectId = null, string? TaskId = null,
    string Host = "chat", string? GitDirectory = null, Func<bool>? Trusted = null, int Concurrency = 1);
public sealed record WorkspaceBuild(WorkspacePool Pool, WorkspaceRequest Request, string GitDirectory, string Commit, string ViewRoot,
    WorkspaceConfiguration Configuration, WorkspaceDependencyKey[] Dependencies);
public sealed record WorkspaceMaterialization(string GitDirectory, string? BaseKey = null);
public interface IWorkspaceForkProvider
{
    string Name { get; }
    Task<WorkspaceMaterialization> CreateAsync(WorkspaceBuild build, CancellationToken ct);
    Task RemoveAsync(WorkspacePool pool, WorkspaceRecord record, CancellationToken ct);
}
public sealed record WorkspaceRecord(WorkspaceIdentity Identity, string Host, string Provider, string Repository, string SourceGit,
    WorkspaceMaterialization Materialization, WorkspaceDependencyKey[] Dependencies, bool Ready);
public sealed record WorkspaceOwner(string TaskId, DateTimeOffset CreatedUtc, int? ProcessId = null);

public sealed partial class WorkspaceService
{
    private static readonly KernelServices Builtins = new();
    static WorkspaceService()
    {
        foreach (IWorkspaceForkProvider p in new IWorkspaceForkProvider[] { new DevDriveHistory(), new GitWorktreeProvider() })
            Builtins.RegisterAsync(new("workspace:" + p.Name, [new(typeof(IWorkspaceForkProvider), ServiceCardinality.Collection)], [], [],
                (scope, _) => { scope.Provide(p); return ValueTask.CompletedTask; })).AsTask().GetAwaiter().GetResult();
    }
    public WorkspacePool Pool { get; }
    private readonly KernelServices? services;
    public WorkspaceService(string dataRoot, KernelServices? services = null) { Pool = WorkspacePool.For(dataRoot); this.services = services; }
    private IWorkspaceForkProvider Driver(string name) => (services?.All<IWorkspaceForkProvider>() ?? []).Concat(Builtins.All<IWorkspaceForkProvider>()).FirstOrDefault(p => p.Name == name) ?? throw new NotSupportedException("工作区 provider 未安装：" + name);
    internal static string Metadata(string path) => path + ".json";
    public static string OwnerFile(string path) => path + ".fumo-owner.json";
    public WorkspaceRecord? Lookup(string path)
    {
        path = WorkspaceFiles.Full(path);
        if (!WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(path), Pool.Views) || !WorkspaceFiles.ShortId(Path.GetFileName(path))) return null;
        WorkspaceFiles.Direct(path, Pool.Views);
        if (!File.Exists(Metadata(path))) throw new IOException("工作区缺少身份记录：" + path);
        var r = WorkspaceFiles.Read<WorkspaceRecord>(Metadata(path));
        if (!WorkspaceFiles.Comparer.Equals(path, r.Identity.ViewRoot) || !r.Ready) throw new IOException("视图尚未就绪或身份不匹配：" + path); return r;
    }
    public WorkspaceView Open(string path) => new(this, Lookup(path) ?? throw new IOException("不是托管视图：" + path));
    public async Task PrepareValidationAsync(WorkspaceView source, string integrationTree, Func<bool> trusted, CancellationToken ct)
    {
        if (source.Record.Dependencies.Length == 0) return;
        var request = new WorkspaceRequest(source.Record.Identity.ProjectPath, source.Record.Identity.ProjectPath, Trusted: trusted);
        var git = await WorkspaceGit.Text(null, integrationTree, ["rev-parse", "--absolute-git-dir"], ct);
        var commit = WorkspaceGit.Oid(await WorkspaceGit.Text(git, integrationTree, ["rev-parse", "HEAD^{commit}"], ct));
        var config = WorkspaceConfiguration.Load(request.ProjectPath);
        var resolved = await WorkspaceDependencies.Resolve(config, request with { Repository = integrationTree }, git, commit, ct);
        if (!resolved.Select(k => k.Hash).SequenceEqual(source.Record.Dependencies.Select(k => k.Hash)))
            throw new InvalidDataException("集成版本的依赖已变化，须重新生成和验证候选。");
        using var lease = await Pool.Enter(ct);
        var gitPath = Path.Combine(git, "fumo-shared-excludes");
        var ownership = Path.Combine(git, "fumo-shared.json");
        var owned = File.Exists(ownership) ? WorkspaceFiles.Read<WorkspaceDependencyKey[]>(ownership) : [];
        var previous = owned.SelectMany(k => k.Share).ToHashSet(WorkspaceFiles.Comparer);
        var paths = resolved.SelectMany(k=>k.Share).ToArray();
        foreach (var path in paths)
            if (!previous.Contains(path) && Directory.Exists(Path.Combine(integrationTree,path))) throw new IOException("集成树中已存在未托管的共享目录：" + path);
        WorkspaceFiles.Save(ownership,resolved);
        foreach (var key in resolved)
        {
            var cached = Path.Combine(Pool.Dependencies, key.Hash[..10]);
            if (WorkspaceFiles.Read<WorkspaceDependencyKey>(Path.Combine(cached, "entry.json")).Hash != key.Hash) throw new InvalidDataException("依赖缓存身份不匹配。");
            foreach (var path in key.Share)
            {
                var tracked = await WorkspaceGit.Text(git, integrationTree, ["ls-files", "--", ":(top,literal)" + path], ct);
                if (tracked.Length != 0) throw new InvalidDataException("集成版本的新跟踪文件占用了共享路径：" + path);
                var dest = Path.Combine(integrationTree, path); WorkspaceFiles.NoLinks(dest);
                if (Directory.Exists(dest)) WorkspaceFiles.DeleteTree(dest);
                WorkspaceDependencies.CopyShare(Path.Combine(cached, "tree"), integrationTree, integrationTree, path, Pool, ct);
            }
        }
        // The integration transaction requires a clean Git tree. Keep these exact ignore rules private
        // to this disposable worktree; never change the project's .gitignore or common repo config.
        await File.WriteAllLinesAsync(gitPath, paths.Select(s => "/" + s.Replace("[", "\\[") + "/"), ct);
    }
    public async Task<WorkspaceView> ForkAsync(WorkspaceRequest request, string from, CancellationToken ct = default)
    {
        var source = Lookup(request.Repository)?.Identity;
        if (source is not null) request = request with { ProjectPath = source.ProjectPath, ProjectId = source.ProjectId };
        var git = request.GitDirectory ?? await WorkspaceGit.Text(null, request.Repository, ["rev-parse", "--absolute-git-dir"], ct);
        git = WorkspaceFiles.Full(git);
        var commit = WorkspaceGit.Oid(await WorkspaceGit.Text(git, request.Repository, ["rev-parse", "--verify", (from == "HEAD" ? from : WorkspaceGit.Oid(from)) + "^{commit}"], ct));
        var cfg = WorkspaceConfiguration.Load(request.ProjectPath);
        var p = Driver(cfg.Provider ?? (Pool.Support.Supported ? "refs" : "git"));
        var deps = await WorkspaceDependencies.Resolve(cfg, request, git, commit, ct);
        using var lease = await Pool.Enter(ct);
        var view = Path.Combine(Pool.Views, WorkspaceFiles.Id());
        if (File.Exists(Metadata(view)) || Directory.Exists(view) || Directory.Exists(ShadowGitHistory.RepositoryPath(view, Pool.DataRoot))) throw new IOException("视图 ID 冲突。");
        var identity = new WorkspaceIdentity(WorkspaceFiles.Full(request.ProjectPath), request.ProjectId, commit, request.TaskId, view);
        var record = new WorkspaceRecord(identity, request.Host, p.Name, WorkspaceFiles.Full(request.Repository), git, new(Path.Combine(view, ".git")), deps, false);
        WorkspaceFiles.Save(Metadata(view), record);
        if (request.TaskId is not null) WorkspaceFiles.Save(OwnerFile(view), new WorkspaceOwner(request.TaskId, DateTimeOffset.UtcNow, Environment.ProcessId));
        bool created = false;
        try
        {
            var m = await p.CreateAsync(new(Pool, request, git, commit, view, cfg, deps), ct);
            created = true;
            record = record with { Materialization = m, Ready = true };
            WorkspaceFiles.Save(Metadata(view), record);
            await WorkspaceCache.Trim(Pool, ct);
            return new(this, record);
        }
        catch
        {
            if (!created && p.Name == "git" && !File.Exists(Path.Combine(view, ".git")) && Directory.Exists(view)) Pool.Retire(view, Pool.Views);
            await RemoveLocked(record); throw;
        }
    }
    internal Task<GitCandidate> Publish(WorkspaceRecord r, CancellationToken ct)
    {
        _ = Lookup(r.Identity.ViewRoot); WorkspaceFiles.NoLinks(r.Materialization.GitDirectory);
        return WorkspaceGit.Candidate(r.Materialization.GitDirectory, r.Identity.ViewRoot, r.Identity.BaseCommit!, r.Dependencies.SelectMany(d => d.Share).ToArray(), Path.Combine(Pool.Root, WorkspaceFiles.Id() + ".index"), ct, userConfig: r.Provider == "git");
    }
    internal async Task Remove(WorkspaceRecord r)
    { using var lease = await Pool.Enter(default); if (!File.Exists(Metadata(r.Identity.ViewRoot))) return; await RemoveLocked(r); }
    private async Task RemoveLocked(WorkspaceRecord r)
    {
        var view = r.Identity.ViewRoot; WorkspaceFiles.Direct(view, Pool.Views);
        if (Directory.Exists(view) && r.Host == "chat")
        {
            // Only explicit Chat disposal reaches this path. A session/window closing never disposes a persistent fork.
            var dependents = Directory.GetFiles(Pool.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f)) && f != Metadata(view)).Select(WorkspaceFiles.Read<WorkspaceRecord>);
            if (dependents.Any(child => WorkspaceFiles.Within(child.SourceGit, view) || WorkspaceFiles.Comparer.Equals(child.SourceGit, ShadowGitHistory.RepositoryPath(view, Pool.DataRoot)))) throw new IOException("其他视图仍引用此 Chat 分叉。");
        }
        if (Directory.Exists(view)) await Driver(r.Provider).RemoveAsync(Pool, r, default);
        var shadow = ShadowGitHistory.RepositoryPath(view, Pool.DataRoot);
        if (Directory.Exists(shadow)) Pool.RetireShadow(shadow);
        File.Delete(OwnerFile(view)); File.Delete(Metadata(view));
    }
    // A caller must have reconciled a *complete* authoritative project snapshot under its host lease.
    public async Task ReconcileGraphAsync(string projectId, IReadOnlySet<string> liveTickets, CancellationToken ct)
    {
        using var lease = await Pool.Enter(ct);
        foreach (var metadata in Directory.GetFiles(Pool.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f))))
        {
            var view = metadata[..^5]; WorkspaceFiles.Direct(view, Pool.Views);
            var r = WorkspaceFiles.Read<WorkspaceRecord>(metadata); if (r.Host != "graph" || r.Identity.ProjectId != projectId || !WorkspaceFiles.Comparer.Equals(view, r.Identity.ViewRoot)) continue;
            var marker = OwnerFile(view);
            if (!File.Exists(marker)) { if (!r.Ready && !Directory.Exists(view)) File.Delete(metadata); continue; }
            var owner = WorkspaceFiles.Read<WorkspaceOwner>(marker);
            if (r.Identity.TaskId == owner.TaskId && (!r.Ready || !liveTickets.Contains(owner.TaskId))) await RemoveLocked(r);
        }
    }
    /// <summary>回收因进程异常退出遗留的 subagent 临时隔离视图（仅清理记录了已死亡 PID 的视图）。</summary>
    public async Task<int> SweepOrphanSubagentsAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(Pool.Views)) return 0;
        var removed = 0;
        using var lease = await Pool.Enter(ct).ConfigureAwait(false);
        foreach (var metadata in Directory.GetFiles(Pool.Views, "*.json").Where(f => WorkspaceFiles.ShortId(Path.GetFileNameWithoutExtension(f))))
        {
            var view = metadata[..^5];
            WorkspaceRecord r;
            try { r = WorkspaceFiles.Read<WorkspaceRecord>(metadata); }
            catch { continue; }
            if (r.Host != "subagent" || !WorkspaceFiles.Comparer.Equals(view, r.Identity.ViewRoot)) continue;
            var marker = OwnerFile(view);
            if (!File.Exists(marker))
            {
                if (!r.Ready && !Directory.Exists(view)) { try { File.Delete(metadata); removed++; } catch { } }
                continue;
            }
            WorkspaceOwner owner;
            try { owner = WorkspaceFiles.Read<WorkspaceOwner>(marker); }
            catch { continue; }
            if (owner.ProcessId is not { } pid || pid == Environment.ProcessId || IsProcessAlive(pid)) continue;
            try { await RemoveLocked(r).ConfigureAwait(false); removed++; }
            catch { /* 视图可能被外部句柄占用，留待下次清理。 */ }
        }
        return removed;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch { return true; }
    }

    public WorkspaceView? FindGraph(string projectId, string ticket)
    {
        if (!Directory.Exists(Pool.Views)) return null;
        foreach (var marker in Directory.GetFiles(Pool.Views, "*.fumo-owner.json"))
            if (WorkspaceFiles.Read<WorkspaceOwner>(marker).TaskId == ticket && Lookup(marker[..^".fumo-owner.json".Length]) is { Host: "graph" } r && r.Identity.ProjectId == projectId && r.Identity.TaskId == ticket) return new(this, r);
        return null;
    }
}
public sealed class WorkspaceView(WorkspaceService service, WorkspaceRecord record) : IWorkspaceView
{
    public WorkspaceRecord Record => record; public string Root => record.Identity.ViewRoot; public string BaseCommit => record.Identity.BaseCommit!;
    public Task<GitCandidate> PublishAsync(CancellationToken ct = default) => service.Publish(record, ct);
    public ValueTask DisposeAsync() => new(service.Remove(record));
}
