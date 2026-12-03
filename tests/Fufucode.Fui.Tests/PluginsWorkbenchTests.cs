using System.Threading.Channels;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;
using static Fufucode.Fui.Tests.RuntimeTests;

namespace Fufucode.Fui.Tests;

internal static class PluginsWorkbenchTests
{
    public static async Task RunAsync()
    {
        await GroupingHonestyAndLayoutAsync();
        await InteractiveLifecycleAndBuiltinProtectionAsync();
        await DeclarativeSettingsAndDataPanelsAsync();
        await PluginInteractionHeadlessAndAttachedAsync();
        await UnavailableSessionDegradesHonestlyAsync();
    }

    private static async Task GroupingHonestyAndLayoutAsync()
    {
        var root = NewTempDir("plugins-group");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var project = root.CreateSubdirectory("proj").FullName;
        var originalRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);

        var activePlugin = new FixturePlugin("tool.memory", "fixture_mem_tool");
        var disabledPlugin = new FixturePlugin("tool.sketch", "fixture_sketch_tool");
        var installablePlugin = new FixturePlugin("agent.browser-use", "fixture_browser_tool");

        PluginPackageManager.RegisterPackageFactory(activePlugin.Id, () => activePlugin);
        PluginPackageManager.RegisterPackageFactory(disabledPlugin.Id, () => disabledPlugin);
        PluginPackageManager.RegisterPackageFactory(installablePlugin.Id, () => installablePlugin);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            // 1. Enabled headless plugin (tool.memory)
            WriteManifest(layout.PluginDirectory("tool.memory"), "tool.memory", "1.0.0");
            // 2. Host-view-only plugin (skin.aero: adapters only, no entryAssembly)
            var skinDir = Directory.CreateDirectory(layout.PluginDirectory("skin.aero"));
            File.WriteAllText(Path.Combine(skinDir.FullName, "manifest.json"),
                """{"id":"skin.aero","version":"1.0.0","adapters":{"avalonia":"SkinAero.dll"}}""");
            File.WriteAllBytes(Path.Combine(skinDir.FullName, "SkinAero.dll"), []);
            // 3. Disabled plugin (tool.sketch)
            WriteManifest(layout.PluginDirectory("tool.sketch"), "tool.sketch", "1.0.0");
            // 4. Load-error plugin (workspace.library: installed + enabled, missing entryAssembly dll)
            var brokenDir = Directory.CreateDirectory(layout.PluginDirectory("workspace.library"));
            File.WriteAllText(Path.Combine(brokenDir.FullName, "manifest.json"),
                """{"id":"workspace.library","version":"1.0.0","entryAssembly":"MissingLibrary.dll"}""");
            // 5. Installable uninstalled plugin (agent.browser-use: payload in distribution/)
            WriteManifest(Path.Combine(layout.Root, "distribution", "agent.browser-use"), "agent.browser-use", "1.0.0");

            var stateStore = new PluginStateStore(layout);
            stateStore.Install("tool.memory");
            stateStore.Install("skin.aero");
            stateStore.Install("tool.sketch");
            stateStore.SetEnabled("tool.sketch", false);
            stateStore.Install("workspace.library");

