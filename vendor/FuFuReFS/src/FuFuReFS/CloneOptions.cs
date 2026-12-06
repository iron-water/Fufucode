namespace FuFuReFS;

public enum CloneMode { Auto, RequireBlockClone, PhysicalCopy }

// Optional logical roots for copying a subtree or publishing a staged tree under its final name.
public sealed record LinkMapping(string SourceRoot, string DestinationRoot);

public sealed record CloneOptions
{
    public const int DefaultCopyBufferBytes = 1024 * 1024;

    public CloneMode Mode { get; init; } = CloneMode.Auto;
    public int SmallFileBytes { get; init; }
    public int MaxParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 8);
    public LinkMapping? Links { get; init; }
    /// <summary>Preserve source file last-write timestamps (default true). Set false for ephemeral copies where mtime is unused.</summary>
    public bool PreserveTimestamps { get; init; } = true;
    /// <summary>Upper bound for per-worker physical copy buffer size in bytes (default 1 MiB).</summary>
    public int CopyBufferBytes { get; init; } = DefaultCopyBufferBytes;
}

public readonly record struct CloneReport(long Files, long Directories, long Links, long ClonedBytes,
    long CopiedBytes, long ReferenceLimitFallbacks)
{
    public bool UsedBlockCloning => ClonedBytes > 0;
}

public readonly record struct SyncReport(long Files, long Directories, long Links, long ClonedBytes,
    long CopiedBytes, long ReferenceLimitFallbacks, long UnchangedFiles, long UnchangedLinks,
    long DeletedFiles, long DeletedDirectories)
{
    public bool UsedBlockCloning => ClonedBytes > 0;
}

public sealed record VolumeCapabilities(string? FileSystem, string? VolumeId, uint ClusterBytes,
    bool SupportsBlockCloning, bool? IsDevDrive, string? UnavailableReason);
