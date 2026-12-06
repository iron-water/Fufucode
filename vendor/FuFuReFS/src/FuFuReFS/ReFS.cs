using System.Buffers;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

public static partial class ReFS
{
    public static VolumeCapabilities Probe(string path) => Native.Probe(Full(path));

    public static CloneReport CloneFile(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (o.Links is not null) throw new ArgumentException("Link mappings apply to directories only.", nameof(options));
        if (File.GetAttributes(src).HasFlag(FileAttributes.Directory)) throw new IOException("Expected a source file: " + src);
        return CopyFile(new(src), dest, Cluster(src, dest, o.Mode), o, cancellationToken);
    }

    public static CloneReport CloneDirectory(string source, string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        if (Within(dest, src) || Within(src, dest) || OperatingSystem.IsWindows() && Native.ParentInsideSource(src, Path.GetDirectoryName(dest)!))
            throw new IOException("Source and destination trees must not overlap.");
        var map = o.Links is null ? new LinkMapping(src, dest) : new LinkMapping(Full(o.Links.SourceRoot), Full(o.Links.DestinationRoot));
        if (!Within(src, map.SourceRoot)) throw new ArgumentException("The link mapping must include the source tree.", nameof(options));
        uint cluster = Cluster(src, dest, o.Mode);
        Native.NewDirectory(dest); // Never enter the cleanup path unless we created the root ourselves.
        try
        {
            long directories = 1;
            var total = new Totals();
            IEnumerable<(FileSystemInfo Entry, string Dest)> Leaves()
            {
                var pending = new Stack<(DirectoryInfo Dir, string Dest)>();
                pending.Push((new(src), dest));
                while (pending.TryPop(out var dir))
                    foreach (var entry in dir.Dir.EnumerateFileSystemInfos())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var path = Path.Combine(dir.Dest, entry.Name);
                        if (entry is DirectoryInfo child && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        { Directory.CreateDirectory(path); directories++; pending.Push((child, path)); }
                        else yield return (entry, path);
                    }
            }
            Parallel.ForEach(Leaves(), new ParallelOptions { MaxDegreeOfParallelism = o.MaxParallelism, CancellationToken = cancellationToken },
                () => new Totals(), (job, _, local) =>
                {
                    if (job.Entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) { CopyLink(job.Entry, job.Dest, map); local.Links++; }
                    else local.Add(CopyFile((FileInfo)job.Entry, job.Dest, cluster, o, cancellationToken));
                    return local;
                }, local => { lock (total) total.Add(local.Report(0)); });
            cancellationToken.ThrowIfCancellationRequested();
            return total.Report(directories);
        }
        catch { DeleteTree(new(dest)); throw; }
    }

    private static (string Source, string Destination, CloneOptions Options) Prepare(string source, string destination, CloneOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new();
        if (!Enum.IsDefined(options.Mode) || options.SmallFileBytes < 0 || options.MaxParallelism < 1) throw new ArgumentOutOfRangeException(nameof(options));
        var src = Full(source); var dest = Full(destination);
        var parent = Path.GetDirectoryName(dest) ?? throw new IOException("Cannot use a filesystem root as the destination.");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        NoLinks(src); NoLinks(parent);
        return (src, dest, options);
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

    private static CloneReport CopyFile(FileInfo source, string dest, uint cluster, CloneOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenHandle(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var output = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using (output)
            {
                long size = RandomAccess.GetLength(input), cloned = 0, limit = 0;
                if (cluster != 0 && size >= Math.Max(cluster, options.SmallFileBytes))
                {
                    long aligned = size - size % cluster;
                    RandomAccess.SetLength(output, size);
                    try { Native.CloneRanges(input, output, aligned, ct); cloned = aligned; }
                    catch (Win32Exception e) when (options.Mode == CloneMode.Auto && e.NativeErrorCode is 1 or 17 or 50 or 347)
                    {
                        // A limit may be encountered after several successful ranges. Drop those references
                        // before the bytewise retry; never count partially cloned data as a physical copy.
                        RandomAccess.SetLength(output, 0); limit = e.NativeErrorCode == 347 ? 1 : 0;
                    }
                }
                CopyBytes(input, output, cloned, size, ct);
                File.SetLastWriteTimeUtc(output, source.LastWriteTimeUtc);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dest, File.GetUnixFileMode(source.FullName));
                return new(1, 0, 0, cloned, size - cloned, limit);
            }
        }
        catch { File.Delete(dest); throw; }
    }

    private static void CopyBytes(SafeFileHandle input, SafeFileHandle output, long offset, long length, CancellationToken ct)
    {
        if (offset == length) return;
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(128 * 1024, length - offset));
        try
        {
            while (offset < length)
            {
                ct.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(input, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - offset)), offset);
                if (count == 0) throw new EndOfStreamException("The source file changed while it was being copied.");
                RandomAccess.Write(output, buffer.AsSpan(0, count), offset); offset += count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private sealed class Totals
    {
        private long files, cloned, copied, limit;
        internal long Links;
        internal void Add(CloneReport r) { files += r.Files; Links += r.Links; cloned += r.ClonedBytes; copied += r.CopiedBytes; limit += r.ReferenceLimitFallbacks; }
        internal CloneReport Report(long dirs) => new(files, dirs, Links, cloned, copied, limit);
    }
}
