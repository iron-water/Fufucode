using System.Collections.Concurrent;

namespace Fufucode.Core.Backend;

public sealed partial class WorkspacePool
{
    private const string Retirement = "fumo-retiring";
    private readonly ConcurrentDictionary<string, byte> pendingShadows = new(WorkspaceFiles.Comparer);
    private string ShadowTrash => Path.Combine(DataRoot, "workspace-history-trash");
    private string ShadowRoot => Path.Combine(DataRoot, "workspace-history");
    private static bool IsShadowKey(string s) => s.Length == 64 && s.All(char.IsAsciiHexDigit);
    private static bool SharingDenied(Exception e) => OperatingSystem.IsWindows() &&
        e is IOException or UnauthorizedAccessException && (e.HResult & 0xffff) is 5 or 32 or 33;

    internal void RetireShadow(string path)
    {
        string key = Path.GetFileName(path);
        if (!IsShadowKey(key) || !WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(path), ShadowRoot)) throw new IOException("非托管影子仓库");
        WorkspaceFiles.NoLinks(path); WorkspaceFiles.NoLinks(ShadowTrash); Directory.CreateDirectory(ShadowTrash);
        var intent = Path.Combine(ShadowTrash, key + ".pending");
        if (File.Exists(intent))
        {
            var existing = WorkspaceFiles.Read<string>(intent);
            if (!WorkspaceFiles.ShortId(existing) || WorkspaceFiles.Read<string>(Path.Combine(path, Retirement)) != existing)
                throw new InvalidDataException("影子仓库回收凭证不匹配。");
            QueueShadow(key);
            return;
        }
        string id = WorkspaceFiles.Id(), tomb = Path.Combine(ShadowTrash, id);
        try { Directory.Move(path, tomb); }
        catch (Exception e) when (SharingDenied(e))
        {
            // The task is already delivered and its view is gone. Don't hold the global pool lock
            // waiting for an index reader. The two matching tokens identify exactly this incarnation.
            WorkspaceFiles.Save(Path.Combine(path, Retirement), id);
            WorkspaceFiles.Save(intent, id);
            QueueShadow(key);
            return;
        }
        ScheduleDelete(tomb, ShadowTrash);
    }

    private void SweepShadowTrash()
    {
        if (!Directory.Exists(ShadowTrash)) return;
        WorkspaceFiles.NoLinks(ShadowTrash);
        foreach (var d in Directory.EnumerateDirectories(ShadowTrash).Where(d => WorkspaceFiles.ShortId(Path.GetFileName(d)))) ScheduleDelete(d, ShadowTrash);
        foreach (var f in Directory.EnumerateFiles(ShadowTrash, "*.pending"))
            if (Path.GetFileNameWithoutExtension(f) is var key && IsShadowKey(key)) QueueShadow(key);
    }

    private void QueueShadow(string key)
    {
        if (!pendingShadows.TryAdd(key, 0)) return;
        _ = Task.Run(async () =>
        {
            var intent = Path.Combine(ShadowTrash, key + ".pending");
            var source = Path.Combine(ShadowRoot, key);
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        // Multiple App/FUI processes may recover the same intent. No global workspace
                        // lock here: fork, checkpoint and delivery don't depend on when this reader exits.
                        using var lease = await WorkspaceFiles.LockAsync(Path.Combine(ShadowTrash, "retire.lock"), default);
                        if (!File.Exists(intent)) return;
                        string id = WorkspaceFiles.Read<string>(intent);
                        if (!WorkspaceFiles.ShortId(id)) throw new InvalidDataException("无效的影子仓库回收凭证。");
                        var tomb = Path.Combine(ShadowTrash, id);
                        WorkspaceFiles.NoLinks(source);
                        if (Directory.Exists(source))
                        {
                            if (WorkspaceFiles.Read<string>(Path.Combine(source, Retirement)) != id) throw new InvalidDataException("影子仓库回收凭证不匹配。");
                            Directory.Move(source, tomb);
                        }
                        if (Directory.Exists(tomb)) ScheduleDelete(tomb, ShadowTrash);
                        File.Delete(intent);
                        return;
                    }
                    catch (Exception e) when (attempt < 10 && SharingDenied(e))
                    { await Task.Delay(Math.Min(25 << attempt, 5000)).ConfigureAwait(false); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { System.Diagnostics.Trace.TraceWarning("影子仓库回收保留至下次启动：" + e.Message); }
            finally { pendingShadows.TryRemove(key, out _); }
        });
    }
}
