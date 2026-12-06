using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

public static partial class ReFS
{
    private const int InitialWorkerBufferBytes = 64 * 1024;
    private const int LargeCopyPreallocThreshold = 64 * 1024;
    private const int FlatDirectoryChunkSize = 64;

    private readonly record struct FileMeta(string SourcePath, string DestPath, long Length, long FileTimeUtc, DateTime LastWriteUtc, bool IsSparse);
    private readonly record struct LinkMeta(string SourcePath, string DestPath, bool IsDirectory);
    private readonly record struct DirWork(string SourceDir, string DestDir, string? LongSourceDir, string? LongDestDir);
    private readonly record struct FileChunkWork(FileMeta[] Files, int Start, int Count);

    public static VolumeCapabilities Probe(string path) => Native.Probe(Full(path));

    public static CloneReport CloneFile(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (o.Links is not null) throw new ArgumentException("Link mappings apply to directories only.", nameof(options));
        var attrs = File.GetAttributes(src);
        if (attrs.HasFlag(FileAttributes.Directory)) throw new IOException("Expected a source file: " + src);
        uint cluster = Cluster(src, dest, o.Mode);
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(src);
            byte[]? buffer = null;
            try
            {
                return CopyFileWindows(Native.LongPath(src), Native.LongPath(dest), info.Length, info.LastWriteTimeUtc.ToFileTimeUtc(),
                    attrs.HasFlag(FileAttributes.SparseFile), cluster, o, ref buffer, verifyExactSize: true, cancellationToken);
            }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        return CopyFilePortable(src, dest, new FileInfo(src).LastWriteTimeUtc, cluster, o, null, cancellationToken);
    }

    public static CloneReport CloneDirectory(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        ValidateNonOverlapping(src, dest);
        var map = ResolveLinkMapping(src, dest, o);
        uint cluster = Cluster(src, dest, o.Mode);
        Native.NewDirectory(dest); // Never enter the cleanup path unless we created the root ourselves.
        try
        {
            return CloneDirectoryCore(src, dest, map, cluster, o, cancellationToken);
        }
        catch
        {
            try { DeleteTreeCore(dest, o.MaxParallelism, CancellationToken.None); }
            catch { /* Best-effort cleanup of our partial output; preserve the original failure. */ }
            throw;
        }
    }

    /// <summary>
    /// Incrementally mirrors <paramref name="source"/> into <paramref name="destination"/>.
    /// Unchanged regular files (matching size and last-write timestamp) and unchanged links are skipped;
    /// changed or new files are block-cloned on ReFS (or physically copied), and stale entries are removed.
    /// </summary>
    public static SyncReport SyncDirectory(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        ValidateNonOverlapping(src, dest);
        var map = ResolveLinkMapping(src, dest, o);

        if (!Directory.Exists(dest))
        {
            if (File.Exists(dest)) throw new IOException("Destination exists as a file: " + dest);
            var cloned = CloneDirectory(src, dest, o, cancellationToken);
            return new(cloned.Files, cloned.Directories, cloned.Links, cloned.ClonedBytes, cloned.CopiedBytes,
                cloned.ReferenceLimitFallbacks, 0, 0, 0, 0);
        }

        NoLinks(dest);
        uint cluster = Cluster(src, dest, o.Mode);
        return SyncDirectoryCore(src, dest, map, cluster, o, cancellationToken);
    }

