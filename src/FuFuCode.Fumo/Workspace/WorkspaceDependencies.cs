using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

public sealed record WorkspaceDependency(string[] Lockfiles, string Install, string[] Share, string? VersionCmd = null);
public sealed record WorkspaceConfiguration(
    string? Provider = null,
    WorkspaceDependency[]? Dependencies = null,
    string? Checkpoints = null,
    int? CheckpointMaxFiles = null,
    long? CheckpointMaxTotalBytes = null)
{
    public static WorkspaceConfiguration Load(string project)
    {
        var file = Path.Combine(project, ".fumo", "workspace.json");
        if (!File.Exists(file)) return new();
        var cfg = WorkspaceFiles.Read<WorkspaceConfiguration>(file);
        if (!string.IsNullOrWhiteSpace(cfg.Checkpoints))
        {
            var mode = cfg.Checkpoints.Trim().ToLowerInvariant();
            if (!FumoSettings.IsValidCheckpointsMode(mode))
                throw new InvalidDataException("工作区检查点模式只支持 auto、on 或 off：" + cfg.Checkpoints);
            cfg = cfg with { Checkpoints = mode };
        }
        if (cfg.CheckpointMaxFiles is <= 0)
            throw new InvalidDataException("checkpointMaxFiles 必须大于 0。");
        if (cfg.CheckpointMaxTotalBytes is <= 0)
            throw new InvalidDataException("checkpointMaxTotalBytes 必须大于 0。");
        var roots = new List<string>();
        foreach (var d in cfg.Dependencies ?? [])
        {
            if (d is null || d.Lockfiles is not { Length: > 0 } || d.Share is not { Length: > 0 } || string.IsNullOrWhiteSpace(d.Install)) throw new InvalidDataException("依赖声明需要 lockfiles、install 与 share。");
            foreach (var p in d.Lockfiles.Concat(d.Share)) ValidatePath(p);
            foreach (var p in d.Share) { if (roots.Any(other => WorkspaceFiles.Within(Path.Combine(project, p), Path.Combine(project, other)) || WorkspaceFiles.Within(Path.Combine(project, other), Path.Combine(project, p)))) throw new InvalidDataException("共享目录不能重叠：" + p); roots.Add(p); }
        }
        if ((cfg.Dependencies ?? []).SelectMany(d => d.Lockfiles).Any(p => roots.Any(r => WorkspaceFiles.Within(Path.Combine(project, p), Path.Combine(project, r))))) throw new InvalidDataException("锁文件不能位于共享目录内。");
        return cfg;
    }
    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || path.Any(char.IsControl) || path.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals(".fumo", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("依赖路径必须是明确的仓库相对路径：" + path);
    }
}

public sealed record WorkspaceDependencyKey(string Hash, string[] Share);
internal static class WorkspaceDependencies
{
    internal static string[] Pathspec(IEnumerable<string> paths) => [".", .. paths.Select(p => ":(top,exclude,literal)" + p)];
    internal static async Task<WorkspaceDependencyKey[]> Resolve(WorkspaceConfiguration cfg, WorkspaceRequest request, string git, string commit, CancellationToken ct)
    {
        var result = new List<WorkspaceDependencyKey>();
        foreach (var d in cfg.Dependencies ?? [])
        {
            if (request.Trusted?.Invoke() != true) throw new UnauthorizedAccessException("共享依赖命令需要先信任来源项目。");
            var locks = new List<object>();
            foreach (var p in d.Lockfiles.Order(StringComparer.Ordinal)) { var bytes = await WorkspaceGit.Run(git, request.Repository, ["show", commit + ":" + p], ct); locks.Add(new { path = p, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) }); }
            var version = string.IsNullOrWhiteSpace(d.VersionCmd) ? null : await Command(d.VersionCmd, request.ProjectPath, ct);
            var key = WorkspaceFiles.Hash(JsonSerializer.Serialize(new { locks, d.Install, share = d.Share.Order(StringComparer.Ordinal), d.VersionCmd, version }));
            result.Add(new(key, d.Share));
        }
        return result.ToArray();
    }
    internal static async Task<string> Command(string command, string cwd, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsWindows()) psi.Arguments = "/d /s /c \"" + command + "\""; else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command); }
        using var p = Process.Start(psi) ?? throw new IOException("无法启动依赖命令");
        using var stdoutReader = p.StandardOutput;
        using var stderrReader = p.StandardError;
        var stdout = stdoutReader.ReadToEndAsync(); var stderr = stderrReader.ReadToEndAsync();
        try { await p.WaitForExitAsync(ct); } catch (OperationCanceledException) { if (!p.HasExited) p.Kill(true); await p.WaitForExitAsync(); throw; }
        if (p.ExitCode != 0) throw new IOException($"依赖命令失败 ({p.ExitCode})：{await stderr}");
        return ((await stdout).TrimEnd('\r', '\n') + "\n" + (await stderr).TrimEnd('\r', '\n')).TrimEnd('\n');
    }

    internal static async Task Inject(WorkspaceBuild build, string tree, string finalRoot, CancellationToken ct)
    {
        for (int i = 0; i < build.Dependencies.Length; i++)
        {
            var spec = build.Configuration.Dependencies![i]; var key = build.Dependencies[i];
            var pool = build.Pool; var item = Path.Combine(pool.Dependencies, key.Hash[..10]);
            var meta = Path.Combine(item, "entry.json"); var cached = Path.Combine(item, "tree");
            if (!File.Exists(meta))
            {
                if (Directory.Exists(item)) pool.Retire(item, pool.Dependencies);
                Directory.CreateDirectory(cached);
                var scratch = pool.Stage(); var work = Path.Combine(scratch, "tree");
                try
                {
                    // Start from the same isolated bytes as this baseline, without any installer touching the user's checkout.
                    if (pool.Support.Supported && Directory.Exists(Path.Combine(tree, ".git"))) WorkspaceFiles.Clone(tree, work, pool, ct);
                    else await DevDriveHistory.Checkout(build, work, ct);
                    if (build.Request.Trusted?.Invoke() != true) throw new UnauthorizedAccessException("来源项目的信任已撤销。");
                    await Command(spec.Install, work, ct);
                    foreach (var path in key.Share) CopyShare(work, cached, cached, path, pool, ct);
                    WorkspaceFiles.Save(meta, key);
                }
                catch { pool.Retire(item, pool.Dependencies); throw; }
                finally { pool.Retire(scratch, pool.Staging); }
            }
            if (WorkspaceFiles.Read<WorkspaceDependencyKey>(meta).Hash != key.Hash) throw new IOException("依赖缓存短 ID 冲突。");
            foreach (var path in key.Share) CopyShare(cached, tree, finalRoot, path, pool, ct);
            File.SetLastWriteTimeUtc(meta, DateTime.UtcNow);
        }
    }
    internal static void CopyShare(string source, string destination, string finalTree, string rel, WorkspacePool pool, CancellationToken ct)
    {
        var src = Path.Combine(source, rel); var dest = Path.Combine(destination, rel);
        WorkspaceFiles.NoLinks(Path.GetDirectoryName(src)!); WorkspaceFiles.NoLinks(Path.GetDirectoryName(dest)!);
        if (!Directory.Exists(src) || new DirectoryInfo(src).LinkTarget is not null) throw new IOException("共享根必须是安装产生的实体目录：" + rel);
        if (Directory.Exists(dest) || File.Exists(dest)) throw new IOException("共享目录与受版本控制的内容冲突：" + rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        WorkspaceFiles.Clone(src, dest, pool, ct, new(source, finalTree));
    }
}
