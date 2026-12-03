using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Fufucode.Core.Backend;

public sealed record DevDriveSupport(bool Supported, string Reason, string? Volume = null, uint ClusterBytes = 0);

/// <summary>按卷查询 ReFS 与 Dev Volume 标志，不根据盘符或卷标猜测。只使用调用者选择的现有卷。</summary>
public static class DevDriveBlocks
{
    public static DevDriveSupport Probe(string path)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "不支持：Dev Drive 需要 Windows。");
        try
        {
            var mount = new StringBuilder(1024); var name = new StringBuilder(1024); var fs = new StringBuilder(64);
            Check(GetVolumePathNameW(Path.GetFullPath(path), mount, mount.Capacity));
            Check(GetVolumeInformationW(mount.ToString(), null, 0, out _, out _, out _, fs, fs.Capacity));
            if (fs.ToString() != "ReFS") return new(false, $"不支持：当前卷为 {fs}，需要 ReFS Dev Drive。");
            Check(GetVolumeNameForVolumeMountPointW(mount.ToString(), name, name.Capacity));
            // ReFS supports this FSCTL on a directory handle (also for non-admin users), not on a raw volume device.
            using var device = CreateFileW(mount.ToString(), 0x80, 7, 0, 3, 0x02000000, 0);
            Check(!device.IsInvalid);
            var query = new VolumeInformation { Mask = 0x2000, Version = 1 };
            Check(Query(device, 0x0009023c, ref query, 16, out var actual, 16, out _, 0));
            if ((actual.Flags & 0x2000) == 0) return new(false, "不支持：ReFS 卷没有 Dev Drive 标志。");
            Check(GetDiskFreeSpaceW(mount.ToString(), out var sectors, out var bytes, out _, out _));
            return new(true, "ReFS Dev Drive", name.ToString(), checked(sectors * bytes));
        }
        catch (Exception e) when (e is Win32Exception or IOException or ArgumentException or UnauthorizedAccessException)
        { return new(false, "不支持：无法查询卷能力：" + e.Message); }
    }

    // 整簇区间用 ReFS 原语；最后不足一簇的尾段按原始字节写入，绝不把普通整文件复制报成克隆。
    internal static void Copy(string source, string dest, uint clusterBytes, DateTime lastWriteUtc, CancellationToken ct)
    {
        using var input = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var target = File.OpenHandle(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        long length = RandomAccess.GetLength(input); RandomAccess.SetLength(target, length);
        long aligned = length - length % clusterBytes, offset = 0;
        while (offset < aligned)
        {
            ct.ThrowIfCancellationRequested();
            long count = Math.Min(1L << 30, aligned - offset);
            var clone = new Duplicate { Source = input.DangerousGetHandle(), From = offset, To = offset, Length = count };
            Check(DuplicateRanges(target, 0x00098344, ref clone, Marshal.SizeOf<Duplicate>(), 0, 0, out _, 0)); offset += count;
        }
        if (offset < length)
        {
            var tail = new byte[checked((int)(length - offset))]; int total = 0;
            while (total < tail.Length) { int n = RandomAccess.Read(input, tail.AsSpan(total), offset + total); if (n == 0) throw new EndOfStreamException(); total += n; }
            RandomAccess.Write(target, tail, offset);
        }
        GC.KeepAlive(input);
        File.SetLastWriteTimeUtc(target, lastWriteUtc);
    }
    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    [StructLayout(LayoutKind.Sequential)] private struct VolumeInformation { public uint Flags, Mask, Version, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Duplicate { public nint Source; public long From, To, Length; }
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool GetVolumePathNameW(string path, StringBuilder name, int length);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int length);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool GetVolumeInformationW(string root, StringBuilder? name, int nameSize, out uint serial, out uint max, out uint flags, StringBuilder fs, int size);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint sa, uint disposition, uint flags, nint template);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool Query(SafeFileHandle device, uint code, ref VolumeInformation input, int inputSize, out VolumeInformation output, int outputSize, out int written, nint overlap);
    [DllImport("kernel32", EntryPoint = "DeviceIoControl", SetLastError = true)] private static extern bool DuplicateRanges(SafeFileHandle file, uint code, ref Duplicate input, int size, nint output, int outputSize, out int written, nint overlap);
}
