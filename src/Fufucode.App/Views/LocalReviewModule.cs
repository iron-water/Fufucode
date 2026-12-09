using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Fufucode.App.Features.LocalReview;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Core.Features.LocalReview;

namespace Fufucode.App.Views;

/// <summary>本地审查页：创建、按项目切换、启用开关与审查定位查看。</summary>
internal sealed class LocalReviewModule(IMainWindowShell shell)
{
    private readonly IMainWindowShell _shell = shell;

    internal LocalReviewPageView CreateLocalReviewPage()
    {
        var root = Path.Combine(Program.SelfTestDataRoot ?? _shell.Options.CreateAppDataLayout().Root, "local-review");
        var vm = new LocalReviewViewModel(root,
            _shell.Options.Mode == AppSessionMode.Mock ? null : new DesktopReviewExecutor(_shell, root), new ReviewHost(this));
        vm.ProjectPath = _shell.Host?.ProjectPath ?? _shell.Options.ProjectPath ?? Environment.CurrentDirectory;
        var page = new LocalReviewPageView();
        page.Attach(vm);
        return page;
    }

    internal void UpdateLocalReviewProject(string path)
    {
        if (_shell.WorkbenchPages.ContainsKey("local-review"))
        {
            var vm = ((LocalReviewPageView)_shell.WorkbenchPages["local-review"].Content).ViewModel!;
            vm.ProjectPath = path;
            vm.RefreshExecutorContext();
        }
    }

    internal void ApplyLocalReviewModuleState(bool enabled)
    {
        _shell.WorkbenchPages.SetEnabled("local-review", enabled, MainWindow.DetachWorkbenchControl);
        _shell.PruneDockLayout();
        _shell.RenderDockPages();
        _shell.Actions.RefreshCapabilities();
    }

    internal string SetLocalReviewModuleEnabled(bool enabled)
    {
        ApplyLocalReviewModuleState(enabled);
        _shell.ModulePreferencesCanWrite = true;
        if (_shell.Host is null) return (enabled ? "已启用" : "已停用") + " · 当前演示窗口";
        try { _shell.SaveModulePreferences(); return (enabled ? "已启用" : "已停用") + " · 已保存到此项目"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { return "状态已变更 · 保存失败：" + error.Message; }
    }

    /// <summary>The click captures an explicit model/runtime. No default-model launch or mock review.</summary>
    private sealed class DesktopReviewExecutor(IMainWindowShell window, string root) : ILocalReviewExecutor
    {
        public string Model => window.Host?.Chat is Fufucode.App.Abstractions.IBackendChatSession backend
            ? backend.BackendName + " · " + (window.Host?.Chat.CurrentModel ?? "尚未选择模型")
            : "尚未选择模型";

        public async Task<LocalReviewRunResult> ReviewAsync(LocalReviewScopeResolution scope, CancellationToken cancellationToken = default)
        {
            var host = window.Host;
            var model = host?.Chat.CurrentModel;
            if (host is null || string.IsNullOrWhiteSpace(model))
                return Failure(scope, "请先连接真实会话并选择模型；审查不会自动选择模型。");
            if (!string.Equals(AppDataLayout.NormalizeProjectPath(scope.ProjectPath), host.ProjectPath, StringComparison.OrdinalIgnoreCase))
                return Failure(scope, "审查目录与当前项目不同，请先打开该项目。");
            var owner = new FumoReviewExecutionOwner(host.Manager.Layout, host.ProjectPath, RealSessionHost.StartHostForTesting);
            var executor = new LocalReviewHarnessExecutor(root, host.Current.Session.ProjectId, model, owner: owner);
            return await executor.ReviewAsync(scope, cancellationToken);
        }

        private LocalReviewRunResult Failure(LocalReviewScopeResolution scope, string error) =>
            new(scope, null, LocalReviewRunStatus.Failed, [], [], Model, null, error, false, DateTimeOffset.UtcNow);
    }

    private sealed class ReviewHost(LocalReviewModule owner) : ILocalReviewHostRequests
    {
        public void OpenWorktree(string path) => MainWindow.OpenExternal(path);
        public void JumpToLocation(string path, int line) => Dispatcher.UIThread.Post(() => _ = owner.ShowReviewLocationAsync(path, line));
        public async Task<string?> PickExportPathAsync(string name)
        {
            if (!owner._shell.Window.StorageProvider.CanSave) return null;
            var file = await owner._shell.Window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            { Title = "导出本地审查", SuggestedFileName = name });
            return file?.TryGetLocalPath();
        }
        public async Task CopyToClipboardAsync(string text)
        {
            if (owner._shell.Window.Clipboard is null) throw new InvalidOperationException("剪贴板不可用");
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(owner._shell.Window.Clipboard, text);
        }
    }

    private async Task ShowReviewLocationAsync(string path, int line)
    {
        try
        {
            var content = await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > GitDiffSnapshot.MaximumFileBytes) throw new IOException("文件过大，请使用外部编辑器");
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                return System.Text.Encoding.UTF8.GetString(bytes);
            });
            var text = new TextBox { Text = content, IsReadOnly = true, AcceptsReturn = true,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                [!TextBox.FontFamilyProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppMonoFont") };
            var start = 0;
            for (var i = 1; i < line; i++) { var next = content.IndexOf('\n', start); if (next < 0) break; start = next + 1; }
            var end = content.IndexOf('\n', start);
            text.CaretIndex = start;
            text.SelectionStart = start;
            text.SelectionEnd = end < 0 ? content.Length : end;
            var viewer = new Window { Title = Path.GetFileName(path) + ":" + line + " · 只读定位", Width = 850, Height = 650,
                Content = text };
            viewer.Opened += (_, _) => text.Focus();
            viewer.Show(_shell.Window);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { await _shell.ShowTextAsync("无法打开文件", error.Message); }
    }
}
