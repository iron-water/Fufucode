using System.Collections.Concurrent;
using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private const string PluginInteractionDialogPrefix = "plugin-ui:";

    private interface IPendingPluginDialog
    {
        string Id { get; }
        FuiDialog CreateDialog();
        void FailClosed();
        void Cancel(CancellationToken ct);
    }

    private sealed class PendingPluginDialog<T>(
        string id,
        Func<Action<T>, Action, FuiDialog> buildDialog,
        TaskCompletionSource<T> tcs,
        Action<string> onFinished) : IPendingPluginDialog
    {
        private CancellationTokenRegistration _registration;
        public string Id => id;

        public void RegisterCancellation(CancellationToken ct, Action<string> onCancelRequested)
        {
            if (!ct.CanBeCanceled) return;
            _registration = ct.Register(() =>
            {
                onCancelRequested(id);
                Cancel(ct);
            });
        }

        public FuiDialog CreateDialog() =>
            buildDialog(CompleteWithValue, FailClosed);

        private void CompleteWithValue(T value)
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetResult(value);
        }

        public void FailClosed()
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetResult(default!);
        }

        public void Cancel(CancellationToken ct)
        {
            _registration.Dispose();
            onFinished(id);
            tcs.TrySetCanceled(ct);
        }
    }

    private sealed class PluginInteractionSink(TuiController controller) : FuiPluginInteraction.ISink
    {
        public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct) =>
            controller.EnqueuePluginSelectAsync(title, options, ct);

        public Task<bool> ConfirmAsync(string title, string message, CancellationToken ct) =>
            controller.EnqueuePluginConfirmAsync(title, message, ct);

        public Task<string?> InputAsync(string title, string? placeholder, string? initialValue, CancellationToken ct) =>
            controller.EnqueuePluginTextDialogAsync(title, placeholder, initialValue, multiline: false, ct);

        public Task<string?> EditAsync(string title, string? prefill, CancellationToken ct) =>
            controller.EnqueuePluginTextDialogAsync(title, null, prefill, multiline: true, ct);

        public void Notify(string message, PluginNoticeLevel level) =>
            controller.EnqueuePluginNotice(message, level);

        public void SetStatus(string key, string? text) =>
            controller.EnqueuePluginStatus(key, text);
    }

    private abstract record PluginUiPendingEvent
    {
        public sealed record Dialog(IPendingPluginDialog Request) : PluginUiPendingEvent;
        public sealed record DismissDialog(string Id) : PluginUiPendingEvent;
        public sealed record Notice(string Message, PluginNoticeLevel Level) : PluginUiPendingEvent;
        public sealed record Status(string Key, string? Text) : PluginUiPendingEvent;
    }

    private readonly ConcurrentQueue<PluginUiPendingEvent> _pendingPluginUi = new();
    private readonly Queue<IPendingPluginDialog> _pendingPluginDialogs = new();
    private readonly Dictionary<string, IPendingPluginDialog> _livePluginDialogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pluginStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pluginDialogGate = new();
    private PluginInteractionSink? _pluginInteractionSink;
    private bool _pluginInteractionDisposed;

    private string? _selectedPluginId;
    private string? _selectedPluginPanelId;
    private PluginSettingField? _pendingPluginSettingField;
    private string? _pendingPluginSettingKey;

    private void AttachPluginInteraction(ITuiSession session)
    {
        if (session is not IFuiPluginSession pluginSession) return;
        _pluginInteractionSink ??= new PluginInteractionSink(this);
        pluginSession.AttachPluginInteraction(_pluginInteractionSink);
    }

    private void DetachPluginInteraction(ITuiSession session)
    {
        if (_pluginInteractionSink is { } sink && session is IFuiPluginSession pluginSession)
            pluginSession.DetachPluginInteraction(sink);
    }

    private Task<string?> EnqueuePluginSelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct)
    {
        var opts = (options ?? []).Where(o => o is not null).Select(o => new FuiDialogOption(o, o)).ToArray();
        if (opts.Length == 0) return Task.FromResult<string?>(null);

        return EnqueuePluginDialogAsync<string?>((dialogId, complete, cancel) => new FuiDialog(
            dialogId,
            string.IsNullOrWhiteSpace(title) ? "选择" : title,
            [FuiDialogField.Radio("choice", "", opts, 0)],
            [new("ok", "确定", Primary: true), new("cancel", "取消")],
            footerHint: "↑↓ 选择 · Enter 确定 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn == "ok")
                    complete(dlg.FindField("choice")?.SelectedOptionValue);
                else
                    cancel();
            },
            onCancel: _ => cancel()), ct);
    }

    private Task<bool> EnqueuePluginConfirmAsync(string title, string message, CancellationToken ct) =>
        EnqueuePluginDialogAsync<bool>((dialogId, complete, cancel) =>
        {
            var fields = string.IsNullOrWhiteSpace(message)
                ? Array.Empty<FuiDialogField>()
                : [FuiDialogField.Note("msg", message)];
            return new FuiDialog(
                dialogId,
                string.IsNullOrWhiteSpace(title) ? "确认" : title,
                fields,
                [new("confirm", "确认", Primary: true), new("cancel", "取消")],
                footerHint: "Tab 切换 · Enter 确认 · Esc 取消",
                onSubmit: (btn, _) => complete(btn == "confirm"),
                onCancel: _ => cancel());
        }, ct);

    private Task<string?> EnqueuePluginTextDialogAsync(
        string title,
        string? placeholder,
        string? initialValue,
        bool multiline,
        CancellationToken ct) =>
        EnqueuePluginDialogAsync<string?>((dialogId, complete, cancel) =>
        {
            var effectiveTitle = string.IsNullOrWhiteSpace(title) ? (multiline ? "编辑" : "输入") : title;
            return new FuiDialog(
                dialogId,
                effectiveTitle,
                [FuiDialogField.TextInput("value", effectiveTitle, initialValue ?? "", placeholder ?? "", multiline: multiline)],
                [new("ok", "确定", Primary: true), new("cancel", "取消")],
                footerHint: multiline ? "Enter 换行 · Ctrl+Enter 确定 · Esc 取消" : "Enter 确定 · Esc 取消",
                onSubmit: (btn, dlg) =>
                {
                    if (btn == "ok")
                        complete(dlg.FindField("value")?.TextValue ?? "");
                    else
                        cancel();
                },
                onCancel: _ => cancel());
        }, ct);

    private Task<T> EnqueuePluginDialogAsync<T>(
        Func<string, Action<T>, Action, FuiDialog> buildDialog,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogId = PluginInteractionDialogPrefix + Guid.NewGuid().ToString("N");
        PendingPluginDialog<T> pending;

        lock (_pluginDialogGate)
        {
            if (_pluginInteractionDisposed)
                return Task.FromResult(default(T)!);

            pending = new PendingPluginDialog<T>(
                dialogId,
                (complete, cancel) => buildDialog(dialogId, complete, cancel),
                tcs,
                id =>
                {
                    lock (_pluginDialogGate) _livePluginDialogs.Remove(id);
                });

            _livePluginDialogs[dialogId] = pending;
        }

        pending.RegisterCancellation(ct, id =>
        {
            _pendingPluginUi.Enqueue(new PluginUiPendingEvent.DismissDialog(id));
            _wake?.Invoke();
        });

        _pendingPluginUi.Enqueue(new PluginUiPendingEvent.Dialog(pending));
        _wake?.Invoke();
        return tcs.Task;
    }

    private void EnqueuePluginNotice(string message, PluginNoticeLevel level)
    {
        lock (_pluginDialogGate)
        {
            if (_pluginInteractionDisposed) return;
        }
        _pendingPluginUi.Enqueue(new PluginUiPendingEvent.Notice(message, level));
        _wake?.Invoke();
    }

    private void EnqueuePluginStatus(string key, string? text)
    {
        lock (_pluginDialogGate)
        {
            if (_pluginInteractionDisposed) return;
        }
        _pendingPluginUi.Enqueue(new PluginUiPendingEvent.Status(key, text));
        _wake?.Invoke();
    }

    private void DrainPluginUiEvents()
    {
        while (_pendingPluginUi.TryDequeue(out var ev))
        {
            Dirty = true;
            switch (ev)
            {
                case PluginUiPendingEvent.Notice notice:
                    if (notice.Level == PluginNoticeLevel.Error)
                        Error(notice.Message);
                    else if (notice.Level == PluginNoticeLevel.Warning)
                    {
                        AppendLine("info", "[警告] " + notice.Message);
                        _scroll = 0;
                    }
                    else
                        Info(notice.Message);
                    break;

                case PluginUiPendingEvent.Status status:
                    var clean = string.IsNullOrWhiteSpace(status.Text) ? null : TerminalText.SingleLine(status.Text).Trim();
                    if (string.IsNullOrEmpty(clean))
                        _pluginStatuses.Remove(status.Key);
                    else
                        _pluginStatuses[status.Key] = clean;
                    break;

                case PluginUiPendingEvent.Dialog dlg:
                    _pendingPluginDialogs.Enqueue(dlg.Request);
                    TryPumpPendingPluginDialog();
                    break;

                case PluginUiPendingEvent.DismissDialog dismiss:
                    DismissPendingPluginDialog(dismiss.Id);
                    break;
            }
        }
    }

    private void TryPumpPendingPluginDialog()
    {
        if (_dialog is not null || _approvals.Count != 0) return;
        while (_pendingPluginDialogs.Count > 0)
        {
            var next = _pendingPluginDialogs.Dequeue();
            bool stillLive;
            lock (_pluginDialogGate) stillLive = _livePluginDialogs.ContainsKey(next.Id);
            if (!stillLive) continue;
            OpenDialog(next.CreateDialog());
            return;
        }
    }

    private void DismissPendingPluginDialog(string id)
    {
        if (_dialog is { } current && string.Equals(current.Id, id, StringComparison.Ordinal))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            TryPumpPendingExtensionDialog();
            Dirty = true;
            return;
        }
        if (_pendingPluginDialogs.Count == 0) return;
        var kept = _pendingPluginDialogs.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToArray();
        _pendingPluginDialogs.Clear();
        foreach (var item in kept) _pendingPluginDialogs.Enqueue(item);
    }

    private void FailClosedPendingPluginDialogs(bool markDisposed = false)
    {
        IPendingPluginDialog[] toFail;
        lock (_pluginDialogGate)
        {
            if (markDisposed) _pluginInteractionDisposed = true;
            toFail = _livePluginDialogs.Values.ToArray();
            _livePluginDialogs.Clear();
        }
        _pendingPluginDialogs.Clear();
        while (_pendingPluginUi.TryDequeue(out var ev))
        {
            if (ev is PluginUiPendingEvent.Dialog d)
                d.Request.FailClosed();
        }
        foreach (var item in toFail)
            item.FailClosed();
        if (_dialog is { } current && current.Id.StartsWith(PluginInteractionDialogPrefix, StringComparison.Ordinal))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
        }
    }

    private void Plugins(string argument)
    {
        var trimmed = argument.Trim();
        if (_active is not IFuiPluginSession pluginSession)
        {
            if (trimmed.Length == 0 || !IsPluginCommandVerb(trimmed))
                OpenEmptyPanel("plugins", FuiPluginsWorkbench.Title, FuiPluginsWorkbench.EmptyUnavailable,
                    FuiOverlayKind.Plugins, FuiPluginsWorkbench.ListFooter);
            else
                Error(FuiPluginsWorkbench.EmptyUnavailable);
            return;
        }

        if (trimmed.Length == 0)
        {
            OpenPluginsPicker(pluginSession);
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";

        switch (verb)
        {
            case "install" or "enable" or "disable" or "uninstall" or "update" or "info":
                if (rest.Length == 0)
                {
                    Error($"用法：/plugins {verb} <插件 ID>");
                    return;
                }
                if (verb == "info")
                {
                    OpenPluginDetailById(pluginSession, rest);
                    return;
                }
                Begin("plugins", async ct =>
                {
                    var notice = FuiPluginsWorkbench.ExecuteLifecycleAction(
                        pluginSession.PluginManager, pluginSession.RefreshPluginTools, verb, rest);
                    var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                    return new Result(Action: new(notice), Runtime: catalog);
                });
                return;

            case "list":
                OpenPluginsPicker(pluginSession, query: rest);
                return;

            default:
                OpenPluginsPicker(pluginSession, query: trimmed);
                return;
        }
    }

    private static bool IsPluginCommandVerb(string trimmed)
    {
        var sep = trimmed.IndexOfAny([' ', '\t']);
        var verb = (sep < 0 ? trimmed : trimmed[..sep]).ToLowerInvariant();
        return verb is "install" or "enable" or "disable" or "uninstall" or "update" or "info";
    }

    private void OpenPluginsPicker(IFuiPluginSession pluginSession, string query = "", string? selectedValue = null)
    {
        Begin("plugins", _ =>
        {
            var choices = FuiPluginsWorkbench.BuildListChoices(pluginSession.PluginManager);
            return Task.FromResult(new Result(
                Choices: choices,
                Title: FuiPluginsWorkbench.Title,
                Query: query,
                SelectedValue: selectedValue,
                Message: FuiPluginsWorkbench.EmptyPlugins,
                Footer: FuiPluginsWorkbench.ListFooter,
                PanelKind: FuiOverlayKind.Plugins));
        }, cancellable: true);
    }

    private void OpenPluginDetailById(IFuiPluginSession pluginSession, string rawId, string? selectedValue = null)
    {
        Begin("plugin-detail", _ =>
        {
            var id = FuiPluginsWorkbench.ResolvePluginId(rawId);
            var entry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, id)!;
            _selectedPluginId = entry.Definition.Id;
            return Task.FromResult(new Result(
                Choices: FuiPluginsWorkbench.BuildDetailChoices(entry),
                Title: $"{entry.Definition.Name} · {entry.Definition.Id}",
                SelectedValue: selectedValue,
                Footer: FuiPluginsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Plugins));
        }, cancellable: true);
    }

    private void OpenPluginDataPanel(
        IFuiPluginSession pluginSession,
        string pluginId,
        string panelId,
        string? selectedValue = null)
    {
        Begin("plugin-panel", _ =>
        {
            var entry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId)
                ?? throw new ArgumentException($"未知插件 '{pluginId}'。");
            var panel = entry.DataPanels.FirstOrDefault(p =>
                    string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"插件 '{pluginId}' 未注册数据面板 '{panelId}'。");
            _selectedPluginId = entry.Definition.Id;
            _selectedPluginPanelId = panel.PanelId;
            var choices = FuiPluginsWorkbench.BuildPanelChoices(entry, panel, out var snapshot);
            var title = string.IsNullOrWhiteSpace(snapshot.Title) ? panel.Title : snapshot.Title;
            return Task.FromResult(new Result(
                Choices: choices,
                Title: $"{entry.Definition.Name} · {title}",
                SelectedValue: selectedValue,
                Footer: FuiPluginsWorkbench.PanelFooter,
                PanelKind: FuiOverlayKind.Plugins));
        }, cancellable: true);
    }

    private void AcceptPluginListChoice(FuiChoice choice)
    {
        if (_active is not IFuiPluginSession pluginSession)
        {
            Error(FuiPluginsWorkbench.EmptyUnavailable);
            return;
        }
        OpenPluginDetailById(pluginSession, choice.Value);
    }

    private void AcceptPluginDetailChoice(FuiChoice choice)
    {
        if (_active is not IFuiPluginSession pluginSession || string.IsNullOrWhiteSpace(_selectedPluginId))
        {
            Error(FuiPluginsWorkbench.EmptyUnavailable);
            return;
        }
        var pluginId = _selectedPluginId;

        if (choice.Value == "back")
        {
            OpenPluginsPicker(pluginSession, selectedValue: pluginId);
            return;
        }

        if (choice.Value is "info" or "error")
        {
            Info(choice.Detail ?? choice.Label);
            OpenPluginDetailById(pluginSession, pluginId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var verb = choice.Value["action:".Length..];
            Begin("plugin-detail", async ct =>
            {
                var notice = FuiPluginsWorkbench.ExecuteLifecycleAction(
                    pluginSession.PluginManager, pluginSession.RefreshPluginTools, verb, pluginId);
                var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                var updated = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId)!;
                return new Result(
                    Action: new(notice),
                    Choices: FuiPluginsWorkbench.BuildDetailChoices(updated),
                    Title: $"{updated.Definition.Name} · {updated.Definition.Id}",
                    Footer: FuiPluginsWorkbench.DetailFooter,
                    PanelKind: FuiOverlayKind.Plugins,
                    Runtime: catalog);
            });
            return;
        }

        if (choice.Value.StartsWith("panel:", StringComparison.Ordinal))
        {
            var panelId = choice.Value["panel:".Length..];
            OpenPluginDataPanel(pluginSession, pluginId, panelId);
            return;
        }

        if (choice.Value.StartsWith("setting:", StringComparison.Ordinal))
        {
            var entry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId);
            if (entry is null || !FuiPluginsWorkbench.TryFindSetting(entry, choice.Value, out var section, out var field))
            {
                Error("设置项已失效。");
                OpenPluginDetailById(pluginSession, pluginId);
                return;
            }
            ActivatePluginSettingField(pluginSession, entry, section, field, choice.Value);
        }
    }

    private void ActivatePluginSettingField(
        IFuiPluginSession pluginSession,
        FuiPluginsWorkbench.PluginEntry entry,
        PluginSettingsSection section,
        PluginSettingField field,
        string settingChoiceKey)
    {
        var pluginId = entry.Definition.Id;
        var current = FuiPluginsWorkbench.ReadSettingRaw(field, out _);

        switch (field.Kind)
        {
            case PluginSettingFieldKind.Toggle:
                var next = FuiPluginsWorkbench.IsTruthy(current) ? "false" : "true";
                WritePluginSettingAsync(pluginSession, pluginId, settingChoiceKey, field, next);
                return;

            case PluginSettingFieldKind.Choice:
                if (field.Choices is null || field.Choices.Count == 0)
                {
                    Error($"设置项 '{field.Label}' 未声明可选项。");
                    OpenPluginDetailById(pluginSession, pluginId, selectedValue: settingChoiceKey);
                    return;
                }
                _pendingPluginSettingField = field;
                _pendingPluginSettingKey = settingChoiceKey;
                var choices = field.Choices.Select(opt =>
                {
                    var isCurrent = string.Equals(opt, current, StringComparison.OrdinalIgnoreCase);
                    return new FuiChoice(
                        opt,
                        (isCurrent ? "● " : "○ ") + opt,
                        isCurrent ? "当前" : null);
                }).ToArray();
                OpenPicker(
                    "plugin-setting-choice",
                    $"{entry.Definition.Name} · {field.Label}",
                    choices,
                    options: new(PreserveOrder: true, Footer: FuiPluginsWorkbench.ChoiceFooter, Kind: FuiOverlayKind.Plugins),
                    selectedValue: field.Choices.FirstOrDefault(o => string.Equals(o, current, StringComparison.OrdinalIgnoreCase)));
                return;

            case PluginSettingFieldKind.Number:
            case PluginSettingFieldKind.Text:
                OpenPluginSettingInputDialog(pluginSession, entry, section, field, settingChoiceKey, current);
                return;
        }
    }

    private void OpenPluginSettingInputDialog(
        IFuiPluginSession pluginSession,
        FuiPluginsWorkbench.PluginEntry entry,
        PluginSettingsSection section,
        PluginSettingField field,
        string settingChoiceKey,
        string currentValue)
    {
        var pluginId = entry.Definition.Id;
        var fields = new List<FuiDialogField>(2);
        var range = field.Kind == PluginSettingFieldKind.Number ? FuiPluginsWorkbench.FormatRange(field) : "";
        if (range.Length > 0)
            fields.Add(FuiDialogField.Note("meta", $"{section.Namespace}.{field.Key} · {range}"));
        fields.Add(FuiDialogField.TextInput(
            "value",
            field.Label,
            currentValue,
            placeholder: range,
            multiline: false));

        OpenDialog(new FuiDialog(
            "dialog:plugin-setting",
            $"{entry.Definition.Name} · {field.Label}",
            fields,
            [new("ok", "保存", Primary: true), new("cancel", "取消")],
            footerHint: "Enter 保存 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn != "ok")
                {
                    OpenPluginDetailById(pluginSession, pluginId, selectedValue: settingChoiceKey);
                    return;
                }
                var raw = dlg.FindField("value")?.TextValue ?? "";
                WritePluginSettingAsync(pluginSession, pluginId, settingChoiceKey, field, raw);
            },
            onCancel: _ => OpenPluginDetailById(pluginSession, pluginId, selectedValue: settingChoiceKey)));
    }

    private void AcceptPluginSettingChoice(FuiChoice choice)
    {
        var field = _pendingPluginSettingField;
        var settingKey = _pendingPluginSettingKey;
        var pluginId = _selectedPluginId;
        _pendingPluginSettingField = null;
        _pendingPluginSettingKey = null;

        if (_active is not IFuiPluginSession pluginSession || field is null ||
            string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(settingKey))
        {
            Error(FuiPluginsWorkbench.EmptyUnavailable);
            return;
        }

        WritePluginSettingAsync(pluginSession, pluginId, settingKey, field, choice.Value);
    }

    private bool AdjustPluginSettingInline(string settingKey, int direction)
    {
        if (_job is not null || _active is not IFuiPluginSession pluginSession || string.IsNullOrWhiteSpace(_selectedPluginId))
            return false;
        var pluginId = _selectedPluginId;
        var entry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId);
        if (entry is null || !FuiPluginsWorkbench.TryFindSetting(entry, settingKey, out _, out var field))
            return false;

        var current = FuiPluginsWorkbench.ReadSettingRaw(field, out _);
        switch (field.Kind)
        {
            case PluginSettingFieldKind.Toggle:
                var curBool = FuiPluginsWorkbench.IsTruthy(current);
                var targetBool = direction == 0 ? !curBool : direction > 0;
                if (targetBool == curBool && direction != 0) return true;
                ClosePicker();
                WritePluginSettingAsync(pluginSession, pluginId, settingKey, field, targetBool ? "true" : "false");
                return true;

            case PluginSettingFieldKind.Choice when field.Choices is { Count: > 0 } choices:
                var idx = -1;
                for (var i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i], current, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx < 0) idx = 0;
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + choices.Count) % choices.Count;
                ClosePicker();
                WritePluginSettingAsync(pluginSession, pluginId, settingKey, field, choices[nextIdx]);
                return true;

            default:
                return false;
        }
    }

    private void WritePluginSettingAsync(
        IFuiPluginSession pluginSession,
        string pluginId,
        string settingChoiceKey,
        PluginSettingField field,
        string rawValue)
    {
        Begin("plugin-detail", async ct =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var validated = FuiPluginsWorkbench.ValidateSettingValue(field, rawValue);
                await field.WriteValueAsync(validated, ct).ConfigureAwait(false);
                notice = $"{field.Label}：{FuiPluginsWorkbench.ReadSettingDisplay(field)}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.GetBaseException().Message;
            }
            var updated = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId)!;
            return new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiPluginsWorkbench.BuildDetailChoices(updated),
                Title: $"{updated.Definition.Name} · {updated.Definition.Id}",
                SelectedValue: settingChoiceKey,
                Footer: FuiPluginsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Plugins,
                Error: error);
        });
    }

    private void AcceptPluginPanelChoice(FuiChoice choice)
    {
        if (_active is not IFuiPluginSession pluginSession ||
            string.IsNullOrWhiteSpace(_selectedPluginId) ||
            string.IsNullOrWhiteSpace(_selectedPluginPanelId))
        {
            Error(FuiPluginsWorkbench.EmptyUnavailable);
            return;
        }

        var pluginId = _selectedPluginId;
        var panelId = _selectedPluginPanelId;

        if (choice.Value == "back")
        {
            OpenPluginDetailById(pluginSession, pluginId, selectedValue: "panel:" + panelId);
            return;
        }

        if (choice.Value == "refresh")
        {
            OpenPluginDataPanel(pluginSession, pluginId, panelId, selectedValue: "refresh");
            return;
        }

        if (choice.Value.StartsWith("metric:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("row:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenPluginDataPanel(pluginSession, pluginId, panelId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var actionId = choice.Value["action:".Length..];
            Begin("plugin-panel", async ct =>
            {
                var entry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId)
                    ?? throw new ArgumentException($"未知插件 '{pluginId}'。");
                var panel = entry.DataPanels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"插件 '{pluginId}' 未注册数据面板 '{panelId}'。");
                var snapshot = panel.BuildSnapshot();
                var action = snapshot.Actions.FirstOrDefault(a =>
                        string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"面板动作 '{actionId}' 已不存在。");

                string? notice = null;
                string? error = null;
                try
                {
                    var output = await action.ExecuteAsync(ct).ConfigureAwait(false);
                    notice = string.IsNullOrWhiteSpace(output)
                        ? $"{action.Label} · 已执行"
                        : $"{action.Label}\n{output}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex.GetBaseException().Message;
                }

                var refreshedEntry = FuiPluginsWorkbench.InspectOne(pluginSession.PluginManager, pluginId)!;
                var refreshedPanel = refreshedEntry.DataPanels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase)) ?? panel;
                var nextChoices = FuiPluginsWorkbench.BuildPanelChoices(refreshedEntry, refreshedPanel, out var nextSnapshot);
                var title = string.IsNullOrWhiteSpace(nextSnapshot.Title) ? refreshedPanel.Title : nextSnapshot.Title;
                return new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: nextChoices,
                    Title: $"{refreshedEntry.Definition.Name} · {title}",
                    SelectedValue: choice.Value,
                    Footer: FuiPluginsWorkbench.PanelFooter,
                    PanelKind: FuiOverlayKind.Plugins,
                    Error: error);
            });
        }
    }

    private async Task<FuiRuntimeCatalog?> ReadCurrentRuntimeCatalogAsync(CancellationToken ct)
    {
        if (_active is not IFuiRuntimeCatalogSource source)
            return null;
        return await source.ReadRuntimeCatalogAsync(ct).ConfigureAwait(false);
    }
}
