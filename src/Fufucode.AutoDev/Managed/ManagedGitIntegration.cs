using System.Text.Json;

namespace Fufucode.Core.Automation;

public enum ManagedIntegrationStatus { Preparing, Conflict, Prepared, Committing, Integrated, Publishing, Published, Interrupted }

public sealed record ManagedIntegrationTransaction(
    string Id, string RepositoryPath, string WorktreePath, string JournalPath,
    string CandidateCommit, string BaseCommit, string? PreviousIntegratedCommit,
    string? PreparedCommit, ManagedIntegrationStatus Status, string? Error = null,
    string? PublishTargetHead = null, string? PublishTargetRef = null);

/// <summary>
/// Journaled Git transactions, not a database/Git atomic transaction. The host serializes repository
/// writers and binds fresh trusted validation to PreparedCommit before CommitAsync. JSON is evidence,
/// never authority. Conflict trees and all candidate refs are deliberately retained.
/// </summary>
public static class ManagedGitIntegration
{
    public const string IntegratedRef = "refs/heads/autodev/integrated";
    private static Task<ManagedDevelopmentWorkspace.GitResult> Git(string cwd, string[] args, CancellationToken ct, bool failure = false)
        => ManagedDevelopmentWorkspace.Git(cwd, args, ct, allowFailure: failure);
    private static async Task<string> Head(string repo, string value, CancellationToken ct)
        => (await Git(repo, ["rev-parse", "--verify", value + "^{commit}"], ct)).Text.Trim();
    private static async Task Save(ManagedIntegrationTransaction transaction)
    {
        var temporary = transaction.JournalPath + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(transaction, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, transaction.JournalPath, true);
    }

