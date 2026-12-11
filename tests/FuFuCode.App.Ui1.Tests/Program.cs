using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Ui1.Tests;
using Avalonia.VisualTree;

// UI-1 交互质感定向测试（独立入口，未注册全量自测）：
//   dotnet run --project tests/FuFuCode.App.Ui1.Tests -c Release
// 覆盖 IME 组合输入、拖拽死区、Splitter 和真实控件的资源解析。
// 颜色、样式类和 XAML 排版由设计演进，不再作为源码字符串快照。
var passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    passed++;
    Console.WriteLine("PASS " + name);
}

// ─────────────────────────────────────────────────────────────
// 1. CJK 输入法双重互锁（纯逻辑，不依赖 UI）
// ─────────────────────────────────────────────────────────────
var clockNow = DateTimeOffset.UnixEpoch;
var guard = new ImeEnterGuard(() => clockNow);

// 组合进行中（preedit 非空）→ 吞掉
guard.OnPreeditChanged("zhongwen");
Check(guard.ShouldSwallowEnter(ImeEnterGuard.ImeProcessKeyCode, false),
    "E1：keyCode==229 且组合中 → 吞掉（第一重）");
Check(guard.ShouldSwallowEnter(13, isComposing: true),
    "E1：isComposing==true 且 Enter → 吞掉（第二重）");
Check(guard.ShouldSwallowEnter(13, isComposing: false),
    "E1：组合中纯 Enter（无 isComposing 标志）也吞掉（时间窗兜底）");

// 组合刚结束（非空 → 空跳变）的 80ms 窗口内仍吞掉；超出窗口放行
guard.OnPreeditChanged("");
Check(guard.ShouldSwallowEnter(13, false), "E1：组合结束瞬间（<80ms）仍吞掉回车");
clockNow = clockNow.AddMilliseconds(120);
Check(!guard.ShouldSwallowEnter(13, isComposing: false),
    "E1：组合结束超过 80ms 后放行正常回车");

// 纯判定：合成键 229 在未组合时不误吞普通回车
var fresh = new ImeEnterGuard(() => DateTimeOffset.UnixEpoch);
Check(!fresh.ShouldSwallowEnter(13, isComposing: false), "E1：无组合、普通 keyCode → 放行");
Check(fresh.ShouldSwallowEnter(ImeEnterGuard.ImeProcessKeyCode, isComposing: false),
    "E1：无组合但 keyCode==229 → 仍吞掉（合成键互锁）");

// ─────────────────────────────────────────────────────────────
// 2. 4px 拖拽死区（纯逻辑）
// ─────────────────────────────────────────────────────────────
var origin = new Point(100, 100);
Check(!DragDeadZone.HasStarted(origin, new Point(103.9, 100)), "E3：位移 3.9px 不起拖（死区内）");
Check(DragDeadZone.HasStarted(origin, new Point(104, 100)), "E3：位移 4px 恰好起拖");
Check(!DragDeadZone.HasStarted(origin, new Point(100, 103.9)), "E3：纵向 3.9px 不起拖");
Check(DragDeadZone.HasStarted(origin, new Point(100, 104.5)), "E3：纵向越过 4px 起拖");
Check(!DragDeadZone.HasStarted(origin, new Point(102.8, 102.8)), "E3：对角均 <4px 不起拖（切比雪夫）");
Check(DragDeadZone.HasStarted(origin, new Point(104, 100.2)), "E3：单轴越界即起拖");
Check(!DragDeadZone.ShouldReport(origin, new Point(103, 100)), "E3：拖拽中累计 <4px 不上报（抑制重绘）");
Check(DragDeadZone.ShouldReport(origin, new Point(100, 104)), "E3：拖拽中累计 4px 上报");

// ─────────────────────────────────────────────────────────────
// 5. 真实无头 Application：令牌解析 + Splitter 4px 起拖门
// ─────────────────────────────────────────────────────────────
AppBuilder.Configure<TestApp>()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = true })
    .SetupWithoutStarting();

