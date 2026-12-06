using System.Diagnostics;
using System.Text.Json;
using Fufucode.Core.Backend;

// Same deterministic input for before/after binaries. Production rotation threshold, no prewarming,
// and no background disposal competing with a timed fork. Output one JSON record per measurement.
internal static class WorkspaceHotPaths
{
    internal static async Task Run(string drive, int files, int runs, string shape)
    {
        if (!DevDriveSupport.Probe(drive).Supported || files is < 1 or > 300_000 || runs is < 1 or > 20 || shape is not ("deep" or "wide"))
            throw new ArgumentException("Expected: --workspace-hotpaths <Dev Drive> <1..300000 files> <1..20 samples> [deep|wide]");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(drive), "fumo-bench-" + Guid.NewGuid().ToString("N")));
        try
        {
            var repo = root.CreateSubdirectory("source").FullName;
            var data = root.CreateSubdirectory("data").FullName;
            var parent = shape == "deep" ? Path.Combine(repo, "src", "pkg", "lib", "modules", "files") : Path.Combine(repo, "files");
            var groups = Enumerable.Range(0, (files + 499) / 500).Select(g => Directory.CreateDirectory(Path.Combine(parent, g.ToString())).FullName).ToArray();
            Parallel.For(0, files, i =>
            {
                var bytes = new byte[i % 1000 == 0 ? 262144 : i % 23 == 0 ? 8192 : 100];
                BitConverter.TryWriteBytes(bytes.AsSpan(), i);
                File.WriteAllBytes(Path.Combine(groups[i / 500], i + ".bin"), bytes);
            });
            await WorkspaceScenarios.Git(repo, "init", "-q");
            await WorkspaceScenarios.Git(repo, "config", "core.autocrlf", "false");
            await WorkspaceScenarios.Git(repo, "add", "-A");
            await WorkspaceScenarios.Git(repo, "commit", "-qm", "hotpath fixture");
            var commit = await WorkspaceScenarios.Git(repo, "rev-parse", "HEAD");
            WorkspacePool.Configure(data, new(Root: Path.Combine(root.FullName, "pool")));
            var service = new WorkspaceService(data);
            var request = new WorkspaceRequest(repo, repo, Host: "benchmark");
            for (var i = 0; i <= runs; i++)
            {
                var clock = Stopwatch.StartNew();
                await using (var view = await service.ForkAsync(request, commit))
                {
                    var totalMs = clock.Elapsed.TotalMilliseconds;
                    using var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(service.Pool.Bases, view.Record.Materialization.BaseKey![..10], "entry.json")));
                    Emit(i == 0 ? "cold-fork" : "cached-fork", i, totalMs, meta.RootElement.GetProperty("cloneSeconds").GetDouble() * 1000);
                    if (i == 0)
                    {
                        var history = new ShadowGitHistory(view.Root, data);
                        await history.CheckpointAsync(default);
                        for (int j = 1; j <= runs; j++)
                        {
                            await File.WriteAllTextAsync(Path.Combine(view.Root, "edit.txt"), j.ToString());
                            clock.Restart(); await history.CheckpointAsync(default); Emit("edited-checkpoint", j, clock.Elapsed.TotalMilliseconds);
                            clock.Restart(); await history.CheckpointAsync(default); Emit("clean-checkpoint", j, clock.Elapsed.TotalMilliseconds);
                        }
                    }
                }
                await WaitEmpty(service.Pool.Trash);
                await WaitEmpty(Path.Combine(data, "workspace-history-trash"));
            }
            void Emit(string kind, int sample, double ms, double? cloneMs = null) =>
                Console.WriteLine(JsonSerializer.Serialize(new { kind, shape, files, sample, ms, cloneMs }));
        }
        finally { WorkspaceScenarios.Clean(root); }
    }

    private static async Task WaitEmpty(string dir)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        while (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) await Task.Delay(25, timeout.Token);
    }
}
