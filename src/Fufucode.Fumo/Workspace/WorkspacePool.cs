using System.Collections.Concurrent;

namespace Fufucode.Core.Backend;

public sealed record WorkspaceOptions(string? Root = null, long? BudgetBytes = null, int WarmCount = 0, int RotationLimit = 4000,
    int SmallFileBytes = 0, bool DeclinedDevDrive = false);

public sealed class WorkspacePool
{
    public string Root { get; }
    public string DataRoot { get; }
    public WorkspaceOptions Options { get; }
    public DevDriveSupport Support { get; }
    private readonly Lazy<string?> symbolicLinkIssue;
    public string? SymbolicLinkIssue => symbolicLinkIssue.Value;
    public string Status => Support.Supported ? "Dev Drive 已启用" : "退回 git worktree：" + Support.Reason;
    public long BudgetBytes => Options.BudgetBytes ?? Math.Min(new DriveInfo(Path.GetPathRoot(Root)!).TotalSize / 2, 25L << 30);
    public string Bases => Path.Combine(Root, "b"); public string Dependencies => Path.Combine(Root, "d");
    public string Views => Path.Combine(Root, "v"); public string Trash => Path.Combine(Root, "t");
    internal string Staging => Path.Combine(Root, "s"); internal string Warm => Path.Combine(Root, "w");
    private static readonly ConcurrentDictionary<string, Lazy<WorkspacePool>> Pools = new(WorkspaceFiles.Comparer);
    private const string Settings = "workspace-root.json";
    private int swept;
    public static WorkspacePool For(string data) => Pools.GetOrAdd(WorkspaceFiles.Full(data), d => new(() => new(d))).Value;
    private WorkspacePool(string data)
    {
        DataRoot = data; var f = Path.Combine(data, Settings);
        Options = File.Exists(f) ? WorkspaceFiles.Read<WorkspaceOptions>(f) : new();
        ValidateOptions(Options);
        var key = WorkspaceFiles.Hash(WorkspaceFiles.Key(data))[..10];
        if (Options.Root is { } explicitRoot)
        {
            Root = WorkspaceFiles.Full(explicitRoot); Support = DevDriveBlocks.Probe(Root);
            if (Support.Supported) ValidateRoot(Root, data, Support); else Root = Fallback(key);
        }
        else
        {
            var drives = OperatingSystem.IsWindows() ? DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady) : [];
            var dev = drives.Select(d => (d, caps: DevDriveBlocks.Probe(d.RootDirectory.FullName))).FirstOrDefault(p => p.caps.Supported);
            Root = dev.d is null ? Fallback(key) : Path.Combine(dev.d.RootDirectory.FullName, "Fumo", key); Support = dev.caps ?? DevDriveBlocks.Probe(Path.GetDirectoryName(Path.GetDirectoryName(Root)!)!);
        }
        symbolicLinkIssue = new Lazy<string?>(() => ProbeLinks());
        WorkspaceFiles.NoLinks(Root);
    }
    private static string Fallback(string key) => Path.Combine(OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments) : Path.GetTempPath(), "Fumo", key);
    public static void Configure(string data, WorkspaceOptions options)
    {
        data = WorkspaceFiles.Full(data);
        ValidateOptions(options);
        if (options.Root is { } root)
        {
            root = WorkspaceFiles.Full(root); ValidateRoot(root, data, DevDriveBlocks.Probe(root));
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() && (!File.Exists(Path.Combine(root, "store.json")) || !WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Read<string>(Path.Combine(root, "store.json")), data))) throw new IOException("工作区根必须为空或已归本数据根所有。");
            options = options with { Root = root };
        }
        var current = For(data);
        if (options.Root is not null && !WorkspaceFiles.Comparer.Equals(current.Root, options.Root) && Directory.Exists(current.Bases) && Directory.EnumerateDirectories(current.Bases).Any() && (!Directory.Exists(current.Views) || !Directory.EnumerateFileSystemEntries(current.Views).Any()))
            current.ReleaseUnusedCacheAsync().GetAwaiter().GetResult();
        if (options.Root != current.Options.Root && !WorkspaceFiles.Comparer.Equals(current.Root, options.Root) && Directory.Exists(current.Views) && Directory.EnumerateFileSystemEntries(current.Views).Any()) throw new IOException("请先释放已有视图再切换根目录。");
        Directory.CreateDirectory(data); WorkspaceFiles.Save(Path.Combine(data, Settings), options); Pools.TryRemove(data, out _);
    }
    private static void ValidateOptions(WorkspaceOptions options)
    { if (options.WarmCount is < 0 or > 2 || options.RotationLimit <= 0 || options.SmallFileBytes < 0 || options.BudgetBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(options)); }
    private async Task ReleaseUnusedCacheAsync()
    {
        using var lease = await Enter(default);
        if (Directory.EnumerateFileSystemEntries(Views).Any()) throw new IOException("已有视图使用工作区根。");
        foreach (var entry in WorkspaceCache.Bases(this).ToArray())
        {
            Retire(Path.Combine(Bases, entry.Key[..10]), Bases);
            await WorkspaceCache.UnpinIfUnused(this,entry.Git,entry.Repository,entry.Commit);
        }
        foreach (var item in Directory.EnumerateDirectories(Dependencies).Where(p=>WorkspaceFiles.ShortId(Path.GetFileName(p)))) Retire(item,Dependencies);
        foreach (var warm in Directory.EnumerateDirectories(Warm).Where(p=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(p),"^[a-f0-9]{10}-[a-f0-9]{10}$")))
        {var stage=Path.Combine(Staging,WorkspaceFiles.Id());WorkspaceFiles.NoLinks(warm);Directory.Move(warm,stage);Retire(stage,Staging);}
    }
    private static void ValidateRoot(string root, string data, DevDriveSupport caps)
    {
        if (!caps.Supported) throw new ArgumentException(caps.Reason);
        if (WorkspaceFiles.Comparer.Equals(root, Path.GetPathRoot(root)) || new[] { data, Path.GetTempPath(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) }.Any(p => WorkspaceFiles.Within(root, p)) || WorkspaceFiles.Within(data, root)) throw new ArgumentException("工作区根不能是盘根、用户目录、TEMP 或与数据根重叠。");
        WorkspaceFiles.NoLinks(root);
    }
    internal async Task<FileStream> Enter(CancellationToken ct)
    {
        WorkspaceFiles.NoLinks(Root); Directory.CreateDirectory(Root);
        var lease = await WorkspaceFiles.LockAsync(Path.Combine(Root, "workspace.lock"), ct);
        try
        {
            var owner = Path.Combine(Root, "store.json"); if (!File.Exists(owner)) { if (Directory.EnumerateFileSystemEntries(Root).Any(f => Path.GetFileName(f) != "workspace.lock")) throw new IOException("不能接管非空目录作为工作区根。"); WorkspaceFiles.Save(owner, DataRoot); }
            if (!WorkspaceFiles.Comparer.Equals(WorkspaceFiles.Read<string>(owner), DataRoot)) throw new IOException("工作区根已绑定其他数据根。");
            foreach (var path in new[] { Bases, Dependencies, Views, Trash, Staging, Warm }) { WorkspaceFiles.NoLinks(path); Directory.CreateDirectory(path); }
            if (Interlocked.Exchange(ref swept, 1) == 0) { _ = SymbolicLinkIssue; SweepTrash(); var dir = Path.Combine(DataRoot, "workspace-history-trash"); if (Directory.Exists(dir)) { WorkspaceFiles.NoLinks(dir); foreach (var d in Directory.EnumerateDirectories(dir).Where(x => WorkspaceFiles.ShortId(Path.GetFileName(x)))) ScheduleDelete(d, dir); } }
            // Only the pool lease holder can have an active staging directory.
            foreach (var path in Directory.EnumerateDirectories(Staging).Where(p => WorkspaceFiles.ShortId(Path.GetFileName(p))))
            {
                var journal = Path.Combine(path, "rotate.json"); if (File.Exists(journal)) { var id = WorkspaceFiles.Read<string>(journal); if (!WorkspaceFiles.ShortId(id)) throw new InvalidDataException(journal); var tree = Path.Combine(Bases, id, "tree"); WorkspaceFiles.NoLinks(tree); if (!Directory.Exists(tree) && Directory.Exists(Path.Combine(path, "old"))) Directory.Move(Path.Combine(path, "old"), tree); }
                var pending = Path.Combine(path, "pin.json"); if (File.Exists(pending)) { var pin = WorkspaceFiles.Read<PendingPin>(pending); await WorkspaceCache.UnpinIfUnused(this, pin.Git, pin.Repository, WorkspaceGit.Oid(pin.Commit)); }
                Retire(path, Staging);
            }
            foreach (var item in Directory.EnumerateDirectories(Dependencies).Where(p => WorkspaceFiles.ShortId(Path.GetFileName(p)) && !File.Exists(Path.Combine(p, "entry.json")))) Retire(item, Dependencies);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    internal string Stage() => Directory.CreateDirectory(Path.Combine(Staging, WorkspaceFiles.Id())).FullName;
    private string? ProbeLinks()
    {
        if (!OperatingSystem.IsWindows() || !Support.Supported) return null;
        var dir = Path.Combine(Path.GetTempPath(), "fumo-symlink-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try { File.CreateSymbolicLink(Path.Combine(dir, "link"), "target"); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "创建符号链接需要 Windows 开发者模式或相应权限。"; }
        finally { WorkspaceFiles.DeleteTree(dir); }
    }
    internal void Retire(string path, string parent)
    {
        WorkspaceFiles.Direct(path, parent); if (!Directory.Exists(path)) return;
        var tomb = Path.Combine(Trash, WorkspaceFiles.Id()); Directory.Move(path, tomb); ScheduleDelete(tomb);
    }
    internal void RetireShadow(string path)
    {
        var parent = Path.Combine(DataRoot, "workspace-history"); if (!WorkspaceFiles.Comparer.Equals(Path.GetDirectoryName(path), parent) || Path.GetFileName(path).Length != 64 || !Path.GetFileName(path).All(char.IsAsciiHexDigit)) throw new IOException("非托管影子仓库");
        WorkspaceFiles.NoLinks(path); var trash = Path.Combine(DataRoot, "workspace-history-trash"); WorkspaceFiles.NoLinks(trash); Directory.CreateDirectory(trash);
        var tomb = Path.Combine(trash, WorkspaceFiles.Id()); Directory.Move(path, tomb); ScheduleDelete(tomb, trash);
    }
    private void ScheduleDelete(string path, string? parent = null) => _ = Task.Run(() => { try { WorkspaceFiles.Direct(path, parent ?? Trash); WorkspaceFiles.DeleteTree(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("工作区回收延后：" + e.Message); } });
    private void SweepTrash() { WorkspaceFiles.NoLinks(Trash); foreach (var path in Directory.EnumerateDirectories(Trash).Where(p => WorkspaceFiles.ShortId(Path.GetFileName(p)))) ScheduleDelete(path); }
}
