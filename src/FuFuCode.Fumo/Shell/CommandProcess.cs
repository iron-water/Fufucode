using System.Diagnostics;

namespace FuFuCode.Core.Backend;

/// <summary>启动器必须返回真实进程句柄；保持两个输出流独立，便于取消后排空和查询退出码。</summary>
public interface ICommandProcess : IDisposable
{
    int Id { get; }
    int ExitCode { get; }
    bool HasExited { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task WaitForExitAsync(CancellationToken token);
    void Kill();
}

public interface ISandboxExecutionService
{
    string ProviderId { get; }
    ValueTask<ICommandProcess> StartAsync(ProcessStartInfo start, CancellationToken token);
}

internal sealed class LocalCommandProcess(Process child) : ICommandProcess
{
    internal static ValueTask<ICommandProcess> Start(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) return ValueTask.FromResult(WindowsJobProcess.Start(start));
        return ValueTask.FromResult<ICommandProcess>(new LocalCommandProcess(Process.Start(start) ?? throw new IOException("系统未返回进程句柄。")));
    }
    public int Id => child.Id;
    public int ExitCode => child.ExitCode;
    public bool HasExited => child.HasExited;
    public StreamReader StandardOutput => child.StandardOutput;
    public StreamReader StandardError => child.StandardError;
    public Task WaitForExitAsync(CancellationToken token) => child.WaitForExitAsync(token);
    public void Kill() => child.Kill(entireProcessTree: true);
    public void Dispose()
    {
        try { child.StandardOutput.Dispose(); } catch { }
        try { child.StandardError.Dispose(); } catch { }
        child.Dispose();
    }
}
