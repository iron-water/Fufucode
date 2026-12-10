using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private FuiRuntimeCatalog? _runtimeCatalog;
    private FuiCapabilitySource? _capabilitySourceFilter;
    private FuiCapabilityKind? _capabilityKindFilter;

    private void Context()
    {
        var lines = _lines.ToArray();
        var sources = _lineSources.ToArray();
        var attachments = _attachments.ToArray();
        var plan = CurrentPlan;
        if (_active is not IFuiSessionInspector inspector)
        {
            var known = new FuiSessionInfo(
                _active.Project,
                _active.Id,
                _active.Model,
                null,
                0, 0, 0, 0, 0,
                null,
                ContextWindowUnknownReason: "当前会话没有可证明的上下文事实接口。",
                ExecutionMode: (_active as IFuiPlanSession)?.ExecutionMode);
            OpenPicker("context", FuiContextWorkbench.Title,
                FuiContextWorkbench.Build(known, attachments, plan, lines, sources, factsAvailable: false),
                options: new(
                    GroupHeader: FuiChoiceGroups.IsGroup,
                    PreserveOrder: true,
                    Footer: FuiContextWorkbench.Footer,
                    Kind: FuiOverlayKind.Context,
                    EmptyMessage: "当前会话没有可展示的上下文事实。"));
            return;
        }
        Begin("context", async ct =>
        {
            var info = await inspector.InspectAsync(ct);
            var choices = FuiContextWorkbench.Build(info, attachments, plan, lines, sources);
            return new Result(
                Choices: choices,
                Title: FuiContextWorkbench.Title,
                Footer: FuiContextWorkbench.Footer,
                PanelKind: FuiOverlayKind.Context);
        }, cancellable: true);
    }

    private void Capabilities(string argument = "")
    {
        var arg = argument.Trim();
        var view = arg.ToLowerInvariant() switch
        {
            "skills" => "skills",
            "mcp" => "mcp",
            _ => "capabilities"
        };
        var query = view == "capabilities" ? arg : "";
        _capabilitySourceFilter = null;
        _capabilityKindFilter = null;
        var session = _active;
        if (session is IFuiRuntimeCatalogSource source)
        {
            Begin(view, async ct => BuildCapabilityPanel(await source.ReadRuntimeCatalogAsync(ct), view, query,
                canManage: session is IFuiRuntimeCatalogManagement), cancellable: true);
            return;
        }
        if (view == "skills" && session is IFuiWorkbenchSession backend)
        {
            Begin("skills", async ct => new Result(
                Choices: await backend.ChoicesAsync("skills", ct), Title: "选择本会话技能"), cancellable: true);
            return;
        }
        var empty = BuildCapabilityPanel(FuiRuntimeCatalog.Unavailable(FuiRuntimeCatalogWorkbench.EmptyMcp), view, query);
        OpenEmptyPanel(view, empty.Title!, empty.Message!, empty.PanelKind, empty.Footer!);
    }

    private static Result BuildCapabilityPanel(FuiRuntimeCatalog catalog, string view, string query,
        bool canManage = false, FuiCapabilitySource? source = null, FuiCapabilityKind? kind = null,
        string? selectedValue = null)
    {
        var (choices, title, empty, footer, panelKind) = view switch
        {
            "skills" => (catalog.SkillChoices(), "选择本会话技能", "当前会话没有可用技能。",
                "↑↓ 选择 · Enter 插入技能 · Esc 关闭", FuiOverlayKind.Capabilities),
            "mcp" => (catalog.McpChoices(), "MCP", catalog.McpUnavailableReason ?? FuiRuntimeCatalogWorkbench.EmptyMcp,
                FuiRuntimeCatalogWorkbench.McpFooter, FuiOverlayKind.Mcp),
            _ => (catalog.CapabilityChoices(source, kind, canSetProjectTrust: canManage),
                FuiRuntimeCatalogWorkbench.CapabilityTitle(source, kind), FuiRuntimeCatalogWorkbench.EmptyCapabilities,
                FuiRuntimeCatalogWorkbench.CapabilitiesFooter, FuiOverlayKind.Capabilities)
        };
        return new Result(Choices: choices, Title: title, Message: choices.Count == 0 ? empty : null,
            Footer: footer, PanelKind: panelKind, Runtime: catalog, Query: query, SelectedValue: selectedValue);
    }

    private bool CanManageDynamicCapability(FuiChoice choice) =>
        _active is IFuiRuntimeCatalogManagement && choice.DynamicCapability is ({ CanSave: true } or { CanRemove: true });

    private void OpenDynamicCapabilityActions(FuiChoice choice)
    {
        if (_active is not IFuiRuntimeCatalogManagement manager || choice.DynamicCapability is not { } entry ||
            _picker is not { } picker || _pickerAction is not { } view)
            return;

        var query = picker.View.Query;
        var buttons = new List<FuiDialogButton>();
        var projectSaveBlocked = _runtimeCatalog?.Trust?.Decision != ProjectTrustDecision.Trust
            ? "先在能力目录中信任此项目，再保存到项目。"
            : entry.ProjectSaveBlockedReason;
        if (entry.CanSave)
        {
            if (projectSaveBlocked is null)
                buttons.Add(new("project", "保存到项目"));
            buttons.Add(new("global", "保存到全局"));
        }
        if (entry.CanRemove) buttons.Add(new("remove", "移除…", Destructive: true));
        if (buttons.Count == 0) return;
        buttons.Add(new("cancel", "取消", Primary: true));

        void Apply(DynamicCapabilityAction action, string? destination = null) =>
            RunCapabilityChange(manager, view, query, destination is null ? choice.Value :
                FuiRuntimeCatalog.DynamicChoiceValue(entry with { Scope = destination }),
                ct => manager.ManageDynamicAsync(entry, action, ct));

        var target = $"{entry.Name} · 来源 {FuiRuntimeCatalogWorkbench.ScopeLabel(entry.Scope)}";
        var detail = choice.Detail ?? choice.Label;
        if (entry.CanSave && projectSaveBlocked is not null) detail += "\n" + projectSaveBlocked;
        OpenDialog(new FuiDialog("capability:actions", target,
            [FuiDialogField.Note("details", detail)], buttons,
            footerHint: "Tab 选择操作 · Enter 确认 · Esc 取消",
            onSubmit: (button, _) =>
            {
                switch (button)
                {
                    case "project": Apply(DynamicCapabilityAction.SaveProject, "project"); break;
                    case "global": Apply(DynamicCapabilityAction.SaveGlobal, "global"); break;
                    case "remove":
                        ConfirmCapabilityChange("确认移除", target,
                            () => Apply(DynamicCapabilityAction.Remove), destructive: true);
                        break;
                }
            }));
    }

    private void OpenProjectTrustConfirmation(ProjectTrustDecision decision, string query)
    {
        if (_active is not IFuiRuntimeCatalogManagement manager || _runtimeCatalog?.Trust is not { } trust)
            return;
        ConfirmCapabilityChange(FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision),
            FuiRuntimeCatalogWorkbench.TrustDetail(trust),
            () => RunCapabilityChange(manager, "capabilities", query, selectedValue: null, async ct =>
            {
                var status = await manager.SetProjectTrustAsync(decision, ct);
                return $"项目信任 · {FuiRuntimeCatalogWorkbench.TrustStatusLabel(status.Decision)} · {status.ProjectPath}";
            }));
    }

    private void ConfirmCapabilityChange(string title, string detail, Action confirm, bool destructive = false) =>
        OpenDialog(new FuiDialog("capability:confirm", title, [FuiDialogField.Note("details", detail)],
            [new("confirm", "确认", Destructive: destructive), new("cancel", "取消", Primary: true)],
            footerHint: "Tab 选择 · Enter 确认 · Esc 取消",
            onSubmit: (button, _) => { if (button == "confirm") confirm(); }));

    private void RunCapabilityChange(IFuiRuntimeCatalogManagement manager, string view, string query,
        string? selectedValue, Func<CancellationToken, Task<string>> change)
    {
        if (!ReferenceEquals(_active, manager)) return;
        var source = _capabilitySourceFilter;
        var kind = _capabilityKindFilter;
        Begin(view, async ct =>
        {
            var result = new FuiActionResult(await change(ct));
            try
            {
                var catalog = await manager.ReadRuntimeCatalogAsync(ct);
                return BuildCapabilityPanel(catalog, view, query, canManage: true, source, kind, selectedValue)
                    with { Action = result };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Result(Action: result, Error: "无法刷新能力目录 · " + ex.GetBaseException().Message);
            }
        });
    }

    private void JobsCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            Jobs();
            return;
        }
        var space = trimmed.IndexOfAny([' ', '\t']);
        var verb = space < 0 ? trimmed : trimmed[..space];
        var rest = space < 0 ? "" : trimmed[(space + 1)..].Trim();
        if (verb.Equals("resume", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Length == 0) { Error("用法：/jobs resume <jobId> [补充说明]"); return; }
            var idEnd = rest.IndexOfAny([' ', '\t']);
            var jobId = idEnd < 0 ? rest : rest[..idEnd];
            var prompt = idEnd < 0 ? null : rest[(idEnd + 1)..].Trim();
            StartSubagentResume(jobId, prompt, closePickerOnSuccess: true);
            return;
        }
        if (verb.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            if (rest.Length == 0) { Error("用法：/jobs stop <jobId>"); return; }
            var idEnd = rest.IndexOfAny([' ', '\t']);
            var jobId = idEnd < 0 ? rest : rest[..idEnd];
            StartSubagentStop(jobId, closePickerOnSuccess: false);
            return;
        }
        Jobs(selectedJobId: trimmed);
    }

    private void Jobs(string? selectedJobId = null)
    {
        var hasControl = _active is IFuiSubagentControlSession;
        var title = hasControl ? FuiJobsWorkbench.ControllableTitle : FuiJobsWorkbench.Title;
        var footer = hasControl ? FuiJobsWorkbench.ControllableFooter : FuiJobsWorkbench.Footer;
        var choices = FuiJobsWorkbench.Choices(_agentActivity, _backgroundCommands);
        if (choices.Count == 0)
        {
            OpenEmptyPanel("jobs", title,
                "尚无子代理或后台命令作业事实。", FuiOverlayKind.Jobs, footer);
            return;
        }
        _pickerAction = "jobs";
        _picker = new(title, choices, options: new(
            Detail: choice => FuiJobsWorkbench.Detail(_agentActivity, choice.Value, _backgroundCommands, ResolveSubagentControl, hasControl),
            GroupHeader: FuiChoiceGroups.IsGroup,
            PreserveOrder: true,
            Footer: footer,
            Kind: FuiOverlayKind.Jobs));
        if (!string.IsNullOrWhiteSpace(selectedJobId))
        {
            for (var i = 0; i < choices.Count; i++)
            {
                if (string.Equals(choices[i].Value, selectedJobId, StringComparison.Ordinal))
                {
                    _picker.SelectIndex(i);
                    break;
                }
            }
        }
        Dirty = true;
    }

    private void CycleCapabilityFilter(bool source)
    {
        if (_pickerAction != "capabilities" || _runtimeCatalog is not { } catalog) return;
        var query = _picker?.View.Query ?? "";
        if (source)
            _capabilitySourceFilter = FuiRuntimeCatalogWorkbench.NextSource(_capabilitySourceFilter);
        else
            _capabilityKindFilter = FuiRuntimeCatalogWorkbench.NextKind(_capabilityKindFilter);
        var panel = BuildCapabilityPanel(catalog, "capabilities", query, _active is IFuiRuntimeCatalogManagement,
            _capabilitySourceFilter, _capabilityKindFilter);
        OpenPicker("capabilities", panel.Title!, panel.Choices!, query, options: new(
            GroupHeader: FuiChoiceGroups.IsGroup,
            PreserveOrder: true,
            Footer: panel.Footer,
            Kind: panel.PanelKind,
            EmptyMessage: "当前来源/类型筛选没有可证明能力。"));
    }

    private void ContextChoice(FuiChoice choice)
    {
        if (choice.Value.StartsWith(FuiContextWorkbench.AttachmentPrefix, StringComparison.Ordinal) &&
            int.TryParse(choice.Value.AsSpan(FuiContextWorkbench.AttachmentPrefix.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var attachment) &&
            (uint)attachment < (uint)_attachments.Count)
        {
            var file = _attachments[attachment];
            IReadOnlyList<TuiImage>? images = file.MimeType is { } mime && file.EncodedBytes is { } bytes
                ? [new TuiImage(file.Path, mime, bytes, MaxRows: 8)]
                : null;
            Info(choice.Detail ?? choice.Label, images);
            return;
        }
        if (FuiContextWorkbench.TryLineIndex(choice, out var index))
        {
            if ((uint)index >= (uint)_lines.Count)
            {
                Error("所选项已不在当前对话中，未跳转。");
                return;
            }
            _scrollTarget = index;
            if (_lines[index].Kind == "thinking" && !_showThinking) SetSetting("show-thinking", "true", announce: false);
            if (_lines[index].Kind == "tool") SetSetting("expand-tools", "detailed", announce: false);
            _status = "已定位 · " + TerminalText.SingleLine(choice.Label);
            return;
        }
        Info(choice.Detail ?? choice.Label);
    }

    private void ShowJobDetail(FuiChoice choice)
    {
        var hasControl = _active is IFuiSubagentControlSession;
        if (FuiJobsWorkbench.Detail(_agentActivity, choice.Value, _backgroundCommands, ResolveSubagentControl, hasControl) is not { } detail)
        {
            Error("该作业已不存在。");
            return;
        }
        Info(detail);
    }

    private void OpenEmptyPanel(string id, string title, string message, FuiOverlayKind kind, string footer)
    {
        _pickerAction = id;
        _picker = new FuiPicker(title, [], options: new(
            Footer: footer,
            Kind: kind,
            EmptyMessage: message));
        Dirty = true;
    }
}
