using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.Views;

/// <summary>设置 → 高级：FUMO 内核参数、写入隔离、模型授权与子代理策略。</summary>
public sealed class AdvancedSettingsView : UserControl
{
    private AdvancedSettingsViewModel? _model;
    private bool _syncing;
    private readonly ComboBox _shell = new() { MinWidth = 220 };
    private readonly ToggleSwitch _profile = new() { OnContent = "", OffContent = "" };
    private readonly ToggleSwitch _nativeWebSearch = new() { OnContent = "", OffContent = "" };
    private readonly ComboBox _checkpoints = new() { MinWidth = 140 };
    private readonly NumericUpDown _timeout = new()
    {
        Minimum = 1, Maximum = FumoSettings.MaxCommandTimeoutSeconds, Increment = 30, Width = 130, FormatString = "0",
    };
    private readonly NumericUpDown _projectDocMax = new()
    {
        Minimum = 1_000, Maximum = FumoSettings.MaxProjectDocMaxChars, Increment = 1_000, Width = 130, FormatString = "0",
    };
    private readonly NumericUpDown _rulesMax = new()
    {
        Minimum = 500, Maximum = FumoSettings.MaxRulesMaxChars, Increment = 500, Width = 130, FormatString = "0",
    };
    private readonly TextBlock _effective;
    private readonly TextBlock _status = SettingsLayout.Note(string.Empty, warning: true);
    private readonly StackPanel _policyHost = new() { Spacing = 0 };

