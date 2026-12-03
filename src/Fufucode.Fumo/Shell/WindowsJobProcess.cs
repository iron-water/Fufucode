using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Fufucode.Core.Backend;

/// <summary>CREATE_SUSPENDED → 加入关闭即杀的 Job → ResumeThread。子进程没有先启动后逃出 Job 的窗口。</summary>
internal interface IJobProcess : ICommandProcess;
internal sealed class WindowsJobProcess : IJobProcess
{
    private readonly Process _process;
    private readonly SafeFileHandle _job;
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }
    public int Id => _process.Id;
    public int ExitCode => _process.ExitCode;
    public bool HasExited => _process.HasExited;
    public Task WaitForExitAsync(CancellationToken token) => _process.WaitForExitAsync(token);
    public void Kill() { if (!_job.IsClosed) Check(TerminateJobObject(_job, 1)); }
    public void Dispose() { _job.Dispose(); StandardOutput.Dispose(); StandardError.Dispose(); _process.Dispose(); }

    private WindowsJobProcess(Process process, SafeFileHandle job, StreamReader output, StreamReader error)
    { _process = process; _job = job; StandardOutput = output; StandardError = error; }

    public static ICommandProcess Start(ProcessStartInfo info, SafeAccessTokenHandle? restricted = null, string? desktop = null)
    {
        var sa = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        Check(CreatePipe(out var stdout, out var outputWrite, ref sa, 0));
        SafeFileHandle? stderr = null, job = null;
        try
        {
            using (outputWrite)
            {
                Check(CreatePipe(out stderr, out var errorWrite, ref sa, 0));
                using (errorWrite)
                using (var input = CreateFileW("NUL", 0x80000000, 3, ref sa, 3, 0, 0))
                {
                    Check(!input.IsInvalid); Check(SetHandleInformation(stdout, 1, 0)); Check(SetHandleInformation(stderr, 1, 0));
                    job = CreateJobObjectW(0, null); Check(!job.IsInvalid);
                    var limits = new ExtendedLimits(); limits.Basic.Flags = 0x2000;
                    Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()));
                    var pi = CreateSuspended(info, input, outputWrite, errorWrite, restricted, desktop);
                    using var processHandle = new SafeFileHandle(pi.Process, true);
                    using var thread = new SafeFileHandle(pi.Thread, true);
                    Process? child = null;
                    try
                    {
                        Check(AssignProcessToJobObject(job, processHandle));
                        child = Process.GetProcessById(pi.Id);
                        _ = child.Handle; // 获取独立观察句柄后才能恢复可能瞬间退出的程序。
                        Check(ResumeThread(thread) != uint.MaxValue);
                        return new WindowsJobProcess(child, job, Reader(stdout, info.StandardOutputEncoding), Reader(stderr, info.StandardErrorEncoding));
                    }
                    catch { TerminateProcess(processHandle, 1); child?.Dispose(); throw; }
                }
            }
        }
        catch { stdout.Dispose(); stderr?.Dispose(); job?.Dispose(); throw; }
    }
    private static StreamReader Reader(SafeFileHandle h, Encoding? enc) => new(new FileStream(h, FileAccess.Read), enc ?? Encoding.UTF8);
    private static ProcessInfo CreateSuspended(ProcessStartInfo info, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error, SafeAccessTokenHandle? restricted, string? desktop)
    {
        nuint size = 0; InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(checked((int)size));
        var handles = Marshal.AllocHGlobal(IntPtr.Size * 3); bool initialized = false;
        var environment = string.Join('\0', info.Environment.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Key + "=" + k.Value)) + "\0\0";
        nint env = Marshal.StringToHGlobalUni(environment);
        nint desktopName = desktop is null ? 0 : Marshal.StringToHGlobalUni(desktop);
        try
        {
            Check(InitializeProcThreadAttributeList(list, 1, 0, ref size)); initialized = true;
            nint[] inherited = [input.DangerousGetHandle(), output.DangerousGetHandle(), error.DangerousGetHandle()];
            Marshal.Copy(inherited, 0, handles, 3);
            Check(UpdateProcThreadAttribute(list, 0, 0x20002, handles, (nuint)(IntPtr.Size * 3), 0, 0));
            var startup = new StartupEx { Info = new() { Size = Marshal.SizeOf<StartupEx>(), Flags = 0x100, Desktop = desktopName,
                Input = inherited[0], Output = inherited[1], Error = inherited[2] }, Attributes = list };
            string arguments = info.ArgumentList.Count == 0 ? info.Arguments : string.Join(' ', info.ArgumentList.Select(Quote));
            var command = new StringBuilder(Quote(info.FileName) + " " + arguments);
            ProcessInfo pi;
            Check(restricted is null ? CreateProcessW(info.FileName, command, 0, 0, true, 0x08080404, env, info.WorkingDirectory, ref startup, out pi) :
                CreateProcessAsUserW(restricted, info.FileName, command, 0, 0, true, 0x08080404, env, info.WorkingDirectory, ref startup, out pi));
            return pi;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list); Marshal.FreeHGlobal(handles); Marshal.FreeHGlobal(env); Marshal.FreeHGlobal(desktopName);
            GC.KeepAlive(input); GC.KeepAlive(output); GC.KeepAlive(error);
        }
    }
    private static string Quote(string value)
    {
        var b = new StringBuilder("\""); int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            b.Append('\\', c == '"' ? 2 * slashes + 1 : slashes); b.Append(c); slashes = 0;
        }
        return b.Append('\\', 2 * slashes).Append('"').ToString();
    }
    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential)] private struct Startup { public int Size; public nint Reserved, Desktop, Title; public uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags; public ushort Show, ReservedSize; public nint Reserved2, Input, Output, Error; }
    [StructLayout(LayoutKind.Sequential)] private struct StartupEx { public Startup Info; public nint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public int Id, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { public long ProcessTime, JobTime; public uint Flags; public nuint MinWorking, MaxWorking; public uint Active; public nuint Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { public BasicLimits Basic; public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob; }
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes sa, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes sa, uint creation, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateJobObjectW(nint sa, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits info, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint exit);
    [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint exit);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessW(string app, StringBuilder cmd, nint processAttr, nint threadAttr, bool inherit, uint flags, nint env, string cwd, ref StartupEx startup, out ProcessInfo info);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string app, StringBuilder cmd, nint processAttr, nint threadAttr, bool inherit, uint flags, nint env, string cwd, ref StartupEx startup, out ProcessInfo info);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint length, nint old, nint returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
}