    private static async Task<FileStream> RepositoryLease(string repo, CancellationToken ct)
    {
        var directory = (await Git(repo, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct)).Text.Trim();
        // A cross-process exclusion for managed writers. External user Git remains protected by native
        // locks/ff checks; the host must prevent unmanaged writers during its approval/validation window.
        return new FileStream(Path.Combine(directory, "autodev-integration.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    public static async Task<string?> GetIntegratedCommitAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        var result = await Git(repositoryPath, ["rev-parse", "--verify", IntegratedRef + "^{commit}"], cancellationToken, true);
        return result.Code == 0 ? result.Text.Trim() : null;
    }

    public static async Task<ManagedIntegrationTransaction> PrepareAsync(ManagedDevelopmentWorkspace workspace,
        string applicationSandboxRoot, CancellationToken cancellationToken = default, string? transactionId = null)
    {
        var manifest = (await ManagedDevelopmentWorkspace.LoadAsync(workspace.ManifestPath, cancellationToken)).Manifest;
        if (manifest.CandidateCommit is null || manifest.CandidateRef is null)
            throw new InvalidOperationException("Capture a versioned candidate before integration.");
        return await PrepareCore(manifest.RepositoryPath,manifest.BaseHead,manifest.CandidateCommit,manifest.CandidateRef,await File.ReadAllBytesAsync(manifest.PatchPath,cancellationToken),applicationSandboxRoot,cancellationToken,transactionId,false);
    }
    public static Task<ManagedIntegrationTransaction> PrepareAsync(string repository,string baseCommit,string candidateCommit,string candidateRef,byte[] patch,
        string applicationSandboxRoot,CancellationToken cancellationToken=default,string? transactionId=null) => PrepareCore(repository,baseCommit,candidateCommit,candidateRef,patch,applicationSandboxRoot,cancellationToken,transactionId,true);

    private static async Task<ManagedIntegrationTransaction> PrepareCore(string repository,string baseCommit,string candidateCommit,string candidateRef,byte[] recordedPatch,
        string applicationSandboxRoot,CancellationToken cancellationToken,string? transactionId,bool provider)
    {
        if (provider && (!candidateRef.StartsWith("refs/fumo/candidates/",StringComparison.Ordinal) || !Guid.TryParseExact(candidateRef["refs/fumo/candidates/".Length..],"N",out _) || new[]{baseCommit,candidateCommit}.Any(s=>s.Length is not (40 or 64)||!s.All(char.IsAsciiHexDigit)))) throw new InvalidDataException("无效的候选版本身份。");
        if (await Head(repository, candidateRef, cancellationToken) != candidateCommit)
            throw new InvalidOperationException("Candidate reference changed.");
        var candidatePatch = await Git(repository,
            ["diff", ..(provider ? new[]{"--no-renames"}:Array.Empty<string>()), "--binary", "--full-index", "--src-prefix=a/", "--dst-prefix=b/", "--no-ext-diff", "--no-textconv", baseCommit, candidateCommit, "--"], cancellationToken);
        if (!candidatePatch.Bytes.SequenceEqual(recordedPatch))
            throw new InvalidOperationException("Candidate commit and recorded patch differ.");
        using var lease = await RepositoryLease(repository, cancellationToken);
        var previous = await GetIntegratedCommitAsync(repository, cancellationToken);
        var baseline = previous ?? baseCommit;
        // Reject unrelated histories before allocating a merge tree.
        await Git(repository, ["merge-base", baseline, candidateCommit], cancellationToken);
        var root = Path.GetFullPath(applicationSandboxRoot);
        var repo = Path.GetFullPath(repository);
        if (root.StartsWith(repo.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || root == repo)
            throw new ArgumentException("Integration sandbox must be outside the user repository.");
        var id = transactionId ?? Guid.NewGuid().ToString("N");
        if (id.Length != 32 || !id.All(Uri.IsHexDigit)) throw new ArgumentException("Transaction id must be a unique 32-digit hexadecimal identifier.", nameof(transactionId));
        var directory = Path.Combine(root, "integration-" + id);
        Directory.CreateDirectory(directory);
        if (File.Exists(Path.Combine(directory, "journal.json")) || Directory.Exists(Path.Combine(directory, "tree")))
            throw new InvalidOperationException("Transaction already has retained Git state; recover it instead of overwriting it.");
        var tx = new ManagedIntegrationTransaction(id, repo, Path.Combine(directory, "tree"),
            Path.Combine(directory, "journal.json"), candidateCommit, baseline, previous, null, ManagedIntegrationStatus.Preparing);
        await Save(tx);
        try
        {
            await Git(repo, ["worktree", "add", "--detach", "--", tx.WorktreePath, baseline], cancellationToken);
            var merged = await Git(tx.WorktreePath, ["-c", "user.name=AutoDev", "-c", "user.email=autodev@localhost",
                "-c", "core.hooksPath=", "merge", "--no-ff", "--no-edit", candidateCommit], cancellationToken, true);
            if (merged.Code != 0)
            {
                tx = tx with { Status = ManagedIntegrationStatus.Conflict, Error = merged.Text + " Merge failed; inspect retained index and conflict tree." };
                await Save(tx);
                return tx;
            }
            var prepared = await Head(tx.WorktreePath, "HEAD", cancellationToken);
            await Git(repo, ["update-ref", "refs/autodev/integrations/" + id, prepared], cancellationToken);
            tx = tx with { Status = ManagedIntegrationStatus.Prepared, PreparedCommit = prepared };
            await Save(tx);
            return tx;
        }
        catch (Exception ex)
        {
            await Save(tx with { Status = ManagedIntegrationStatus.Interrupted, Error = ex.Message });
            throw;
        }
    }

    /// <summary>After conflict repair, record the actual committed result; requires fresh validation afterwards.</summary>
    public static async Task<ManagedIntegrationTransaction> RefreshPreparedAsync(ManagedIntegrationTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        await RequireClean(transaction.WorktreePath, cancellationToken, integrationTree:true);
        var commit = await Head(transaction.WorktreePath, "HEAD", cancellationToken);
        await Git(transaction.RepositoryPath, ["merge-base", "--is-ancestor", transaction.BaseCommit, commit], cancellationToken);
        await Git(transaction.RepositoryPath, ["merge-base", "--is-ancestor", transaction.CandidateCommit, commit], cancellationToken);
        await Git(transaction.RepositoryPath, ["update-ref", "refs/autodev/integrations/" + transaction.Id, commit], cancellationToken);
        var tx = transaction with { PreparedCommit = commit, Status = ManagedIntegrationStatus.Prepared, Error = null };
        await Save(tx);
        return tx;
    }

    public static async Task<ManagedIntegrationTransaction> CommitAsync(ManagedIntegrationTransaction transaction,
        string expectedPreparedCommit, bool hostValidated, CancellationToken cancellationToken = default,
        Func<bool>? currentAuthorization = null)
    {
        if (!hostValidated) throw new UnauthorizedAccessException("Fresh host integration validation is required.");
        var tx = await LoadAsync(transaction.JournalPath, cancellationToken);
        using var lease = await RepositoryLease(tx.RepositoryPath, cancellationToken);
        if (tx.PreparedCommit != expectedPreparedCommit || tx.PreparedCommit is null)
            throw new InvalidOperationException("Validation does not identify this prepared version.");
        if (await Head(tx.WorktreePath, "HEAD", cancellationToken) != expectedPreparedCommit)
            throw new InvalidOperationException("Integration HEAD drifted after validation.");
        await RequireClean(tx.WorktreePath, cancellationToken, integrationTree:true);
        var current = await GetIntegratedCommitAsync(tx.RepositoryPath, cancellationToken);
        if (current is not null && tx.Status is (ManagedIntegrationStatus.Integrated or ManagedIntegrationStatus.Publishing or ManagedIntegrationStatus.Published) &&
            (await Git(tx.RepositoryPath, ["merge-base", "--is-ancestor", expectedPreparedCommit, current], cancellationToken, true)).Code == 0)
            return tx; // A previously integrated version remains delivered after later integrations; never rewind the ref.
        if (current == expectedPreparedCommit && tx.Status is ManagedIntegrationStatus.Committing or ManagedIntegrationStatus.Integrated)
        {
            tx = tx with { Status = ManagedIntegrationStatus.Integrated, Error = null };
            await Save(tx);
            return tx;
        }
        if (tx.Status != ManagedIntegrationStatus.Prepared || current != tx.PreviousIntegratedCommit)
            throw new InvalidOperationException("Integrated baseline changed; prepare and validate a new merge.");
        var worktrees = await Git(tx.RepositoryPath, ["worktree", "list", "--porcelain"], cancellationToken);
        if (worktrees.Text.Split('\n').Any(line => line.TrimEnd('\r') == "branch " + IntegratedRef))
            throw new InvalidOperationException("Managed integrated ref is checked out; refusing a ref-only update of a live worktree.");
        tx = tx with { Status = ManagedIntegrationStatus.Committing };
        await Save(tx);
        if (currentAuthorization?.Invoke() == false) throw new UnauthorizedAccessException("Integration authorization was revoked before the Git commit boundary.");
        await Git(tx.RepositoryPath, ["update-ref", IntegratedRef, expectedPreparedCommit,
            current ?? new string('0', expectedPreparedCommit.Length)], cancellationToken);
        tx = tx with { Status = ManagedIntegrationStatus.Integrated };
        await Save(tx);
        return tx;
    }

    public static async Task<ManagedIntegrationTransaction> PublishAsync(ManagedIntegrationTransaction transaction,
        bool hostPermissionGranted, string expectedTargetHead, CancellationToken cancellationToken = default,
        string? expectedTargetReference = null)
    {
        if (!hostPermissionGranted) throw new UnauthorizedAccessException("Separate current human publication authorization required.");
        var tx = await LoadAsync(transaction.JournalPath, cancellationToken);
        using var lease = await RepositoryLease(tx.RepositoryPath, cancellationToken);
        if (tx.Status is not (ManagedIntegrationStatus.Integrated or ManagedIntegrationStatus.Publishing or ManagedIntegrationStatus.Published) || tx.PreparedCommit is null)
            throw new InvalidOperationException("Only an integrated transaction can be published.");
        var targetRef = (await Git(tx.RepositoryPath, ["symbolic-ref", "--quiet", "HEAD"], cancellationToken)).Text.Trim();
        if (expectedTargetReference is not null && targetRef != expectedTargetReference)
            throw new InvalidOperationException("Publication target branch changed after authorization.");
        if (targetRef == IntegratedRef) throw new InvalidOperationException("User target must differ from the managed integrated ref.");
        await RequireClean(tx.RepositoryPath, cancellationToken);
        var actual = await Head(tx.RepositoryPath, "HEAD", cancellationToken);
        if (actual == tx.PreparedCommit && tx.Status is ManagedIntegrationStatus.Publishing or ManagedIntegrationStatus.Published &&
            tx.PublishTargetHead == expectedTargetHead && tx.PublishTargetRef == targetRef)
        {
            tx = tx with { Status = ManagedIntegrationStatus.Published };
            await Save(tx);
            return tx;
        }
        if (actual != expectedTargetHead) throw new InvalidOperationException("Publication target drifted; merge and validate the new target first.");
        await Git(tx.RepositoryPath, ["merge-base", "--is-ancestor", actual, tx.PreparedCommit], cancellationToken);
        tx = tx with { Status = ManagedIntegrationStatus.Publishing, PublishTargetHead = actual, PublishTargetRef = targetRef };
        await Save(tx);
        // Native ff-only checks index/worktree and synchronizes all three. Never update-ref/reset main.
        await Git(tx.RepositoryPath, ["-c", "core.hooksPath=", "merge", "--ff-only", "--no-edit", tx.PreparedCommit], cancellationToken);
        if (await Head(tx.RepositoryPath, "HEAD", cancellationToken) != tx.PreparedCommit)
            throw new InvalidOperationException("Publication did not reach the expected version; reconcile journal.");
        await RequireClean(tx.RepositoryPath, cancellationToken);
        tx = tx with { Status = ManagedIntegrationStatus.Published };
        await Save(tx);
        return tx;
    }

    public static async Task<ManagedIntegrationTransaction> LoadAsync(string journalPath, CancellationToken cancellationToken = default)
    {
        var tx = JsonSerializer.Deserialize<ManagedIntegrationTransaction>(await File.ReadAllTextAsync(journalPath, cancellationToken))
            ?? throw new InvalidOperationException("Empty integration journal.");
        if (Path.GetFullPath(tx.JournalPath) != Path.GetFullPath(journalPath) || !Enum.IsDefined(tx.Status))
            throw new InvalidOperationException("Invalid transaction identity.");
        if (!Directory.Exists(tx.WorktreePath) && tx.Status is ManagedIntegrationStatus.Preparing or ManagedIntegrationStatus.Interrupted)
            return tx; // Allocation may have been interrupted before Git registered the tree.
        var common = (await Git(tx.RepositoryPath, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cancellationToken)).Text.Trim();
        var treeCommon = (await Git(tx.WorktreePath, ["rev-parse", "--path-format=absolute", "--git-common-dir"], cancellationToken)).Text.Trim();
        if (!string.Equals(common, treeCommon, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Integration tree repository mismatch.");
        return tx;
    }

    public static async Task<ManagedIntegrationTransaction> RecoverAsync(string journalPath, CancellationToken cancellationToken = default)
    {
        var tx = await LoadAsync(journalPath, cancellationToken);
        if (tx.Status is ManagedIntegrationStatus.Preparing or ManagedIntegrationStatus.Interrupted)
        {
            if (!Directory.Exists(tx.WorktreePath))
            {
                tx = tx with { Status = ManagedIntegrationStatus.Interrupted, Error = "Worktree allocation was interrupted; candidate retained. Prepare a new transaction." };
            }
            else
            {
                var conflicts = await Git(tx.WorktreePath, ["ls-files", "--unmerged", "-z"], cancellationToken);
                if (conflicts.Bytes.Length != 0)
                    tx = tx with { Status = ManagedIntegrationStatus.Conflict, Error = "Interrupted merge has unresolved index entries; retained for repair." };
                else
                {
                    var ancestor = await Git(tx.WorktreePath, ["merge-base", "--is-ancestor", tx.CandidateCommit, "HEAD"], cancellationToken, true);
                    if (ancestor.Code == 0 && (await Git(tx.WorktreePath, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], cancellationToken)).Bytes.Length == 0)
                        return await RefreshPreparedAsync(tx, cancellationToken);
                    tx = tx with { Status = ManagedIntegrationStatus.Interrupted, Error = "Incomplete merge retained; repair or prepare a new transaction. Fresh validation required." };
                }
            }
        }
        if (tx.Status == ManagedIntegrationStatus.Committing && tx.PreparedCommit is not null)
        {
            var integrated = await GetIntegratedCommitAsync(tx.RepositoryPath, cancellationToken);
            if (integrated is not null && (await Git(tx.RepositoryPath,
                ["merge-base", "--is-ancestor", tx.PreparedCommit, integrated], cancellationToken, true)).Code == 0)
                tx = tx with { Status = ManagedIntegrationStatus.Integrated };
        }
        if (tx.Status == ManagedIntegrationStatus.Publishing && await Head(tx.RepositoryPath, "HEAD", cancellationToken) == tx.PreparedCommit &&
            (await Git(tx.RepositoryPath, ["symbolic-ref", "--quiet", "HEAD"], cancellationToken)).Text.Trim() == tx.PublishTargetRef)
        {
            await RequireClean(tx.RepositoryPath, cancellationToken);
            tx = tx with { Status = ManagedIntegrationStatus.Published };
        }
        // Never infer trusted validation from serialized state or retry publication without fresh authority.
        await Save(tx);
        return tx;
    }

    internal static async Task RequireClean(string tree, CancellationToken ct,bool integrationTree=false)
    {
        var options=integrationTree?await ValidationGitOptions(tree,ct):[];
        if ((await Git(tree, [..options,"status", "--porcelain=v1", "-z", "--untracked-files=all"], ct)).Bytes.Length != 0)
            throw new InvalidOperationException("Index/worktree contains changes or untracked files; retained without mutation.");
    }
    internal static async Task<string[]> ValidationGitOptions(string integrationTree,CancellationToken ct)
    {
        var git=(await Git(integrationTree,["rev-parse","--absolute-git-dir"],ct)).Text.Trim();var exclude=Path.Combine(git,"fumo-shared-excludes");
        return File.Exists(exclude)?["-c","core.excludesFile="+exclude]:[];
    }
}