    public AdvancedSettingsView()
    {
        AutomationProperties.SetAutomationId(_shell, "advanced-fumo-shell");
        AutomationProperties.SetAutomationId(_profile, "advanced-fumo-shell-profile");
        AutomationProperties.SetAutomationId(_timeout, "advanced-fumo-command-timeout");
        AutomationProperties.SetAutomationId(_nativeWebSearch, "advanced-fumo-native-web-search");
        AutomationProperties.SetAutomationId(_checkpoints, "advanced-fumo-checkpoints");
        AutomationProperties.SetAutomationId(_projectDocMax, "advanced-fumo-project-doc-max");
        AutomationProperties.SetAutomationId(_rulesMax, "advanced-fumo-rules-max");
        _status.IsVisible = false;

        _shell.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _shell.SelectedItem is AdvancedSettingsViewModel.ShellOption option) _model?.SetShell(option.Id);
        };
        _profile.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing) _model?.SetLoadProfile(_profile.IsChecked == true);
        };
        _timeout.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetCommandTimeout((int)value);
        };
        _nativeWebSearch.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing) _model?.SetNativeWebSearch(_nativeWebSearch.IsChecked == true);
        };
        _projectDocMax.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetProjectDocMaxChars((int)value);
        };
        _rulesMax.ValueChanged += (_, args) =>
        {
            if (!_syncing && args.NewValue is { } value) _model?.SetRulesMaxChars((int)value);
        };
        _checkpoints.SelectionChanged += (_, _) =>
        {
            if (!_syncing && _checkpoints.SelectedItem is AdvancedSettingsViewModel.CheckpointOption option)
                _model?.SetCheckpoints(option.Id);
        };
        var reset = new Button { Content = "恢复默认" };
        AutomationProperties.SetAutomationId(reset, "advanced-fumo-reset");
        reset.Click += (_, _) => _model?.Reset();

        // 行说明位显示实际生效的可执行文件路径。
        var shellRow = SettingsLayout.Row("命令解释器", " ", _shell, "Terminal");
        _effective = shellRow.GetLogicalDescendants().OfType<TextBlock>().First(block => block.Classes.Contains("settingsRowDesc"));
        AutomationProperties.SetAutomationId(_effective, "advanced-fumo-shell-effective");

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(SettingsLayout.GroupHeader("FUMO 内核", first: true));
        body.Children.Add(SettingsLayout.Group(
            shellRow,
            SettingsLayout.ToggleRow("加载 shell 配置文件", null, _profile, "Code"),
            SettingsLayout.Row("命令默认超时（秒）", null, _timeout, "History"),
            SettingsLayout.ToggleRow("模型原生联网搜索", null, _nativeWebSearch, "Globe"),
            SettingsLayout.Row("影子 Git 检查点", null, _checkpoints, "Folder"),
            SettingsLayout.Row("项目约定字符预算", null, _projectDocMax, "Document"),
            SettingsLayout.Row("RULES.md 字符预算", null, _rulesMax, "Document"),
            SettingsLayout.Row("恢复 FUMO 默认设置", null, reset, "ArrowUndo")));
        body.Children.Add(_status);
        body.Children.Add(_policyHost);
        Content = body;

        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as AdvancedSettingsViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Sync();
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible) _model?.Refresh();
        };
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args) => Sync();

    private void Sync()
    {
        if (_model is null) return;
        _syncing = true;
        try
        {
            if (!ReferenceEquals(_shell.ItemsSource, _model.ShellOptions)) _shell.ItemsSource = _model.ShellOptions;
            _shell.SelectedItem = _model.ShellOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedShellId, StringComparison.OrdinalIgnoreCase));
            var current = _model.Current;
            _profile.IsChecked = current.LoadShellProfile;
            _timeout.Value = current.CommandTimeoutSeconds;
            _projectDocMax.Value = current.ProjectDocMaxChars;
            _rulesMax.Value = current.RulesMaxChars;
            _nativeWebSearch.IsChecked = current.NativeWebSearch;
            if (!ReferenceEquals(_checkpoints.ItemsSource, _model.CheckpointOptions)) _checkpoints.ItemsSource = _model.CheckpointOptions;
            _checkpoints.SelectedItem = _model.CheckpointOptions.FirstOrDefault(option =>
                string.Equals(option.Id, _model.SelectedCheckpointsMode, StringComparison.OrdinalIgnoreCase));
            _effective.Text = _model.EffectiveShellText;
            _status.Text = _model.Status ?? string.Empty;
            _status.IsVisible = _model.HasError;
            IsEnabled = _model.IsAvailable;
            RenderKernelPolicies();
        }
        finally { _syncing = false; }
    }

    private void RenderKernelPolicies()
    {
        _policyHost.Children.Clear();
        if (_model is null || !_model.IsPolicyAvailable) return;
        var p = _model.Policy;

        // ── 写入隔离（OS 写沙箱）──
        var rootInput = Input("完整目录路径", "advanced-writable-root-input");
        var addRootBtn = Button("添加", () =>
        {
            if (_model.AddWritableRoot(rootInput.Text ?? "")) rootInput.Text = "";
        }, "advanced-add-writable-root");

        var isoRows = new List<Control>
        {
            PolicyToggle("Windows 写入隔离", p.WriteIsolation, (x, v) => x with { WriteIsolation = v }, "advanced-isolate-writes", "ShieldCheckmark"),
            PolicyToggle("完全权限时关闭隔离", p.DisableIsolationInFullMode, (x, v) => x with { DisableIsolationInFullMode = v }, "advanced-isolate-bypass-full"),
            Panel(Actions(rootInput, addRootBtn))
        };
        foreach (var root in p.WritableRoots)
        {
            var captured = root;
            isoRows.Add(SettingsLayout.Row(captured, null, Button("删除", () => _model.RemoveWritableRoot(captured)), "Folder"));
        }
        _policyHost.Children.Add(SettingsLayout.GroupHeader("写入隔离"));
        _policyHost.Children.Add(SettingsLayout.Group(isoRows.ToArray()));

        // ── 模型授权（全局 + 按项目覆写）──
        var grantRows = ModelAuthority.Labels.Select(pair =>
            (Control)PolicyToggle(pair.Value, p.ModelGrants.HasFlag(pair.Key),
                (x, enabled) => x with { ModelGrants = enabled ? x.ModelGrants | pair.Key : x.ModelGrants & ~pair.Key },
                "advanced-grant-" + pair.Key, "Key")).ToList();

        var projectInput = Input("按项目覆写：完整项目路径", "advanced-project-grant-path");
        var addProjectBtn = Button("添加项目覆写", () =>
        {
            if (_model.AddProjectModelGrant(projectInput.Text ?? "")) projectInput.Text = "";
        }, "advanced-add-project-grant");
        grantRows.Add(Panel(Actions(projectInput, addProjectBtn)));
        foreach (var entry in p.ProjectModelGrants.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var projPath = entry.Key;
            var projGrants = entry.Value;
            var checks = new List<Control>();
            foreach (var label in ModelAuthority.Labels)
            {
                var flag = label.Key;
                var cb = new CheckBox { Content = label.Value, IsChecked = projGrants.HasFlag(flag) };
                cb.IsCheckedChanged += (_, _) =>
                {
                    if (!_syncing) _model.UpdateProjectModelGrant(projPath, flag, cb.IsChecked == true);
                };
                checks.Add(cb);
            }
            grantRows.Add(Panel(
                SettingsLayout.Row(projPath, null, Button("删除", () => _model.RemoveProjectModelGrant(projPath)), "Folder"),
                Actions(checks.ToArray())));
        }
        var grantGroup = SettingsLayout.Group(grantRows.ToArray());
        _policyHost.Children.Add(SettingsLayout.CollapsibleGroupHeader("模型授权", grantGroup, ModelAuthority.Labels.Count + p.ProjectModelGrants.Count));
        _policyHost.Children.Add(grantGroup);

        // ── 子代理策略 ──
        var sub = p.Subagents;
        var wsChecks = new List<Control>();
        foreach (var ws in new[]
        {
            (SubagentWorkspaceFlags.None, "none"),
            (SubagentWorkspaceFlags.SharedRo, "shared_ro"),
            (SubagentWorkspaceFlags.SharedRw, "shared_rw"),
            (SubagentWorkspaceFlags.Worktree, "worktree")
        })
        {
            var flag = ws.Item1;
            var cb = new CheckBox { Content = ws.Item2, IsChecked = sub.AllowedWorkspaces.HasFlag(flag) };
            AutomationProperties.SetAutomationId(cb, "advanced-subagents-ws-" + ws.Item2);
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_syncing) return;
                _model.SavePolicy(x => x with
                {
                    Subagents = x.Subagents with
                    {
                        AllowedWorkspaces = cb.IsChecked == true
                            ? x.Subagents.AllowedWorkspaces | flag
                            : x.Subagents.AllowedWorkspaces & ~flag
                    }
                });
            };
            wsChecks.Add(cb);
        }

        var effectChecks = new List<Control>();
        foreach (var eff in SecurityPolicyKeys.OrderedEffects)
        {
            var flag = eff.Flag;
            var cb = new CheckBox { Content = eff.Name, IsChecked = sub.AllowedEffects.HasFlag(flag) };
            AutomationProperties.SetAutomationId(cb, "advanced-subagents-effect-" + eff.Name);
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_syncing) return;
                _model.SavePolicy(x => x with
                {
                    Subagents = x.Subagents with
                    {
                        AllowedEffects = cb.IsChecked == true
                            ? x.Subagents.AllowedEffects | flag
                            : x.Subagents.AllowedEffects & ~flag
                    }
                });
            };
            effectChecks.Add(cb);
        }

        var effortOptions = new[]
        {
            new EffortOption(null, "跟随预设/主模型"),
            new EffortOption("off", "关 (off)"),
            new EffortOption("low", "低 (low)"),
            new EffortOption("medium", "中 (medium)"),
            new EffortOption("high", "高 (high)"),
            new EffortOption("xhigh", "很高 (xhigh)"),
            new EffortOption("max", "最高 (max)"),
        };
        var effortBox = new ComboBox { ItemsSource = effortOptions, MinWidth = 180 };
        AutomationProperties.SetAutomationId(effortBox, "advanced-subagents-default-effort");
        AutomationProperties.SetName(effortBox, "默认推理强度");
        effortBox.SelectedItem = effortOptions.FirstOrDefault(o =>
            string.Equals(o.Value, sub.DefaultEffort, StringComparison.OrdinalIgnoreCase)) ?? effortOptions[0];
        effortBox.SelectionChanged += (_, _) =>
        {
            if (_syncing || effortBox.SelectedItem is not EffortOption opt) return;
            _model.SavePolicy(x => x with { Subagents = x.Subagents with { DefaultEffort = opt.Value } });
        };

        var subRows = new List<Control>
        {
            PolicyToggle("启用子代理", sub.Enabled, (x, v) => x with { Subagents = x.Subagents with { Enabled = v } }, "advanced-subagents-enabled", "Sparkle"),
            SettingsLayout.Row("允许工作区形态", null, Actions(wsChecks.ToArray())),
            SettingsLayout.Row("允许工具效应", null, Actions(effectChecks.ToArray())),
            PolicyToggle("允许后台运行", sub.AllowBackground, (x, v) => x with { Subagents = x.Subagents with { AllowBackground = v } }, "advanced-subagents-allow-background"),
            PolicyToggle("允许上下文复用 (Fork)", sub.AllowFork, (x, v) => x with { Subagents = x.Subagents with { AllowFork = v } }, "advanced-subagents-allow-fork"),
            PolicyToggle("允许临时定制", sub.AllowAdHoc, (x, v) => x with { Subagents = x.Subagents with { AllowAdHoc = v } }, "advanced-subagents-allow-adhoc"),
            PolicyToggle("允许覆盖模型", sub.AllowModelOverride, (x, v) => x with { Subagents = x.Subagents with { AllowModelOverride = v } }, "advanced-subagents-allow-model"),
            OptionalTextRow("默认子代理模型", sub.DefaultModel, "留空跟随主模型", "advanced-subagents-default-model",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { DefaultModel = SecurityPolicyKeys.ParseOptionalString(raw) } })),
            SettingsLayout.Row("默认推理强度", null, effortBox),
            OptionalTextRow("允许模型白名单", SecurityPolicyKeys.FormatAllowedModels(sub.AllowedModels), "不限（逗号分隔，支持 * 通配）", "advanced-subagents-allowed-models",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { AllowedModels = SecurityPolicyKeys.ParseAllowedModels(raw) } })),
            PolicyToggle("允许继承技能 (Skills)", sub.AllowSkills, (x, v) => x with { Subagents = x.Subagents with { AllowSkills = v } }, "advanced-subagents-allow-skills"),
            PolicyToggle("允许继承 MCP", sub.AllowMcp, (x, v) => x with { Subagents = x.Subagents with { AllowMcp = v } }, "advanced-subagents-allow-mcp"),
            PolicyToggle("允许继承动态脚本", sub.AllowScripts, (x, v) => x with { Subagents = x.Subagents with { AllowScripts = v } }, "advanced-subagents-allow-scripts"),
            PolicyToggle("允许继承扩展工具", sub.AllowExtensions, (x, v) => x with { Subagents = x.Subagents with { AllowExtensions = v } }, "advanced-subagents-allow-extensions"),
            OptionalIntRow("最大并发数", sub.MaxConcurrency, "无限制", "advanced-subagents-max-concurrency",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { MaxConcurrency = SecurityPolicyKeys.ParseOptionalPositiveInt(raw, SecurityPolicyKeys.SubagentsMaxConcurrency) } })),
            OptionalIntRow("最大嵌套深度", sub.MaxDepth, "无限制", "advanced-subagents-max-depth",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { MaxDepth = SecurityPolicyKeys.ParseOptionalNonNegativeInt(raw, SecurityPolicyKeys.SubagentsMaxDepth) } })),
            OptionalIntRow("单批最大任务数", sub.MaxBatchSize, "无限制", "advanced-subagents-max-batch",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { MaxBatchSize = SecurityPolicyKeys.ParseOptionalPositiveInt(raw, SecurityPolicyKeys.SubagentsMaxBatchSize) } })),
            OptionalIntRow("单次最大回合", sub.MaxTurnsCeiling, "无限制", "advanced-subagents-max-turns",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { MaxTurnsCeiling = SecurityPolicyKeys.ParseOptionalPositiveInt(raw, SecurityPolicyKeys.SubagentsMaxTurns) } })),
            OptionalIntRow("超时上限（秒）", sub.TimeoutCeilingSeconds, "无限制", "advanced-subagents-timeout",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { TimeoutCeilingSeconds = SecurityPolicyKeys.ParseOptionalPositiveInt(raw, SecurityPolicyKeys.SubagentsTimeout, 3600) } })),
            OptionalIntRow("内联结果上限（字符）", sub.InlineResultChars, $"默认 {SubagentPolicy.DefaultInlineResultChars}", "advanced-subagents-inline-chars",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { InlineResultChars = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, SecurityPolicyKeys.SubagentsInlineResultChars, SubagentPolicy.MinInlineResultChars, SubagentPolicy.MaxInlineResultChars) } })),
            OptionalIntRow("保留作业数上限", sub.MaxRetainedJobs, $"默认 {SubagentPolicy.DefaultMaxRetainedJobs}", "advanced-subagents-max-retained",
                raw => _model.SavePolicy(x => x with { Subagents = x.Subagents with { MaxRetainedJobs = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, SecurityPolicyKeys.SubagentsMaxRetainedJobs, SubagentPolicy.MinMaxRetainedJobs, SubagentPolicy.MaxMaxRetainedJobs) } })),
            SettingsLayout.Row("恢复内核策略默认", null, Button("恢复默认", () => _model.ResetKernelPolicies(), "advanced-kernel-policy-reset"), "ArrowUndo")
        };
        var subGroup = SettingsLayout.Group(subRows.ToArray());
        _policyHost.Children.Add(SettingsLayout.CollapsibleGroupHeader("子代理策略", subGroup, subRows.Count));
        _policyHost.Children.Add(subGroup);
    }

    private Border PolicyToggle(string title, bool value, Func<SecuritySettings, bool, SecuritySettings> change, string id, string? icon = null)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, title);
        var reverting = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncing || reverting || _model is null) return;
            if (_model.SavePolicy(s => change(s, toggle.IsChecked == true))) return;
            reverting = true;
            toggle.IsChecked = !toggle.IsChecked;
            reverting = false;
        };
        return SettingsLayout.ToggleRow(title, null, toggle, icon);
    }

    private static Border OptionalIntRow(string title, int? value, string placeholder, string id, Func<string, bool> save)
    {
        var box = new TextBox { Text = value?.ToString() ?? "", PlaceholderText = placeholder, Width = 120 };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, title);
        var btn = Button("保存", () => save(box.Text ?? ""), id + "-save");
        return SettingsLayout.Row(title, null, Actions(box, btn));
    }

    private static Border OptionalTextRow(string title, string? value, string placeholder, string id, Func<string, bool> save)
    {
        var box = new TextBox { Text = value ?? "", PlaceholderText = placeholder, MinWidth = 200 };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, title);
        var btn = Button("保存", () => save(box.Text ?? ""), id + "-save");
        return SettingsLayout.Row(title, null, Actions(box, btn));
    }

    private static TextBox Input(string placeholder, string id)
    {
        var box = new TextBox { PlaceholderText = placeholder, MinWidth = 300, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, placeholder);
        return box;
    }

    private static Button Button(string text, Action action, string? id = null)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, text);
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static WrapPanel Actions(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var c in controls) wrap.Children.Add(c);
        return wrap;
    }

    private sealed record EffortOption(string? Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static Border Panel(params Control[] controls)
    {
        var stack = new StackPanel { Spacing = 8 };
        foreach (var c in controls) stack.Children.Add(c);
        var panel = new Border { Child = stack };
        panel.Classes.Add("settingsPanel");
        return panel;
    }
}
