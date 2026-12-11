using System.Diagnostics;
using System.Text.Json;
using FuFuCode.Core.Automation;
using FuFuCode.Core.Backend;

// Real Git integration regression executable, deliberately independent of App/Kernel fixtures.
var root = Path.Combine(Environment.GetEnvironmentVariable("FUFUCODE_GIT_TEST_ROOT") ?? Path.Combine(AppContext.BaseDirectory, "git-test-evidence"), "managed-git-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var repo = Path.Combine(root, "repo");
Directory.CreateDirectory(repo);
var sandbox = Path.Combine(root, "sandbox");
Directory.CreateDirectory(sandbox);
var dataRoot = Path.Combine(root, "data");
var workspaces = new WorkspaceService(dataRoot);
async Task<string> Git(string tree, params string[] arguments)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = tree, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in arguments) start.ArgumentList.Add(a);
    using var p = Process.Start(start)!;
    var output = p.StandardOutput.ReadToEndAsync(); var error = p.StandardError.ReadToEndAsync();
    await p.WaitForExitAsync();
    if (p.ExitCode != 0) throw new Exception(await error);
    return (await output).Trim();
}
int assertions = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); assertions++; Console.WriteLine("PASS " + name); }
async Task Reject(Func<Task> action, string name) { try { await action(); } catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or IOException) { Check(true, name); return; } throw new Exception("Expected rejection: " + name); }

await Reject(() => workspaces.ForkAsync(new(repo, repo, Host: "test"), "HEAD"), "first writer cannot initialize a non-repository");
Check(!Directory.Exists(Path.Combine(repo, ".git")), "failed fork leaves non-repository untouched");
await Git(repo, "init", "-b", "main");
await Reject(() => workspaces.ForkAsync(new(repo, repo, Host: "test"), "HEAD"), "unborn HEAD needs an explicit committed baseline");
await Git(repo, "config", "user.name", "Git test"); await Git(repo, "config", "user.email", "test@localhost");
await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "base\n");
await File.WriteAllLinesAsync(Path.Combine(repo, "regions.txt"), Enumerable.Range(0, 60).Select(i => "line-" + i));
await Git(repo, "add", "."); await Git(repo, "commit", "-m", "base");
var baseline = await Git(repo, "rev-parse", "HEAD");
await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "private user edit\n");
await using (var solo = await workspaces.ForkAsync(new(repo, repo, Host: "test"), baseline))
{
    Check(solo.BaseCommit == baseline && (await File.ReadAllLinesAsync(Path.Combine(solo.Root, "base.txt"))).SequenceEqual(["base"]) &&
        await File.ReadAllTextAsync(Path.Combine(repo, "base.txt")) == "private user edit\n", "single owner gets its own committed baseline without touching user edits");
}
await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "base\n");

