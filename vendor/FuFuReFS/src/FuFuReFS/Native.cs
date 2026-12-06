using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

internal static unsafe class Native
{
    private const uint BlockRefcounting = 0x08000000, DevVolume = 0x2000;
    private const uint QueryVolumeState = 0x0009023c, DuplicateExtents = 0x00098344, SetSparseCode = 0x000900C4;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, SequentialScan = 0x08000000;
    private const uint FileReadData = 0x00000001, FileWriteData = 0x00000002, FileReadAttributes = 0x00000080, FileWriteAttributes = 0x00000100;
    private const uint Synchronize = 0x00100000, DeleteAccess = 0x00010000;
    private const uint FileShareRead = 0x00000001, FileShareAll = 0x00000007;
    private const uint CreateNew = 1, OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint DispositionDelete = 0x00000001, DispositionPosix = 0x00000002, DispositionIgnoreReadOnly = 0x00000010;
    internal const uint Symlink = 0xa000000c, MountPoint = 0xa0000003;

    private readonly record struct VolumeCacheKey(string VolumeId, uint Serial, uint Flags, string FileSystem);
    private static readonly ConcurrentDictionary<VolumeCacheKey, VolumeCapabilities> ProbeCache = new();

    internal static VolumeCapabilities Probe(string path)
    {
        if (!OperatingSystem.IsWindows()) return new(null, null, 0, false, null, "ReFS block cloning requires Windows.");
        string? fs = null, id = null;
        try
        {
            var longPath = LongPath(path);
            string root = GetVolumeMountRoot(longPath);
            char* fsBuf = stackalloc char[64];
            Check(GetVolumeInformationW(root, 0, 0, out uint serial, out _, out uint flags, fsBuf, 64));
            fs = new string(fsBuf);
            if (!string.Equals(fs, "ReFS", StringComparison.OrdinalIgnoreCase))
                return new(fs, null, 0, false, false, $"The volume uses {fs}, not ReFS.");

            char* volBuf = stackalloc char[128];
            Check(GetVolumeNameForVolumeMountPointW(root, volBuf, 128));
            id = new string(volBuf);

            // Keyed by mounted volume GUID + serial + flags so remounts or reformats immediately miss.
            var key = new VolumeCacheKey(id, serial, flags, fs);
            if (ProbeCache.TryGetValue(key, out var cached)) return cached;

            Check(GetDiskFreeSpaceW(root, out uint sectors, out uint bytes, out _, out _));
            uint cluster = checked(sectors * bytes);
            bool supported = (flags & BlockRefcounting) != 0 && cluster > 0;

            // Dev Drive is a separate property, not a prerequisite for ReFS on server editions.
            using var h = CreateFileW(root, FileReadAttributes, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
            var query = new VolumeState { Mask = DevVolume, Version = 1 };
            bool? dev = !h.IsInvalid && Query(h, QueryVolumeState, ref query, sizeof(VolumeState), out var state, sizeof(VolumeState), out _, 0)
                ? (state.Flags & DevVolume) != 0 : null;
            var result = new VolumeCapabilities(fs, id, cluster, supported, dev, supported ? null : "The volume does not report block refcounting.");
            ProbeCache[key] = result;
            return result;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OverflowException or UnauthorizedAccessException)
        { return new(fs, id, 0, false, null, ex.Message); }
    }

    private static string GetVolumeMountRoot(string longPath)
    {
        int cap = Math.Max(260, longPath.Length + 16);
        if (cap <= 512)
        {
            char* stackBuf = stackalloc char[512];
            Check(GetVolumePathNameW(longPath, stackBuf, 512));
            return new string(stackBuf);
        }
        char[] rented = ArrayPool<char>.Shared.Rent(cap);
        try
        {
            fixed (char* p = rented)
            {
                Check(GetVolumePathNameW(longPath, p, rented.Length));
                return new string(p);
            }
        }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }

    internal static SafeFileHandle OpenRead(string longPath)
    {
        var h = CreateFileW(longPath, FileReadData | FileReadAttributes | Synchronize, FileShareRead, 0, OpenExisting, SequentialScan, 0);
        if (!h.IsInvalid) return h;
        int err = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw IoError(err, longPath);
    }

    internal static SafeFileHandle CreateNewWrite(string longPath)
    {
        var h = CreateFileW(longPath, FileWriteData | FileWriteAttributes | Synchronize, 0, 0, CreateNew, SequentialScan, 0);
        if (!h.IsInvalid) return h;
        int err = Marshal.GetLastPInvokeError();
        h.Dispose();
        throw IoError(err, longPath);
    }

    internal static long GetFileSize(SafeFileHandle handle)
    {
        Check(GetFileSizeEx(handle, out long size));
        return size;
    }

    internal static void SetEndOfFile(SafeFileHandle handle, long size)
    {
        var info = new FileEndOfFileInfo { EndOfFile = size };
        Check(SetEndOfFileInfo(handle, 6 /* FileEndOfFileInfo */, ref info, sizeof(FileEndOfFileInfo)));
    }

    internal static void TrySetAllocationSize(SafeFileHandle handle, long size)
    {
        var info = new FileAllocationInfo { AllocationSize = size };
        _ = SetAllocationInfo(handle, 5 /* FileAllocationInfo */, ref info, sizeof(FileAllocationInfo));
    }

    internal static void TrySetSparse(SafeFileHandle handle)
    {
        var buf = new FileSetSparseBuffer { SetSparse = 1 };
        _ = SetSparseIo(handle, SetSparseCode, ref buf, sizeof(FileSetSparseBuffer), 0, 0, out _, 0);
    }

    internal static void SetLastWriteTime(SafeFileHandle handle, long fileTimeUtc)
    {
        // Zero fields leave CreationTime/LastAccessTime/ChangeTime/Attributes untouched without extra FCB state updates.
        var info = new FileBasicInfo { LastWriteTime = fileTimeUtc };
        Check(SetBasicInfo(handle, 0 /* FileBasicInfo */, ref info, sizeof(FileBasicInfo)));
    }

    internal static void SeekBegin(SafeFileHandle handle, long offset) => Check(SetFilePointerEx(handle, offset, out _, 0));

    internal static int ReadSequential(SafeFileHandle handle, byte[] buffer, int count)
    {
        fixed (byte* p = buffer)
        {
            Check(ReadFile(handle, p, (uint)count, out uint read, 0));
            return (int)read;
        }
    }

    internal static void WriteSequential(SafeFileHandle handle, byte[] buffer, int count)
    {
        int offset = 0;
        fixed (byte* p = buffer)
        {
            while (offset < count)
            {
                Check(WriteFile(handle, p + offset, (uint)(count - offset), out uint written, 0));
                if (written == 0) throw new IOException("WriteFile made no progress.");
                offset += (int)written;
            }
        }
    }

    internal static void CloneRanges(SafeFileHandle source, SafeFileHandle destination, long aligned, CancellationToken ct)
    {
        nint srcHandle = source.DangerousGetHandle();
        for (long offset = 0; offset < aligned;)
        {
            ct.ThrowIfCancellationRequested();
            long count = Math.Min(1L << 30, aligned - offset);
            var range = new Duplicate { Source = srcHandle, From = offset, To = offset, Length = count };
            Check(DuplicateRanges(destination, DuplicateExtents, ref range, sizeof(Duplicate), 0, 0, out _, 0));
            offset += count;
        }
        GC.KeepAlive(source);
    }

    // Unlike Directory.CreateDirectory, these calls fail if the last component already exists.
    internal static void NewDirectory(string path)
    {
        bool ok = OperatingSystem.IsWindows() ? CreateDirectoryW(LongPath(path), 0) : mkdir(path, 0x1ff) == 0;
        if (!ok) throw IoError(Marshal.GetLastPInvokeError(), path, "Cannot create a new directory: ");
    }

    internal static void NewDirectoryLong(string longPath)
    {
        if (!CreateDirectoryW(longPath, 0))
            throw IoError(Marshal.GetLastPInvokeError(), longPath, "Cannot create a new directory: ");
    }

    internal static void DeleteEntryWindows(string longPath, bool isDirectory)
    {
        uint flags = OpenReparsePoint | (isDirectory ? BackupSemantics : 0u);
        using var h = CreateFileW(longPath, DeleteAccess, FileShareAll, 0, OpenExisting, flags, 0);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err is 2 or 3) return; // Already absent.
            FallbackDeleteWindows(longPath, isDirectory);
            return;
        }
        var disp = new FileDispositionInfoEx { Flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly };
        if (SetDispositionInfoEx(h, 21 /* FileDispositionInfoEx */, ref disp, sizeof(FileDispositionInfoEx)))
            return;
        // Older filesystems/volumes may not support POSIX disposition; fall back cleanly.
        h.Dispose();
        FallbackDeleteWindows(longPath, isDirectory);
    }

    private static void FallbackDeleteWindows(string longPath, bool isDirectory)
    {
        string path = StripLongPrefix(longPath);
        if (isDirectory)
        {
            if (Directory.Exists(path)) Directory.Delete(path);
        }
        else if (File.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if (!attrs.HasFlag(FileAttributes.ReparsePoint) && attrs.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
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
        using var h = CreateFileW(LongPath(path), FileReadAttributes, FileShareAll, 0, OpenExisting, BackupSemantics, 0);
        Check(!h.IsInvalid);
        char* stackBuf = stackalloc char[512];
        uint length = GetFinalPathNameByHandleW(h, stackBuf, 512, 2); // VOLUME_NAME_NT
        Check(length != 0);
        if (length < 512) return new string(stackBuf, 0, (int)length);
        char[] rented = ArrayPool<char>.Shared.Rent(checked((int)length + 1));
        try
        {
            fixed (char* p = rented)
            {
                length = GetFinalPathNameByHandleW(h, p, (uint)rented.Length, 2);
                Check(length != 0);
                return new string(p, 0, (int)length);
            }
        }
        finally { ArrayPool<char>.Shared.Return(rented); }
    }

    internal static uint LinkTag(string path)
    {
        using var handle = OpenLink(path, 0);
        byte[] data = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            fixed (byte* p = data)
            {
                Check(Reparse(handle, 0x900a8, null, 0, p, 16 * 1024, out _, 0));
                return *(uint*)p;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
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
            fixed (byte* p = data) Check(Reparse(h, 0x900a4, p, data.Length, null, 0, out _, 0));
        }
        catch { Directory.Delete(path); throw; }
    }

    private static SafeFileHandle OpenLink(string path, uint access)
    {
        var h = CreateFileW(LongPath(path), access, FileShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (!h.IsInvalid) return h;
        var error = Marshal.GetLastPInvokeError(); h.Dispose(); throw new Win32Exception(error);
    }

    internal static string LongPath(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    internal static string StripLongPrefix(string longPath) =>
        longPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + longPath[8..]
        : longPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? longPath[4..] : longPath;

    private static IOException IoError(int win32Error, string path, string prefix = "") =>
        win32Error switch
        {
            2 => new FileNotFoundException(prefix + path, path),
            3 => new DirectoryNotFoundException(prefix + path),
            5 => new IOException(prefix + path, new UnauthorizedAccessException(path)),
            _ => new IOException(prefix + path, new Win32Exception(win32Error))
        };

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    [StructLayout(LayoutKind.Sequential)] private struct VolumeState { public uint Flags, Mask, Version, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Duplicate { public nint Source; public long From, To, Length; }
    [StructLayout(LayoutKind.Sequential)] private struct FileBasicInfo { public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime; public uint FileAttributes; }
    [StructLayout(LayoutKind.Sequential)] private struct FileEndOfFileInfo { public long EndOfFile; }
    [StructLayout(LayoutKind.Sequential)] private struct FileAllocationInfo { public long AllocationSize; }
    [StructLayout(LayoutKind.Sequential)] private struct FileDispositionInfoEx { public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct FileSetSparseBuffer { public byte SetSparse; }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumePathNameW(string path, char* root, int count);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeInformationW(string root, nint label, int labelSize, out uint serial, out uint max, out uint flags, char* fs, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, char* name, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateDirectoryW(string path, nint sa);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool GetFileSizeEx(SafeFileHandle h, out long size);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long pos, uint method);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte* buf, uint count, out uint read, nint ov);
    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, byte* buf, uint count, out uint written, nint ov);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetBasicInfo(SafeFileHandle h, int cls, ref FileBasicInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetEndOfFileInfo(SafeFileHandle h, int cls, ref FileEndOfFileInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetAllocationInfo(SafeFileHandle h, int cls, ref FileAllocationInfo info, int size);
    [DllImport("kernel32", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)] private static extern bool SetDispositionInfoEx(SafeFileHandle h, int cls, ref FileDispositionInfoEx info, int size);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, char* path, uint size, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool Query(SafeFileHandle h, uint code, ref VolumeState input, int size, out VolumeState output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool DuplicateRanges(SafeFileHandle h, uint code, ref Duplicate input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool SetSparseIo(SafeFileHandle h, uint code, ref FileSetSparseBuffer input, int size, nint output, int capacity, out uint written, nint overlapped);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)] private static extern bool Reparse(SafeFileHandle h, uint code, byte* input, int size, byte* output, int capacity, out uint written, nint overlapped);
}
