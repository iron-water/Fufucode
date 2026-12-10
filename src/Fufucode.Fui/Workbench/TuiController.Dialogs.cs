using Fufucode.Core;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private FuiDialog? _dialog;
    private Queue<TuiEvent.DialogRequest> _pendingExtensionDialogs = new();
    private FuiDialogHit? _draggingDialogSlider;
    private bool _draggingDialogScrollbar;
    private double _lastDialogRadioClickMs = double.NegativeInfinity;
    private string? _lastDialogRadioClickDialogId;
    private int _lastDialogRadioClickTab = -1;
    private int _lastDialogRadioClickField = -1;
    private int _lastDialogRadioClickOption = -1;
    private const double DialogRadioDoubleClickWindowMs = 650.0;

    internal FuiDialog? ActiveDialog => _dialog;

    private void ClearDialogRadioClick()
    {
        _lastDialogRadioClickMs = double.NegativeInfinity;
        _lastDialogRadioClickDialogId = null;
        _lastDialogRadioClickTab = -1;
        _lastDialogRadioClickField = -1;
        _lastDialogRadioClickOption = -1;
    }

    internal void OpenDialog(FuiDialog dialog)
    {
        ClosePicker();
        CloseCompletion();
        _inlineEdit = null;
        _previewBorderColor = null;
        _dialog = dialog;
        _draggingDialogSlider = null;
        _draggingDialogScrollbar = false;
        ClearDialogRadioClick();
        Dirty = true;
    }

    private void CloseDialog(bool invokeCancel = false)
    {
        var current = _dialog;
        _dialog = null;
        _previewBorderColor = null;
        _draggingDialogSlider = null;
        _draggingDialogScrollbar = false;
        ClearDialogRadioClick();
        if (invokeCancel && current is not null)
            current.OnCancel?.Invoke(current);
        TryPumpPendingExtensionDialog();
        Dirty = true;
    }

    private void EnqueueExtensionDialog(TuiEvent.DialogRequest request)
    {
        if (_dialog is null)
        {
            OpenExtensionDialog(request);
        }
        else
        {
            _pendingExtensionDialogs.Enqueue(request);
        }
    }

    private void DismissExtensionDialog(string id)
    {
        if (!_drainingBackgroundTab && _dialog is { IsExtensionDialog: true } current &&
            (string.Equals(current.Id, id, StringComparison.Ordinal) ||
             string.Equals(current.Id, "ask_user:" + id, StringComparison.Ordinal)))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            ClearDialogRadioClick();
            TryPumpPendingExtensionDialog();
            Dirty = true;
            return;
        }
        if (_pendingExtensionDialogs.Count == 0) return;
        var kept = _pendingExtensionDialogs.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToArray();
        _pendingExtensionDialogs.Clear();
        foreach (var item in kept) _pendingExtensionDialogs.Enqueue(item);
    }

    private void TryPumpPendingExtensionDialog()
    {
        if (_dialog is not null || _approvals.Count != 0) return;
        if (_pendingExtensionDialogs.Count > 0)
        {
            OpenExtensionDialog(_pendingExtensionDialogs.Dequeue());
            return;
        }
        TryPumpPendingInteractionDialog();
    }

    private void OpenExtensionDialog(TuiEvent.DialogRequest request)
    {
        if (request.Method == "ask_user")
        {
            var askDialog = FuiAskUserDialog.TryCreate(request, response => SendDialogResponse(request.Id, response));
            if (askDialog is null)
            {
                SendDialogResponse(request.Id, PiExtensionUiResponse.Cancel());
                return;
            }
            OpenDialog(askDialog);
            return;
        }

        var fields = new List<FuiDialogField>();
        if (!string.IsNullOrWhiteSpace(request.Body))
            fields.Add(FuiDialogField.Note("msg", request.Body));

        var buttons = new List<FuiDialogButton>();
        switch (request.Method)
        {
            case "select":
                var opts = (request.Options ?? []).Select(o => new FuiDialogOption(o, o)).ToArray();
                if (opts.Length == 0)
                {
                    SendDialogResponse(request.Id, PiExtensionUiResponse.Cancel());
                    return;
                }
                fields.Add(FuiDialogField.Radio("choice", "请选择一项：", opts, 0));
                buttons.Add(new("ok", "确认", Primary: true));
                buttons.Add(new("cancel", "取消"));
                break;

            case "input":
                fields.Add(FuiDialogField.TextInput("value", "请输入：", request.Prefill ?? "",
                    request.Placeholder ?? "输入文本后按 Enter 确定", multiline: false));
                buttons.Add(new("ok", "确定", Primary: true));
                buttons.Add(new("cancel", "取消"));
                break;

            case "editor":
                fields.Add(FuiDialogField.TextInput("value", "编辑内容（Enter 换行 · Ctrl+Enter 确定）：",
                    request.Prefill ?? "", request.Placeholder ?? "", multiline: true));
                buttons.Add(new("ok", "确定", Primary: true));
                buttons.Add(new("cancel", "取消"));
                break;

            default:
                buttons.Add(new("ok", "允许", Primary: true));
                buttons.Add(new("cancel", "拒绝", Destructive: true));
                break;
        }

        OpenDialog(new FuiDialog(
            request.Id,
            request.Title,
            fields,
            buttons,
            subtitle: $"来自会话的交互请求（{request.Method}）",
            isExtensionDialog: true,
            onSubmit: (buttonId, dlg) =>
            {
                if (buttonId != "ok")
                {
                    SendDialogResponse(request.Id, request.Method == "confirm"
                        ? PiExtensionUiResponse.Confirm(false)
                        : PiExtensionUiResponse.Cancel());
                    return;
                }
                var response = request.Method switch
                {
                    "confirm" => PiExtensionUiResponse.Confirm(true),
                    "select" => PiExtensionUiResponse.WithValue(dlg.FindField("choice")?.SelectedOptionValue ?? ""),
                    "input" or "editor" => PiExtensionUiResponse.WithValue(dlg.FindField("value")?.TextValue ?? ""),
                    _ => PiExtensionUiResponse.Cancel()
                };
                SendDialogResponse(request.Id, response);
            },
            onCancel: _ =>
            {
                SendDialogResponse(request.Id, request.Method == "confirm"
                    ? PiExtensionUiResponse.Confirm(false)
                    : PiExtensionUiResponse.Cancel());
            }));
    }

    private void SendDialogResponse(string id, PiExtensionUiResponse response)
    {
        if (_active is IFuiDialogSession dialogSession)
            _reply = Invoke(() => dialogSession.RespondDialogAsync(id, response, token));
        _status = response.Kind == PiExtensionUiResponseKind.Cancelled ? "已取消交互请求" : "已回复交互请求";
        Dirty = true;
    }

    private bool HandleDialogKey(ConsoleKeyInfo key)
    {
        if (_dialog is not { } dialog) return false;
        ClearDialogRadioClick();
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (ctrl && key.Key == ConsoleKey.V && dialog.FocusedField is { Kind: FuiDialogControlKind.TextInput })
        {
            if (_clipboard.TryReadText(out var pasted, out _))
                dialog.PasteText(pasted);
            Dirty = true;
            return true;
        }
        var (_, closed, buttonId, cancelled) = dialog.HandleKey(key);
        if (closed)
        {
            var resolvedButton = buttonId ?? dialog.PrimaryButtonId;
            if (!cancelled && dialog.OnBeforeSubmit is { } beforeSubmit && !beforeSubmit(resolvedButton, dialog))
            {
                Dirty = true;
                return true;
            }
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            if (cancelled) dialog.OnCancel?.Invoke(dialog);
            else dialog.OnSubmit?.Invoke(resolvedButton, dialog);
            TryPumpPendingExtensionDialog();
        }
        Dirty = true;
        return true;
    }

    private bool HandleDialogMouseClick(MouseEvent mouse, FuiDialogHit hit)
    {
        if (_dialog is not { } dialog) return false;
        var isDoubleClick = false;
        if (hit.Kind == FuiDialogHitKind.RadioOption)
        {
            var nowMs = mouse.TimestampMs ?? _clock();
            isDoubleClick = string.Equals(_lastDialogRadioClickDialogId, dialog.Id, StringComparison.Ordinal) &&
                _lastDialogRadioClickTab == dialog.ActiveTabIndex &&
                _lastDialogRadioClickField == hit.FieldIndex &&
                _lastDialogRadioClickOption == hit.SubIndex &&
                nowMs >= _lastDialogRadioClickMs &&
                nowMs - _lastDialogRadioClickMs <= DialogRadioDoubleClickWindowMs;
            if (isDoubleClick)
            {
                ClearDialogRadioClick();
            }
            else
            {
                _lastDialogRadioClickDialogId = dialog.Id;
                _lastDialogRadioClickTab = dialog.ActiveTabIndex;
                _lastDialogRadioClickField = hit.FieldIndex;
                _lastDialogRadioClickOption = hit.SubIndex;
                _lastDialogRadioClickMs = nowMs;
            }
        }
        else
        {
            ClearDialogRadioClick();
        }
        var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
        var chatCol = mouse.Column - chatOffsetX;
        var (closed, buttonId, cancelled, startSliderDrag) = dialog.HandleClick(hit, chatCol, isDoubleClick);
        if (startSliderDrag)
            _draggingDialogSlider = hit;
        if (closed)
        {
            var resolvedButton = buttonId ?? dialog.PrimaryButtonId;
            if (!cancelled && dialog.OnBeforeSubmit is { } beforeSubmit && !beforeSubmit(resolvedButton, dialog))
            {
                ClearDialogRadioClick();
                Dirty = true;
                return true;
            }
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            ClearDialogRadioClick();
            if (cancelled) dialog.OnCancel?.Invoke(dialog);
            else dialog.OnSubmit?.Invoke(resolvedButton, dialog);
            TryPumpPendingExtensionDialog();
        }
        Dirty = true;
        return true;
    }

    private bool HandleDialogScrollbarClickOrDrag(int mouseRow)
    {
        if (_dialog is not { } dialog || _lastFrame?.Mouse is not { DialogScrollbarTop: >= 0 } regions) return false;
        var span = Math.Max(1, regions.DialogScrollbarBottom - regions.DialogScrollbarTop);
        var ratio = Math.Clamp((mouseRow - regions.DialogScrollbarTop) / (double)span, 0.0, 1.0);
        dialog.Scroll = (int)Math.Round(ratio * Math.Max(0, regions.DialogMaxScroll));
        Dirty = true;
        return true;
    }

    private void OpenConfigResetConfirmDialog()
    {
        OpenDialog(new FuiDialog(
            "confirm:config-reset",
            "确认恢复默认配置",
            [
                FuiDialogField.Note("desc",
                    "将重置全部 25 项 FUI 界面/滚轮/侧栏设置与 16 项自定义快捷键为出厂默认值。\n不会删除任何会话历史、项目元数据或模型配置。")
            ],
            [
                new("confirm", "确认重置", Primary: true, Destructive: true),
                new("cancel", "取消")
            ],
            subtitle: "安全确认 · 防止误操作清空个人手调配置",
            footerHint: "Tab 切换按钮 · Enter 确认 · Esc 取消",
            onSubmit: (btn, _) =>
            {
                if (btn == "confirm")
                    ApplySettings(FuiSettings.Default, "已将全部 FUI 配置恢复为默认值。");
                else
                    _status = "已取消重置";
            },
            onCancel: _ => _status = "已取消重置"));
    }

    private void OpenLayoutStudioDialog()
    {
        var original = _settings;
        var originalLeftOpen = _sidePanelOpen;
        var originalLeftId = _sidePanelId;
        var originalLeftRatio = _sidePanelRatio;
        var originalLeftTimeline = _sidePanelTimeline;
        var originalRightOpen = _rightPanelOpen;
        var originalRightId = _rightPanelId;
        var originalRightRatio = _rightPanelRatio;
        var originalRightTimeline = _rightPanelTimeline;

        var tabOptions = FuiSidePanelCatalog.All
            .Select(t => new FuiDialogOption(t.Id, t.Title))
            .ToArray();
        int TabIdx(string id)
        {
            var idx = Array.FindIndex(tabOptions, o => string.Equals(o.Value, id, StringComparison.OrdinalIgnoreCase));
            return idx >= 0 ? idx : 0;
        }

        var fields = new List<FuiDialogField>
        {
            FuiDialogField.Toggle("left-open", "左侧栏开关", _sidePanelOpen, "快捷键 Ctrl+Alt+L",
                f => { _sidePanelOpen = f.BoolValue; Dirty = true; }),
            FuiDialogField.Slider("left-ratio", "左侧栏宽度", Math.Round(_sidePanelRatio * 100), 16, 55, step: 1, coarseStep: 5,
                v => $"{Math.Round(v):0}%",
                onLiveChange: f => { _sidePanelZoomed = false; _sidePanelRatio = Math.Round(f.NumericValue / 100.0, 3); Dirty = true; }),
            FuiDialogField.Segmented("left-tab", "左侧栏页签", tabOptions, TabIdx(_sidePanelId),
                onLiveChange: f => { _sidePanelId = f.SelectedOptionValue; EnsureSidebarPanelData(); Dirty = true; }),
            FuiDialogField.Toggle("left-timeline", "左侧栏刻度", _sidePanelTimeline, "贴边 1:1 会话刻度条",
                f => { _sidePanelTimeline = f.BoolValue; Dirty = true; }),
            FuiDialogField.Toggle("right-open", "右侧栏开关", _rightPanelOpen, "快捷键 Ctrl+Alt+R",
                f => { _rightPanelOpen = f.BoolValue; Dirty = true; }),
            FuiDialogField.Slider("right-ratio", "右侧栏宽度", Math.Round(_rightPanelRatio * 100), 16, 55, step: 1, coarseStep: 5,
                v => $"{Math.Round(v):0}%",
                onLiveChange: f => { _rightPanelZoomed = false; _rightPanelRatio = Math.Round(f.NumericValue / 100.0, 3); Dirty = true; }),
            FuiDialogField.Segmented("right-tab", "右侧栏页签", tabOptions, TabIdx(_rightPanelId),
                onLiveChange: f => { _rightPanelId = f.SelectedOptionValue; EnsureSidebarPanelData(); Dirty = true; }),
            FuiDialogField.Toggle("right-timeline", "右侧栏刻度", _rightPanelTimeline, "贴边 1:1 会话刻度条",
                f => { _rightPanelTimeline = f.BoolValue; Dirty = true; }),
            FuiDialogField.Slider("wheel-lines", "滚轮步进", _settings.WheelLines, 0, 20, step: 1, coarseStep: 5,
                v => v < 0.5 ? "自动加速" : $"{Math.Round(v):0} 行"),
            FuiDialogField.Slider("timeline-page", "刻度每页数", _settings.TimelinePageSize, 6, 40, step: 1, coarseStep: 4,
                v => $"{Math.Round(v):0} 轮"),
            FuiDialogField.Slider("max-draft", "输入最大行", _settings.MaxDraftRows, 2, 16, step: 1, coarseStep: 2,
                v => $"{Math.Round(v):0} 行")
        };

        void RestoreOriginal()
        {
            _sidePanelOpen = originalLeftOpen;
            _sidePanelId = originalLeftId;
            _sidePanelRatio = originalLeftRatio;
            _sidePanelTimeline = originalLeftTimeline;
            _rightPanelOpen = originalRightOpen;
            _rightPanelId = originalRightId;
            _rightPanelRatio = originalRightRatio;
            _rightPanelTimeline = originalRightTimeline;
            _settings = original;
            _status = "已取消布局调整并复原";
            Dirty = true;
        }

        OpenDialog(new FuiDialog(
            "studio:layout",
            "界面与侧栏交互调优",
            fields,
            [
                new("save", "应用并保存", Primary: true),
                new("defaults", "恢复默认"),
                new("cancel", "取消")
            ],
            subtitle: "拖动滑条或点击芯片可实时预览背后侧栏与排版变化",
            footerHint: "鼠标拖动滑条 · ←→ 微调 · Shift+←→ 大步调 · Space 开关 · Enter 保存",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "cancel") { RestoreOriginal(); return; }
                if (btn == "defaults")
                {
                    var reset = _settings with
                    {
                        SidePanelOpen = false,
                        SidePanelId = "info",
                        SidePanelRatio = FuiSidePanelCatalog.DefaultRatio,
                        SidePanelTimeline = true,
                        RightPanelOpen = false,
                        RightPanelId = "plan",
                        RightPanelRatio = FuiSidePanelCatalog.DefaultRightRatio,
                        RightPanelTimeline = true,
                        WheelLines = 0,
                        TimelinePageSize = FuiSidePanelCatalog.MaxTicksPerPage,
                        MaxDraftRows = 6
                    };
                    ApplySettings(reset, "已恢复默认界面与侧栏布局。");
                    return;
                }
                var next = _settings with
                {
                    SidePanelOpen = dlg.FindField("left-open")?.BoolValue ?? _sidePanelOpen,
                    SidePanelId = dlg.FindField("left-tab")?.SelectedOptionValue ?? _sidePanelId,
                    SidePanelRatio = Math.Clamp(Math.Round((dlg.FindField("left-ratio")?.NumericValue ?? 28) / 100.0, 3),
                        FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio),
                    SidePanelTimeline = dlg.FindField("left-timeline")?.BoolValue ?? _sidePanelTimeline,
                    RightPanelOpen = dlg.FindField("right-open")?.BoolValue ?? _rightPanelOpen,
                    RightPanelId = dlg.FindField("right-tab")?.SelectedOptionValue ?? _rightPanelId,
                    RightPanelRatio = Math.Clamp(Math.Round((dlg.FindField("right-ratio")?.NumericValue ?? 26) / 100.0, 3),
                        FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio),
                    RightPanelTimeline = dlg.FindField("right-timeline")?.BoolValue ?? _rightPanelTimeline,
                    WheelLines = (int)Math.Round(dlg.FindField("wheel-lines")?.NumericValue ?? _settings.WheelLines),
                    TimelinePageSize = (int)Math.Round(dlg.FindField("timeline-page")?.NumericValue ?? _settings.TimelinePageSize),
                    MaxDraftRows = (int)Math.Round(dlg.FindField("max-draft")?.NumericValue ?? _settings.MaxDraftRows)
                };
                ApplySettings(next, "已保存界面与侧栏调优配置。");
            },
            onCancel: _ => RestoreOriginal()));
    }

    private void OpenDetachMultiSelectDialog()
    {
        if (_attachments.Count == 0)
        {
            Info("当前没有待发附件。");
            return;
        }
        var opts = _attachments.Select(f =>
        {
            var icon = f.MimeType is not null ? "📷" : "📄";
            var hint = f.MimeType is not null && f.ImageWidth > 0 ? $"{f.ImageWidth}×{f.ImageHeight}" : f.Source.ToString();
            return new FuiDialogOption(f.Path, $"{icon} {f.Path}", hint);
        }).ToArray();

        OpenDialog(new FuiDialog(
            "dialog:detach",
            $"管理草稿附件（共 {_attachments.Count} 项）",
            [
                FuiDialogField.Checkbox("files", "勾选要移除的附件（点击或 Space 切换）：", opts, [0])
            ],
            [
                new("remove", "移除已选", Primary: true, Destructive: true),
                new("remove-all", "清空全部", Destructive: true),
                new("cancel", "取消")
            ],
            subtitle: "支持多选批量移除，未勾选项将保留在草稿中",
            footerHint: "↑↓ 移动 · Space/点击勾选 · Enter 移除已选 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "cancel") { _status = "已取消附件管理"; return; }
                if (btn == "remove-all")
                {
                    var n = _attachments.Count;
                    ClearAllAttachments();
                    Info($"已清空全部 {n} 个草稿附件。");
                    return;
                }
                var selected = dlg.FindField("files")?.CheckedOptionValues ?? [];
                if (selected.Length == 0)
                {
                    _status = "未勾选任何附件";
                    return;
                }
                var set = new HashSet<string>(selected, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var toRemove = _attachments.Where(a => set.Contains(a.Path)).ToArray();
                foreach (var rem in toRemove) DetachAttachment(rem);
                var removed = toRemove.Length;
                Info($"已移除 {removed} 个附件，剩余 {_attachments.Count} 个。");
            },
            onCancel: _ => _status = "已取消附件管理"));
    }

    private void OpenThinkingSliderDialog(IReadOnlyList<FuiChoice> choices)
    {
        if (choices.Count == 0) return;
        var currentIdx = 0;
        for (var i = 0; i < choices.Count; i++)
        {
            if (string.Equals(choices[i].Detail, "当前", StringComparison.Ordinal))
            {
                currentIdx = i;
                break;
            }
        }
        var opts = choices.Select(c => new FuiDialogOption(c.Value, c.Label, c.Detail)).ToArray();
        FuiDialogField? slider = null;
        FuiDialogField? segmented = null;
        var syncing = false;

        slider = FuiDialogField.Slider(
            "effort-slider",
            "推理强度档位",
            currentIdx,
            0,
            Math.Max(0, opts.Length - 1),
            step: 1,
            coarseStep: 1,
            v =>
            {
                var i = Math.Clamp((int)Math.Round(v), 0, opts.Length - 1);
                return opts[i].Label;
            },
            onLiveChange: f =>
            {
                if (syncing || segmented is null) return;
                syncing = true;
                segmented.SelectedIndex = Math.Clamp((int)Math.Round(f.NumericValue), 0, opts.Length - 1);
                syncing = false;
            });

        segmented = FuiDialogField.Segmented(
            "effort-chips",
            "快捷档位",
            opts,
            currentIdx,
            onLiveChange: f =>
            {
                if (syncing || slider is null) return;
                syncing = true;
                slider.SetNumericSnapped(f.SelectedIndex);
                syncing = false;
            });

        OpenDialog(new FuiDialog(
            "dialog:thinking",
            "切换推理 / 思考强度",
            [
                FuiDialogField.Note("desc", "拖动滑条或直接点击下方档位芯片选择推理强度，确认后立即生效并同步当前会话。"),
                slider,
                segmented
            ],
            [
                new("apply", "应用档位", Primary: true),
                new("cancel", "取消")
            ],
            subtitle: $"当前模型：{_active.Model ?? "未配置"}",
            footerHint: "鼠标拖动滑条或点击芯片 · ←→ 切换档位 · Enter 应用 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn != "apply") { _status = "已取消切换思考等级"; return; }
                var idx = Math.Clamp((int)Math.Round(dlg.FindField("effort-slider")?.NumericValue ?? currentIdx), 0, opts.Length - 1);
                if (FuiCommands.Get("thinking") is { } thinkingCmd && CanRun(thinkingCmd, opts[idx].Value))
                    Run(thinkingCmd, opts[idx].Value);
            },
            onCancel: _ => _status = "已取消切换思考等级"));
    }

    private void OpenBorderColorPaletteDialog()
    {
        var original = _settings.BorderColor;
        var pendingValue = original;
        var initialRgb = FuiBorderColors.ResolvePreviewRgb(original, isDark: true);
        var swatches = FuiBorderColors.BuildPaletteSwatches();

        FuiDialogOption[] presetOptions =
        [
            new(FuiBorderColors.BlueId, "深蓝"),
            new(FuiBorderColors.WindowsId, "Windows"),
            new("gray", "暗灰"),
            new("cyan", "青色"),
            new("yellow", "暖黄"),
            new("purple", "柔紫")
        ];
        var initialPresetIdx = Array.FindIndex(presetOptions,
            o => string.Equals(o.Value, original, StringComparison.OrdinalIgnoreCase));
        if (initialPresetIdx < 0) initialPresetIdx = 0;

        FuiDialogField? presetsField = null;
        FuiDialogField? paletteField = null;
        FuiDialogField? rSlider = null;
        FuiDialogField? gSlider = null;
        FuiDialogField? bSlider = null;
        FuiDialogField? hexInput = null;
        var syncing = false;

        void ApplyPreview(string settingValue, int rgb, bool syncPreset, bool syncPalette, bool syncSliders, bool syncHex)
        {
            pendingValue = settingValue;
            _previewBorderColor = settingValue;
            syncing = true;
            try
            {
                if (syncPreset && presetsField is not null)
                {
                    var pIdx = Array.FindIndex(presetOptions,
                        o => string.Equals(o.Value, settingValue, StringComparison.OrdinalIgnoreCase));
                    if (pIdx >= 0) presetsField.SelectedIndex = pIdx;
                }
                if (syncPalette && paletteField is not null)
                    paletteField.SyncColorRgb(rgb);
                if (syncSliders)
                {
                    if (rSlider is not null) rSlider.NumericValue = (rgb >> 16) & 0xFF;
                    if (gSlider is not null) gSlider.NumericValue = (rgb >> 8) & 0xFF;
                    if (bSlider is not null) bSlider.NumericValue = rgb & 0xFF;
                }
                if (syncHex && hexInput is not null)
                {
                    var formatted = FuiBorderColors.FormatHex(rgb);
                    hexInput.TextValue = formatted;
                    hexInput.TextCursor = formatted.Length;
                }
            }
            finally
            {
                syncing = false;
            }
            Dirty = true;
        }

        presetsField = FuiDialogField.Segmented(
            "presets",
            "快捷预设",
            presetOptions,
            initialPresetIdx,
            onLiveChange: f =>
            {
                if (syncing) return;
                var presetId = f.SelectedOptionValue;
                var rgb = FuiBorderColors.ResolvePreviewRgb(presetId, isDark: true);
                ApplyPreview(presetId, rgb, syncPreset: false, syncPalette: true, syncSliders: true, syncHex: true);
            });

        paletteField = FuiDialogField.ColorPalette(
            "palette",
            "TrueColor 调色板",
            swatches,
            FuiBorderColors.PaletteColumns,
            initialRgb,
            onLiveChange: f =>
            {
                if (syncing) return;
                var hex = FuiBorderColors.FormatHex(f.ColorRgb);
                ApplyPreview(hex, f.ColorRgb, syncPreset: false, syncPalette: false, syncSliders: true, syncHex: true);
            });

        void OnSliderChanged(FuiDialogField _)
        {
            if (syncing || rSlider is null || gSlider is null || bSlider is null) return;
            var r = Math.Clamp((int)Math.Round(rSlider.NumericValue), 0, 255);
            var g = Math.Clamp((int)Math.Round(gSlider.NumericValue), 0, 255);
            var b = Math.Clamp((int)Math.Round(bSlider.NumericValue), 0, 255);
            var rgb = (r << 16) | (g << 8) | b;
            ApplyPreview(FuiBorderColors.FormatHex(rgb), rgb, syncPreset: false, syncPalette: true, syncSliders: false, syncHex: true);
        }

        rSlider = FuiDialogField.Slider("r", "红 (R)", (initialRgb >> 16) & 0xFF, 0, 255, step: 5, coarseStep: 20,
            v => ((int)Math.Round(v)).ToString(System.Globalization.CultureInfo.InvariantCulture), onLiveChange: OnSliderChanged);
        gSlider = FuiDialogField.Slider("g", "绿 (G)", (initialRgb >> 8) & 0xFF, 0, 255, step: 5, coarseStep: 20,
            v => ((int)Math.Round(v)).ToString(System.Globalization.CultureInfo.InvariantCulture), onLiveChange: OnSliderChanged);
        bSlider = FuiDialogField.Slider("b", "蓝 (B)", initialRgb & 0xFF, 0, 255, step: 5, coarseStep: 20,
            v => ((int)Math.Round(v)).ToString(System.Globalization.CultureInfo.InvariantCulture), onLiveChange: OnSliderChanged);

        hexInput = FuiDialogField.TextInput(
            "hex",
            "自定义 HEX（支持 #RGB / #RRGGBB）",
            FuiBorderColors.FormatHex(initialRgb),
            "#2F5A8F",
            onLiveChange: f =>
            {
                if (syncing) return;
                if (FuiBorderColors.TryParseHex(f.TextValue, out var rgb))
                    ApplyPreview(FuiBorderColors.FormatHex(rgb), rgb, syncPreset: false, syncPalette: true, syncSliders: true, syncHex: false);
            });

        var dialog = new FuiDialog(
            "dialog:border-color",
            "框线配色 · 调色板",
            [presetsField, paletteField, rSlider, gSlider, bSlider, hexInput],
            [
                new("apply", "确定应用", Primary: true),
                new("default", "恢复深蓝默认"),
                new("cancel", "取消")
            ],
            subtitle: $"当前：{FuiBorderColors.FormatLabel(original)} · 点击色块、拖动 RGB 滑条或输入 HEX 实时预览边框",
            footerHint: "点击色块 / ←→↑↓ 选色 · 拖动 RGB · Tab 切控件 · Enter 应用 · Esc 还原",
            onSubmit: (btn, dlg) =>
            {
                _previewBorderColor = null;
                if (btn == "cancel")
                {
                    _status = "已取消框线配色调整";
                    return;
                }
                if (btn == "default")
                {
                    SetSetting("border-color", FuiBorderColors.DefaultId, announce: true, preserveScroll: true);
                    return;
                }
                var finalValue = pendingValue;
                var typedHex = dlg.FindField("hex")?.TextValue.Trim() ?? "";
                if (typedHex.Length > 0 && FuiBorderColors.TryParseHex(typedHex, out var typedRgb) &&
                    !FuiBorderColors.PresetIds.Contains(finalValue, StringComparer.OrdinalIgnoreCase))
                {
                    finalValue = FuiBorderColors.FormatHex(typedRgb);
                }
                SetSetting("border-color", finalValue, announce: true, preserveScroll: true);
            },
            onCancel: _ =>
            {
                _previewBorderColor = null;
                _status = "已取消框线配色调整";
            });
        // Focus the 2D color palette grid immediately so arrows & swatches work right away.
        dialog.FocusField(1);
        OpenDialog(dialog);
    }
}
