using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;
using Fufucode.Core.Shell;

namespace Fufucode.App.SelfTest;

/// <summary>设置 → 高级：一级分类可直达，真实控件写入执行端读取的 settings.json。</summary>
public static class AdvancedSettingsSelfTest
{
    public static async Task RunAsync(Action<string> pass, Action<string> fail)
    {
        void Check(bool condition, string name)
        { if (condition) pass("高级设置：" + name); else fail("高级设置：" + name); }
        var root = Path.GetFullPath("tmp/advanced-settings-ui-tests/" + Guid.NewGuid().ToString("N"));
        var evidence = Path.GetFullPath("tmp/advanced-settings-evidence");
        Directory.CreateDirectory(evidence);
        Window? window = null;
        try
        {
            var store = new AppSettingsStore(new AppDataLayout(root));
            var vm = new SettingsPageViewModel();
            vm.Attach(new(store, true, () => null, null, null, root, null, () => null, () => null,
                () => null, () => root, _ => Task.CompletedTask, _ => Task.CompletedTask));
            Check(vm.FilteredCategories.Any(c => c.Id == "advanced" && c.Title == "高级" && !c.CanMoveTier),
                "「高级」是固定的一级菜单");
            vm.SelectCategory("advanced");
            Check(vm.ShowAdvanced && !vm.ShowSecurity, "选中高级只显示高级页");

            var page = new SettingsPage { DataContext = vm };
            window = new Window { Content = page, Width = 1280, Height = 900 };
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.Background);
            window.UpdateLayout();
            T Find<T>(string id) where T : Control => page.GetVisualDescendants().OfType<T>()
                .Single(control => AutomationProperties.GetAutomationId(control) == id);

            var view = page.GetVisualDescendants().OfType<AdvancedSettingsView>().Single();
            Check(view.IsEffectivelyVisible, "高级页真实渲染");
            var shell = Find<ComboBox>("advanced-fumo-shell");
            var selected = shell.SelectedItem as AdvancedSettingsViewModel.ShellOption;
            Check(selected?.Id == CommandShells.DefaultId, "未设置时下拉框显示默认解释器（PowerShell 7）");
            var effective = Find<TextBlock>("advanced-fumo-shell-effective").Text ?? "";
            var resolved = CommandShells.Resolve(null, out _);
            Check(resolved is not null && effective.Contains(resolved.Executable), "行内显示实际生效的可执行文件");
            Check(store.Current.Fumo is null, "只浏览不写盘" + (store.Current.Fumo is { } written ? "（写入了 " + written + "）" : ""));
            Save(window, "advanced-default.png");

            var cmd = ((System.Collections.Generic.IEnumerable<AdvancedSettingsViewModel.ShellOption>)shell.ItemsSource!)
                .Single(option => option.Id == CommandShells.Cmd);
            shell.SelectedItem = cmd;
            Check(new AppSettingsStore(new AppDataLayout(root)).Current.Fumo?.Shell == CommandShells.Cmd, "选择 cmd 写入 settings.json");
            Check(FumoRuntimeSettingsProbe(store) == CommandShells.Cmd, "执行端下一次解析即使用新解释器");

            Find<ToggleSwitch>("advanced-fumo-shell-profile").IsChecked = true;
            Check(store.Current.Fumo?.LoadShellProfile == true, "加载配置文件开关落盘");
            Find<NumericUpDown>("advanced-fumo-command-timeout").Value = 900;
            Check(store.Current.Fumo?.CommandTimeoutSeconds == 900, "默认超时落盘");
            Find<ToggleSwitch>("advanced-fumo-native-web-search").IsChecked = false;
            Check(store.Current.Fumo?.NativeWebSearch == false, "模型原生联网搜索开关落盘");
            var checkpoints = Find<ComboBox>("advanced-fumo-checkpoints");
            Check((checkpoints.SelectedItem as AdvancedSettingsViewModel.CheckpointOption)?.Id == FumoSettings.CheckpointsAuto,
                "影子 Git 检查点默认显示自动");
            var checkpointsOff = ((System.Collections.Generic.IEnumerable<AdvancedSettingsViewModel.CheckpointOption>)checkpoints.ItemsSource!)
                .Single(option => option.Id == FumoSettings.CheckpointsOff);
            checkpoints.SelectedItem = checkpointsOff;
            Check(new AppSettingsStore(new AppDataLayout(root)).Current.Fumo?.Checkpoints == FumoSettings.CheckpointsOff,
                "影子 Git 检查点模式写入 settings.json");
            Find<ToggleSwitch>("advanced-isolate-writes").IsChecked = true;
            Check(new Fufucode.Core.Security.SecurityPolicyStore(root).Current.WriteIsolation,
                "写入隔离归入高级页并落盘 security.json");
            Find<ToggleSwitch>("advanced-subagents-enabled").IsChecked = false;
            Check(!new Fufucode.Core.Security.SecurityPolicyStore(root).Current.Subagents.Enabled,
                "子代理策略归入高级页并落盘 security.json");
            Find<CheckBox>("advanced-subagents-effect-execute").IsChecked = false;
            Find<ToggleSwitch>("advanced-subagents-allow-skills").IsChecked = false;
            Find<ToggleSwitch>("advanced-subagents-allow-mcp").IsChecked = false;
            Find<ToggleSwitch>("advanced-subagents-allow-scripts").IsChecked = false;
            Find<ToggleSwitch>("advanced-subagents-allow-extensions").IsChecked = false;
            Find<TextBox>("advanced-subagents-allowed-models").Text = "deepseek-*, claude-haiku-*";
            Find<Button>("advanced-subagents-allowed-models-save").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var effortBox = Find<ComboBox>("advanced-subagents-default-effort");
            effortBox.SelectedIndex = 2; // low
            Find<TextBox>("advanced-subagents-inline-chars").Text = "8192";
            Find<Button>("advanced-subagents-inline-chars-save").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Find<TextBox>("advanced-subagents-max-retained").Text = "128";
            Find<Button>("advanced-subagents-max-retained-save").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var persistedSub = new Fufucode.Core.Security.SecurityPolicyStore(root).Current.Subagents;
            Check(!persistedSub.AllowedEffects.HasFlag(Fufucode.Core.Backend.ToolEffect.Execute) &&
                  persistedSub.AllowedEffects.HasFlag(Fufucode.Core.Backend.ToolEffect.Read) &&
                  !persistedSub.AllowSkills && !persistedSub.AllowMcp && !persistedSub.AllowScripts && !persistedSub.AllowExtensions &&
                  persistedSub.AllowedModels.SequenceEqual(["deepseek-*", "claude-haiku-*"]) &&
                  persistedSub.DefaultEffort == "low" &&
                  persistedSub.InlineResultChars == 8192 &&
                  persistedSub.MaxRetainedJobs == 128,
                "子代理扩展策略与阈值（工具效应/模型白名单/默认推理强度/内联上限/保留数/来源开关）在高级页落盘 security.json");
            Save(window, "advanced-changed.png");

            Find<Button>("advanced-fumo-reset").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(store.Current.Fumo is null &&
                  (shell.SelectedItem as AdvancedSettingsViewModel.ShellOption)?.Id == CommandShells.DefaultId &&
                  (checkpoints.SelectedItem as AdvancedSettingsViewModel.CheckpointOption)?.Id == FumoSettings.CheckpointsAuto,
                "恢复默认清除设置并回到 PowerShell 7 与检查点自动");

            vm.SearchText = "pwsh";
            Check(vm.FilteredCategories.Any(c => c.Id == "advanced"), "搜索 pwsh 命中高级");
            vm.SearchText = "";
            window.Width = 520;
            await Dispatcher.Yield(DispatcherPriority.Background);
            window.UpdateLayout();
            Check(page.FindControl<ListBox>("CompactSettingsCategories")!.IsVisible && view.IsEffectivelyVisible, "窄窗口可访问高级页");
            Save(window, "advanced-narrow.png");
        }
        finally { window?.Close(); if (Directory.Exists(root)) Directory.Delete(root, true); }

        void Save(Visual target, string name)
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(Math.Max(1, (int)target.Bounds.Width), Math.Max(1, (int)target.Bounds.Height)));
            bitmap.Render(target);
            bitmap.Save(Path.Combine(evidence, name), PngBitmapEncoderOptions.Default);
        }
    }

    private static string? FumoRuntimeSettingsProbe(AppSettingsStore store)
    {
        FumoRuntimeSettings.Use(() => store.Current.Fumo);
        return FumoRuntimeSettings.ResolveDefaultShell(out _)?.Kind.Id;
    }
}
