using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using Fufucode.Daemon;
using static Fufucode.Fui.Tests.RuntimeTests;

namespace Fufucode.Fui.Tests;

internal static class WorkbenchSessionTests
{
    public static async Task RunAsync()
    {
        var root = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } fixtures
            ? Directory.CreateDirectory(Path.Combine(fixtures, "workbench-" + Guid.NewGuid().ToString("N")))
            : Directory.CreateTempSubdirectory("fui-workbench-");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var extRoot = root.CreateSubdirectory("ext").FullName;
        var originalRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var originalExt = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        var env = "FUI_BENCH_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);
        Environment.SetEnvironmentVariable(env, "loopback-fixture");
        var active = new List<ITuiSession>();
        HostRuntime? host = null;
        var extension = new CountingExtension();
        var hostFactories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            [CountingExtension.Id] = () => [new CountingExtension()],
        };
        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            [CountingExtension.Id] = () => [extension],
        };
        FumoClientRuntime.ExtensionFactoriesForTesting = factories;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var project = root.CreateSubdirectory("work").FullName;
            var other = root.CreateSubdirectory("other").FullName;
            var skillRoot = Directory.CreateDirectory(Path.Combine(project, ".fumo", "skills", "fixture"));
            File.WriteAllText(Path.Combine(skillRoot.FullName, "SKILL.md"), "---\nname: fui-fixture\ndescription: local demonstration skill\n---\nReturn the fixture label.");
            var payload = Directory.CreateDirectory(Path.Combine(extRoot, "counting"));
            File.WriteAllText(Path.Combine(payload.FullName, "manifest.json"),
                $$"""{"sdk":2,"id":"{{CountingExtension.Id}}","name":"Counting","version":"1.0.0","category":"tool","enabledByDefault":true,"fumo":"counting.dll"}""");
            host = await HostRuntime.StartAsync(
                new(layout) { ExtensionRoots = [extRoot], ExtensionFactories = hostFactories }, ct);
            await using var api = new Loopback
            {
                Models = """{"data":[{"id":"fixture-model","context_length":128000},{"id":"vendor/fui-model","display_name":"Fixture Pro","context_length":128000,"reasoning_levels":[{"effort":"high"}]},{"id":"vendor/multi-model","display_name":"Fixture Multi","context_length":128000,"reasoning_levels":["low","medium","high","xhigh"],"default_reasoning_effort":"medium"}]}"""
            };
            new AppSettingsStore(layout).Update(s => s with { Endpoint = new("fixture", api.Url, "fixture-model", env) });
            var metadata = new DesktopMetadataStore(layout);
            Check(FuiProjectTrust.Ensure(metadata, layout.Root, project, _ => ProjectTrustDecision.Trust) == FuiTrustGate.Proceed,
                "the project fixture's skill requires the same trust decision as normal FUI startup");
            var owner = metadata.GetOrCreateProject(project);
            var foreign = metadata.CreateSession(metadata.GetOrCreateProject(other));
            async Task<FumoTuiSession> Open(string? session = null)
            {
                var opened = await FumoTuiSession.OpenAsync(project, layout.Root, session, false, ct);
                active.Add(opened);
                return opened;
            }
            async Task<FumoTuiSession> Replace(FumoTuiSession origin, string action, string value)
            {
                var result = await origin.ExecuteAsync(action, value, ct);
                var replacement = result.Replacement as FumoTuiSession ?? throw new InvalidOperationException("action failed to return a native session");
                active.Add(replacement);
                return replacement;
            }

            var parent = await Open();
            var runtime = await parent.ReadRuntimeCatalogAsync(ct);
            Check(runtime.LoadedExtensions.Any(extInfo =>
                    extInfo.Id == CountingExtension.Id && extInfo.ToolCount == 1),
                "runtime catalogue did not expose the loaded extension identity and tool count");
            Check(runtime.Capabilities.Any(capability =>
                    capability.ChoiceValue == "read_file" && capability.Source == FuiCapabilitySource.Native) &&
                runtime.Capabilities.Any(capability =>
                    capability.ChoiceValue == "skill:fui-fixture" && capability.Source == FuiCapabilitySource.Skill) &&
                runtime.Capabilities.Any(capability =>
                    capability.ChoiceValue == "fixture_plugin_tool" && capability.Source == FuiCapabilitySource.Extension),
                "runtime catalogue lost native, skill or extension provenance");
            Check(runtime.HasMcpFactSource && runtime.McpServers.Count == 0,
                "runtime catalogue invented an MCP server or hid its empty fact source");
            var initialContext = await parent.InspectAsync(ct);
            Check(initialContext.ContextWindow == 128000 && initialContext.ContextWindowSource == "端点模型目录" &&
                initialContext.Usage is null or { Input: null, Output: null, Total: null },
                "context inspection invented usage or lost the endpoint-proved window");
            var doctorSnap = await parent.CollectDoctorSnapshotAsync(ct);
            Check(doctorSnap.ProviderName == "fixture", $"doctor provider mismatch: {doctorSnap.ProviderName}");
            Check(doctorSnap.EndpointProbeStatus.Contains("可达", StringComparison.Ordinal) &&
                  doctorSnap.EndpointProbeStatus.Contains("3 个模型", StringComparison.Ordinal) &&
                  doctorSnap.EndpointProbeStatus.Contains("当前模型已命中", StringComparison.Ordinal),
                $"doctor endpoint probe mismatch: {doctorSnap.EndpointProbeStatus}");
            Check(doctorSnap.CredentialStatus.Contains(env, StringComparison.Ordinal) &&
                  doctorSnap.CredentialStatus.Contains("明文已隐藏", StringComparison.Ordinal) &&
                  !doctorSnap.CredentialStatus.Contains("loopback-fixture", StringComparison.Ordinal),
                $"doctor credential status mismatch: {doctorSnap.CredentialStatus}");
            Check(doctorSnap.DatabaseStats.Contains("desktop.db", StringComparison.Ordinal),
                $"doctor db stats mismatch: {doctorSnap.DatabaseStats}");
            Check(doctorSnap.SkillsSummary.StartsWith("已加载 ", StringComparison.Ordinal) &&
                  !doctorSnap.SkillsSummary.Contains("已加载 0 个", StringComparison.Ordinal),
                $"doctor skills summary mismatch: {doctorSnap.SkillsSummary}");
            Check(doctorSnap.ExtensionSummary.Contains("已启用 1", StringComparison.Ordinal),
                $"doctor extension summary mismatch: {doctorSnap.ExtensionSummary}");
            await parent.ExecuteAsync("rename", "我的本地讨论", ct);
            Check(metadata.GetSession(parent.Id).Name == "我的本地讨论", "rename not persisted");
            var list = await parent.ChoicesAsync("resume", ct);
            Check(list.Count == 1 && list[0] is { Label: "我的本地讨论" } && list[0].Value == parent.Id && list[0].Detail!.Contains("当前"), "list leaked foreign session or lost name");
            var rootChoice = (await parent.ChoicesAsync("tree", ct)).Single();
            Check(rootChoice.Value == parent.Id && rootChoice.ParentSessionId is null, "tree leaked foreign/other-backend sessions or invented a parent");
            var modes = await parent.ChoicesAsync("mode", ct);
            Check(modes.Select(choice => choice.Value).ToHashSet().SetEquals(["manual", "auto", "full", "plan"]),
                "execution mode catalogue is incomplete");
            await parent.ExecuteAsync("mode", "plan", ct);
            Check(parent.ExecutionMode == "plan", "plan mode was not applied to the native session");
            var planRuntime = await parent.ReadRuntimeCatalogAsync(ct);
            Check(planRuntime.Capabilities.All(capability => capability.Source == FuiCapabilitySource.Native) &&
                planRuntime.Capabilities.All(capability => capability.ChoiceValue != "write_file"),
                "plan runtime catalogue exposed a non-read-only or third-party capability");
            Check((await parent.ChoicesAsync("capabilities", ct)).All(choice => choice.Value != "write_file"),
                "plan mode picker still advertised mutating capabilities");
            await parent.ExecuteAsync("mode", "manual", ct);
            Check(parent.ExecutionMode == "manual", "manual mode was not restored");
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("tree", foreign.Id, ct));
            await Reject<KeyNotFoundException>(() => parent.ExecuteAsync("tree", "absent-id", ct));
            Check((await parent.ExecuteAsync("tree", parent.Id, ct)).Replacement is null, "tree reacquired the current lease");
            var foreignCross = await Replace(parent, "resume", foreign.Id);
            Check(foreignCross.Id == foreign.Id && foreignCross.Project == other,
                "cross-project /resume did not switch cleanly to the foreign FUMO session");
            await foreignCross.DisposeAsync();
            active.Remove(foreignCross);
            Check((await parent.ExecuteAsync("resume", parent.Id, ct)).Replacement == null, "self-switch tried to get a second lease");
            Check((await parent.ChoicesAsync("skills", ct)).Any(c =>
                c.DynamicCapability is { Name: "fui-fixture", Scope: "project", Status: "active", CanRemove: true } &&
                c.Detail?.Contains("demonstration", StringComparison.Ordinal) == true), "discovered skill or project source missing");
            Check((await parent.ChoicesAsync("capabilities", ct)).Any(c => c.Value == "read_file" && c.Detail!.StartsWith("native")), "native tool missing");
            var models = await parent.ChoicesAsync("model", ct);
            Check(models.Any(c => c is { Value: "vendor/fui-model", Label: "Fixture Pro" }), "provider-prefixed catalogue id lost");
            Check(models[0].Value == "fixture-model", "current model is not the first searchable model choice");
            var vendorModel = models.Single(c => c.Value == "vendor/fui-model");
            Check(vendorModel.Efforts?.SequenceEqual(["high"]) == true &&
                  vendorModel.Detail?.Contains("EFFORT", StringComparison.Ordinal) == true,
                "model picker did not expose its effort choices");
            await Reject<ArgumentException>(() => parent.ExecuteAsync("model", "invented", ct));
            await parent.ExecuteAsync("model-effort", "vendor/fui-model\nhigh", ct);
            var thinking = await parent.ChoicesAsync("thinking", ct);
            Check(thinking.Select(c => c.Value).ToHashSet().SetEquals(["off", "high"]), "unsupported provider levels listed");
            await Reject<ArgumentException>(() => parent.ExecuteAsync("thinking", "max", ct));
            await parent.ExecuteAsync("thinking", "high", ct);
            var persistedAfterSwitch = new AppSettingsStore(layout).Current;
            Check(persistedAfterSwitch.Endpoint!.ModelId == "vendor/fui-model" &&
                  persistedAfterSwitch.SelectedModel == "vendor/fui-model" &&
                  persistedAfterSwitch.ThinkingLevel == "high",
                "model switch must persist the new default model and its default thinking tier");
            Check((await parent.ExecuteAsync("usage", "", ct)).Notice!.Contains("输入 未提供"), "empty history fabricated usage");
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("queue", "follow", ct));

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.When("first", false, Frame(new { content = "live" }), release.Task, Frame(new { content = " final" }, "stop") +
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":17,\"completion_tokens\":4,\"total_tokens\":21}}\n\n");
            api.When("steered", false, Frame(new { content = "steering received" }, "stop"));
            api.When("follow", false, Frame(new { content = "follow received" }, "stop"));
            await parent.SendAsync("first", ct);
            await Until(parent, e => e is TuiEvent.Message { Kind: "assistant", Text: "live", Append: true }, ct);
            Check((await parent.ChoicesAsync("resume", ct)).Single().Detail!.Contains("运行中"), "live session not shown active");
            Check((await parent.ChoicesAsync("tree", ct)).Single().Detail!.Contains("运行中"), "tree cannot be browsed during a real turn");
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("tree", parent.Id, ct));
            var midTurn = (await parent.ExecuteAsync("usage", "", ct)).Notice!;
            Check(midTurn.Contains("运行中") && midTurn.Contains("输入 未提供"), "in-flight tokens fabricated or not labelled");
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("new", "", ct));
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("model", "fixture-model", ct));
            await parent.ExecuteAsync("queue", "follow", ct);
            await parent.ExecuteAsync("steer", "steered", ct);
            var pending = (await parent.ExecuteAsync("queue", "", ct)).Notice!;
            Check(pending.Contains("插话：steered") && pending.Contains("排队：follow"), "native pending queue not reflected");
            var liveContext = await parent.InspectAsync(ct);
            Check(liveContext.QueueEntries is { } queuedEntries &&
                queuedEntries.Any(entry => entry.Text == "steered" && entry.Steering) &&
                queuedEntries.Any(entry => entry.Text == "follow" && !entry.Steering),
                "context inspection lost the steering/queue distinction");
            release.SetResult();
            var ended = await Settled(parent, ct);
            Check(ended.OfType<TuiEvent.Message>().Any(m => m.Kind == "assistant" && m.Text == "follow received"), "turn reported idle before queued execution");
            var requests = api.Choices.ToArray();
            Check(requests.Select(r => r.Prompt).SequenceEqual(["first", "steered", "follow"]) && requests.All(r => r.Model == "vendor/fui-model" && r.Effort == "high"), "wire model, effort or delivery order incorrect");
            var systems = api.MessageArrays.SelectMany(messages => messages.EnumerateArray())
                .Where(message => message.GetProperty("role").GetString() == "system")
                .Select(message => message.GetProperty("content").GetString() ?? "")
                .ToArray();
            Check(systems.Length > 0 &&
                  systems.All(text => !text.Contains("FUI 终端渲染契约", StringComparison.Ordinal)) &&
                  systems.Any(text => text.Contains("Fufucode 原生内核（FUMO）", StringComparison.Ordinal)),
                "FUI FUMO system prompt must stay 100% identical to App without terminal-only prompt divergence");
            var report = (await parent.ExecuteAsync("usage", "", ct)).Notice!;
            Check(report.Contains("已报告 17") && report.Contains("已报告 4") && report.Contains("已报告 21") && report.Contains("2 条未报告"), "partial usage fabricated or omitted");

            var path = (await parent.ExecuteAsync("export", "", ct)).Notice!;
            Check(Path.GetDirectoryName(path) == layout.ExportsDirectory && File.ReadAllText(path).Contains("follow received"), "default export missing transcript or used wrong directory");
            var named = (await parent.ExecuteAsync("export", "explicit name.md", ct)).Notice!;
            Check(named == Path.Combine(project, "explicit name.md"), "relative export not anchored to current project");
            var digest = SHA256.HashData(File.ReadAllBytes(named));
            await Reject<IOException>(() => parent.ExecuteAsync("export", "explicit name.md", ct));
            Check(digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(named))), "existing export overwritten");

            var forks = await parent.ChoicesAsync("fork", ct);
            var entry = forks.Single(c => c.Label == "first");
            Check(entry.Value.StartsWith("native_") && forks.All(f => f.Label is "first" or "follow" or "steered"), "fork picker did not use durable user entry IDs");
            await Reject<InvalidOperationException>(() => parent.ExecuteAsync("fork", "native_missing", ct));
            var originalFile = metadata.GetSession(parent.Id).FilePath!;
            var original = SHA256.HashData(File.ReadAllBytes(originalFile));
            var branch = await Replace(parent, "fork", entry.Value);
            Check(branch.Id != parent.Id && metadata.GetSession(branch.Id).ParentSessionId == parent.Id && branch.History.Single() == new TuiLine("user", "first"), "fork lost lineage or copied future history");
            Check(branch.Model == "vendor/fui-model" && (await branch.ChoicesAsync("thinking", ct)).Single(c => c.Detail == "当前").Value == "high", "fork lost session settings");
            Check(original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(originalFile))), "fork changed parent file");
            // Cooperative shared FUMO open: branch can open parent even while parent is still open in another client.
            var sharedParent = await Replace(branch, "resume", parent.Id);
            Check(sharedParent.Id == parent.Id && sharedParent.History.Any(l => l.Text == "follow received"),
                "shared FUMO resume failed while parent remained open");
            await sharedParent.DisposeAsync();
            active.Remove(sharedParent);
            var sibling = await Replace(parent, "fork", entry.Value);
            await sibling.DisposeAsync();
            await parent.DisposeAsync();
            Check(extension.Starts == 1 && extension.Stops == 0, "old session shut down or replaced shared project extensions");
            api.When("child only", false, Frame(new { content = "inside child" }, "stop"));
            while (branch.Events.TryRead(out var restored))
                Check(restored is TuiEvent.Status { Text: "上次运行已中断", Busy: false }, "unexpected event before sending on branch");
            await branch.SendAsync("child only", ct);
            await Until(branch, e => e is TuiEvent.Status { Busy: true }, ct);
            await Settled(branch, ct);
            Check(original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(originalFile))), "child mutated parent during its turn");
            var childEntry = (await branch.ChoicesAsync("fork", ct)).Single(c => c.Label == "child only");
            var grandchild = await Replace(branch, "fork", childEntry.Value);
            var family = (await grandchild.ChoicesAsync("tree", ct)).ToDictionary(c => c.Value);
            Check(family.Count == 4 && family[parent.Id].ParentSessionId is null &&
                family[branch.Id].ParentSessionId == parent.Id && family[sibling.Id].ParentSessionId == parent.Id &&
                family[grandchild.Id].ParentSessionId == branch.Id, "persisted native fork relationships or project scope lost");
            await NavigateNativeTreeAsync(grandchild, branch.Id, parent.Id, sibling.Id, layout.Root, ct);
            var reopened = await Replace(branch, "tree", grandchild.Id);
            Check(reopened.Id == grandchild.Id && reopened.History.Any(l => l == new TuiLine("user", "child only")),
                "switch did not release the prior lease or reopened the wrong transcript");
            await reopened.DisposeAsync();
            var again = await Replace(branch, "resume", parent.Id);
            await branch.DisposeAsync();
            Check(again.History.Any(l => l.Text == "follow received") && again.History.All(l => l.Text != "inside child"), "resume returned unrelated history");

            api.Tool("cancel", "never-created.txt");
            await again.SendAsync("cancel", ct);
            await Until(again, e => e is TuiEvent.Approval, ct);
            await again.ExecuteAsync("queue", "cancelled-follow", ct);
            await again.StopAsync(ct);
            await Settled(again, ct);
            Check((await again.ExecuteAsync("queue", "", ct)).Notice!.Contains("已取消：cancelled-follow") && !File.Exists(Path.Combine(project, "never-created.txt")), "stopped queue disappeared or unanswered write ran");
            var fresh = await Replace(again, "new", "");
            await again.DisposeAsync();
            Check(fresh.Model == "vendor/fui-model" && fresh.ThinkingLevel == "high" && fresh.History.Count == 0 && extension.Starts == 1 && extension.Stops == 0,
                "fresh session uses persisted default model & tier without inheriting history or duplicating extension runtime");
            await fresh.DisposeAsync();
            Check(extension.Stops == 1, "last session did not stop the extension exactly once");

            // A persisted read-only parent is never promoted to manual by native fork.
            await host.Hub.UnloadIfIdleAsync(parent.Id);
            var parentLog = new KernelEventLog(); parentLog.Bind(originalFile);
            parentLog.Append(new("selection") { Selection = parentLog.LastSelection! with { Mode = "plan", Approval = ApprovalLevel.Human } });
            var plan = await Open(parent.Id);
            var planBranch = await Replace(plan, "fork", entry.Value);
            Check(PersistentSessionManager.LoadNativeMessages(metadata.GetSession(planBranch.Id).FilePath!)!.ExecutionMode == "plan" &&
                (await planBranch.ChoicesAsync("capabilities", ct)).All(c => c.Value != "write_file"), "read-only fork gained write authority");

            // Switching to a multi-tier model with xhigh effort persists BOTH the model AND the chosen effort (xhigh),
            // and reopening FUI (even reusing an earlier empty session) starts on that model + effort.
            var staleEmpty = await Open();
            await staleEmpty.DisposeAsync();
            active.Remove(staleEmpty);
            await plan.ExecuteAsync("model-effort", "vendor/multi-model\nxhigh", ct);
            Check(plan.Model == "vendor/multi-model" && plan.ThinkingLevel == "xhigh",
                "current session applies chosen effort");
            var savedMulti = new AppSettingsStore(layout).Current;
            Check(savedMulti.SelectedModel == "vendor/multi-model" &&
                  savedMulti.Endpoint!.ModelId == "vendor/multi-model" &&
                  savedMulti.ThinkingLevel == "xhigh",
                "global defaults persist chosen model together with its chosen thinking effort (xhigh)");
            var nextLaunch = await Open();
            Check(nextLaunch.Model == "vendor/multi-model" && nextLaunch.ThinkingLevel == "xhigh",
                "next FUI open (including reused empty session) starts on persisted model and chosen thinking effort");

            // /thinking changes (including explicit 'off') also persist to global defaults.
            await nextLaunch.ExecuteAsync("thinking", "low", ct);
            Check(new AppSettingsStore(layout).Current.ThinkingLevel == "low",
                "/thinking persists updated thinking effort globally");
            await nextLaunch.ExecuteAsync("thinking", "off", ct);
            Check(new AppSettingsStore(layout).Current.ThinkingLevel == "off",
                "/thinking off persists explicit off instead of leaving stale high effort");
            await nextLaunch.ExecuteAsync("thinking", "xhigh", ct);

            // --- /move: existing session (with history + .assets) -> existing sectioned project & new folder auto-project ---
            var sectionedDir = root.CreateSubdirectory("sectioned-proj").FullName;
            var brandNewDir = root.CreateSubdirectory("brand-new-folder").FullName;
            var sectionedProj = metadata.GetOrCreateProject(sectionedDir);
            var scratchDir = SessionOrganizationBridge.ScratchWorkspacePath(layout);
            Directory.CreateDirectory(scratchDir);
            var scratchProject = metadata.GetOrCreateProject(scratchDir);

            // Seed App's 3-tier organization: Section "核心研发" -> Project "核心引擎" (sectionedProj).
            var sectionId = "sec-core";
            var seededOrg = new SessionOrganizationSnapshot
            {
                Sections = [new(sectionId, "核心研发")],
                Projects = new Dictionary<string, SessionProjectOptionsRecord>(StringComparer.Ordinal)
                {
                    [sectionedProj.Id] = new("核心引擎", sectionedDir, sectionId)
                },
                Sessions = new Dictionary<string, SessionPlacementRecord>(StringComparer.Ordinal)
                {
                    // Stale loose section placement to verify /move cleanly clears old placement.
                    [planBranch.Id] = new(null, sectionId)
                }
            };
            metadata.SetPreference(SessionOrganizationBridge.OrganizationKey, JsonSerializer.Serialize(seededOrg));

            // Attach a real externalized .assets image onto planBranch before moving.
            var origBranchFile = metadata.GetSession(planBranch.Id).FilePath!;
            var origAssetsDir = origBranchFile + ".assets";
            Directory.CreateDirectory(origAssetsDir);
            var origAssetPath = Path.Combine(origAssetsDir, "TESTASSET01.png");
            File.WriteAllBytes(origAssetPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            var branchJournal = new KernelEventLog(); branchJournal.Bind(origBranchFile);
            branchJournal.Append(new("message", Message: new(PureAgentRole.User, "asset", Images: [new("", "image/png", origAssetPath)])));
            var bytesBeforeMove = File.ReadAllBytes(origBranchFile);

            // 1) /move picker reflects App's 3-tier hierarchy (分区 -> 项目) and hides ScratchWorkspace.
            var moveChoices = await planBranch.ChoicesAsync("move", ct);
            Check(moveChoices.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.Contains("分区 · 核心研发", StringComparison.Ordinal)),
                "/move picker groups projects under App sections");
            Check(moveChoices.Any(c => c.Value == "project:" + sectionedProj.Id &&
                                       c.Label.Contains("核心引擎", StringComparison.Ordinal) &&
                                       (c.Detail?.Contains("分区：核心研发", StringComparison.Ordinal) ?? false)),
                "/move picker uses App custom project display name and section");
            Check(moveChoices.All(c => c.Value != "project:" + scratchProject.Id),
                "/move picker excludes App ScratchWorkspace");

            // 2) Turn lock held by another client refuses move without touching disk.
            var origFumoDir = Path.GetDirectoryName(origBranchFile)!;
            Check(SessionTurnLock.TryAcquire(origFumoDir, planBranch.Id, "app", out var foreignLock, out _),
                "foreign turn lock acquired for negative test");
            try
            {
                await Reject<InvalidOperationException>(() => planBranch.ExecuteAsync("move", "project:" + sectionedProj.Id, ct));
                Check(File.Exists(origBranchFile) && File.Exists(origAssetPath),
                    "refused move while locked leaves source file and assets untouched");
            }
            finally { foreignLock?.Dispose(); }

            // 3) Direct move to nonexistent folder fails safely without creating directories.
            var missingDir = Path.Combine(root.FullName, "does-not-exist-dir");
            await Reject<InvalidOperationException>(() => planBranch.ExecuteAsync("move", missingDir, ct));
            Check(!Directory.Exists(missingDir), "direct /move to missing path does not create directory silently");

            // 4) Move existing session (with history + .assets) to existing sectioned project.
            var moveToSectioned = await planBranch.ExecuteAsync("move", "project:" + sectionedProj.Id, ct);
            var movedSession = (FumoTuiSession)moveToSectioned.Replacement!;
            active.Add(movedSession);
            Check(moveToSectioned.Notice!.Contains("核心引擎", StringComparison.Ordinal) &&
                  moveToSectioned.Notice.Contains("分区：核心研发", StringComparison.Ordinal) &&
                  moveToSectioned.Notice.Contains("1 张图片资产", StringComparison.Ordinal),
                "move notice reports project name, section, and relocated image assets");
            Check(movedSession.Id == planBranch.Id &&
                  string.Equals(movedSession.Project, sectionedDir, StringComparison.OrdinalIgnoreCase) &&
                  movedSession.History.Any(l => l.Text.Contains("first", StringComparison.Ordinal)),
                "moved session keeps same ID and full transcript under new project");
            var movedRow = metadata.GetSession(planBranch.Id);
            Check(movedRow.ProjectId == sectionedProj.Id &&
                  !File.Exists(origBranchFile) && !Directory.Exists(origAssetsDir) &&
                  File.Exists(movedRow.FilePath!) && File.Exists(Path.Combine(movedRow.FilePath! + ".assets", "TESTASSET01.png")),
                "session JSON and .assets relocated cleanly to target project");
            var image = PersistentSessionManager.LoadNativeMessages(movedRow.FilePath!)!.Messages.SelectMany(m => m.Images ?? []).Single();
            Check(File.ReadAllBytes(movedRow.FilePath!).AsSpan().StartsWith(bytesBeforeMove) && image.FilePath == Path.Combine(movedRow.FilePath! + ".assets", "TESTASSET01.png"),
                "移动不重写历史前缀，图片引用绑定到新资产目录");
            var orgAfterFirstMove = SessionOrganizationBridge.Load(metadata);
            Check(orgAfterFirstMove.Sessions.TryGetValue(planBranch.Id, out var firstPlacement) &&
                  firstPlacement.ProjectId == sectionedProj.Id && firstPlacement.SectionId is null,
                "3-tier organization placement updated to target project (inheriting project's section in App)");
            await planBranch.DisposeAsync();
            active.Remove(planBranch);

            // 5) Move SAME session into a brand-new folder -> auto-creates a Project + adoption marker + ProjectOrder!
            Check(metadata.TryGetProject(brandNewDir) is null, "brand-new folder has no project yet");
            var moveToNewFolder = await movedSession.ExecuteAsync("move", brandNewDir, ct);
            var autoProjectSession = (FumoTuiSession)moveToNewFolder.Replacement!;
            active.Add(autoProjectSession);
            Check(moveToNewFolder.Notice!.Contains("已自动新建项目", StringComparison.Ordinal) &&
                  moveToNewFolder.Notice.Contains("brand-new-folder", StringComparison.Ordinal),
                "moving into unregistered folder reports auto-created project");
            var createdProj = metadata.TryGetProject(brandNewDir);
            Check(createdProj is not null &&
                  autoProjectSession.Id == planBranch.Id &&
                  string.Equals(autoProjectSession.Project, brandNewDir, StringComparison.OrdinalIgnoreCase) &&
                  File.Exists(SessionAdoption.MarkerPath(layout, createdProj.Id)),
                "moving into new folder auto-registers project, writes adoption marker, and switches session cwd");
            var orderedProjects = SessionOrganizationBridge.OrderProjects(metadata, metadata.ListProjects());
            Check(orderedProjects[0].Id == createdProj!.Id,
                "auto-created project is promoted to the top of App ProjectOrder");
            var orgAfterAuto = SessionOrganizationBridge.Load(metadata);
            Check(orgAfterAuto.Sessions.TryGetValue(planBranch.Id, out var autoPlacement) &&
                  autoPlacement.ProjectId == createdProj.Id && autoPlacement.SectionId is null,
                "3-tier organization synced to auto-created project");
            var finalRow = metadata.GetSession(planBranch.Id);
            Check(finalRow.ProjectId == createdProj.Id &&
                  File.Exists(Path.Combine(finalRow.FilePath! + ".assets", "TESTASSET01.png")),
                "second move into auto-created project preserves relocated .assets cleanly");
            await Reject<InvalidOperationException>(() => autoProjectSession.ExecuteAsync("move", brandNewDir, ct));
            await movedSession.DisposeAsync();
            active.Remove(movedSession);
        }
        finally
        {
            foreach (var session in active) await session.DisposeAsync();
            if (host is not null) await host.DisposeAsync();
            FumoClientRuntime.ExtensionFactoriesForTesting = null;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalRoot);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, originalExt);
            Environment.SetEnvironmentVariable(env, null);
            ScratchDirectory.Release(root);
        }
    }

    private static async Task NavigateNativeTreeAsync(FumoTuiSession grandchild, string branch, string root,
        string sibling, string dataRoot, CancellationToken ct)
    {
        var ui = new TuiController(grandchild, ct, dataRoot);
        void Type(string text) { foreach (var c in text) ui.Key(new(c, (ConsoleKey)0, false, false, false), 12, 20); }
        void Press(ConsoleKey key, bool ctrl = false) => ui.Key(new('\0', key, false, false, ctrl), 12, 20);
        async Task WaitFor(Func<TuiView, bool> predicate)
        {
            while (true)
            {
                ui.Update();
                if (predicate(ui.View())) return;
                await Task.Delay(5, ct);
            }
        }
        async Task OpenTree()
        {
            Type("/resume tree"); Press(ConsoleKey.Enter, ctrl: true);
            await WaitFor(v => v.Overlay?.Title == "会话分支树");
        }
        string Selected() { var panel = ui.View().Overlay!; return panel.Items[panel.Selected].Value; }
        try
        {
            await OpenTree();
            Check(Selected() == grandchild.Id && ui.View().Overlay!.Items.Count == 4, "native tree did not reveal its current grandchild and siblings");
            Press(ConsoleKey.LeftArrow);
            Check(Selected() == branch, "native tree left did not target the correct parent");
            Press(ConsoleKey.Enter);
            // Cooperative shared FUMO session: switching to an idle sibling/parent held by another client succeeds cleanly.
            await WaitFor(v => v.Session == branch);
            Check(ui.View().Lines.Contains(new TuiLine("user", "child only")), "tree switch did not load branch history");

            await OpenTree();
            Press(ConsoleKey.LeftArrow); Press(ConsoleKey.LeftArrow);
            Press(ConsoleKey.LeftArrow); Press(ConsoleKey.LeftArrow);
            Check(ui.View().Overlay!.Items.Single().Value == root, "collapsing the root left hidden descendants selectable");
            Type(sibling);
            Check(Selected() == sibling && ui.View().Overlay!.Items.Count == 1, "full ID did not find a folded sibling");
            Press(ConsoleKey.Enter);
            await WaitFor(v => v.Session == sibling);
            Check(ui.View().Lines.Contains(new TuiLine("user", "first")) && ui.View().Lines.All(l => l.Text != "child only"),
                "Enter resumed the wrong same-name branch or transcript");

            // Archive all other sessions in this store -> /resume automatically surfaces readable archived sessions
            // under a group header and skips the group header with Up/Down arrows + supports Tab toggle to /resume all.
            var metadata = new DesktopMetadataStore(new AppDataLayout(dataRoot));
            var archivedIds = new List<string>();
            foreach (var rec in metadata.ListAllSessions())
            {
                if (rec.Id == ui.View().Session) continue;
                archivedIds.Add(rec.Id);
                SessionPresentation.Save(metadata, rec.Id,
                    SessionPresentation.Load(metadata, rec.Id) with { Archived = true });
            }
            try
            {
                Type("/resume"); Press(ConsoleKey.Enter, ctrl: true);
                await WaitFor(v => v.Overlay?.Title == "恢复会话与分支树");
                var resumePanel = ui.View().Overlay!;
                Check(resumePanel.Items.Any(i => FuiChoiceGroups.IsGroup(i) && i.Label.Contains("已归档会话", StringComparison.Ordinal)),
                    "/resume surfaces archived sessions automatically when no other active session exists");
                Check(Selected() != ui.View().Session && !FuiChoiceGroups.IsGroup(resumePanel.Items[resumePanel.Selected]),
                    "/resume auto-selects the first selectable archived session instead of getting stuck on current or header");
                var beforeUp = Selected();
                Press(ConsoleKey.UpArrow);
                Check(Selected() == ui.View().Session && Selected() != beforeUp,
                    "UpArrow in /resume moves cleanly past the archived group header to current session");
                Press(ConsoleKey.DownArrow);
                Check(Selected() == beforeUp,
                    "DownArrow in /resume skips the archived group header back to the archived session");
                Press(ConsoleKey.Tab);
                await WaitFor(v => v.Overlay?.Title == "恢复会话（全部项目含空/归档）");
                Press(ConsoleKey.Tab);
                await WaitFor(v => v.Overlay?.Title == "恢复会话与分支树");
                Press(ConsoleKey.Escape);
            }
            finally
            {
                foreach (var recId in archivedIds)
                    SessionPresentation.Save(metadata, recId,
                        SessionPresentation.Load(metadata, recId) with { Archived = false });
            }

            // Cached /resume summary invalidates cleanly when a session log grows or becomes corrupted.
            Type("/resume"); Press(ConsoleKey.Enter, ctrl: true);
            await WaitFor(v => v.Overlay?.Title == "恢复会话与分支树");
            var beforeCountChoice = ui.View().Overlay!.Items.First(i => i.Value == grandchild.Id);
            Check(beforeCountChoice.Detail is not null && beforeCountChoice.Detail.Contains("条消息", StringComparison.Ordinal),
                "/resume fast inspector reports message count for valid session");
            Press(ConsoleKey.Escape);

            var grandchildPath = NativeSessionFactory.SessionFilePath(new AppDataLayout(dataRoot), metadata.GetSession(grandchild.Id).ProjectId, grandchild.Id);
            var originalBytes = File.ReadAllBytes(grandchildPath);
            try
            {
                File.AppendAllText(grandchildPath, "{ corrupt tail\n");
                Type("/resume all"); Press(ConsoleKey.Enter, ctrl: true);
                await WaitFor(v => v.Overlay?.Title == "恢复会话（全部项目含空/归档）");
                var corruptedChoice = ui.View().Overlay!.Items.First(i => i.Value == grandchild.Id);
                Check(corruptedChoice.Detail is not null && corruptedChoice.Detail.Contains("历史不可读", StringComparison.Ordinal),
                    "/resume summary cache invalidates when underlying log changes and still flags corruption");
                Press(ConsoleKey.Escape);
            }
            finally
            {
                File.WriteAllBytes(grandchildPath, originalBytes);
            }
        }
        finally { await ui.FinishAsync(); }
    }

    private sealed class CountingExtension : IExtension
    {
        public const string Id = "fixture.counting";
        public int Starts, Stops;
        public Task ActivateAsync(IExtensionScope scope, CancellationToken ct = default)
        {
            Starts++;
            scope.AddTools(ExtensionToolScopeExtensions.Tool(
                "fixture_plugin_tool", "runtime fixture", "{}",
                (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "fixture"))));
            scope.OnDispose(() => Stops++);
            return Task.CompletedTask;
        }
    }
}
