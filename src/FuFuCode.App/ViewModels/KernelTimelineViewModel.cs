using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.ViewModels;

/// <summary>内核时间线的读写入口；真实会话走 <see cref="RemoteSession"/>，测试可直接给委托。</summary>
public sealed record KernelTimelineSource(
    Func<CancellationToken, Task<HostKernelTimeline>> Load,
    Func<string, CancellationToken, Task<HostCheckpointRestore>> Restore,
    Func<string, CancellationToken, Task> Kernel)
{
    public static KernelTimelineSource From(RemoteSession session) =>
        new(session.KernelTimelineAsync, session.RestoreCheckpointAsync, session.KernelAsync);
}

/// <summary>会话的代与工作区检查点：换代、退回上一代、把工作区还原到某个检查点。</summary>
public sealed partial class KernelTimelineViewModel(KernelTimelineSource source) : ObservableObject
{
    /// <summary>内核指令作为一次回合排队执行，应答返回时代号未必已变；在此时限内轮询到变化为止。</summary>
    internal static TimeSpan KernelSettle { get; set; } = TimeSpan.FromSeconds(5);

    [ObservableProperty] private HostKernelTimeline? _timeline;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _isBusy;

    public async Task RefreshAsync()
    {
        try { Timeline = await source.Load(CancellationToken.None).ConfigureAwait(true); }
        catch (Exception error) { Report(Message(error), true); }
    }

    public Task ReloadAsync() => KernelAsync("reload");

    public Task RollbackAsync() => KernelAsync("rollback");

    private async Task KernelAsync(string command)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var before = Timeline?.CurrentGeneration;
            await source.Kernel(command, CancellationToken.None).ConfigureAwait(true);
            var deadline = DateTime.UtcNow + KernelSettle;
            do
            {
                Timeline = await source.Load(CancellationToken.None).ConfigureAwait(true);
                if (Timeline.CurrentGeneration != before) break;
                await Task.Delay(100).ConfigureAwait(true);
            } while (DateTime.UtcNow < deadline);
            Report(null, false);
        }
        catch (Exception error) { Report(Message(error), true); }
        finally { IsBusy = false; }
    }

    public async Task RestoreAsync(HostCheckpointInfo checkpoint)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await source.Restore(checkpoint.Id, CancellationToken.None).ConfigureAwait(true);
            Timeline = await source.Load(CancellationToken.None).ConfigureAwait(true);
            Report(result.Notice, false);
        }
        catch (Exception error) { Report(Message(error), true); }
        finally { IsBusy = false; }
    }

    private static string Message(Exception error) =>
        error.GetBaseException() is HostRequestException host ? host.Error : error.GetBaseException().Message;

    private void Report(string? text, bool isError)
    {
        Status = text;
        StatusIsError = isError;
    }

    public static string ReasonLabel(string reason) => reason switch
    {
        "start" => "初始",
        "reload" => "换代",
        "compact" => "压缩",
        "rollback" => "退回",
        "automatic-rollback" => "自动退回",
        "reset" => "重置",
        "prefix" => "前缀变更",
        _ => reason,
    };

    public static string KindLabel(string kind) => kind switch
    {
        "baseline" => "会话起点",
        "before" => "写入前",
        "checkpoint" => "写入后",
        "round-checkpoint" => "回合结束",
        "restore-point" => "还原前",
        "restored" => "已还原",
        "replayed" => "重放",
        _ => kind,
    };

    public static string ShortId(string id) => id.Length > 10 ? id[..10] : id;
}
