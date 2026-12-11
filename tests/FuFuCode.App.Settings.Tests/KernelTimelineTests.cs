using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Settings.Tests;

/// <summary>会话 → 内核时间线：换代/退回等到代号真的变化，还原把撤销点与说明带回；失败如实显示。宿主侧由 Daemon.Tests 覆盖。</summary>
internal static class KernelTimelineTests
{
    public static int Run(Action<bool, string> check) => RunAsync(check).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(Action<bool, string> check)
    {
        var passed = 0;
        void Check(bool condition, string name) { check(condition, name); passed++; }

        var generations = new List<HostGenerationInfo> { new(1, 1, "start", "model-a") };
        var checkpoints = new List<HostCheckpointInfo>
        {
            new("aaaaaaaaaaaaaaaa", 2, 1, "baseline", null),
            new("bbbbbbbbbbbbbbbb", 5, 1, "before", "write_file"),
        };
        var kernelCalls = new List<string>();
        var restores = new List<string>();
        var loadsUntilChange = 0;
        string? failRestore = null;
        HostKernelTimeline Snapshot() => new(generations[^1].Generation, generations.ToArray(), checkpoints.ToArray(), true, null);
        var source = new KernelTimelineSource(
            _ =>
            {
                if (loadsUntilChange > 0 && --loadsUntilChange == 0) generations.Add(new(2, 9, kernelCalls[^1], "model-a"));
                return Task.FromResult(Snapshot());
            },
            (id, _) =>
            {
                if (failRestore is not null) throw new HostRequestException(HostProtocol.Ops.RestoreCheckpoint, failRestore);
                restores.Add(id);
                checkpoints.Add(new("cccccccccccccccc", 10, 1, "restore-point", null));
                checkpoints.Add(new(id, 11, 1, "restored", null));
                return Task.FromResult(new HostCheckpointRestore("cccccccccccccccc", "仅还原工作区文件；进程、数据库服务和外部服务状态不会还原。"));
            },
            (command, _) => { kernelCalls.Add(command); loadsUntilChange = 3; return Task.CompletedTask; });

        var model = new KernelTimelineViewModel(source);
        await model.RefreshAsync();
        Check(model.Timeline is { CurrentGeneration: 1 } t && t.Checkpoints.Count == 2, "打开即读出代与检查点");

        await model.ReloadAsync();
        Check(kernelCalls.SequenceEqual(new[] { "reload" }) && model.Timeline!.CurrentGeneration == 2 &&
              model.Timeline.Generations[^1].Reason == "reload" && !model.IsBusy && model.Status is null,
            "换代后轮询到新代出现");

        await model.RestoreAsync(model.Timeline!.Checkpoints.Single(c => c.Kind == "before"));
        Check(restores.SequenceEqual(new[] { "bbbbbbbbbbbbbbbb" }) && !model.StatusIsError &&
              model.Status!.Contains("仅还原工作区文件") && model.Timeline!.Checkpoints.Count == 4,
            "还原到写入前：说明范围并刷新出还原前现场");

        failRestore = "运行中不能还原工作区。";
        await model.RestoreAsync(model.Timeline!.Checkpoints[0]);
        Check(model.StatusIsError && model.Status == "运行中不能还原工作区。" && !model.IsBusy, "还原失败如实报错");

        Check(KernelTimelineViewModel.KindLabel("round-checkpoint") == "回合结束" &&
              KernelTimelineViewModel.ReasonLabel("compact") == "压缩" &&
              KernelTimelineViewModel.ShortId("0123456789abcdef") == "0123456789", "标签与短 ID");
        return passed;
    }
}