var window = new Window { Width = 600, Height = 400 };
var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("200,5,*") };
var left = new Border { [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppContentBackground") };
var splitter = new DeadZoneGridSplitter
{
    Name = "ProbeSplitter",
    ResizeDirection = GridResizeDirection.Columns,
    ResizeBehavior = GridResizeBehavior.PreviousAndNext,
    Classes = { "dockSplitter" },
};
var right = new Border();
Grid.SetColumn(left, 0);
Grid.SetColumn(splitter, 1);
Grid.SetColumn(right, 2);
grid.Children.Add(left);
grid.Children.Add(splitter);
grid.Children.Add(right);
window.Content = grid;
window.Show();
Harness.PumpTicks();

// 5a. DeadZoneGridSplitter 的 4px 死区门（纯判定，确定性；真实指针拖动行为由主 App 的
//     --selftest L11/L07 套件端到端覆盖）
// 指针拖动、累计 3px：吞掉（不重排）
var (swallowA, accA, openA) = DeadZoneGridSplitter.EvaluateDelta(pointerInitiated: true, accumulated: 0, open: false, new Point(3, 0));
Check(swallowA && !openA && Math.Abs(accA - 3) < 1e-9, "E3：指针拖动累计 3px → 吞掉（布局不重排）");
// 指针继续拖到累计 6px：放行
var (swallowB, accB, openB) = DeadZoneGridSplitter.EvaluateDelta(pointerInitiated: true, accumulated: accA, open: openA, new Point(3, 0));
Check(!swallowB && openB && Math.Abs(accB - 6) < 1e-9, "E3：指针拖动越过 4px → 放行");
// 已放行后继续拖动：始终放行
var (swallowC, _, openC) = DeadZoneGridSplitter.EvaluateDelta(pointerInitiated: true, accumulated: accB, open: openB, new Point(1, 0));
Check(!swallowC && openC, "E3：越过死区后持续放行，不回归抑制");
// 键盘（非指针发起）拖动：首帧即放行，永不被死区吞掉
var (swallowK, accK, openK) = DeadZoneGridSplitter.EvaluateDelta(pointerInitiated: false, accumulated: 0, open: false, new Point(0, -10));
Check(!swallowK && !openK && Math.Abs(accK) < 1e-9, "E3：键盘方向键拖动不进死区、即时生效");
// 对角微颤：每轴 <4px 的切比雪夫度量下不越界
var (swallowD, _, _) = DeadZoneGridSplitter.EvaluateDelta(pointerInitiated: true, accumulated: 0, open: false, new Point(3, 3));
Check(swallowD, "E3：对角各轴 3px（<4px）仍吞掉，抑制微颤");

// 5b. 令牌在真实窗口可解析
var tnumResolved = window.TryFindResource("AppTabularNumericFeatures", window.ActualThemeVariant, out var tnumValue);
Check(tnumResolved && tnumValue is FontFeatureCollection,
    "B：窗口层可解析 AppTabularNumericFeatures 为 FontFeatureCollection");
var dividerResolved = window.TryFindResource("AppDividerSubtle", window.ActualThemeVariant, out var dividerValue);
Check(dividerResolved && dividerValue is ISolidColorBrush,
    "A：窗口层可解析 AppDividerSubtle 为画刷");

// 5c. tnum 应用到真实 TextBlock 后的字体特性集合含 tnum
var numericProbe = new TextBlock { Classes = { "numeric" }, Text = "1234567890" };
grid.Children.Add(numericProbe);
Harness.Pump(static () => true);
Harness.PumpTicks(4);
Check(numericProbe.FontFeatures is { Count: > 0 } features
      && features.Any(feature => feature.Tag == "tnum"),
    "B：套用 numeric 类的 TextBlock 实际携带 tnum 字体特性");

// 5d. 内核时间线：代与检查点新的在上，还原按钮落到对应检查点，单代时不能退回
var restored = new System.Collections.Generic.List<string>();
var timelineModel = new FuFuCode.App.ViewModels.KernelTimelineViewModel(new(
    _ => System.Threading.Tasks.Task.FromResult(new FuFuCode.Core.Hosting.HostKernelTimeline(1,
        [new(1, 1, "start", "model-a")],
        [new("aaaaaaaaaaaaaaaa", 2, 1, "baseline", null), new("bbbbbbbbbbbbbbbb", 5, 1, "before", "write_file")], true, null)),
    (id, _) => { restored.Add(id); return System.Threading.Tasks.Task.FromResult(new FuFuCode.Core.Hosting.HostCheckpointRestore("c", "ok")); },
    (_, _) => System.Threading.Tasks.Task.CompletedTask));
timelineModel.RefreshAsync().GetAwaiter().GetResult();
var timelineView = new FuFuCode.App.Views.KernelTimelineView { DataContext = timelineModel };
grid.Children.Add(timelineView);
Harness.PumpTicks(4);
Button? FindButton(string id) => timelineView.GetVisualDescendants().OfType<Button>()
    .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == id);
var restoreButtons = timelineView.GetVisualDescendants().OfType<Button>()
    .Select(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b)).Where(id => id?.StartsWith("kernel-restore-") == true).ToArray();
