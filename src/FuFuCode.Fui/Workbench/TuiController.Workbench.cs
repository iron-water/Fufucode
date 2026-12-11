using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Security;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private readonly string? _dataRoot;
    private ProjectFiles? _files;
    private ProjectFiles Files() => LazyInitializer.EnsureInitialized(ref _files,
        () => new ProjectFiles(_active.Project, _dataRoot ?? AppDataLayout.DefaultRoot()));
    private List<FileAttachment> _attachments = [];
    private Dictionary<string, FileAttachment> _detachedAtomFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ComposerDraftState Draft, FileAttachment[] Files)> _drafts = new();
    private FuiPicker? _picker;
    private string? _pickerAction;
    private int _mentionStart = -1;
    private string? _pendingLargePasteToken;
    private bool _expandTools;
    private bool _detailedTools;
    private Dictionary<int, string> _toolOverrides = [];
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
    private (FuiCommand Command, string Argument, string? OverrideAction)? _deferred;
    private sealed record ResolvedPasteItem(
        string? LiteralText = null,
        FileAttachment? Attachment = null,
        string? Warning = null,
        bool AppendTrailingSpace = true);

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
        string? Error = null,
        ToolCallSnapshot? Tool = null,
        IReadOnlyList<FileAttachment>? Files = null,
        IReadOnlyList<ResolvedPasteItem>? ResolvedPaste = null,
        string? PasteFallbackText = null,
        string? PasteFormatBadge = null,
        ComposerDraftState? DraftSnapshot = null,
        int StrippedInvisibleCount = 0,
        ITuiSession? NewTab = null,
        string? NewTabId = null,
        FuiRelaunchRequest? Relaunch = null,
        FuiHostElevationSnapshot? HostElevation = null);
    private sealed record Job(string Id, Task<Result> Task, CancellationTokenSource Lifetime, bool Cancellable)
    {
        public bool PreemptedByApproval { get; set; }
    }
    private Job? _job;
    private string StatusText
    {
        get
        {
            var status = (_job is null || _approvals.Count != 0 ? _status : JobStatusLabel(_job.Id)) +
                (_attachments.Count == 0 ? "" : $" · 附件 {_attachments.Count}");
            var agents = AgentStatusSummary;
            return agents.Length == 0 ? status : agents + " · " + status;
        }
    }

    private static string JobStatusLabel(string jobId) =>
        FuiCommands.Get(jobId)?.Label ?? jobId switch
        {
            "resume-all" => "恢复会话",
            "tree" => "会话分支树",
            "preview" => "预览项目文件",
            "skills" => "选择本会话技能",
            "mcp" => "MCP 只读目录",
            "export" => "导出 Markdown",
            "usage" => "查看用量",
            "stats" => "会话统计",
            "info" => "会话详情",
            "title-model" => "会话命名模型",
            "rename-ai" => "AI 总结重命名",
            "attach-paste" => "读取粘贴附件",
            "settings-render-ext" => "更新图表渲染扩展",
            "host-status" => "读取宿主权限状态",
            "host-restart" => "重启 FumoHost",
            _ => "读取上下文"
        };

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
    private void Error(string message) { AppendLine("error", message); _scroll = 0; MarkUserScrollChanged(); Dirty = true; }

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
            if (deferred.OverrideAction == "tree")
                RunTreeSwitch(deferred.Argument);
            else if (CanRun(deferred.Command, deferred.Argument))
                Run(deferred.Command, deferred.Argument);
        }
        if (_job is not { Task.IsCompleted: true } done) return;
        _job = null;
        Dirty = true;
        try
        {
            var result = done.Task.GetAwaiter().GetResult();
            if (result.NewTab is { } openedTab)
            {
                if (done.PreemptedByApproval || done.Lifetime.IsCancellationRequested)
                {
                    _closingTabs.Add(Invoke(() => openedTab.DisposeAsync().AsTask()));
                    return;
                }
                AddAndActivateTab(openedTab, result.NewTabId ?? NextControllerTabId());
                return;
            }
            if (result.Relaunch is { } relaunch)
            {
                if (result.Action?.Notice is { Length: > 0 } updateNotice) Info(updateNotice);
                if (!done.PreemptedByApproval && !done.Lifetime.IsCancellationRequested)
                    RequestInPlaceRelaunch(relaunch);
                return;
            }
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
            if (result.Runtime is { } runtime) _runtimeCatalog = runtime;
            if (result.Copy is { } copy)
                OpenCopyPicker(copy);
            else if (result.Transcript is { } transcript)
                OpenTranscriptPicker(transcript, result.Query ?? "");
            else if (result.Choices is { Count: >= 2 } thinkingChoices && done.Id == "thinking")
                OpenThinkingSliderDialog(thinkingChoices);
            else if (result.Choices is { } regularChoices)
            {
                OpenPicker(done.Id, result.Title ?? JobStatusLabel(done.Id), regularChoices,
                    query: result.Query ?? "",
                    options: new(
                        GroupHeader: FuiChoiceGroups.IsGroup,
                        PreserveOrder: true,
                        Footer: result.Footer ?? (done.Id is "resume" or "resume-all" or "tree"
                            ? "↑↓ 选择 · Enter 切换会话 · Tab 切换含归档 · 输入关键词按标题/项目/ID过滤 · /resume tree 分支树"
                            : done.Id == "move"
                                ? "Enter 移入项目或目录 · 输入路径自动联想子目录 · Tab 进入目录 · 新目录自动建项"
                                : null),
                        Kind: result.PanelKind,
                        EmptyMessage: result.Message),
                    selectedValue: result.SelectedValue);
                if (done.Id is "resume" or "resume-all" && regularChoices.Count > 1 &&
                    string.Equals(regularChoices[0].Value, _active.Id, StringComparison.Ordinal))
                {
                    for (var idx = 1; idx < regularChoices.Count; idx++)
                    {
                        if (!FuiChoiceGroups.IsGroup(regularChoices[idx]))
                        {
                            SelectPicker(idx);
                            break;
                        }
                    }
                }
            }
            if (result.Prompt is { } prompt)
            {
                if (!done.PreemptedByApproval && _approvals.Count == 0 && !_busy && _send is null && _stop is null)
                    Send(prompt, result.HistoryText, result.AutoAttachedPaths, result.DraftSnapshot);
            }
            if (result.Dequeued is { } dequeued)
            {
                RestoreDequeuedPrompt(dequeued);
            }
            else if (done.Id == "dequeue-queue")
            {
                _status = "当前没有待撤回的排队/插话消息";
            }
            if (result.HostElevation is { } hostElevation && !done.PreemptedByApproval)
                ShowHostElevationDialog(hostElevation);
            if (result.File is { } file)
            {
                if (_attachments.Count >= ProjectFiles.MaxAttachments && !_attachments.Any(x => SamePath(x.Path, file.Path)))
                    throw new InvalidOperationException($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。");
                var fromMention = _mentionStart >= 0;
                if (fromMention)
                {
                    var start = Math.Clamp(_mentionStart, 0, _composer.Text.Length);
                    var end = Math.Clamp(_composer.Cursor, start, _composer.Text.Length);
                    _composer.ReplaceRange(start, end, "");
                }
                _mentionStart = -1;

                var existingIdx = _attachments.FindIndex(x => SamePath(x.Path, file.Path));
                var existingToken = existingIdx >= 0 ? _attachments[existingIdx].AtomToken : null;
                if (fromMention)
                {
                    if (!string.IsNullOrEmpty(existingToken)) _composer.RemoveAtomToken(existingToken);
                    var kind = Composer.AtomKindFor(file);
                    var name = AttachmentDisplayName(file);
                    var expansion = kind == ComposerAtomKind.Image ? "" : name + (file.Selector ?? "");
                    var atom = _composer.InsertAttachmentAtom(kind, name, file.Path, expansion,
                        detailLabel: file.SummaryBadge, selector: file.Selector, formatBadge: file.FormatLabel,
                        contentHash: Convert.ToHexString(file.Digest).ToLowerInvariant());
                    file = file with { AtomToken = atom.Token };
                    if (existingIdx >= 0) _attachments[existingIdx] = file;
                    else _attachments.Add(file);
                    _status = $"已附加 {name}";
                }
                else
                {
                    if (existingIdx >= 0) _attachments[existingIdx] = file with { AtomToken = existingToken };
                    else _attachments.Add(file);
                    if (file.MimeType is not null && file.ImageBytes is not null)
                    {
                        var desc = file.ImageWidth > 0 ? $" ({file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType})" : "";
                        Info($"已附加 {file.Path}{desc}", [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 8)]);
                    }
                    else Info($"已附加 {file.Path}");
                }
            }
            if (result.Files is { Count: > 0 } pastedFiles)
            {
                var attachedNames = new List<string>(pastedFiles.Count);
                foreach (var rawFile in pastedFiles)
                {
                    if (TryAttachChip(rawFile, appendTrailingSpace: true, out var name))
                        attachedNames.Add(name);
                }
                CloseCompletion();
                if (attachedNames.Count > 0)
                    _status = attachedNames.Count == 1 ? $"已附加 {attachedNames[0]}" : $"已附加 {attachedNames.Count} 项";
            }
            if (result.ResolvedPaste is { Count: > 0 } resolvedPaste)
            {
                PrepareComposerMutation();
                var attachedCount = 0;
                string? singleName = null;
                var warnings = new List<string>();
                if (!resolvedPaste.Any(item => item.Attachment is not null) &&
                    result.PasteFallbackText is { Length: > 0 } fallbackPaste)
                {
                    _composer.InsertPastedText(fallbackPaste, out var foldedAtom, _pasteCache, result.PasteFormatBadge);
                    SyncComposerAtomsWithAttachments();
                    CloseCompletion();
                    var stripNote = result.StrippedInvisibleCount > 0 ? $" · 已清洗 {result.StrippedInvisibleCount} 个隐形字符" : "";
                    if (foldedAtom is not null)
                    {
                        _lastFoldedPasteToken = foldedAtom.Token;
                        _pendingLargePasteToken = foldedAtom.Token;
                        var fmt = foldedAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
                        _status = $"已折叠粘贴 ({foldedAtom.LineCount} 行{fmt}) · 再次 Ctrl+V 展开{stripNote}";
                    }
                    else if (result.StrippedInvisibleCount > 0)
                    {
                        _status = $"已清洗 {result.StrippedInvisibleCount} 个隐形字符";
                    }
                }
                else
                {
                    foreach (var item in resolvedPaste)
                    {
                        if (item.Attachment is { } att)
                        {
                            if (TryAttachChip(att, item.AppendTrailingSpace, out var label))
                            {
                                attachedCount++;
                                singleName = label;
                            }
                            else if (item.LiteralText is { Length: > 0 } fallback)
                            {
                                _composer.InsertLiteralText(fallback);
                            }
                        }
                        else if (item.LiteralText is { Length: > 0 } literal)
                        {
                            _composer.InsertLiteralText(literal);
                        }
                        if (item.Warning is { Length: > 0 } warn)
                            warnings.Add(warn);
                    }
                    SyncComposerAtomsWithAttachments();
                    CloseCompletion();
                    foreach (var warn in warnings) Error(warn);
                    var stripNote = result.StrippedInvisibleCount > 0 ? $" · 已清洗 {result.StrippedInvisibleCount} 个隐形字符" : "";
                    if (attachedCount > 0)
                        _status = (attachedCount == 1 ? $"已识别并附加 {singleName}" : $"已识别并附加 {attachedCount} 项附件") + stripNote;
                    else if (result.StrippedInvisibleCount > 0)
                        _status = $"已清洗 {result.StrippedInvisibleCount} 个隐形字符";
                }
            }
            if (result.Tool is { } toolResult)
            {
                var toolIndex = _lines.Count;
                AppendLine("tool", toolResult.Output ?? "", tool: toolResult, images: result.Images);
                _toolOverrides[toolIndex] = "compact";
                if (!done.PreemptedByApproval && !ShouldPreserveTranscriptViewport)
                {
                    _scroll = 0;
                    MarkUserScrollChanged();
                }
            }
            if (result.Action?.Notice is { Length: > 0 } notice)
            {
                if (done.Id == "rename")
                {
                    _autoTitleAttemptedSessions.Add(_active.Id);
                    _completedTurnsSinceAutoTitle[_active.Id] = 0;
                    _pendingAutoTitle = false;
                    CancelAutoTitle(_active.Id);
                }
                else if (done.Id == "rename-ai")
                {
                    _autoTitleAttemptedSessions.Add(_active.Id);
                    _completedTurnsSinceAutoTitle[_active.Id] = 0;
                    _autoTitleFailures.Remove(_active.Id);
                    _pendingAutoTitle = false;
                }
                if (done.Id == "settings-render-ext")
                {
                    Interlocked.Increment(ref _imageGeneration);
                    if (_picker is not null && _pickerAction == "settings")
                        _picker.ReplaceChoices(CurrentSettingsChoices());
                }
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
        var prior = _active;
        CancelAutoTitle(prior.Id);
        _pendingAutoTitle = false;
        if (_composer.Text.Length != 0 || _attachments.Count != 0)
            _drafts[prior.Id] = (_composer.ExportDraft(), [.. _attachments]);
        (prior as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
        FailClosedPendingInteractionDialogs();
        DetachExtensionInteraction(prior);
        _active = next;
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            _tabs[_activeTabIndex].Session = next;
        AttachExtensionInteraction(next);
        ClosePicker(); CloseDialog(); _pendingExtensionDialogs.Clear(); _composer.Clear(); _attachments.Clear(); _detachedAtomFiles.Clear(); _lines.Clear(); _indices.Clear(); _deltas.Clear();
        _lineSources.Clear(); _toolOverrides.Clear();
        ResetAgentActivity();
        SeedAgentActivityFromSession(next);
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
        _composer.SyncSessionRefFloor(Composer.ScanMaxSessionRefId(next.History));
        _lastFoldedPasteToken = null;
        _lineSources.AddRange(HistorySources(next));
        _scroll = 0; _unseenLines = 0; _scrollTarget = null; _busy = false; _status = "就绪"; _transcriptGeneration++;
        _tokenSpeed.Reset();
        ResetSidebarContextState();
        MarkUserScrollChanged();
        _sidePanelScroll = 0; _rightPanelScroll = 0; _sidebarChangesReport = null;
        _queuedEntries.Clear(); _backgroundCommands.Clear(); _transcriptSelection = null;
        _selectingTranscript = false; _liveThinkingLine = null; _liveWorkingLabel = null;
        _release = Invoke(() => prior.DisposeAsync().AsTask());
    }

    private static bool SamePath(string a, string b) => a.Equals(b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string TakeComposerText(bool recordHistory = true)
    {
        var draft = _composer.HasAtoms ? _composer.ExportDraft() : null;
        var text = _composer.Take();
        _detachedAtomFiles.Clear();
        _lastFoldedPasteToken = null;
        if (recordHistory) RecordInputHistory(text, draft);
        return text;
    }

    private void RecordInputHistory(string? text, ComposerDraftState? draft = null)
    {
        if (!string.IsNullOrWhiteSpace(text))
            _inputHistory?.RecordStructured(text, draft, _pasteCache, _active.Project, _active.Id);
    }

    private void SendWithContext(string modelPrompt, string? historyText = null,
        IReadOnlyList<ChatInputPart>? baseParts = null, string? displayText = null,
        ComposerDraftState? draftSnapshot = null)
    {
        var attached = _attachments.ToArray();
        var files = Files();
        var project = _active.Project;
        Begin("send-files", async ct =>
        {
            var extracted = await ComposerInputExtractor.ExtractAsync(modelPrompt, attached, files, project, ct);
            if (string.IsNullOrWhiteSpace(extracted.Text) && !HasStandaloneAttachment(extracted.Attachments))
                throw new InvalidOperationException("请输入内容或附加有效文件后再发送。");
            var prompt = await files.PrepareAsync(extracted.Text, extracted.Attachments, ct, baseParts, displayText);
            return new Result(Prompt: prompt, HistoryText: historyText ?? modelPrompt,
                AutoAttachedPaths: extracted.AutoAttachedPaths, DraftSnapshot: draftSnapshot);
        }, cancellable: true);
    }

    private static string AttachmentDisplayName(FileAttachment file)
    {
        var trimmed = file.Path.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? file.Path : name;
    }

    private bool TryAttachChip(FileAttachment rawFile, bool appendTrailingSpace, out string displayName)
    {
        displayName = AttachmentDisplayName(rawFile);
        var existingIdx = _attachments.FindIndex(x =>
            SamePath(x.Path, rawFile.Path) && string.Equals(x.Selector, rawFile.Selector, StringComparison.Ordinal));
        if (existingIdx < 0 && _attachments.Count >= ProjectFiles.MaxAttachments)
        {
            Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。");
            return false;
        }
        if (existingIdx >= 0 && !string.IsNullOrEmpty(_attachments[existingIdx].AtomToken))
            _composer.RemoveAtomToken(_attachments[existingIdx].AtomToken);
        var kind = Composer.AtomKindFor(rawFile);
        var expansion = kind == ComposerAtomKind.Image ? "" : displayName + (rawFile.Selector ?? "");
        var atom = _composer.InsertAttachmentAtom(kind, displayName, rawFile.Path, expansion,
            detailLabel: rawFile.SummaryBadge, selector: rawFile.Selector, formatBadge: rawFile.FormatLabel,
            contentHash: Convert.ToHexString(rawFile.Digest).ToLowerInvariant(),
            appendTrailingSpace: appendTrailingSpace);
        var stored = rawFile with { AtomToken = atom.Token };
        if (existingIdx >= 0) _attachments[existingIdx] = stored;
        else _attachments.Add(stored);
        return true;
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

    private bool DeferSessionCommand(FuiCommand command, string argument,
        string? overrideAction = null, bool takeComposer = true)
    {
        var browsing = IsBrowsingSessionCommand(command, argument) && overrideAction != "tree";
        if (browsing || _release is null || _job is not null || _busy || _send is not null || _stop is not null || _reply is not null)
            return false;
        var deferredSessionSwitch = command.Id is ("new" or "resume" or "fork" or "move" or "rename" or "model" or "thinking" or "compact" or "kernel")
            || (command.Id == "context" && IsContextExportArgument(argument));
        if (!deferredSessionSwitch)
            return false;
        _deferred = (command, argument, overrideAction);
        _status = "等待切换完成";
        if (takeComposer) TakeComposerText();
        Dirty = true;
        return true;
    }

    private bool CanRun(FuiCommand c, string argument = "")
    {
        if (c.Id is "stop" or "quit") return true;
        if (_job is not null) { Error("上一项操作尚未结束。"); return false; }
        var isSessionOp = c.Kind == CommandKind.Session || (c.Id == "context" && IsContextSessionSubcommand(argument));
        if (isSessionOp && _active is not IFuiWorkbenchSession) { Error("当前会话未提供此操作。"); return false; }
        if (c.Id == "steer" && !_busy) { Error("仅能向运行中的回合插话。"); return false; }
        var browsing = IsBrowsingSessionCommand(c, argument);
        if (!browsing && (c.Id is ("new" or "resume" or "fork" or "move" or "rename" or "model" or "thinking" or "compact" or "kernel")
            || (c.Id == "context" && IsContextExportArgument(argument))))
        {
            Observe(ref _release, () => { });
            if (_busy || _send is not null || _stop is not null || _reply is not null || _release is not null)
            { Error("请在回合和上次切换结束后再执行此操作。"); return false; }
        }
        return true;
    }

    private static bool IsBrowsingSessionCommand(FuiCommand command, string argument) =>
        command.Picker && command.Id != "fork" &&
        (argument.Length == 0 ||
         (command.Id == "resume" && (argument.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                                     argument.Equals("tree", StringComparison.OrdinalIgnoreCase))));

    private static bool IsContextExportArgument(string argument)
    {
        var trimmed = argument.AsSpan().Trim();
        return trimmed.Equals("export", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("export ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("export\t", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContextSessionSubcommand(string argument) =>
        IsContextExportArgument(argument) ||
        argument.Trim().Equals("usage", StringComparison.OrdinalIgnoreCase);

    private void Run(FuiCommand c, string argument)
    {
        if (c.Kind == CommandKind.Session)
        {
            if (c.Id == "rename")
            {
                var renameArg = argument.Trim();
                if (renameArg.Length == 0)
                {
                    HandleBareRename(fromMouse: false);
                    return;
                }
                if (renameArg.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("ai", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("总结", StringComparison.Ordinal))
                {
                    TriggerManualAiRename();
                    return;
                }
                if (renameArg.Equals("manual", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("edit", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("手动", StringComparison.Ordinal))
                {
                    BeginRenameEdit();
                    return;
                }
            }
            if (c.Id == "steer" && argument.Length == 0)
            {
                BeginSteerEdit();
                return;
            }
            var backend = (IFuiWorkbenchSession)_active;
            if (c.Id == "resume")
            {
                if (argument.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("resume-all", async ct => new(Choices: await backend.ChoicesAsync("resume-all", ct),
                        Title: "恢复会话（全部项目含空/归档）"), cancellable: true);
                    return;
                }
                if (argument.Equals("tree", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("tree", async ct => new(Choices: await backend.ChoicesAsync("tree", ct),
                        Title: "会话分支树"), cancellable: true);
                    return;
                }
            }
            if (c.Id == "kernel")
            {
                var kernelArg = argument.Trim();
                if (kernelArg.Length == 0 || kernelArg.Equals("reload", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("kernel", async ct => new(Action: await backend.ExecuteAsync("reload", "", ct)));
                    return;
                }
                if (kernelArg.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("kernel", async ct => new(Action: await backend.ExecuteAsync("kernel", "rollback", ct)));
                    return;
                }
                Error($"未知 /kernel 子命令：{kernelArg}。可选：reload、rollback。");
                return;
            }
            if (c.Picker && argument.Length == 0)
                Begin(c.Id, async ct => new(Choices: await backend.ChoicesAsync(c.Id, ct)), cancellable: true);
            else Begin(c.Id, async ct => new(Action: await backend.ExecuteAsync(c.Id, argument, ct)),
                cancellable: c.Id == "queue" && argument.Length == 0);
            return;
        }
        if (c.Kind == CommandKind.Files)
        {
            if (c.Id == "paste")
            {
                if (_attachments.Count >= ProjectFiles.MaxAttachments)
                { Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。"); return; }
                Begin(c.Id, async ct => new Result(File: await Files().ReadClipboardImageAsync(ct)), cancellable: true);
                return;
            }
            if (c.Id == "attach")
            {
                RunAttachCommand(argument);
                return;
            }
            if (c.Id == "diff")
            {
                Diff(argument);
                return;
            }
            return;
        }
        switch (c.Id)
        {
            case "commands": Commands(); break;
            case "help": OpenHelpModal(); break;
            case "tab": RunTabCommand(argument); break;
            case "panel": RunPanelCommand(argument); break;
            case "settings": RunSettingsCommand(argument); break;
            case "math-syntax": RunMathSyntaxCommand(argument); break;
            case "math-size": RunMathSizeCommand(argument); break;
            case "extensions": Extensions(argument); break;
            case "doctor": RunDoctorCommand(argument); break;
            case "host": RunHostCommand(argument); break;
            case "update": RunUpdateCommand(argument); break;
            case "connect": Connect(argument); break;
            case "capabilities": Capabilities(argument); break;
            case "jobs": JobsCommand(argument); break;
            case "plan": HandlePlanCommand(argument); break;
            case "context": RunContextCommand(argument); break;
            case "transcript": OpenTranscript(argument); break;
            case "copy": OpenCopy(); break;
            case "tools": RunToolsCommand(argument); break;
            case "history": OpenPicker(c.Id, c.Label, BuildHistoryChoices(), argument,
                new FuiPickerOptions(PreserveOrder: true, Detail: item => item.Detail)); break;
            case "retry": Retry(); break;
            case "stop": Stop(); break;
            case "quit": RequestExit(); break;
        }
    }

    private void RunAttachCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Equals("preview", StringComparison.OrdinalIgnoreCase))
        {
            RunPreview("");
            return;
        }
        if (trimmed.StartsWith("preview ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("preview\t", StringComparison.OrdinalIgnoreCase))
        {
            RunPreview(trimmed[7..].TrimStart());
            return;
        }
        if (trimmed.Equals("detach", StringComparison.OrdinalIgnoreCase))
        {
            RunDetach("");
            return;
        }
        if (trimmed.StartsWith("detach ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("detach\t", StringComparison.OrdinalIgnoreCase))
        {
            RunDetach(trimmed[6..].TrimStart());
            return;
        }
        if (trimmed.Length == 0 || trimmed.EndsWith('/'))
        {
            Browse("attach", trimmed.Length == 0 ? "." : trimmed);
            return;
        }
        var path = StripQuotes(trimmed);
        if (_attachments.Count >= ProjectFiles.MaxAttachments && !_attachments.Any(a => SamePath(a.Path, path)))
        {
            Error($"每条消息最多附加 {ProjectFiles.MaxAttachments} 个文件。");
            return;
        }
        Begin("attach", async ct => new Result(File: await Files().ReadAttachmentAsync(path, ct)), cancellable: true);
    }

    private void RunPreview(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0 || trimmed.EndsWith('/'))
        {
            Browse("preview", trimmed.Length == 0 ? "." : trimmed);
            return;
        }
        var path = StripQuotes(trimmed);
        Begin("preview", async ct =>
        {
            var file = await Files().ReadPreviewAsync(path, ct);
            if (file.MimeType is not null && file.ImageBytes is not null)
            {
                var header = $"{file.Path} · {file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType}";
                return new Result(Action: new(header), Images: [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 18)]);
            }
            return new Result(Action: new($"{file.Path}\n{file.Text}"));
        }, cancellable: true);
    }

    private void RunDetach(string argument)
    {
        var path = StripQuotes(argument.Trim());
        if (path.Length == 0)
        {
            if (_attachments.Count >= 2) OpenDetachMultiSelectDialog();
            else OpenPicker("detach", "移除草稿附件", _attachments.Select(a => new FuiChoice(a.Path, a.Path)).ToArray());
            return;
        }
        var match = _attachments.FirstOrDefault(a => SamePath(a.Path, path));
        if (match is not null)
        {
            DetachAttachment(match);
            Info($"已移除 {path}");
        }
        else Error("该文件不在当前草稿中。");
    }

    private void SyncComposerAtomsWithAttachments()
    {
        if (_composer.Atoms.Count == 0 && _detachedAtomFiles.Count == 0 && !_attachments.Any(a => a.AtomToken is not null))
            return;
        for (var i = _attachments.Count - 1; i >= 0; i--)
        {
            var att = _attachments[i];
            if (att.AtomToken is { Length: > 0 } token && !_composer.Atoms.ContainsKey(token))
            {
                _detachedAtomFiles[token] = att;
                _attachments.RemoveAt(i);
            }
        }
        foreach (var atom in _composer.Atoms.Values)
        {
            if (_detachedAtomFiles.Remove(atom.Token, out var restored) &&
                !_attachments.Any(a => SamePath(a.Path, restored.Path)) &&
                _attachments.Count < ProjectFiles.MaxAttachments)
            {
                _attachments.Add(restored);
            }
        }
    }

    private void DetachAttachment(FileAttachment file)
    {
        _attachments.Remove(file);
        if (file.AtomToken is { Length: > 0 } token)
        {
            _detachedAtomFiles.Remove(token);
            _composer.RemoveAtomToken(token);
        }
    }

    private void ClearAllAttachments()
    {
        for (var i = _attachments.Count - 1; i >= 0; i--)
            DetachAttachment(_attachments[i]);
        _detachedAtomFiles.Clear();
    }

    private void HandleAttachmentMouseAction(string? action)
    {
        if (action is { Length: > 0 })
        {
            if (action.StartsWith("paste-detach:", StringComparison.Ordinal))
            {
                var token = action["paste-detach:".Length..];
                if (_composer.RemoveAtomToken(token))
                {
                    if (_lastFoldedPasteToken == token) _lastFoldedPasteToken = null;
                    if (_pendingLargePasteToken == token) _pendingLargePasteToken = null;
                    _status = "已移除粘贴片段";
                    Dirty = true;
                }
                return;
            }
            if (action.StartsWith("paste-preview:", StringComparison.Ordinal))
            {
                var token = action["paste-preview:".Length..];
                if (_composer.Atoms.TryGetValue(token, out var pasteAtom) && pasteAtom.Kind == ComposerAtomKind.Paste)
                {
                    _pendingLargePasteToken = token;
                    var fmt = pasteAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
                    OpenPicker("large-paste", $"粘贴片段 #{pasteAtom.Id} ({pasteAtom.LineCount} 行{fmt})",
                    [
                        new("expand", "在输入框中原地展开正文", "将折叠卡片还原为完整可编辑多行文本"),
                        new("artifact", "保存为粘贴文件并附加", "保存到会话隔离目录并作为独立上下文文件发送"),
                        new("wrap", "显式包裹 <attachment> 标签", "提交时强制以 <attachment> 块发送"),
                        new("inline", "保持隔离折叠卡片（默认）", "混合/大粘贴提交时自动隔离为 <pasted_content>")
                    ], options: new(PreserveOrder: true, Detail: choice => choice.Detail));
                    Dirty = true;
                }
                return;
            }
            if (action.StartsWith("detach:", StringComparison.Ordinal) &&
                int.TryParse(action.AsSpan(7), out var removeIdx) &&
                removeIdx >= 0 && removeIdx < _attachments.Count)
            {
                var target = _attachments[removeIdx];
                DetachAttachment(target);
                _status = $"已移除 {Path.GetFileName(target.Path)}";
                Dirty = true;
                return;
            }
            if (action.StartsWith("preview:", StringComparison.Ordinal) &&
                int.TryParse(action.AsSpan(8), out var previewIdx) &&
                previewIdx >= 0 && previewIdx < _attachments.Count)
            {
                var file = _attachments[previewIdx];
                if (file.MimeType is not null && file.ImageBytes is not null)
                {
                    var desc = file.ImageWidth > 0 ? $" · {file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType}" : "";
                    Info($"{file.Path}{desc}", [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 14)]);
                }
                else
                {
                    Info($"{file.Path}\n{file.Text}");
                }
                return;
            }
        }
        if (_job is null)
            TriggerUiAction(_attachments.Count > 0 ? "detach" : "attach");
    }

    private void AttachSmartPasteSegments(SmartPasteAnalysis analysis)
    {
        var files = Files();
        var segments = analysis.Segments;
        var isPureEntities = segments.All(s => s.Kind != PasteSegmentKind.Text || string.IsNullOrWhiteSpace(s.RawText));
        Begin("attach-paste", async ct =>
        {
            var resolved = new List<ResolvedPasteItem>(segments.Count);
            for (var i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var seg = segments[i];
                if (seg.Kind == PasteSegmentKind.Text)
                {
                    if (!isPureEntities)
                        resolved.Add(new(LiteralText: seg.RawText));
                    continue;
                }
                var nextIsWs = i + 1 < segments.Count && segments[i + 1].Kind == PasteSegmentKind.Text &&
                               segments[i + 1].RawText.Length > 0 && char.IsWhiteSpace(segments[i + 1].RawText[0]);
                var appendSpace = isPureEntities || !nextIsWs;
                try
                {
                    FileAttachment att;
                    if (seg.Kind == PasteSegmentKind.DataImage)
                    {
                        att = ProjectFiles.CreateDataUriImageAttachment(seg.DataMimeType!, seg.Base64Data!);
                    }
                    else
                    {
                        var full = seg.ResolvedPath!;
                        if (files.TryGetProjectRelativePath(full, out var relPath))
                            att = await files.ReadAttachmentAsync(relPath, ct, seg.LineSelector, seg.PageSelector);
                        else
                            att = await files.ReadExternalAttachmentAsync(full, ct, seg.LineSelector, seg.PageSelector);
                    }
                    resolved.Add(new(LiteralText: seg.RawText, Attachment: att, AppendTrailingSpace: appendSpace));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    // Preserve raw text inline when an individual entity is denied or unreadable instead of aborting the whole paste.
                    // For opportunistic mixed-prose path guesses, fail silently back to plain text instead of spamming red errors.
                    resolved.Add(new(LiteralText: isPureEntities ? null : seg.RawText, Warning: isPureEntities ? ex.Message : null));
                }
            }
            return new Result(
                ResolvedPaste: resolved,
                PasteFallbackText: isPureEntities ? null : analysis.SanitizedText,
                PasteFormatBadge: analysis.FormatBadge,
                StrippedInvisibleCount: analysis.StrippedInvisibleCount);
        }, cancellable: true);
    }

    private void AttachPastedFilePaths(IReadOnlyList<string> paths)
    {
        var files = Files();
        Begin("attach-paste", async ct =>
        {
            var loaded = new List<FileAttachment>(paths.Count);
            foreach (var full in paths)
            {
                ct.ThrowIfCancellationRequested();
                FileAttachment item = files.TryGetProjectRelativePath(full, out var relPath)
                    ? await files.ReadAttachmentAsync(relPath, ct)
                    : await files.ReadExternalAttachmentAsync(full, ct);
                loaded.Add(item);
            }
            return new Result(Files: loaded);
        }, cancellable: true);
    }

    private static string StripQuotes(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    private void RunContextCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            Context();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";
        switch (verb)
        {
            case "export":
                if (_active is not IFuiWorkbenchSession exportBackend)
                { Error("当前会话未提供此操作。"); return; }
                Begin("export", async ct => new Result(Action: await exportBackend.ExecuteAsync("export", rest, ct)));
                return;
            case "usage" when rest.Length == 0:
                if (_active is not IFuiWorkbenchSession usageBackend)
                { Error("当前会话未提供此操作。"); return; }
                Begin("usage", async ct => new Result(Action: await usageBackend.ExecuteAsync("usage", "", ct)), cancellable: true);
                return;
            case "stats" when rest.Length == 0:
                Stats();
                return;
            case "info" when rest.Length == 0:
                OpenInfo();
                return;
            default:
                Error($"未知 /context 参数：{trimmed}。可选：留空或 export [文件]、usage、stats、info。");
                return;
        }
    }

    private void RunToolsCommand(string argument)
    {
        var arg = argument.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "":
                ToggleSetting("expand-tools");
                return;
            case "collapsed" or "collapse":
                _toolOverrides.Clear();
                SetSetting("expand-tools", "collapsed", announce: true, preserveScroll: true);
                return;
            case "compact":
                _toolOverrides.Clear();
                SetSetting("expand-tools", "compact", announce: true, preserveScroll: true);
                return;
            case "detailed" or "expand":
                _toolOverrides.Clear();
                SetSetting("expand-tools", "detailed", announce: true, preserveScroll: true);
                return;
            default:
                Error($"未知 /tools 模式：{argument}。可选：collapsed、compact、detailed。");
                return;
        }
    }

    private void RunTreeSwitch(string sessionId)
    {
        if (FuiCommands.Get("resume") is not { } resumeCmd) return;
        if (DeferSessionCommand(resumeCmd, sessionId, overrideAction: "tree", takeComposer: false)) return;
        if (_active is not IFuiWorkbenchSession backend)
        {
            Error("当前会话未提供此操作。");
            return;
        }
        if (!CanRun(resumeCmd, sessionId)) return;
        Begin("tree", async ct => new Result(Action: await backend.ExecuteAsync("tree", sessionId, ct)));
    }

    private bool TriggerUiAction(string action, string argument = "")
    {
        if (_job is not null) return false;
        switch (action)
        {
            case "stats":
                Stats();
                return true;
            case "usage":
                if (_active is not IFuiWorkbenchSession usageBackend)
                {
                    Error("当前会话未提供此操作。");
                    return true;
                }
                Begin("usage", async ct => new Result(Action: await usageBackend.ExecuteAsync("usage", "", ct)), cancellable: true);
                return true;
            case "info":
                if (_active is IFuiSessionInspector) OpenInfo();
                else Context();
                return true;
            case "agents" or "bg" or "jobs":
                Jobs();
                return true;
            case var jobAction when jobAction.StartsWith("job:", StringComparison.Ordinal):
                Jobs(jobAction[4..]);
                return true;
            case "changes":
                Diff(argument);
                return true;
            case "detach":
                RunDetach(argument);
                return true;
            case "preview":
                RunPreview(argument);
                return true;
            default:
                if (FuiCommands.Get(action) is { } cmd && CanRun(cmd, argument))
                {
                    Run(cmd, argument);
                    return true;
                }
                return false;
        }
    }

    private void Browse(string action, string folder, string filter = "")
    {
        _browseFilter = filter;
        var label = action == "preview" ? "预览项目文件" : FuiCommands.Get(action)?.Label ?? action;
        Begin(action, ct =>
        {
            var page = Files().List(folder, ct);
            return Task.FromResult(new Result(Choices: page.Items, Title: $"{label} · {page.Folder}"));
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
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        MarkUserScrollChanged();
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
                var mode = !shell.IncludeInContext ? "!! · 仅本地输出"
                    : injected ? "! · 已加入模型上下文"
                    : "! · 仅本地输出（当前会话不支持上下文注入）";
                var argsJson = JsonSerializer.Serialize(new { command = shell.Command, mode });
                var exitCode = shell.TimedOut ? -1 : shell.ExitCode;
                var structured = $"ExitCode: {exitCode}\nSTDOUT:\n{shell.Stdout}\nSTDERR:\n{shell.Stderr}";
                var status = shell.TimedOut || shell.ExitCode != 0 ? ToolCallStatus.Failed : ToolCallStatus.Completed;
                var statusText = shell.TimedOut ? "超时" : shell.ExitCode != 0 ? $"退出码 {shell.ExitCode}" : null;
                var tool = new ToolCallSnapshot(
                    Name: "run_command",
                    ArgumentsJson: argsJson,
                    Status: status,
                    StatusText: statusText,
                    Output: structured,
                    IsErrorOutput: status == ToolCallStatus.Failed,
                    DurationMs: shell.DurationMs);
                return new Result(Tool: tool);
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

    private void HandlePlanCommand(string argument)
    {
        var arg = argument.Trim().ToLowerInvariant();
        if (arg.Length == 0)
        {
            Plan("plan");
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
                Error($"未知 /plan 参数：{argument}。可选：expand、collapse、hide、show。");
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
                    ModelImage.TryInspect(bytes, mime, out var width, out var height, out var format, out var decoded);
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