async Task<(WorkspaceView View, WorkspaceCandidate Candidate, byte[] Patch)> MakeCandidate(string commit, Func<string, Task> edit)
{
    var view = await workspaces.ForkAsync(new(repo, repo, Host: "test"), commit);
    await edit(view.Root);
    var published = await view.PublishAsync();
    var candidate = await WorkspaceCandidate.CreateAsync(repo, published, Path.Combine(sandbox, "idx-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
    return (view, candidate, published.Patch);
}

var a = await MakeCandidate(baseline, async dir =>
{
    await File.WriteAllTextAsync(Path.Combine(dir, "a.txt"), "a\n");
    await File.WriteAllBytesAsync(Path.Combine(dir, "binary.dat"), [0, 255, 10, 0]);
});
var b = await MakeCandidate(baseline, dir => File.WriteAllTextAsync(Path.Combine(dir, "b.txt"), "b\n"));
Check(a.Candidate.Commit.Length == 40 && a.Candidate.Reference.StartsWith("refs/fumo/candidates/", StringComparison.Ordinal), "candidate is durable commit/ref");
Check(await Git(repo, "status", "--porcelain") == "", "capture leaves user tree clean");
using (var stopped = new CancellationTokenSource())
{
    stopped.Cancel();
    try { await ManagedGitIntegration.PrepareAsync(repo, a.View.BaseCommit, a.Candidate.Commit, a.Candidate.Reference, a.Patch, sandbox, stopped.Token); throw new Exception("Cancellation expected"); }
    catch (OperationCanceledException) { Check(Directory.Exists(a.View.Root), "stopped prepare preserves candidate and execution tree"); }
}
var ta = await ManagedGitIntegration.PrepareAsync(repo, a.View.BaseCommit, a.Candidate.Commit, a.Candidate.Reference, a.Patch, sandbox);
Check(ta.Status == ManagedIntegrationStatus.Prepared, "prepare independent tree");
await File.WriteAllTextAsync(ta.JournalPath, JsonSerializer.Serialize(ta with { Status = ManagedIntegrationStatus.Preparing, PreparedCommit = null }));
ta = await ManagedGitIntegration.RecoverAsync(ta.JournalPath);
Check(ta.Status == ManagedIntegrationStatus.Prepared && ta.PreparedCommit is not null, "interrupted prepare reconciles merged version without validation authority");
Check(await ManagedGitIntegration.GetIntegratedCommitAsync(repo) is null, "prepare does not advance integrated ref");
await Reject(() => ManagedGitIntegration.CommitAsync(ta, ta.PreparedCommit!, false), "validation authority required");
await Reject(() => ManagedGitIntegration.CommitAsync(ta, baseline, true), "validation version bound");
ta = await ManagedGitIntegration.CommitAsync(ta, ta.PreparedCommit!, true);
await File.WriteAllTextAsync(ta.JournalPath, JsonSerializer.Serialize(ta with { Status = ManagedIntegrationStatus.Committing }));
Check((await ManagedGitIntegration.RecoverAsync(ta.JournalPath)).Status == ManagedIntegrationStatus.Integrated, "commit interruption reconciliation");
Check((await ManagedGitIntegration.CommitAsync(ta, ta.PreparedCommit!, true)).Status == ManagedIntegrationStatus.Integrated, "commit retry idempotent");
Check(await Git(repo, "rev-parse", "HEAD") == baseline, "commit does not publish");
var tb = await ManagedGitIntegration.PrepareAsync(repo, b.View.BaseCommit, b.Candidate.Commit, b.Candidate.Reference, b.Patch, sandbox);
await File.WriteAllTextAsync(Path.Combine(tb.WorktreePath, "unverified.txt"), "mutation");
await Reject(() => ManagedGitIntegration.CommitAsync(tb, tb.PreparedCommit!, true), "integration untracked changes invalidate validation");
File.Delete(Path.Combine(tb.WorktreePath, "unverified.txt"));
var checkedOutIntegrated = Path.Combine(root, "checked-out-integrated");
await Git(repo, "worktree", "add", checkedOutIntegrated, "autodev/integrated");
await Reject(() => ManagedGitIntegration.CommitAsync(tb, tb.PreparedCommit!, true), "checked-out managed ref cannot desynchronize live worktree");
await Git(repo, "worktree", "remove", checkedOutIntegrated);
Check(File.Exists(Path.Combine(tb.WorktreePath, "a.txt")) && File.Exists(Path.Combine(tb.WorktreePath, "b.txt")), "stale-base candidates three-way merge");
Check((await File.ReadAllBytesAsync(Path.Combine(tb.WorktreePath, "binary.dat"))).SequenceEqual(new byte[] { 0, 255, 10, 0 }), "binary preserved");
tb = await ManagedGitIntegration.CommitAsync(tb, tb.PreparedCommit!, true);
await using (var child = await workspaces.ForkAsync(new(repo, repo, Host: "test"), tb.PreparedCommit!))
    Check(File.Exists(Path.Combine(child.Root, "a.txt")) && File.Exists(Path.Combine(child.Root, "b.txt")), "downstream inherits integrated code");
await Reject(() => ManagedGitIntegration.PublishAsync(tb, false, baseline), "separate publication authorization");
await Git(repo, "checkout", "-b", "same-head-unapproved");
await Reject(() => ManagedGitIntegration.PublishAsync(tb, true, baseline, expectedTargetReference: "refs/heads/main"), "same-HEAD branch switch cannot redirect approved publication");
Check(await Git(repo, "rev-parse", "HEAD") == baseline, "unapproved publication branch remains unchanged");
await Git(repo, "checkout", "main");
await File.WriteAllTextAsync(Path.Combine(repo, "private.txt"), "private");
await Reject(() => ManagedGitIntegration.PublishAsync(tb, true, baseline), "untracked blocks publication");
await using (var dirtyChild = await workspaces.ForkAsync(new(repo, repo, Host: "test"), tb.PreparedCommit!))
    Check(File.Exists(Path.Combine(dirtyChild.Root, "b.txt")), "explicit base independent of dirty main");
File.Delete(Path.Combine(repo, "private.txt"));
await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "dirty\n");
await Git(repo, "add", "base.txt");
await Reject(() => ManagedGitIntegration.PublishAsync(tb, true, baseline), "dirty index blocks publication");
await File.WriteAllTextAsync(Path.Combine(repo, "base.txt"), "base\n"); await Git(repo, "add", "base.txt");
tb = await ManagedGitIntegration.PublishAsync(tb, true, baseline);
Check(await Git(repo, "status", "--porcelain") == "" && File.Exists(Path.Combine(repo, "b.txt")), "native ff synchronizes index and worktree");
Check((await ManagedGitIntegration.PublishAsync(tb, true, baseline)).Status == ManagedIntegrationStatus.Published, "publication retry idempotent");
var interrupted = tb with { Status = ManagedIntegrationStatus.Publishing };
await File.WriteAllTextAsync(tb.JournalPath, JsonSerializer.Serialize(interrupted));
Check((await ManagedGitIntegration.RecoverAsync(tb.JournalPath)).Status == ManagedIntegrationStatus.Published, "publication interruption reconciliation");
var regionLeft = await MakeCandidate(tb.PreparedCommit!, async dir =>
{
    var lines = await File.ReadAllLinesAsync(Path.Combine(dir, "regions.txt")); lines[2] = "left-change";
    await File.WriteAllLinesAsync(Path.Combine(dir, "regions.txt"), lines);
});
var regionRight = await MakeCandidate(tb.PreparedCommit!, async dir =>
{
    var lines = await File.ReadAllLinesAsync(Path.Combine(dir, "regions.txt")); lines[55] = "right-change";
    await File.WriteAllLinesAsync(Path.Combine(dir, "regions.txt"), lines);
});
var leftMerged = await ManagedGitIntegration.PrepareAsync(repo, regionLeft.View.BaseCommit, regionLeft.Candidate.Commit, regionLeft.Candidate.Reference, regionLeft.Patch, sandbox);
await ManagedGitIntegration.CommitAsync(leftMerged, leftMerged.PreparedCommit!, true);
var rightMerged = await ManagedGitIntegration.PrepareAsync(repo, regionRight.View.BaseCommit, regionRight.Candidate.Commit, regionRight.Candidate.Reference, regionRight.Patch, sandbox);
Check(rightMerged.Status == ManagedIntegrationStatus.Prepared && File.ReadAllText(Path.Combine(rightMerged.WorktreePath, "regions.txt")).Contains("left-change") &&
    File.ReadAllText(Path.Combine(rightMerged.WorktreePath, "regions.txt")).Contains("right-change"), "same-file disjoint regions merge natively without repair coordination");
await Reject(() => ManagedGitIntegration.CommitAsync(rightMerged, rightMerged.PreparedCommit!, true, currentAuthorization: () => false), "revoked live authority blocks integrated ref update");
var c = await MakeCandidate(tb.PreparedCommit!, dir => File.WriteAllTextAsync(Path.Combine(dir, "base.txt"), "c\n"));
var d = await MakeCandidate(tb.PreparedCommit!, dir => File.WriteAllTextAsync(Path.Combine(dir, "base.txt"), "d\n"));
var tc = await ManagedGitIntegration.PrepareAsync(repo, c.View.BaseCommit, c.Candidate.Commit, c.Candidate.Reference, c.Patch, sandbox);
tc = await ManagedGitIntegration.CommitAsync(tc, tc.PreparedCommit!, true);
var td = await ManagedGitIntegration.PrepareAsync(repo, d.View.BaseCommit, d.Candidate.Commit, d.Candidate.Reference, d.Patch, sandbox);
Check(td.Status == ManagedIntegrationStatus.Conflict && Directory.Exists(td.WorktreePath), "conflict tree retained");
Check((await ManagedGitIntegration.LoadAsync(td.JournalPath)).Status == ManagedIntegrationStatus.Conflict, "conflict journal recoverable");
await File.WriteAllTextAsync(Path.Combine(td.WorktreePath, "base.txt"), "resolved\n");
await Git(td.WorktreePath, "add", "."); await Git(td.WorktreePath, "-c", "user.name=test", "-c", "user.email=test@localhost", "commit", "-m", "resolve");
td = await ManagedGitIntegration.RefreshPreparedAsync(td);
Check(td.Status == ManagedIntegrationStatus.Prepared, "resolved merge requires fresh version validation");
await Git(td.WorktreePath, "-c", "user.name=test", "-c", "user.email=test@localhost", "commit", "--allow-empty", "-m", "drift");
await Reject(() => ManagedGitIntegration.CommitAsync(td, td.PreparedCommit!, true), "integration HEAD drift blocks stale validation");
var integratedBeforeReplay = await ManagedGitIntegration.GetIntegratedCommitAsync(repo);
await ManagedGitIntegration.CommitAsync(ta, ta.PreparedCommit!, true);
Check(await ManagedGitIntegration.GetIntegratedCommitAsync(repo) == integratedBeforeReplay, "completed ancestor transaction replay is idempotent and never rolls back newer integrated work");
await File.WriteAllTextAsync(Path.Combine(repo, "external.txt"), "external\n"); await Git(repo, "add", "."); await Git(repo, "commit", "-m", "external advance");
await Reject(() => ManagedGitIntegration.PublishAsync(tc, true, tb.PreparedCommit!), "user HEAD drift preserved");
Check(File.Exists(Path.Combine(repo, "external.txt")), "user drift code retained");
foreach (var view in new[] { a.View, b.View, regionLeft.View, regionRight.View, c.View, d.View }) await view.DisposeAsync();
Console.WriteLine($"PASS {assertions} real-Git assertions; retained evidence {root}");
