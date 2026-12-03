using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core.Backend;

internal static class WorkspaceBench
{
    internal static async Task Run(WorkspaceService service, string repo, string[] args)
    {
        bool quick = args.Contains("--quick"); int repetitions = quick ? 2 : 20; var ct = CancellationToken.None;
        var output = new List<object>(); var data = service.Pool.DataRoot; var drive = new DriveInfo(Path.GetPathRoot(service.Pool.Root)!);
        var files = Directory.CreateDirectory(Path.Combine(repo, "files")).FullName;
        var build = Path.Combine(repo, "Fixture.csproj"); File.WriteAllText(build, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"); File.WriteAllText(Path.Combine(repo, "Fixture.cs"), "class Fixture { }");
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "bin/\nobj/\n"); int previous = 0;
        foreach (int n in quick ? new[] { 100 } : new[] { 10_000, 100_000, 300_000 })
        {
            Parallel.For(previous, n, i => { var p = Directory.CreateDirectory(Path.Combine(files, (i / 1000).ToString())).FullName; File.WriteAllBytes(Path.Combine(p, i + ".txt"), new byte[i % 1000 == 0 ? 262144 : i % 23 == 0 ? 8192 : 100]); }); previous = n;
            await WorkspaceScenarios.Git(repo, "add", "-A"); await WorkspaceScenarios.Git(repo, "commit", "-qm", "benchmark " + n);
            var request = new WorkspaceRequest(repo, repo, Host: "benchmark"); var basis = await WorkspaceScenarios.Git(repo, "rev-parse", "HEAD");
            Console.WriteLine($"BENCH {n} files: fork x{repetitions}");
            foreach (int kib in !quick && n == 10_000 ? new[] { 0, 4, 16, 64, 128, 256 } : new[] { 0 })
            {
                WorkspacePool.Configure(data, service.Pool.Options with { SmallFileBytes = kib * 1024 }); service = new(data);
                for (int run = 0; run < (kib == 0 ? repetitions : 2); run++)
                { var watch = Stopwatch.StartNew(); await using var v = await service.ForkAsync(request, basis); var sample = new { kind = "fork", n, kib, run, ms = watch.Elapsed.TotalMilliseconds }; output.Add(sample); Console.WriteLine(JsonSerializer.Serialize(sample)); }
            }
            if (n > 10_000) continue; // Vary file count for forks; use one fixed tree for the other independent comparisons.
            WorkspacePool.Configure(data, service.Pool.Options with { SmallFileBytes = 0 }); service = new(data);
            foreach (int changed in quick ? new[] { 10 } : new[] { 10, 100, 1000 })
            { for (int j = 0; j < changed; j++) File.AppendAllText(Path.Combine(files, (j / 1000).ToString(), j + ".txt"), "x"); await WorkspaceScenarios.Git(repo, "add", "files"); await WorkspaceScenarios.Git(repo, "commit", "-qm", "delta"); var watch = Stopwatch.StartNew(); await using var v = await service.ForkAsync(request, "HEAD"); output.Add(new { kind = "derived", n, changed, ms = watch.Elapsed.TotalMilliseconds }); }
            await using (var v = await service.ForkAsync(request, "HEAD"))
            {
                var history = new ShadowGitHistory(v.Root, data); await history.CheckpointAsync(ct);
                foreach (int edits in new[] { 1, 10, 50 }) { for (int j = 0; j < edits; j++) File.AppendAllText(Path.Combine(v.Root, "files", "0", j + ".txt"), "y"); var t = Stopwatch.StartNew(); await history.CheckpointAsync(ct); output.Add(new { kind = "checkpoint", n, edits, ms = t.Elapsed.TotalMilliseconds }); }
                foreach (var dir in new[] { repo, v.Root }) for (int j = 0; j < (quick ? 1 : 5); j++) { var t = Stopwatch.StartNew(); var p = new ProcessStartInfo("dotnet") { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true }; p.ArgumentList.Add("build"); p.ArgumentList.Add("Fixture.csproj"); p.ArgumentList.Add("--artifacts-path"); p.ArgumentList.Add(Path.Combine(data, "bench-build", dir == repo ? "source" : "view")); using var child = Process.Start(p)!; await child.StandardOutput.ReadToEndAsync(); await child.WaitForExitAsync(); if (child.ExitCode != 0) throw new IOException("benchmark build failed"); output.Add(new { kind = "build", location = dir == repo ? "source" : "view", run = j, ms = t.Elapsed.TotalMilliseconds }); }
            }
            var free = drive.AvailableFreeSpace; for (int j = 0; j < (quick ? 2 : 100); j++) { await using var v = await service.ForkAsync(request, "HEAD"); }
            output.Add(new { kind = "volume", n, tasks = quick ? 2 : 100, bytes = free - drive.AvailableFreeSpace });
        }
        Console.WriteLine(JsonSerializer.Serialize(output));
    }
}
