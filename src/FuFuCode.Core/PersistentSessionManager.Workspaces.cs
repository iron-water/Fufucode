using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

public sealed partial class PersistentSessionManager
{
    private void MigrateChatViews()
    {
        var old = Path.Combine(_layout.Root, "workspace-views"); if (!Directory.Exists(old)) return;
        var projects = _metadata.ListProjects().Where(p => AppDataLayout.IsUnderDirectory(p.Path, old)).ToDictionary(p => p.Id);
        var service = new WorkspaceService(_layout.Root);
        foreach (var project in projects.Values)
        {
            var current = project; var seen = new HashSet<string>();
            while (AppDataLayout.IsUnderDirectory(current.Path, old))
            {
                if (!seen.Add(current.Id)) throw new InvalidDataException("Chat 分叉来源循环。");
                var parent = _metadata.ListSessions(current.Id).Where(s => s.ParentSessionId is not null).Select(s => _metadata.TryGetSession(s.ParentSessionId!)).FirstOrDefault(s => s is not null)
                    ?? throw new InvalidDataException("无法确认旧 Chat 视图来源，原文件未删除：" + current.Path);
                current = _metadata.GetProject(parent.ProjectId);
            }
            var source = SourceProject(current.Path);
            var sessions = _metadata.ListSessions(project.Id);
            var leases = new Stack<SessionLease>();
            try
            {
                foreach (var session in sessions.Where(s => s.ProjectId == project.Id).OrderBy(s => s.Id)) leases.Push(SessionLease.Acquire(Path.Combine(_layout.ProjectSessionsDirectory(project.Id), "fumo"), session.Id));
                service.MigrateChatAsync(project.Path, project.Id, source.Id, source.Path, path => { SessionAdoption.WriteMarker(_layout, project.Id, path, required: true); _metadata.BindChatView(project.Id, path, source.Id); }, default).GetAwaiter().GetResult();
            }
            finally { while (leases.TryPop(out var lease)) lease.Dispose(); }
        }
        foreach (var file in Directory.EnumerateFiles(old, "*.migration.json"))
        {
            var path = System.Text.Json.JsonSerializer.Deserialize<string>(File.ReadAllBytes(file))!;
            if (!Directory.Exists(path) || _metadata.TryGetProject(path) is not { } project || service.Lookup(path)?.Identity is not { ProjectId: { } sid } id) continue;
            service.MigrateChatAsync(file[..^".migration.json".Length], project.Id, sid, id.ProjectPath, _ => { }, default).GetAwaiter().GetResult();
        }
        WorkspaceService.FinishLegacyChatMigration(_layout.Root);
    }
}
