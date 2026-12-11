namespace FuFuCode.Core.Backend;

public sealed record WorkspaceCandidate(string Commit, string Reference)
{
    public static async Task<WorkspaceCandidate> CreateAsync(string repository, GitCandidate candidate, string indexDirectory, CancellationToken ct)
    {
        var basis = WorkspaceGit.Oid(candidate.BaseCommit);
        WorkspaceFiles.NoLinks(indexDirectory); Directory.CreateDirectory(indexDirectory);
        var index = Path.Combine(indexDirectory, Guid.NewGuid().ToString("N"));
        var reference = "refs/fumo/candidates/" + Guid.NewGuid().ToString("N");
        try
        {
            await WorkspaceGit.Run(null, repository, ["read-tree", basis], ct, index);
            if (candidate.Patch.Length != 0) await WorkspaceGit.Run(null, repository, ["apply", "--cached", "--binary", "--whitespace=nowarn", "-"], ct, index, candidate.Patch);
            var tree = System.Text.Encoding.UTF8.GetString(await WorkspaceGit.Run(null, repository, ["write-tree"], ct, index)).Trim();
            var sha = WorkspaceGit.Oid(await WorkspaceGit.Text(null, repository, ["commit-tree", tree, "-p", basis, "-m", "FUMO task candidate"], ct));
            var diff = await WorkspaceGit.Run(null, repository, ["diff", .. WorkspaceGit.DiffArgs, basis, sha, "--"], ct);
            if (!diff.AsSpan().SequenceEqual(candidate.Patch)) throw new InvalidDataException("补丁与候选提交不一致。");
            await WorkspaceGit.Run(null, repository, ["update-ref", reference, sha, new string('0', sha.Length)], ct);
            return new(sha, reference);
        }
        finally { File.Delete(index); File.Delete(index + ".lock"); }
    }
}
