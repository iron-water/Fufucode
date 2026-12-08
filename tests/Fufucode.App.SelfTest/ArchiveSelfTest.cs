using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Features.Archive;
using Fufucode.App.Infrastructure;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.App.Views;
using Fufucode.Core;

namespace Fufucode.App.SelfTest;

/// <summary>归档项目/会话的存储与恢复语义（不启动界面与后端进程）。</summary>
internal static class ArchiveSelfTest
{
    public static async Task RunAsync(Action<string> pass, Action<string> fail)
    {
        void Check(bool value, string name) { if (value) pass("Archive: " + name); else fail("Archive: " + name); }
        var root = Path.Combine(Path.GetTempPath(), "fufucode-archive", Guid.NewGuid().ToString("N"));
        var firstPath = Path.Combine(root, "first");
        var secondPath = Path.Combine(root, "second");
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        try
        {
            var store = new DesktopMetadataStore(new AppDataLayout(Path.Combine(root, "data")));
            var first = store.GetOrCreateProject(firstPath);
            var second = store.GetOrCreateProject(secondPath);
            var a1 = store.CreateSession(first, "A1");
            var a2 = store.CreateSession(first, "A2");
            var b1 = store.CreateSession(second, "B1");

            Check(!SessionArchive.IsArchived(store, a1) && !ProjectArchive.IsArchived(store, second.Id),
                "new projects and sessions start visible");

            SessionPresentation.Save(store, a1.Id, new SessionPresentation(Archived: true));
            Check(SessionArchive.IsArchived(store, a1) && !SessionArchive.IsArchived(store, a2),
                "archiving one session leaves its siblings visible");

            ProjectArchive.SetArchived(store, second.Id, true);
            Check(ProjectArchive.IsArchived(store, second.Id) && SessionArchive.IsArchived(store, b1) &&
                ProjectArchive.IsArchivedPath(store, secondPath),
                "project archive hides its sessions and resolves by path");
            Check(!ProjectArchive.IsArchivedPath(store, Path.Combine(root, "deleted-project")),
                "missing recent project path is not archived and does not throw");

            var thirdPath = Path.Combine(root, "third");
            Directory.CreateDirectory(thirdPath);
            var ordered = ProjectOrder.Apply(store, store.ListProjects());
            Check(ordered.Count == 2, "first ordering keeps every existing project");
            var third = store.GetOrCreateProject(thirdPath);
            ordered = ProjectOrder.Apply(store, store.ListProjects());
            Check(ordered[0].Id == third.Id && ordered.Count == 3,
                "newly added project is listed first without manual sorting");
            ProjectOrder.Promote(store, first.Id);
            ordered = ProjectOrder.Apply(store, store.ListProjects());
            Check(ordered[0].Id == first.Id, "promoted project stays first");

            SessionRecord? openedSession = null;
            string? openedProject = null;
            var model = new ArchiveViewModel(store,
                record => { openedSession = record; return Task.CompletedTask; },
                path => { openedProject = path; return Task.CompletedTask; });

            var projects = model.LoadProjects();
            var sessions = model.LoadSessions();
            Check(projects.Count == 1 && projects[0].Id == second.Id && projects[0].SessionCount == 1,
                "archive page lists the archived project with its session count");
            Check(sessions.Count == 1 && sessions[0].Id == a1.Id && sessions[0].ProjectArchived == false,
                "archive page lists explicitly archived sessions only");

            model.RestoreSession(sessions[0]);
            Check(!SessionArchive.IsArchived(store, a1) && model.LoadSessions().Count == 0,
                "restoring a session returns it to the visible list");

            model.OpenProjectAsync(projects[0]).GetAwaiter().GetResult();
            Check(!ProjectArchive.IsArchived(store, second.Id) && openedProject == secondPath &&
                SessionArchive.IsArchived(store, store.GetSession(b1.Id)) == false,
                "opening an archived project restores it before switching folders");

            ProjectArchive.SetArchived(store, second.Id, true);
            SessionPresentation.Save(store, b1.Id, new SessionPresentation(Archived: true));
            var both = model.LoadSessions().Single(entry => entry.Id == b1.Id);
            model.RestoreSession(both);
            Check(!ProjectArchive.IsArchived(store, second.Id) && !SessionArchive.IsArchived(store, b1),
                "restoring a session inside an archived project restores the project too");

            SessionPresentation.Save(store, a2.Id, new SessionPresentation(Archived: true));
            var archivedA2 = model.LoadSessions().Single(entry => entry.Id == a2.Id);
            model.OpenSessionAsync(archivedA2).GetAwaiter().GetResult();
            Check(openedSession?.Id == a2.Id && !SessionArchive.IsArchived(store, a2),
                "opening an archived session restores it and activates that session id");

            var page = new ArchivePage(model);
            page.Refresh();
            Check(page.Content is Avalonia.Controls.StackPanel { Children.Count: >= 2 },
                "archive page renders project and session sections without a host window");

            var dialogInput = new Avalonia.Controls.TextBox();
            _ = AppDialog.Field("名称", dialogInput);
            Check(dialogInput.Classes.Contains("dialogInput"),
                "dialog fields use the shared non-black input style");
            var footerButton = new Avalonia.Controls.Button { Content = "保存" };
            var footer = AppDialog.Footer(footerButton);
            Check(footer.Child is Avalonia.Controls.StackPanel
                {
                    HorizontalAlignment: Avalonia.Layout.HorizontalAlignment.Right,
                    VerticalAlignment: Avalonia.Layout.VerticalAlignment.Center,
                } && footerButton.HorizontalContentAlignment == Avalonia.Layout.HorizontalAlignment.Center &&
                footerButton.VerticalContentAlignment == Avalonia.Layout.VerticalAlignment.Center,
                "dialog button text is centered inside the button");

            // 设置页接线：归档分类可见；默认后端选择位于后端二级页且列出全部六类后端。
            var settings = new SettingsPageViewModel();
            settings.AttachNavPreference(Path.Combine(root, "nav"));
            Check(!settings.FilteredCategories.Any(category => category.Id == "archived") &&
                settings.FilteredCategories.Any(category => category.Id == "storage"),
                "archive lives under storage instead of being a top-level category");
            settings.SelectCategory("storage");
            Check(settings.ShowStorage && !settings.ShowArchive,
                "storage root shows its hub before entering the archive subpage");
            settings.ArchiveContent = page;
            settings.OpenArchivePage();
            Check(settings.ShowArchive && !settings.ShowStorage && !settings.ShowArchiveEmpty &&
                settings.CategoryTitle == "储存" && settings.PageTitle == "已归档" &&
                settings.Breadcrumb == "储存 › 已归档",
                "storage archive subpage renders with breadcrumb 储存 › 已归档");
            // 空会话不成立：没有名字、没有用户消息、没有历史文件的会话不进列表。
            var blank = store.CreateSession(first, null, BackendId.NativeCSharp);
            Check(!SessionPresence.IsEstablished(store, blank) && !SessionPresence.HasUserMessage(store, blank),
                "an untouched new session is not established and stays hidden");
            SessionPresence.MarkEstablished(store, blank.Id);
            Check(SessionPresence.IsEstablished(store, store.GetSession(blank.Id)) &&
                SessionPresence.HasUserMessage(store, store.GetSession(blank.Id)),
                "marking established (first message sent) makes the session appear");
            // 有名字的会话视为已成立，避免用户重命名后被隐藏。
            var named = store.CreateSession(first, "已命名", BackendId.NativeCSharp);
            Check(SessionPresence.IsEstablished(store, named), "a named session counts as established");

            // 独立工作区识别：路径匹配与子目录都算，普通项目不算。
            var scratchLayout = new AppDataLayout(Path.Combine(root, "scratch-data"));
            scratchLayout.EnsureCreated();
            var scratchPath = ScratchWorkspace.Ensure(scratchLayout);
            Check(ScratchWorkspace.Matches(scratchLayout, scratchPath) &&
                ScratchWorkspace.Contains(scratchLayout, Path.Combine(scratchPath, "sub", "x")) &&
                !ScratchWorkspace.Contains(scratchLayout, firstPath),
                "scratch workspace is recognized by path but normal projects are not");

            // 会话命名规则：没有名字显示「新会话」；机械命名截取首条 prompt；子代理结果需要清洗。
            var unnamed = new SessionRecord("abcdef1234567890", "p", null, null, false, DateTimeOffset.UtcNow);
            Check(SessionTitles.Display(unnamed) == SessionTitles.NewSession &&
                SessionTitles.Mechanical("  帮我  修复   终端转义输出问题  ") == "帮我 修复 终端转义输出问题" &&
                SessionTitles.Mechanical(new string('长', 40)).EndsWith('…') &&
                SessionTitles.SanitizeGenerated("「修复终端转义输出」\n解释") == "修复终端转义输出" &&
                SessionTitles.SanitizeGenerated("12345") is null,
                "session titles: new sessions show 新会话 and auto titles are shortened/cleaned");

            settings.SelectCategory("marketplace");
            settings.OpenPage("marketplace.backend");
            Check(settings.ShowBackendCard && settings.BackendEngineChoices.Count == 6 &&
                settings.BackendEngineChoices.Any(choice => choice.StartsWith("Pi", StringComparison.Ordinal)),
                "default backend selector lives on the backend secondary page and lists all six engines");
            _ = new SettingsPage { DataContext = settings };

            // 启动恢复必须跳过已归档会话，避免项目内老会话全部归档后仍被自动重新打开。
            var openLayout = new AppDataLayout(Path.Combine(root, "open-archived-data"));
            var openManager = new PersistentSessionManager(string.Empty, string.Empty, openLayout);
            openManager.SetProjectTrustDecision(firstPath, ProjectTrustDecision.DoNotTrust);
            var openProject = openManager.Metadata.GetOrCreateProject(firstPath);
            var oldSession = openManager.Metadata.CreateSession(openProject, "Old archived", BackendId.NativeCSharp);
            SessionPresentation.Save(openManager.Metadata, oldSession.Id, new SessionPresentation(Archived: true));
            await using var openedHost = await RealSessionHost.OpenAsync(
                new AppOptions(AppSessionMode.Real, firstPath, null, null, null,
                    AppDataRootOverride: openLayout.Root, Backend: BackendId.NativeCSharp),
                CancellationToken.None, openLayout);
            Check(openedHost.Current.Session.Id != oldSession.Id &&
                !SessionArchive.IsArchived(openManager.Metadata, openedHost.Current.Session),
                "RealSessionHost.OpenAsync skips archived sessions and starts a fresh session");
        }
        catch (Exception error)
        {
            fail("Archive: unexpected exception: " + error);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
