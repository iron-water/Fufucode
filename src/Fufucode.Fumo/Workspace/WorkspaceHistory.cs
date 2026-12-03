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
    Task<IWorkspaceView> ForkAsync(string from, CancellationToken ct);
    Task<GitCandidate> PublishAsync(IWorkspaceView view, CancellationToken ct);
}

internal static class WorkspaceGit
{
    internal static string Oid(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit)
        ? value : throw new ArgumentException("检查点必须是完整的 Git 对象 ID。");

    internal static async Task<byte[]> Run(string gitDirectory, string worktree, IEnumerable<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = worktree, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.ArgumentList.Add("--git-dir=" + Path.GetFullPath(gitDirectory));
        start.ArgumentList.Add("--work-tree=" + Path.GetFullPath(worktree));
        foreach (var arg in new[] { "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "-c", "user.name=FUMO", "-c", "user.email=fumo@localhost", "-c", "commit.gpgSign=false", "-c", "gc.auto=0" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动本机 git。");
        using var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            throw;
        }
        await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException($"git ({process.ExitCode}): {error.Trim()}");
        return output.ToArray();
    }
    internal static async Task<string> Text(string gitDirectory, string worktree, IEnumerable<string> args, CancellationToken ct) =>
        Encoding.UTF8.GetString(await Run(gitDirectory, worktree, args, ct).ConfigureAwait(false)).TrimEnd('\r', '\n');
}