            // Ensure project trust doesn't prompt and open session
            new DesktopMetadataStore(layout).GetOrCreateProject(project);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                await CommandAsync(ui, "/plugins", v => v.Overlay is { Kind: FuiOverlayKind.Plugins }, ct);
                var overlay = ui.View().Overlay!;
                var items = overlay.Items;

                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("已启用 · ", StringComparison.Ordinal) && !c.Label.Contains("仅桌面端", StringComparison.Ordinal)),
                    "missing '已启用' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("已启用 · 仅桌面端 · ", StringComparison.Ordinal)),
                    "missing '已启用 · 仅桌面端' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("已停用 · ", StringComparison.Ordinal)),
                    "missing '已停用' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("未安装 · ", StringComparison.Ordinal)),
                    "missing '未安装' group header");
                Check(items.Any(c => FuiChoiceGroups.IsGroup(c) && c.Label.StartsWith("加载异常 · ", StringComparison.Ordinal)),
                    "missing '加载异常' group header");

                var coreItem = items.Single(c => c.Value == "core.csharp");
                Check(coreItem.Label.Contains("已启用 · 核心内置", StringComparison.Ordinal),
                    "core.csharp not labelled as builtin");

                var memItem = items.Single(c => c.Value == "tool.memory");
                Check(memItem.Label.Contains("已启用", StringComparison.Ordinal) && !memItem.Label.Contains("仅桌面端", StringComparison.Ordinal),
                    "tool.memory should be enabled in FUI");

                var skinItem = items.Single(c => c.Value == "skin.aero");
                Check(skinItem.Label.Contains("已启用 · 仅桌面端", StringComparison.Ordinal) &&
                      skinItem.Detail!.Contains("仅桌面端", StringComparison.Ordinal),
                    "adapter-only skin.aero must be labelled 仅桌面端");

                var sketchItem = items.Single(c => c.Value == "tool.sketch");
                Check(sketchItem.Label.Contains("已停用", StringComparison.Ordinal),
                    "tool.sketch should be labelled 已停用");

                var browserItem = items.Single(c => c.Value == "agent.browser-use");
                Check(browserItem.Label.Contains("未安装 · 可安装", StringComparison.Ordinal),
                    "agent.browser-use with distribution payload should be labelled 未安装 · 可安装");

                var computerItem = items.Single(c => c.Value == "agent.computer-use");
                Check(computerItem.Label.Contains("未安装 · 缺载荷", StringComparison.Ordinal),
                    "agent.computer-use without payload should be labelled 未安装 · 缺载荷");

                var brokenItem = items.Single(c => c.Value == "workspace.library");
                Check(brokenItem.Label.Contains("加载异常", StringComparison.Ordinal) &&
                      !string.IsNullOrWhiteSpace(brokenItem.Detail) &&
                      brokenItem.Detail.Contains("异常", StringComparison.Ordinal),
                    "workspace.library load failure not surfaced");

                Check(items.All(c => c.Value != "preview.enhanced"),
                    "unoffered LocalBuildOnly plugin preview.enhanced leaked into /plugins");

                // /plugins also honestly marks host-view-only skin.aero as 仅桌面端
                Press(ui, ConsoleKey.Escape);
                await CommandAsync(ui, "/plugins", v => v.Overlay is { Kind: FuiOverlayKind.Plugins }, ct);
                var extSkin = ui.View().Overlay!.Items.Single(c => c.Value == "skin.aero");
                Check(extSkin.Label.Contains("仅桌面端", StringComparison.Ordinal) ||
                      (extSkin.Detail?.Contains("仅桌面端", StringComparison.Ordinal) ?? false),
                    "/plugins did not honestly mark host-view-only plugin in FUI");

                // Layout arrangement check (wide split view + narrow view)
                Press(ui, ConsoleKey.Escape);
                await CommandAsync(ui, "/plugins", v => v.Overlay is { Kind: FuiOverlayKind.Plugins }, ct);
                var termLayout = new TerminalLayout();
                var wide = termLayout.Arrange(ui.View(), 110, 32);
                Check(wide.Rows.Any(r => r.Text.Contains("插件 · 详情", StringComparison.Ordinal)),
                    "wide /plugins picker did not paint detail header");
                var narrow = termLayout.Arrange(ui.View(), 60, 20);
                Check(narrow.Rows.All(r => TerminalText.Width(r.Text) < 60),
                    "narrow /plugins layout overflowed terminal width");

                // Filter via /plugins <keyword> and aliases /ext, /plugin
                Press(ui, ConsoleKey.Escape);
                await CommandAsync(ui, "/ext skin.aero", v => v.Overlay is { Kind: FuiOverlayKind.Plugins }, ct);
                Check(ui.View().Overlay!.Query == "skin.aero" &&
                      ui.View().Overlay!.Items.Any(c => c.Value == "skin.aero"),
                    "/ext <filter> did not pre-filter plugins");
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            PluginPackageManager.UnregisterPackageFactory(activePlugin.Id);
            PluginPackageManager.UnregisterPackageFactory(disabledPlugin.Id);
            PluginPackageManager.UnregisterPackageFactory(installablePlugin.Id);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalRoot);
            root.Delete(recursive: true);
        }
    }

    private static async Task InteractiveLifecycleAndBuiltinProtectionAsync()
    {
        var root = NewTempDir("plugins-lifecycle");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var project = root.CreateSubdirectory("proj").FullName;
        var originalRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);

        var memPlugin = new FixturePlugin("tool.memory", "mem_tool_live", hasSettings: true);
        PluginPackageManager.RegisterPackageFactory(memPlugin.Id, () => memPlugin);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(Path.Combine(layout.Root, "distribution", "tool.memory"), "tool.memory", "1.0.0");
            new DesktopMetadataStore(layout).GetOrCreateProject(project);
            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                // 1. Core builtin protection: no disable/uninstall actions in detail, and direct CLI commands blocked
                await CommandAsync(ui, "/plugins info core.csharp",
                    v => v.Overlay is { Kind: FuiOverlayKind.Plugins } && v.Overlay.Title.Contains("core.csharp", StringComparison.Ordinal), ct);
                var coreActions = ui.View().Overlay!.Items;
                Check(coreActions.All(c => c.Value is not ("action:disable" or "action:uninstall" or "action:install" or "action:update")),
                    "core.csharp exposed forbidden lifecycle buttons");
                Press(ui, ConsoleKey.Escape);

                await CommandAsync(ui, "/plugins disable core.csharp",
                    v => v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("不可禁用", StringComparison.Ordinal)), ct);
                await CommandAsync(ui, "/plugins uninstall core.csharp",
                    v => v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("不可卸载", StringComparison.Ordinal)), ct);

                // 2. Missing-payload plugin: no install action in detail, and /plugins install blocks honestly
                await CommandAsync(ui, "/plugins info agent.computer-use",
                    v => v.Overlay is { Kind: FuiOverlayKind.Plugins } && v.Overlay.Title.Contains("agent.computer-use", StringComparison.Ordinal), ct);
                Check(ui.View().Overlay!.Items.All(c => c.Value != "action:install"),
                    "missing-payload plugin exposed fake install button");
                Press(ui, ConsoleKey.Escape);

                await CommandAsync(ui, "/plugins install agent.computer-use",
                    v => v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("缺少分发载荷", StringComparison.Ordinal)), ct);

                // 3. Interactive install of tool.memory -> enables plugin, registers tools + settings, refreshes catalog
                await CommandAsync(ui, "/plugins tool.memory",
                    v => v.Overlay is { Kind: FuiOverlayKind.Plugins } && v.Overlay.Items.Any(c => c.Value == "tool.memory"), ct);
                Press(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v => v.Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true, ct);
                Check(ui.View().Overlay!.Items.Any(c => c.Value == "action:install") &&
                      ui.View().Overlay!.Items.All(c => c.Value is not ("action:enable" or "action:disable" or "action:uninstall")),
                    "uninstalled installable plugin should offer only 安装");

                await SelectAndAcceptAsync(ui, "action:install",
                    v => v.Overlay?.Items.Any(c => c.Value == "action:disable") == true, ct);
                Check(session.PluginManager.StateStore.IsActive("tool.memory"), "interactive install did not activate plugin");
                var catalogAfterInstall = await session.ReadRuntimeCatalogAsync(ct);
                Check(catalogAfterInstall.Capabilities.Any(c => c.ChoiceValue == "mem_tool_live"),
                    "tool catalog not refreshed after plugin install");
                Check(ui.View().Overlay!.Items.Any(c => c.Value == "action:update") &&
                      ui.View().Overlay!.Items.Any(c => c.Value == "action:uninstall"),
                    "installed plugin detail did not update available actions");

                // 4. Interactive disable -> removes tools + settings immediately
                await SelectAndAcceptAsync(ui, "action:disable",
                    v => v.Overlay?.Items.Any(c => c.Value == "action:enable") == true, ct);
                Check(!session.PluginManager.StateStore.GetState("tool.memory").IsEnabled,
                    "interactive disable did not disable plugin");
                var catalogAfterDisable = await session.ReadRuntimeCatalogAsync(ct);
                Check(catalogAfterDisable.Capabilities.All(c => c.ChoiceValue != "mem_tool_live"),
                    "disabled plugin tool remained active in catalog");

                // 5. Direct /plugins enable and /plugins uninstall commands
                Press(ui, ConsoleKey.Escape);
                await CommandAsync(ui, "/plugins enable tool.memory",
                    v => v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("已启用", StringComparison.Ordinal) && l.Text.Contains("tool.memory", StringComparison.Ordinal)), ct);
                Check(session.PluginManager.StateStore.IsActive("tool.memory"),
                    "/plugins enable did not re-enable plugin");
                var catalogAfterReEnable = await session.ReadRuntimeCatalogAsync(ct);
                Check(catalogAfterReEnable.Capabilities.Any(c => c.ChoiceValue == "mem_tool_live"),
                    "/plugins enable did not restore tool to active catalog");

                await CommandAsync(ui, "/plugins uninstall tool.memory",
                    v => v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("已卸载", StringComparison.Ordinal) && l.Text.Contains("tool.memory", StringComparison.Ordinal)), ct);
                Check(!session.PluginManager.StateStore.GetState("tool.memory").IsInstalled,
                    "/plugins uninstall did not uninstall plugin");
                var catalogAfterUninstall = await session.ReadRuntimeCatalogAsync(ct);
                Check(catalogAfterUninstall.Capabilities.All(c => c.ChoiceValue != "mem_tool_live"),
                    "uninstalled plugin tool remained in active catalog");
            }
            finally { await ui.FinishAsync(); }
        }
        finally
        {
            PluginSettingsRegistry.Unregister("tool.memory");
            PluginDataPanelRegistry.Unregister("tool.memory");
            PluginPackageManager.UnregisterPackageFactory(memPlugin.Id);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalRoot);
            root.Delete(recursive: true);
        }
    }

    private static async Task DeclarativeSettingsAndDataPanelsAsync()
    {
        var root = NewTempDir("plugins-declarative");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var project = root.CreateSubdirectory("proj").FullName;
        var originalRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);

        var plugin = new DeclarativePlugin("tool.memory");
        PluginPackageManager.RegisterPackageFactory(plugin.Id, () => plugin);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(layout.PluginDirectory("tool.memory"), "tool.memory", "1.0.0");
            new PluginStateStore(layout).Install("tool.memory");
            new DesktopMetadataStore(layout).GetOrCreateProject(project);

            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var ui = new TuiController(session, ct, layout.Root);
            try
            {
                await CommandAsync(ui, "/plugins info tool.memory",
                    v => v.Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true, ct);

                // 1. Toggle: instant flip + refresh (Enter flips false->true, Space flips true->false->true)
                Check(plugin.BoolFlag == false, "initial toggle false");
                await SelectAndAcceptAsync(ui, "setting:demo.enabled",
                    _ => plugin.BoolFlag == true &&
                         ui.View().Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("开", StringComparison.Ordinal)) == true,
                    ct);
                Key(ui, ConsoleKey.Spacebar);
                await WaitForAsync(ui, v =>
                    !plugin.BoolFlag &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("关", StringComparison.Ordinal)) == true,
                    ct, "spacebar toggle off");
                Key(ui, ConsoleKey.Spacebar);
                await WaitForAsync(ui, v =>
                    plugin.BoolFlag &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.enabled" && c.Label.Contains("开", StringComparison.Ordinal)) == true,
                    ct, "spacebar toggle on");

                // 2. Choice: open choice picker -> select -> WriteValueAsync + refresh
                await SelectAndAcceptAsync(ui, "setting:demo.mode",
                    v => v.Overlay?.Title.Contains("模式", StringComparison.Ordinal) == true, ct);
                await SelectAndAcceptAsync(ui, "fast",
                    _ => plugin.ModeValue == "fast" &&
                         ui.View().Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true &&
                         ui.View().Overlay!.Items.Any(c => c.Value == "setting:demo.mode" && c.Label.Contains("fast", StringComparison.Ordinal)),
                    ct);

                // 3. Number: non-numeric & out-of-range -> clean error without crash, valid input -> updates
                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:plugin-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "abc");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("需要有效数值", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true, ct);
                Check(plugin.LimitValue == 10, "non-numeric input mutated plugin setting");

                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:plugin-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "999");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("不能大于", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true, ct);
                Check(plugin.LimitValue == 10, "out-of-range number mutated plugin setting");

                await SelectAndAcceptAsync(ui, "setting:demo.limit",
                    _ => ui.ActiveDialog?.Id == "dialog:plugin-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "25");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    plugin.LimitValue == 25 &&
                    v.Overlay?.Items.Any(c => c.Value == "setting:demo.limit" && c.Label.Contains("25", StringComparison.Ordinal)) == true, ct);

                // 4. Text: plugin validation error handled cleanly, valid text updates
                await SelectAndAcceptAsync(ui, "setting:demo.label",
                    _ => ui.ActiveDialog?.Id == "dialog:plugin-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "bad");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    v.Lines.Any(l => l.Kind == "error" && l.Text.Contains("禁止使用保留词", StringComparison.Ordinal)) &&
                    v.Overlay?.Title.Contains("tool.memory", StringComparison.Ordinal) == true, ct);
                Check(plugin.LabelValue == "init", "rejected text mutated plugin setting");

                await SelectAndAcceptAsync(ui, "setting:demo.label",
                    _ => ui.ActiveDialog?.Id == "dialog:plugin-setting", ct);
                Key(ui, ConsoleKey.U, ctrl: true);
                Type(ui, "ready");
                Key(ui, ConsoleKey.Enter);
                await WaitForAsync(ui, v =>
                    plugin.LabelValue == "ready" &&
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
            PluginSettingsRegistry.Unregister("tool.memory");
            PluginDataPanelRegistry.Unregister("tool.memory");
            PluginPackageManager.UnregisterPackageFactory(plugin.Id);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalRoot);
            root.Delete(recursive: true);
        }
    }

    private static async Task PluginInteractionHeadlessAndAttachedAsync()
    {
        var root = NewTempDir("plugins-interaction");
        var layout = new AppDataLayout(Path.Combine(root.FullName, "data"));
        var project = root.CreateSubdirectory("proj").FullName;
        var originalRoot = Environment.GetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable);
        Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, layout.Root);

        var plugin = new InteractionCapturePlugin("tool.memory");
        PluginPackageManager.RegisterPackageFactory(plugin.Id, () => plugin);

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;

            WriteManifest(layout.PluginDirectory("tool.memory"), "tool.memory", "1.0.0");
            new PluginStateStore(layout).Install("tool.memory");
            new DesktopMetadataStore(layout).GetOrCreateProject(project);

            await using var session = await FumoTuiSession.OpenAsync(project, layout.Root, null, false, ct);
            var interaction = plugin.CapturedInteraction
                ?? throw new InvalidOperationException("PluginPackageContext.Interaction was null");

            // 1. Headless / detached: fails closed immediately with null / false
            Check(await interaction.SelectAsync("选择", ["a", "b"], ct) is null, "headless SelectAsync must fail closed to null");
            Check(!await interaction.ConfirmAsync("确认", "继续?", ct), "headless ConfirmAsync must fail closed to false");
            Check(await interaction.InputAsync("输入", ct: ct) is null, "headless InputAsync must fail closed to null");
            Check(await interaction.EditAsync("编辑", "prefill", ct) is null, "headless EditAsync must fail closed to null");
            interaction.Notify("headless-ignored", PluginNoticeLevel.Warning);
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
            interaction.Notify("插件提示", PluginNoticeLevel.Info);
            interaction.Notify("插件告警", PluginNoticeLevel.Warning);
            interaction.Notify("插件失败", PluginNoticeLevel.Error);
            interaction.SetStatus("demo", "演示状态");
            await WaitForAsync(ui, v =>
                v.Lines.Any(l => l.Kind == "info" && l.Text == "插件提示") &&
                v.Lines.Any(l => l.Kind == "info" && l.Text.Contains("[警告] 插件告警", StringComparison.Ordinal)) &&
                v.Lines.Any(l => l.Kind == "error" && l.Text == "插件失败") &&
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
            PluginPackageManager.UnregisterPackageFactory(plugin.Id);
            Environment.SetEnvironmentVariable(AppDataLayout.RootEnvironmentVariable, originalRoot);
            root.Delete(recursive: true);
        }
    }

    private static async Task UnavailableSessionDegradesHonestlyAsync()
    {
        var ui = new TuiController(new BareSession(), CancellationToken.None);
        try
        {
            await CommandAsync(ui, "/plugins", v => v.Overlay is { Kind: FuiOverlayKind.Plugins }, CancellationToken.None);
            var empty = ui.View().Overlay!;
            Check(empty.Items.Count == 0 && empty.Message == FuiPluginsWorkbench.EmptyUnavailable,
                "/plugins without IFuiPluginSession did not show honest empty state");
            Press(ui, ConsoleKey.Escape);

            await CommandAsync(ui, "/plugins enable tool.memory",
                v => v.Lines.Any(l => l.Kind == "error" && l.Text == FuiPluginsWorkbench.EmptyUnavailable),
                CancellationToken.None);
        }
        finally { await ui.FinishAsync(); }
    }

    private static void WriteManifest(string dir, string id, string version)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"),
            $$"""{"id":"{{id}}","version":"{{version}}","entryAssembly":"{{id}}.dll"}""");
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

    private sealed class FixturePlugin(string id, string toolName, bool hasSettings = false) : IPluginPackage
    {
        public string Id { get; } = id;
        public string Version => "1.0.0";

        public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddTools(new SingleToolHandler(toolName));
            if (hasSettings)
            {
                var enabled = true;
                scope.AddSettingsSection(new PluginSettingsSection(
                    Id,
                    "fx",
                    "夹具设置",
                    [
                        new PluginSettingField("flag", "开关", PluginSettingFieldKind.Toggle,
                            () => enabled ? "true" : "false",
                            (v, _) => { enabled = v == "true"; return ValueTask.CompletedTask; })
                    ]));
            }
            return Task.CompletedTask;
        }
    }

    private sealed class DeclarativePlugin(string id) : IPluginPackage
    {
        public string Id { get; } = id;
        public string Version => "1.0.0";
        public bool BoolFlag;
        public string ModeValue = "auto";
        public int LimitValue = 10;
        public string LabelValue = "init";
        public int ActionCount;

        public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddSettingsSection(new PluginSettingsSection(
                Id,
                "demo",
                "声明式设置",
                [
                    new PluginSettingField("enabled", "自动记录", PluginSettingFieldKind.Toggle,
                        () => BoolFlag ? "true" : "false",
                        (v, _) => { BoolFlag = string.Equals(v, "true", StringComparison.OrdinalIgnoreCase); return ValueTask.CompletedTask; }),
                    new PluginSettingField("mode", "模式", PluginSettingFieldKind.Choice,
                        () => ModeValue,
                        (v, _) => { ModeValue = v; return ValueTask.CompletedTask; },
                        Choices: ["auto", "fast", "strict"]),
                    new PluginSettingField("limit", "上限", PluginSettingFieldKind.Number,
                        () => LimitValue.ToString(),
                        (v, _) => { LimitValue = int.Parse(v); return ValueTask.CompletedTask; },
                        Min: 1, Max: 100, Step: 5),
                    new PluginSettingField("label", "标签", PluginSettingFieldKind.Text,
                        () => LabelValue,
                        (v, _) =>
                        {
                            if (string.Equals(v, "bad", StringComparison.OrdinalIgnoreCase))
                                throw new ArgumentException("禁止使用保留词 bad。");
                            LabelValue = v;
                            return ValueTask.CompletedTask;
                        })
                ]));

            scope.AddDataPanel(new PluginDataPanel(
                Id,
                "status",
                "状态指标",
                () => new PluginDataPanelSnapshot(
                    "实时状态",
                    [new PluginPanelMetric("计数", ActionCount.ToString())],
                    [ActionCount == 0 ? "row-initial" : $"row-{ActionCount}"],
                    [
                        new PluginPanelAction("bump", "递增计数", _ =>
                        {
                            ActionCount++;
                            return ValueTask.FromResult($"已递增至 {ActionCount}");
                        })
                    ])));

            return Task.CompletedTask;
        }
    }

    private sealed class InteractionCapturePlugin(string id) : IPluginPackage
    {
        public string Id { get; } = id;
        public string Version => "1.0.0";
        public IPluginInteraction? CapturedInteraction { get; private set; }

        public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
        {
            CapturedInteraction = scope.Context.Interaction;
            return Task.CompletedTask;
        }
    }

    private sealed class SingleToolHandler(string name) : IPluginToolHandler
    {
        public IReadOnlyList<PluginToolRegistration> Registrations { get; } =
        [
            new(name, "fixture tool", "{}", PluginCapability.Memory)
        ];

        public Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, "ok"));
    }
}
