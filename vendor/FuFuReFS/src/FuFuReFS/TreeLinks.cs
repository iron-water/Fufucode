using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace FuFuReFS;

public static partial class ReFS
{
    private static readonly EnumerationOptions AllEntries = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    /// <summary>Rewrites internal absolute symbolic links and junctions after moving a cloned tree to a new root.</summary>
    public static void RebaseLinksAfterMove(string directory, string previousRoot, CancellationToken cancellationToken = default) =>
        RebaseLinksAfterMove(directory, previousRoot, Math.Min(Environment.ProcessorCount, 8), cancellationToken);

    public static void RebaseLinksAfterMove(string directory, string previousRoot, int maxParallelism, CancellationToken cancellationToken = default)
    {
        if (maxParallelism < 1) throw new ArgumentOutOfRangeException(nameof(maxParallelism));
        var root = Full(directory); var previous = Full(previousRoot);
        cancellationToken.ThrowIfCancellationRequested(); NoLinks(root);

        var queue = new ConcurrentQueue<string>();
        queue.Enqueue(root);
        int pending = 1;
        using var done = new ManualResetEventSlim(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var errors = new ConcurrentQueue<Exception>();

        int workers = maxParallelism;
        if (workers == 1)
        {
            ProcessRebaseQueue();
        }
        else
        {
            var tasks = new Task[workers];
            for (int i = 0; i < workers; i++) tasks[i] = Task.Run(ProcessRebaseQueue);
            Task.WaitAll(tasks);
        }

        ThrowIfFailed(errors, cancellationToken);

        void ProcessRebaseQueue()
        {
            var spin = new SpinWait();
            while (true)
            {
                if (cts.IsCancellationRequested) return;
                if (queue.TryDequeue(out var dir))
                {
                    spin.Reset();
                    try
                    {
                        List<(string FullPath, bool IsDir, string Target)>? changes = null;
                        var entries = new FileSystemEnumerable<(bool IsDir, bool IsLink, string Name)>(
                            dir,
                            static (ref FileSystemEntry e) => (e.IsDirectory, e.Attributes.HasFlag(FileAttributes.ReparsePoint), e.FileName.ToString()),
                            AllEntries);

                        foreach (var e in entries)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            if (e.IsLink)
                            {
                                string full = Path.Combine(dir, e.Name);
                                string target = ReadLinkTarget(full, e.IsDir);
                                if (Path.IsPathFullyQualified(target) && Within(target, previous))
                                {
                                    changes ??= [];
                                    changes.Add((full, e.IsDir, Path.GetFullPath(Path.GetRelativePath(previous, target), root)));
                                }
                            }
                            else if (e.IsDir)
                            {
                                Interlocked.Increment(ref pending);
                                queue.Enqueue(Path.Combine(dir, e.Name));
                            }
                        }

                        if (changes is not null)
                        {
                            foreach (var (fullPath, isDir, target) in changes)
                            {
                                cts.Token.ThrowIfCancellationRequested();
                                bool junction = IsJunction(fullPath, isDir);
                                var backup = Path.Combine(dir, ".fufurefs-" + Guid.NewGuid().ToString("N"));
                                void Move(string from, string to) { if (isDir) Directory.Move(from, to); else File.Move(from, to); }
                                Move(fullPath, backup);
                                try { CreateLink(fullPath, target, isDir, junction); }
                                catch { Move(backup, fullPath); throw; }
                                if (isDir) Directory.Delete(backup); else File.Delete(backup);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                        cts.Cancel();
                        done.Set();
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref pending) == 0) done.Set();
                    }
                }
                else if (done.IsSet) return;
                else spin.SpinOnce();
            }
        }
    }

    /// <summary>Deletes a directory tree in parallel without following symbolic links or junctions.</summary>
    public static void DeleteDirectory(string path, int maxParallelism = 0, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Full(path);
        if (maxParallelism < 0) throw new ArgumentOutOfRangeException(nameof(maxParallelism));
        int workers = maxParallelism == 0 ? Math.Min(Environment.ProcessorCount, 8) : maxParallelism;
        DeleteTreeCore(root, workers, cancellationToken);
    }

