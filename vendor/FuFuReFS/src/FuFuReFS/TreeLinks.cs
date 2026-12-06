namespace FuFuReFS;

public static partial class ReFS
{
    public static void RebaseLinksAfterMove(string directory, string previousRoot, CancellationToken cancellationToken = default)
    {
        var root = Full(directory); var previous = Full(previousRoot);
        cancellationToken.ThrowIfCancellationRequested(); NoLinks(root);
        var pending = new Stack<DirectoryInfo>(); pending.Push(new(root));
        while (pending.TryPop(out var dir))
        {
            var changes = new List<(FileSystemInfo Entry, string Target)>();
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var target = entry.LinkTarget ?? throw new NotSupportedException("Unknown reparse point: " + entry.FullName);
                    if (Path.IsPathFullyQualified(target) && Within(target, previous))
                        changes.Add((entry, Path.GetFullPath(Path.GetRelativePath(previous, target), root)));
                }
                else if (entry is DirectoryInfo child) pending.Push(child);
            }
            foreach (var (entry, target) in changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool isDir = entry is DirectoryInfo, junction = IsJunction(entry);
                var backup = Path.Combine(dir.FullName, ".fufurefs-" + Guid.NewGuid().ToString("N"));
                void Move(string from, string to) { if (isDir) Directory.Move(from, to); else File.Move(from, to); }
                Move(entry.FullName, backup);
                try { CreateLink(entry.FullName, target, isDir, junction); }
                catch { Move(backup, entry.FullName); throw; }
                if (isDir) Directory.Delete(backup); else File.Delete(backup);
            }
        }
    }

    private static void CopyLink(FileSystemInfo entry, string dest, LinkMapping map)
    {
        string target = entry.LinkTarget ?? throw new NotSupportedException("Unknown reparse point: " + entry.FullName);
        var absolute = Path.GetFullPath(target, Path.GetDirectoryName(entry.FullName)!);
        if (!Within(absolute, map.SourceRoot)) target = absolute;
        else if (Path.IsPathFullyQualified(target)) target = Path.GetFullPath(Path.GetRelativePath(map.SourceRoot, absolute), map.DestinationRoot);
        CreateLink(dest, target, entry is DirectoryInfo, IsJunction(entry));
    }

    private static bool IsJunction(FileSystemInfo entry) => !OperatingSystem.IsWindows() ? false : Native.LinkTag(entry.FullName) switch
    {
        Native.Symlink => false,
        Native.MountPoint when entry is DirectoryInfo => true,
        _ => throw new NotSupportedException("Unsupported reparse tag: " + entry.FullName)
    };

    private static void CreateLink(string dest, string target, bool directory, bool junction)
    {
        if (junction) Native.Junction(dest, target);
        else if (directory) Directory.CreateSymbolicLink(dest, target);
        else File.CreateSymbolicLink(dest, target);
    }

    private static void DeleteTree(DirectoryInfo dir)
    {
        if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            foreach (var e in dir.EnumerateFileSystemInfos())
                if (e is DirectoryInfo child) DeleteTree(child); else e.Delete();
        dir.Delete();
    }

    private static string Full(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool Within(string path, string root) => Path.GetRelativePath(root, path) is var rel &&
        !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static void NoLinks(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Root paths must not pass through links: " + p);
    }
}