Check(restoreButtons.SequenceEqual(new[] { "kernel-restore-5", "kernel-restore-2" }), "内核时间线：检查点新的在上，各带还原按钮");
Check(FindButton("kernel-rollback") is { IsEnabled: false } && FindButton("kernel-reload") is { IsEnabled: true },
    "内核时间线：只有一代时不能退回，可以换代");
FindButton("kernel-restore-5")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
Check(Harness.Pump(() => restored.Count == 1) && restored[0] == "bbbbbbbbbbbbbbbb", "内核时间线：点还原到此还原的是该检查点");
grid.Children.Remove(timelineView);

// ─────────────────────────────────────────────────────────────
// 6. 内存与空闲 GPU 优化回归
// ─────────────────────────────────────────────────────────────

// 6a. 按主机内存自适应的 Skia GPU 缓存与语法高亮缓存档位
const long GiB = 1024L * 1024 * 1024;
const long MiB = 1024L * 1024;
Check(FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(8 * GiB, false) == 32 * MiB &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(8 * GiB, true) == 16 * MiB &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(16 * GiB, false) == 48 * MiB &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(32 * GiB, false) == 64 * MiB &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(64 * GiB, false) == 96 * MiB &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSkiaGpuCacheBytes(128 * GiB, false) == 128 * MiB,
    "MEM：Skia GPU 缓存上限按主机内存档位与低内存模式自适应");
Check(FuFuCode.App.Integration.MemoryProfile.RecommendedSyntaxGrammarCacheCapacity(8 * GiB, false) == 4 &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSyntaxGrammarCacheCapacity(8 * GiB, true) == 3 &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSyntaxGrammarCacheCapacity(32 * GiB, false) == 12 &&
      FuFuCode.App.Integration.MemoryProfile.RecommendedSyntaxGrammarCacheCapacity(64 * GiB, false) == 16,
    "MEM：语法高亮 grammar 缓存容量按主机内存自适应");

// 6b. 静态图标解析：直接赋 Geometry，不创建 DynamicResource 绑定；TopLevel 样式可继承禁用 ToolTip
var iconProbe = new PathIcon();
var fallbackBinding = IconResources.Apply(iconProbe, "Icon.Add");
Check(fallbackBinding is null && iconProbe.Data is Geometry,
    "MEM：IconResources.Apply 直接命中静态 Geometry，不挂 DynamicResource 订阅");
Check(ToolTip.ServiceEnabledProperty.Inherits,
    "MEM：ToolTip.ServiceEnabled 为继承属性，可在 TopLevel 层级禁用而无需 :is(Control)");

// 6c. SyntaxHighlighter 单 Registry 明暗切换 + 高水位滞回清理
try
{
    var darkSpans = SyntaxHighlighter.Highlight("public sealed class Demo { int x = 1; }", "cs", dark: true);
    var lightSpans = SyntaxHighlighter.Highlight("public sealed class Demo { int x = 1; }", "cs", dark: false);
    Check(darkSpans is { Count: 1 } && lightSpans is { Count: 1 } &&
          darkSpans[0].Any(s => s.Color is not null) && lightSpans[0].Any(s => s.Color is not null) &&
          !darkSpans[0].Select(s => s.Color).SequenceEqual(lightSpans[0].Select(s => s.Color)),
        "MEM：SyntaxHighlighter 单 Registry 下深/浅色主题各自产出正确调色板");

    SyntaxHighlighter.MaxGrammarsOverrideForTesting = 1;
    foreach (var ext in new[] { "cs", "js", "py", "json", "xml", "yaml", "css", "sql" })
        _ = SyntaxHighlighter.Highlight("value = 1", ext, dark: true);
    Check(SyntaxHighlighter.CachedGrammarCount <= 5,
        $"MEM：SyntaxHighlighter grammar 缓存受高水位限制（当前={SyntaxHighlighter.CachedGrammarCount}）");
}
finally
{
    SyntaxHighlighter.MaxGrammarsOverrideForTesting = 0;
}

