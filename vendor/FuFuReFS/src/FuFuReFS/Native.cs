using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

internal static class Native
{
    private const uint BlockRefcounting = 0x08000000, DevVolume = 0x2000;
    private const uint QueryVolumeState = 0x0009023c, DuplicateExtents = 0x00098344;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    internal const uint Symlink = 0xa000000c, MountPoint = 0xa0000003;

    internal static VolumeCapabilities Probe(string path)
    {
        if (!OperatingSystem.IsWindows()) return new(null, null, 0, false, null, "ReFS block cloning requires Windows.");
        string? fs = null, id = null;
        try
        {
            var mount = new StringBuilder(32768);
            Check(GetVolumePathNameW(LongPath(path), mount, mount.Capacity));
            var root = mount.ToString();
            var name = new StringBuilder(64);
            Check(GetVolumeInformationW(root, 0, 0, out _, out _, out var flags, name, name.Capacity));
            fs = name.ToString();
            if (!string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase)) return new(fs, null, 0, false, false, $"The volume uses {fs}, not ReFS.");
            var volume = new StringBuilder(128);
            Check(GetVolumeNameForVolumeMountPointW(root, volume, volume.Capacity));
            id = volume.ToString();
            Check(GetDiskFreeSpaceW(root, out var sectors, out var bytes, out _, out _));
            var cluster = checked(sectors * bytes);
            bool supported = (flags & BlockRefcounting) != 0 && cluster > 0;

            // Dev Drive is a separate property, not a prerequisite for ReFS on server editions.
            using var h = CreateFileW(root, 0x80, 7, 0, 3, BackupSemantics, 0);
            var query = new VolumeState { Mask = DevVolume, Version = 1 };
            bool? dev = !h.IsInvalid && Query(h, QueryVolumeState, ref query, 16, out var state, 16, out _, 0)
                ? (state.Flags & DevVolume) != 0 : null;
            return new(fs, id, cluster, supported, dev, supported ? null : "The volume does not report block refcounting.");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OverflowException or UnauthorizedAccessException)
        { return new(fs, id, 0, false, null, ex.Message); }
    }

    internal static void CloneRanges(SafeFileHandle source, SafeFileHandle destination, long aligned, CancellationToken ct)
    {
        for (long offset = 0; offset < aligned;)
        {
            ct.ThrowIfCancellationRequested();
            long count = Math.Min(1L << 30, aligned - offset);
            var range = new Duplicate { Source = source.DangerousGetHandle(), From = offset, To = offset, Length = count };
            Check(DuplicateRanges(destination, DuplicateExtents, ref range, Marshal.SizeOf<Duplicate>(), 0, 0, out _, 0));
            offset += count;
        }
        GC.KeepAlive(source);
    }

    // Unlike Directory.CreateDirectory, these calls fail if the last component already exists.
    internal static void NewDirectory(string path)
    {
        bool ok = OperatingSystem.IsWindows() ? CreateDirectoryW(LongPath(path), 0) : mkdir(path, 0x1ff) == 0;
        if (!ok) throw new IOException($"Cannot create a new directory: {path}", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static bool ParentInsideSource(string source, string destinationParent)
    {
        // Lexical checks miss aliases such as drive letters vs. volume GUIDs or short NTFS names.
        string root = FinalDirectory(source).TrimEnd('\\');
        string parent = FinalDirectory(destinationParent).TrimEnd('\\');
        return parent.Equals(root, StringComparison.OrdinalIgnoreCase) || parent.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string FinalDirectory(string path)
    {
        using var h = CreateFileW(LongPath(path), 0x80, 7, 0, 3, BackupSemantics, 0);
        Check(!h.IsInvalid);
        var text = new StringBuilder(512);
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(h, text, (uint)text.Capacity, 2); // VOLUME_NAME_NT
            Check(length != 0);
            if (length < text.Capacity) return text.ToString();
            text.EnsureCapacity(checked((int)length + 1));
        }
    }

    internal static uint LinkTag(string path)
    {
        using var handle = OpenLink(path, 0);
        var data = new byte[16 * 1024];
        Check(Reparse(handle, 0x900a8, null, 0, data, data.Length, out _, 0));
        return BitConverter.ToUInt32(data);
    }

    internal static void Junction(string path, string target)
    {
        var full = Path.GetFullPath(target);
        var raw = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + full[4..]
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + full[2..] : @"\??\" + full;
        var substitute = Encoding.Unicode.GetBytes(raw);
        var display = Encoding.Unicode.GetBytes(full);
        var data = new byte[20 + substitute.Length + display.Length];
        BitConverter.GetBytes(MountPoint).CopyTo(data, 0);
        void Set(int i, int n) => BitConverter.GetBytes(checked((ushort)n)).CopyTo(data, i);
        Set(4, data.Length - 8); Set(10, substitute.Length); Set(12, substitute.Length + 2); Set(14, display.Length);
        substitute.CopyTo(data, 16); display.CopyTo(data, 18 + substitute.Length);
        NewDirectory(path);
        try
        {
            using var h = OpenLink(path, 0x40000000);
            Check(Reparse(h, 0x900a4, data, data.Length, null, 0, out _, 0));
        }
        catch { Directory.Delete(path); throw; }
    }

    private static SafeFileHandle OpenLink(string path, uint access)
    {
        var h = CreateFileW(LongPath(path), access, 7, 0, 3, BackupSemantics | OpenReparsePoint, 0);
        if (!h.IsInvalid) return h;
        var error = Marshal.GetLastPInvokeError(); h.Dispose(); throw new Win32Exception(error);
    }
    private static string LongPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    [StructLayout(LayoutKind.Sequential)] private struct VolumeState { public uint Flags, Mask, Version, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Duplicate { public nint Source; public long From, To, Length; }
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumePathNameW(string path, StringBuilder root, int count);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeInformationW(string root, nint label, int labelSize, out uint serial, out uint max, out uint flags, StringBuilder fs, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder name, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateDirectoryW(string path, nint sa);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint size, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool Query(SafeFileHandle h, uint code, ref VolumeState input, int size, out VolumeState output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool DuplicateRanges(SafeFileHandle h, uint code, ref Duplicate input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool Reparse(SafeFileHandle h, uint code, byte[]? input, int size, [Out] byte[]? output, int capacity, out uint written, nint overlapped);
}
