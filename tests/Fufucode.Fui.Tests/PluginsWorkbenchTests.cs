using System.Text.Json;
using System.Threading.Channels;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using Fufucode.Daemon;
using static Fufucode.Fui.Tests.RuntimeTests;

namespace Fufucode.Fui.Tests;

internal static class PluginsWorkbenchTests
{
    public static async Task RunAsync()
    {
        await GroupingHonestyAndLayoutAsync();
        await InteractiveLifecycleAndResetAsync();
        await DeclarativeSettingsAndDataPanelsAsync();
        await ExtensionInteractionHeadlessAndAttachedAsync();
        await UnavailableSessionDegradesHonestlyAsync();
    }

    private static async Task GroupingHonestyAndLayoutAsync()
    {
        var root = NewTempDir("ext-group");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var extRoot = root.CreateSubdirectory("ext").FullName;
        var project = root.CreateSubdirectory("proj").FullName;
        var originalData = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var originalExt = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);

        var activeExt = new FixtureExtension("fixture_active_tool");
        var disabledExt = new FixtureExtension("fixture_disabled_tool");
        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["fixture.active"] = () => [activeExt],
            ["fixture.disabled"] = () => [disabledExt],
        };
        FumoClientRuntime.ExtensionFactoriesForTesting = factories;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            // 1. Active headless extension
            WriteManifest(Path.Combine(extRoot, "active"), "fixture.active", "活跃扩展", "1.0.0", enabledByDefault: true);
            // 2. Desktop-only extension (faces.app only, no fumo)
            WriteDesktopOnlyManifest(Path.Combine(extRoot, "desktop-only"), "fixture.desktop", "桌面专享扩展", "1.0.0", enabledByDefault: true);
            // 3. Disabled extension
            WriteManifest(Path.Combine(extRoot, "disabled"), "fixture.disabled", "已停用扩展", "1.0.0", enabledByDefault: false);
            // 4. Load-error extension (enabled, missing fumo dll, no factory)
            WriteManifest(Path.Combine(extRoot, "broken"), "fixture.broken", "故障扩展", "1.0.0", enabledByDefault: true, fumo: "MissingBroken.dll");
            // 5. Invalid manifest (scan error)
            var badDir = Directory.CreateDirectory(Path.Combine(extRoot, "bad-manifest")).FullName;
            File.WriteAllText(Path.Combine(badDir, "manifest.json"), """{"sdk":1,"id":"legacy.bad"}""");

            new DesktopMetadataStore(layout).GetOrCreateProject(project);
            await using var host = await HostRuntime.StartAsync(
                new(layout) { ExtensionRoots = [extRoot], ExtensionFactories = factories }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                await CommandAsync(ui, "/extensions", v => v.Overlay is { Kind: FuiOverlayKind.Extensions }, ct);
                var overlay = ui.View().Overlay!;
                var items = overlay.Items;

                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("已启用 · ", StringComparison.Ordinal)),
                    "missing '已启用' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("仅桌面端 · ", StringComparison.Ordinal)),
                    "missing '仅桌面端' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("已停用 · ", StringComparison.Ordinal)),
                    "missing '已停用' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("加载异常 · ", StringComparison.Ordinal)),
                    "missing '加载异常' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("清单异常 · ", StringComparison.Ordinal)),
                    "missing '清单异常' group header");

                var activeItem = items.Single(c => c.Value == "fixture.active");
                Check(activeItem.Label.Contains("已启用", StringComparison.Ordinal) && !activeItem.Label.Contains("仅桌面端", StringComparison.Ordinal),
                    "fixture.active should be enabled in FUI");

                var desktopItem = items.Single(c => c.Value == "fixture.desktop");
                Check(desktopItem.Label.Contains("仅桌面端", StringComparison.Ordinal) &&
                      desktopItem.Detail!.Contains("仅桌面端", StringComparison.Ordinal),
                    "faces.app-only extension must be labelled 仅桌面端");

                var disabledItem = items.Single(c => c.Value == "fixture.disabled");
                Check(disabledItem.Label.Contains("已停用", StringComparison.Ordinal),
                    "fixture.disabled should be labelled 已停用");

                var brokenItem = items.Single(c => c.Value == "fixture.broken");
                Check(brokenItem.Label.Contains("加载异常", StringComparison.Ordinal) &&
                      !string.IsNullOrWhiteSpace(brokenItem.Detail) &&
                      brokenItem.Detail.Contains("异常", StringComparison.Ordinal),
                    "fixture.broken load failure not surfaced");

                // Layout arrangement check (wide split view + narrow view)
                var termLayout = new TerminalLayout();
                var wide = termLayout.Arrange(ui.View(), 110, 32);
                Check(wide.Rows.Any(r => r.Text.Contains("扩展 · 详情", StringComparison.Ordinal)),
                    "wide /extensions picker did not paint detail header");
                var narrow = termLayout.Arrange(ui.View(), 60, 20);
                Check(narrow.Rows.All(r => TerminalText.Width(r.Text) < 60),
                    "narrow /extensions layout overflowed terminal width");

                // Filter via /ext <keyword> alias
                Press(ui, ConsoleKey.Escape);
                await CommandAsync(ui, "/ext fixture.desktop", v => v.Overlay is { Kind: FuiOverlayKind.Extensions }, ct);
                Check(ui.View().Overlay!.Query == "fixture.desktop" &&
                      ui.View().Overlay!.Items.Any(c => c.Value == "fixture.desktop"),
                    "/ext <filter> did not pre-filter extensions");
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            FumoClientRuntime.ExtensionFactoriesForTesting = null;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalData);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, originalExt);
            root.Delete(recursive: true);
        }
    }

    private static async Task InteractiveLifecycleAndResetAsync()
    {
        var root = NewTempDir("ext-lifecycle");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var extRoot = root.CreateSubdirectory("ext").FullName;
        var project = root.CreateSubdirectory("proj").FullName;
        var originalData = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var originalExt = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);

        var liveExt = new FixtureExtension("ext_tool_live", hasSettings: true);
        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["fixture.live"] = () => [liveExt],
        };
        FumoClientRuntime.ExtensionFactoriesForTesting = factories;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(Path.Combine(extRoot, "live"), "fixture.live", "动态扩展", "1.0.0", enabledByDefault: false);
            new DesktopMetadataStore(layout).GetOrCreateProject(project);
            await using var host = await HostRuntime.StartAsync(
                new(layout) { ExtensionRoots = [extRoot], ExtensionFactories = factories }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                // 1. Open detail of disabled extension -> offers 启用
                await CommandAsync(ui, "/extensions info fixture.live",
                    v => v.Overlay is { Kind: FuiOverlayKind.Extensions } && v.Overlay.Title.Contains("fixture.live", StringComparison.Ordinal), ct);
                Check(ui.View().Overlay!.Items.Any(c => c.Value == "action:enable") &&
                      ui.View().Overlay!.Items.All(c => c.Value != "action:disable"),
                    "disabled extension should offer 启用");

                // 2. Interactive enable -> activates extension, registers tools + settings, refreshes catalog
                await SelectAndAcceptAsync(ui, "action:enable",
                    v => v.Overlay?.Items.Any(c => c.Value == "action:disable") == true, ct);
                Check(session.Extensions.IsActive("fixture.live"), "interactive enable did not activate extension");
                await WaitForCatalogAsync(session, catalog => catalog.Capabilities.Any(c => c.ChoiceValue == "ext_tool_live"),
                    ct, "tool catalog not refreshed after extension enable");
                Check(ui.View().Overlay!.Items.Any(c => c.Value == "action:reset"),
                    "explicitly enabled extension should offer 恢复默认");

                // 3. Interactive disable -> revokes tools + settings immediately
                await SelectAndAcceptAsync(ui, "action:disable",
                    v => v.Overlay?.Items.Any(c => c.Value == "action:enable") == true, ct);
                Check(!session.Extensions.IsActive("fixture.live"), "interactive disable did not stop extension");
                await WaitForCatalogAsync(session, catalog => catalog.Capabilities.All(c => c.ChoiceValue != "ext_tool_live"),
                    ct, "disabled extension tool remained active in catalog");

                // 4. Direct /extensions enable, disable, reset, rescan commands
                Press(ui, ConsoleKey.Escape);
                var countBeforeEnable = ui.View().Lines.Count;
                await CommandAsync(ui, "/extensions enable fixture.live",
                    v => v.Lines.Count > countBeforeEnable &&
                         v.Lines.Skip(countBeforeEnable).Any(l => l.Kind == "info" && l.Text.Contains("已启用", StringComparison.Ordinal) && l.Text.Contains("fixture.live", StringComparison.Ordinal)), ct);
                Check(session.Extensions.IsActive("fixture.live"), "/extensions enable did not re-enable extension");

                await CommandAsync(ui, "/extensions reset fixture.live",
                    v => v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("已恢复默认", StringComparison.Ordinal) && l.Text.Contains("fixture.live", StringComparison.Ordinal)), ct);
                Check(!session.Extensions.IsActive("fixture.live") && session.Extensions.State.Explicit("fixture.live") is null,
                    "/extensions reset did not restore default disabled state");

                await CommandAsync(ui, "/extensions rescan",
                    v => v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("已重新扫描扩展目录", StringComparison.Ordinal)), ct);
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            FumoClientRuntime.ExtensionFactoriesForTesting = null;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalData);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, originalExt);
            root.Delete(recursive: true);
        }
    }

    private static async Task DeclarativeSettingsAndDataPanelsAsync()
    {
        var root = NewTempDir("ext-declarative");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var extRoot = root.CreateSubdirectory("ext").FullName;
        var project = root.CreateSubdirectory("proj").FullName;
        var originalData = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var originalExt = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);

        var ext = new DeclarativeExtension();
        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["fixture.declarative"] = () => [ext],
        };
        FumoClientRuntime.ExtensionFactoriesForTesting = factories;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(Path.Combine(extRoot, "declarative"), "fixture.declarative", "声明式扩展", "1.0.0", enabledByDefault: true);
            new DesktopMetadataStore(layout).GetOrCreateProject(project);

            await using var host = await HostRuntime.StartAsync(
                new(layout) { ExtensionRoots = [extRoot], ExtensionFactories = factories }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                await CommandAsync(ui, "/extensions info fixture.declarative",
                    v => v.Overlay?.Title.Contains("fixture.declarative", StringComparison.Ordinal) == true, ct);

                // 1. Toggle: instant flip + refresh (Enter flips false->true, Space flips true->false->true)
                Check(ext.BoolFlag == false, "initial toggle false");
                await SelectAndAcceptAsync(ui, "setting:demo.enabled",
                    _ => ext.BoolFlag == true &&
                         ui.View().Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("开", StringComparison.Ordinal)) == true,
                    ct);
                Key(ui, ConsoleKey.Spacebar);
                await WaitForAsync(ui, v =>
                    !ext.BoolFlag &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("关", StringComparison.Ordinal)) == true,
                    ct, "spacebar toggle off");
                Key(ui, ConsoleKey.Spacebar);
                await WaitForAsync(ui, v =>
                    ext.BoolFlag &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("开", StringComparison.Ordinal)) == true,
                    ct, "spacebar toggle on");

                // 2. Choice: open choice picker -> select -> WriteValueAsync + refresh
                await SelectAndAcceptAsync(ui, "setting:demo.mode",
                    v => v.Overlay?.Title.Contains("模式", StringComparison.Ordinal) == true, ct);
                await SelectAndAcceptAsync(ui, "fast",
                    _ => ext.ModeValue == "fast" &&
                         ui.View().Overlay?.Title.Contains("fixture.declarative", StringComparison.Ordinal) == true &&
                         ui.View().Overlay!.Items.Any(c => c.Value == "setting:demo.mode" && c.Label.Contains("fast", StringComparison.Ordinal)),
                    ct);

                // 3. Number: non-numeric & out-of-range -> clean error without crash, valid input -> updates
                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:extension-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "abc");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("需要有效数值", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("fixture.declarative", StringComparison.Ordinal) == true, ct);
                Check(ext.LimitValue == 10, "non-numeric input mutated extension setting");

                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:extension-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "999");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("不能大于", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("fixture.declarative", StringComparison.Ordinal) == true, ct);
                Check(ext.LimitValue == 10, "out-of-range number mutated extension setting");

                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:extension-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "25");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    ext.LimitValue == 25 &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.limit" && c.Label.Contains("25", StringComparison.Ordinal)) == true, ct);

                // 4. Text: extension validation error handled cleanly, valid text updates
                await SelectAndAcceptAsync(ui, "setting:demo.label",
                    _ => ui.ActiveDialog?.Id == "dialog:extension-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "bad");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("禁止使用保留词", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("fixture.declarative", StringComparison.Ordinal) == true, ct);
                Check(ext.LabelValue == "init", "rejected text mutated extension setting");

                await SelectAndAcceptAsync(ui, "setting:demo.label",
                    _ => ui.ActiveDialog?.Id == "dialog:extension-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "ready");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    ext.LabelValue == "ready" &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.label" && c.Label.Contains("ready", StringComparison.Ordinal)) == true, ct);

                // 5. Declarative Data Panel: live snapshot metrics + rows + action execution + notice + refresh
                await SelectAndAcceptAsync(ui, "panel:status",
                    v => v.Overlay?.Items.Any(c => c.Value == "metric:0" && c.Label.Contains("0", StringComparison.Ordinal)) == true, ct);
                Check(ui.View().Overlay!.Items.Any(c => c.Value == "row:0" && c.Label.Contains("row-initial", StringComparison.Ordinal)),
                    "initial data panel row missing");

                await SelectAndAcceptAsync(ui, "action:bump",
                    v => v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("已递增至 1", StringComparison.Ordinal)) &&
                         v.Overlay?.Items.Any(c => c.Value == "metric:0" && c.Label.Contains("1", StringComparison.Ordinal)) == true &&
                         v.Overlay.Items.Any(c => c.Value == "row:0" && c.Label.Contains("row-1", StringComparison.Ordinal)),
                    ct);
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            FumoClientRuntime.ExtensionFactoriesForTesting = null;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalData);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, originalExt);
            root.Delete(recursive: true);
        }
    }

    private static async Task ExtensionInteractionHeadlessAndAttachedAsync()
    {
        var root = NewTempDir("ext-interaction");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var extRoot = root.CreateSubdirectory("ext").FullName;
        var project = root.CreateSubdirectory("proj").FullName;
        var originalData = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        var originalExt = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);
        Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, extRoot);

        var ext = new InteractionCaptureExtension();
        var factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["fixture.interaction"] = () => [ext],
        };
        FumoClientRuntime.ExtensionFactoriesForTesting = factories;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(Path.Combine(extRoot, "interaction"), "fixture.interaction", "交互扩展", "1.0.0", enabledByDefault: true);
            new DesktopMetadataStore(layout).GetOrCreateProject(project);

            await using var host = await HostRuntime.StartAsync(
                new(layout) { ExtensionRoots = [] }, ct);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var interaction = ext.CapturedInteraction
                ?? throw new InvalidOperationException("ExtensionContext.Interaction was null");

            // 1. Headless / detached: fails closed immediately with null / false
            Check(await interaction.SelectAsync("选择", ["a", "b"], ct) is null, "headless SelectAsync must fail closed to null");
            Check(!await interaction.ConfirmAsync("确认", "继续?", ct), "headless ConfirmAsync must fail closed to false");
            Check(await interaction.InputAsync("输入", ct: ct) is null, "headless InputAsync must fail closed to null");
            Check(await interaction.EditAsync("编辑", "prefill", ct) is null, "headless EditAsync must fail closed to null");
            interaction.Notify("headless-ignored", NoticeLevel.Warning);
            interaction.SetStatus("k", "v");

            // 2. Attached to TuiController: routes all 6 primitives cleanly
            var ui = new TuiController(session, ct, layout.Root);
            var termLayout = new TerminalLayout();

            // SelectAsync
            var selectTask = interaction.SelectAsync("选择目标", ["alpha", "beta", "gamma"], ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            var fSel = termLayout.Arrange(ui.View(), 100, 24);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, fSel);
            var betaHit = fSel.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.RadioOption && h.Action == "beta");
            Click(ui, fSel, betaHit.StartCol, betaHit.Row);
            Key(ui, ConsoleKey.Enter);
            Check(await selectTask == "beta", "SelectAsync did not return chosen option");

            // ConfirmAsync (accept & cancel)
            var confirmYes = interaction.ConfirmAsync("确认操作", "允许写入？", ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            Key(ui, ConsoleKey.Enter);
            Check(await confirmYes, "ConfirmAsync Enter did not return true");

            var confirmNo = interaction.ConfirmAsync("确认操作", "允许写入？", ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            Key(ui, ConsoleKey.Escape);
            Check(!await confirmNo, "ConfirmAsync Esc did not return false");

            // InputAsync
            var inputTask = interaction.InputAsync("输入名称", "name", "init", ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            Type(ui, "-v2");
            Key(ui, ConsoleKey.Enter);
            Check(await inputTask == "init-v2", "InputAsync did not return edited text");

            // EditAsync (multiline)
            var editTask = interaction.EditAsync("编辑片段", "L1", ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            Key(ui, ConsoleKey.Enter);
            Type(ui, "L2");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Check(await editTask == "L1\nL2", "EditAsync did not return multiline text");

            // Notify + SetStatus
            interaction.Notify("扩展提示", NoticeLevel.Info);
            interaction.Notify("扩展告警", NoticeLevel.Warning);
            interaction.Notify("扩展失败", NoticeLevel.Error);
            interaction.SetStatus("demo", "演示状态");
            await WaitForAsync(ui, v =>
                v.Lines.Any(l => l.Kind == "info" && l.Text == "扩展提示") &&
                v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("[警告] 扩展告警", StringComparison.Ordinal)) &&
                v.Lines.Any(l => l.Kind == "error" && l.Text == "扩展失败") &&
                v.StatusSegments is { Count: > 0 } segs && segs[0].Contains("演示状态", StringComparison.Ordinal), ct);

            interaction.SetStatus("demo", null);
            await WaitForAsync(ui, v =>
                v.StatusSegments is null or { Count: 0 } || !v.StatusSegments[0].Contains("演示状态", StringComparison.Ordinal), ct);

            // Pending dialog fails closed when TuiController finishes / detaches
            var pendingConfirm = interaction.ConfirmAsync("挂起确认", "即将退出", ct);
            await WaitForAsync(ui, _ => ui.ActiveDialog is not null, ct);
            await ui.FinishAsync();
            Check(!await pendingConfirm, "pending ConfirmAsync did not fail closed on FinishAsync");

            // After FinishAsync, subsequent calls fail closed again
            Check(await interaction.InputAsync("已分离", ct: ct) is null,
                "detached interaction after FinishAsync did not fail closed");
        }
        finally
        {
            FumoClientRuntime.ExtensionFactoriesForTesting = null;
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalData);
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, originalExt);
            root.Delete(recursive: true);
        }
    }

    private static async Task WaitForCatalogAsync(FumoTuiSession session, Func<FuiRuntimeCatalog, bool> predicate,
        CancellationToken ct, string message)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var catalog = await session.ReadRuntimeCatalogAsync(ct);
            if (predicate(catalog)) return;
            await Task.Delay(50, ct);
        }
        throw new InvalidOperationException(message);
    }

    private static async Task UnavailableSessionDegradesHonestlyAsync()
    {
        var ui = new TuiController(new BareSession(), CancellationToken.None);
        try
        {
            await CommandAsync(ui, "/extensions", v => v.Overlay is { Kind: FuiOverlayKind.Extensions }, CancellationToken.None);
            var empty = ui.View().Overlay!;
            Check(empty.Items.Count == 0 && empty.Message == FuiExtensionsWorkbench.EmptyUnavailable,
                "/extensions without IFuiExtensionSession did not show honest empty state");
            Press(ui, ConsoleKey.Escape);

            await CommandAsync(ui, "/extensions enable fixture.any",
                v => v.Lines.Any(l => l.Kind == "error" && l.Text == FuiExtensionsWorkbench.EmptyUnavailable),
                CancellationToken.None);
        }
        finally { await ui.FinishAsync(); }
    }

    private static void WriteManifest(string dir, string id, string name, string version, bool enabledByDefault, string? fumo = null)
    {
        Directory.CreateDirectory(dir);
        var dll = fumo ?? $"{id}.dll";
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
        {
            sdk = 2,
            id,
            name,
            version,
            category = "tool",
            enabledByDefault,
            fumo = dll,
        }));
    }

    private static void WriteDesktopOnlyManifest(string dir, string id, string name, string version, bool enabledByDefault)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
        {
            sdk = 2,
            id,
            name,
            version,
            category = "workspace",
            enabledByDefault,
            faces = new { app = "DesktopOnly.dll" },
        }));
    }

    private static DirectoryInfo NewTempDir(string prefix)
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } root
            ? root
            : Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(baseDir, $"{prefix}-{Guid.NewGuid():N}"));
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text)
            ui.Key(new(ch, (ConsoleKey)0, false, false, false), 24, 0, 12);
    }

    private static void Key(TuiController ui, ConsoleKey key, bool ctrl = false) =>
        ui.Key(new('\0', key, false, false, ctrl), 24, 0, 12);

    private static void Press(TuiController ui, ConsoleKey key) =>
        Key(ui, key);

    private static void Click(TuiController ui, TerminalFrame frame, int chatCol, int row)
    {
        var absCol = (frame.Mouse?.ChatOffsetX ?? 0) + chatCol;
        var ev = new MouseEvent(0, absCol, row, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(frame.Mouse, ev);
        ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
        var rel = new MouseEvent(0, absCol, row, true, MouseWheel.None, false, false);
        ui.Mouse(rel, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
    }

    private static async Task CommandAsync(
        TuiController ui,
        string command,
        Func<TuiView, bool> predicate,
        CancellationToken ct)
    {
        Type(ui, command);
        Key(ui, ConsoleKey.Enter, ctrl: true);
        await WaitForAsync(ui, predicate, ct, command);
    }

    private static async Task SelectAndAcceptAsync(
        TuiController ui,
        string choiceValue,
        Func<TuiView, bool> predicate,
        CancellationToken ct)
    {
        var items = ui.View().Overlay?.Items ?? [];
        var idx = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Value, choiceValue, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }
        Check(idx >= 0, $"choice '{choiceValue}' not found in picker '{ui.View().Overlay?.Title}'");
        var layout = new TerminalLayout();
        var frame = layout.Arrange(ui.View(), 110, 30);
        ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, frame);
        for (var guard = 0; guard < items.Count + 4 && ui.View().Overlay?.Selected != idx; guard++)
        {
            var dir = (ui.View().Overlay?.Selected ?? 0) < idx ? ConsoleKey.DownArrow : ConsoleKey.UpArrow;
            Key(ui, dir);
        }
        Check(ui.View().Overlay?.Selected == idx, $"failed to select '{choiceValue}'");
        Key(ui, ConsoleKey.Enter);
        await WaitForAsync(ui, predicate, ct, choiceValue);
    }

    private static async Task WaitForAsync(
        TuiController ui,
        Func<TuiView, bool> predicate,
        CancellationToken ct,
        string? context = null)
    {
        for (var i = 0; i < 600; i++)
        {
            ct.ThrowIfCancellationRequested();
            ui.Update();
            var view = ui.View();
            if (predicate(view)) return;
            await Task.Delay(5, ct);
        }
        throw new TimeoutException($"timed out waiting for '{context ?? "condition"}' (status={ui.View().Status})");
    }

    private sealed class BareSession : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => "/bare";
        public string Id => "bare";
        public string? Model => null;
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixtureExtension(string toolName, bool hasSettings = false) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddTools(ExtensionToolScopeExtensions.Tool(
                toolName, "fixture tool", "{}",
                (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok"))));
            if (hasSettings)
            {
                var enabled = true;
                scope.AddSettings(new ExtensionSettingsSection(
                    "fx",
                    "夹具设置",
                    [
                        new ExtensionSettingField("flag", "开关", ExtensionSettingKind.Toggle,
                            () => enabled ? "true" : "false",
                            (v, _) => { enabled = v == "true"; return ValueTask.CompletedTask; })
                    ]));
            }
            return Task.CompletedTask;
        }
    }

    private sealed class DeclarativeExtension : IExtension
    {
        public bool BoolFlag;
        public string ModeValue = "auto";
        public int LimitValue = 10;
        public string LabelValue = "init";
        public int ActionCount;

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddSettings(new ExtensionSettingsSection(
                "demo",
                "声明式设置",
                [
                    new ExtensionSettingField("enabled", "自动记录", ExtensionSettingKind.Toggle,
                        () => BoolFlag ? "true" : "false",
                        (v, _) => { BoolFlag = string.Equals(v, "true", StringComparison.OrdinalIgnoreCase); return ValueTask.CompletedTask; }),
                    new ExtensionSettingField("mode", "模式", ExtensionSettingKind.Choice,
                        () => ModeValue,
                        (v, _) => { ModeValue = v; return ValueTask.CompletedTask; },
                        Choices: ["auto", "fast", "strict"]),
                    new ExtensionSettingField("limit", "上限", ExtensionSettingKind.Number,
                        () => LimitValue.ToString(),
                        (v, _) => { LimitValue = int.Parse(v); return ValueTask.CompletedTask; },
                        Min: 1, Max: 100, Step: 5),
                    new ExtensionSettingField("label", "标签", ExtensionSettingKind.Text,
                        () => LabelValue,
                        (v, _) =>
                        {
                            if (string.Equals(v, "bad", StringComparison.OrdinalIgnoreCase))
                                throw new ArgumentException("禁止使用保留词 bad。");
                            LabelValue = v;
                            return ValueTask.CompletedTask;
                        })
                ]));

            scope.AddPanel(new ExtensionPanel(
                "status",
                "状态指标",
                () => new ExtensionPanelSnapshot(
                    "实时状态",
                    [new ExtensionPanelMetric("计数", ActionCount.ToString())],
                    [ActionCount == 0 ? "row-initial" : $"row-{ActionCount}"],
                    [
                        new ExtensionPanelAction("bump", "递增计数", _ =>
                        {
                            ActionCount++;
                            return ValueTask.FromResult($"已递增至 {ActionCount}");
                        })
                    ])));

            return Task.CompletedTask;
        }
    }

    private sealed class InteractionCaptureExtension : IExtension
    {
        public IExtensionInteraction? CapturedInteraction { get; private set; }

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            CapturedInteraction = scope.Context.Interaction;
            return Task.CompletedTask;
        }
    }
}
