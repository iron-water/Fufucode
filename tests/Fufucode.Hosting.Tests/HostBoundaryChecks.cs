using System.Diagnostics;
using Fufucode.Core.Automation.Harnesses;
using Fufucode.Core.Automation.Hosting;
using static Fufucode.Hosting.Tests.Verify;

namespace Fufucode.Hosting.Tests;

internal static class HostBoundaryChecks
{
    public static async Task Run(string root)
    {
        var directory = Path.Combine(root, "boundaries"); Directory.CreateDirectory(directory);
        // hold <counter> <seconds>: an extra argument here made the child exit on int.Parse at once.
        using var child = Fixture.Launch("--child", "hold", Path.Combine(directory, "child.log"), "30");
        try
        {
            await Fixture.AwaitStarted(Path.Combine(directory, "child.log"), child.Id);
            var start = new DateTimeOffset(child.StartTime.ToUniversalTime());
            Check(ProcessTree.Children(Environment.ProcessId).Contains(child.Id), "birth boundary uses an actual held child in the OS process tree");
            Check(!ProcessTree.ChildrenOfWriter(Environment.ProcessId, start.AddMinutes(1).ToUnixTimeMilliseconds(),
                new BirthProbe(child.Id, start)).Contains(child.Id), "a live process born before a recycled writer identity is not that writer's child");
            Check(ProcessTree.ChildrenOfWriter(Environment.ProcessId, start.AddMinutes(-1).ToUnixTimeMilliseconds(),
                new BirthProbe(child.Id, start)).Contains(child.Id), "a genuine surviving child born after its parent still blocks ownership");
            Check(ProcessTree.ChildrenOfWriter(Environment.ProcessId, start.AddMinutes(1).ToUnixTimeMilliseconds(),
                new BirthProbe(child.Id, null)).Contains(child.Id), "unverifiable child birth remains blocking instead of assuming it is old");
            Check(ProcessTree.ChildrenOfWriter(Environment.ProcessId, null, new BirthProbe(child.Id, start)).Contains(child.Id),
                "a legacy writer without birth evidence retains the conservative child fence");
        }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }

        var endpoint = Path.Combine(directory, "host.endpoint"); File.WriteAllText(endpoint, "12345");
        using (var writer = new FileStream(endpoint, FileMode.Open, FileAccess.Write, FileShare.Read))
            Check(HostClient.ReadEndpoint(endpoint) == 12345, "endpoint reader admits an existing publisher write handle without a sharing violation");
        File.WriteAllText(endpoint, "0"); Check(HostClient.ReadEndpoint(endpoint) is null, "endpoint rejects a zero port");
        File.WriteAllText(endpoint, "65536"); Check(HostClient.ReadEndpoint(endpoint) is null, "endpoint rejects an out-of-range port");
        File.WriteAllText(endpoint, "12345");
        using (var reader = new FileStream(endpoint, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await using var host = new BackgroundHost(new(Path.Combine(directory, "control.db"), Path.Combine(directory, "runs"), "boundary-host", endpoint));
            Check(await host.StartAsync() && HostClient.ReadEndpoint(endpoint) == host.Port, "actual host atomically replaces its endpoint while a prior reader holds the old file");
            await host.StopAsync();
            Check(HostClient.ReadEndpoint(endpoint) is null, "actual host stop removes publication without disturbing the old read handle");
        }

        // DisposeAsync 也必须走完释放：不能只取消循环而把槽位和 endpoint 留在“运行中”。
        var disposeEndpoint = Path.Combine(directory, "dispose-host.endpoint");
        var disposeDatabase = Path.Combine(directory, "dispose-control.db");
        await using (var host = new BackgroundHost(new(disposeDatabase, Path.Combine(directory, "dispose-runs"),
                         "dispose-boundary-host", disposeEndpoint)))
        {
            Check(await host.StartAsync(), "dispose fixture claims the host slot");
        }
        Check(!File.Exists(disposeEndpoint), "DisposeAsync without Stop still removes the endpoint file");
        using (var disposedStore = new Fufucode.Core.Automation.AutomationStore(disposeDatabase))
        {
            var disposedJournal = new HostJournal(disposedStore);
            Check(disposedJournal.SlotState(SystemProcessProbe.Shared) == HostSlotState.Stopped,
                "DisposeAsync marks the host slot as cleanly stopped");
        }
    }

    private sealed class BirthProbe(int childId, DateTimeOffset? birth) : IProcessProbe
    {
        public int CurrentPid => Environment.ProcessId;
        public ProcessFacts Probe(int pid) => pid == childId ? birth is { } time
            ? new(pid, ProcessLiveness.Alive, time) : ProcessFacts.Indeterminate(pid) : SystemProcessProbe.Shared.Probe(pid);
    }
}
