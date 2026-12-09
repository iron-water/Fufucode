using System.Collections.Concurrent;
using Fufucode.Core.Extensions;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private const string ExtensionInteractionDialogPrefix = "extension-ui:";

    private interface IPendingInteractionDialog
    {
        string Id { get; }
        FuiDialog CreateDialog();
        void FailClosed();
        void Cancel(CancellationToken ct);
    }

    private sealed class PendingInteractionDialog<T>(
        string id,
        Func<Action<T>, Action, FuiDialog> buildDialog,
        TaskCompletionSource<T> tcs,
        Action<string> onFinished) : IPendingInteractionDialog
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

    private sealed class ExtensionInteractionSink(TuiController controller) : FuiExtensionInteraction.ISink
    {
        public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct) =>
            controller.EnqueueInteractionSelectAsync(title, options, ct);

        public Task<bool> ConfirmAsync(string title, string message, CancellationToken ct) =>
            controller.EnqueueInteractionConfirmAsync(title, message, ct);

        public Task<string?> InputAsync(string title, string? placeholder, string? initialValue, CancellationToken ct) =>
            controller.EnqueueInteractionTextDialogAsync(title, placeholder, initialValue, multiline: false, ct);

        public Task<string?> EditAsync(string title, string? prefill, CancellationToken ct) =>
            controller.EnqueueInteractionTextDialogAsync(title, null, prefill, multiline: true, ct);

        public void Notify(string message, NoticeLevel level) =>
            controller.EnqueueInteractionNotice(message, level);

        public void SetStatus(string key, string? text) =>
            controller.EnqueueInteractionStatus(key, text);
    }

    private abstract record InteractionUiPendingEvent
    {
        public sealed record Dialog(IPendingInteractionDialog Request) : InteractionUiPendingEvent;
        public sealed record DismissDialog(string Id) : InteractionUiPendingEvent;
        public sealed record Notice(string Message, NoticeLevel Level) : InteractionUiPendingEvent;
        public sealed record Status(string Key, string? Text) : InteractionUiPendingEvent;
    }

    private readonly ConcurrentQueue<InteractionUiPendingEvent> _pendingInteractionUi = new();
    private readonly Queue<IPendingInteractionDialog> _pendingInteractionDialogs = new();
    private readonly Dictionary<string, IPendingInteractionDialog> _liveInteractionDialogs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extensionStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _interactionDialogGate = new();
    private ExtensionInteractionSink? _extensionInteractionSink;
    private bool _extensionInteractionDisposed;

    private string? _selectedExtensionId;
    private string? _selectedExtensionPanelId;
    private ExtensionSettingField? _pendingExtensionSettingField;
    private string? _pendingExtensionSettingKey;

    private void AttachExtensionInteraction(ITuiSession session)
    {
        if (session is not IFuiExtensionSession extSession) return;
        _extensionInteractionSink ??= new ExtensionInteractionSink(this);
        extSession.AttachExtensionInteraction(_extensionInteractionSink);
    }

    private void DetachExtensionInteraction(ITuiSession session)
    {
        if (_extensionInteractionSink is { } sink && session is IFuiExtensionSession extSession)
            extSession.DetachExtensionInteraction(sink);
    }

    private Task<string?> EnqueueInteractionSelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct)
    {
        var opts = (options ?? []).Where(o => o is not null).Select(o => new FuiDialogOption(o, o)).ToArray();
        if (opts.Length == 0) return Task.FromResult<string?>(null);

        return EnqueueInteractionDialogAsync<string?>((dialogId, complete, cancel) => new FuiDialog(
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

    private Task<bool> EnqueueInteractionConfirmAsync(string title, string message, CancellationToken ct) =>
        EnqueueInteractionDialogAsync<bool>((dialogId, complete, cancel) =>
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

    private Task<string?> EnqueueInteractionTextDialogAsync(
        string title,
        string? placeholder,
        string? initialValue,
        bool multiline,
        CancellationToken ct) =>
        EnqueueInteractionDialogAsync<string?>((dialogId, complete, cancel) =>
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

    private Task<T> EnqueueInteractionDialogAsync<T>(
        Func<string, Action<T>, Action, FuiDialog> buildDialog,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogId = ExtensionInteractionDialogPrefix + Guid.NewGuid().ToString("N");
        PendingInteractionDialog<T> pending;

        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed)
                return Task.FromResult(default(T)!);

            pending = new PendingInteractionDialog<T>(
                dialogId,
                (complete, cancel) => buildDialog(dialogId, complete, cancel),
                tcs,
                id =>
                {
                    lock (_interactionDialogGate) _liveInteractionDialogs.Remove(id);
                });

            _liveInteractionDialogs[dialogId] = pending;
        }

        pending.RegisterCancellation(ct, id =>
        {
            _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.DismissDialog(id));
            _wake?.Invoke();
        });

        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Dialog(pending));
        _wake?.Invoke();
        return tcs.Task;
    }

    private void EnqueueInteractionNotice(string message, NoticeLevel level)
    {
        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed) return;
        }
        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Notice(message, level));
        _wake?.Invoke();
    }

    private void EnqueueInteractionStatus(string key, string? text)
    {
        lock (_interactionDialogGate)
        {
            if (_extensionInteractionDisposed) return;
        }
        _pendingInteractionUi.Enqueue(new InteractionUiPendingEvent.Status(key, text));
        _wake?.Invoke();
    }

    private void DrainExtensionUiEvents()
    {
        while (_pendingInteractionUi.TryDequeue(out var ev))
        {
            Dirty = true;
            switch (ev)
            {
                case InteractionUiPendingEvent.Notice notice:
                    var noticeKind = notice.Level == NoticeLevel.Error ? "error" : "info";
                    var noticeText = notice.Level == NoticeLevel.Warning ? "[警告] " + notice.Message : notice.Message;
                    AppendLine(noticeKind, noticeText);
                    if (!ShouldPreserveTranscriptViewport)
                    {
                        _scroll = 0;
                        MarkUserScrollChanged();
                    }
                    break;

                case InteractionUiPendingEvent.Status status:
                    var clean = string.IsNullOrWhiteSpace(status.Text) ? null : TerminalText.SingleLine(status.Text).Trim();
                    if (string.IsNullOrEmpty(clean))
                        _extensionStatuses.Remove(status.Key);
                    else
                        _extensionStatuses[status.Key] = clean;
                    break;

                case InteractionUiPendingEvent.Dialog dlg:
                    _pendingInteractionDialogs.Enqueue(dlg.Request);
                    TryPumpPendingInteractionDialog();
                    break;

                case InteractionUiPendingEvent.DismissDialog dismiss:
                    DismissPendingInteractionDialog(dismiss.Id);
                    break;
            }
        }
    }

    private void TryPumpPendingInteractionDialog()
    {
        if (_dialog is not null || _approvals.Count != 0) return;
        while (_pendingInteractionDialogs.Count > 0)
        {
            var next = _pendingInteractionDialogs.Dequeue();
            bool stillLive;
            lock (_interactionDialogGate) stillLive = _liveInteractionDialogs.ContainsKey(next.Id);
            if (!stillLive) continue;
            OpenDialog(next.CreateDialog());
            return;
        }
    }

    private void DismissPendingInteractionDialog(string id)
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
        if (_pendingInteractionDialogs.Count == 0) return;
        var kept = _pendingInteractionDialogs.Where(r => !string.Equals(r.Id, id, StringComparison.Ordinal)).ToArray();
        _pendingInteractionDialogs.Clear();
        foreach (var item in kept) _pendingInteractionDialogs.Enqueue(item);
    }

    private void FailClosedPendingInteractionDialogs(bool markDisposed = false)
    {
        IPendingInteractionDialog[] toFail;
        lock (_interactionDialogGate)
        {
            if (markDisposed) _extensionInteractionDisposed = true;
            toFail = _liveInteractionDialogs.Values.ToArray();
            _liveInteractionDialogs.Clear();
        }
        _pendingInteractionDialogs.Clear();
        while (_pendingInteractionUi.TryDequeue(out var ev))
        {
            if (ev is InteractionUiPendingEvent.Dialog d)
                d.Request.FailClosed();
        }
        foreach (var item in toFail)
            item.FailClosed();
        if (_dialog is { } current && current.Id.StartsWith(ExtensionInteractionDialogPrefix, StringComparison.Ordinal))
        {
            _dialog = null;
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
        }
    }

    private void Extensions(string argument)
    {
        var trimmed = argument.Trim();
        if (_active is not IFuiExtensionSession extSession)
        {
            if (trimmed.Length == 0 || !IsExtensionCommandVerb(trimmed))
                OpenEmptyPanel("extensions", FuiExtensionsWorkbench.Title, FuiExtensionsWorkbench.EmptyUnavailable,
                    FuiOverlayKind.Extensions, FuiExtensionsWorkbench.ListFooter);
            else
                Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        if (trimmed.Length == 0)
        {
            OpenExtensionsPicker(extSession);
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";

        switch (verb)
        {
            case "rescan":
                Begin("extensions", async ct =>
                {
                    var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                        extSession.Extensions, verb, "", ct).ConfigureAwait(false);
                    var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                    return new Result(Action: new(notice), Runtime: catalog);
                });
                return;

            case "enable" or "disable" or "reset" or "retry" or "info":
                if (rest.Length == 0)
                {
                    Error($"用法：/extensions {verb} <扩展 ID>");
                    return;
                }
                if (verb == "info")
                {
                    OpenExtensionDetailById(extSession, rest);
                    return;
                }
                Begin("extensions", async ct =>
                {
                    var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                        extSession.Extensions, verb, rest, ct).ConfigureAwait(false);
                    var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                    return new Result(Action: new(notice), Runtime: catalog);
                });
                return;

            case "list":
                OpenExtensionsPicker(extSession, query: rest);
                return;

            default:
                OpenExtensionsPicker(extSession, query: trimmed);
                return;
        }
    }

    private static bool IsExtensionCommandVerb(string trimmed)
    {
        var sep = trimmed.IndexOfAny([' ', '\t']);
        var verb = (sep < 0 ? trimmed : trimmed[..sep]).ToLowerInvariant();
        return verb is "enable" or "disable" or "reset" or "retry" or "rescan" or "info";
    }

    private void OpenExtensionsPicker(IFuiExtensionSession extSession, string query = "", string? selectedValue = null)
    {
        Begin("extensions", _ =>
        {
            var choices = FuiExtensionsWorkbench.BuildListChoices(extSession.Extensions);
            return Task.FromResult(new Result(
                Choices: choices,
                Title: FuiExtensionsWorkbench.Title,
                Query: query,
                SelectedValue: selectedValue,
                Message: FuiExtensionsWorkbench.EmptyExtensions,
                Footer: FuiExtensionsWorkbench.ListFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenExtensionDetailById(IFuiExtensionSession extSession, string rawId, string? selectedValue = null)
    {
        Begin("extension-detail", _ =>
        {
            var id = FuiExtensionsWorkbench.ResolveExtensionId(extSession.Extensions, rawId);
            var entry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, id)!;
            _selectedExtensionId = entry.Id;
            return Task.FromResult(new Result(
                Choices: FuiExtensionsWorkbench.BuildDetailChoices(entry),
                Title: $"{entry.Manifest.Name} · {entry.Id}",
                SelectedValue: selectedValue,
                Footer: FuiExtensionsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenExtensionPanel(
        IFuiExtensionSession extSession,
        string extensionId,
        string panelId,
        string? selectedValue = null)
    {
        Begin("extension-panel", _ =>
        {
            var entry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId)
                ?? throw new ArgumentException($"未知扩展 '{extensionId}'。");
            var panel = entry.Panels.FirstOrDefault(p =>
                    string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"扩展 '{extensionId}' 未注册数据面板 '{panelId}'。");
            _selectedExtensionId = entry.Id;
            _selectedExtensionPanelId = panel.PanelId;
            var choices = FuiExtensionsWorkbench.BuildPanelChoices(entry, panel, out var snapshot);
            var title = string.IsNullOrWhiteSpace(snapshot.Title) ? panel.Title : snapshot.Title;
            return Task.FromResult(new Result(
                Choices: choices,
                Title: $"{entry.Manifest.Name} · {title}",
                SelectedValue: selectedValue,
                Footer: FuiExtensionsWorkbench.PanelFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptExtensionListChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession)
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }
        if (choice.Value.StartsWith("scan-error:", StringComparison.Ordinal))
        {
            Error(choice.Detail ?? choice.Label);
            return;
        }
        OpenExtensionDetailById(extSession, choice.Value);
    }

    private void AcceptExtensionDetailChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession || string.IsNullOrWhiteSpace(_selectedExtensionId))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }
        var extensionId = _selectedExtensionId;

        if (choice.Value == "back")
        {
            OpenExtensionsPicker(extSession, selectedValue: extensionId);
            return;
        }

        if (choice.Value is "info" or "error")
        {
            Info(choice.Detail ?? choice.Label);
            OpenExtensionDetailById(extSession, extensionId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var verb = choice.Value["action:".Length..];
            Begin("extension-detail", async ct =>
            {
                var notice = await FuiExtensionsWorkbench.ExecuteLifecycleActionAsync(
                    extSession.Extensions, verb, extensionId, ct).ConfigureAwait(false);
                var catalog = await ReadCurrentRuntimeCatalogAsync(ct).ConfigureAwait(false);
                var updated = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId)!;
                return new Result(
                    Action: new(notice),
                    Choices: FuiExtensionsWorkbench.BuildDetailChoices(updated),
                    Title: $"{updated.Manifest.Name} · {updated.Id}",
                    Footer: FuiExtensionsWorkbench.DetailFooter,
                    PanelKind: FuiOverlayKind.Extensions,
                    Runtime: catalog);
            });
            return;
        }

        if (choice.Value.StartsWith("panel:", StringComparison.Ordinal))
        {
            var panelId = choice.Value["panel:".Length..];
            OpenExtensionPanel(extSession, extensionId, panelId);
            return;
        }

        if (choice.Value.StartsWith("setting:", StringComparison.Ordinal))
        {
            var entry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId);
            if (entry is null || !FuiExtensionsWorkbench.TryFindSetting(entry, choice.Value, out var section, out var field))
            {
                Error("设置项已失效。");
                OpenExtensionDetailById(extSession, extensionId);
                return;
            }
            ActivateExtensionSettingField(extSession, entry, section, field, choice.Value);
        }
    }

    private void ActivateExtensionSettingField(
        IFuiExtensionSession extSession,
        FuiExtensionsWorkbench.ExtensionEntry entry,
        ExtensionSettingsSection section,
        ExtensionSettingField field,
        string settingChoiceKey)
    {
        var extensionId = entry.Id;
        var current = FuiExtensionsWorkbench.ReadSettingRaw(field, out _);

        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
                var next = FuiExtensionsWorkbench.IsTruthy(current) ? "false" : "true";
                WriteExtensionSettingAsync(extSession, extensionId, settingChoiceKey, field, next);
                return;

            case ExtensionSettingKind.Choice:
                if (field.Choices is null || field.Choices.Count == 0)
                {
                    Error($"设置项 '{field.Label}' 未声明可选项。");
                    OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey);
                    return;
                }
                _pendingExtensionSettingField = field;
                _pendingExtensionSettingKey = settingChoiceKey;
                var choices = field.Choices.Select(opt =>
                {
                    var isCurrent = string.Equals(opt, current, StringComparison.OrdinalIgnoreCase);
                    return new FuiChoice(
                        opt,
                        (isCurrent ? "● " : "○ ") + opt,
                        isCurrent ? "当前" : null);
                }).ToArray();
                OpenPicker(
                    "extension-setting-choice",
                    $"{entry.Manifest.Name} · {field.Label}",
                    choices,
                    options: new(PreserveOrder: true, Footer: FuiExtensionsWorkbench.ChoiceFooter, Kind: FuiOverlayKind.Extensions),
                    selectedValue: field.Choices.FirstOrDefault(o => string.Equals(o, current, StringComparison.OrdinalIgnoreCase)));
                return;

            case ExtensionSettingKind.Number:
            case ExtensionSettingKind.Text:
                OpenExtensionSettingInputDialog(extSession, entry, section, field, settingChoiceKey, current);
                return;
        }
    }

    private void OpenExtensionSettingInputDialog(
        IFuiExtensionSession extSession,
        FuiExtensionsWorkbench.ExtensionEntry entry,
        ExtensionSettingsSection section,
        ExtensionSettingField field,
        string settingChoiceKey,
        string currentValue)
    {
        var extensionId = entry.Id;
        var fields = new List<FuiDialogField>(2);
        var range = field.Kind == ExtensionSettingKind.Number ? FuiExtensionsWorkbench.FormatRange(field) : "";
        if (range.Length > 0)
            fields.Add(FuiDialogField.Note("meta", $"{section.Namespace}.{field.Key} · {range}"));
        fields.Add(FuiDialogField.TextInput(
            "value",
            field.Label,
            currentValue,
            placeholder: range,
            multiline: false));

        OpenDialog(new FuiDialog(
            "dialog:extension-setting",
            $"{entry.Manifest.Name} · {field.Label}",
            fields,
            [new("ok", "保存", Primary: true), new("cancel", "取消")],
            footerHint: "Enter 保存 · Esc 取消",
            onSubmit: (btn, dlg) =>
            {
                if (btn != "ok")
                {
                    OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey);
                    return;
                }
                var raw = dlg.FindField("value")?.TextValue ?? "";
                WriteExtensionSettingAsync(extSession, extensionId, settingChoiceKey, field, raw);
            },
            onCancel: _ => OpenExtensionDetailById(extSession, extensionId, selectedValue: settingChoiceKey)));
    }

    private void AcceptExtensionSettingChoice(FuiChoice choice)
    {
        var field = _pendingExtensionSettingField;
        var settingKey = _pendingExtensionSettingKey;
        var extensionId = _selectedExtensionId;
        _pendingExtensionSettingField = null;
        _pendingExtensionSettingKey = null;

        if (_active is not IFuiExtensionSession extSession || field is null ||
            string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(settingKey))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, choice.Value);
    }

    private bool AdjustExtensionSettingInline(string settingKey, int direction)
    {
        if (_job is not null || _active is not IFuiExtensionSession extSession || string.IsNullOrWhiteSpace(_selectedExtensionId))
            return false;
        var extensionId = _selectedExtensionId;
        var entry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId);
        if (entry is null || !FuiExtensionsWorkbench.TryFindSetting(entry, settingKey, out _, out var field))
            return false;

        var current = FuiExtensionsWorkbench.ReadSettingRaw(field, out _);
        switch (field.Kind)
        {
            case ExtensionSettingKind.Toggle:
                var curBool = FuiExtensionsWorkbench.IsTruthy(current);
                var targetBool = direction == 0 ? !curBool : direction > 0;
                if (targetBool == curBool && direction != 0) return true;
                ClosePicker();
                WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, targetBool ? "true" : "false");
                return true;

            case ExtensionSettingKind.Choice when field.Choices is { Count: > 0 } choices:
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
                WriteExtensionSettingAsync(extSession, extensionId, settingKey, field, choices[nextIdx]);
                return true;

            default:
                return false;
        }
    }

    private void WriteExtensionSettingAsync(
        IFuiExtensionSession extSession,
        string extensionId,
        string settingChoiceKey,
        ExtensionSettingField field,
        string rawValue)
    {
        Begin("extension-detail", async ct =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var validated = FuiExtensionsWorkbench.ValidateSettingValue(field, rawValue);
                await field.WriteValueAsync(validated, ct).ConfigureAwait(false);
                notice = $"{field.Label}：{FuiExtensionsWorkbench.ReadSettingDisplay(field)}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.GetBaseException().Message;
            }
            var updated = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId)!;
            return new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiExtensionsWorkbench.BuildDetailChoices(updated),
                Title: $"{updated.Manifest.Name} · {updated.Id}",
                SelectedValue: settingChoiceKey,
                Footer: FuiExtensionsWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions,
                Error: error);
        });
    }

    private void AcceptExtensionPanelChoice(FuiChoice choice)
    {
        if (_active is not IFuiExtensionSession extSession ||
            string.IsNullOrWhiteSpace(_selectedExtensionId) ||
            string.IsNullOrWhiteSpace(_selectedExtensionPanelId))
        {
            Error(FuiExtensionsWorkbench.EmptyUnavailable);
            return;
        }

        var extensionId = _selectedExtensionId;
        var panelId = _selectedExtensionPanelId;

        if (choice.Value == "back")
        {
            OpenExtensionDetailById(extSession, extensionId, selectedValue: "panel:" + panelId);
            return;
        }

        if (choice.Value == "refresh")
        {
            OpenExtensionPanel(extSession, extensionId, panelId, selectedValue: "refresh");
            return;
        }

        if (choice.Value.StartsWith("metric:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("row:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenExtensionPanel(extSession, extensionId, panelId, selectedValue: choice.Value);
            return;
        }

        if (choice.Value.StartsWith("action:", StringComparison.Ordinal))
        {
            var actionId = choice.Value["action:".Length..];
            Begin("extension-panel", async ct =>
            {
                var entry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId)
                    ?? throw new ArgumentException($"未知扩展 '{extensionId}'。");
                var panel = entry.Panels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"扩展 '{extensionId}' 未注册数据面板 '{panelId}'。");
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

                var refreshedEntry = FuiExtensionsWorkbench.InspectOne(extSession.Extensions, extensionId)!;
                var refreshedPanel = refreshedEntry.Panels.FirstOrDefault(p =>
                        string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase)) ?? panel;
                var nextChoices = FuiExtensionsWorkbench.BuildPanelChoices(refreshedEntry, refreshedPanel, out var nextSnapshot);
                var title = string.IsNullOrWhiteSpace(nextSnapshot.Title) ? refreshedPanel.Title : nextSnapshot.Title;
                return new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: nextChoices,
                    Title: $"{refreshedEntry.Manifest.Name} · {title}",
                    SelectedValue: choice.Value,
                    Footer: FuiExtensionsWorkbench.PanelFooter,
                    PanelKind: FuiOverlayKind.Extensions,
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
