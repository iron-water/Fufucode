using System.Runtime.InteropServices;

namespace Fufucode.Core.Hosting;

/// <summary>检测当前进程是否以管理员（Windows UAC 高完整性 / Unix root）权限运行。</summary>
public static class HostElevation
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;

    /// <summary>测试接缝：覆盖当前进程提权状态，避免单测依赖真实提权进程。</summary>
    public static Func<bool>? IsElevatedOverrideForTesting { get; set; }

    public static bool IsCurrentProcessElevated()
    {
        if (IsElevatedOverrideForTesting is { } testOverride) return testOverride();
        if (OperatingSystem.IsWindows()) return IsWindowsElevated();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) return IsUnixRoot();
        return false;
    }

    public static string Label(bool elevated) => elevated ? "管理员" : "普通用户";

    private static bool IsWindowsElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var tokenHandle))
            return false;
        try
        {
            return GetTokenInformation(tokenHandle, TokenElevationClass, out var elevation, sizeof(int), out _)
                   && elevation != 0;
        }
        finally
        {
            CloseHandle(tokenHandle);
        }
    }

    private static bool IsUnixRoot()
    {
        try { return GetEuid() == 0; }
        catch { return false; }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass,
        out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
