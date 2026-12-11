using System;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using FuFuCode.Core.Updates;

namespace FuFuCode.App.Integration;

/// <summary>
/// 桌面端自重启唯一入口：
/// 先释放当前进程持有的单实例 Mutex，再拉起目标入口（优先安装根的 app/FuFuCode.App.exe 存根以读取最新 current.txt），
/// 最后退出当前进程，避免新实例误判已有实例在运行而立即退出。
/// </summary>
internal static class DesktopRestartHelper
{
    internal static bool ReleaseSingleInstanceAndRestart(string? launcherPathOverride = null)
    {
        var exe = ResolveRestartExecutable(launcherPathOverride);
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return false;

        Program.ReleaseSingleInstanceForRestart();

        var start = new ProcessStartInfo(exe) { UseShellExecute = true };
        var args = Environment.GetCommandLineArgs();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            // 协议一次性激活载荷不要在重启时重复投递。
            if (arg.StartsWith("fufucode:", StringComparison.OrdinalIgnoreCase))
                continue;
            start.ArgumentList.Add(arg);
        }

        Process.Start(start);
        ShutdownCurrentApplication();
        return true;
    }

    internal static void ShutdownCurrentApplication()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    private static string? ResolveRestartExecutable(string? launcherPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(launcherPathOverride) && File.Exists(launcherPathOverride))
            return launcherPathOverride;

        var installRoot = SelfUpdateInstaller.ResolveInstallRoot();
        if (installRoot is not null)
        {
            var launcher = SelfUpdateInstaller.ResolveAppLauncherPath(installRoot);
            if (!string.IsNullOrWhiteSpace(launcher) && File.Exists(launcher))
                return launcher;
        }

        return Environment.ProcessPath;
    }
}
