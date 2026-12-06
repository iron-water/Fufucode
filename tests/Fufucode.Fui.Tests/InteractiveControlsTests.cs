using System.Threading.Channels;
using Fufucode.Core;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class InteractiveControlsTests
{
    internal static async Task RunAsync()
    {
        ConfigResetConfirmationDialog();
        LayoutStudioLiveSlidersSwitchesAndChips();
        await ExtensionUiAllFourDialogKindsAsync();
        SettingsInlineSlidersTogglesAndChoices();
        await DetachMultiSelectCheckboxDialogAsync();
        await ThinkingSliderAndChipsSyncDialogAsync();
        DraggableTranscriptScrollbarPickerScrollbarAndComposerResize();
        InlineImageAndTextPreservesScrollbarThumbAndTrack();
    }

    private static void ConfigResetConfirmationDialog()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            store.Update(s => s with { Theme = "light", WheelLines = 5, CopyOnSelect = true });
            var ui = new TuiController(new DialogTestSession(), CancellationToken.None, root.FullName, store);
            var layout = new TerminalLayout();

            Type(ui, "/settings reset");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.Title.Contains("确认恢复默认配置", StringComparison.Ordinal),
                "bare /settings reset opens GUI confirmation dialog");

            var frame = layout.Arrange(ui.View(), 100, 26);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame);
            var cancelHit = frame.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "cancel");
            Click(ui, frame, cancelHit.StartCol, cancelHit.Row);
            Eq(null, ui.ActiveDialog, "clicking cancel closes confirm dialog");
            Eq("light", store.Current.Theme, "cancelled reset preserves user theme");
            Eq(5, store.Current.WheelLines, "cancelled reset preserves user wheelLines");

            // Reopen and click primary destructive confirm button.
            Type(ui, "/settings reset");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var frame2 = layout.Arrange(ui.View(), 100, 26);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame2);
            var confirmHit = frame2.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "confirm");
            Click(ui, frame2, confirmHit.StartCol, confirmHit.Row);
            Eq(null, ui.ActiveDialog, "clicking confirm closes dialog");
            Eq("auto", store.Current.Theme, "confirmed reset restores default theme");
            Eq(0, store.Current.WheelLines, "confirmed reset restores default wheelLines");
            Eq(false, store.Current.CopyOnSelect, "confirmed reset restores default copyOnSelect=false");
        }
        finally { root.Delete(true); }
    }

    private static void LayoutStudioLiveSlidersSwitchesAndChips()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new DialogTestSession(), CancellationToken.None, root.FullName, store);
            var layout = new TerminalLayout();

            Type(ui, "/panel layout");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.Id == "studio:layout", "/panel layout opens interactive studio dialog");

            var frame = layout.Arrange(ui.View(), 120, 32);
            ui.UpdateLayoutMetrics(120, 0, 0, 0, 0, frame);
            var hits = frame.Mouse!.DialogHits!;

            // 1. Toggle switch live-opens left sidebar!
            var leftToggle = hits.First(h => h.Kind == FuiDialogHitKind.Toggle && h.FieldIndex == 0);
            Click(ui, frame, leftToggle.StartCol, leftToggle.Row);
            Eq(true, ui.SidePanelOpen, "clicking Toggle switch live-enables left sidebar");

            // 2. Drag Slider track live-resizes left sidebar ratio!
            var frame2 = layout.Arrange(ui.View(), 120, 32);
            ui.UpdateLayoutMetrics(120, frame2.Mouse!.SidebarWidth, frame2.Mouse.SidebarMaxScroll, 0, 0, frame2);
            var slider = frame2.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.SliderTrack && h.FieldIndex == 1);
            var offsetX = frame2.Mouse.ChatOffsetX;
            var press = new MouseEvent(0, offsetX + slider.StartCol, slider.Row, false, MouseWheel.None, false, true);
            ui.Mouse(press, frame2.ViewportRows, frame2.MaxScroll, frame2.PickerRows, MouseInput.HitTest(frame2.Mouse, press));
            // Drag to far right of track (~55%).
            var drag = new MouseEvent(32, offsetX + slider.EndCol - 1, slider.Row, false, MouseWheel.None, true, false);
            ui.Mouse(drag, frame2.ViewportRows, frame2.MaxScroll, frame2.PickerRows, MouseHit.None);
            var rel = new MouseEvent(0, offsetX + slider.EndCol - 1, slider.Row, true, MouseWheel.None, false, false);
            ui.Mouse(rel, frame2.ViewportRows, frame2.MaxScroll, frame2.PickerRows, MouseHit.None);
            Require(ui.SidePanelRatio >= 0.50, $"dragging slider track to right end raises ratio live (got {ui.SidePanelRatio})");

            // 3. Click Segmented chip ("plan") live-switches sidebar tab!
            var planChip = frame2.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.SegmentedOption && h.FieldIndex == 2 && h.Action == "plan");
            Click(ui, frame2, planChip.StartCol, planChip.Row);
            Eq("plan", ui.SidePanelId, "clicking Segmented chip live-switches left sidebar tab");

            // 4. Press Esc -> cancels and restores original state cleanly!
            Key(ui, ConsoleKey.Escape);
            Eq(null, ui.ActiveDialog, "Esc closes studio dialog");
            Eq(false, ui.SidePanelOpen, "cancelling studio restores SidePanelOpen=false");
            Eq("info", ui.SidePanelId, "cancelling studio restores SidePanelId=info");
            Require(Math.Abs(ui.SidePanelRatio - FuiSidePanelCatalog.DefaultRatio) < 0.001, "cancelling studio restores default ratio");

            // 5. Reopen, adjust via keyboard (Space toggle, Tab -> Slider -> Shift+Right), and click Save!
            Type(ui, "/panel layout");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Key(ui, ConsoleKey.Spacebar); // toggle left-open -> true
            Key(ui, ConsoleKey.Tab);      // focus left-ratio slider
            Key(ui, ConsoleKey.RightArrow, shift: true); // +5% (28 -> 33%)
            var saveFrame = layout.Arrange(ui.View(), 120, 32);
            ui.UpdateLayoutMetrics(120, saveFrame.Mouse!.SidebarWidth, saveFrame.Mouse.SidebarMaxScroll, 0, 0, saveFrame);
            var saveBtn = saveFrame.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "save");
            Click(ui, saveFrame, saveBtn.StartCol, saveBtn.Row);

            Eq(true, store.Current.SidePanelOpen, "saving studio persists SidePanelOpen");
            Require(Math.Abs(store.Current.SidePanelRatio - 0.33) < 0.001, $"saving studio persists slider ratio 0.33 (got {store.Current.SidePanelRatio})");
        }
        finally { root.Delete(true); }
    }

    private static async Task ExtensionUiAllFourDialogKindsAsync()
    {
        var session = new DialogTestSession();
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // 1. select dialog (Radio list + Confirm)
        session.Channel.Writer.TryWrite(new TuiEvent.DialogRequest("d1", "select", "选择部署目标", "请选择环境",
            ["staging", "production", "canary"]));
        ui.Update();
        Require(ui.ActiveDialog?.Id == "d1", "select ExtensionUi opens Radio dialog");
        var f1 = layout.Arrange(ui.View(), 100, 24);
        ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, f1);
        var opt2 = f1.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.RadioOption && h.Action == "production");
        Click(ui, f1, opt2.StartCol, opt2.Row);
        var ok1 = f1.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "ok");
        Click(ui, f1, ok1.StartCol, ok1.Row);
        await Task.Delay(20);
        ui.Update();
        Eq(1, session.DialogResponses.Count, "select dialog sent response");
        Eq("production", session.DialogResponses[0].Response.Value, "select response carries clicked radio option");

        // 2. input dialog (TextInput + Paste + Enter)
        session.Channel.Writer.TryWrite(new TuiEvent.DialogRequest("d2", "input", "输入标签名", Placeholder: "v1.0.0"));
        ui.Update();
        Require(ui.ActiveDialog?.Id == "d2", "input ExtensionUi opens TextInput dialog");
        Type(ui, "release-");
        Require(ui.PasteText("2026"), "PasteText routes into active dialog TextInput");
        Key(ui, ConsoleKey.Enter);
        await Task.Delay(20);
        ui.Update();
        Eq(2, session.DialogResponses.Count, "input dialog sent response");
        Eq("release-2026", session.DialogResponses[1].Response.Value, "input response contains typed + pasted text");

        // 3. editor dialog (Multiline: Enter inserts newline, Ctrl+Enter submits)
        session.Channel.Writer.TryWrite(new TuiEvent.DialogRequest("d3", "editor", "编辑发布说明", Prefill: "第一行"));
        ui.Update();
        Key(ui, ConsoleKey.Enter);
        Type(ui, "第二行");
        Key(ui, ConsoleKey.Enter, ctrl: true);
        await Task.Delay(20);
        ui.Update();
        Eq(3, session.DialogResponses.Count, "editor dialog sent response");
        Eq("第一行\n第二行", session.DialogResponses[2].Response.Value, "editor dialog supports multiline newline + Ctrl+Enter submit");

        // 4. confirm dialog + Esc -> Confirm(false)
        session.Channel.Writer.TryWrite(new TuiEvent.DialogRequest("d4", "confirm", "确认继续", "继续执行吗？"));
        ui.Update();
        Key(ui, ConsoleKey.Escape);
        await Task.Delay(20);
        ui.Update();
        Eq(4, session.DialogResponses.Count, "confirm dialog sent response");
        Eq(PiExtensionUiResponseKind.Confirmation, session.DialogResponses[3].Response.Kind, "confirm uses Confirmation response");
        Eq(false, session.DialogResponses[3].Response.Confirmed, "Esc declines confirm dialog safely");

        // 5. DialogClosed dismisses active extension dialog cleanly.
        session.Channel.Writer.TryWrite(new TuiEvent.DialogRequest("d5", "input", "即将超时"));
        ui.Update();
        Require(ui.ActiveDialog?.Id == "d5", "d5 opened");
        session.Channel.Writer.TryWrite(new TuiEvent.DialogClosed("d5"));
        ui.Update();
        Eq(null, ui.ActiveDialog, "DialogClosed dismisses matching extension dialog");
    }

    private static void SettingsInlineSlidersTogglesAndChoices()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var ui = new TuiController(new DialogTestSession(), CancellationToken.None, root.FullName, store);
            var layout = new TerminalLayout();

            Type(ui, "/settings appearance");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var frame = layout.Arrange(ui.View(), 110, 28);
            ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, frame);
            var controls = frame.Mouse!.PickerControlHits!;
            Require(controls.Length > 0, "/settings submenu emits inline PickerControlHits");

            // Click ChoiceNext on theme -> changes auto -> dark immediately without closing submenu!
            var themeNext = controls.First(c => c.SettingKey == "theme" && c.Kind == PickerControlHitKind.ChoiceNext);
            Click(ui, frame, themeNext.StartCol, themeNext.Row);
            Eq("dark", store.Current.Theme, "clicking inline › chip switches theme immediately");
            Eq("设置 › 外观与主题", ui.View().Overlay?.Title, "settings submenu stays open after inline control click");

            // Back to hub (Esc) -> open reading submenu -> click Toggle on show-thinking!
            Key(ui, ConsoleKey.Escape);
            Eq("设置", ui.View().Overlay?.Title, "Esc pops back to level-1 settings hub");
            Type(ui, "show-thinking");
            var frame2 = layout.Arrange(ui.View(), 110, 28);
            ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, frame2);
            var thinkToggle = frame2.Mouse!.PickerControlHits!.First(c => c.SettingKey == "show-thinking" && c.Kind == PickerControlHitKind.Toggle);
            Click(ui, frame2, thinkToggle.StartCol, thinkToggle.Row);
            Eq(false, store.Current.ShowThinking, "clicking inline switch toggles show-thinking immediately");

            // Clear search & search for wheel-lines and drag its inline slider track!
            Key(ui, ConsoleKey.U, ctrl: true);
            Type(ui, "wheel-lines");
            var frame3 = layout.Arrange(ui.View(), 110, 28);
            ui.UpdateLayoutMetrics(110, 0, 0, 0, 0, frame3);
            var wheelSlider = frame3.Mouse!.PickerControlHits!.First(c => c.SettingKey == "wheel-lines" && c.Kind == PickerControlHitKind.SliderTrack);
            var press = new MouseEvent(0, wheelSlider.StartCol, wheelSlider.Row, false, MouseWheel.None, false, true);
            ui.Mouse(press, frame3.ViewportRows, frame3.MaxScroll, frame3.PickerRows, MouseInput.HitTest(frame3.Mouse, press));
            var drag = new MouseEvent(32, wheelSlider.EndCol - 1, wheelSlider.Row, false, MouseWheel.None, true, false);
            ui.Mouse(drag, frame3.ViewportRows, frame3.MaxScroll, frame3.PickerRows, MouseHit.None);
            var rel = new MouseEvent(0, wheelSlider.EndCol - 1, wheelSlider.Row, true, MouseWheel.None, false, false);
            ui.Mouse(rel, frame3.ViewportRows, frame3.MaxScroll, frame3.PickerRows, MouseHit.None);
            Eq(20, store.Current.WheelLines, "dragging inline slider track updates & persists wheelLines=20");

            // Keyboard Shift+Left decrements slider by coarse step (20 -> 15)!
            Key(ui, ConsoleKey.LeftArrow, shift: true);
            Eq(15, store.Current.WheelLines, "Shift+Left adjusts inline slider by coarse step (20 -> 15)");
        }
        finally { root.Delete(true); }
    }

    private static async Task DetachMultiSelectCheckboxDialogAsync()
    {
        var root = NewRoot();
        try
        {
            var proj = root.CreateSubdirectory("proj");
            var data = root.CreateSubdirectory("data");
            File.WriteAllText(Path.Combine(proj.FullName, "a.txt"), "A");
            File.WriteAllText(Path.Combine(proj.FullName, "b.txt"), "B");
            File.WriteAllText(Path.Combine(proj.FullName, "c.txt"), "C");
            var ui = new TuiController(new DialogTestSession(proj.FullName), CancellationToken.None, data.FullName);

            foreach (var name in new[] { "a.txt", "b.txt", "c.txt" })
            {
                Type(ui, "/attach " + name);
                Key(ui, ConsoleKey.Enter, ctrl: true);
                await WaitUntilAsync(
                    () => { ui.Update(); return ui.View().Attachments?.Any(a => a.Path.EndsWith(name, StringComparison.OrdinalIgnoreCase)) == true; },
                    () => $"attach {name}: status={ui.View().Status}, draft={ui.View().Draft}, lastLine={ui.View().Lines.LastOrDefault()?.Text}");
            }
            Eq(3, ui.View().Attachments!.Count, "3 files attached");

            Type(ui, "/attach detach");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.Id == "dialog:detach",
                "/attach detach with >=2 attachments opens CheckboxList multi-select dialog");

            var layout = new TerminalLayout();
            var frame = layout.Arrange(ui.View(), 100, 24);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame);
            // Index 0 is pre-checked; also click index 2 ("c.txt") so both a.txt & c.txt are removed!
            var chk2 = frame.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.CheckboxOption && h.SubIndex == 2);
            Click(ui, frame, chk2.StartCol, chk2.Row);
            var removeBtn = frame.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "remove");
            Click(ui, frame, removeBtn.StartCol, removeBtn.Row);

            Eq(1, ui.View().Attachments!.Count, "multi-select detach removed 2 checked files");
            Require(ui.View().Attachments![0].Path.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase),
                "unchecked b.txt remains attached");
        }
        finally { root.Delete(true); }
    }

    private static async Task ThinkingSliderAndChipsSyncDialogAsync()
    {
        var session = new DialogTestSession();
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        Type(ui, "/thinking");
        Key(ui, ConsoleKey.Enter, ctrl: true);
        await WaitUntilAsync(
            () => { ui.Update(); return ui.ActiveDialog?.Id == "dialog:thinking"; },
            () => $"open /thinking: status={ui.View().Status}, draft={ui.View().Draft}, overlay={ui.View().Overlay?.Title}, lastLine={ui.View().Lines.LastOrDefault()?.Text}");

        var frame = layout.Arrange(ui.View(), 100, 24);
        ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame);
        // Click "high" chip -> syncs slider to index 3!
        var highChip = frame.Mouse!.DialogHits!.First(h => h.Kind == FuiDialogHitKind.SegmentedOption && h.Action == "high");
        Click(ui, frame, highChip.StartCol, highChip.Row);
        Eq(3.0, ui.ActiveDialog!.FindField("effort-slider")!.NumericValue, "clicking thinking chip syncs slider position");

        // Drag slider to max end -> syncs chip to "max"!
        var slider = frame.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.SliderTrack);
        var press = new MouseEvent(0, slider.EndCol - 1, slider.Row, false, MouseWheel.None, false, true);
        ui.Mouse(press, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, press));
        var rel = new MouseEvent(0, slider.EndCol - 1, slider.Row, true, MouseWheel.None, false, false);
        ui.Mouse(rel, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
        Eq("max", ui.ActiveDialog!.FindField("effort-chips")!.SelectedOptionValue, "dragging thinking slider syncs segmented chip");

        var applyBtn = frame.Mouse.DialogHits!.First(h => h.Kind == FuiDialogHitKind.Button && h.Action == "apply");
        Click(ui, frame, applyBtn.StartCol, applyBtn.Row);
        await WaitUntilAsync(
            () => { ui.Update(); return session.Executed.Count > 0; },
            () => $"apply /thinking: status={ui.View().Status}, dialog={ui.ActiveDialog?.Id}, lastLine={ui.View().Lines.LastOrDefault()?.Text}");
        Eq(("thinking", "max"), session.Executed[0], "applying thinking slider dialog executes /thinking max");
    }

    private static void DraggableTranscriptScrollbarPickerScrollbarAndComposerResize()
    {
        var root = NewRoot();
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var manyLines = Enumerable.Range(1, 50).Select(i => new TuiLine("assistant", $"消息行 {i}")).ToArray();
            var ui = new TuiController(new DialogTestSession(history: manyLines), CancellationToken.None, root.FullName, store);
            var layout = new TerminalLayout();

            // 1. Transcript draggable scrollbar
            var frame = layout.Arrange(ui.View(), 90, 22);
            ui.UpdateLayoutMetrics(90, 0, 0, 0, 0, frame);
            Require(frame.Mouse!.TranscriptScrollbarCol >= 0, "overflowing transcript paints visual scrollbar");
            var topClick = new MouseEvent(0, frame.Mouse.TranscriptScrollbarCol, frame.Mouse.TranscriptScrollbarTop,
                false, MouseWheel.None, false, true);
            var topHit = MouseInput.HitTest(frame.Mouse, topClick);
            Eq(MouseHitKind.TranscriptScrollbar, topHit.Kind, "clicking scrollbar hits TranscriptScrollbar");
            ui.Mouse(topClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, topHit);
            Eq(frame.MaxScroll, ui.View().Scroll, "clicking top of transcript scrollbar jumps to oldest line");

            // Drag scrollbar thumb down to bottom -> returns to scroll 0!
            var dragBottom = new MouseEvent(32, frame.Mouse.TranscriptScrollbarCol, frame.Mouse.TranscriptScrollbarBottom,
                false, MouseWheel.None, true, false);
            ui.Mouse(dragBottom, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
            ui.Mouse(new MouseEvent(0, frame.Mouse.TranscriptScrollbarCol, frame.Mouse.TranscriptScrollbarBottom,
                true, MouseWheel.None, false, false), frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
            Eq(0, ui.View().Scroll, "dragging transcript scrollbar to bottom returns to latest");

            // 2. Composer vertical resize handle on empty rule of StatusRow!
            var statusRow = frame.Mouse.StatusRow;
            // Pick a column on StatusRow that is on the trailing horizontal rule (not inside any StatusZone).
            var resizeCol = Enumerable.Range(0, frame.Width - 2)
                .Last(c => frame.Mouse.StatusZones?.All(z => c < z.Start || c >= z.End) != false);
            var handleDown = new MouseEvent(0, resizeCol, statusRow, false, MouseWheel.None, false, true);
            var handleHit = MouseInput.HitTest(frame.Mouse, handleDown);
            Eq(MouseHitKind.ComposerResizeHandle, handleHit.Kind, "clicking blank rule on StatusRow hits ComposerResizeHandle");
            ui.Mouse(handleDown, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, handleHit);
            // Drag UP by 4 rows -> MaxDraftRows increases from 6 -> 10!
            ui.Mouse(new MouseEvent(32, resizeCol, statusRow - 4, false, MouseWheel.None, true, false),
                frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
            Eq(10, ui.View().MaxDraftRows, "dragging composer top handle upward raises MaxDraftRows live (6 -> 10)");
            ui.Mouse(new MouseEvent(0, resizeCol, statusRow - 4, true, MouseWheel.None, false, false),
                frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
            Eq(10, store.Current.MaxDraftRows, "releasing composer resize handle persists MaxDraftRows=10");

            // 3. Picker draggable scrollbar (/commands has 60 items > visible rows)
            Type(ui, "/commands");
            Key(ui, ConsoleKey.Enter, ctrl: true);
            var pFrame = layout.Arrange(ui.View(), 100, 24);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, pFrame);
            Require(pFrame.Mouse!.PickerScrollbarCol >= 0, "overflowing picker paints scrollbar");
            var pClick = new MouseEvent(0, pFrame.Mouse.PickerScrollbarCol, pFrame.Mouse.PickerScrollbarBottom,
                false, MouseWheel.None, false, true);
            var pHit = MouseInput.HitTest(pFrame.Mouse, pClick);
            Eq(MouseHitKind.PickerScrollbar, pHit.Kind, "clicking picker scrollbar hits PickerScrollbar");
            ui.Mouse(pClick, pFrame.ViewportRows, pFrame.MaxScroll, pFrame.PickerRows, pHit);
            Require(ui.View().Overlay!.Selected > 20, "clicking bottom of picker scrollbar scrubs selection to end of list");
        }
        finally { root.Delete(true); }
    }

    private static void InlineImageAndTextPreservesScrollbarThumbAndTrack()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='480' height='160'>" +
            "<defs><linearGradient id='g' x1='0' y1='0' x2='0' y2='1'>" +
            "<stop offset='0%' stop-color='#2b6cf6'/><stop offset='100%' stop-color='#06b6d4'/>" +
            "</linearGradient></defs>" +
            "<rect width='480' height='160' rx='12' fill='url(#g)'/>" +
            "<text x='24' y='92' fill='#ffffff' font-size='28'>Render Test</text></svg>";
        var dataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));

        var lines = new List<TuiLine>();
        for (var i = 1; i <= 18; i++)
            lines.Add(new("assistant", $"前置上下文第 {i} 段：确保视口存在可滚动内容。"));
        lines.Add(new("assistant", $"行内图片与文字混排：这是文字 ![Render Test]({dataUri}) 后续文字。"));
        lines.Add(new("assistant", $"> 引用图文混排 ![Render Test]({dataUri}) 后续引用文字。"));
        lines.Add(new("assistant", @"行内公式混排：前文 $\frac{x^2+1}{y^2+1}$ 后文。"));
        for (var i = 1; i <= 12; i++)
            lines.Add(new("assistant", $"末尾上下文第 {i} 段：把图片顶入中部并撑满滚动条高度。"));

        var rightSide = new FuiSidePanelView("info", false, false, 0.28, 0,
            [new("info", "ⓘ", "信息", "信")],
            [new("会话侧栏测试行", Ink.Plain)], "提示",
            FuiSidePanelSide.Right, TimelineExpanded: true);

        var cell = new ImageCells(10, 20, 0xE5E9F0, 0x1E222A);
        var layout = new TerminalLayout();
        var theme = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var baseView = new TuiView("C:/demo", "S-img-sb", "m", "就绪", lines, "", 0, 0, null,
            RightPanel: rightSide);

        var initial = layout.Arrange(baseView, 110, 26, cell);
        Require(initial.MaxScroll > 4, $"expected overflowing transcript with images (maxScroll={initial.MaxScroll})");

        TerminalFrame? targetFrame = null;
        TerminalFrame? prevFrame = null;
        for (var sc = 1; sc <= initial.MaxScroll; sc++)
        {
            var probe = layout.Arrange(baseView with { Scroll = sc }, 110, 26, cell);
            if (probe.Scrollbar is not { } sb) continue;
            var hasThumbOnImg = false;
            var hasTrackOnImg = false;
            for (var r = sb.TopRow; r <= sb.BottomRow && r < probe.Rows.Length; r++)
            {
                if (probe.Rows[r].Images is not { Count: > 0 }) continue;
                if (r >= sb.ThumbStart && r <= sb.ThumbEnd) hasThumbOnImg = true;
                else hasTrackOnImg = true;
            }
            if (hasThumbOnImg && hasTrackOnImg)
            {
                targetFrame = probe;
                prevFrame = layout.Arrange(baseView with { Scroll = sc - 1 }, 110, 26, cell);
                break;
            }
        }
        Require(targetFrame is not null && prevFrame is not null,
            "found scroll position where scrollbar thumb and track share rows with inline images");

        var sbFinal = targetFrame!.Scrollbar!;
        var col1 = sbFinal.Column + 1;
        var sixelDims = new System.Text.RegularExpressions.Regex(@"""1;1;(\d+);(\d+)");

        static void AssertScrollbarAfterImages(string diff, TerminalFrame? oldFrame, TerminalFrame frame,
            TranscriptScrollbarSnapshot sb, int col1, string phase)
        {
            var imgRowCount = 0;
            for (var r = sb.TopRow; r <= sb.BottomRow && r < frame.Rows.Length; r++)
            {
                var row = frame.Rows[r];
                if (row.Images is not { Count: > 0 }) continue;
                var nowThumb = r >= sb.ThumbStart && r <= sb.ThumbEnd;
                var oldSb = oldFrame?.Scrollbar;
                var rowRepainted = oldFrame is null || r >= oldFrame.Rows.Length || row != oldFrame.Rows[r];
                var thumbChanged = oldSb is null || oldSb.Column != sb.Column || oldSb.TopRow != sb.TopRow ||
                    oldSb.BottomRow != sb.BottomRow || oldSb.Dragging != sb.Dragging ||
                    (r >= oldSb.ThumbStart && r <= oldSb.ThumbEnd) != nowThumb;
                if (!rowRepainted && !thumbChanged) continue;
                imgRowCount++;

                var glyph = nowThumb ? "┃" : "│";
                var cursorJump = $"\x1b[{r + 1};{col1}H";
                var jumpIdx = diff.LastIndexOf(cursorJump, StringComparison.Ordinal);
                Require(jumpIdx >= 0, $"{phase}: image row {r} missing scrollbar cursor jump {cursorJump}");
                var afterJump = diff.Substring(jumpIdx + cursorJump.Length, Math.Min(48, diff.Length - jumpIdx - cursorJump.Length));
                Require(afterJump.Contains(glyph, StringComparison.Ordinal),
                    $"{phase}: image row {r} missing scrollbar glyph '{glyph}' after cursor jump");

                // Every SIXEL on row r must appear BEFORE the scrollbar cell paint so the glyph is never erased by SIXEL.
                foreach (var img in row.Images!)
                {
                    var sixelIdx = diff.IndexOf(img.Sixel, StringComparison.Ordinal);
                    Require(sixelIdx < 0 || jumpIdx >= sixelIdx + img.Sixel.Length,
                        $"{phase}: scrollbar cell on row {r} must be painted after SIXEL strips");
                }
            }
            Require(imgRowCount >= 2, $"{phase}: verified at least 2 SIXEL image rows overlapped with scrollbar");
        }

        var fullDiff = TerminalSurface.Diff(null, targetFrame, theme);
        var scrollDiff = TerminalSurface.Diff(prevFrame, targetFrame, theme);
        AssertScrollbarAfterImages(fullDiff, null, targetFrame, sbFinal, col1, "full paint");
        AssertScrollbarAfterImages(scrollDiff, prevFrame, targetFrame, sbFinal, col1, "scroll diff");

        // Verify no image on any row intrudes into Scrollbar.Column or the right sidebar divider.
        for (var r = 0; r < targetFrame.Rows.Length; r++)
        {
            var row = targetFrame.Rows[r];
            if (row.Images is not { Count: > 0 }) continue;
            foreach (var strip in row.Images)
            {
                var m = sixelDims.Match(strip.Sixel);
                Require(m.Success, "image strip contains SIXEL raster header");
                var pxW = int.Parse(m.Groups[1].Value);
                var imgCols = (pxW + cell.Width - 1) / cell.Width;
                var endCol = row.ImageIndent + strip.Column + imgCols;
                Require(endCol <= sbFinal.Column,
                    $"image row {r} width {endCol} must stay strictly left of scrollbar column {sbFinal.Column}");
            }
        }

        // Verify blockquote inline-image rows: final reply uses quote inner rail only; intermediate reply keeps both rails.
        var freshFinal = new TerminalLayout().Arrange(
            new TuiView("C:/demo", "S-q", "m", "就绪",
                [new("assistant", $"> 引用图文混排 ![Render Test]({dataUri}) 后续引用文字。")],
                "", 0, 0, null), 100, 26, cell);
        var finalQuoteImgRows = freshFinal.Rows.Where(r => r.Images is { Count: > 0 }).ToArray();
        Require(finalQuoteImgRows.Length >= 2, "final blockquote inline image produces multiple SIXEL rows");
        Require(finalQuoteImgRows.All(r => r.Text.StartsWith("│ ", StringComparison.Ordinal) &&
                                           !r.Text.StartsWith("│ │ ", StringComparison.Ordinal) &&
                                           r.ImageIndent >= 2),
            "final assistant blockquote inline-image rows keep only the inner quote rail");

        var freshMid = new TerminalLayout().Arrange(
            new TuiView("C:/demo", "S-q", "m", "就绪",
                [
                    new("assistant", $"> 中途引用图文 ![Render Test]({dataUri}) 后续引用文字。"),
                    new("tool", "read_file [完成] {\"path\":\"a.cs\"}"),
                    new("assistant", "最终总结。")
                ],
                "", 0, 0, null), 100, 34, cell);
        var midQuoteImgRows = freshMid.Rows.Where(r => r.Images is { Count: > 0 }).ToArray();
        Require(midQuoteImgRows.Length >= 2, "intermediate blockquote inline image produces multiple SIXEL rows");
        Require(midQuoteImgRows.All(r => r.Text.StartsWith("│ │ ", StringComparison.Ordinal) && r.ImageIndent >= 4),
            "intermediate assistant blockquote inline-image rows preserve outer assistant rail + inner quote rail");
    }

    private static void Click(TuiController ui, TerminalFrame frame, int chatCol, int row)
    {
        var absCol = (frame.Mouse?.ChatOffsetX ?? 0) + chatCol;
        var ev = new MouseEvent(0, absCol, row, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(frame.Mouse, ev);
        ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, hit);
        var rel = new MouseEvent(0, absCol, row, true, MouseWheel.None, false, false);
        ui.Mouse(rel, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseHit.None);
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static void Key(TuiController ui, ConsoleKey key, bool ctrl = false, bool shift = false, bool alt = false) =>
        ui.Key(new('\0', key, shift, alt, ctrl), 20, 0);

    private static async Task WaitUntilAsync(Func<bool> predicate, Func<string>? detail = null, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("condition did not complete in time" + (detail is null ? "" : " [" + detail() + "]"));
            await Task.Delay(10);
        }
    }

    private static DirectoryInfo NewRoot()
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(baseDir, "fui-controls-" + Guid.NewGuid().ToString("N")));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{context}: expected [{expected}], got [{actual}]");
    }

    private sealed class DialogTestSession(string? project = null, IReadOnlyList<TuiLine>? history = null)
        : ITuiSession, IFuiDialogSession, IFuiWorkbenchSession
    {
        public string Project => project ?? Environment.CurrentDirectory;
        public string Id => "dialog-session";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => history ?? [];
        public Channel<TuiEvent> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>();
        public ChannelReader<TuiEvent> Events => Channel.Reader;
        public List<(string Id, PiExtensionUiResponse Response)> DialogResponses { get; } = [];
        public List<(string Action, string Arg)> Executed { get; } = [];

        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
        {
            DialogResponses.Add((id, response));
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct)
        {
            if (action == "thinking")
            {
                IReadOnlyList<FuiChoice> levels =
                [
                    new("off", "关"),
                    new("low", "低"),
                    new("medium", "中", "当前"),
                    new("high", "高"),
                    new("xhigh", "很高"),
                    new("max", "最高")
                ];
                return Task.FromResult(levels);
            }
            return Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        }
        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            Executed.Add((action, argument));
            return Task.FromResult(new FuiActionResult($"已执行 {action} {argument}"));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
