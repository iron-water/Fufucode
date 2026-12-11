using System;
using System.Threading.Tasks;

namespace FuFuCode.App.Infrastructure;

/// <summary>不访问真实剪贴板的实现（自测用）：记录最后一次复制的文本。</summary>
public sealed class RecordingClipboardService : IClipboardService
{
    public string? LastCopied { get; private set; }

    public Task SetTextAsync(string text)
    {
        LastCopied = text;
        return Task.CompletedTask;
    }
}

/// <summary>同步刷新：立即执行。仅用于无头自测等需要确定性顺序的场景。</summary>
public sealed class SynchronousRefreshScheduler : IRefreshScheduler
{
    public static readonly SynchronousRefreshScheduler Instance = new();

    public void Schedule(Action action) => action();
}
