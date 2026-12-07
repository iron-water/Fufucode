using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Cli;

/// <summary>CLI 进程唯一的扩展运行时：第一次打开会话时启动，之后只切项目；进程结束时释放。</summary>
internal static class CliExtensionHost
{
    private static ExtensionRuntime? s_runtime;

    /// <summary>启动（或切换项目）并把扩展后端、工具与提示接到会话管理器。</summary>
    public static async Task<ExtensionRuntime> BindAsync(PersistentSessionManager manager, string projectPath,
        CancellationToken cancellationToken, string? checkpointsMode = null)
    {
        var runtime = s_runtime;
        if (runtime is null)
        {
            runtime = s_runtime = new ExtensionRuntime(new() { DataRoot = manager.Layout.Root, Face = ExtensionFaces.Cli });
            await runtime.StartAsync(projectPath, cancellationToken);
        }
        else
        {
            await runtime.SetProjectAsync(projectPath);
        }
        foreach (var status in runtime.List().Where(s => s.Phase == ExtensionPhase.Failed))
            await Console.Error.WriteLineAsync($"[扩展 {status.Id}] {status.Error}");
        manager.Backends = runtime.Backends;
        manager.BindKernel = (project, _) => runtime.Bind(new KernelHost("cli", project.Path) { CheckpointsMode = checkpointsMode });
        return runtime;
    }

    public static async ValueTask DisposeAsync()
    {
        var runtime = Interlocked.Exchange(ref s_runtime, null);
        if (runtime is not null) await runtime.DisposeAsync();
    }
}
