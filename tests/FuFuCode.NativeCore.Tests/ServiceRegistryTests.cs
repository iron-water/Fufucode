using System.Reflection;
using System.Runtime.Loader;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Services;

namespace FuFuCode.NativeCore.Tests;

internal static class ServiceRegistryTests
{
    private sealed record Source(string Name);
    private sealed record Derived(string Name);
    private sealed record Top(string Name);
    public static async Task RunAsync(Checks checks)
    {
        await using var registry = new KernelServices();
        var trace = new List<string>();
        await using var top = await registry.RegisterAsync(new("top", [new(typeof(Top))], [typeof(Derived)], [], (s, _) =>
        {
            s.Provide(new Top(s.Get<Derived>()!.Name)); s.OnDispose(() => { trace.Add("top"); return ValueTask.CompletedTask; });
            return ValueTask.CompletedTask;
        }));
        await using var derived = await registry.RegisterAsync(new("derived", [new(typeof(Derived))], [typeof(Source)], [], (s, _) =>
        {
            s.Provide(new Derived(s.Get<Source>()!.Name)); s.OnDispose(() => { trace.Add("derived"); return ValueTask.CompletedTask; });
            return ValueTask.CompletedTask;
        }));
        checks.Check(registry.Status.All(s => s.State == ModuleState.Waiting), "必需依赖未到时不激活");
        await using var source = await registry.ProvideAsync(new Source("A"));
        checks.Equal("A", registry.Get<Top>()!.Name, "服务出现后按拓扑激活");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = registry.Call<Top, bool>(async (_, ct) =>
        { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; } return false; }).AsTask();
        await entered.Task;
        await using (await registry.ProvideAsync(new Source("B")))
        {
            checks.Check(await inFlight && trace.SequenceEqual(["top", "derived"]) && registry.Get<Top>()!.Name == "B", "替换先取消在途调用、逆序释放，再启用下游");
        }
        checks.Equal("A", registry.Get<Top>()!.Name, "独占服务撤回后恢复上层依赖");
        await checks.ThrowsAsync<InvalidOperationException>(() => registry.RegisterAsync(new("cycle", [new(typeof(Source))], [typeof(Top)], [],
            (_, _) => ValueTask.CompletedTask)).AsTask(), "循环依赖不改变现有服务图");
        await using var bad = await registry.RegisterAsync(new("bad", [], [], [], (_, _) => throw new InvalidOperationException("fixture")));
        checks.Check(registry.Status.Single(n => n.Id == "bad").Error == "fixture" && registry.Get<Top>()!.Name == "A", "单插件激活失败隔离");

        var seen = new List<int>();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Events.Faulted += _ => failed.TrySetResult();
        await using var faulty = registry.Events.On<int>((_, _) => throw new InvalidOperationException("fixture"));
        var subscriber = await registry.RegisterAsync(new("subscriber", [], [], [], (s, _) =>
        { s.On<int>((x, _) => { seen.Add(x); if (x == 3) signal.TrySetResult(); return ValueTask.CompletedTask; }); return ValueTask.CompletedTask; }));
        foreach (int i in new[] {1, 2, 3}) registry.Events.Publish(i);
        await Task.WhenAll(signal.Task, failed.Task).WaitAsync(TimeSpan.FromSeconds(5));
        await subscriber.DisposeAsync(); registry.Events.Publish(4);
        checks.Check(seen.SequenceEqual([1, 2, 3]), "发布者保序、订阅错误隔离、释放后不再接收");

        var one = new AssemblyLoadContext("first", true); var two = new AssemblyLoadContext("second", true);
        try
        {
            Type In(AssemblyLoadContext alc) => alc.LoadFromAssemblyPath(typeof(ServiceRegistryTests).Assembly.Location).GetType(typeof(AlcServiceFixture).FullName!)!;
            var provider = (IAsyncDisposable)In(one).GetMethod(nameof(AlcServiceFixture.Install))!.Invoke(null, [registry])!;
            try { checks.Check((bool)In(two).GetMethod(nameof(AlcServiceFixture.Read))!.Invoke(null, [registry])!, "两个可回收 ALC 使用同一个宿主契约互通"); }
            finally { await provider.DisposeAsync(); }
        }
        finally { one.Unload(); two.Unload(); }
    }
}

public static class AlcServiceFixture
{
    private sealed class Reader : IContextRenderer
    { public IReadOnlyList<PureAgentMessage> Render(IReadOnlyList<KernelEvent> events) => [new(PureAgentRole.User, "ALC")]; }
    public static IAsyncDisposable Install(KernelServices services) => services.ProvideAsync<IContextRenderer>(new Reader()).AsTask().GetAwaiter().GetResult();
    public static bool Read(KernelServices services) => services.Get<IContextRenderer>()?.Render([]).Single().Content == "ALC";
}
