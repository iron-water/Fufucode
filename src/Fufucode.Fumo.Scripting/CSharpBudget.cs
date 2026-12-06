using System.Diagnostics;

namespace Fufucode.Core.Backend;

/// <summary>只供编译器改写后的代码调用。方言不允许源代码访问这个类型。</summary>
public static class CSharpBudget
{
    private sealed class Budget(ScriptLimits limits, CancellationToken token)
    { public ScriptLimits Limits = limits; public CancellationToken Token = token; public int Steps, Depth; public long Started = Stopwatch.GetTimestamp(); }
    private sealed class Lease(Action release) : IDisposable { public void Dispose() => release(); }
    private static readonly AsyncLocal<Budget?> Slot = new();
    internal static IDisposable Begin(ScriptLimits limits, CancellationToken token)
    { var prior = Slot.Value; Slot.Value = new(limits, token); return new Lease(() => Slot.Value = prior); }
    public static void Step()
    {
        var b = Slot.Value ?? throw new InvalidOperationException("没有调用预算。"); b.Token.ThrowIfCancellationRequested();
        if (++b.Steps > b.Limits.Statements || Stopwatch.GetElapsedTime(b.Started).TotalMilliseconds > b.Limits.Milliseconds)
            throw new TimeoutException("C# 调用预算耗尽。");
    }
    public static IDisposable Enter()
    { Step(); var b = Slot.Value!; if (++b.Depth > b.Limits.Depth) throw new InvalidOperationException("C# 递归深度超限。"); return new Lease(() => b.Depth--); }
}