    private static CloneReport CloneDirectoryCore(string src, string dest, LinkMapping map, uint cluster, CloneOptions o, CancellationToken ct)
    {
        bool win = OperatingSystem.IsWindows();
        var dirQueue = new ConcurrentQueue<DirWork>();
        var chunkQueue = new ConcurrentQueue<FileChunkWork>();
        dirQueue.Enqueue(new(src, dest, win ? Native.LongPath(src) : null, win ? Native.LongPath(dest) : null));

        int pending = 1;
        long totalDirectories = 1;
        var totals = new Totals();
        using var done = new ManualResetEventSlim(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new ConcurrentQueue<Exception>();

        int workers = o.MaxParallelism;
        if (workers == 1)
        {
            RunWorker();
        }
        else
        {
            var tasks = new Task[workers];
            for (int i = 0; i < workers; i++) tasks[i] = Task.Run(RunWorker);
            Task.WaitAll(tasks);
        }

        ThrowIfFailed(errors, ct);
        return totals.Report(Interlocked.Read(ref totalDirectories));

        void RunWorker()
        {
            var local = new Totals();
            byte[]? buffer = null;
            var spin = new SpinWait();
            try
            {
                while (true)
                {
                    if (cts.IsCancellationRequested) break;

                    if (dirQueue.TryDequeue(out var dir))
                    {
                        spin.Reset();
                        try { ProcessDirectory(dir, local, ref buffer); }
                        catch (Exception ex) { Fail(ex); break; }
                        finally { CompleteWorkItem(); }
                    }
                    else if (chunkQueue.TryDequeue(out var chunk))
                    {
                        spin.Reset();
                        try { ProcessFileChunk(chunk, local, ref buffer); }
                        catch (Exception ex) { Fail(ex); break; }
                        finally { CompleteWorkItem(); }
                    }
                    else if (done.IsSet) break;
                    else spin.SpinOnce();
                }
            }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                lock (totals) totals.Add(local.Report(0));
            }
        }

        void ProcessDirectory(DirWork dir, Totals local, ref byte[]? buffer)
        {
            List<FileMeta>? deferredFiles = null;
            List<LinkMeta>? links = null;
            int localFileCount = 0;

            var entries = new FileSystemEnumerable<(bool IsDir, bool IsLink, bool IsSparse, string Name, long Length, long FileTimeUtc, DateTime LastWriteUtc)>(
                dir.SourceDir,
                static (ref FileSystemEntry e) =>
                {
                    var attrs = e.Attributes;
                    bool isDir = e.IsDirectory;
                    bool isLink = attrs.HasFlag(FileAttributes.ReparsePoint);
                    var lw = e.LastWriteTimeUtc;
                    return (isDir, isLink, attrs.HasFlag(FileAttributes.SparseFile), e.FileName.ToString(),
                        isDir || isLink ? 0L : e.Length,
                        isDir || isLink ? 0L : lw.ToFileTime(),
                        lw.UtcDateTime);
                },
                AllEntries);

            foreach (var e in entries)
            {
                cts.Token.ThrowIfCancellationRequested();
                string sp = Path.Combine(dir.SourceDir, e.Name);
                string dp = Path.Combine(dir.DestDir, e.Name);
                if (e.IsLink)
                {
                    links ??= [];
                    links.Add(new(sp, dp, e.IsDir));
                    continue;
                }
                if (e.IsDir)
                {
                    string? ldp = win ? dir.LongDestDir + "\\" + e.Name : null;
                    if (win) Native.NewDirectoryLong(ldp!);
                    else Native.NewDirectory(dp);
                    Interlocked.Increment(ref totalDirectories);
                    Interlocked.Increment(ref pending);
                    dirQueue.Enqueue(new(sp, dp, win ? dir.LongSourceDir + "\\" + e.Name : null, ldp));
                    continue;
                }

                var meta = new FileMeta(
                    win ? dir.LongSourceDir + "\\" + e.Name : sp,
                    win ? dir.LongDestDir + "\\" + e.Name : dp,
                    e.Length, e.FileTimeUtc, e.LastWriteUtc, e.IsSparse);

                // In multi-directory trees, copying files right inside the worker owning this directory avoids
                // ReFS per-directory B-tree lock contention. If a directory is large while workers are idle,
                // split extra files into work-stealable chunks so flat/deep trees still saturate all cores.
                if (deferredFiles is not null)
                {
                    deferredFiles.Add(meta);
                }
                else if (workers > 1 && localFileCount >= FlatDirectoryChunkSize && dirQueue.IsEmpty)
                {
                    deferredFiles = new List<FileMeta>(FlatDirectoryChunkSize * 2) { meta };
                }
                else
                {
                    localFileCount++;
                    CopyEntry(meta, cluster, o, ref buffer, local, cts.Token);
                }
            }

            if (deferredFiles is { Count: > 0 })
            {
                var arr = deferredFiles.ToArray();
                int offset = 0;
                // Keep the first chunk for this worker and enqueue remaining chunks for idle workers to steal.
                int firstCount = Math.Min(FlatDirectoryChunkSize, arr.Length);
                offset = firstCount;
                while (offset < arr.Length)
                {
                    int len = Math.Min(FlatDirectoryChunkSize, arr.Length - offset);
                    Interlocked.Increment(ref pending);
                    chunkQueue.Enqueue(new(arr, offset, len));
                    offset += len;
                }
                for (int i = 0; i < firstCount; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    CopyEntry(arr[i], cluster, o, ref buffer, local, cts.Token);
                }
            }

            if (links is not null)
            {
                foreach (var link in links)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    CopyLink(link.SourcePath, link.IsDirectory, link.DestPath, map);
                    local.Links++;
                }
            }
        }

