using System.Diagnostics;
using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>用 Git 自身的忽略规则剪枝；每次检查只开一个进程，规则和目录状态不跨检查点缓存。</summary>
internal static class ShadowLayout
{
    private readonly record struct Dir(DirectoryInfo Entry, string Path);

    internal static async Task Check(string repository, string root, HashSet<string> shared, CancellationToken ct)
    {
        List<Dir> Children(IEnumerable<Dir> parents)
        {
            List<Dir> result = [];
            foreach (var parent in parents)
                foreach (var dir in parent.Entry.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    if (dir.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    var path = parent.Path.Length == 0 ? dir.Name : parent.Path + "/" + dir.Name;
                    if (!shared.Contains(path)) result.Add(new(dir, path));
                }
            return result;
        }

        var level = Children([new(new(root), "")]);
        if (level.Count == 0) return;
        var start = WorkspaceGit.StartInfo(repository, root,
            ["check-ignore", "--no-index", "--verbose", "--non-matching", "-z", "--stdin"], true);
        start.Environment["GIT_FLUSH"] = "1";
        using var git = Process.Start(start) ?? throw new IOException("无法启动 git check-ignore。");
        // Some redirected pipes use a blocking read underneath ReadAsync. Closing the child on
        // cancellation also unblocks a partially written response on those runtimes.
        using var cancellation = ct.Register(() => Stop(git));
        var error = git.StandardError.ReadToEndAsync();
        var input = git.StandardInput.BaseStream;
        var output = git.StandardOutput.BaseStream;
        var buffer = new byte[16 * 1024];
        try
        {
            while (level.Count > 0)
            {
                var batch = Encoding.UTF8.GetBytes(string.Join('\0', level.Select(d => "./" + d.Path)) + "\0");
                var ignored = new bool[level.Count];
                // Either pipe may exceed a Windows pipe buffer. Drain responses while feeding this level.
                await Task.WhenAll(Send(batch), ReadMatches(output, buffer, ignored, ct)).ConfigureAwait(false);
                List<Dir> descend = [];
                for (var i = 0; i < level.Count; i++)
                    if (!ignored[i])
                    {
                        var dir = level[i];
                        if (dir.Entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new NotSupportedException("工作区含目录链接：" + dir.Entry.FullName);
                        descend.Add(dir);
                    }
                level = Children(descend);
            }
            git.StandardInput.Close();
            await git.WaitForExitAsync(ct).ConfigureAwait(false);
            if (git.ExitCode is not (0 or 1)) throw new WorkspaceGitException(git.ExitCode, (await error).Trim());
        }
        catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (EndOfStreamException)
        {
            await git.WaitForExitAsync(ct).ConfigureAwait(false);
            if (git.ExitCode is not (0 or 1)) throw new WorkspaceGitException(git.ExitCode, (await error).Trim());
            throw;
        }
        finally
        {
            Stop(git);
            await git.WaitForExitAsync().ConfigureAwait(false);
            await error.ConfigureAwait(false);
        }
        async Task Send(byte[] batch)
        {
            await input.WriteAsync(batch, ct).ConfigureAwait(false);
            await input.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static void Stop(Process git)
    {
        try { if (!git.HasExited) git.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (git.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (git.HasExited) { }
    }

    // --verbose --non-matching -z guarantees four NUL fields per input, even for a non-match:
    // source, line, pattern, path. A negation is *not* ignored; a literal leading ! is escaped.
    private static async Task ReadMatches(Stream output, byte[] buffer, bool[] ignored, CancellationToken ct)
    {
        int row = 0, field = 0;
        bool first = true;
        while (row < ignored.Length)
        {
            int count = await output.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("git check-ignore 未返回完整的目录匹配结果。");
            for (int i = 0; i < count; i++)
            {
                var b = buffer[i];
                if (b == 0) { if (++field == 4) { field = 0; row++; } first = true; }
                else { if (first && field == 2) ignored[row] = b != '!'; first = false; }
            }
        }
    }
}
