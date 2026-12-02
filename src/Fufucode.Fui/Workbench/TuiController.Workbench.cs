using System.Security.Cryptography;
using System.Text;
using Fufucode.Core;
using Fufucode.Core.Security;

namespace Fufucode.Fui;

internal sealed partial class TuiController
{
    private readonly string? _dataRoot;
    private ProjectFiles? _files;
    private ProjectFiles Files() => LazyInitializer.EnsureInitialized(ref _files,
        () => new ProjectFiles(_active.Project, _dataRoot ?? AppDataLayout.DefaultRoot()));
    private readonly List<FileAttachment> _attachments = [];
    private readonly Dictionary<string, (ComposerDraftState Draft, FileAttachment[] Files)> _drafts = new();
    private FuiPicker? _picker;
    private string? _pickerAction;
    private int _mentionStart = -1;
    private string? _pendingLargePasteToken;
    private bool _expandTools;
    private bool _detailedTools;
    private readonly Dictionary<int, string> _toolOverrides = [];
    private bool _showThinking = true;

    private void ToggleSingleToolCard(int blockIndex, int screenRow)
    {
        var current = _toolOverrides.TryGetValue(blockIndex, out var over)
            ? over
            : _detailedTools ? "detailed" : _expandTools ? "compact" : "collapsed";
        var next = current switch
        {
            "collapsed" => "compact",
            "compact" => "detailed",
            _ => "collapsed"
        };
        var globalState = _detailedTools ? "detailed" : _expandTools ? "compact" : "collapsed";
        if (next == globalState) _toolOverrides.Remove(blockIndex);
        else _toolOverrides[blockIndex] = next;
        RequestScrollAnchor(screenRow);
        _status = next switch
        {
            "compact" => "工具卡片：紧凑展开（单项）",
            "detailed" => "工具卡片：详细展开（单项）",
            _ => "工具卡片：已折叠（单项）"
        };
        Dirty = true;
    }
    private int? _scrollTarget;
    private Task? _release;
    private (FuiCommand Command, string Argument)? _deferred;
    private sealed record Result(FuiActionResult? Action = null, IReadOnlyList<FuiChoice>? Choices = null,
        string? Title = null, FileAttachment? File = null, FuiPrompt? Prompt = null,
        FuiCopyCatalog? Copy = null, FuiTranscriptCatalog? Transcript = null,
        IReadOnlyList<TuiImage>? Images = null,
        string? Message = null, string? Footer = null, FuiOverlayKind PanelKind = FuiOverlayKind.Picker,
        FuiRuntimeCatalog? Runtime = null,
        IReadOnlyList<FuiProviderModel>? ProviderModels = null,
        string? HistoryText = null,
        IReadOnlyList<string>? AutoAttachedPaths = null,
        FuiDequeuedPrompt? Dequeued = null,
        string? Query = null,
        string? SelectedValue = null,
        string? Error = null);
    private sealed record Job(string Id, Task<Result> Task, CancellationTokenSource Lifetime, bool Cancellable)
    {
        public bool PreemptedByApproval { get; set; }
    }
    private Job? _job;
    private string StatusText
    {
        get
        {
            var status = (_job is null || _approvals.Count != 0 ? _status : FuiCommands.Get(_job.Id)?.Label ?? "读取上下文") +
                (_attachments.Count == 0 ? "" : $" · 附件 {_attachments.Count}");
            var agents = AgentStatusSummary;
            return agents.Length == 0 ? status : agents + " · " + status;
        }
    }

    private long _imageGeneration;
    private volatile bool _remoteImageDirty;

