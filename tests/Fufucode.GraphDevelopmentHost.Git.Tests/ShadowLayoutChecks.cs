using System.Diagnostics;
using Fufucode.Core.Backend;

internal static class ShadowLayoutChecks
{
    internal static async Task Run(string fixture)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture, "guard")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(fixture, "outside")).FullName;
        var ignored = Directory.CreateDirectory(Path.Combine(root, "cache-hidden")).FullName;
        var visible = Directory.CreateDirectory(Path.Combine(root, "cache-keep")).FullName;
        File.WriteAllText(Path.Combine(outside, "private"), "outside");
        var keepFile = Path.Combine(visible, "visible [文件].txt"); File.WriteAllText(keepFile, "before");
        var rules = Path.Combine(root, ".gitignore"); File.WriteAllText(rules, "cache-*/\n!cache-keep/\n");
        var link = Path.Combine(ignored, "external");
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            { WorkingDirectory = ignored, UseShellExecute = false, CreateNoWindow = true, Arguments = "/d /c mklink /J external \"" + outside + "\"" };
            using var child = Process.Start(start)!; await child.WaitForExitAsync();
            if (child.ExitCode != 0) throw new IOException("Could not create junction fixture");
        }
        else Directory.CreateSymbolicLink(link, outside);
        // A single level larger than both pipes exercises concurrent request/response draining.
        for (var i = 0; i < 512; i++) Directory.CreateDirectory(Path.Combine(root, "cache-" + i + "-" + new string('x', 96)));
        var history = new ShadowGitHistory(root, Path.Combine(fixture, "guard-data"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var first = await history.CheckpointAsync(deadline.Token);
        using (var stop = new CancellationTokenSource())
        {
            var pending = history.CheckpointAsync(stop.Token);
            stop.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Checkpoint did not cancel"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var same = await history.CheckpointAsync(deadline.Token);
        string privateGit = "--git-dir=" + history.Repository;
        WorkspaceScenarios.Check(first != same && await WorkspaceScenarios.Git(root, privateGit, "rev-parse", same + "^") == first,
            "取消后可再次拍照；内容相同的两个检查点仍有独立提交和正确父链");
        WorkspaceScenarios.Check(await WorkspaceScenarios.Git(root, privateGit, "show", same + ":cache-keep/visible [文件].txt") == "before",
            "超过管道容量的目录批次正确保留反忽略与 Unicode 文件名");
        File.WriteAllText(keepFile, "after");
        await history.RestoreAsync(first, deadline.Token);
        WorkspaceScenarios.Check(File.ReadAllText(keepFile) == "before" && File.ReadAllText(Path.Combine(outside, "private")) == "outside",
            "还原不进入忽略目录中的外部链接");
        File.AppendAllText(rules, "!cache-hidden/\n");
        try { await history.CheckpointAsync(deadline.Token); throw new Exception("Unignored junction was accepted"); }
        catch (NotSupportedException) { WorkspaceScenarios.Check(true, "下一次检查重新应用忽略规则，拒绝刚变为可见的目录链接"); }
        Directory.Delete(link);
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        await WorkspaceScenarios.Git(nested, "init", "-q"); await WorkspaceScenarios.Git(nested, "commit", "--allow-empty", "-qm", "nested");
        var previous = await WorkspaceScenarios.Git(root, privateGit, "rev-parse", "HEAD");
        try { await history.CheckpointAsync(deadline.Token); throw new Exception("Nested gitlink was accepted"); }
        catch (NotSupportedException) { WorkspaceScenarios.Check(await WorkspaceScenarios.Git(root, privateGit, "rev-parse", "HEAD") == previous, "拒绝已提交的嵌套 Git 仓库，不推进历史引用"); }

        // 1. Root guards: reject drive root, UserProfile, TempPath, DataRoot-inside-workspace, .git dir; accept normal child dirs.
        var externalData = Path.Combine(fixture, "guard-data-root-check");
        WorkspaceScenarios.Check(ShadowGitHistory.DiagnoseRoot(Path.GetPathRoot(fixture)!, externalData) is not null, "拒绝盘根/文件系统根作为影子检查点工作区");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            WorkspaceScenarios.Check(ShadowGitHistory.DiagnoseRoot(userProfile, externalData) is not null, "拒绝用户主目录作为影子检查点工作区");
        WorkspaceScenarios.Check(ShadowGitHistory.DiagnoseRoot(Path.GetTempPath(), externalData) is not null, "拒绝系统临时目录根作为影子检查点工作区");
        WorkspaceScenarios.Check(ShadowGitHistory.DiagnoseRoot(fixture, Path.Combine(fixture, "nested-data")) is not null, "拒绝数据根位于工作区内的配置");
        WorkspaceScenarios.Check(ShadowGitHistory.DiagnoseRoot(Path.Combine(fixture, "normal-sub"), externalData) is null, "正常子目录通过根校验");

        // 2. File-count circuit breaker (flat root + .gitignore exemption).
        var countRoot = Directory.CreateDirectory(Path.Combine(fixture, "limit-count")).FullName;
        for (var i = 0; i < 6; i++) File.WriteAllText(Path.Combine(countRoot, $"f{i}.txt"), "x");
        var countHistory = new ShadowGitHistory(countRoot, Path.Combine(fixture, "limit-count-data"), limits: new(MaxFiles: 5, MaxTotalBytes: 1 << 20));
        try { await countHistory.CheckpointAsync(deadline.Token); throw new Exception("File count limit did not trip"); }
        catch (NotSupportedException ex) { WorkspaceScenarios.Check(ex.Message.Contains("文件数超过", StringComparison.Ordinal), "未忽略文件数超过上限时触发熔断"); }
        File.WriteAllText(Path.Combine(countRoot, ".gitignore"), "f[2-5].txt\n");
        var countOk = await countHistory.CheckpointAsync(deadline.Token);
        WorkspaceScenarios.Check(countOk.Length >= 40, "被 .gitignore 排除的超额文件不触发文件数误报");

        // 3. Byte-size circuit breaker (flat root giant file + .gitignore exemption).
        var sizeRoot = Directory.CreateDirectory(Path.Combine(fixture, "limit-size")).FullName;
        File.WriteAllBytes(Path.Combine(sizeRoot, "big.bin"), new byte[4096]);
        var sizeHistory = new ShadowGitHistory(sizeRoot, Path.Combine(fixture, "limit-size-data"), limits: new(MaxFiles: 100, MaxTotalBytes: 2048));
        try { await sizeHistory.CheckpointAsync(deadline.Token); throw new Exception("Byte size limit did not trip"); }
        catch (NotSupportedException ex) { WorkspaceScenarios.Check(ex.Message.Contains("总大小超过", StringComparison.Ordinal), "未忽略文件总大小超过上限时触发熔断"); }
        File.WriteAllText(Path.Combine(sizeRoot, ".gitignore"), "*.bin\n");
        var sizeOk = await sizeHistory.CheckpointAsync(deadline.Token);
        WorkspaceScenarios.Check(sizeOk.Length >= 40, "被 .gitignore 排除的大文件不触发体积误报");
    }
}