// 6d. CollapsiblePanel 折叠态不挂载可视子树，展开时挂载、再折叠卸载
var previousPerf = FuFuCode.App.Integration.MemoryProfile.Current;
FuFuCode.App.Integration.MemoryProfile.Apply(previousPerf with { DisableVisualEffects = true });
try
{
    var innerText = new TextBlock { Text = "collapsible-inner-probe" };
    var panel = new FuFuCode.App.Views.CollapsiblePanel { Content = innerText, IsExpanded = false };
    grid.Children.Add(panel);
    Harness.PumpTicks(4);
    Check(!panel.IsVisible && !panel.GetVisualDescendants().Contains(innerText),
        "MEM：CollapsiblePanel 初始折叠态隐藏且不把子控件挂进可视树");

    panel.IsExpanded = true;
    Harness.PumpTicks(4);
    Check(panel.IsVisible && panel.GetVisualDescendants().Contains(innerText),
        "MEM：CollapsiblePanel 展开后即时挂载子控件到可视树");

    panel.IsExpanded = false;
    Harness.PumpTicks(4);
    Check(!panel.IsVisible && !panel.GetVisualDescendants().Contains(innerText),
        "MEM：CollapsiblePanel 重新折叠后从可视树卸载子控件");

    panel.IsExpanded = true;
    Harness.PumpTicks(4);
    Check(panel.IsVisible && panel.GetVisualDescendants().Contains(innerText),
        "MEM：CollapsiblePanel 二次展开无重复逻辑父级错误且正常挂载");
    grid.Children.Remove(panel);
}
finally
{
    FuFuCode.App.Integration.MemoryProfile.Apply(previousPerf);
}

// 6e. 窗口最小化与后台失焦时暂停脉冲/活动动画计时器，恢复后重新启动
var prevSelfTest = FuFuCode.App.Program.SelfTestMode;
var prevMotionSelfTest = FuFuCode.App.Program.NativeMotionSelfTest;
FuFuCode.App.Program.SelfTestMode = true;
FuFuCode.App.Program.NativeMotionSelfTest = true;
try
{
    var focusBorder = new FuFuCode.App.Views.ComposerFocusBorder();
    var orbit = new FuFuCode.App.Views.SessionOrbit { Stroke = Brushes.DeepSkyBlue };
    var dots = new FuFuCode.App.Views.ActivityDots();
    var animHost = new StackPanel { Children = { focusBorder, orbit, dots } };
    grid.Children.Add(animHost);
    Harness.PumpTicks(4);
    Check((FuFuCode.App.Views.Motion.Reduced || focusBorder.IsPulseRunning) && orbit.IsAnimationRunning && dots.IsAnimationRunning,
        $"GPU：正常窗口态下呼吸边框/轨迹/活动点动画正常运行（pulse={focusBorder.IsPulseRunning}, orbit={orbit.IsAnimationRunning}, dots={dots.IsAnimationRunning}）");

    window.WindowState = WindowState.Minimized;
    Harness.PumpTicks(4);
    Check(!focusBorder.IsPulseRunning && !orbit.IsAnimationRunning && !dots.IsAnimationRunning,
        $"GPU：窗口最小化后全部空闲动画计时器立即停表（pulse={focusBorder.IsPulseRunning}, orbit={orbit.IsAnimationRunning}, dots={dots.IsAnimationRunning}）");

    window.WindowState = WindowState.Normal;
    Harness.PumpTicks(4);
    Check((FuFuCode.App.Views.Motion.Reduced || focusBorder.IsPulseRunning) && orbit.IsAnimationRunning && dots.IsAnimationRunning,
        $"GPU：窗口恢复后动画计时器自动恢复（pulse={focusBorder.IsPulseRunning}, orbit={orbit.IsAnimationRunning}, dots={dots.IsAnimationRunning}）");
    grid.Children.Remove(animHost);
}
finally
{
    FuFuCode.App.Program.SelfTestMode = prevSelfTest;
    FuFuCode.App.Program.NativeMotionSelfTest = prevMotionSelfTest;
}

window.Close();

Console.WriteLine();
Console.WriteLine($"UI-1 定向测试全部通过：{passed} 项断言。");
return;
