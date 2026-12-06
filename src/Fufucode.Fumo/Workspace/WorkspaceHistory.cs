using System.Diagnostics;
using System.Text;

namespace Fufucode.Core.Backend;

[Flags]
public enum WorkspaceCaps { Checkpoint = 1, Restore = 2, Fork = 4, Publish = 8, ProcessState = 16 }
public sealed record GitCandidate(string BaseCommit, byte[] Patch, IReadOnlyList<string> ChangedFiles);
public interface IWorkspaceView : IAsyncDisposable { string Root { get; } string BaseCommit { get; } }
public interface IWorkspaceHistory
{
    WorkspaceCaps Caps { get; }
    Task<string> CheckpointAsync(CancellationToken ct);
    Task RestoreAsync(string id, CancellationToken ct);
    Task<string> DiffAsync(string from, string to, CancellationToken ct);
}

internal static class WorkspaceGit
{
    internal static string Oid(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit)
        ? value : throw new ArgumentException("检查点必须是完整的 Git 对象 ID。");

    internal static ProcessStartInfo StartInfo(string? gitDirectory, string worktree, IEnumerable<string> arguments,
        bool redirectInput, string? index = null, bool userConfig = false)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = worktree,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = redirectInput,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) &&
            !(userConfig && k is "GIT_CONFIG_GLOBAL" or "GIT_CONFIG_SYSTEM" or "GIT_CONFIG_NOSYSTEM")).ToArray())
            start.Environment.Remove(key);
        if (!userConfig)
        {
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        }
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (gitDirectory is not null)
        {
            var tree = Path.GetFullPath(worktree);
            var git = Path.GetFullPath(gitDirectory);
            if (OperatingSystem.IsWindows())
            {
                // Git for Windows caps the spelling of $GIT_DIR during setup, even with core.longpaths.
                // All pathspecs here are worktree-rooted. An external (including cross-volume) shadow
                // repository can be addressed by its basename from its parent without moving either tree.
                if (WorkspaceFiles.Within(git, tree)) git = Path.GetRelativePath(tree, git);
                else if (Path.GetDirectoryName(git) is { } parent)
                {
                    start.WorkingDirectory = parent;
                    git = Path.GetFileName(git);
                }
            }
            start.ArgumentList.Add("--git-dir=" + git);
            start.ArgumentList.Add("--work-tree=" + tree);
        }
        foreach (var arg in new[] { "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "-c", "core.longpaths=true", "-c", "user.name=FUMO", "-c", "user.email=fumo@localhost", "-c", "commit.gpgSign=false", "-c", "gc.auto=0" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        return start;
    }

    internal static async Task<byte[]> Run(string? gitDirectory, string worktree, IEnumerable<string> arguments, CancellationToken ct,
        string? index = null, byte[]? input = null, bool userConfig = false, bool missingOk = false)
    {
        var start = StartInfo(gitDirectory, worktree, arguments, input is not null, index, userConfig);
        using var process = Process.Start(start) ?? throw new IOException("无法启动本机 git。");
        using var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = process.StandardError.ReadToEndAsync();
        async Task Feed() { if (input is not null) { try { await process.StandardInput.BaseStream.WriteAsync(input, ct); } finally { process.StandardInput.Close(); } } }
        try { await Task.WhenAll(Feed(), process.WaitForExitAsync(ct)).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            throw;
        }
        await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0 && !(missingOk && process.ExitCode == 1 && error.Length == 0)) throw new WorkspaceGitException(process.ExitCode, error.Trim());
        return output.ToArray();
    }
    internal static async Task<string> Text(string? gitDirectory, string worktree, IEnumerable<string> args, CancellationToken ct) =>
        Encoding.UTF8.GetString(await Run(gitDirectory, worktree, args, ct).ConfigureAwait(false)).TrimEnd('\r', '\n');

    internal static string[] DiffArgs => ["--binary", "--full-index", "--no-renames", "--src-prefix=a/", "--dst-prefix=b/", "--no-ext-diff", "--no-textconv"];
    internal static async Task<GitCandidate> Candidate(string git, string root, string commit, IReadOnlyList<string> excluded, string index, CancellationToken ct, bool userConfig = false)
    {
        try
        {
            await Run(git, root, ["read-tree", commit], ct, index);
            var paths = WorkspaceDependencies.Pathspec(excluded);
            await Run(git, root, ["add", "--all", "--", .. paths], ct, index, userConfig: userConfig);
            var patch = await Run(git, root, ["diff", "--cached", .. DiffArgs, commit, "--", .. paths], ct, index);
            var names = await Run(git, root, ["diff", "--cached", "--no-renames", "--name-only", "-z", commit, "--", .. paths], ct, index);
            return new(commit, patch, Encoding.UTF8.GetString(names).Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
    }
}
internal sealed class WorkspaceGitException(int code, string message) : IOException($"git ({code}): {message}") { public int Code => code; }
