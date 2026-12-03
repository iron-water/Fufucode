using System.Security.Cryptography;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;

namespace Fufucode.App.Integration;

internal static class GraphWorkspaceCandidate
{
    internal static async Task<string> Save(AppDataLayout layout, WorkspaceView view, GitCandidate patch, string runId, CancellationToken ct)
    {
        if (runId.Length == 0 || runId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException(nameof(runId));
        var directory = Path.Combine(layout.Root, "auto-dev", "workspaces", "run-" + runId); Directory.CreateDirectory(directory);
        var repo = view.Record.Identity.ProjectPath;
        var version = await WorkspaceCandidate.CreateAsync(repo, patch, directory, ct);
        var patchFile = Path.Combine(directory, "candidate.patch"); await File.WriteAllBytesAsync(patchFile, patch.Patch, ct);
        var manifest = new ManagedWorkspaceManifest(repo, view.BaseCommit, view.Root, null, patchFile, patch.ChangedFiles.ToArray(), Convert.ToHexString(SHA256.HashData(patch.Patch)), patch.Patch.Length, ManagedWorkspaceStatus.CandidateReady, CandidateCommit: version.Commit, CandidateRef: version.Reference);
        var file = Path.Combine(directory, "manifest.json"); await File.WriteAllTextAsync(file + ".tmp", JsonSerializer.Serialize(manifest), ct); File.Move(file + ".tmp", file, true); return file;
    }
    internal static bool IsProvider(string file) => Path.GetFileName(Path.GetDirectoryName(file)!).StartsWith("run-", StringComparison.Ordinal);
    internal static async Task<(ManagedWorkspaceManifest Manifest, WorkspaceView? View)> Load(AppDataLayout layout, string path, string project, string ticket, CancellationToken ct, bool delivered = false)
    {
        if (!IsProvider(path)) return ((await ManagedDevelopmentWorkspace.LoadAsync(path, ct)).Manifest, null);
        var m = JsonSerializer.Deserialize<ManagedWorkspaceManifest>(await File.ReadAllBytesAsync(path, ct)) ?? throw new InvalidDataException(path);
        if (!string.Equals(Path.GetFullPath(project), Path.GetFullPath(m.RepositoryPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || m.PatchPath != Path.Combine(Path.GetDirectoryName(path)!, "candidate.patch") || m.CandidateRef?.StartsWith("refs/fumo/candidates/", StringComparison.Ordinal) != true || m.CandidateCommit is null) throw new InvalidDataException("候选归属不匹配。");
        var bytes = await File.ReadAllBytesAsync(m.PatchPath, ct);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != m.PatchHash || bytes.Length != m.PatchSize || (await ManagedDevelopmentWorkspace.Git(project, ["rev-parse", "--verify", "--end-of-options", m.CandidateRef + "^{commit}"], ct)).Text.Trim() != m.CandidateCommit) throw new IOException("候选引用或补丁已变化。");
        if (delivered && !Directory.Exists(m.WorktreePath)) return (m, null);
        var view = new WorkspaceService(layout.Root).Open(m.WorktreePath);
        if (view.Record.Host != "graph" || view.Record.Identity.TaskId != ticket || view.Record.Identity.ProjectPath != m.RepositoryPath || view.BaseCommit != m.BaseHead) throw new InvalidDataException("任务视图身份不匹配。");
        return (m, view);
    }
}