        void ProcessFileChunk(FileChunkWork chunk, Totals local, ref byte[]? buffer)
        {
            int end = chunk.Start + chunk.Count;
            for (int i = chunk.Start; i < end; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                CopyEntry(chunk.Files[i], cluster, o, ref buffer, local, cts.Token);
            }
        }

        void CompleteWorkItem() { if (Interlocked.Decrement(ref pending) == 0) done.Set(); }
        void Fail(Exception ex) { errors.Enqueue(ex); cts.Cancel(); done.Set(); }
    }

    private static SyncReport SyncDirectoryCore(string src, string dest, LinkMapping map, uint cluster, CloneOptions o, CancellationToken ct)
    {
        bool win = OperatingSystem.IsWindows();
        var comparer = win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var dirQueue = new ConcurrentQueue<DirWork>();
        dirQueue.Enqueue(new(src, dest, win ? Native.LongPath(src) : null, win ? Native.LongPath(dest) : null));

        int pending = 1;
        long totalDirectories = 1;
        long unchangedFiles = 0, unchangedLinks = 0, deletedFiles = 0, deletedDirs = 0;
        var totals = new Totals();
        using var done = new ManualResetEventSlim(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var errors = new ConcurrentQueue<Exception>();

        int workers = o.MaxParallelism;
        if (workers == 1) RunWorker();
        else
        {
            var tasks = new Task[workers];
            for (int i = 0; i < workers; i++) tasks[i] = Task.Run(RunWorker);
            Task.WaitAll(tasks);
        }

        ThrowIfFailed(errors, ct);
        var rep = totals.Report(Interlocked.Read(ref totalDirectories));
        return new(rep.Files, rep.Directories, rep.Links, rep.ClonedBytes, rep.CopiedBytes, rep.ReferenceLimitFallbacks,
            Interlocked.Read(ref unchangedFiles), Interlocked.Read(ref unchangedLinks),
            Interlocked.Read(ref deletedFiles), Interlocked.Read(ref deletedDirs));

        void RunWorker()
        {
            var local = new Totals();
            byte[]? buffer = null;
            var spin = new SpinWait();
            try
            {
                while (true)
                {
                    if (cts.IsCancellationRequested) break;
                    if (dirQueue.TryDequeue(out var dir))
                    {
                        spin.Reset();
                        try { ProcessSyncDir(dir, local, ref buffer); }
                        catch (Exception ex) { errors.Enqueue(ex); cts.Cancel(); done.Set(); break; }
                        finally { if (Interlocked.Decrement(ref pending) == 0) done.Set(); }
                    }
                    else if (done.IsSet) break;
                    else spin.SpinOnce();
                }
            }
            finally
            {
                if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                lock (totals) totals.Add(local.Report(0));
            }
        }

        void ProcessSyncDir(DirWork dir, Totals local, ref byte[]? buffer)
        {
            var destEntries = new Dictionary<string, (bool IsDir, bool IsLink, long Length, long FileTimeUtc, DateTime LastWriteUtc)>(comparer);
            var existing = new FileSystemEnumerable<(string Name, bool IsDir, bool IsLink, long Length, long FileTimeUtc, DateTime LastWriteUtc)>(
                dir.DestDir,
                static (ref FileSystemEntry e) =>
                {
                    bool isDir = e.IsDirectory;
                    bool isLink = e.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    var lw = e.LastWriteTimeUtc;
                    return (e.FileName.ToString(), isDir, isLink, isDir || isLink ? 0L : e.Length,
                        isDir || isLink ? 0L : lw.ToFileTime(), lw.UtcDateTime);
                },
                AllEntries);
            foreach (var d in existing)
            {
                cts.Token.ThrowIfCancellationRequested();
                destEntries[d.Name] = (d.IsDir, d.IsLink, d.Length, d.FileTimeUtc, d.LastWriteUtc);
            }

            var srcEntries = new FileSystemEnumerable<(string Name, bool IsDir, bool IsLink, bool IsSparse, long Length, long FileTimeUtc, DateTime LastWriteUtc)>(
                dir.SourceDir,
                static (ref FileSystemEntry e) =>
                {
                    var attrs = e.Attributes;
                    bool isDir = e.IsDirectory;
                    bool isLink = attrs.HasFlag(FileAttributes.ReparsePoint);
                    var lw = e.LastWriteTimeUtc;
                    return (e.FileName.ToString(), isDir, isLink, attrs.HasFlag(FileAttributes.SparseFile),
                        isDir || isLink ? 0L : e.Length, isDir || isLink ? 0L : lw.ToFileTime(), lw.UtcDateTime);
                },
                AllEntries);

            foreach (var s in srcEntries)
            {
                cts.Token.ThrowIfCancellationRequested();
                bool hadDest = destEntries.Remove(s.Name, out var dst);
                string sp = Path.Combine(dir.SourceDir, s.Name);
                string dp = Path.Combine(dir.DestDir, s.Name);
                string? lsp = win ? dir.LongSourceDir + "\\" + s.Name : null;
                string? ldp = win ? dir.LongDestDir + "\\" + s.Name : null;

                if (s.IsLink)
                {
                    string expectedTarget = ResolveMappedLinkTarget(sp, s.IsDir, map);
                    bool expectedJunction = IsJunction(sp, s.IsDir);
                    if (hadDest && dst.IsLink && dst.IsDir == s.IsDir &&
                        string.Equals(ReadLinkTarget(dp, dst.IsDir), expectedTarget, win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                        IsJunction(dp, dst.IsDir) == expectedJunction)
                    {
                        Interlocked.Increment(ref unchangedLinks);
                        continue;
                    }
                    if (hadDest) RemoveExisting(dp, dst.IsDir, dst.IsLink, countDeleted: false);
                    CreateLink(dp, expectedTarget, s.IsDir, expectedJunction);
                    local.Links++;
                    continue;
                }

                if (s.IsDir)
                {
                    if (hadDest && (!dst.IsDir || dst.IsLink))
                    {
                        RemoveExisting(dp, dst.IsDir, dst.IsLink, countDeleted: false);
                        hadDest = false;
                    }
                    if (!hadDest)
                    {
                        if (win) Native.NewDirectoryLong(ldp!);
                        else Native.NewDirectory(dp);
                        Interlocked.Increment(ref totalDirectories);
                    }
                    Interlocked.Increment(ref pending);
                    dirQueue.Enqueue(new(sp, dp, lsp, ldp));
                    continue;
                }

                // Regular file
                if (hadDest && !dst.IsDir && !dst.IsLink && dst.Length == s.Length &&
                    (win ? dst.FileTimeUtc == s.FileTimeUtc : dst.LastWriteUtc == s.LastWriteUtc))
                {
                    Interlocked.Increment(ref unchangedFiles);
                    continue;
                }
                if (hadDest) RemoveExisting(dp, dst.IsDir, dst.IsLink, countDeleted: false);
                var meta = new FileMeta(win ? lsp! : sp, win ? ldp! : dp, s.Length, s.FileTimeUtc, s.LastWriteUtc, s.IsSparse);
                CopyEntry(meta, cluster, o, ref buffer, local, cts.Token);
            }

            // Delete stale destination entries no longer present in source.
            foreach (var stale in destEntries)
            {
                cts.Token.ThrowIfCancellationRequested();
                string dp = Path.Combine(dir.DestDir, stale.Key);
                RemoveExisting(dp, stale.Value.IsDir, stale.Value.IsLink, countDeleted: true);
            }
        }

        void RemoveExisting(string path, bool isDir, bool isLink, bool countDeleted)
        {
            if (isDir && !isLink)
            {
                DeleteTreeCore(path, 1, cts.Token);
                if (countDeleted) Interlocked.Increment(ref deletedDirs);
            }
            else
            {
                DeleteSingleEntry(path, isDir);
                if (countDeleted) Interlocked.Increment(ref deletedFiles);
            }
        }
    }

    private static void CopyEntry(in FileMeta meta, uint cluster, CloneOptions o, ref byte[]? buffer, Totals local, CancellationToken ct)
    {
        var report = OperatingSystem.IsWindows()
            ? CopyFileWindows(meta.SourcePath, meta.DestPath, meta.Length, meta.FileTimeUtc, meta.IsSparse, cluster, o, ref buffer, verifyExactSize: false, ct)
            : CopyFilePortable(meta.SourcePath, meta.DestPath, meta.LastWriteUtc, cluster, o, buffer ??= ArrayPool<byte>.Shared.Rent(InitialWorkerBufferBytes), ct);
        local.Add(report);
    }

    private static CloneReport CopyFileWindows(string longSrc, string longDest, long hintSize, long fileTimeUtc,
        bool isSparse, uint cluster, CloneOptions options, ref byte[]? buffer, bool verifyExactSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long cloneThreshold = cluster == 0 ? long.MaxValue : Math.Max((long)cluster, options.SmallFileBytes);

        using var input = Native.OpenRead(longSrc);
        var output = Native.CreateNewWrite(longDest);
        try
        {
            using (output)
            {
                long size = hintSize;
                long cloned = 0, limit = 0;

                if (verifyExactSize || hintSize >= cloneThreshold || hintSize >= LargeCopyPreallocThreshold)
                    size = Native.GetFileSize(input);

                if (size == 0)
                {
                    if (options.PreserveTimestamps) Native.SetLastWriteTime(output, fileTimeUtc);
                    return new(1, 0, 0, 0, 0, 0);
                }

                if (size >= cloneThreshold)
                {
                    if (isSparse) Native.TrySetSparse(output);
                    long aligned = size - size % cluster;
                    Native.SetEndOfFile(output, size);
                    try
                    {
                        Native.CloneRanges(input, output, aligned, ct);
                        cloned = aligned;
                    }
                    catch (Win32Exception e) when (options.Mode == CloneMode.Auto && e.NativeErrorCode is 1 or 17 or 50 or 347)
                    {
                        // Drop any partial references before bytewise retry so cloned bytes are never double-counted.
                        Native.SetEndOfFile(output, 0);
                        limit = e.NativeErrorCode == 347 ? 1 : 0;
                    }
                    if (cloned < size)
                    {
                        EnsureBuffer(ref buffer, size - cloned, options.CopyBufferBytes);
                        if (cloned > 0)
                        {
                            Native.SeekBegin(input, cloned);
                            Native.SeekBegin(output, cloned);
                        }
                        CopyRemainingWindows(input, output, cloned, size, buffer!, ct);
                    }
                }
                else if (!verifyExactSize && hintSize < InitialWorkerBufferBytes)
                {
                    // Fast path for sub-cluster / small files: single ReadFile with +1 byte checks exact EOF without GetFileSizeEx.
                    EnsureBuffer(ref buffer, hintSize + 1, options.CopyBufferBytes);
                    int want = (int)hintSize + 1;
                    int read = Native.ReadSequential(input, buffer!, want);
                    if (read == hintSize)
                    {
                        Native.WriteSequential(output, buffer!, read);
                        size = read;
                    }
                    else if (read < hintSize)
                    {
                        if (read > 0) Native.WriteSequential(output, buffer!, read);
                        long total = read;
                        while (total < hintSize)
                        {
                            ct.ThrowIfCancellationRequested();
                            int n = Native.ReadSequential(input, buffer!, (int)(hintSize - total));
                            if (n == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                            Native.WriteSequential(output, buffer!, n);
                            total += n;
                        }
                        size = total;
                    }
                    else
                    {
                        // File grew concurrently after enumeration; finish copying the full live stream.
                        Native.WriteSequential(output, buffer!, read);
                        long total = read;
                        EnsureBuffer(ref buffer, options.CopyBufferBytes, options.CopyBufferBytes);
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            int n = Native.ReadSequential(input, buffer!, buffer!.Length);
                            if (n == 0) break;
                            Native.WriteSequential(output, buffer!, n);
                            total += n;
                        }
                        size = total;
                    }
                }
                else
                {
                    if (size >= LargeCopyPreallocThreshold) Native.TrySetAllocationSize(output, size);
                    EnsureBuffer(ref buffer, size, options.CopyBufferBytes);
                    CopyRemainingWindows(input, output, 0, size, buffer!, ct);
                }

                if (options.PreserveTimestamps) Native.SetLastWriteTime(output, fileTimeUtc);
                return new(1, 0, 0, cloned, size - cloned, limit);
            }
        }
        catch
        {
            try { Native.DeleteEntryWindows(longDest, isDirectory: false); } catch { }
            throw;
        }
    }

    private static void EnsureBuffer(ref byte[]? buffer, long needed, int maxBytes)
    {
        int target = (int)Math.Min(maxBytes, Math.Max(InitialWorkerBufferBytes, needed));
        if (buffer is not null && buffer.Length >= target) return;
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(target);
    }

    private static void CopyRemainingWindows(SafeFileHandle input, SafeFileHandle output, long offset, long size, byte[] buffer, CancellationToken ct)
    {
        while (offset < size)
        {
            ct.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, size - offset);
            int read = Native.ReadSequential(input, buffer, want);
            if (read == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
            Native.WriteSequential(output, buffer, read);
            offset += read;
        }
    }

    private static CloneReport CopyFilePortable(string src, string dest, DateTime lastWriteUtc, uint cluster,
        CloneOptions options, byte[]? workerBuffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenHandle(src, FileMode.Open, FileAccess.Read, FileShare.Read);
        var output = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using (output)
            {
                long size = RandomAccess.GetLength(input);
                if (size > 0)
                {
                    byte[]? rented = null;
                    var buffer = workerBuffer ?? (rented = ArrayPool<byte>.Shared.Rent((int)Math.Min(options.CopyBufferBytes, size)));
                    try
                    {
                        long offset = 0;
                        while (offset < size)
                        {
                            ct.ThrowIfCancellationRequested();
                            int count = RandomAccess.Read(input, buffer.AsSpan(0, (int)Math.Min(buffer.Length, size - offset)), offset);
                            if (count == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                            RandomAccess.Write(output, buffer.AsSpan(0, count), offset);
                            offset += count;
                        }
                    }
                    finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
                }
                if (options.PreserveTimestamps) File.SetLastWriteTimeUtc(output, lastWriteUtc);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dest, File.GetUnixFileMode(src));
                return new(1, 0, 0, 0, size, 0);
            }
        }
        catch { File.Delete(dest); throw; }
    }

    private static (string Source, string Destination, CloneOptions Options) Prepare(string source, string destination, CloneOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new();
        if (!Enum.IsDefined(options.Mode) || options.SmallFileBytes < 0 || options.MaxParallelism < 1 || options.CopyBufferBytes < 4096)
            throw new ArgumentOutOfRangeException(nameof(options));
        var src = Full(source); var dest = Full(destination);
        var parent = Path.GetDirectoryName(dest) ?? throw new IOException("Cannot use a filesystem root as the destination.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        NoLinks(src); NoLinks(parent);
        return (src, dest, options);
    }

    private static void ValidateNonOverlapping(string src, string dest)
    {
        if (Within(dest, src) || Within(src, dest) || OperatingSystem.IsWindows() && Native.ParentInsideSource(src, Path.GetDirectoryName(dest)!))
            throw new IOException("Source and destination trees must not overlap.");
    }

    private static LinkMapping ResolveLinkMapping(string src, string dest, CloneOptions o)
    {
        var map = o.Links is null ? new LinkMapping(src, dest) : new LinkMapping(Full(o.Links.SourceRoot), Full(o.Links.DestinationRoot));
        if (!Within(src, map.SourceRoot)) throw new ArgumentException("The link mapping must include the source tree.", nameof(o));
        return map;
    }

    private static uint Cluster(string src, string dest, CloneMode mode)
    {
        if (mode == CloneMode.PhysicalCopy) return 0;
        var from = Probe(src);
        if (from.SupportsBlockCloning)
        {
            var to = Probe(Path.GetDirectoryName(dest)!);
            if (to.SupportsBlockCloning && from.VolumeId is not null && StringComparer.OrdinalIgnoreCase.Equals(from.VolumeId, to.VolumeId)) return from.ClusterBytes;
        }
        if (mode == CloneMode.RequireBlockClone) throw new NotSupportedException(from.UnavailableReason ?? "Source and destination must be on the same block-clone-capable ReFS volume.");
        return 0;
    }

    private static void ThrowIfFailed(ConcurrentQueue<Exception> errors, CancellationToken ct)
    {
        if (errors.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }
        var list = errors.ToArray();
        if (ct.IsCancellationRequested && list.All(e => e is OperationCanceledException))
            ct.ThrowIfCancellationRequested();
        var real = list.Where(e => e is not OperationCanceledException).ToArray();
        if (real.Length == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(real[0]);
        if (real.Length > 1) throw new AggregateException(real);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(list[0]);
    }

    private sealed class Totals
    {
        private long files, cloned, copied, limit;
        internal long Links;
        internal void Add(CloneReport r) { files += r.Files; Links += r.Links; cloned += r.ClonedBytes; copied += r.CopiedBytes; limit += r.ReferenceLimitFallbacks; }
        internal CloneReport Report(long dirs) => new(files, dirs, Links, cloned, copied, limit);
    }
}
