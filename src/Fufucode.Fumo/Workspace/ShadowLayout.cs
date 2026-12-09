using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;

namespace Fufucode.Core.Backend;

/// <summary>影子检查点对未忽略工作区的体量熔断阈值。</summary>
public sealed record ShadowCheckpointLimits(int MaxFiles, long MaxTotalBytes)
{
    public static ShadowCheckpointLimits GitDefault { get; } = new(350_000, 2L << 30);
    public static ShadowCheckpointLimits NonGitDefault { get; } = new(10_000, 512L << 20);
    public static ShadowCheckpointLimits Unlimited { get; } = new(int.MaxValue, long.MaxValue);

    public bool IsUnlimited => MaxFiles == int.MaxValue && MaxTotalBytes == long.MaxValue;

    public static ShadowCheckpointLimits DefaultFor(string root)
    {
        var dotGit = Path.Combine(root, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit) ? GitDefault : NonGitDefault;
    }

    internal void Validate()
    {
        if (MaxFiles <= 0) throw new ArgumentOutOfRangeException(nameof(MaxFiles), "影子检查点文件数上限必须大于 0。");
        if (MaxTotalBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaxTotalBytes), "影子检查点字节上限必须大于 0。");
    }
}

/// <summary>用 Git 自身的忽略规则剪枝；每次检查至多开一个进程，规则和目录状态不跨检查点缓存。</summary>
internal static class ShadowLayout
{
    private const int FileCheckBatchSize = 2048;

    private readonly record struct Dir(string FullPath, string Path, bool IsReparsePoint);
    private readonly record struct FileItem(string Path, long Length);

    internal static async Task Check(string repository, string root, HashSet<string> shared,
        ShadowCheckpointLimits limits, CancellationToken ct)
    {
        limits.Validate();
        using var checker = new IgnoreChecker(repository, root);
        try
        {
            var rootDir = new Dir(root, "", false);
            var exactMode = false;
            var fileCount = 0;
            long totalBytes = 0;
            List<Dir> unverifiedDirs = [];

            List<Dir> level = [];
            await ScanDirectoryAsync(rootDir, level).ConfigureAwait(false);

            while (level.Count > 0)
            {
                var ignored = await checker.CheckIgnoredAsync(level.Select(d => d.Path).ToArray(), ct).ConfigureAwait(false);
                List<Dir> descend = [];
                for (var i = 0; i < level.Count; i++)
                {
                    if (ignored[i]) continue;
                    var dir = level[i];
                    if (dir.IsReparsePoint)
                        throw new NotSupportedException("工作区含目录链接：" + dir.FullPath);
                    descend.Add(dir);
                }
                List<Dir> nextLevel = [];
                foreach (var dir in descend)
                    await ScanDirectoryAsync(dir, nextLevel).ConfigureAwait(false);
                level = nextLevel;
            }

            await checker.CompleteAsync(ct).ConfigureAwait(false);

            async Task ScanDirectoryAsync(Dir parent, List<Dir> childDirs)
            {
                if (limits.IsUnlimited)
                {
                    EnumerateEntries(parent, shared, ct,
                        onDirectory: child => childDirs.Add(child),
                        onFile: static (_, _) => true);
                    return;
                }

                if (!exactMode)
                {
                    var dirFiles = 0;
                    long dirBytes = 0;
                    var overflowed = false;
                    var localChildren = new List<Dir>();
                    EnumerateEntries(parent, shared, ct,
                        onDirectory: child => localChildren.Add(child),
                        onFile: (_, len) =>
                        {
                            dirFiles++;
                            dirBytes += len;
                            if (fileCount + dirFiles > limits.MaxFiles || totalBytes + dirBytes > limits.MaxTotalBytes)
                            {
                                overflowed = true;
                                return false;
                            }
                            return true;
                        });
                    if (!overflowed)
                    {
                        childDirs.AddRange(localChildren);
                        if (dirFiles > 0)
                        {
                            fileCount += dirFiles;
                            totalBytes += dirBytes;
                            unverifiedDirs.Add(parent);
                        }
                        return;
                    }

                    // 原始累加超限时切入精确模式：用已打开的 git check-ignore 过滤被忽略文件，避免对忽略大文件/缓存误报。
                    exactMode = true;
                    fileCount = 0;
                    totalBytes = 0;
                    foreach (var prior in unverifiedDirs)
                        await VerifyDirectoryFilesExactAsync(prior, childDirs: null).ConfigureAwait(false);
                    unverifiedDirs.Clear();
                    await VerifyDirectoryFilesExactAsync(parent, childDirs).ConfigureAwait(false);
                    return;
                }

                await VerifyDirectoryFilesExactAsync(parent, childDirs).ConfigureAwait(false);
            }

            async Task VerifyDirectoryFilesExactAsync(Dir parent, List<Dir>? childDirs)
            {
                var batch = new List<FileItem>(Math.Min(FileCheckBatchSize, 256));
                var entries = new FileSystemEnumerable<(bool IsDir, bool IsReparse, string Name, long Length)>(
                    parent.FullPath,
                    static (ref FileSystemEntry entry) =>
                    {
                        var isDir = entry.IsDirectory;
                        var isReparse = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                        return (isDir, isReparse, entry.FileName.ToString(), isDir || isReparse ? 0L : Math.Max(0L, entry.Length));
                    },
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, ReturnSpecialDirectories = false });

                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        if (parent.Path.Length == 0) continue;
                        throw new NotSupportedException("工作区含嵌套 Git 仓库：" + parent.FullPath);
                    }
                    var rel = parent.Path.Length == 0 ? entry.Name : parent.Path + "/" + entry.Name;
                    if (shared.Contains(rel)) continue;
                    if (entry.IsDir)
                    {
                        childDirs?.Add(new(Path.Combine(parent.FullPath, entry.Name), rel, entry.IsReparse));
                        continue;
                    }
                    batch.Add(new(rel, entry.Length));
                    if (batch.Count >= FileCheckBatchSize)
                    {
                        await FlushFileBatchAsync(batch).ConfigureAwait(false);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0)
                    await FlushFileBatchAsync(batch).ConfigureAwait(false);
            }

