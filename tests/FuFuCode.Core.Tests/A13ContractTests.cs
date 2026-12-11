using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;

/// <summary>
/// A13 contract package: read-only session project metadata and read-only diff hunks.
/// </summary>
internal static class A13ContractTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    private static string Scratch(string root, string tag) =>
        Path.Combine(root, "tmp", "a13-" + tag + "-" + Guid.NewGuid().ToString("N"));

    public static async Task RunAsync(string root)
    {
        SessionProjectMetadata(root);
        await DiffAsync(root);
    }

    // -------------------------------------------------- ③ sessions project metadata

    private static void SessionProjectMetadata(string root)
    {
        var layout = new AppDataLayout(Scratch(root, "project"));
        Directory.CreateDirectory(layout.Root);
        var project = Path.Combine(layout.Root, "work");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        Check(metadata.TryGetProject(project) is null,
            "A13 sessions project: listing a project does not register it as a side effect");
        var created = metadata.GetOrCreateProject(project);
        Check(metadata.TryGetProject(project)?.Id == created.Id,
            "A13 sessions project: a registered project is found read-only afterwards");
        var canonical = AppDataLayout.NormalizeProjectPath(project + Path.DirectorySeparatorChar);
        Check(canonical == created.Path, "A13 sessions project: the stored path is the normalized canonical form");
        var session = metadata.CreateSession(created, "named");
        Check(metadata.ListSessions(created.Id).Single().Id == session.Id,
            "A13 sessions project: sessions are listed per project id");
    }

    // ------------------------------------------------------------- ④ read-only diff

    private static async Task DiffAsync(string root)
    {
        var work = Scratch(root, "diff");
        Directory.CreateDirectory(work);
        if (await RunGit(work, ["init", "-q"]) != 0) { Console.WriteLine("SKIP A13 diff: git unavailable"); return; }
        await RunGit(work, ["config", "user.email", "fixture@example.test"]);
        await RunGit(work, ["config", "user.name", "fixture"]);
        var file = Path.Combine(work, "a.txt");
        await File.WriteAllTextAsync(file, "one\ntwo\nthree\nfour\nfive\n");
        await RunGit(work, ["add", "a.txt"]);
        await RunGit(work, ["commit", "-q", "-m", "base"]);
        await File.WriteAllTextAsync(file, "one\nTWO\nthree\nfour\nfive\nsix\n");

        var diff = await DiffQuery.FileAsync(work, "a.txt");
        Check(diff.Error is null && diff.Hunks.Count == 1 && diff.IsBinary == false,
            "A13 diff: a modified file yields one parsed hunk");
        var hunk = diff.Hunks[0];
        Check(hunk.OldStart == 1 && hunk.NewStart == 1 && hunk.Lines.Any(l => l.Kind == '+' && l.Text == "TWO") &&
            hunk.Lines.Any(l => l.Kind == '-' && l.Text == "two") &&
            hunk.Lines.Any(l => l.Kind == ' ' && l.Text == "one"),
            "A13 diff: hunk header and added/removed/context lines are classified");
        var narrow = await DiffQuery.FileAsync(work, "a.txt", contextLines: 0);
        Check(narrow.Hunks.Count == 2 && narrow.Hunks.Sum(h => h.Lines.Count) < hunk.Lines.Count,
            "A13 diff: a smaller context produces fewer context lines, never different content");
        var bounded = await DiffQuery.FileAsync(work, "a.txt", maximumLines: 2);
        Check(bounded.Truncated && bounded.Hunks.Sum(h => h.Lines.Count) == 2,
            "A13 diff: the line budget truncates and says so");
        var escaped = await DiffQuery.FileAsync(work, ".." + Path.DirectorySeparatorChar + "outside.txt");
        Check(escaped.Error == "path-escapes-project" && escaped.Hunks.Count == 0,
            "A13 diff: a path outside the project is refused");
        try { await DiffQuery.FileAsync(work, "a.txt", contextLines: 500); throw new Exception("A13 huge context accepted"); }
        catch (ArgumentOutOfRangeException) { Console.WriteLine("PASS A13 diff: an unbounded context request is refused"); }

        var report = await ChangeRangeQuery.WorkspaceAsync(work);
        var changed = report.Files.Single(f => f.Path == "a.txt");
        Check(report.Available && changed.AddedLines == 2 && changed.RemovedLines == 1,
            "A13 diff: per-file added and removed line counts come from git numstat");

        var plain = Path.Combine(Path.GetTempPath(), "fufucode-a13-nogit-" + Guid.NewGuid().ToString("N"));
        await RunGit(work, ["add", "a.txt"]);
        await File.WriteAllTextAsync(file, "final\n");
        var staged = await DiffQuery.FileAsync(work, "a.txt");
        Check(staged.Hunks.SelectMany(h => h.Lines).Any(l => l.Kind == '-' && l.Text == "one") &&
              staged.Hunks.SelectMany(h => h.Lines).Any(l => l.Kind == '+' && l.Text == "final"),
            "A13 diff: staged and unstaged edits compare HEAD to the actual current file");
        await File.WriteAllTextAsync(Path.Combine(work, "untracked.txt"), "new content\n");
        var untracked = await DiffQuery.FileAsync(work, "untracked.txt");
        Check(untracked.Error is null && untracked.Hunks.SelectMany(h => h.Lines).Any(l => l.Kind == '+' && l.Text == "new content"),
            "A13 diff: an untracked file exposes real additions");
        await File.WriteAllBytesAsync(Path.Combine(work, "untracked.bin"), [0, 1, 2, 3]);
        var binary = await DiffQuery.FileAsync(work, "untracked.bin");
        Check(binary.Error is null && binary.IsBinary == true && binary.Hunks.Count == 0,
            "A13 diff: an untracked binary is not mislabeled as an empty text diff");
        Directory.CreateDirectory(plain);
        var none = await DiffQuery.FileAsync(plain, "a.txt");
        Check(none.Error == "not-a-git-worktree", "A13 diff: a non-git directory reports why it has no diff");
    }

    private static async Task<int> RunGit(string directory, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await output; await error;
        return process.ExitCode;
    }

}
