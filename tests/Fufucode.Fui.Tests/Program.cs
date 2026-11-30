using Fufucode.Fui.Tests;

try
{
    ControllerTests.Run();
    Console.WriteLine("PASS controller: commands, streaming, drafts, approvals, stale requests and subagent activity");
    EnterProtocolTests.Run();
    Console.WriteLine("PASS Enter protocol: profiles, busy steering/queueing, CSI-u and modifyOtherKeys");
    await PermissionModeTests.RunAsync();
    Console.WriteLine("PASS permissions: Shift+Tab cycles request edit, auto approve and full access");
    RenderingPromptTests.Run();
    Console.WriteLine("PASS rendering prompt: FUI Markdown, LaTeX, Mermaid, images and safe terminal contract");
    await CredentialResolverTests.RunAsync();
    Console.WriteLine("PASS credentials: normal fui launch resolves only local Magpie keys");
    ToolDisplayTests.Run();
    Console.WriteLine("PASS tool display: collapsed/compact/detailed, Ctrl+O, Alt+H, migration and bindings");
    TerminalTests.Run();
    Console.WriteLine("PASS terminal: editor, layout and terminal rendering");
    ToolCardTests.Run();
    Console.WriteLine("PASS tool cards: registry, bounded projection, sanitization and layout");
    EditorFeatureTests.Run();
    Console.WriteLine("PASS editor features: selection, clipboard, completion, emoji, Vim, mouse and redo");
    ThemeTests.Run();
    Console.WriteLine("PASS theme: dark/light/mono/auto, color depth and terminal style safety");
    await SettingsTests.RunAsync();
    Console.WriteLine("PASS settings: persistence, corruption repair, theme, status, keys, notifications and terminal matrix");
    MouseTests.Run();
    Console.WriteLine("PASS mouse: SGR input, wheel, hit testing and approval safety");
    FuzzyPickerTests.Run();
    Console.WriteLine("PASS fuzzy picker: stable word-aware ranking, Unicode and cached large-list search");
    WorkbenchWidgetTests.Run();
    Console.WriteLine("PASS workbench widgets: selection, markdown, folding, navigation and editing");
    await MarkdownFeatureTests.RunAsync();
    Console.WriteLine("PASS markdown features: syntax, wide glyphs, streaming, links, OSC 8, Mermaid and copy");
    await ImageRenderTests.RunAsync();
    Console.WriteLine("PASS image render: multi-format decoders, SVG audit, SIXEL color, streaming data-URI, clipboard paste and legacy paste");
    await WorkbenchFlowTests.RunAsync();
    Console.WriteLine("PASS workbench flows: command dispatch, drafts, project context and file protections");
    await RuntimeTests.RunAsync();
    Console.WriteLine("PASS runtime: FUMO session integration");
    await WorkbenchSessionTests.RunAsync();
    Console.WriteLine("PASS workbench sessions: native actions, model selection, branching and export");
    await ProviderSetupTests.RunAsync();
    Console.WriteLine("PASS provider setup: Magpie gateway and three-protocol manual flow");
    await ProviderRuntimeTests.RunAsync();
    Console.WriteLine("PASS provider runtime: same-lease endpoint hot swap reaches the replacement API");
    await TranscriptWorkbenchTests.RunAsync();
    Console.WriteLine("PASS transcript workbench: outline, search, jump, streaming, copy, filters, info, retry and large lists");
    await CatalogWorkbenchTests.RunAsync();
    Console.WriteLine("PASS catalog workbench: context facts, runtime sources, filters, MCP empty state and read-only jobs");
    await OmpInputTests.RunAsync();
    Console.WriteLine("PASS OMP input: paste atoms, history sqlite, extractor security, partial queue retry, dequeue and shell boundaries");
    NavigationPanelTests.Run();
    Console.WriteLine("PASS navigation & panel: pinned prompt jump, jump-latest pill, ? help modal, Ctrl+L left sidebar and /panel");
    await SessionTitleTests.RunAsync();
    Console.WriteLine("PASS session titles: OSC 0 sanitization, auto-naming with main/custom model, and desktop.db persistence");
    return 0;
}
catch (Exception e) { Console.Error.WriteLine(e); return 1; }