    internal static void DeleteTreeCore(string root, int workers, CancellationToken ct)
    {
        FileAttributes attrs;
        try { attrs = File.GetAttributes(root); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if (attrs.HasFlag(FileAttributes.ReparsePoint))
        {
            DeleteSingleEntry(root, attrs.HasFlag(FileAttributes.Directory));
            return;
        }
        if (!attrs.HasFlag(FileAttributes.Directory))
        {
            DeleteSingleEntry(root, isDirectory: false);
            return;
        }

        // BFS by depth: delete files & links in parallel at each level, then remove empty directories bottom-up in parallel.
        var levels = new List<List<string>> { new() { root } };
        var opts = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct };

        for (int depth = 0; depth < levels.Count; depth++)
        {
            ct.ThrowIfCancellationRequested();
            var current = levels[depth];
            var next = new ConcurrentBag<string>();
            if (current.Count == 1 && workers > 1)
            {
                DeleteFilesInDirectory(current[0], next, workers, ct);
            }
            else
            {
                Parallel.ForEach(current, opts, dir => DeleteFilesInDirectory(dir, next, 1, ct));
            }
            if (!next.IsEmpty) levels.Add([.. next]);
        }

        for (int depth = levels.Count - 1; depth >= 0; depth--)
        {
            ct.ThrowIfCancellationRequested();
            var level = levels[depth];
            if (level.Count <= 4 || workers == 1)
            {
                foreach (var dir in level) DeleteSingleEntry(dir, isDirectory: true);
            }
            else
            {
                Parallel.ForEach(level, opts, dir => DeleteSingleEntry(dir, isDirectory: true));
            }
        }
    }

    private static void DeleteFilesInDirectory(string dir, ConcurrentBag<string> childDirs, int fileWorkers, CancellationToken ct)
    {
        List<(string Path, bool IsDir)>? filesToParallel = fileWorkers > 1 ? [] : null;
        var entries = new FileSystemEnumerable<(bool IsDir, bool IsLink, string Name)>(
            dir,
            static (ref FileSystemEntry e) => (e.IsDirectory, e.Attributes.HasFlag(FileAttributes.ReparsePoint), e.FileName.ToString()),
            AllEntries);

        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            string full = Path.Combine(dir, e.Name);
            if (e.IsDir && !e.IsLink)
                childDirs.Add(full);
            else if (filesToParallel is not null)
                filesToParallel.Add((full, e.IsDir));
            else
                DeleteSingleEntry(full, e.IsDir);
        }

        if (filesToParallel is { Count: > 0 })
        {
            if (filesToParallel.Count <= 32)
            {
                foreach (var item in filesToParallel) DeleteSingleEntry(item.Path, item.IsDir);
            }
            else
            {
                Parallel.ForEach(filesToParallel, new ParallelOptions { MaxDegreeOfParallelism = fileWorkers, CancellationToken = ct },
                    item => DeleteSingleEntry(item.Path, item.IsDir));
            }
        }
    }

    internal static void DeleteSingleEntry(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            Native.DeleteEntryWindows(Native.LongPath(path), isDirectory);
            return;
        }
        if (isDirectory)
        {
            if (Directory.Exists(path)) Directory.Delete(path);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static string ReadLinkTarget(string fullPath, bool isDir)
    {
        FileSystemInfo info = isDir ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        return info.LinkTarget ?? throw new NotSupportedException("Unknown reparse point: " + fullPath);
    }

    private static void CopyLink(string sourcePath, bool isDir, string dest, LinkMapping map)
    {
        string target = ResolveMappedLinkTarget(sourcePath, isDir, map);
        CreateLink(dest, target, isDir, IsJunction(sourcePath, isDir));
    }

    private static string ResolveMappedLinkTarget(string sourcePath, bool isDir, LinkMapping map)
    {
        string target = ReadLinkTarget(sourcePath, isDir);
        var absolute = Path.GetFullPath(target, Path.GetDirectoryName(sourcePath)!);
        if (!Within(absolute, map.SourceRoot)) return absolute;
        if (Path.IsPathFullyQualified(target))
            return Path.GetFullPath(Path.GetRelativePath(map.SourceRoot, absolute), map.DestinationRoot);
        return target;
    }

    private static bool IsJunction(string fullPath, bool isDir) => !OperatingSystem.IsWindows() ? false : Native.LinkTag(fullPath) switch
    {
        Native.Symlink => false,
        Native.MountPoint when isDir => true,
        _ => throw new NotSupportedException("Unsupported reparse tag: " + fullPath)
    };

    private static void CreateLink(string dest, string target, bool directory, bool junction)
    {
        if (junction) Native.Junction(dest, target);
        else if (directory) Directory.CreateSymbolicLink(dest, target);
        else File.CreateSymbolicLink(dest, target);
    }

    private static string Full(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool Within(string path, string root) => Path.GetRelativePath(root, path) is var rel &&
        !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static void NoLinks(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Root paths must not pass through links: " + p);
    }
}
