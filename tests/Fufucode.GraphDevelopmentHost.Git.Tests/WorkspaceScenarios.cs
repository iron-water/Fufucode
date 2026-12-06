using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.Plugins.AutoDev.Graph;

internal static class WorkspaceScenarios
{
    // Real FSCTL stress, not 10,000 Git subprocess launches. Keep the clones alive so R: actually
    // accrues block references. The separate same-commit test exercises the durable provider rotation.
    internal static async Task CloneQuota(string drive)
    {
        var support=DevDriveBlocks.Probe(drive);if(!support.Supported)throw new PlatformNotSupportedException(support.Reason);
        var root=Directory.CreateDirectory(Path.Combine(Path.GetFullPath(drive),"fumo-quota-"+Guid.NewGuid().ToString("N")));
        try
        {
            var basis=Directory.CreateDirectory(Path.Combine(root.FullName,"original")).FullName;var random=new byte[support.ClusterBytes];Random.Shared.NextBytes(random);File.WriteAllBytes(Path.Combine(basis,"block"),random);
            var clone=typeof(DevDriveBlocks).Assembly.GetType("Fufucode.Core.Backend.WorkspaceFiles",true)!.GetMethod("Clone",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<string,string,string,string,uint,int,CancellationToken,bool>>();
            int fallbacks=0;for(int i=0;i<10_000;i++){var dest=Path.Combine(root.FullName,i.ToString());if(clone(basis,dest,basis,dest,support.ClusterBytes,0,default))fallbacks++; if(i%1000==0 || i==9999)Check(File.ReadAllBytes(Path.Combine(dest,"block")).SequenceEqual(random),"block clone "+(i+1));}
            Console.WriteLine($"PASS 10,000 retained clones; error-347 physical fallbacks: {fallbacks}");await Task.CompletedTask;
        }
        finally {Clean(root);}
    }
    internal static async Task Run(string[] args)
    {
        var id = Guid.NewGuid().ToString("N"); var home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fumo-workspace-test-" + id)).FullName;
        var layout = new AppDataLayout(Path.Combine(home, "data")); var repo = Directory.CreateDirectory(Path.Combine(home, "repo")).FullName;
        var fixturePool = WorkspacePool.For(layout.Root); string? owned = null;
        var drive = Array.IndexOf(args, "--dev-drive");
        if (drive >= 0)
        {
            var root = Path.GetFullPath(args[drive + 1]); if (!DevDriveBlocks.Probe(root).Supported) throw new IOException("--dev-drive 必须是实际 Dev Drive");
            owned = Path.Combine(root, "fumo-test-" + id); WorkspacePool.Configure(layout.Root, new(Root: owned, RotationLimit: 4));
        }
        var ws = new WorkspaceService(layout.Root); owned ??= ws.Pool.Root;
        try
        {
            await ShadowLayoutChecks.Run(home);
            await Git(repo, "init", "-q"); await Git(repo, "config", "core.autocrlf", "true"); await Git(repo, "config", "core.longpaths", "true");
            var deep = Directory.CreateDirectory(Path.Combine(repo, string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat(new string('x', 41), 6)))).FullName;
            File.WriteAllText(Path.Combine(deep, "long.txt"), "long\r\n"); File.WriteAllText(Path.Combine(repo, "lock"), "one\r\n");
            var large = new byte[2 << 20]; large[0] = 27; large[^1] = 83;
            File.WriteAllBytes(Path.Combine(repo, "large.bin"), large);
            var commits = new List<string>(); for (int i = 0; i < 8; i++) { File.WriteAllText(Path.Combine(repo, "base.txt"), i + "\r\n"); await Git(repo, "add", "-A"); await Git(repo, "commit", "-qm", "base " + i); commits.Add(await Git(repo, "rev-parse", "HEAD")); }
            Directory.CreateDirectory(Path.Combine(repo, ".fumo")); var cfg = Path.Combine(repo, ".fumo", "workspace.json");
            var counter = Path.Combine(home, "installs"); var shell = OperatingSystem.IsWindows() ? $"mkdir deps\\.pnpm && echo pkg>deps\\.pnpm\\pkg && copy /b large.bin deps\\.pnpm\\native.bin >nul && mklink /J deps\\pkg deps\\.pnpm && echo install>>\"{counter}\"" : $"mkdir -p deps/.pnpm && echo pkg >deps/.pnpm/pkg && cp large.bin deps/.pnpm/native.bin && ln -s \"$PWD/deps/.pnpm\" deps/pkg && echo install >>'{counter}'";
            void Configure(string version, string? provider = null) => File.WriteAllText(cfg, JsonSerializer.Serialize(new { provider, dependencies = new[] { new { lockfiles = new[] { "lock" }, install = shell, share = new[] { "deps" }, versionCmd = "echo " + version } } }));
            Configure("v1"); var request = new WorkspaceRequest(repo, repo, "P", "ticket", "graph", Trusted: () => true);
            try { await ws.ForkAsync(request with { Trusted = () => false }, commits[0]); throw new Exception("untrusted install accepted"); } catch (UnauthorizedAccessException) { }
            Check(!File.Exists(counter), "未信任来源不执行版本/安装命令");
            var index = File.ReadAllBytes(Path.Combine(repo, ".git", "index")); var views = await Task.WhenAll(commits.Select((sha, i) => ws.ForkAsync(request with { TaskId = "t" + i }, sha)));
            Check(views.Select(v => v.Root).Distinct().Count() == 8 && views.Select(v => v.BaseCommit).SequenceEqual(commits), "8 个并发请求按指定 commit 隔离");
            Check(File.ReadAllLines(counter).Length == 1 && Directory.GetDirectories(ws.Pool.Dependencies).Length == 1, "8 个基线仅安装一次依赖");
            if (drive >= 0)
            {
                Check(views.All(v => v.Record.Provider == "refs"), "真实 ReFS provider（不允许回退）");
                var tree = Path.Combine(ws.Pool.Bases, views[0].Record.Materialization.BaseKey![..10], "tree");
                Check(new[] {"base.txt", "large.bin"}.All(name => File.GetLastWriteTimeUtc(Path.Combine(tree, name)) == File.GetLastWriteTimeUtc(Path.Combine(views[0].Root, name))),
                    "小文件实写和区块克隆都保留基线修改时间");
                using (var changed = File.OpenWrite(Path.Combine(views[0].Root,"large.bin"))) changed.WriteByte(52);
                Check(File.ReadAllBytes(Path.Combine(tree,"large.bin"))[0] == 27 && File.ReadAllBytes(Path.Combine(views[1].Root,"large.bin"))[0] == 27,
                    "在视图中原地写入同一簇不修改基线或兄弟视图");
                using (var restored = File.OpenWrite(Path.Combine(views[0].Root,"large.bin"))) restored.WriteByte(27);
            }
            for (int i = 0; i < views.Length; i++)
            {
                var v = views[i]; Check(File.ReadAllBytes(Path.Combine(v.Root, "base.txt")).SequenceEqual(Encoding.ASCII.GetBytes(i + "\r\n")) && File.Exists(Path.Combine(v.Root, Path.GetRelativePath(repo, deep), "long.txt")), "CRLF 与长路径 " + i);
                Check(new DirectoryInfo(Path.Combine(v.Root, "deps", "pkg")).ResolveLinkTarget(true)!.FullName == Path.Combine(v.Root, "deps", ".pnpm"), "内部 junction 指向本视图 " + i);
                File.WriteAllText(Path.Combine(v.Root, "deps", "pkg", "pkg"), "changed"); var policy = new ManagedValidationPolicy(dependencies: v.Record.Dependencies);
                string fp = ManagedValidation.Fingerprint(v.Root, policy); File.WriteAllText(Path.Combine(v.Root, "deps", "new"), "ignored"); Check(fp == ManagedValidation.Fingerprint(v.Root, policy), "验证指纹不遍历依赖 " + i);
                var h = new ShadowGitHistory(v.Root, layout.Root); await h.CheckpointAsync(default);
                File.WriteAllText(Path.Combine(v.Root, "result-" + i), "out"); var candidate = await v.PublishAsync(); Check(candidate.ChangedFiles.SequenceEqual(["result-" + i]), "补丁只含交付文件 " + i);
                var version = await WorkspaceCandidate.CreateAsync(repo, candidate, home, default);
                var tx = await ManagedGitIntegration.PrepareAsync(repo, candidate.BaseCommit, version.Commit, version.Reference, candidate.Patch, Path.Combine(home, "transactions"));
                await ManagedGitIntegration.CommitAsync(tx, tx.PreparedCommit!, true);
            }
            Check(index.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(repo, ".git", "index"))) && await Git(repo, "rev-parse", "HEAD") == commits[^1], "全部集成后用户 HEAD/index 未变化");
            await Git(repo, "gc", "--prune=now"); Check((await views[0].PublishAsync()).ChangedFiles.Count == 1, "来源 gc 后仍可发布");
            if (OperatingSystem.IsWindows()) await Sandbox(views[0].Root, layout.Root);
            var destroyMs = new List<double>(); foreach (var v in views) { var t = Stopwatch.StartNew(); await v.DisposeAsync(); destroyMs.Add(t.Elapsed.TotalMilliseconds); }
            Check(!Directory.EnumerateDirectories(Path.Combine(layout.Root, "workspace-history")).Any(), "任务销毁连同影子仓库回收；最慢销毁 " + destroyMs.Max().ToString("F1") + " ms");
            if (OperatingSystem.IsWindows())
            {
                var transient = await ws.ForkAsync(request with { TaskId="transient-reader" }, commits[0]);
                var shadow = new ShadowGitHistory(transient.Root, layout.Root); await shadow.CheckpointAsync(default);
                using (File.Open(Path.Combine(shadow.Repository,"HEAD"),FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    var launch = new ProcessStartInfo(FindDotnet()) { UseShellExecute=false, CreateNoWindow=true };
                    foreach (var arg in new[]{typeof(WorkspaceScenarios).Assembly.Location,"--retire-child",layout.Root,transient.Root}) launch.ArgumentList.Add(arg);
                    using var child = Process.Start(launch)!;
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Check(child.ExitCode == 0 && !Directory.Exists(transient.Root) && File.Exists(Path.Combine(shadow.Repository,"fumo-retiring")), "影子仓库读者仍持有句柄时，视图可释放且宿主可退出");
                }
                WorkspacePool.Configure(layout.Root, ws.Pool.Options);
                var restarted = new WorkspaceService(layout.Root);
                await restarted.ReconcileGraphAsync("recovery-probe", new HashSet<string>(), default);
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while(Directory.Exists(shadow.Repository)) await Task.Delay(25, wait.Token);
                Check(!Directory.Exists(shadow.Repository), "新宿主根据持久凭证回收原进程未能改名的影子仓库");
            }
            Configure("v2", "git"); await using (var git = await ws.ForkAsync(request, "HEAD")) { Check(git.Record.Provider == "git" && File.ReadAllLines(counter).Length == 2, "强制 worktree 回退、工具版本变化重新安装"); }
            File.Delete(cfg);
            if (drive >= 0)
            {
                await Git(repo, "config", "--add", "core.autocrlf", "false"); await Git(repo, "config", "core.eol", "lf");
                try
                {
                    await using var lf = await ws.ForkAsync(request, commits[0]);
                    Check(File.ReadAllBytes(Path.Combine(lf.Root, "base.txt")).SequenceEqual("0\n"u8.ToArray()) &&
                        await Git(lf.Root, "config", "--local", "--get", "core.eol") == "lf", "同一 commit 换行配置改变时重建，重复键取最后生效值");
                }
                finally { await Git(repo, "config", "--replace-all", "core.autocrlf", "true"); await Git(repo, "config", "--unset", "core.eol"); }
                var same = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => ws.ForkAsync(request with { TaskId = "same" + i }, commits[0]))); var meta = Path.Combine(ws.Pool.Bases, same[0].Record.Materialization.BaseKey![..10], "entry.json");
                foreach (var v in same) await v.DisposeAsync(); var wait = Stopwatch.StartNew(); while (JsonDocument.Parse(File.ReadAllBytes(meta)).RootElement.GetProperty("rotations").GetInt32() == 0 && wait.Elapsed.TotalSeconds < 20) await Task.Delay(100);
                Check(JsonDocument.Parse(File.ReadAllBytes(meta)).RootElement.GetProperty("rotations").GetInt32() > 0, "同 commit 并发分叉、降低阈值触发实体换源");
            }
            await Crash(layout, repo, ws);
            await Migration(layout, repo, ws);
            Configure("v1");new PersistentSessionManager("","",layout).SetProjectTrustDecision(repo,ProjectTrustDecision.Trust);
            await NativeGraph(layout, repo, commits[0]);File.Delete(cfg);await Repair(layout, repo, ws, commits[^1]);
            await EightTickets(layout,repo,commits);
            if (args.Contains("--refs-bench")) await WorkspaceBench.Run(ws, repo, args);
        }
        finally { if (Directory.Exists(owned) && File.Exists(Path.Combine(owned, "store.json")) && JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(owned, "store.json"))) == layout.Root) Clean(new DirectoryInfo(owned)); Clean(new DirectoryInfo(home)); }
    }
    private static async Task Migration(AppDataLayout layout, string repo, WorkspaceService service)
    {
        var metadata = new DesktopMetadataStore(layout); var src = metadata.GetOrCreateProject(repo); var parent = metadata.CreateSession(src); var old = Path.Combine(layout.Root, "workspace-views", Guid.NewGuid().ToString("N"));
        await Git(repo, "worktree", "add", "--detach", old, "HEAD"); var record = metadata.GetOrCreateProject(old); var child = metadata.CreateForkSession(record, parent.Id, "event:1");
        File.WriteAllText(Path.Combine(old, "scratch"), "dirty"); await Git(old, "add", "scratch"); File.WriteAllText(Path.Combine(old, "scratch"), "unstaged"); var staged = await Git(old, "diff", "--cached");
        var checkpoint = await new ShadowGitHistory(old, layout.Root).CheckpointAsync(default);
        var manager = new PersistentSessionManager("", "", layout); var path = metadata.GetProject(record.Id).Path;
        Check(!Directory.Exists(old) && Path.GetDirectoryName(path) == service.Pool.Views && File.ReadAllText(Path.Combine(path, "scratch")) == "unstaged" && await Git(path, "diff", "--cached") == staged, "旧 Chat 视图直接迁移，保留已暂存和未暂存内容");
        Check(metadata.ListProjects().All(p => p.Id != record.Id) && metadata.ListSessions(src.Id).Any(s => s.Id == child.Id), "Chat 分叉归到来源项目");
        var history = new ShadowGitHistory(path, layout.Root); await history.RestoreAsync(checkpoint, default); Check(service.Lookup(path)?.Identity.ProjectId == src.Id, "迁移保留来源身份与检查点");
        await service.Open(path).DisposeAsync();
    }
    private static async Task Repair(AppDataLayout layout, string repo, WorkspaceService ws, string basis)
    {
        string? journal = null; string originalHead = await Git(repo, "rev-parse", "HEAD");
        foreach (var role in new[] { "left", "right" })
        {
            await using var writer = await ws.ForkAsync(new(repo, repo, "R", role, "graph"), basis);
            File.WriteAllText(Path.Combine(writer.Root, "base.txt"), role + "\r\n"); var patch = await writer.PublishAsync(); var version = await WorkspaceCandidate.CreateAsync(repo, patch, layout.Root, default);
            var tx = await ManagedGitIntegration.PrepareAsync(repo, basis, version.Commit, version.Reference, patch.Patch, Path.Combine(layout.Root, "repair-test"));
            if (role == "left") await ManagedGitIntegration.CommitAsync(tx, tx.PreparedCommit!, true);
            else
            {
                Check(tx.Status == ManagedIntegrationStatus.Conflict, "集成冲突保留事务"); journal = tx.JournalPath;
                var binding = new GraphIntegrationRepairBinding("repair", "original", "run", tx.JournalPath, tx.WorktreePath, version.Commit, null);
                await using var repair = await ws.ForkAsync(new(repo, repo, "R", "repair", "graph"), await GraphWorkspaceRepair.Basis(layout, binding, default));
                File.WriteAllText(Path.Combine(repair.Root, "base.txt"), "resolved\r\n"); await GraphWorkspaceRepair.Finish(layout, binding, repair, () => true, default);
            }
        }
        var repaired = await ManagedGitIntegration.RecoverAsync(journal!); Check(repaired.Status == ManagedIntegrationStatus.Prepared && await Git(repo, "rev-parse", "HEAD") == originalHead, "独立修复视图生成经校验的双亲集成提交，未改变用户 HEAD");
    }
    private static async Task NativeGraph(AppDataLayout layout, string repo, string commit)
    {
        var data = new DesktopMetadataStore(layout); var source = data.GetOrCreateProject(repo); var model = new OfflineModel();
        var executor = new GraphNativeExecutor(layout, _ => null) { ConfigureSession = chat => chat.ReplaceModelClientAsync(model, "offline-workspace", null, false) };
        using var graph = new GraphProjectService(layout.Root, executor); graph.SetProject(source.Id, repo); graph.SetPurpose("Workspace integration test");
        var ticket = graph.CreateTicket("provider-native", "write a result", [], ["verified"]); await graph.RunFromAsync(ticket.Id, commit); await graph.WaitForIdleAsync(default);
        var snapshot = graph.ReadSnapshot(); var receipt = snapshot.Entries.Last(e => e.TicketId == ticket.Id && e.Kind == "run-result"); using var doc = JsonDocument.Parse(receipt.Text);
        if (snapshot.Runs.Last().Status != "Completed") throw new Exception(receipt.Text);
        Check(doc.RootElement.TryGetProperty("candidateManifestPath", out var cp) && cp.ValueKind == JsonValueKind.String, "Graph 原生宿主真实产生候选");
        var file = doc.RootElement.GetProperty("candidateManifestPath").GetString()!; var host = new GraphDevelopmentHost(layout, graph, _ => Task.FromResult(true), _ => Task.FromResult(true));
        var spec = OperatingSystem.IsWindows() ? new GraphValidationSpec(Path.Combine(Environment.SystemDirectory,"cmd.exe"),["/d","/c","fc /b large.bin deps\\pkg\\native.bin"],TimeSpan.FromSeconds(15)) : new GraphValidationSpec("/bin/sh",["-c","cmp large.bin deps/pkg/native.bin"],TimeSpan.FromSeconds(15));
        var candidate = await host.ValidateCandidateAsync(ticket.Id, file, spec);
        Check(host.VerifyCurrent(candidate), "任务视图内验证"); await host.IntegrateCandidateAsync(candidate); var result = await host.ValidateIntegratedAsync(candidate, spec); await host.CompleteInternalWorkAsync(result, ["verified"], "active_goal", "test", default);
        Check(graph.ReadSnapshot().Tickets.Single(t => t.Id == ticket.Id).Status == "Done" && !Directory.Exists(candidate.Manifest.WorktreePath) && snapshot.Entries.Count(e => e.Kind == "workspace-checkpoint") == 2, "每轮检查点、事件归属、交付后销毁");
        Check((await host.RecoverIntegrationsAsync()).Any(x => x.TicketDone), "视图回收后仍可重建交付事实");
    }
    private sealed class OfflineModel(string filename="from-graph.txt") : IPureModelClient
    { private int count; public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken ct = default) => Task.FromResult(++count == 1 ? PureModelResponse.FromToolCalls([new("w", "write_file", JsonSerializer.Serialize(new {path=filename,content="from graph"}))]) : PureModelResponse.FromText("done")); }
    private static async Task EightTickets(AppDataLayout layout,string repo,List<string> commits)
    {
        var source=new DesktopMetadataStore(layout).GetOrCreateProject(repo);
        var native=new GraphNativeExecutor(layout,_=>null){ConfigureSession=chat=>chat.ReplaceModelClientAsync(new OfflineModel(chat.Host!.WorkspaceIdentity!.TaskId+".txt"),"offline-workspace",null,false)};
        using var graph=new GraphProjectService(layout.Root,native);graph.SetProject(source.Id,repo);
        await graph.SaveOptionsAsync(graph.ReadOptions() with{Concurrency=8});
        var tickets=commits.Select((_,i)=>graph.CreateTicket("parallel "+i,"write a unique file",[],["verified"])).ToArray();
        await Task.WhenAll(tickets.Select((t,i)=>graph.RunFromAsync(t.Id,commits[i])));await graph.WaitForIdleAsync(default);
        var host=new GraphDevelopmentHost(layout,graph,_=>Task.FromResult(true),_=>Task.FromResult(true));var spec=new GraphValidationSpec(FindGit(),["--version"],TimeSpan.FromSeconds(15));
        for(int i=0;i<tickets.Length;i++)
        {
            var ticket=tickets[i];var snap=graph.ReadSnapshot();var receipt=snap.Entries.Last(e=>e.TicketId==ticket.Id&&e.Kind=="run-result");using var doc=JsonDocument.Parse(receipt.Text);
            if(doc.RootElement.GetProperty("status").GetString()!="Completed")throw new Exception(receipt.Text);
            var file=doc.RootElement.GetProperty("candidateManifestPath").GetString()!;var candidate=await host.ValidateCandidateAsync(ticket.Id,file,spec);
            Check(candidate.Manifest.BaseHead==commits[i] && host.VerifyCurrent(candidate),"并发 Graph 任务使用指定基线及独立候选 "+i);
            await host.IntegrateCandidateAsync(candidate);var result=await host.ValidateIntegratedAsync(candidate,spec);await host.CompleteInternalWorkAsync(result,["verified"],"active_goal","parallel fixture",default);
        }
        var snapshot=graph.ReadSnapshot();Check(tickets.All(t=>snapshot.Tickets.Single(x=>x.Id==t.Id).Status=="Done") && await Git(repo,"rev-parse","HEAD")==commits[^1],"8 个真实 Graph 任务全部验证集成，用户分支未变");
    }
    internal static async Task<string> Git(string root, params string[] args)
    { var p = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true }; foreach (var arg in new[] { "-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "core.longpaths=true" }.Concat(args)) p.ArgumentList.Add(arg); using var g = Process.Start(p)!; var o = g.StandardOutput.ReadToEndAsync(); var e = g.StandardError.ReadToEndAsync(); await g.WaitForExitAsync(); if (g.ExitCode != 0) throw new Exception(await e); return (await o).TrimEnd(); }
    internal static string FindGit() => Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(p => Path.Combine(p, OperatingSystem.IsWindows() ? "git.exe" : "git")).First(File.Exists);
    private static string FindDotnet() => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..")), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    private static async Task Sandbox(string path, string data)
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { WorkingDirectory = path, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, Arguments = "/d /c echo sandbox>isolated.txt" };
        using var child = await new WindowsWriteSandbox(path, data, []).StartAsync(start, default); await child.WaitForExitAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        Check(child.ExitCode == 0 && File.Exists(Path.Combine(path, "isolated.txt")), "分叉视图中的真实受限令牌写入");
    }
    private static async Task Crash(AppDataLayout layout, string repo, WorkspaceService ws)
    {
        var marker = Path.Combine(layout.Root, "install-started"); var cfg = Path.Combine(repo, ".fumo", "workspace.json");
        var cmd = OperatingSystem.IsWindows() ? $"echo start>\"{marker}\" && ping -n 50 127.0.0.1 >nul" : $"touch '{marker}' && sleep 60";
        File.WriteAllText(cfg, JsonSerializer.Serialize(new { dependencies = new[] { new { lockfiles = new[] { "lock" }, install = cmd, share = new[] { "deps" } } } }));
        var start = new ProcessStartInfo(FindDotnet()) { UseShellExecute = false, CreateNoWindow = true }; foreach (var a in new[] { typeof(WorkspaceScenarios).Assembly.Location, "--fork-child", layout.Root, repo }) start.ArgumentList.Add(a);
        using var child = Process.Start(start)!; try { var watch = Stopwatch.StartNew(); while (!File.Exists(marker) && watch.Elapsed.TotalSeconds < 30 && !child.HasExited) await Task.Delay(50); Check(File.Exists(marker), "在物化进行中定位子进程"); }
        finally { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); File.Delete(cfg); }
        await ws.ReconcileGraphAsync("P", new HashSet<string> { "crash" }, default);
        Check(ws.FindGraph("P", "crash") is null && !Directory.EnumerateDirectories(Path.Combine(ws.Pool.Root, "s")).Any(), "杀进程后实际重开：中断视图和暂存已回收");
    }
    internal static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
    internal static void Clean(DirectoryInfo d) { if (!d.Exists && d.LinkTarget is null) return; if (d.LinkTarget is null) foreach (var e in d.EnumerateFileSystemInfos()) { if (e is DirectoryInfo sub) Clean(sub); else { if (e.LinkTarget is null && e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes &= ~FileAttributes.ReadOnly; e.Delete(); } } d.Delete(); }
}
