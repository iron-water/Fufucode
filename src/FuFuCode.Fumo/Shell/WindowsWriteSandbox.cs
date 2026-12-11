using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FuFuCode.Core.Backend;

/// <summary>每次启动使用新的限制 SID。只给明确的可写目录授权，不修改被保护目录的 ACL。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWriteSandbox(string workspace, string dataRoot, IReadOnlyList<string> additionalRoots) : ISandboxExecutionService
{
    public string ProviderId => "windows-write-restricted";
    public ValueTask<ICommandProcess> StartAsync(ProcessStartInfo start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var roots = new[] { workspace }.Concat(additionalRoots).Select(CheckedRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        foreach (var root in roots)
        {
            if (root.Equals(Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase) || Within(home, root) || Within(temp, root) ||
                Within(root, dataRoot) || Within(dataRoot, root)) throw new UnauthorizedAccessException("拒绝在家目录、盘根、整个 TEMP 或与私有数据重合的目录设置 ACL。");
        }
        var bytes = Guid.NewGuid().ToByteArray();
        var sid = new SecurityIdentifier($"S-1-5-21-{BitConverter.ToUInt32(bytes, 0)}-{BitConverter.ToUInt32(bytes, 4)}-{BitConverter.ToUInt32(bytes, 8)}-{BitConverter.ToUInt32(bytes, 12)}");
        var pins = new List<GCHandle>();
        try
        {
            using var self = Process.GetCurrentProcess(); Check(OpenProcessToken(self.Handle, 0x00AB, out var original));
            using (original)
            {
                var logon = LogonSid(original);
                var restrictions = new[] { sid, logon }.Select(s =>
                {
                    byte[] raw = new byte[s.BinaryLength]; s.GetBinaryForm(raw, 0);
                    var pin = GCHandle.Alloc(raw, GCHandleType.Pinned); pins.Add(pin); return new SidAndAttributes { Sid = pin.AddrOfPinnedObject() };
                }).ToArray();
                Check(CreateRestrictedToken(original, 0x0D, 0, 0, 0, 0, (uint)restrictions.Length, restrictions, out var limited));
                using (limited)
                {
                    PrepareToken(limited, logon);
                    var access = new GrantLease(sid);
                    try
                    {
                        foreach (var root in roots.OrderBy(p => p.Length)) access.Grant(root);
                        token.ThrowIfCancellationRequested();
                        var desk = new PrivateDesktop(sid);
                        try { return ValueTask.FromResult<ICommandProcess>(new SandboxedProcess(WindowsJobProcess.Start(start, limited, desk.Name), access, desk)); }
                        catch { desk.Dispose(); throw; }
                    }
                    catch { access.Dispose(); throw; }
                }
            }
        }
        finally { foreach (var pin in pins) pin.Free(); }
    }
    private static bool Within(string path, string root)
    {
        var rel = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(rel);
    }
    private static string CheckedRoot(string path)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(path));
        if (!dir.Exists) throw new DirectoryNotFoundException(dir.FullName);
        for (var p = dir; p is not null; p = p.Parent) if (p.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("可写根不能经由目录链接：" + path);
        return Path.TrimEndingDirectorySeparator(dir.FullName);
    }
    private sealed class GrantLease(SecurityIdentifier sid) : IDisposable
    {
        private readonly Stack<(DirectoryInfo Folder, FileSystemAccessRule Rule)> _owned = [];
        internal void Grant(string root)
        {
            var dir = new DirectoryInfo(root); var acl = dir.GetAccessControl(AccessControlSections.Access);
            var rule = new FileSystemAccessRule(sid, FileSystemRights.Modify | FileSystemRights.Synchronize,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
            acl.AddAccessRule(rule); dir.SetAccessControl(acl); _owned.Push((dir, rule));
        }
        public void Dispose()
        {
            List<Exception> failures = [];
            while (_owned.TryPop(out var e))
                try { var acl = e.Folder.GetAccessControl(AccessControlSections.Access); acl.RemoveAccessRuleSpecific(e.Rule); e.Folder.SetAccessControl(acl); }
                catch (Exception error) { failures.Add(error); }
            if (failures.Count > 0) throw new AggregateException("撤回临时沙箱 ACL 失败。", failures);
        }
    }
    private sealed class SandboxedProcess(ICommandProcess inner, IDisposable lease, IDisposable desktop) : IJobProcess
    {
        public int Id => inner.Id; public bool HasExited => inner.HasExited; public int ExitCode => inner.ExitCode;
        public StreamReader StandardOutput => inner.StandardOutput; public StreamReader StandardError => inner.StandardError;
        public Task WaitForExitAsync(CancellationToken ct) => inner.WaitForExitAsync(ct);
        public void Kill() => inner.Kill();
        public void Dispose() { try { inner.Dispose(); } finally { try { desktop.Dispose(); } finally { lease.Dispose(); } } }
    }
    // 只在本次运行创建的桌面对象上分配 ACE；不变更用户既有交互桌面或窗口站。
    private sealed class PrivateDesktop : IDisposable
    {
        private readonly nint _handle;
        public string Name { get; }
        internal PrivateDesktop(SecurityIdentifier sid)
        {
            using var identity = WindowsIdentity.GetCurrent(); string shortName = "Fumo-" + Guid.NewGuid().ToString("N");
            Name = "Winsta0\\" + shortName;
            var descriptor = new RawSecurityDescriptor($"D:(A;;GA;;;SY)(A;;GA;;;{identity.User!.Value})(A;;GA;;;{sid.Value})");
            byte[] bytes = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(bytes, 0);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var sa = new DesktopAttributes { Size = Marshal.SizeOf<DesktopAttributes>(), Descriptor = pin.AddrOfPinnedObject() };
                _handle = CreateDesktopW(shortName, 0, 0, 0, 0x000f01ff, ref sa); Check(_handle != 0);
            }
            finally { pin.Free(); }
        }
        public void Dispose() => Check(CloseDesktop(_handle));
    }
    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    private static void PrepareToken(SafeAccessTokenHandle token, SecurityIdentifier logon)
    {
        // 限制令牌创建的对象仍须能被本登录会话重新打开；这只设置令牌的默认 DACL，不写任何真实目录。
        var acl = new RawSecurityDescriptor($"D:(A;;GA;;;{logon.Value})(A;;RC;;;OW)").DiscretionaryAcl!;
        byte[] bytes = new byte[acl.BinaryLength]; acl.GetBinaryForm(bytes, 0); var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { nint dacl = pin.AddrOfPinnedObject(); Check(SetTokenInformation(token, 6, ref dacl, IntPtr.Size)); }
        finally { pin.Free(); }
        Check(LookupPrivilegeValueW(null, "SeChangeNotifyPrivilege", out var luid));
        var privilege = new TokenPrivileges { Count = 1, Low = (uint)luid, High = (int)(luid >> 32), Attributes = 2 };
        Check(AdjustTokenPrivileges(token, false, ref privilege, 0, 0, 0));
        if (Marshal.GetLastWin32Error() == 1300) throw new Win32Exception(1300);
    }
    private static SecurityIdentifier LogonSid(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, 28, 0, 0, out var size);
        if (size <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "当前令牌没有可用于启动沙箱的登录 SID。");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Check(GetTokenInformation(token, 28, buffer, size, out _));
            if (Marshal.ReadInt32(buffer) == 0) throw new InvalidOperationException("当前令牌没有登录 SID。");
            var group = Marshal.PtrToStructure<SidAndAttributes>(buffer + IntPtr.Size);
            return new SecurityIdentifier(group.Sid);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { public nint Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct TokenPrivileges { public uint Count, Low; public int High; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct DesktopAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, ref DesktopAttributes attributes);
    [DllImport("user32", SetLastError = true)] private static extern bool CloseDesktop(nint desktop);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32", SetLastError = true)] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int info, nint buffer, int size, out int needed);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int info, ref nint buffer, int size);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32", SetLastError = true)] private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disable, ref TokenPrivileges privileges, int size, nint previous, nint returned);
    [DllImport("advapi32", SetLastError = true)] private static extern bool CreateRestrictedToken(SafeAccessTokenHandle original, uint flags, uint disableCount, nint disabled,
        uint privilegeCount, nint privileges, uint restrictCount, [In] SidAndAttributes[] restricted, out SafeAccessTokenHandle token);
}
