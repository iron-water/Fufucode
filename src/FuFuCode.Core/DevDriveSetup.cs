using System.Diagnostics;
using System.Text;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>Only called after an interactive human choice. The elevated helper has no caller-supplied script, disk number, destination or command.</summary>
public static class DevDriveSetup
{
    private const string Provision = """
        $ErrorActionPreference='Stop'
        $dir=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'FuFuCode Dev Drive'
        if(!(Test-Path -LiteralPath $dir)){New-Item -ItemType Directory -Path $dir | Out-Null}
        if((Get-Item -LiteralPath $dir).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Invalid installation directory'}
        $vhd=Join-Path $dir 'workspace.vhdx'
        $id=(Get-Item -LiteralPath $dir).PSDrive.Name
        if(Test-Path -LiteralPath $vhd){throw 'VHDX already exists; select the existing Dev Drive instead'}
        if((Get-Volume -DriveLetter $id).SizeRemaining -lt 50GB){throw '50 GiB free space required'}
        $letter=90..68 | ForEach-Object {[char]$_} | Where-Object {!(Test-Path ("$_`:\"))} | Select-Object -First 1
        if(!$letter){throw 'No free drive letter'}
        $diskpart=Join-Path ([Environment]::SystemDirectory) 'diskpart.exe'
        $inputText="create vdisk file=`"$vhd`" maximum=51200 type=expandable`r`nexit"
        $inputText | & $diskpart | Out-Null
        if($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $vhd)){throw 'VHDX creation failed'}
        $disk=Mount-DiskImage -ImagePath $vhd -PassThru | Get-Disk
        if(@($disk).Count -ne 1 -or $disk.PartitionStyle -ne 'RAW' -or $disk.IsBoot -or $disk.IsSystem){throw 'Refusing to initialize an existing disk'}
        $part=$disk | Initialize-Disk -PartitionStyle GPT -PassThru | New-Partition -UseMaximumSize -DriveLetter $letter
        $part | Format-Volume -DevDrive -FileSystem ReFS -NewFileSystemLabel 'FUMO Dev Drive' -Confirm:$false | Out-Null
        # Mount-DiskImage is not persistent. The fixed, protected image is the only argument of the logon action.
        $exe=Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
        $quoted=$vhd.Replace("'","''")
        $mount="if (!(Get-DiskImage -ImagePath '$quoted').Attached) { Mount-DiskImage -ImagePath '$quoted' -ErrorAction Stop }"
        $arg='-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand '+[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($mount))
        $action=New-ScheduledTaskAction -Execute $exe -Argument $arg
        Register-ScheduledTask -TaskName 'FuFuCode Dev Drive' -Action $action -Trigger (New-ScheduledTaskTrigger -AtLogOn) -User 'SYSTEM' -RunLevel Highest -ErrorAction Stop | Out-Null
        exit ([int]$letter)
        """;
    public static async Task CreateAsync(AppDataLayout layout)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) throw new PlatformNotSupportedException("Dev Drive 需要支持该功能的 Windows 11。");
        var existing = WorkspacePool.For(layout.Root);
        if (Directory.Exists(existing.Views) && Directory.EnumerateFileSystemEntries(existing.Views).Any()) throw new IOException("请先释放现有工作区再创建新的 Dev Drive；没有创建磁盘。");
        var exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Provision)) };
        using var process = Process.Start(info) ?? throw new IOException("无法启动 Dev Drive 创建程序。"); await process.WaitForExitAsync();
        if (process.ExitCode is < 68 or > 90) throw new IOException("Dev Drive 创建未完成（退出码 " + process.ExitCode + "）。已有磁盘不会被覆盖。");
        var root = $"{(char)process.ExitCode}:\\Fumo\\work";
        WorkspacePool.Configure(layout.Root, WorkspacePool.For(layout.Root).Options with { Root = root, DeclinedDevDrive = false });
    }
}
