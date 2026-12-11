using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Diagnostics;
using FuFuCode.Extensions.PerformanceMonitor;
using static FuFuCode.PerformanceMonitor.Tests.TestUtil;

namespace FuFuCode.PerformanceMonitor.Tests;

internal static class OverviewRenderTests
{
    public static void Run()
    {
        AppBuilder.Configure<Application>().UseHeadless(new() { UseHeadlessDrawing = true }).SetupWithoutStarting();
        var view = new PerfOverviewView();
        string[] Render(ContextSnapshot round)
        {
            view.Render(PerfSnapshot.Build([], [], [], new PerfSessionContext("test", "test", "fixture", "fumo", round)));
            return view.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        }
        try
        {
            ContextSnapshot sample = new(2, new("response", "abcd1234", 200, [new("tools", "工具定义", 33)]),
                new(100, 8, CacheReadTokens: 0), ContextUsageState.Measured, 8);
            var measured = Render(sample);
            Check(measured.Contains("100 token") && measured.Any(t => t.Contains("0 命中 · 100 未命中")) && measured.Contains("构成（文本估算） · 33"),
                "App overview renders reported zero cache, measured input and independent estimate");
            var pending = Render(sample with { State = ContextUsageState.AwaitingUsage, Usage = null, Reason = "本次请求尚在生成" });
            Check(pending.Contains("本次请求尚在生成") && !pending.Contains("100 token"), "pending redraw removes measured input");
            var unavailable = Render(ContextSnapshot.Empty);
            Check(unavailable.Contains("运行一个回合后自动采集") && !unavailable.Contains("0 token"), "no sample is not rendered as zero");
        }
        finally { view.StopAnimations(); }
    }
}
