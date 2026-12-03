using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Fufucode.Core.Backend;

internal static class WorkspaceFiles
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string Key(string path) => OperatingSystem.IsWindows() ? Full(path).ToUpperInvariant() : Full(path);
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Id() => Guid.NewGuid().ToString("N")[..10];
    internal static bool ShortId(string name) => name.Length == 10 && name.All(char.IsAsciiHexDigit);
    internal static bool Within(string child, string parent) => Path.GetRelativePath(parent, child) is var r &&
        !Path.IsPathRooted(r) && r != ".." && !r.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    internal static void NoLinks(string path)
    {
        for (var p = new DirectoryInfo(Full(path)); p is not null; p = p.Parent)
            if (p.LinkTarget is not null || (p.Exists || File.Exists(p.FullName)) && File.GetAttributes(p.FullName).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("托管路径不能经过链接：" + p.FullName);
    }
    internal static void Direct(string path, string parent)
    {
        if (!Comparer.Equals(Path.GetDirectoryName(Full(path)), Full(parent)) || !ShortId(Path.GetFileName(path)))
            throw new IOException("拒绝处理非托管目录：" + path);
        NoLinks(path);
    }
    internal static T Read<T>(string path) { NoLinks(path); return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException(path); }
    internal static void Save<T>(string path, T value)
    {
        var tmp = path + "." + Id() + ".tmp";
        try { File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value, Json)); File.Move(tmp, path, true); }
        finally { File.Delete(tmp); }
    }
    internal static async Task<FileStream> LockAsync(string path, CancellationToken ct)
    {
        NoLinks(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        while (true)
        {
            ct.ThrowIfCancellationRequested(); try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when ((e.HResult & 65535) is 11 or 32 or 33) { await Task.Delay(25, ct); }
        }
    }
    // Do not follow or chmod link targets (including external junctions) during reclamation.
    internal static void DeleteTree(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists && dir.LinkTarget is null) return;
        if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            foreach (var e in dir.EnumerateFileSystemInfos())
                if (e is DirectoryInfo) DeleteTree(e.FullName); else { if (!e.Attributes.HasFlag(FileAttributes.ReparsePoint) && e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes &= ~FileAttributes.ReadOnly; e.Delete(); }
        dir.Delete();
    }

    // finalRoot differs from target when atomically publishing a staged tree. Relative links stay relative.
    internal static bool Clone(string source, string target, string sourceRoot, string finalRoot, uint cluster, int smallFileBytes, CancellationToken ct)
    {
        int saturated = 0;
        void Copy(FileSystemInfo e, string dest)
        {
            ct.ThrowIfCancellationRequested();
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                var link = e.LinkTarget ?? throw new IOException("不支持的重解析点：" + e.FullName);
                var absoluteTarget = Path.GetFullPath(link, Path.GetDirectoryName(e.FullName)!);
                if (Within(absoluteTarget, sourceRoot)) { if (Path.IsPathFullyQualified(link)) link = Path.GetFullPath(Path.GetRelativePath(sourceRoot, absoluteTarget), finalRoot); }
                else link = absoluteTarget;
                if (e is DirectoryInfo && OperatingSystem.IsWindows() && IsJunction(e.FullName)) Junction(dest, link);
                else try { if (e is DirectoryInfo) Directory.CreateSymbolicLink(dest, link); else File.CreateSymbolicLink(dest, link); }
                    catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 65535) == 1314) { throw new IOException("无法重建符号链接，请启用 Windows 开发者模式或授予创建符号链接权限：" + e.FullName, ex); }
            }
            else if (e is DirectoryInfo d) { Directory.CreateDirectory(dest); foreach (var child in d.EnumerateFileSystemInfos()) Copy(child, Path.Combine(dest, child.Name)); }
            else
            {
                bool physical = cluster == 0 || ((FileInfo)e).Length < Math.Max(cluster, smallFileBytes);
                if (!physical) try { DevDriveBlocks.Copy(e.FullName, dest, cluster, ct); }
                    catch (Win32Exception ex) when (ex.NativeErrorCode == 347) { File.Delete(dest); Interlocked.Exchange(ref saturated, 1); physical = true; }
                if (physical) { using var input = File.OpenRead(e.FullName); using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None); input.CopyTo(output); }
                File.SetLastWriteTimeUtc(dest, e.LastWriteTimeUtc);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dest, File.GetUnixFileMode(e.FullName));
            }
        }
        var root = new DirectoryInfo(source);
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint)) Copy(root, target);
        else
        {
            Directory.CreateDirectory(target);
            // A monorepo often has only one expensive top-level directory (src or node_modules).
            // Fan through its first real subdirectories too; one bounded worker pool, no nested Parallel.For.
            IEnumerable<(FileSystemInfo Entry, string Dest)> Shards()
            { foreach (var e in root.EnumerateFileSystemInfos()) { var dest = Path.Combine(target, e.Name); if (e is DirectoryInfo d && !e.Attributes.HasFlag(FileAttributes.ReparsePoint)) { Directory.CreateDirectory(dest); foreach (var child in d.EnumerateFileSystemInfos()) yield return (child, Path.Combine(dest, child.Name)); } else yield return (e, dest); } }
            Parallel.ForEach(Shards(), new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8)
            }, job => Copy(job.Entry, job.Dest));
        }
        return saturated != 0;
    }
    internal static void Repoint(FileSystemInfo e, string newTarget)
    { bool junction = OperatingSystem.IsWindows() && e is DirectoryInfo && IsJunction(e.FullName); e.Delete(); if (junction) Junction(e.FullName, newTarget); else if (e is DirectoryInfo) Directory.CreateSymbolicLink(e.FullName, newTarget); else File.CreateSymbolicLink(e.FullName, newTarget); }
    private static bool IsJunction(string path)
    {
        using var handle = OpenLink(path, 0);
        var buffer = new byte[16 * 1024]; Io(handle, 0x900a8, null, buffer); return BitConverter.ToUInt32(buffer) == 0xa0000003;
    }
    private static void Junction(string path, string target)
    {
        var absolute = Full(target); var substitute = Encoding.Unicode.GetBytes(absolute.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + absolute[2..] : @"\??\" + absolute);
        var display = Encoding.Unicode.GetBytes(absolute); var data = new byte[20 + substitute.Length + display.Length];
        BitConverter.GetBytes(0xa0000003u).CopyTo(data, 0);
        void Set(int i, int n) => BitConverter.GetBytes(checked((ushort)n)).CopyTo(data, i);
        Set(4, data.Length - 8); Set(10, substitute.Length); Set(12, substitute.Length + 2); Set(14, display.Length);
        substitute.CopyTo(data, 16); display.CopyTo(data, 18 + substitute.Length);
        Directory.CreateDirectory(path); using var h = OpenLink(path, 0x40000000); Io(h, 0x900a4, data, null);
    }
    private static SafeFileHandle OpenLink(string path, uint access) => CreateFileW(path, access, 7, 0, 3, 0x02200000, 0);
    private static void Io(SafeFileHandle h, uint code, byte[]? input, byte[]? output) { if (!DeviceIoControl(h, code, input, input?.Length ?? 0, output, output?.Length ?? 0, out _, 0)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? input, int len, [Out] byte[]? output, int cap, out int written, nint overlapped);
}
