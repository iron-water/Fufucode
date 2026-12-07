using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Fufucode.App.ViewModels;
using Fufucode.Core.Security;

namespace Fufucode.App.Views;

/// <summary>设置 → 安全中心：仅承载安全策略规则、内容防护、系统提示约束、始终允许放行表与审计；严格零辅助说明、零重复控件。</summary>
public sealed class SecurityCenterView : UserControl
{
    public static readonly StyledProperty<string> PageProperty =
        AvaloniaProperty.Register<SecurityCenterView, string>(nameof(Page), "security");
    public string Page { get => GetValue(PageProperty); set => SetValue(PageProperty, value); }

    private SecurityCenterViewModel? _model;
    private StackPanel _body = new();
    private TextBlock _status = new();
    private bool _first;
    private static readonly string[] ActionNames = ["允许", "询问", "拒绝"];

    public SecurityCenterView()
    {
        SizeChanged += (_, _) => UpdateRows();
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SecurityCenterViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Render();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageProperty) Render();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SecurityCenterViewModel.Status) or nameof(SecurityCenterViewModel.HasError))
        {
            _status.Text = _model?.Status ?? "";
            _status.IsVisible = !string.IsNullOrWhiteSpace(_model?.Status);
        }
        if (args.PropertyName == nameof(SecurityCenterViewModel.IsAvailable)) Render();
    }

    private void Render()
    {
        _body = new StackPanel { Spacing = 0 };
        Content = _body;
        _first = true;
        if (_model is null) return;
        _status = SettingsLayout.Note(_model.Status, warning: _model.HasError);
        _status.IsVisible = !string.IsNullOrWhiteSpace(_model.Status);
        AutomationProperties.SetAutomationId(_status, "security-status");
        _body.Children.Add(_status);
        if (!_model.IsAvailable)
        {
            if (_model.DataRoot is { } root)
                _body.Children.Add(Button("重新读取策略", () => _model.Attach(root, _model.OpenFolder)));
            return;
        }
        switch (Page)
        {
            case "security.files": Files(); break;
            case "security.commands": Commands(); break;
            case "security.network": Network(); break;
            case "security.sensitive": Sensitive(); break;
            case "security.prompts":
            case "security.review": Prompts(); break;
            case "security.allowlist": Allowlist(); break;
            case "security.audit": Audit(); break;
            default: Overview(); break;
        }
    }

    private void UpdateRows()
    {
        if (Bounds.Width <= 0) return;
        var narrow = Bounds.Width < 620;
        foreach (var row in this.GetVisualDescendants().OfType<Border>().Where(x => x.Classes.Contains("settingsRow")))
        {
            if (row.Child is not Grid grid || grid.Children.Count < 2) continue;
            var text = grid.Children.OfType<StackPanel>().FirstOrDefault();
            var control = grid.Children.OfType<Border>().FirstOrDefault();
            if (text is null || control is null) continue;
            grid.ColumnDefinitions = new ColumnDefinitions(narrow ? "Auto,*" : "Auto,*,Auto");
            grid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            Grid.SetRow(control, narrow ? 1 : 0);
            Grid.SetColumn(control, narrow ? 0 : 2);
            Grid.SetColumnSpan(control, narrow ? 2 : 1);
            control.Margin = narrow ? new Thickness(0, 8, 0, 0) : default;
            control.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        }
    }

    private void Group(string title, params Control[] controls)
    {
        _body.Children.Add(SettingsLayout.GroupHeader(title, _first));
        _first = false;
        _body.Children.Add(SettingsLayout.Group(controls));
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
        foreach (var control in controls) wrap.Children.Add(control);
        return wrap;
    }

    private static Border Panel(params Control[] controls)
    {
        var content = new StackPanel { Spacing = 8 };
        foreach (var control in controls) content.Children.Add(control);
        var panel = new Border { Child = content };
        panel.Classes.Add("settingsPanel");
        return panel;
    }

    private static TextBox Input(string placeholder, string id, int maxLength = 2048)
    {
        var input = new TextBox { PlaceholderText = placeholder, MaxLength = maxLength, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(input, placeholder);
        AutomationProperties.SetAutomationId(input, id);
        return input;
    }

    private static ComboBox Choice(SecurityAction value, Action<SecurityAction> changed, string name)
    {
        var box = new ComboBox { ItemsSource = ActionNames, SelectedIndex = (int)value, MinWidth = 90 };
        AutomationProperties.SetName(box, name);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed((SecurityAction)box.SelectedIndex); };
        return box;
    }

    private Border Toggle(string title, bool value, Func<SecuritySettings, bool, SecuritySettings> change, string id, string? icon = null)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, title);
        var reverting = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (reverting || _model is null) return;
            if (_model.Save(s => change(s, toggle.IsChecked == true))) return;
            reverting = true;
            toggle.IsChecked = !toggle.IsChecked;
            reverting = false;
        };
        return SettingsLayout.ToggleRow(title, null, toggle, icon);
    }

    private Border Link(string title, string? summary, string page, string icon) =>
        SettingsLayout.ChevronRow(title, summary, () => _model?.Navigate?.Invoke(page), icon);

    private void Overview()
    {
        var s = _model!.Settings;
        var resetConfirm = new StackPanel { Spacing = 8, IsVisible = false };
        resetConfirm.Children.Add(Actions(
            Button("确认重置", () => { _model.ResetSecurityRules(); Render(); }, "security-confirm-reset"),
            Button("取消", () => resetConfirm.IsVisible = false)));

        Group("安全策略",
            Toggle("启用安全策略", s.Enabled, (x, v) => x with { Enabled = v }, "security-enabled", "ShieldCheckmark"),
            SettingsLayout.Row("重置安全策略", null, Button("重置为默认", () => resetConfirm.IsVisible = true, "security-reset"), "ArrowUndo"));
        _body.Children.Add(resetConfirm);

        Group("访问拦截",
            Link("文件规则", $"{s.FileRules.Count} 条", "security.files", "Folder"),
            Link("命令规则", $"{(s.BehaviorReviewEnabled ? "高危检测开" : "高危检测关")} · {s.CommandRules.Count} 条规则 · {s.BlockedPrograms.Count} 个黑名单", "security.commands", "Terminal"),
            Link("网络规则", $"{s.NetworkRules.Count} 条域名规则", "security.network", "Globe"));

        Group("内容与约束",
            Link("敏感信息保护", $"{(s.SensitiveDataProtectionEnabled ? "开" : "关")} · {s.SecretRules.Count(r => r.Enabled)} 条规则", "security.sensitive", "Key"),
            Toggle("注入特征拦截", s.InjectionProtectionEnabled, (x, v) => x with { InjectionProtectionEnabled = v }, "security-injection", "ShieldError"),
            Link("系统提示约束", $"{s.ReviewInstructions.Count} 条", "security.prompts", "Document"));

        var allowCount = _model.ApprovalRules().Count;
        Group("放行与审计",
            Link("始终允许放行表", $"{allowCount} 条", "security.allowlist", "CheckmarkCircle"),
            Link("安全审计", s.AuditEnabled ? "开" : "关", "security.audit", "History"));
    }

    private static string ActionText(SecurityAction action) => ActionNames[(int)action];

    private Control OrderButtons(int index, int count, Action<int> move, Action remove)
    {
        var up = Button("上移", () => move(-1)); up.IsEnabled = index > 0;
        var down = Button("下移", () => move(1)); down.IsEnabled = index + 1 < count;
        return Actions(up, down, Button("删除", remove));
    }

    private void ChangeList<T>(Func<SecuritySettings, IReadOnlyList<T>> select, Func<SecuritySettings, IReadOnlyList<T>, SecuritySettings> replace,
        Action<List<T>> edit, bool render = true)
    {
        if (_model!.Save(s => { var values = select(s).ToList(); edit(values); return replace(s, values); }) && render) Render();
    }

    private static void Move<T>(List<T> values, int index, int offset)
    {
        var other = index + offset;
        if (index < 0 || index >= values.Count || other < 0 || other >= values.Count) return;
        (values[index], values[other]) = (values[other], values[index]);
    }

    private void Files()
    {
        var path = Input("路径模式，例如 **/.env* 或 ~/.ssh/**", "security-file-pattern");
        var read = SecurityAction.Ask; var write = SecurityAction.Ask; var delete = SecurityAction.Ask;
        Group("添加路径规则", Panel(path, Actions(
            Label("读取"), Choice(read, v => read = v, "新规则读取权限"),
            Label("写入"), Choice(write, v => write = v, "新规则写入权限"),
            Label("删除"), Choice(delete, v => delete = v, "新规则删除权限"),
            Button("添加", () =>
            {
                if (string.IsNullOrWhiteSpace(path.Text)) { _model!.Fail("请输入路径模式"); return; }
                ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => x.Insert(0, new(path.Text.Trim(), read, write, delete)));
            }, "security-add-file"),
            Button("载入常用敏感路径预设", () =>
            {
                if (_model!.LoadSensitiveFilePresets()) Render();
            }, "security-load-file-presets"))));

        var rules = _model!.Settings.FileRules;
        var rows = new List<Control>();
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            void Update(Func<FileSecurityRule, FileSecurityRule> change) => ChangeList(s => s.FileRules,
                (s, x) => s with { FileRules = x }, x => x[index] = change(x[index]), false);
            rows.Add(Panel(SettingsLayout.Row(rule.Pattern, null, OrderButtons(index, rules.Count,
                offset => ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => Move(x, index, offset)),
                () => ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => x.RemoveAt(index)))),
                Actions(Label("读取"), Choice(rule.Read, v => Update(x => x with { Read = v }), "读取 " + rule.Pattern),
                    Label("写入"), Choice(rule.Write, v => Update(x => x with { Write = v }), "写入 " + rule.Pattern),
                    Label("删除"), Choice(rule.Delete, v => Update(x => x with { Delete = v }), "删除 " + rule.Pattern))));
        }
        if (rows.Count > 0) Group("路径规则", rows.ToArray());
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("settingsRowDesc");
        return label;
    }

    private void Commands()
    {
        Group("高危命令检测",
            Toggle("高危命令风险检测", _model!.Settings.BehaviorReviewEnabled,
                (s, v) => s with { BehaviorReviewEnabled = v }, "security-high-risk-command", "Terminal"));

        var program = Input("程序名，例如 diskpart", "security-blocked-program");
        var blockedRows = new List<Control>
        {
            Panel(program, Button("添加禁用程序", () =>
            {
                if (string.IsNullOrWhiteSpace(program.Text)) { _model.Fail("请输入程序名"); return; }
                ChangeList(s => s.BlockedPrograms, (s, x) => s with { BlockedPrograms = x }, x => x.Insert(0, program.Text.Trim()));
            }, "security-add-program"))
        };
        foreach (var name in _model.Settings.BlockedPrograms)
        {
            var captured = name;
            blockedRows.Add(SettingsLayout.Row(captured, null, Button("删除", () =>
                ChangeList(s => s.BlockedPrograms, (s, x) => s with { BlockedPrograms = x }, x => x.Remove(captured)))));
        }
        Group("程序黑名单", blockedRows.ToArray());

        RuleEditor("命令前缀规则", "命令前缀，例如 git push", "command", s => s.CommandRules, (s, x) => s with { CommandRules = x });
    }

    private void Network()
    {
        Group("明文 HTTP 策略",
            SettingsLayout.Row("明文 HTTP 远程连接", null, Choice(_model!.Settings.RemoteHttpAction,
                value => _model.Save(s => s with { RemoteHttpAction = value }), "明文 HTTP 远程连接")),
            SettingsLayout.Row("明文 HTTP 本地连接", null, Choice(_model.Settings.LocalHttpAction,
                value => _model.Save(s => s with { LocalHttpAction = value }), "明文 HTTP 本地连接")));
        RuleEditor("域名规则", "域名，例如 api.example.com 或 *.example.com", "network", s => s.NetworkRules, (s, x) => s with { NetworkRules = x });
    }

    private void RuleEditor(string title, string placeholder, string id,
        Func<SecuritySettings, IReadOnlyList<SecurityRule>> select, Func<SecuritySettings, IReadOnlyList<SecurityRule>, SecuritySettings> replace)
    {
        var pattern = Input(placeholder, "security-" + id + "-pattern");
        var action = SecurityAction.Ask;
        var rows = new List<Control>
        {
            Panel(pattern, Actions(Choice(action, value => action = value, "新规则动作"),
                Button("添加", () =>
                {
                    if (string.IsNullOrWhiteSpace(pattern.Text)) { _model!.Fail("请输入规则内容"); return; }
                    ChangeList(select, replace, values => values.Insert(0, new(pattern.Text.Trim(), action)));
                }, "security-add-" + id)))
        };
        var rules = select(_model!.Settings);
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            rows.Add(Panel(SettingsLayout.Row(rule.Pattern, ActionText(rule.Action),
                OrderButtons(index, rules.Count, offset => ChangeList(select, replace, x => Move(x, index, offset)),
                    () => ChangeList(select, replace, x => x.RemoveAt(index)))),
                Choice(rule.Action, v => ChangeList(select, replace, x => x[index] = x[index] with { Action = v }, false), "规则动作 " + rule.Pattern)));
        }
        Group(title, rows.ToArray());
    }

    private void Sensitive()
    {
        var s = _model!.Settings;
        Group("敏感信息保护",
            Toggle("敏感信息保护", s.SensitiveDataProtectionEnabled,
                (x, v) => x with { SensitiveDataProtectionEnabled = v }, "security-sensitive-switch", "Key"));

        var name = Input("规则名称", "security-secret-name", 100);
        var pattern = Input("正则表达式", "security-secret-pattern", 2048);
        var rows = new List<Control>
        {
            Panel(name, pattern, Button("添加检测规则", () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(pattern.Text))
                { _model.Fail("请输入规则名称与正则表达式"); return; }
                try { _ = new Regex(pattern.Text, RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
                catch (ArgumentException) { _model.Fail("正则表达式无效"); return; }
                ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values },
                    values => values.Insert(0, new(name.Text.Trim(), pattern.Text)));
            }, "security-add-secret"))
        };
        var rules = s.SecretRules;
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            var toggle = new ToggleSwitch { IsChecked = rule.Enabled, OnContent = "", OffContent = "" };
            AutomationProperties.SetName(toggle, "启用检测 " + rule.Name);
            toggle.IsCheckedChanged += (_, _) => ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values },
                values => values[index] = values[index] with { Enabled = toggle.IsChecked == true }, false);
            rows.Add(SettingsLayout.Row(rule.Name, rule.Pattern, Actions(toggle, Button("删除", () =>
                ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values }, values => values.RemoveAt(index))))));
        }
        Group("检测规则", rows.ToArray());
    }

    private void Prompts()
    {
        var input = Input("约束条目（最多 5 条，每条 ≤300 字符）", "security-review-instruction", 300);
        input.AcceptsReturn = true;
        var add = Button("添加", () =>
        {
            if (string.IsNullOrWhiteSpace(input.Text)) { _model!.Fail("请输入约束内容"); return; }
            ChangeList(s => s.ReviewInstructions, (s, x) => s with { ReviewInstructions = x }, x => x.Add(input.Text.Trim()));
        }, "security-add-review");
        add.IsEnabled = _model!.Settings.ReviewInstructions.Count < 5;

        var rows = new List<Control> { Panel(input, add) };
        foreach (var instruction in _model.Settings.ReviewInstructions)
        {
            var captured = instruction;
            rows.Add(SettingsLayout.Row(captured, null, Button("删除", () =>
                ChangeList(s => s.ReviewInstructions, (s, x) => s with { ReviewInstructions = x }, x => x.Remove(captured)))));
        }
        Group("系统提示约束", rows.ToArray());
    }

    private void Allowlist()
    {
        var confirmClear = new StackPanel { Spacing = 8, IsVisible = false };
        confirmClear.Children.Add(Actions(
            Button("确认清空", () => { _model!.ClearApprovalRules(); Render(); }, "security-confirm-clear-allowlist"),
            Button("取消", () => confirmClear.IsVisible = false)));

        var rules = _model!.ApprovalRules();
        var rows = new List<Control>
        {
            SettingsLayout.Row($"已记住 {rules.Count} 条", null, Actions(
                Button("刷新", Render, "security-refresh-allowlist"),
                Button("清空全部", () => confirmClear.IsVisible = true, "security-clear-allowlist")))
        };
        foreach (var rule in rules)
        {
            var captured = rule;
            rows.Add(SettingsLayout.Row(captured.Tool, captured.Project, Button("删除", () =>
            {
                if (_model.RemoveApprovalRule(captured.Project, captured.Tool)) Render();
            })));
        }
        Group("始终允许放行表", rows.ToArray());
        _body.Children.Add(confirmClear);
    }

    private void Audit()
    {
        var confirmation = new StackPanel { Spacing = 8, IsVisible = false };
        confirmation.Children.Add(Actions(
            Button("确认清空", () => { _model!.ClearAudit(); Render(); }, "security-confirm-clear-audit"),
            Button("取消", () => confirmation.IsVisible = false)));

        Group("安全审计",
            Toggle("记录安全事件", _model!.Settings.AuditEnabled,
                (x, v) => x with { AuditEnabled = v }, "security-audit-enabled", "History"),
            SettingsLayout.Row("最近 100 条", null, Actions(
                Button("刷新", () => { _model.Refresh(); Render(); }, "security-refresh-audit"),
                Button("导出", ExportAudit, "security-export-audit"),
                Button("清空", () => confirmation.IsVisible = true, "security-clear-audit"))));
        _body.Children.Add(confirmation);

        var lines = _model.AuditLines();
        if (lines.Count > 0)
            Group("记录", lines.Select(line => (Control)SettingsLayout.Row(line, null, null)).ToArray());
    }

    private async void ExportAudit()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider.CanSave != true) { _model!.Fail("当前窗口不支持导出"); return; }
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出安全审计日志", SuggestedFileName = $"fufucode-security-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                DefaultExtension = "json", ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } path) _model!.ExportAudit(path);
        }
        catch (Exception error) { _model!.Fail("导出失败：" + error.Message); }
    }
}
