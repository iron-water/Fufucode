namespace FuFuReFS;

public enum CloneMode { Auto, RequireBlockClone, PhysicalCopy }

// Optional logical roots for copying a subtree or publishing a staged tree under its final name.
public sealed record LinkMapping(string SourceRoot, string DestinationRoot);

public sealed record CloneOptions
{
    public CloneMode Mode { get; init; } = CloneMode.Auto;
    public int SmallFileBytes { get; init; }
    public int MaxParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 8);
    public LinkMapping? Links { get; init; }
}

public readonly record struct CloneReport(long Files, long Directories, long Links, long ClonedBytes,
    long CopiedBytes, long ReferenceLimitFallbacks)
{
    public bool UsedBlockCloning => ClonedBytes > 0;
}

public sealed record VolumeCapabilities(string? FileSystem, string? VolumeId, uint ClusterBytes,
    bool SupportsBlockCloning, bool? IsDevDrive, string? UnavailableReason);