            async Task FlushFileBatchAsync(List<FileItem> batch)
            {
                var ignored = await checker.CheckIgnoredAsync(batch.Select(f => f.Path).ToArray(), ct).ConfigureAwait(false);
                for (var i = 0; i < batch.Count; i++)
                {
                    if (ignored[i]) continue;
                    fileCount++;
                    totalBytes += batch[i].Length;
                    if (fileCount > limits.MaxFiles)
                        throw new NotSupportedException($"工作区未忽略文件数超过影子检查点上限（>{limits.MaxFiles:N0} 个），已停用检查点。");
                    if (totalBytes > limits.MaxTotalBytes)
                        throw new NotSupportedException($"工作区未忽略文件总大小超过影子检查点上限（>{FormatSize(limits.MaxTotalBytes)}），已停用检查点。");
                }
            }
        }
        finally
        {
            await checker.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void EnumerateEntries(Dir parent, HashSet<string> shared, CancellationToken ct,
        Action<Dir> onDirectory, Func<string, long, bool> onFile)
    {
        var entries = new FileSystemEnumerable<(bool IsDir, bool IsReparse, string Name, long Length)>(
            parent.FullPath,
            static (ref FileSystemEntry entry) =>
            {
                var isDir = entry.IsDirectory;
                var isReparse = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                return (isDir, isReparse, entry.FileName.ToString(), isDir || isReparse ? 0L : Math.Max(0L, entry.Length));
            },
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, ReturnSpecialDirectories = false });

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                if (parent.Path.Length == 0) continue;
                throw new NotSupportedException("工作区含嵌套 Git 仓库：" + parent.FullPath);
            }
            var rel = parent.Path.Length == 0 ? entry.Name : parent.Path + "/" + entry.Name;
            if (shared.Contains(rel)) continue;
            if (entry.IsDir)
                onDirectory(new(Path.Combine(parent.FullPath, entry.Name), rel, entry.IsReparse));
            else if (!onFile(rel, entry.Length))
                return;
        }
    }

    private static string FormatSize(long bytes) =>
        bytes >= (1L << 30) ? $"{bytes / (double)(1L << 30):0.#} GiB" :
        bytes >= (1L << 20) ? $"{bytes / (double)(1L << 20):0.#} MiB" :
        bytes >= 1024 ? $"{bytes / 1024d:0.#} KiB" : $"{bytes} B";

    private sealed class IgnoreChecker(string repository, string root) : IDisposable, IAsyncDisposable
    {
        private Process? _git;
        private Task<string>? _error;
        private readonly byte[] _buffer = new byte[16 * 1024];

        private void EnsureStarted()
        {
            if (_git is not null) return;
            var start = WorkspaceGit.StartInfo(repository, root,
                ["check-ignore", "--no-index", "--verbose", "--non-matching", "-z", "--stdin"], true);
            start.Environment["GIT_FLUSH"] = "1";
            _git = Process.Start(start) ?? throw new IOException("无法启动 git check-ignore。");
            _error = _git.StandardError.ReadToEndAsync();
        }

        internal async Task<bool[]> CheckIgnoredAsync(string[] paths, CancellationToken ct)
        {
            if (paths.Length == 0) return [];
            EnsureStarted();
            var git = _git!;
            // Some redirected pipes use a blocking read underneath ReadAsync. Closing the child on
            // cancellation also unblocks a partially written response on those runtimes.
            using var cancellation = ct.Register(() => Stop(git));
            var batch = Encoding.UTF8.GetBytes(string.Join('\0', paths.Select(p => "./" + p)) + "\0");
            var ignored = new bool[paths.Length];
            var input = git.StandardInput.BaseStream;
            var output = git.StandardOutput.BaseStream;
            try
            {
                // Either pipe may exceed a Windows pipe buffer. Drain responses while feeding this batch.
                await Task.WhenAll(Send(input, batch, ct), ReadMatches(output, _buffer, ignored, ct)).ConfigureAwait(false);
                return ignored;
            }
            catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
            catch (EndOfStreamException)
            {
                await git.WaitForExitAsync(ct).ConfigureAwait(false);
                if (git.ExitCode is not (0 or 1)) throw new WorkspaceGitException(git.ExitCode, (await _error!).Trim());
                throw;
            }
        }

        internal async Task CompleteAsync(CancellationToken ct)
        {
            if (_git is null) return;
            var git = _git;
            using var cancellation = ct.Register(() => Stop(git));
            try
            {
                git.StandardInput.Close();
                await git.WaitForExitAsync(ct).ConfigureAwait(false);
                if (git.ExitCode is not (0 or 1)) throw new WorkspaceGitException(git.ExitCode, (await _error!).Trim());
            }
            catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }

        public void Dispose()
        {
            if (_git is null) return;
            var git = _git;
            _git = null;
            Stop(git);
            DisposeStreams(git);
            git.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (_git is null) return;
            var git = _git;
            _git = null;
            Stop(git);
            try { await git.WaitForExitAsync().ConfigureAwait(false); } catch { }
            if (_error is not null) { try { await _error.ConfigureAwait(false); } catch { } }
            DisposeStreams(git);
            git.Dispose();
        }

        private static void DisposeStreams(Process git)
        {
            try { git.StandardInput.Dispose(); } catch { }
            try { git.StandardOutput.Dispose(); } catch { }
            try { git.StandardError.Dispose(); } catch { }
        }

        private static async Task Send(Stream input, byte[] batch, CancellationToken ct)
        {
            await input.WriteAsync(batch, ct).ConfigureAwait(false);
            await input.FlushAsync(ct).ConfigureAwait(false);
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
                if (count == 0) throw new EndOfStreamException("git check-ignore 未返回完整的路径匹配结果。");
                for (int i = 0; i < count; i++)
                {
                    var b = buffer[i];
                    if (b == 0) { if (++field == 4) { field = 0; row++; } first = true; }
                    else { if (first && field == 2) ignored[row] = b != '!'; first = false; }
                }
            }
        }
    }
}