    private ResolvedImage? ResolveProjectImage(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        if (MarkdownImages.IsRemoteUrl(reference))
            return RemoteImageCache.TryGetOrFetch(reference, () =>
            {
                Interlocked.Increment(ref _imageGeneration);
                _remoteImageDirty = true;
                _wake?.Invoke();
            });
        if (string.IsNullOrWhiteSpace(_active.Project)) return null;
        try { return Files().TryReadDisplayImage(reference); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public int? TakeScrollTarget() { var target = _scrollTarget; _scrollTarget = null; return target; }
    public void ScrollTo(int scroll) => _scroll = scroll;
    private void Error(string message) { AppendLine("error", message); _scroll = 0; Dirty = true; }

    private void Begin(string id, Func<CancellationToken, Task<Result>> work, bool cancellable = false)
    {
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        // SQLite, project policy, filesystem and model registry can all do synchronous work before
        // returning a Task. Keep them off the terminal thread. Only UpdateWorkbench changes UI state.
        _job = new(id, Task.Run(() => work(lifetime.Token), lifetime.Token), lifetime, cancellable);
        Dirty = true;
    }

    private void PreemptWorkbench()
    {
        _deferred = null;
        ClosePicker();
        if (_dialog is { IsExtensionDialog: false }) CloseDialog(invokeCancel: true);
        _scrollTarget = null;
        CancelPendingBusyPrompt();
        if (_job is not { } job) return;
        job.PreemptedByApproval = true;
        if (job.Cancellable) job.Lifetime.Cancel();
    }

    private void UpdateWorkbench()
    {
        var releasing = _release is not null;
        Observe(ref _release, () => { _deferred = null; });
        if (releasing && _release is null && _deferred is { } deferred && _job is null)
        {
            _deferred = null;
            Run(deferred.Command, deferred.Argument);
        }
        if (_job is not { Task.IsCompleted: true } done) return;
        _job = null;
        Dirty = true;
        try
        {
            var result = done.Task.GetAwaiter().GetResult();
            if (result.Action?.Replacement is { } replacement && !ReferenceEquals(replacement, _active))
            {
                // A committed new/fork may already exist on disk. Keep the approval's session and release
                // the unused lease, even if its approval opened and closed while the switch was running.
                if (done.PreemptedByApproval || done.Lifetime.IsCancellationRequested)
                {
                    _release = Invoke(() => replacement.DisposeAsync().AsTask());
                    AppendLine("info", $"保留当前会话。可用 /resume {replacement.Id} 打开目标会话。");
                    return;
                }
                SwitchTo(replacement);
            }
            if (done.Lifetime.IsCancellationRequested) return;
            if (result.ProviderModels is { } providerModels && _providerSetup is { } setup)
                setup.Models = providerModels;
            if (result.Runtime is { } runtime)
            {
                _runtimeCatalog = runtime;
                _capabilitySourceFilter = null;
                _capabilityKindFilter = null;
            }
            if (result.Copy is { } copy)
                OpenCopyPicker(copy);
            else if (result.Transcript is { } transcript)
                OpenTranscriptPicker(transcript);
            else if (result.Choices is { } outlineChoices && done.Id == "outline")
                OpenOutlinePicker(outlineChoices);
            else if (result.Choices is { Count: >= 2 } thinkingChoices && done.Id == "thinking")
                OpenThinkingSliderDialog(thinkingChoices);
            else if (result.Choices is { } regularChoices)
            {
                OpenPicker(done.Id, result.Title ?? FuiCommands.Get(done.Id)?.Label ?? done.Id, regularChoices,
                    query: result.Query ?? "",
                    options: new(
                        GroupHeader: FuiChoiceGroups.IsGroup,
                        PreserveOrder: true,
                        Footer: result.Footer ?? (done.Id is "resume" or "resume-all"
                            ? "Enter / Ctrl+Enter 切换会话 · 输入关键词按标题/项目/ID过滤 · /resume all 含空/归档"
                            : done.Id == "move"
                                ? "Enter 移入项目或目录 · 输入路径自动联想子目录 · Tab 进入目录 · 新目录自动建项"
                                : null),
                        Kind: result.PanelKind,
                        EmptyMessage: result.Message),
                    selectedValue: result.SelectedValue);
                if (done.Id is "resume" or "resume-all" && regularChoices.Count > 1 &&
                    string.Equals(regularChoices[0].Value, _active.Id, StringComparison.Ordinal))
                    SelectPicker(1);
            }
            if (result.Prompt is { } prompt)
            {
                if (!done.PreemptedByApproval && _approvals.Count == 0 && !_busy && _send is null && _stop is null)
                    Send(prompt, result.HistoryText, result.AutoAttachedPaths);
            }
            if (result.Dequeued is { } dequeued)
            {
                RestoreDequeuedPrompt(dequeued);
            }
            else if (done.Id == "dequeue-queue")
            {
                _status = "当前没有待撤回的排队/插话消息";
            }
            if (result.File is { } file)
            {
                if (_attachments.Count >= ProjectFiles.MaxAttachments && !_attachments.Any(x => SamePath(x.Path, file.Path)))
                    throw new InvalidOperationException($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。");
                _attachments.RemoveAll(x => SamePath(x.Path, file.Path));
                _attachments.Add(file);
                if (_mentionStart >= 0)
                {
                    var s = _composer.Text;
                    _composer.Replace(s.Remove(_mentionStart, _composer.Cursor - _mentionStart), _mentionStart);
                }
                _mentionStart = -1;
                if (file.MimeType is not null && file.ImageBytes is not null)
                {
                    var desc = file.ImageWidth > 0 ? $" ({file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType})" : "";
                    Info($"已附加 {file.Path}{desc}", [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 8)]);
                }
                else Info($"已附加 {file.Path}");
            }
            if (result.Action?.Notice is { Length: > 0 } notice)
            {
                if (done.Id == "rename") _autoTitleAttemptedSessionId = _active.Id;
                if (done.PreemptedByApproval) AppendLine("info", notice, images: result.Images);
                else Info(notice, result.Images);
            }
            else if (result.Action?.Replacement is not null) Info(done.Id switch { "fork" => "已打开分叉会话。", "new" => "已新建会话。", _ => "已恢复会话。" });
            if (result.Error is { Length: > 0 } errorNotice)
            {
                if (done.PreemptedByApproval) AppendLine("error", errorNotice);
                else Error(errorNotice);
            }
        }
        catch (Exception) when (done.Cancellable && done.Lifetime.IsCancellationRequested)
        {
            ClosePicker();
            if (done.Id == "shell") _status = "Shell 命令已取消";
        }
        catch (Exception ex)
        {
            ClosePicker();
            if (done.PreemptedByApproval) AppendLine("error", ex.GetBaseException().Message);
            else Error(ex.GetBaseException().Message);
        }
        finally { done.Lifetime.Dispose(); }
    }

    private void SwitchTo(ITuiSession next)
    {
        CancelPendingBusyPrompt();
        CancelAutoTitle();
        var prior = _active;
        if (_composer.Text.Length != 0 || _attachments.Count != 0)
            _drafts[prior.Id] = (_composer.ExportDraft(), [.. _attachments]);
        (prior as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
        FailClosedPendingPluginDialogs();
        DetachPluginInteraction(prior);
        _active = next;
        AttachPluginInteraction(next);
        ClosePicker(); CloseDialog(); _pendingExtensionDialogs.Clear(); _composer.Clear(); _attachments.Clear(); _lines.Clear(); _indices.Clear(); _deltas.Clear();
        _lineSources.Clear(); _toolOverrides.Clear();
        ResetAgentActivity();
        var sameProject = SamePath(prior.Project, next.Project);
        if (_drafts.Remove(next.Id, out var saved))
        {
            _composer.ImportDraft(saved.Draft);
            foreach (var att in saved.Files)
            {
                // 跨项目移动同一会话时保留外部/图片附件，剔除指向旧项目的相对路径文件附件。
                if (sameProject || att.Source != FileAttachmentSource.Project)
                    _attachments.Add(att);
            }
        }
        else if (next is IFuiSessionSyncSession sync && sync.LoadPersistedDraft() is { Length: > 0 } persistedDraft)
            _composer.Replace(persistedDraft, persistedDraft.Length);
        _files = null; _lines.AddRange(next.History);
        _lineSources.AddRange(HistorySources(next));
        _scroll = 0; _unseenLines = 0; _scrollTarget = null; _busy = false; _status = "就绪"; _transcriptGeneration++;
        _sidePanelScroll = 0; _rightPanelScroll = 0; _sidebarChangesReport = null;
        _queuedEntries.Clear(); _backgroundCommands.Clear(); _transcriptSelection = null;
        _selectingTranscript = false; _liveThinkingLine = null; _liveWorkingLabel = null;
        _release = Invoke(() => prior.DisposeAsync().AsTask());
    }

    private static bool SamePath(string a, string b) => a.Equals(b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string TakeComposerText(bool recordHistory = true)
    {
        var text = _composer.Take();
        if (recordHistory) RecordInputHistory(text);
        return text;
    }

    private void RecordInputHistory(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            _inputHistory?.Record(text, _active.Project, _active.Id);
    }

    private void SendWithContext(string expandedPrompt)
    {
        var attached = _attachments.ToArray();
        var files = Files();
        var project = _active.Project;
        Begin("send-files", async ct =>
        {
            var extracted = await ComposerInputExtractor.ExtractAsync(expandedPrompt, attached, files, project, ct);
            if (string.IsNullOrWhiteSpace(extracted.Text) &&
                !extracted.Attachments.Any(file => file.MimeType is not null || file.Source == FileAttachmentSource.External))
                throw new InvalidOperationException("请输入内容或附加有效文件后再发送。");
            var prompt = await files.PrepareAsync(extracted.Text, extracted.Attachments, ct);
            return new Result(Prompt: prompt, HistoryText: expandedPrompt, AutoAttachedPaths: extracted.AutoAttachedPaths);
        }, cancellable: true);
    }

    private void SubmitCommand(string text)
    {
        var words = text.AsSpan(1).TrimEnd();
        var sep = words.IndexOfAny(" \t\r\n");
        var id = (sep < 0 ? words : words[..sep]).ToString();
        if (id.Length == 0) id = "commands";
        if (FuiCommands.Get(id) is not { } command) { Error($"未知命令 /{id}；按 Tab 补全，或用 // 发送以 / 开头的原文。"); return; }
        var argument = sep < 0 ? "" : words[(sep + 1)..].Trim().ToString();
        if (command.NeedsText && argument.Length == 0) { Error($"用法：/{command.Id} {command.Argument}"); return; }
        if (argument.Length != 0 && command.Argument.Length == 0) { Error($"/{command.Id} 不接受参数。"); return; }
        if (DeferSessionCommand(command, argument)) return;
        if (!CanRun(command, argument)) return;
        TakeComposerText(recordHistory: !command.Id.Equals("history", StringComparison.Ordinal));
        Run(command, argument);
    }

    private bool DeferSessionCommand(FuiCommand command, string argument)
    {
        var browsing = command.Picker && argument.Length == 0 && command.Id != "fork";
        if (browsing || _release is null || _job is not null || _busy || _send is not null || _stop is not null || _reply is not null)
            return false;
        if (command.Id is not ("new" or "resume" or "tree" or "fork" or "move" or "rename" or "export" or "model" or "thinking" or "compact"))
            return false;
        _deferred = (command, argument);
        _status = "等待切换完成";
        TakeComposerText();
        Dirty = true;
        return true;
    }

    private bool CanRun(FuiCommand c, string argument = "")
    {
        if (c.Id is "stop" or "quit") return true;
        if (_job is not null) { Error("上一项操作尚未结束。"); return false; }
        if (c.Kind == CommandKind.Session && _active is not IFuiWorkbenchSession) { Error("当前会话未提供此操作。"); return false; }
        if (c.Id == "steer" && !_busy) { Error("仅能向运行中的回合插话。"); return false; }
        var browsing = c.Picker && argument.Length == 0 && c.Id != "fork";
        if (!browsing && c.Id is ("new" or "resume" or "tree" or "fork" or "move" or "rename" or "export" or "model" or "thinking" or "compact"))
        {
            Observe(ref _release, () => { });
            if (_busy || _send is not null || _stop is not null || _reply is not null || _release is not null)
            { Error("请在回合和上次切换结束后再执行此操作。"); return false; }
        }
        return true;
    }

    private void Run(FuiCommand c, string argument)
    {
        if (c.Kind == CommandKind.Session)
        {
            if (c.Id == "rename" && argument.Length == 0)
            {
                BeginRenameEdit();
                return;
            }
            if (c.Id == "steer" && argument.Length == 0)
            {
                BeginSteerEdit();
                return;
            }
            var backend = (IFuiWorkbenchSession)_active;
            if (c.Id == "resume" && argument.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                Begin("resume-all", async ct => new(Choices: await backend.ChoicesAsync("resume-all", ct),
                    Title: "恢复会话（全部项目含空/归档）"), cancellable: true);
                return;
            }
            if (c.Picker && argument.Length == 0)
                Begin(c.Id, async ct => new(Choices: await backend.ChoicesAsync(c.Id, ct)), cancellable: true);
            else Begin(c.Id, async ct => new(Action: await backend.ExecuteAsync(c.Id, argument, ct)),
                cancellable: c.Id == "usage" || (c.Id == "queue" && argument.Length == 0));
            return;
        }
        if (c.Kind == CommandKind.Files)
        {
            if (c.Id is "paste" or "paste-image")
            {
                if (_attachments.Count >= ProjectFiles.MaxAttachments)
                { Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。"); return; }
                Begin(c.Id, async ct => new Result(File: await Files().ReadClipboardImageAsync(ct)), cancellable: true);
                return;
            }
            if (c.Id == "detach")
            {
                if (argument.Length == 0)
                {
                    if (_attachments.Count >= 2) OpenDetachMultiSelectDialog();
                    else OpenPicker("detach", c.Label, _attachments.Select(a => new FuiChoice(a.Path, a.Path)).ToArray());
                }
                else if (_attachments.RemoveAll(a => SamePath(a.Path, argument)) != 0) Info($"已移除 {argument}");
                else Error("该文件不在当前草稿中。");
                return;
            }
            if (argument.Length == 0 || argument.EndsWith('/')) { Browse(c.Id, argument.Length == 0 ? "." : argument); return; }
            var path = argument.Length >= 2 && argument[0] == '"' && argument[^1] == '"' ? argument[1..^1] : argument;
            if (c.Id == "attach")
            {
                if (_attachments.Count >= ProjectFiles.MaxAttachments && !_attachments.Any(a => SamePath(a.Path, path)))
                { Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。"); return; }
                Begin(c.Id, async ct => new(File: await Files().ReadAttachmentAsync(path, ct)), cancellable: true);
            }
            else if (c.Id == "diff") Begin(c.Id, async ct => new(Action: new(await Files().DiffAsync(path, ct))), cancellable: true);
            else Begin(c.Id, async ct =>
            {
                var file = await Files().ReadPreviewAsync(path, ct);
                if (file.MimeType is not null && file.ImageBytes is not null)
                {
                    var header = $"{file.Path} · {file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType}";
                    return new(Action: new(header), Images: [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 18)]);
                }
                return new(Action: new($"{file.Path}\n{file.Text}"));
            }, cancellable: true);
            return;
        }
        switch (c.Id)
        {
            case "commands": Commands(); break;
            case "help": Info(FuiCommands.HelpFor(_settings)); break;
            case "panel": RunPanelCommand(argument); break;
            case "settings": OpenSettings(argument); break;
            case "plugins": Plugins(argument); break;
            case "layout": OpenLayoutStudioDialog(); break;
            case "config": RunConfigCommand(argument); break;
            case "theme":
                if (argument.Length > 0 && FuiSettingCatalog.ThemeValues.Contains(argument.ToLowerInvariant(), StringComparer.Ordinal))
                    SetSetting("theme", argument.ToLowerInvariant(), announce: true);
                else if (argument.Length > 0)
                    Error($"未知主题：{argument}。可选：auto、dark、light、mono。");
                else
                    OpenTheme();
                break;
            case "terminal": OpenTerminalPanel(); break;
            case "doctor": Doctor(); break;
            case "keys": OpenKeys(); break;
            case "session": Info($"FUMO · {_active.Id}\n{_active.Project}\n{_active.Model ?? "未配置模型"}"); break;
            case "title-model": OpenTitleModel(argument); break;
            case "connect": Connect(argument); break;
            case "context": Context(); break;
            case "capabilities": Capabilities(); break;
            case "extensions": Extensions(); break;
            case "mcp": Mcp(); break;
            case "tools": ToggleSetting("expand-tools"); break;
            case "expand":
                _toolOverrides.Clear();
                SetSetting("expand-tools", "detailed", announce: true, preserveScroll: true);
                break;
            case "collapse":
                _toolOverrides.Clear();
                SetSetting("expand-tools", "collapsed", announce: true, preserveScroll: true);
                break;
            case "thoughts": ToggleSetting("show-thinking"); break;
            case "vim": ToggleSetting("vim-mode"); break;
            case "agents": Agents(); break;
            case "jobs": Jobs(); break;
            case "bg":
                if (_backgroundCommands.Count == 0) Info("当前没有后台运行中的命令。");
                else Info("后台运行中的命令\n" + string.Join('\n', _backgroundCommands.Select(bg =>
                    $"  ▸ $ {bg.Command} ({(DateTimeOffset.UtcNow - bg.StartedAt).TotalSeconds:0.0}s)")));
                break;
            case "plan": Plan(c.Id); break;
            case "todo": HandleTodoCommand(argument); break;
            case "stats": Stats(); break;
            case "changes": Changes(argument); break;
            case "review": Review(); break;
            case "history": OpenPicker(c.Id, c.Label, BuildHistoryChoices(), argument,
                new FuiPickerOptions(PreserveOrder: true, Detail: item => item.Detail)); break;
            case "find": OpenPicker(c.Id, c.Label, _lines.Select((l, i) => new FuiChoice(i.ToString(), l.Text, l.Kind)).Reverse().ToArray(), argument); break;
            case "links":
                var links = MarkdownLinks.Choices(_lines);
                if (links.Count == 0) Info("当前会话没有链接目标。");
                else OpenPicker(c.Id, c.Label, links, argument,
                    new FuiPickerOptions(Detail: choice => choice.Detail ?? choice.Value, PreserveOrder: true));
                break;
            case "outline": OpenOutline(); break;
            case "copy": OpenCopy(); break;
            case "transcript": OpenTranscript(); break;
            case "retry": Retry(); break;
            case "info": OpenInfo(); break;
            case "stop": Stop(); break;
            case "quit": Exiting = true; break;
        }
    }

    private void Browse(string action, string folder, string filter = "")
    {
        _browseFilter = filter;
        Begin(action, ct =>
        {
            var page = Files().List(folder, ct);
            return Task.FromResult(new Result(Choices: page.Items, Title: $"{FuiCommands.Get(action)!.Label} · {page.Folder}"));
        }, cancellable: true);
    }
    private IReadOnlyList<FuiChoice> BuildHistoryChoices()
    {
        var choices = new List<FuiChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in _composer.History.Reverse())
        {
            if (item.StartsWith("/history", StringComparison.OrdinalIgnoreCase) || !seen.Add(item)) continue;
            choices.Add(new(item, TerminalText.SingleLine(item), "当前/近期输入"));
        }
        if (_inputHistory is not null)
        {
            foreach (var entry in _inputHistory.Search("", 300))
            {
                if (entry.Text.StartsWith("/history", StringComparison.OrdinalIgnoreCase) || !seen.Add(entry.Text))
                    continue;
                var scope = string.IsNullOrWhiteSpace(entry.Project) ? "历史" : Path.GetFileName(entry.Project.TrimEnd('\\', '/'));
                var detail = entry.CommittedUtc == DateTimeOffset.MinValue
                    ? scope
                    : $"{scope} · {entry.CommittedUtc.ToLocalTime():MM-dd HH:mm}";
                choices.Add(new(entry.Text, TerminalText.SingleLine(entry.Text), detail));
            }
        }
        return choices;
    }

    private void ApplyLargePasteChoice(string mode)
    {
        var pasteToken = _pendingLargePasteToken;
        _pendingLargePasteToken = null;
        if (pasteToken is null || !_composer.Atoms.TryGetValue(pasteToken, out var atom)) return;
        switch (mode)
        {
            case "wrap":
                _composer.SetAtomExpansion(pasteToken,
                    $"<attachment name=\"paste-{atom.Id}.txt\" lines=\"{atom.LineCount}\">\n{atom.Expansion}\n</attachment>");
                _status = $"已将 {pasteToken} 设为 <attachment> 块";
                break;
            case "artifact":
                AttachLargePasteArtifact(atom, pasteToken);
                break;
            case "expand":
                _composer.ExpandAtomInDraft(pasteToken);
                _status = $"已展开 {atom.LineCount} 行内容";
                break;
            default:
                _status = $"已保留行内片段 {pasteToken}";
                break;
        }
        Dirty = true;
    }

    private void AttachLargePasteArtifact(ComposerAtom atom, string pasteToken)
    {
        if (_attachments.Count >= ProjectFiles.MaxAttachments)
        {
            Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件；已保留折叠片段。");
            return;
        }
        var utf8 = Encoding.UTF8.GetBytes(atom.Expansion);
        if (utf8.Length > ProjectFiles.MaxAttachmentBytes)
        {
            Error($"粘贴内容超过单条附件上限 ({ProjectFiles.MaxAttachmentBytes / 1024 / 1024} MiB)。");
            return;
        }
        var name = $"paste-{atom.Id}.txt";
        var displayPath = name;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
        {
            try
            {
                var folder = Path.Combine(_dataRoot, "fui", "pastes", SanitizePathSegment(_active.Id));
                Directory.CreateDirectory(folder);
                var fullPath = Path.Combine(folder, $"paste-{atom.Id}-{Guid.NewGuid():N}.txt");
                File.WriteAllBytes(fullPath, utf8);
                displayPath = Path.Combine("pastes", $"paste-{atom.Id}.txt");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        _attachments.Add(new(displayPath, atom.Expansion, SHA256.HashData(utf8),
            Source: FileAttachmentSource.External, ByteCount: utf8.Length));
        var idx = _composer.Text.IndexOf(pasteToken, StringComparison.Ordinal);
        if (idx >= 0) _composer.ReplaceRange(idx, idx + pasteToken.Length, "");
        Info($"已将大粘贴保存并附加为 {displayPath}（{atom.LineCount} 行）");
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        return chars.Length == 0 ? "session" : new string(chars);
    }

    private void RunComposerShellCommand(string rawText, string shellCommand, bool includeInContext)
    {
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        var executionMode = (_active as IFuiStatusProvider)?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode;
        if (string.Equals(executionMode, FuiPermissionModes.Plan, StringComparison.OrdinalIgnoreCase))
        {
            Error("Plan 模式下禁止执行 ! / !! Shell 命令。");
            return;
        }
        var decision = Files().EvaluateShellCommand(shellCommand);
        if (decision.Action == SecurityAction.Deny)
        {
            Error($"安全中心阻止执行命令：{decision.Summary}");
            return;
        }
        if (decision.Action == SecurityAction.Ask &&
            !string.IsNullOrWhiteSpace(executionMode) &&
            !string.Equals(executionMode, "unknown", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(executionMode, FuiPermissionModes.FullAccess, StringComparison.OrdinalIgnoreCase))
        {
            Error($"当前权限模式（{FuiPermissionModes.Label(executionMode)}）禁止直接执行需确认的 Shell 命令（{decision.Summary}）；可按 Shift+Tab 切换到完全访问。");
            return;
        }
        TakeComposerText();
        AppendLine("user", rawText);
        _scroll = 0;
        var workingDir = _active.Project;
        lock (_shellDockGate)
        {
            _shellDockCommand = shellCommand;
            _shellDockStartedAt = DateTimeOffset.UtcNow;
            _shellDockIncludeInContext = includeInContext;
            _shellDockLines.Clear();
            _shellDockDirty = true;
        }
        Begin("shell", async ct =>
        {
            try
            {
                var shell = await ComposerInputExtractor.ExecuteShellStreamingAsync(
                    workingDir, shellCommand, includeInContext, line =>
                    {
                        lock (_shellDockGate)
                        {
                            _shellDockLines.Add(line);
                            if (_shellDockLines.Count > 12) _shellDockLines.RemoveAt(0);
                            _shellDockDirty = true;
                        }
                        _wake?.Invoke();
                    }, ct);
                var injected = false;
                if (shell.IncludeInContext && _active is IFuiContextNoteSession contextSession)
                {
                    var note = new StringBuilder();
                    note.Append("<shell_output command=\"").Append(shell.Command).Append("\" exit_code=\"")
                        .Append(shell.ExitCode).Append('"');
                    if (shell.TimedOut) note.Append(" timed_out=\"true\"");
                    note.Append(">\n").Append(string.IsNullOrEmpty(shell.Output) ? "(无输出)" : shell.Output).Append("\n</shell_output>");
                    contextSession.AddContextNote(note.ToString());
                    injected = true;
                }
                var mode = !shell.IncludeInContext ? "仅本地输出"
                    : injected ? "已加入模型上下文"
                    : "仅本地输出（当前会话不支持上下文注入）";
                var state = shell.TimedOut ? "超时" : $"退出码 {shell.ExitCode}";
                var body = string.IsNullOrEmpty(shell.Output) ? "(无输出)" : shell.Output;
                return new Result(Action: new(Notice: $"$ {shell.Command} [{state} · {mode}]\n{body}"));
            }
            finally
            {
                lock (_shellDockGate)
                {
                    _shellDockCommand = null;
                    _shellDockLines.Clear();
                    _shellDockDirty = true;
                }
                _wake?.Invoke();
            }
        }, cancellable: true);
    }

    private void HandleTodoCommand(string argument)
    {
        var arg = argument.Trim().ToLowerInvariant();
        if (arg.Length == 0)
        {
            Plan("todo");
            return;
        }
        switch (arg)
        {
            case "expand" or "expanded":
                SetSetting("plan-dock", "expanded", announce: false);
                _status = "待办底栏：已展开";
                Dirty = true;
                break;
            case "collapse" or "compact" or "show":
                SetSetting("plan-dock", "compact", announce: false);
                _status = "待办底栏：紧凑显示";
                Dirty = true;
                break;
            case "hide" or "off":
                SetSetting("plan-dock", "hide", announce: false);
                _status = "待办底栏：已隐藏";
                Dirty = true;
                break;
            default:
                Error($"未知 /todo 参数：{argument}。可选：expand、collapse、hide、show。");
                break;
        }
    }

    private void TryDequeueLastBusyPrompt()
    {
        if (_active is not IFuiQueueControlSession queueSession)
        {
            _status = "当前会话不支持撤回排队消息";
            Dirty = true;
            return;
        }
        Begin("dequeue-queue", async ct => new Result(Dequeued: await queueSession.DequeueLastAsync(ct)), cancellable: true);
    }

    private void RestoreDequeuedPrompt(FuiDequeuedPrompt dequeued)
    {
        PrepareComposerMutation();
        var existingDraft = _composer.ExportDraft();
        var prefix = dequeued.Text ?? "";
        var merged = existingDraft.Text.Length == 0 ? prefix
            : prefix.Length == 0 ? existingDraft.Text
            : prefix + "\n" + existingDraft.Text;
        _composer.ImportDraft(new(merged, prefix.Length, existingDraft.Atoms));
        if (dequeued.Images is { Count: > 0 } imgs)
        {
            for (var i = 0; i < imgs.Count && _attachments.Count < ProjectFiles.MaxAttachments; i++)
            {
                try
                {
                    var bytes = Convert.FromBase64String(imgs[i].Data);
                    var mime = string.IsNullOrWhiteSpace(imgs[i].MimeType) ? "image/png" : imgs[i].MimeType;
                    var ext = mime switch
                    {
                        "image/jpeg" => "jpg",
                        "image/webp" => "webp",
                        "image/gif" => "gif",
                        _ => "png"
                    };
                    ProjectImage.TryInspect(bytes, mime, out var width, out var height, out var format, out var decoded);
                    var preview = decoded is not null
                        ? ProjectImage.CreatePreview(decoded)
                        : ProjectImage.CreatePreview(bytes, mime);
                    _attachments.Add(new($"queued-image-{i + 1}.{ext}", "", SHA256.HashData(bytes),
                        mime, bytes, width, height, format, Preview: preview, Payload: bytes,
                        Source: FileAttachmentSource.External, ByteCount: bytes.Length));
                }
                catch (FormatException)
                {
                }
            }
        }
        _status = dequeued.WasSteering ? "已取出最后一条插话" : "已取出最后一条排队消息";
        Dirty = true;
    }
}
