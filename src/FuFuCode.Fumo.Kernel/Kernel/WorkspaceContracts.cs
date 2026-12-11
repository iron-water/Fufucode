namespace FuFuCode.Core.Backend;

[Flags]
public enum WorkspaceCaps { Checkpoint = 1, Restore = 2, Fork = 4, Publish = 8, ProcessState = 16 }

public sealed record GitCandidate(string BaseCommit, byte[] Patch, IReadOnlyList<string> ChangedFiles);

public interface IWorkspaceView : IAsyncDisposable
{
    string Root { get; }
    string BaseCommit { get; }
}

public interface IWorkspaceHistory
{
    WorkspaceCaps Caps { get; }
    Task<string> CheckpointAsync(CancellationToken ct);
    Task RestoreAsync(string id, CancellationToken ct);
    Task<string> DiffAsync(string from, string to, CancellationToken ct);
}

public interface IWorkspaceTimeline
{
    Task EnsureBaseline(CancellationToken ct);
    Task EndRound(CancellationToken ct);
}

public sealed record WorkspaceIdentity(
    string ProjectPath,
    string? ProjectId,
    string? BaseCommit,
    string? TaskId,
    string ViewRoot);
