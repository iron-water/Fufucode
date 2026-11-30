using Fufucode.Core;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private int _unseenLines;
    private bool _sidePanelOpen = settings?.Current.SidePanelOpen ?? false;
    private bool _sidePanelFocused;
    private bool _sidePanelZoomed;
    private string _sidePanelId = FuiSidePanelCatalog.NormalizeId(settings?.Current.SidePanelId);
    private double _sidePanelRatio = settings?.Current.SidePanelRatio ?? FuiSidePanelCatalog.DefaultRatio;
    private int _sidePanelScroll;
    private int _lastTerminalWidth;
    private int _lastSidebarWidth;
    private int _lastSidebarMaxScroll;
    private Task<ChangeRangeReport>? _sidebarChangesTask;
    private ChangeRangeReport? _sidebarChangesReport;
    private string? _sidebarChangesProject;

    private string? CurrentSessionTitle =>
        (_active as IFuiSessionTitleSession)?.SessionTitle ?? (_active as IFuiStatusProvider)?.SessionTitle;

    internal bool SidePanelOpen => _sidePanelOpen;
    internal bool SidePanelFocused => _sidePanelFocused;
    internal string SidePanelId => _sidePanelId;

    internal void UpdateLayoutMetrics(int terminalWidth, int sidebarWidth, int sidebarMaxScroll)
    {
        _lastTerminalWidth = terminalWidth;
        _lastSidebarWidth = sidebarWidth;
        _lastSidebarMaxScroll = sidebarMaxScroll;
        if (_sidePanelScroll > sidebarMaxScroll) _sidePanelScroll = Math.Max(0, sidebarMaxScroll);
        if (sidebarWidth == 0 && _sidePanelFocused) _sidePanelFocused = false;
    }

    private void NoteTranscriptAppended(string kind)
    {
        if (_scroll > 0 && kind is not "info")
            _unseenLines++;
    }

    private void JumpToLatest()
    {
        _scroll = 0;
        _unseenLines = 0;
        _sidePanelFocused = false;
        Dirty = true;
    }

    private void OpenHelpModal()
    {
        var choices = FuiHelpOverlay.BuildCommandChoices();
        OpenPicker("help", "快捷键与命令", choices,
            options: new(PreserveOrder: true, Kind: FuiOverlayKind.Help,
                Footer: "? / Esc 关闭 · ↑↓ 选择命令 · Enter 填入 · 任意输入退出"));
    }

    private bool HandleHelpModalKey(ConsoleKeyInfo key, int pageSize)
    {
        if (_picker is null || _pickerAction != "help") return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key == ConsoleKey.Escape || (ctrl && key.Key == ConsoleKey.C) ||
            (!ctrl && !alt && key.KeyChar is '?' or '？'))
        {
            ClosePicker();
            return true;
        }
        if (key.Key == ConsoleKey.Enter && key.Modifiers == 0)
        {
            AcceptHelpCommand();
            return true;
        }
        if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow or ConsoleKey.PageUp or ConsoleKey.PageDown
            or ConsoleKey.Home or ConsoleKey.End)
        {
            _picker.Edit(key, Math.Max(1, pageSize));
            return true;
        }
        // Any printable character closes the help overlay and flows straight into the composer.
        if (!ctrl && !alt && !char.IsControl(key.KeyChar) && key.KeyChar != '\0')
        {
            ClosePicker();
            return false;
        }
        return true;
    }

    private void AcceptHelpCommand()
    {
        var selected = _picker?.Current;
        ClosePicker();
        if (selected is null) return;
        var cmd = FuiCommands.Get(selected.Value);
        if (cmd is null) return;
        var insert = "/" + cmd.Id + (cmd.Argument.Length > 0 ? " " : "");
        _composer.Replace(insert, insert.Length);
        RefreshCompletionAfterEdit();
        Dirty = true;
    }

    private void HandleCtrlL()
    {
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < FuiSidePanelCatalog.MinTotalColumns)
        {
            _status = $"窗口宽度不足（需 ≥ {FuiSidePanelCatalog.MinTotalColumns} 列）以显示左侧栏；可用 /panel <名称>";
            Dirty = true;
            return;
        }
        if (!_sidePanelOpen)
        {
            _sidePanelOpen = true;
            _sidePanelFocused = true;
            _sidePanelScroll = 0;
            PersistSidePanelSettings();
            EnsureSidebarPanelData();
            _status = $"已打开左侧栏 · {FuiSidePanelCatalog.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else if (!_sidePanelFocused)
        {
            _sidePanelFocused = true;
            EnsureSidebarPanelData();
            _status = $"左侧栏已聚焦 · {FuiSidePanelCatalog.Find(_sidePanelId)?.Title ?? _sidePanelId}";
        }
        else
        {
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            PersistSidePanelSettings();
            _status = "已关闭左侧栏";
        }
        Dirty = true;
    }

    private void RunPanelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            var tabs = BuildSidePanelTabs();
            var choices = tabs.Select(tab => new FuiChoice(
                tab.Id,
                $"{tab.Icon} {tab.Title}" + (tab.Badge is { Length: > 0 } b ? $" ({b})" : ""),
                tab.Id == _sidePanelId && _sidePanelOpen ? "当前打开" : "打开并聚焦左侧栏")).ToArray();
            OpenPicker("panel", "左侧栏面板", choices, options: new(PreserveOrder: true));
            return;
        }
        var lower = arg.ToLowerInvariant();
        if (lower == "toggle")
        {
            if (_sidePanelOpen)
            {
                _sidePanelOpen = false;
                _sidePanelFocused = false;
                PersistSidePanelSettings();
                _status = "已关闭左侧栏";
            }
            else OpenSidePanel(_sidePanelId, focus: true);
            Dirty = true;
            return;
        }
        if (lower == "focus")
        {
            OpenSidePanel(_sidePanelId, focus: true);
            return;
        }
        if (lower == "zoom")
        {
            if (!_sidePanelOpen) OpenSidePanel(_sidePanelId, focus: true);
            _sidePanelZoomed = !_sidePanelZoomed;
            _status = _sidePanelZoomed ? "左侧栏已放大" : "左侧栏已恢复默认宽度";
            Dirty = true;
            return;
        }
        if (FuiSidePanelCatalog.Find(lower) is { } target)
        {
            OpenSidePanel(target.Id, focus: true);
            return;
        }
        Error($"未知侧栏面板：{arg}。可选：info、plan、agents、jobs、context、changes、toggle、focus、zoom。");
    }

    private void OpenSidePanel(string id, bool focus)
    {
        var desc = FuiSidePanelCatalog.Find(id) ?? FuiSidePanelCatalog.All[0];
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < FuiSidePanelCatalog.MinTotalColumns)
        {
            if (FuiCommands.Get(desc.FullscreenCommand) is { } fallback && CanRun(fallback))
                Run(fallback, "");
            else
                Error($"窗口宽度不足（需 ≥ {FuiSidePanelCatalog.MinTotalColumns} 列）以显示左侧栏。");
            return;
        }
        _sidePanelOpen = true;
        _sidePanelId = desc.Id;
        _sidePanelFocused = focus;
        _sidePanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"左侧栏 · {desc.Title}";
        Dirty = true;
    }

    private bool HandleSidePanelKey(ConsoleKeyInfo key, int viewportRows)
    {
        if (!_sidePanelOpen || !_sidePanelFocused || _picker is not null || _approvals.Count != 0)
            return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (ctrl && key.Key == ConsoleKey.L)
        {
            HandleCtrlL();
            return true;
        }
        if (ctrl || alt) return false;

        switch (key.Key)
        {
            case ConsoleKey.Escape:
                _sidePanelFocused = false;
                _status = "焦点已返回聊天";
                Dirty = true;
                return true;
            case ConsoleKey.LeftArrow:
                CycleSidePanel(-1);
                return true;
            case ConsoleKey.RightArrow:
                CycleSidePanel(1);
                return true;
            case ConsoleKey.UpArrow:
                _sidePanelScroll = Math.Max(0, _sidePanelScroll - 1);
                Dirty = true;
                return true;
            case ConsoleKey.DownArrow:
                _sidePanelScroll = Math.Min(_lastSidebarMaxScroll, _sidePanelScroll + 1);
                Dirty = true;
                return true;
            case ConsoleKey.PageUp:
                _sidePanelScroll = Math.Max(0, _sidePanelScroll - Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.PageDown:
                _sidePanelScroll = Math.Min(_lastSidebarMaxScroll, _sidePanelScroll + Math.Max(1, viewportRows - 2));
                Dirty = true;
                return true;
            case ConsoleKey.Home:
                _sidePanelScroll = 0;
                Dirty = true;
                return true;
            case ConsoleKey.End:
                _sidePanelScroll = _lastSidebarMaxScroll;
                Dirty = true;
                return true;
            case ConsoleKey.Enter:
                if (FuiSidePanelCatalog.Find(_sidePanelId) is { } current &&
                    FuiCommands.Get(current.FullscreenCommand) is { } cmd && CanRun(cmd))
                {
                    _sidePanelFocused = false;
                    Run(cmd, "");
                }
                return true;
        }

        switch (key.KeyChar)
        {
            case '[':
                CycleSidePanel(-1);
                return true;
            case ']':
                CycleSidePanel(1);
                return true;
            case '+' or '=':
                _sidePanelZoomed = false;
                _sidePanelRatio = Math.Clamp(_sidePanelRatio + 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case '-' or '_':
                _sidePanelZoomed = false;
                _sidePanelRatio = Math.Clamp(_sidePanelRatio - 0.04, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                PersistSidePanelSettings();
                Dirty = true;
                return true;
            case 'z' or 'Z':
                _sidePanelZoomed = !_sidePanelZoomed;
                _status = _sidePanelZoomed ? "左侧栏已放大" : "左侧栏已恢复默认宽度";
                Dirty = true;
                return true;
            case 'r' or 'R':
                RefreshSidebarChanges(force: true);
                Dirty = true;
                return true;
            case >= '1' and <= '9':
                var idx = key.KeyChar - '1';
                if (idx < FuiSidePanelCatalog.All.Length)
                    SelectSidePanelTab(FuiSidePanelCatalog.All[idx].Id);
                return true;
        }
        return true;
    }

    private void CycleSidePanel(int delta)
    {
        var all = FuiSidePanelCatalog.All;
        var current = Array.FindIndex(all, d => d.Id.Equals(_sidePanelId, StringComparison.OrdinalIgnoreCase));
        if (current < 0) current = 0;
        var next = (current + delta + all.Length) % all.Length;
        SelectSidePanelTab(all[next].Id);
    }

    private void SelectSidePanelTab(string id)
    {
        var desc = FuiSidePanelCatalog.Find(id);
        if (desc is null) return;
        _sidePanelId = desc.Id;
        _sidePanelScroll = 0;
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        _status = $"左侧栏 · {desc.Title}";
        Dirty = true;
    }

    private void PersistSidePanelSettings()
    {
        var updated = _settingsStore.Update(s => s with
        {
            SidePanelOpen = _sidePanelOpen,
            SidePanelId = _sidePanelId,
            SidePanelRatio = _sidePanelRatio
        });
        if (updated.Ok) _settings = _settingsStore.Current;
    }

    private void EnsureSidebarPanelData()
    {
        if (!_sidePanelOpen) return;
        if (_sidePanelId == "changes")
            RefreshSidebarChanges(force: false);
    }

    private void RefreshSidebarChanges(bool force)
    {
        if (_sidebarChangesTask is { IsCompleted: false }) return;
        if (!force && _sidebarChangesReport is not null &&
            string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal))
            return;
        var project = _active.Project;
        _sidebarChangesProject = project;
        _sidebarChangesTask = Task.Run(() => ChangeRangeQuery.WorkspaceAsync(project, token), token);
    }

    private void ObserveSidebarTasks()
    {
        if (_sidebarChangesTask is not { IsCompleted: true } task) return;
        _sidebarChangesTask = null;
        try
        {
            _sidebarChangesReport = task.GetAwaiter().GetResult();
            Dirty = true;
        }
        catch
        {
            // Keep sidebar resilient if git is unavailable in a temp/non-repo folder.
        }
    }

    private FuiSidePanelView? BuildSidePanelView()
    {
        if (!_sidePanelOpen) return null;
        var tabs = BuildSidePanelTabs();
        var lines = BuildSidePanelLines(_sidePanelId);
        var hint = _sidePanelFocused
            ? "←→ 切页 · ↑↓ 滚动 · +/- 宽 · z 缩放 · Enter 全屏 · Esc 回聊天"
            : "Ctrl+L 聚焦/关闭 · 点击标签切页";
        return new(_sidePanelId, _sidePanelFocused, _sidePanelZoomed, _sidePanelRatio, _sidePanelScroll, tabs, lines, hint);
    }

    private IReadOnlyList<FuiSidePanelTab> BuildSidePanelTabs()
    {
        var plan = CurrentPlan;
        var runningAgents = _agentActivity.RunningCount;
        var changeCount = _sidebarChangesReport is { Available: true } r ? r.Files.Count : 0;
        var planBadge = plan.HasItems ? $"{plan.Completed}/{plan.Items.Count}" : null;
        var agentBadge = runningAgents > 0 ? runningAgents.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var jobBadge = _agentActivity.Jobs.Count > 0 ? _agentActivity.Jobs.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var ctxBadge = _attachments.Count > 0 ? _attachments.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var chgBadge = changeCount > 0 ? changeCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        return
        [
            new("info", "ⓘ", "信息"),
            new("plan", "≡", "计划", planBadge),
            new("agents", "◆", "代理", agentBadge),
            new("jobs", "▸", "作业", jobBadge),
            new("context", "◈", "上下文", ctxBadge),
            new("changes", "⌗", "变更", chgBadge)
        ];
    }

    private IReadOnlyList<ScreenRow> BuildSidePanelLines(string id) => id switch
    {
        "plan" => BuildPlanSidebarLines(),
        "agents" => BuildAgentsSidebarLines(),
        "jobs" => BuildJobsSidebarLines(),
        "context" => BuildContextSidebarLines(),
        "changes" => BuildChangesSidebarLines(),
        _ => BuildInfoSidebarLines()
    };

    private IReadOnlyList<ScreenRow> BuildInfoSidebarLines()
    {
        var status = _active as IFuiStatusProvider;
        var mode = status?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode ?? "未知";
        var shortId = _active.Id.Length <= 12 ? _active.Id : _active.Id[..12];
        var lines = new List<ScreenRow>
        {
            new("会话", Ink.Header),
            new($"标题：{(string.IsNullOrWhiteSpace(CurrentSessionTitle) ? "(未命名)" : CurrentSessionTitle)}", Ink.Plain),
            new($"ID：{shortId}", Ink.Quiet),
            new($"目录：{Path.GetFileName(_active.Project.TrimEnd('\\', '/'))}", Ink.Info),
            new(""),
            new("模型与权限", Ink.Header),
            new($"模型：{_active.Model ?? "未配置"}", Ink.Assistant),
            new($"思考：{status?.ThinkingLevel ?? "默认"}", Ink.Plain),
            new($"权限：{FuiPermissionModes.Label(mode)}", Ink.User),
            new(""),
            new("状态", Ink.Header),
            new($"运行：{(_busy ? "运行中" : _status)}", _busy ? Ink.User : Ink.Status),
            new($"消息：{_lines.Count} 条 · 附件：{_attachments.Count}", Ink.Plain),
            new($"队列：{status?.QueuedCount ?? 0} · 子代理：{_agentActivity.RunningCount} 运行/{_agentActivity.Jobs.Count} 总", Ink.Plain)
        };
        if (status?.UsageSummary is { Length: > 0 } usage)
            lines.Add(new($"用量：{usage}", Ink.Quiet));
        if (status?.ContextWindow is { } win && win > 0)
        {
            var tok = status.ContextTokens ?? 0;
            lines.Add(new($"窗口：{tok:N0} / {win:N0}", Ink.Quiet));
        }
        return lines;
    }

    private IReadOnlyList<ScreenRow> BuildPlanSidebarLines()
    {
        var plan = CurrentPlan;
        if (!plan.HasItems)
            return [new("当前会话尚无计划", Ink.Quiet), new(""), new("在 /mode plan 或任务触发 update_plan 后显示。", Ink.Quiet)];
        var lines = new List<ScreenRow>
        {
            new($"进度：{plan.Completed}/{plan.Items.Count}", Ink.Header),
            new("")
        };
        foreach (var item in plan.Items)
        {
            var ink = item.State switch
            {
                FuiPlanItemState.Completed => Ink.Status,
                FuiPlanItemState.InProgress => Ink.User,
                _ => Ink.Plain
            };
            lines.Add(new($"{item.Glyph} {item.Number}. {item.Title}", ink));
        }
        if (!string.IsNullOrWhiteSpace(plan.Notes))
        {
            lines.Add(new(""));
            lines.Add(new("备注：" + plan.Notes, Ink.Quiet));
        }
        return lines;
    }

    private IReadOnlyList<ScreenRow> BuildAgentsSidebarLines()
    {
        if (_agentActivity.Jobs.Count == 0)
            return [new("尚无子代理活动", Ink.Quiet), new(""), new("主代理派生子任务后将在此实时更新。", Ink.Quiet)];
        var lines = new List<ScreenRow>
        {
            new($"运行中 {_agentActivity.RunningCount} · 总计 {_agentActivity.Jobs.Count}", Ink.Header),
            new("")
        };
        foreach (var job in _agentActivity.Jobs.Take(20))
        {
            var statusLabel = job.State switch
            {
                FuiAgentState.Running => "运行中",
                FuiAgentState.Completed => "完成",
                FuiAgentState.Failed => "失败",
                FuiAgentState.Cancelled => "取消",
                FuiAgentState.Truncated => "截断",
                _ => "未知"
            };
            var ink = job.State == FuiAgentState.Running ? Ink.User
                : job.State == FuiAgentState.Failed ? Ink.Error : Ink.Plain;
            lines.Add(new($"◆ {job.Agent} [{statusLabel}]", ink));
            if (!string.IsNullOrWhiteSpace(job.LastDetail))
                lines.Add(new("  " + TerminalText.SingleLine(job.LastDetail), Ink.Quiet));
        }
        return lines;
    }

    private IReadOnlyList<ScreenRow> BuildJobsSidebarLines()
    {
        var jobs = _agentActivity.Jobs;
        if (jobs.Count == 0)
            return [new("尚无后台作业记录", Ink.Quiet)];
        var running = jobs.Count(j => j.State == FuiAgentState.Running);
        var failed = jobs.Count(j => j.State == FuiAgentState.Failed);
        var done = jobs.Count(j => j.State == FuiAgentState.Completed);
        var lines = new List<ScreenRow>
        {
            new($"运行 {running} · 完成 {done} · 失败 {failed}", Ink.Header),
            new("")
        };
        foreach (var job in jobs.Take(20))
        {
            var ink = job.State == FuiAgentState.Running ? Ink.User
                : job.State == FuiAgentState.Failed ? Ink.Error : Ink.Status;
            lines.Add(new($"▸ {job.JobId} ({job.Agent})", ink));
            lines.Add(new($"  工具 {job.ToolCompleted}/{job.ToolStarted} · 事件 {job.EventCount}", Ink.Quiet));
        }
        return lines;
    }

    private IReadOnlyList<ScreenRow> BuildContextSidebarLines()
    {
        var status = _active as IFuiStatusProvider;
        var stats = FuiStats.From(_lines, _attachments, _agentActivity, CurrentExecutionMode);
        var lines = new List<ScreenRow>
        {
            new("上下文概览", Ink.Header),
            new($"模型：{_active.Model ?? "未配置"}", Ink.Assistant),
            new($"窗口：{(status?.ContextWindow is { } w && w > 0 ? $"{status.ContextTokens ?? 0:N0}/{w:N0}" : "未知")}", Ink.Plain),
            new($"消息：{stats.User + stats.Assistant} · 工具：{stats.Tools} · 错误：{stats.Errors}", Ink.Plain),
            new($"待发队列：{status?.QueuedCount ?? 0}", Ink.Plain),
            new(""),
            new($"待发附件 ({_attachments.Count})", Ink.Header)
        };
        if (_attachments.Count == 0)
        {
            lines.Add(new("无待发附件", Ink.Quiet));
        }
        else
        {
            foreach (var file in _attachments)
            {
                var kind = file.MimeType is not null ? "📷" : "📄";
                lines.Add(new($"{kind} {file.Path}", Ink.Info));
            }
        }
        return lines;
    }

    private IReadOnlyList<ScreenRow> BuildChangesSidebarLines()
    {
        if (_sidebarChangesTask is { IsCompleted: false })
            return [new("正在检查 Git 变更…", Ink.Quiet)];
        if (_sidebarChangesReport is null)
        {
            RefreshSidebarChanges(force: false);
            return [new("正在检查 Git 变更…", Ink.Quiet)];
        }
        if (!_sidebarChangesReport.Available)
            return [new("工作区不可用", Ink.Quiet), new(FuiChangeProjection.Overview(_sidebarChangesReport), Ink.Quiet)];
        if (_sidebarChangesReport.Files.Count == 0)
            return [new("工作区干净", Ink.Status), new(""), new("按 r 刷新，Enter 打开 /changes。", Ink.Quiet)];
        var entries = FuiChangeProjection.Entries(_sidebarChangesReport);
        var lines = new List<ScreenRow>
        {
            new($"Git 变更 ({entries.Count})", Ink.Header),
            new("")
        };
        foreach (var entry in entries.Take(30))
            lines.Add(new($"{entry.Glyph} {entry.File.Path}", Ink.Plain));
        return lines;
    }
}
