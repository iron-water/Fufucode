using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core;
using Fufucode.App.Features.Extensions;
using Fufucode.App.Features.Plugins;

namespace Fufucode.App.Views;

/// <summary>工作台动作表：注册全部命令与快捷动作，以及复制、导出、归档、前进后退等会话操作。</summary>
internal sealed class WorkbenchCommands(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal string BranchLabel { get; set; } = "Git：未查询";
    private SessionPresentation _mockPresentation = new();
    private readonly List<(string? Session, AppPage Page)> _navigationHistory = new();
    private int _navigationIndex = -1;
    private bool _historyMoving;
    private double _zoom = 1;

    internal void RegisterWorkbenchActions()
    {
        void Action(string id, string title, string group, Func<Task> operation, Func<string?>? reason = null,
            string shortcut = "", bool hideWhenUnavailable = false) =>
            _shell.Register(id, title, group, shortcut, title, operation, reason, hideWhenUnavailable);
        void Now(string id, string title, string group, System.Action operation, Func<string?>? reason = null, string shortcut = "", bool hideWhenUnavailable = false) =>
            _shell.Register(id, title, group, shortcut, title, () => { operation(); return Task.CompletedTask; }, reason, hideWhenUnavailable);
        Now("toggle.left", "左侧边栏", "布局", () => _shell.ToggleDock(DockZone.Left));
        Now("toggle.right", "右侧边栏", "布局", () => _shell.ToggleDock(DockZone.Right));
        Now("toggle.bottom", "底部面板", "布局", () => _shell.ToggleDock(DockZone.Bottom), shortcut: "Ctrl+J");
        Now("layout.reset", "恢复默认布局", "布局", _shell.ResetDockLayout);
        Action("page.automation", "_shell.Graph 自主开发", "工作台", () => _shell.NavigateWorkspaceAsync(AppPage.Graph),
            () => _shell.Graph.GraphEnabled ? null : "_shell.Graph 模式已停用", hideWhenUnavailable: true);
        Now("page.local-review", "本地审查", "项目", () => _shell.OpenDockPage("local-review", DockZone.Right),
            () => !_shell.WorkbenchPages.ContainsKey("local-review") ? "请先在设置中启用本地审查模块" :
                _shell.ViewModel is null ? "会话尚未就绪" : !_shell.ViewModel.IsChatPage ? "返回工作区后可使用" : null, hideWhenUnavailable: true);
        Now("composer.toggle", "显示/隐藏输入区", "布局", () => _shell.Customization.Change(s => s with { Composer = s.Composer == "hidden" ? "reading" : "hidden" }));
        Now("summary.toggle", "变更摘要", "布局", () => _shell.Customization.Change(s => s with { ShowChangeSummary = !s.ShowChangeSummary }));
        Action("navigate.back", "返回", "导航", () => MoveHistoryAsync(-1), () => _navigationIndex > 0 ? null : "没有上一位置");
        Action("navigate.forward", "前进", "导航", () => MoveHistoryAsync(1), () => _navigationIndex + 1 < _navigationHistory.Count ? null : "没有下一位置");
        Action("session.previous", "上一个会话", "导航", () => AdjacentSessionAsync(-1), _shell.NavigationReady);
        Action("session.next", "下一个会话", "导航", () => AdjacentSessionAsync(1), _shell.NavigationReady);
        Action("session.new", "新建", "工作区", _shell.Graph.NewWorkspaceAsync, _shell.Ready);
        // 多窗口：直接打开当前会话的另一个可编辑视图，共享唯一会话写入者；
        // 当前窗口即使在忙碌也不受影响。
        Action("window.new", "新建窗口", "窗口", OpenSessionInSharedWindowAsync);
        // 同一会话的同步视图：窗口独立宿主引用，共享会话与事件流。
        Action("window.session", "在新窗口中打开当前会话（同步）", "窗口",
            OpenSessionInSharedWindowAsync,
            () => _shell.Host is null ? "会话尚未就绪" : null);
        // 朗读只在 service.speech-synthesis 插件激活时存在：未安装时播放类动作整条从菜单消失，
        // 不留一排灰色条目；设置动作始终保留，作为未安装时的说明与安装入口。
        string? SpeechReady() => _shell.SpeechInstalled ? null : "未安装或未启用语音朗读扩展，请在设置 › 扩展中安装 service.speech-synthesis";
        Now("speech.stop", "停止朗读", "会话", _shell.Speech.Stop,
            () => SpeechReady() ?? (_shell.Speech.IsSpeaking ? null : "没有正在朗读的回复"), hideWhenUnavailable: true);
        Action("speech.pause", "暂停朗读", "会话", _shell.Speech.PauseAsync,
            () => SpeechReady() ?? (_shell.Speech.IsSpeaking && !_shell.Speech.IsPaused ? null : "没有可暂停的朗读"), hideWhenUnavailable: true);
        Action("speech.resume", "继续朗读", "会话", _shell.Speech.ResumeAsync,
            () => SpeechReady() ?? (_shell.Speech.IsPaused ? null : "朗读未暂停"), hideWhenUnavailable: true);
        Action("speech.settings", "朗读设置", "会话", _shell.ShowSpeechSettingsAsync);
        Action("speech.start", "开始朗读", "会话", () => _shell.Speech.SpeakAsync(LastAssistantText()),
            () => SpeechReady() ?? (LastAssistantText().Length == 0 ? "没有可朗读的回复" : null), hideWhenUnavailable: true);
        Now("session.rename", "重命名", "会话", () => _shell.ChatPage.BeginRename(), () => _shell.ViewModel?.Sidebar.IsReal == true ? null : "Mock 会话没有持久名称");
        Now("session.search", "会话内查找", "会话", _shell.ChatPage.FindConversation, _shell.Ready);
        Now("session.pin", "置顶/取消置顶", "会话", () => ChangeSessionPresentation(s => s with { Pinned = !s.Pinned }), _shell.Ready);
        Now("session.unread", "标为未读", "会话", () => ChangeSessionPresentation(s => s with { Unread = true }), _shell.Ready);
        Action("session.archive", "归档当前会话", "会话", ArchiveCurrentAsync, _shell.IdleReal);
        Action("session.archives", "已归档会话", "会话", ShowArchivesAsync, () => _shell.Host is null ? "Mock 没有归档历史" : null);
        Action("session.fork", "分叉", "会话", () => _shell.ChatPage.ChooseForkPointAsync(), _shell.IdleReal);
        Action("session.kernel", "内核时间线", "会话", _shell.ShowKernelTimelineAsync, () => _shell.Host is null ? "Mock 会话没有内核事件日志" : null);
        Action("session.side", "新建侧聊", "会话", _shell.SideChat.StartSideChatAsync, _shell.IdleReal);
        Action("session.schedule", "添加计划任务", "会话", _shell.ShowSchedulesAsync, _shell.Ready);
        Action("session.export", "导出为 Markdown", "会话", ExportSessionAsync, _shell.Ready);
        Action("session.export.metadata", "导出元数据", "会话", ExportSessionMetadataAsync, _shell.Ready);
        Action("session.export.pdf", "导出为 PDF", "会话", ExportSessionPdfAsync, _shell.Ready);
        // Word 导出由扩展登记的 docx 格式提供；没有登记时动作不出现。
        Action("session.export.docx", "导出为 Word", "会话", () => ExportSessionAsAsync("docx", "导出为 Word"),
            () => (_shell.ExtensionHostState?.Ui ?? AppExtensionHost.CurrentUi).FindSessionExport("docx") is null ? "未启用扩展预览扩展" : _shell.Ready(),
            hideWhenUnavailable: true);
        Action("session.fork.worktree", "在新工作树中创建分支", "会话", _shell.ForkIntoWorktreeAsync,
            () => _shell.IdleReal() ?? (_shell.Host?.Current.Session.FilePath is null ? "会话尚未落盘" : null));
        Action("copy.id", "复制会话 ID", "会话", () => CopyAsync(_shell.CurrentSessionId ?? "mock-window"), _shell.Ready);
        Action("copy.project", "复制文件夹路径", "会话", () => CopyAsync(_shell.Host?.ProjectPath ?? Environment.CurrentDirectory));
        Action("copy.task", "复制会话文件路径", "会话", () => CopyAsync(_shell.Host!.Current.Session.FilePath!), () => _shell.Host?.Current.Session.FilePath is null ? "会话尚未落盘" : null);
        Action("copy.log", "复制日志路径", "诊断", () => CopyAsync(_shell.Host!.Current.DiagnosticFilePath), () => _shell.Host is null ? "当前没有 Pi 诊断日志" : null);
        Action("copy.markdown", "复制为 Markdown", "会话", () => CopyAsync(SessionMarkdown()), _shell.Ready);
        Action("copy.workdir", "复制工作目录", "会话", () => CopyAsync(_shell.Host?.ProjectPath ?? Environment.CurrentDirectory));
        Action("copy.deeplink", "复制深度链接", "会话", () => CopyAsync(SessionDeepLink.Create(_shell.CurrentSessionId!, _shell.Host!.ProjectPath)), () => _shell.Host is null ? "Mock 没有持久会话链接" : null);
        Now("project.explorer", "在资源管理器中打开", "项目", () => MainWindow.OpenExternal(_shell.Host?.ProjectPath ?? Environment.CurrentDirectory));
        Action("project.open", "打开文件夹", "项目", _shell.OpenProjectAsync);
        Action("project.openWith", "打开方式", "项目", ShowOpenWithAsync);
        Action("session.foreground", "前台运行", "会话", () => { _shell.Window.Activate(); return _shell.NavigateWorkspaceAsync(AppPage.Chat); }, _shell.Ready);
        Action("diagnostics.export", "导出完整诊断包", "诊断", ExportDiagnosticsAsync);
        Action("help.shortcuts", "键盘快捷键", "帮助", () => ShowTextAsync("键盘快捷键", string.Join("\n", _shell.Actions.Actions.Where(a => a.Shortcut.Length > 0).Select(a => a.Shortcut + "    " + a.Title))));
        Action("help.troubleshoot", "故障排除", "帮助", ShowDiagnosticsAsync);
        Action("help.update", "检查更新", "帮助", ShowUpdateSettingsAsync);
        Action("help.about", "关于 Fufucode", "帮助", ShowAboutAsync);
        Action("auth.manage", "模型认证管理", "设置", _shell.ShowAuthenticationAsync, _shell.Ready);
        Now("view.fullscreen", "切换全屏", "窗口", () => _shell.Window.WindowState = _shell.Window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen);
        Now("view.zoomIn", "放大", "窗口", () => SetZoom(_zoom + .1));
        Now("view.zoomOut", "缩小", "窗口", () => SetZoom(_zoom - .1));
        Now("view.zoomReset", "实际大小", "窗口", () => SetZoom(1));
        foreach (var (id, title) in new[] { ("status.connection", "后端连接"), ("status.shell", "Shell 连接"), ("status.activity", "会话活动"), ("status.tokens", "会话 Token"), ("status.duration", "会话用时"), ("status.project", "项目名称"), ("status.branch", "Git 分支") })
            Action(id, title, "状态", () => ShowTextAsync(title, _shell.Appearance.StatusText(id)));
        Now("edit.undo", "撤销", "编辑", () => FocusedText()?.Undo());
        Now("edit.redo", "重做", "编辑", () => FocusedText()?.Redo());
        Now("edit.cut", "剪切", "编辑", () => FocusedText()?.Cut());
        Now("edit.copy", "复制", "编辑", () => FocusedText()?.Copy());
        Now("edit.paste", "粘贴", "编辑", () => FocusedText()?.Paste());
        Now("edit.delete", "删除选中文字", "编辑", () => { if (FocusedText() is { IsReadOnly: false } text) text.SelectedText = ""; });
        Now("edit.selectAll", "全选", "编辑", () => FocusedText()?.SelectAll());
    }
    private TextBox? FocusedText() => _shell.Window.FocusManager?.GetFocusedElement() as TextBox ?? LastTextFocus;
    internal TextBox? LastTextFocus { get; set; }
    private void SetZoom(double zoom)
    { _zoom = Math.Clamp(zoom, .75, 1.5); _shell.Customization.Change(s => s with { FontSize = 13 * _zoom }); }
    internal async Task NewChatAsync()
    {
        if (_shell.Host is null)
        {
            if (_shell.Options.Mode == AppSessionMode.Real)
            {
                if (_shell.Switching || _shell.Restarting || _shell.IsClosed || !await _shell.ConfirmLeaveSettingsAsync()) return;
                _shell.Graph.GraphEntryPending = false;
                _shell.Options = _shell.Options with { ProjectPath = ScratchWorkspace.Ensure(_shell.Graph.GraphLayout), SessionId = null, NewSession = true, StartGraph = false };
                await _shell.BootstrapRealAsync();
            }
            else
            {
                await _shell.NavigateWorkspaceAsync(AppPage.Chat);
                _shell.ViewModel?.Timeline.Reset();
                if (_shell.ViewModel is not null) { _shell.ViewModel.Input.DraftText = ""; _shell.ViewModel.Input.ReferenceContext = ""; }
            }
        }
        else
        {
            if (_shell.Switching || _shell.Restarting || _shell.IsClosed) return;
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
            if (_shell.ViewModel?.IsChatPage != true) return;
            var scratch = ScratchWorkspace.Ensure(_shell.Options.CreateAppDataLayout());
            await _shell.SwitchProjectAsync(scratch);
            if (_shell.Host is null || !RealSessionHost.PathEquals(_shell.Host.ProjectPath, scratch)) return;
            await _shell.SwitchSessionAsync(null);
            await _shell.NavigateWorkspaceAsync(AppPage.Chat);
        }
    }
    internal AppOptions CreateTemporaryOptions()
    {
        var root = Path.Combine(Path.GetTempPath(), "Fufucode", "temporary-" + Guid.NewGuid().ToString("N"));
        var source = _shell.Options.CreateAppDataLayout();
        var target = new AppDataLayout(root);
        target.EnsureCreated();
        new AppSettingsStore(target).Update(_ => new AppSettingsStore(source).Current);
        // Carry provider configuration, while keeping history and desktop metadata isolated.
        foreach (var name in new[] { "models.json", "auth.json", "fufucode-provider.txt" })
        {
            var path = Path.Combine(source.AgentDirectory, name);
            if (File.Exists(path)) File.Copy(path, Path.Combine(target.AgentDirectory, name));
        }
        return _shell.Options with { AppDataRootOverride = root, SessionId = null, ProjectPath = _shell.Host?.ProjectPath ?? _shell.Options.ProjectPath };
    }
    /// <summary>同一会话的同步视图：新窗口独立选择会话，事实仍归同一个持久会话。</summary>
    internal async Task OpenSessionInSharedWindowAsync()
    {
        if (_shell.Host is null)
        {
            new MainWindow(_shell.Options with { SessionId = null, NewSession = true, ShareSession = false }).Show();
            return;
        }
        var sharedHost = await _shell.Host.CreateWindowViewAsync();
        try
        {
            new MainWindow(_shell.Options with
            {
                ProjectPath = sharedHost.ProjectPath,
                SessionId = sharedHost.Current.Session.Id,
                NewSession = false,
                ShareSession = true,
            }, sharedHost).Show();
        }
        catch
        {
            await sharedHost.DisposeAsync();
            throw;
        }
    }

    private Task SwitchChatTabFocusAsync()
    {
        if (_shell.ViewModel?.IsChatPage != true) return _shell.NavigateWorkspaceAsync(AppPage.Chat);
        if (_shell.ChatPage.IsKeyboardFocusWithin)
        {
            var page = _shell.DockLayout.Selected[DockZone.Right];
            if (page is null || !_shell.WorkbenchPages.ContainsKey(page)) page = "files";
            _shell.OpenDockPage(page, DockZone.Right);
            _shell.WorkbenchPages[page].Content.Focusable = true; _shell.WorkbenchPages[page].Content.Focus();
        }
        else _shell.ChatPage.Input.Focus();
        return Task.CompletedTask;
    }
    internal void PreviewArtifact(string path)
    {
        var full = Path.GetFullPath(path, _shell.Host?.ProjectPath ?? Environment.CurrentDirectory);
        if (!File.Exists(full)) throw new FileNotFoundException("文件已不存在", full);
        _shell.ViewModel?.WorkspacePanel.OpenFilePreview(full);
        Views.BrowserView.TryPreviewFile(_shell.WorkspacePanel, full);
        Views.BrowserView.TryPreviewFile(_shell.Window, full);
        _shell.OpenDockPage("files", DockZone.Right);
    }
    private SessionPresentation CurrentPresentation => _shell.Host is null ? _mockPresentation : SessionPresentation.Load(_shell.Host.Manager.Metadata, _shell.Host.Current.Session.Id);
    private void ChangeSessionPresentation(Func<SessionPresentation, SessionPresentation> edit)
    {
        var next = edit(CurrentPresentation);
        if (_shell.Host is null) _mockPresentation = next;
        else
        {
            SessionPresentation.Save(_shell.Host.Manager.Metadata, _shell.Host.Current.Session.Id, next);
            _shell.ViewModel?.Sidebar.UpdateSessions(MainWindow.BuildSessionItems(_shell.Host), _shell.Host.Current.Session.Id, _shell.Host.Current.Session.Name ?? "");
        }
        _shell.ViewModel?.Sidebar.SelectedSession?.MarkUnread(next.Unread);
        _shell.RenderOverview();
    }
    internal async Task ArchiveCurrentAsync()
    {
        if (_shell.Host is null) return;
        var id = _shell.Host.Current.Session.Id;
        var archivedProjects = ProjectArchive.LoadSet(_shell.Host.Manager.Metadata);
        var next = _shell.Host.Sessions.FirstOrDefault(s => s.Id != id &&
            !SessionArchive.IsArchived(_shell.Host.Manager.Metadata, s, archivedProjects));
        if (next is null) await _shell.SwitchSessionAsync(null); else await _shell.SwitchSessionAsync(next.Id);
        if (_shell.CurrentSessionId == id) throw new InvalidOperationException("当前会话未切换，不会归档正在使用的会话。");
        SessionPresentation.Save(_shell.Host.Manager.Metadata, id, SessionPresentation.Load(_shell.Host.Manager.Metadata, id) with { Archived = true });
        _shell.ViewModel?.Sidebar.UpdateSessions(MainWindow.BuildSessionItems(_shell.Host), _shell.Host.Current.Session.Id, _shell.Host.Current.Session.Name ?? "");
        _shell.RenderOverview();
    }
    /// <summary>“已归档”入口：打开设置中的归档管理页（项目与会话统一管理）。</summary>
    internal async Task ShowArchivesAsync()
    {
        if (_shell.ViewModel is null) return;
        _shell.ViewModel.Settings.SelectCategory("storage");
        _shell.ViewModel.Settings.OpenPage("storage.archive");
        await _shell.NavigateWorkspaceAsync(AppPage.Settings);
        _shell.ArchivePage?.Refresh();
    }
    internal void RecordNavigation()
    {
        if (_historyMoving || _shell.ViewModel is null) return;
        var point = (_shell.CurrentSessionId, _shell.ViewModel.CurrentPage);
        if (_navigationIndex >= 0 && _navigationHistory[_navigationIndex] == point) return;
        if (_navigationIndex + 1 < _navigationHistory.Count) _navigationHistory.RemoveRange(_navigationIndex + 1, _navigationHistory.Count - _navigationIndex - 1);
        _navigationHistory.Add(point); _navigationIndex = _navigationHistory.Count - 1;
        _shell.Actions.RefreshCapabilities();
    }
    private async Task MoveHistoryAsync(int direction)
    {
        var index = _navigationIndex + direction;
        if (index < 0 || index >= _navigationHistory.Count) return;
        _historyMoving = true;
        try
        {
            var target = _navigationHistory[index];
            if (target.Session is { } id && id != _shell.CurrentSessionId) await _shell.SwitchSessionAsync(id);
            await _shell.NavigateWorkspaceAsync(target.Page);
            if (_shell.ViewModel?.CurrentPage == target.Page && target.Session == _shell.CurrentSessionId) _navigationIndex = index;
        }
        finally { _historyMoving = false; _shell.Actions.RefreshCapabilities(); }
    }
    private async Task AdjacentSessionAsync(int direction)
    {
        if (_shell.Host is null) return;
        var archivedProjects = ProjectArchive.LoadSet(_shell.Host.Manager.Metadata);
        var sessions = _shell.Host.Sessions.Where(s =>
            !SessionArchive.IsArchived(_shell.Host.Manager.Metadata, s, archivedProjects)).ToArray();
        var current = Array.FindIndex(sessions, s => s.Id == _shell.CurrentSessionId);
        var index = current + direction;
        if (index >= 0 && index < sessions.Length) await _shell.SwitchSessionAsync(sessions[index].Id);
    }
    internal Task CopyAsync(string text) => _shell.Window.Clipboard is null ? Task.FromException(new InvalidOperationException("剪贴板不可用")) : Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(_shell.Window.Clipboard, text);
    private string LastAssistantText() => _shell.ViewModel is null ? "" :
        _shell.ViewModel.Timeline.Entries.LastOrDefault(e => e is AssistantMessageViewModel) is { } entry ? Views.MessageActionsView.MessageText(entry) : "";

    /// <summary>导出会话元数据（JSON）：会话身份、模型、用时与产物清单，不含正文。</summary>
    private async Task ExportSessionMetadataAsync()
    {
        var payload = new
        {
            sessionId = _shell.CurrentSessionId ?? "mock-window",
            title = _shell.ViewModel?.Sidebar.SelectedSession?.Title,
            model = _shell.ViewModel?.StatusBar.ModelText,
            project = _shell.Host?.ProjectPath,
            exportedAt = DateTimeOffset.Now,
            artifactCount = _shell.ViewModel?.Timeline.Entries.OfType<AssistantMessageViewModel>().Count(e => e.HasArtifactSummary) ?? 0,
            changeCount = _shell.ViewModel?.Timeline.Entries.OfType<AssistantMessageViewModel>().Count(e => e.HasChangeSummary) ?? 0,
        };
        var file = await _shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = "导出会话元数据", SuggestedFileName = "fufucode-session.json", DefaultExtension = "json" });
        if (file is null) return;
        using var stream = await file.OpenWriteAsync(); stream.SetLength(0); using var writer = new StreamWriter(stream);
        await writer.WriteAsync(System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    internal string SessionMarkdown()
    {
        var text = new StringBuilder("# " + (_shell.ViewModel?.Sidebar.SelectedSession?.Title ?? "会话") + "\n\n");
        if (_shell.ViewModel is null) return text.ToString();
        foreach (var entry in _shell.ViewModel.Timeline.Entries)
        {
            var content = Views.MessageActionsView.MessageText(entry);
            if (content.Length == 0) continue;
            text.Append("## ").Append(entry is UserMessageViewModel ? _shell.Customization.Current.UserName : _shell.Customization.Current.AssistantName).Append("\n\n").Append(content).Append("\n\n");
        }
        return text.ToString();
    }
    /// <summary>收集导出所需的标题、元信息与消息；PDF / DOCX 共用。</summary>
    private (string Title, List<(string Label, string Value)> Metadata, List<SessionPdfMessage> Messages) CollectSessionExport()
    {
        var messages = new List<SessionPdfMessage>();
        if (_shell.ViewModel is not null)
        {
            foreach (var entry in _shell.ViewModel.Timeline.Entries)
            {
                var content = Views.MessageActionsView.MessageText(entry);
                if (content.Length == 0) continue;
                var isUser = entry is UserMessageViewModel;
                messages.Add(new SessionPdfMessage(
                    isUser ? _shell.Customization.Current.UserName : _shell.Customization.Current.AssistantName,
                    content,
                    isUser));
            }
        }

        var title = _shell.ViewModel?.Sidebar.SelectedSession?.Title;
        var metadata = new List<(string Label, string Value)>
        {
            ("会话", string.IsNullOrWhiteSpace(title) ? "未命名会话" : title!),
            ("会话 ID", _shell.CurrentSessionId ?? "mock-window"),
            ("项目", _shell.Host?.ProjectPath ?? Environment.CurrentDirectory),
            ("模型", _shell.ViewModel?.StatusBar.ModelText ?? string.Empty),
            ("导出时间", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss")),
        };
        return (string.IsNullOrWhiteSpace(title) ? "Fufucode 会话" : title!, metadata, messages);
    }

    /// <summary>导出为 PDF：插件登记了 pdf 格式时用插件排版，否则用内置 SkiaSharp 排版。</summary>
    private async Task ExportSessionPdfAsync()
    {
        if ((_shell.ExtensionHostState?.Ui ?? AppExtensionHost.CurrentUi).FindSessionExport("pdf") is not null)
        {
            await ExportSessionAsAsync("pdf", "导出为 PDF");
            return;
        }
        if (_shell.ViewModel is null) return;
        var file = await _shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = "导出为 PDF", SuggestedFileName = "fufucode-session.pdf", DefaultExtension = "pdf" });
        if (file is null) return;

        var (title, metadata, messages) = CollectSessionExport();
        using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        SessionPdfExporter.Write(stream, title, metadata, messages);
    }

    /// <summary>用插件登记的导出格式写文件；格式在选择文件期间被撤回时不写。</summary>
    private async Task ExportSessionAsAsync(string formatId, string pickerTitle)
    {
        if (_shell.ViewModel is null) return;
        var file = await _shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = pickerTitle, SuggestedFileName = "fufucode-session." + formatId, DefaultExtension = formatId });
        if (file is null || (_shell.ExtensionHostState?.Ui ?? AppExtensionHost.CurrentUi).FindSessionExport(formatId) is not { } format) return;

        var (title, metadata, messages) = CollectSessionExport();
        var document = new SessionExportDocument(title, metadata,
            messages.Select(message => new SessionExportMessage(message.Speaker, message.Text, message.IsUser)).ToArray());
        using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        format.Write(stream, document);
    }

    private async Task ExportSessionAsync()
    {
        var file = await _shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "导出会话", SuggestedFileName = "fufucode-session.md", DefaultExtension = "md" });
        if (file is null) return;
        using var stream = await file.OpenWriteAsync(); stream.SetLength(0); using var writer = new StreamWriter(stream);
        await writer.WriteAsync(SessionMarkdown());
    }
    internal Task ShowOpenWithAsync()
    {
        var panel = new StackPanel { Spacing = 8 };
        var folder = _shell.Host?.ProjectPath ?? Environment.CurrentDirectory;
        var explorer = new Button { Content = "资源管理器" }; explorer.Click += (_, _) => MainWindow.OpenExternal(folder); panel.Children.Add(explorer);
        foreach (var (name, executable) in new[] { ("VS Code", "code.cmd"), ("Cursor", "cursor.cmd"), ("IntelliJ IDEA", "idea64.exe") })
        {
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(p => Path.Combine(p.Trim('"'), executable)).FirstOrDefault(File.Exists);
            var button = new Button { Content = name, IsEnabled = path is not null };
            Avalonia.Automation.AutomationProperties.SetHelpText(button, path ?? "未在 PATH 中找到，可用下面的自选程序");
            button.Click += (_, _) => Process.Start(new ProcessStartInfo { FileName = path!, Arguments = "\"" + folder + "\"", UseShellExecute = true }); panel.Children.Add(button);
        }
        var custom = new Button { Content = "选择程序…" };
        custom.Click += async (_, _) =>
        {
            var files = await _shell.Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择编辑器", FileTypeFilter = [new("程序") { Patterns = ["*.exe"] }] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) Process.Start(new ProcessStartInfo { FileName = path, ArgumentList = { folder }, UseShellExecute = false });
        };
        panel.Children.Add(custom); return ShowPanelAsync("打开方式", panel);
    }
    private Task ShowDiagnosticsAsync() => ShowTextAsync("系统状态与故障排除", DiagnosticSummary());

    /// <summary>关于 Fufucode：版本与数据目录，并把反馈入口收进这里。</summary>
    private Task ShowAboutAsync()
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        var version = typeof(MainWindow).Assembly.GetName().Version;
        panel.Children.Add(new TextBlock { Text = "Fufucode", FontWeight = Avalonia.Media.FontWeight.SemiBold, FontSize = 16 });
        panel.Children.Add(new TextBlock { Text = "基于官方 Pi RPC 的 Avalonia 桌面客户端", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "版本 " + version, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Opacity = .75, FontSize = 12 });
        panel.Children.Add(new TextBlock { Text = "数据目录：" + _shell.Options.CreateAppDataLayout().Root, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Opacity = .75, FontSize = 12 });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var feedback = new Button { Content = "反馈问题" };
        feedback.Click += async (_, _) => await ExportDiagnosticsAsync();
        actions.Children.Add(feedback);
        panel.Children.Add(actions);
        return ShowPanelAsync("关于 Fufucode", panel);
    }
    private string DiagnosticSummary() => $"应用：{typeof(MainWindow).Assembly.GetName().Version}\n.NET：{Environment.Version}\n系统：{Environment.OSVersion}\n{_shell.ViewModel?.StatusBar.ConnectionText}\n{_shell.ViewModel?.StatusBar.ActivityText}\n审批：{_shell.ViewModel?.StatusBar.ApprovalText}\n数据：{_shell.Options.CreateAppDataLayout().Root}\n日志：{_shell.Host?.Current.DiagnosticFilePath ?? "无"}\nUI 配置：{_shell.Customization.ScopePath}\nUI 诊断：{_shell.Customization.Status}";
    private async Task ExportDiagnosticsAsync()
    {
        var file = await _shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "导出诊断包", SuggestedFileName = "fufucode-diagnostics.zip", DefaultExtension = "zip" });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync(); stream.SetLength(0);
        var count = await DiagnosticExport.WriteArchiveAsync(_shell.Options.CreateAppDataLayout(), stream,
            typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "unknown");
        await ShowTextAsync("诊断包已导出", $"已导出 {count} 条脱敏调用记录。未包含凭据、环境变量值、会话正文或原始配置。");
    }
    private async Task ShowUpdateSettingsAsync()
    {
        if (_shell.ViewModel is null) return;
        _shell.ViewModel.Settings.SelectCategory("about");
        await _shell.NavigateWorkspaceAsync(AppPage.Settings);
        await _shell.ViewModel.Settings.CheckAndUpgradeAsync();
    }
    internal Task ShowTextAsync(string title, string text) => ShowPanelAsync(title, new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 200 });
    /// <summary>
    /// 通用面板对话框：沿用 <see cref="Views.AppDialog"/> 的底色与页脚，
    /// 不再裸 new Window——那会让深色主题下丢失背景，出现纯黑窗口。
    /// </summary>
    internal async Task ShowPanelAsync(string title, Control content)
    {
        var close = new Button { Content = "关闭", IsCancel = true, MinWidth = 88 };
        var dialog = Views.AppDialog.Create(title, 640);
        dialog.CanResize = true;
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = 480;
        dialog.MinWidth = 400;
        dialog.MinHeight = 250;

        var body = new Border
        {
            Margin = new Thickness(24, 4, 24, 16),
            Child = new ScrollViewer { Content = content },
        };
        var footer = Views.AppDialog.Footer(close);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(body);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        dialog.Content = root;
        close.Click += (_, _) => dialog.Close();
        await Views.SkinDialog.ShowAsync(dialog, _shell.Window);
    }
}
