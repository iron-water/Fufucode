using Fufucode.Fui;
using Fufucode.Fui.Tests;

FuiAudioPlayer.SuppressPlaybackForTests = true;
var failed = new List<string>();
async Task Suite(string name, Func<Task> run)
{
    try
    {
        await run();
        Console.WriteLine("PASS " + name);
    }
    catch (Exception e)
    {
        failed.Add(name);
        Console.Error.WriteLine($"FAIL {name}: {e}");
    }
}
Task Sync(string name, Action run) => Suite(name, () => { run(); return Task.CompletedTask; });

await Sync("controller", ControllerTests.Run);
await Sync("Enter protocol", EnterProtocolTests.Run);
await Suite("permissions", PermissionModeTests.RunAsync);
await Sync("rendering prompt", RenderingPromptTests.Run);
await Suite("credentials", CredentialResolverTests.RunAsync);
await Sync("tool display", ToolDisplayTests.Run);
await Sync("terminal", TerminalTests.Run);
await Sync("tool cards", ToolCardTests.Run);
await Sync("editor features", EditorFeatureTests.Run);
await Sync("theme", ThemeTests.Run);
await Suite("settings", SettingsTests.RunAsync);
await Sync("mouse", MouseTests.Run);
await Sync("fuzzy picker", FuzzyPickerTests.Run);
await Sync("workbench widgets", WorkbenchWidgetTests.Run);
await Suite("markdown features", MarkdownFeatureTests.RunAsync);
await Suite("image render", ImageRenderTests.RunAsync);
await Suite("workbench flows", WorkbenchFlowTests.RunAsync);
await Suite("runtime", RuntimeTests.RunAsync);
await Suite("project trust", ProjectTrustTests.RunAsync);
await Suite("workbench sessions", WorkbenchSessionTests.RunAsync);
await Suite("provider setup", ProviderSetupTests.RunAsync);
await Suite("provider runtime", ProviderRuntimeTests.RunAsync);
await Suite("transcript workbench", TranscriptWorkbenchTests.RunAsync);
await Suite("catalog workbench", CatalogWorkbenchTests.RunAsync);
await Suite("plugins workbench", PluginsWorkbenchTests.RunAsync);
await Suite("OMP input", OmpInputTests.RunAsync);
await Suite("structured input & read_file media", StructuredInputAndReadImageTests.RunAsync);
await Sync("navigation & panel", NavigationPanelTests.Run);
await Suite("session titles", SessionTitleTests.RunAsync);
await Suite("feedback wave (18 items)", FeedbackWaveTests.RunAsync);
await Suite("interactive GUI controls", InteractiveControlsTests.RunAsync);
await Sync("markdown baseline", MarkdownTests.Run);
await Sync("markdown upgrade", MarkdownUpgradeTests.Run);
await Sync("formula, Typst & TikZ", FormulaTypstTikzTests.Run);
await Sync("diagram render", DiagramRenderTests.Run);
await Suite("diagram plugins", DiagramPluginTests.RunAsync);
await Suite("integration render wave", IntegrationRenderWaveTests.RunAsync);
await Suite("ask_user, audio notifications & title wave", InteractiveAskAudioAndTitleTests.RunAsync);
await Suite("multi-tab & exit policy", MultiTabAndExitTests.RunAsync);
await Suite("self-update & in-place relaunch", SelfUpdateFuiTests.RunAsync);
await Sync("graph demo", GraphDemoTests.Run);
if (failed.Count > 0)
{
    Console.Error.WriteLine($"\nTOTAL FAILED: {failed.Count} ({string.Join(", ", failed)})");
    return 1;
}
return 0;
