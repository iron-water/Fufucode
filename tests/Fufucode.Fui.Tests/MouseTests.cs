using System.Text;
using System.Threading.Channels;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class MouseTests
{
    internal static void Run()
    {
        Parse();
        PasteInterop();
        LayoutHits();
        ControllerInput();
        OmpWheelVelocityCurve();
        ToolAndStatusClicks();
        FullSurfaceMouseClicksAndKeyDecode();
        ApprovalSafety();
        SessionGrantApproval();
        LifecycleAndBounds();
    }

    private static void Parse()
    {
        Eq(true, MouseInput.TryParse("\x1b[<64;10;5M", out var up), "wheel up parses");
        Eq(MouseWheel.Up, up.Wheel, "wheel up direction");
        Eq(9, up.Column, "SGR column is zero-based");
        Eq(4, up.Row, "SGR row is zero-based");
        Eq(false, up.LeftClick, "wheel is not a click");

        Eq(true, MouseInput.TryParse("\x1b[<65;1;2M", out var down), "wheel down parses");
        Eq(MouseWheel.Down, down.Wheel, "wheel down direction");
        Eq(true, MouseInput.TryParse("\x1b[<0;3;4M", out var click), "left click parses");
        Eq(true, click.LeftClick, "left click flag");
        Eq(false, click.Release, "press is not release");
        Eq(true, MouseInput.TryParse("\x1b[<0;3;4m", out var release), "release parses");
        Eq(true, release.Release, "release flag");
        Eq(false, release.LeftClick, "release is not a click");
        Eq(true, MouseInput.TryParse("\x1b[<32;3;4M", out var motion), "motion parses");
        Eq(true, motion.Motion, "motion flag");
        Eq(false, motion.LeftClick, "motion is not a click");

        Eq(true, MouseInput.TryParse("\x1b[<66;1;1M", out var horizontal), "horizontal wheel parses");
        Eq(MouseWheel.None, horizontal.Wheel, "horizontal wheel has no vertical action");
        Eq(null, MouseInput.WheelKey(horizontal), "horizontal wheel has no page key");

        foreach (var invalid in new[]
        {
            "", "\x1b[<0;1;1X", "\x1b[<0;0;1M", "\x1b[<0;1;0M",
            "\x1b[<0;1;2147483648M", "\x1b[<0;1;1M\u0000", "0;1;1"
        })
            Eq(false, MouseInput.TryParse(invalid, out _), "invalid mouse report is rejected");
    }

    private static void PasteInterop()
    {
        var parser = new PasteKeys();
        var now = 0L;
        void Feed(string text, bool keyIdentities = false)
        {
            foreach (var c in text)
            {
                var key = keyIdentities ? TypedKey(c) : c == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0;
                parser.Feed(new(c, key, false, false, false), ++now);
            }
        }

        Feed("\x1b[<64;3;2M\x1b[<0;4;3M", keyIdentities: true);
        Eq(true, parser.TryReadMouse(out var wheel), "VT mouse event reaches mouse queue");
        Eq(MouseWheel.Up, wheel.Wheel, "paste parser preserves wheel");
        Eq(true, parser.TryReadMouse(out var click), "mouse press reaches mouse queue");
        Eq(true, click.LeftClick, "paste parser preserves click");
        Eq(null, parser.Read(), "mouse reports never become keyboard shortcuts");

        var altCsi = new PasteKeys();
        altCsi.Feed(new('[', (ConsoleKey)0, false, true, false), ++now);
        foreach (var c in "<64;1;1M") altCsi.Feed(new(c, TypedKey(c), false, false, false), ++now);
        Eq(true, altCsi.TryReadMouse(out var altWheel), "Alt+[ mouse introducer is reassembled");
        Eq(MouseWheel.Up, altWheel.Wheel, "Alt+[ mouse wheel direction");

        Feed("\x1b[200~hello\r\nworld\x1b[201~");
        var pasted = new StringBuilder();
        while (parser.Read() is { } key)
        {
            Eq((ConsoleKey)0, key.Key, "bracketed paste remains literal");
            pasted.Append(key.KeyChar);
        }
        Eq("hello\nworld", pasted.ToString(), "bracketed paste still works after mouse input");
        Feed("\x1b", keyIdentities: true);
        parser.FlushExpired(now + 100);
        Eq(ConsoleKey.Escape, parser.Read()?.Key, "mouse parser does not swallow Escape");
        Feed("\x1bOQ", keyIdentities: true);
        Eq(ConsoleKey.F2, parser.Read()?.Key, "function keys survive mouse input");
    }

    private static void LayoutHits()
    {
        var choices = new[]
        {
            new FuiChoice("a", "第一项"), new FuiChoice("b", "第二项"), new FuiChoice("c", "第三项")
        };
        var view = new TuiView("/demo", "S1", "model", "就绪", [new("info", "对话")], "", 0, 0, null,
            Overlay: new("选择器", "", choices, 1));
        var layout = new TerminalLayout();
        var narrow = layout.Arrange(view, 60, 17);
        var regions = narrow.Mouse!;
        var first = new MouseEvent(0, 1, regions.PickerTop + 1, false, MouseWheel.None, false, true);
        var hit = MouseInput.HitTest(regions, first);
        Eq(MouseHitKind.PickerItem, hit.Kind, "picker row hit");
        Eq(regions.PickerStart, hit.Index, "picker hit maps visible row to item index");
        Eq(true, narrow.Rows[first.Row].Text.Contains(choices[hit.Index].Label, StringComparison.Ordinal),
            "picker hit row matches the painted item");
        Eq(false, MouseInput.HitTest(regions,
            first with { Row = regions.PickerTop + regions.PickerVisible + 1 }).Kind == MouseHitKind.PickerItem,
            "outside picker rows never selects an item");
        Eq(false, MouseInput.HitTest(regions, first with { Column = 10_000 }).Kind == MouseHitKind.PickerItem,
            "out-of-range picker column never selects an item");

        var wide = layout.Arrange(view, 100, 17);
        var wideRegions = wide.Mouse!;
        Eq(MouseHitKind.None, MouseInput.HitTest(wideRegions,
            first with { Column = wideRegions.PickerColumns, Row = wideRegions.PickerTop + 1 }).Kind,
            "split picker leaves the right detail pane non-clickable");
        Eq(MouseHitKind.PickerItem, MouseInput.HitTest(wideRegions,
            first with { Column = 0, Row = wideRegions.PickerTop + 1 }).Kind, "split picker left pane remains clickable");

        var approval = new TuiView("/demo", "S1", "model", "审批", [], "", 0, 0,
            "是否允许执行工具 write_file？\n{\"path\":\"review.txt\"}");
        var armed = layout.Arrange(approval, 66, 7);
        Eq(true, armed.CanApprove, "approval details are painted");
        var allow = MouseInput.HitTest(armed.Mouse, new MouseEvent(0, armed.Mouse!.ApprovalAllowStart,
            armed.Mouse.ApprovalRow, false, MouseWheel.None, false, true));
        Eq(MouseHitKind.ApprovalAllow, allow.Kind, "exact approval allow hit");
        var reject = MouseInput.HitTest(armed.Mouse, new MouseEvent(0, armed.Mouse.ApprovalRejectStart,
            armed.Mouse.ApprovalRow, false, MouseWheel.None, false, true));
        Eq(MouseHitKind.ApprovalReject, reject.Kind, "exact approval reject hit");
        var tooShort = layout.Arrange(approval, 66, 6);
        Eq(false, tooShort.CanApprove, "approval without arguments is not armed");
        Eq(MouseHitKind.None, MouseInput.HitTest(tooShort.Mouse,
            new MouseEvent(0, tooShort.Mouse!.ApprovalAllowStart, tooShort.Mouse.ApprovalRow, false,
                MouseWheel.None, false, true)).Kind, "unarmed approval has no allow hit");
    }

    private static void ControllerInput()
    {
        var session = new TestSession();
        var ui = new TuiController(session, CancellationToken.None);
        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.Up, false, false), 10, 30, 5, MouseHit.None);
        Eq(1, ui.View().Scroll, "wheel up scrolls one line");
        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.Down, false, false), 10, 30, 5, MouseHit.None);
        Eq(0, ui.View().Scroll, "wheel down scrolls one line");

        Type(ui, "/commands");
        ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 10, 30);
        var picker = ui.View().Overlay!;
        Eq(true, picker.Items.Count > 1, "command picker opened");
        var target = picker.Items.ToList().FindIndex(item => item.Value == "doctor");
        Require(target > 0, "doctor appears as a non-first item in /commands");
        ui.Mouse(new MouseEvent(0, 1, 1, false, MouseWheel.None, false, true), 10, 30, picker.Items.Count,
            new MouseHit(MouseHitKind.PickerItem, target));
        var afterClick = ui.View().Overlay!;
        Eq(target, afterClick.Selected, "click changes picker focus");
        Eq(picker.Items.Count, afterClick.Items.Count, "click does not execute picker choice");
        Eq(0, session.Sent.Count, "picker focus is not submission");
        ui.Mouse(new MouseEvent(0, 1, 1, false, MouseWheel.None, false, true), 10, 30, picker.Items.Count,
            new MouseHit(MouseHitKind.PickerItem, target));
        Eq(null, ui.View().Overlay, "clicking the selected picker row accepts it");
        Require(ui.View().Lines.Any(line => line.Kind == "info" && line.Text.Contains("FUI doctor", StringComparison.Ordinal)),
            "accepted command renders its result");

        Type(ui, "/commands");
        ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 10, 30);
        picker = ui.View().Overlay!;
        MouseInput.ClearPending();
        MouseInput.Stage(new MouseEvent(0, 1, 1, false, MouseWheel.None, false, true),
            new MouseHit(MouseHitKind.PickerItem, 2));
        ui.Key(MouseInput.RoutedKeyInfo, 10, 30, picker.Items.Count);
        Eq(2, ui.View().Overlay!.Selected, "routed mouse key reaches picker focus");
        Eq(0, session.Sent.Count, "routed click still does not execute");
    }

    private static void OmpWheelVelocityCurve()
    {
        // Exact oh-my-pi TranscriptWheel test vectors (packages/tui/test/term/fullscreen-pointer.test.tsx).
        var wheel = new TranscriptWheel(accelerate: true);
        var accelerated = new[] { 0.0, 50.0, 52.0, 72.0, 400.0 }
            .Select(t => wheel.Lines(-1, t, 0))
            .ToArray();
        Eq("1,2,1,2,1", string.Join(',', accelerated), "OMP discrete notch acceleration + sub-5ms burst guard + pause reset");
        Eq(1, wheel.Lines(1, 420.0, 0), "OMP direction reversal resets to 1 row");

        // Fast continuous spin (16ms cadence) caps at MAX_LINES = 6.
        var fast = new TranscriptWheel(accelerate: true);
        var fastSteps = Enumerable.Range(0, 8).Select(i => fast.Lines(-1, i * 16.0, 0)).ToArray();
        Eq(1, fastSteps[0], "first fast spin notch starts at 1");
        Eq(6, fastSteps[^1], "fast spin caps at OMP MAX_LINES=6");

        // Local macOS OS-accelerated ramp (RAMP_GAP_MS=40, RAMP_STEP=0.3, MAX_LINES=6).
        var smooth = new TranscriptWheel(accelerate: false);
        var sustained = Enumerable.Range(0, 20).Select(i => smooth.Lines(-1, i * 16.0, 0)).ToArray();
        Eq("1,1,1,1", string.Join(',', sustained[..4]), "macOS ramp first 4 reports stay at 1");
        Eq(2, sustained[6], "macOS ramp reaches 2 by 7th report");
        Eq(6, sustained[^1], "macOS ramp reaches MAX_LINES=6");
        Eq(1, smooth.Lines(-1, 400.0, 0), "macOS ramp resets after >40ms pause");
        Eq(1, smooth.Lines(1, 410.0, 0), "macOS ramp resets on reversal");

        // Fixed wheelLines overrides automatic velocity.
        Eq(3, wheel.Lines(-1, 500.0, fixedLines: 3), "fixed wheelLines=3 overrides velocity");

        // SGR Alt+wheel modifier decoding and PasteKeys precise timestamp propagation.
        Eq(true, MouseInput.TryParse("\x1b[<72;10;5M", out var altWheelUp), "Alt+wheel up parses");
        Eq(MouseWheel.Up, altWheelUp.Wheel, "Alt+wheel up direction");
        Eq(true, altWheelUp.Alt, "Alt+wheel sets Alt modifier bit");

        var parser = new PasteKeys();
        var seq = "\x1b[<64;3;2M";
        for (var i = 0; i < seq.Length; i++)
            parser.Feed(new(seq[i], seq[i] == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false),
                100 + i, preciseNowMs: 250.5);
        Eq(true, parser.TryReadMouse(out var stamped), "PasteKeys yields stamped wheel event");
        Eq(250.5, stamped.TimestampMs, "PasteKeys preserves sub-ms TimestampMs");

        // End-to-end controller verification: auto velocity curve, Alt ×5, and fixed WheelLines setting.
        var session = new TestSession();
        var store = FuiSettingsStore.CreateEphemeral();
        var now = 0.0;
        var ui = new TuiController(session, CancellationToken.None, settings: store, clock: () => now);

        ui.Mouse(new MouseEvent(64, 5, 5, false, MouseWheel.Up, false, false, TimestampMs: 0.0), 20, 100, 5, MouseHit.None);
        Eq(1, ui.View().Scroll, "isolated notch scrolls 1 line");
        ui.Mouse(new MouseEvent(64, 5, 5, false, MouseWheel.Up, false, false, TimestampMs: 50.0), 20, 100, 5, MouseHit.None);
        var expectedAfterSecond = TranscriptWheel.DefaultAccelerate() ? 3 : 2;
        Eq(expectedAfterSecond, ui.View().Scroll, "50ms continuous notch follows platform OMP curve");
        ui.Mouse(new MouseEvent(72, 5, 5, false, MouseWheel.Up, false, false, TimestampMs: 400.0), 20, 100, 5, MouseHit.None);
        Eq(expectedAfterSecond + 5, ui.View().Scroll, "Alt+wheel multiplies isolated notch by 5");

        store.Update(s => s with { WheelLines = 3 });
        // Reconstruct controller with fixed wheelLines=3 to verify setting applies directly.
        var fixedUi = new TuiController(session, CancellationToken.None, settings: store, clock: () => now);
        fixedUi.Mouse(new MouseEvent(64, 5, 5, false, MouseWheel.Up, false, false, TimestampMs: 0.0), 20, 100, 5, MouseHit.None);
        Eq(3, fixedUi.View().Scroll, "fixed WheelLines=3 scrolls 3 lines per wheel tick");
        fixedUi.Mouse(new MouseEvent(72, 5, 5, false, MouseWheel.Up, false, false, TimestampMs: 500.0), 20, 100, 5, MouseHit.None);
        Eq(18, fixedUi.View().Scroll, "fixed WheelLines=3 with Alt scrolls 15 lines (3 -> 18)");
    }

    private static void ApprovalSafety()
    {
        var session = new TestSession();
        var ui = new TuiController(session, CancellationToken.None);
        session.Channel.Writer.TryWrite(new TuiEvent.Approval("a", "是否允许执行工具 write_file？\n{\"path\":\"review.txt\"}"));
        ui.Update();
        var unarmed = new TerminalLayout().Arrange(ui.View(), 66, 6);
        Eq(false, unarmed.CanApprove, "short frame cannot arm approval");
        ui.Painted(30, canApprove: false);
        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true), 10, 30, 5,
            new MouseHit(MouseHitKind.ApprovalAllow));
        Eq(0, session.Answers.Count, "mouse cannot bypass an unarmed approval");

        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true), 10, 30, 5,
            new MouseHit(MouseHitKind.PickerItem, 0));
        Eq(0, session.Answers.Count, "picker click cannot approve an approval");

        var armed = new TerminalLayout().Arrange(ui.View(), 66, 7);
        Eq(true, armed.CanApprove, "tall frame paints approval arguments");
        ui.Painted(30, canApprove: true);
        var allow = new MouseHit(MouseHitKind.ApprovalAllow);
        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true), 10, 30, 5, allow);
        Eq(1, session.Answers.Count, "exact approved mouse hit answers once");
        Eq(("a", true), session.Answers[0], "mouse allow uses the shared approval gate");
        ui.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true), 10, 30, 5, allow);
        Eq(1, session.Answers.Count, "duplicate mouse click cannot answer twice");
    }

    private static void SessionGrantApproval()
    {
        const string request = "工作区外目录：D:\\work\\sibling\nShell：Command Prompt\n命令：git status";
        var layout = new TerminalLayout();
        var view = new TuiView("/demo", "S1", "model", "审批", [], "", 0, 0, request, ApprovalAllowsSession: true);
        static MouseHitKind Hit(MouseRegions regions, int column) => MouseInput.HitTest(regions,
            new MouseEvent(0, column, regions.ApprovalRow, false, MouseWheel.None, false, true)).Kind;

        var wide = layout.Arrange(view, 80, 9);
        Eq(true, wide.CanApprove, "outside directory approval is armed once its details are painted");
        Eq(true, wide.Rows[wide.Mouse!.ApprovalRow].Text.Contains(
                "! F2 仅本次允许 · F3 拒绝 · F4 本会话允许在此启动命令", StringComparison.Ordinal),
            "approval bar offers once, reject and the session grant");
        Eq(MouseHitKind.ApprovalAllow, Hit(wide.Mouse, wide.Mouse.ApprovalAllowStart), "once label hit");
        Eq(MouseHitKind.ApprovalReject, Hit(wide.Mouse, wide.Mouse.ApprovalRejectStart), "reject label hit");
        Eq(MouseHitKind.ApprovalSession, Hit(wide.Mouse, wide.Mouse.ApprovalSessionStart), "session label hit");
        Eq(MouseHitKind.ApprovalSession, Hit(wide.Mouse, wide.Mouse.ApprovalSessionEnd - 1), "session hit spans its label");

        var narrow = layout.Arrange(view, 40, 15);
        Eq(true, narrow.CanApprove, "a narrow window can still approve the outside directory once");
        Eq(-1, narrow.Mouse!.ApprovalSessionStart, "a clipped session label is not clickable");
        Eq(MouseHitKind.ApprovalReject, Hit(narrow.Mouse, narrow.Mouse.ApprovalRejectStart), "narrow bar keeps reject");

        var plain = layout.Arrange(view with { ApprovalAllowsSession = false }, 80, 9);
        Eq(-1, plain.Mouse!.ApprovalSessionStart, "ordinary approval has no session grant region");
        Eq(true, plain.Rows[plain.Mouse.ApprovalRow].Text.Contains("! F2 允许 · F3 拒绝", StringComparison.Ordinal),
            "ordinary approval bar is unchanged");

        var click = new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true);
        var sessionHit = new MouseHit(MouseHitKind.ApprovalSession);
        var f4 = new ConsoleKeyInfo('\0', ConsoleKey.F4, false, false, false);

        var ordinary = new TestSession();
        var ordinaryUi = new TuiController(ordinary, CancellationToken.None);
        ordinary.Channel.Writer.TryWrite(new TuiEvent.Approval("a", request));
        ordinaryUi.Update();
        ordinaryUi.Painted(30, canApprove: true);
        ordinaryUi.Key(f4, 10, 30);
        ordinaryUi.Mouse(click, 10, 30, 5, sessionHit);
        Eq(0, ordinary.Answers.Count + ordinary.SessionAnswers.Count, "ordinary approval ignores F4 and session clicks");

        var keyed = new TestSession();
        var keyedUi = new TuiController(keyed, CancellationToken.None);
        keyed.Channel.Writer.TryWrite(new TuiEvent.Approval("b", request, AllowSession: true));
        keyedUi.Update();
        Eq(true, keyedUi.View().ApprovalAllowsSession, "view announces the session grant");
        keyedUi.Painted(30, canApprove: false);
        keyedUi.Key(f4, 10, 30);
        keyedUi.Mouse(click, 10, 30, 5, sessionHit);
        Eq(0, keyed.SessionAnswers.Count, "unarmed approval cannot be granted for the session");
        keyedUi.Painted(30, canApprove: true);
        keyedUi.Key(f4, 10, 30);
        keyedUi.Key(f4, 10, 30);
        Eq(1, keyed.SessionAnswers.Count, "F4 grants the session once");
        Eq("b", keyed.SessionAnswers[0], "F4 answers the painted approval");
        Eq(0, keyed.Answers.Count, "session grant is not also sent as a plain approval");

        var clicked = new TestSession();
        var clickedUi = new TuiController(clicked, CancellationToken.None);
        clicked.Channel.Writer.TryWrite(new TuiEvent.Approval("c", request, AllowSession: true));
        clickedUi.Update();
        clickedUi.Painted(30, canApprove: true);
        clickedUi.Mouse(click, 10, 30, 5, sessionHit);
        clickedUi.Mouse(click, 10, 30, 5, sessionHit);
        Eq(1, clicked.SessionAnswers.Count, "session click grants once");
        Eq(0, clicked.Answers.Count, "session click is not a plain approval");
    }

    private static void ToolAndStatusClicks()
    {
        var toolSession = new TestSession();
        var toolUi = new TuiController(toolSession, CancellationToken.None);
        toolSession.Channel.Writer.TryWrite(new TuiEvent.Message("tool", "tool", "read_file [完成] {}"));
        toolUi.Update();
        var toolFrame = new TerminalLayout().Arrange(toolUi.View(), 80, 24);
        var toolRows = toolFrame.Mouse?.ToolRows;
        Require(toolRows is { Length: > 0 }, "tool rows are painted");
        var toolRow = toolRows![0];
        var toolHit = new MouseHit(MouseHitKind.Tool);
        toolUi.Mouse(new MouseEvent(0, 0, toolRow, false, MouseWheel.None, false, true), 10, 30, 5, toolHit);
        Eq(true, toolUi.View().ExpandTools, "tool click enters compact");
        Eq(false, toolUi.View().DetailedTools, "first tool click is compact, not detailed");
        toolUi.Mouse(new MouseEvent(0, 0, toolRow, false, MouseWheel.None, false, true), 10, 30, 5, toolHit);
        Eq(true, toolUi.View().DetailedTools, "second tool click enters detailed");
        toolUi.Mouse(new MouseEvent(0, 0, toolRow, false, MouseWheel.None, false, true), 10, 30, 5, toolHit);
        Eq(false, toolUi.View().ExpandTools, "third tool click returns to collapsed");

        var statusSession = new TestSession();
        var statusUi = new TuiController(statusSession, CancellationToken.None);
        Type(statusUi, "keep draft");
        var statusView = statusUi.View();
        var statusFrame = new TerminalLayout().Arrange(
            statusView with { StatusSegments = ["◫ 1M"] }, 100, 20);
        var context = statusFrame.Mouse?.ComposerToolbarZones?.FirstOrDefault(zone => zone.Action == "context");
        Require(context is { End: > 0 }, "context badge zone is painted on bottom toolbar");
        var statusEvent = new MouseEvent(0, context!.Value.Start, statusFrame.Mouse!.ComposerToolbarRow,
            false, MouseWheel.None, false, true);
        var statusHit = MouseInput.HitTest(statusFrame.Mouse, statusEvent);
        Eq(MouseHitKind.StatusAction, statusHit.Kind, "toolbar click routes through the painted zone");
        Eq("context", statusHit.Action, "toolbar click names the painted action");
        statusUi.Mouse(statusEvent, 10, 30, 5, statusHit);
        Eq(FuiContextWorkbench.Title, statusUi.View().Overlay?.Title, "toolbar action runs its existing command");
        Eq("keep draft", statusUi.View().Draft, "toolbar action leaves composer draft untouched");

        var statusPill = statusFrame.Mouse?.StatusZones?.FirstOrDefault(zone => zone.Action == "status-pill");
        Require(statusPill is { End: > 0 } && statusPill.Value.Start > 50,
            "top-right status pill remains clickable on composer top border");

        var noOp = new TuiController(new TestSession(), CancellationToken.None);
        noOp.Mouse(new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true), 10, 30, 5,
            new MouseHit(MouseHitKind.StatusAction, Action: "queue"));
        Eq(null, noOp.View().Overlay, "unsupported status action is a no-op");
    }

    private static void FullSurfaceMouseClicksAndKeyDecode()
    {
        // 1. Right-click SGR decoding.
        Eq(true, MouseInput.TryParse("\x1b[<2;5;5M", out var rightClick), "SGR right-click parses");
        Eq(true, rightClick.IsRightClick, "button=2 press sets IsRightClick");
        Eq(false, rightClick.LeftClick, "right-click is not LeftClick");

        // 2. Ctrl+Alt+L/R decoding via Win32 input mode (LeftCtrl=8 | LeftAlt=2 => 10), Kitty CSI-u, and VT ESC+Ctrl.
        var paste = new PasteKeys();
        long tick = 0;
        foreach (var c in "\x1b[76;38;0;1;10;1_") paste.Feed(new(c, c == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false), ++tick);
        var winCtrlAltL = paste.Read();
        Require(winCtrlAltL is { Key: ConsoleKey.L } &&
                winCtrlAltL.Value.Modifiers == (ConsoleModifiers.Control | ConsoleModifiers.Alt),
            "Win32 input mode decodes LeftCtrl+LeftAlt+L cleanly without AltGr suppression");

        foreach (var c in "\x1b[114;7u") paste.Feed(new(c, c == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false), ++tick);
        var kittyCtrlAltR = paste.Read();
        Require(kittyCtrlAltR is { Key: ConsoleKey.R } &&
                kittyCtrlAltR.Value.Modifiers == (ConsoleModifiers.Control | ConsoleModifiers.Alt),
            "Kitty CSI-u decodes Ctrl+Alt+R cleanly");

        // 3. Header clicks (brand->commands, toggles->panel-left/right), ComposerBottom clicks (settings, toggle-enter), Welcome clicks (help).
        var session = new TestSession();
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();
        var frame = layout.Arrange(ui.View(), 120, 26);
        ui.UpdateLayoutMetrics(120, 0, 0, 0, 0, frame);

        var headerZones = frame.Mouse!.HeaderZones!;
        Require(headerZones.Any(z => z.Action == "commands") &&
                headerZones.Any(z => z.Action == "move") &&
                headerZones.Any(z => z.Action == "panel-left") &&
                headerZones.Any(z => z.Action == "panel-right") &&
                !headerZones.Any(z => z.Action == "model"),
            "header publishes clickable zones for brand, project/move, panel toggles, and removes top-right model");

        var toolbarZones = frame.Mouse.ComposerToolbarZones!;
        Require(toolbarZones.Any(z => z.Action == "model") &&
                toolbarZones.Any(z => z.Action == "mode") &&
                toolbarZones.Any(z => z.Action == "tools-hub") &&
                !toolbarZones.Any(z => z.Action == "doctor") &&
                toolbarZones.Any(z => z.Action == "settings"),
            "bottom toolbar publishes clickable zones for 4 clean buttons (model, mode, tools-hub, settings) without doctor");

        var leftToggle = headerZones.First(z => z.Action == "panel-left");
        var leftClick = new MouseEvent(0, leftToggle.Start, 0, false, MouseWheel.None, false, true);
        var leftHit = MouseInput.HitTest(frame.Mouse, leftClick);
        Eq(MouseHitKind.HeaderAction, leftHit.Kind, "header left-panel pill hits HeaderAction");
        Eq("panel-left", leftHit.Action, "header left-panel pill action");
        ui.Mouse(leftClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, leftHit);
        Eq(true, ui.SidePanelOpen, "clicking header left-panel pill opens left sidebar");

        // Click bottom toolbar `⊞ 工具` once to open, click again to close (toggle).
        var toolsZone = toolbarZones.First(z => z.Action == "tools-hub");
        var toolsClick = new MouseEvent(0, toolsZone.Start, frame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        var toolsHit = MouseInput.HitTest(frame.Mouse, toolsClick);
        Eq(MouseHitKind.StatusAction, toolsHit.Kind, "bottom toolbar tools button hits StatusAction");
        ui.Mouse(toolsClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, toolsHit);
        Eq("工具", ui.View().Overlay?.Title, "clicking bottom toolbar tools opens tools hub picker");
        Require(ui.View().Overlay!.Items.Any(i => i.Value == "info") &&
                ui.View().Overlay!.Items.Any(i => i.Value == "plan") &&
                ui.View().Overlay!.Items.Any(i => i.Value == "context") &&
                ui.View().Overlay!.Items.Any(i => i.Value == "changes") &&
                ui.View().Overlay!.Items.Any(i => i.Value == "doctor"),
            "tools hub lists sidebar views and real-time /doctor as standalone entries");
        var toolsOpenFrame = layout.Arrange(ui.View(), 120, 26);
        var toolsToggleZone = toolsOpenFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "tools-hub");
        var toolsToggleClick = new MouseEvent(0, toolsOpenFrame.Mouse.ChatOffsetX + toolsToggleZone.Start, toolsOpenFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        var toolsToggleHit = MouseInput.HitTest(toolsOpenFrame.Mouse, toolsToggleClick);
        Eq(MouseHitKind.StatusAction, toolsToggleHit.Kind, "second click on tools button hits StatusAction");
        ui.Mouse(toolsToggleClick, toolsOpenFrame.ViewportRows, toolsOpenFrame.MaxScroll, toolsOpenFrame.PickerRows, toolsToggleHit);
        Eq(null, ui.View().Overlay, "clicking bottom toolbar tools a second time collapses its view");

        // Click bottom toolbar `⚙ 设置` to open /settings, click again to collapse; also test border-color dialog toggle.
        var settingsZone = toolbarZones.First(z => z.Action == "settings");
        var settingsClick = new MouseEvent(0, settingsZone.Start, frame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        var settingsHit = MouseInput.HitTest(frame.Mouse, settingsClick);
        Eq(MouseHitKind.StatusAction, settingsHit.Kind, "bottom toolbar settings button hits StatusAction");
        ui.Mouse(settingsClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, settingsHit);
        Eq("设置", ui.View().Overlay?.Title, "clicking bottom toolbar settings opens /settings");
        var settingsOpenFrame = layout.Arrange(ui.View(), 120, 26);
        var settingsToggleZone = settingsOpenFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "settings");
        var settingsToggleClick = new MouseEvent(0, settingsOpenFrame.Mouse.ChatOffsetX + settingsToggleZone.Start, settingsOpenFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        var settingsToggleHit = MouseInput.HitTest(settingsOpenFrame.Mouse, settingsToggleClick);
        Eq(MouseHitKind.StatusAction, settingsToggleHit.Kind, "second click on settings button hits StatusAction");
        ui.Mouse(settingsToggleClick, settingsOpenFrame.ViewportRows, settingsOpenFrame.MaxScroll, settingsOpenFrame.PickerRows, settingsToggleHit);
        Eq(null, ui.View().Overlay, "clicking bottom toolbar settings a second time collapses /settings");

        // Re-open /settings and test clicking outside picker still closes it.
        ui.Mouse(settingsClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, settingsHit);
        Eq("设置", ui.View().Overlay?.Title, "re-clicking bottom toolbar settings opens /settings again");

        var pickerFrame = layout.Arrange(ui.View(), 120, 26);
        var outsideClick = new MouseEvent(0, pickerFrame.Mouse!.ChatOffsetX + 2, 1, false, MouseWheel.None, false, true);
        var outsideHit = MouseInput.HitTest(pickerFrame.Mouse, outsideClick);
        Eq(MouseHitKind.PickerOutside, outsideHit.Kind, "clicking transcript above picker hits PickerOutside");
        ui.Mouse(outsideClick, pickerFrame.ViewportRows, pickerFrame.MaxScroll, pickerFrame.PickerRows, outsideHit);
        Eq(null, ui.View().Overlay, "clicking outside picker closes it cleanly");

        // Clicking `⚙ 设置` while border-color palette dialog is open collapses the dialog cleanly.
        Type(ui, "/settings border-color");
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        Require(ui.View().Dialog is { Id: "dialog:border-color" }, "/settings border-color opens color palette dialog");
        var dlgFrame = layout.Arrange(ui.View(), 120, 26);
        var dlgSettingsZone = dlgFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "settings");
        var dlgSettingsClick = new MouseEvent(0, dlgFrame.Mouse.ChatOffsetX + dlgSettingsZone.Start, dlgFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        var dlgSettingsHit = MouseInput.HitTest(dlgFrame.Mouse, dlgSettingsClick);
        Eq(MouseHitKind.StatusAction, dlgSettingsHit.Kind, "bottom toolbar settings remains clickable when non-extension dialog is open");
        ui.Mouse(dlgSettingsClick, dlgFrame.ViewportRows, dlgFrame.MaxScroll, dlgFrame.PickerRows, dlgSettingsHit);
        Eq(null, ui.View().Dialog, "clicking bottom toolbar settings collapses open settings palette dialog");

        // Click Welcome `F1 帮助` to open interactive help overlay.
        var welcomeFrame = layout.Arrange(ui.View() with { SidePanel = null }, 100, 24);
        Require(welcomeFrame.Mouse?.WelcomeRowZones is { Count: > 0 }, "welcome screen publishes clickable hint zones");
        var welcomeEntry = welcomeFrame.Mouse!.WelcomeRowZones!.First();
        var helpZone = welcomeEntry.Value.First(z => z.Action == "help");
        var helpClick = new MouseEvent(0, helpZone.Start, welcomeEntry.Key, false, MouseWheel.None, false, true);
        var helpHit = MouseInput.HitTest(welcomeFrame.Mouse, helpClick);
        Eq(MouseHitKind.WelcomeAction, helpHit.Kind, "welcome help link hits WelcomeAction");
        ui.Mouse(helpClick, welcomeFrame.ViewportRows, welcomeFrame.MaxScroll, welcomeFrame.PickerRows, helpHit);
        Eq(FuiHelpOverlay.ModalTitle, ui.View().Overlay?.Title, "clicking welcome F1 帮助 opens help modal");
        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);

        // Idle boxed composer keeps a clean bottom border without Enter/Ctrl+Enter hint zones.
        Eq(0, frame.Mouse.ComposerBottomZones?.Length ?? 0, "idle composer bottom border has no Enter hint clutter");

        // Sidebar body row click: info tab `权限：` opens /mode or runs mode action without crashing.
        var sidebarFrame = layout.Arrange(ui.View(), 120, 26);
        Require(sidebarFrame.Mouse?.LeftSidebarBodyActions is { Count: > 0 },
            "left sidebar body publishes clickable row actions");
        var statsRow = sidebarFrame.Mouse!.LeftSidebarBodyActions!.First(kv => kv.Value == "stats").Key;
        var sbClick = new MouseEvent(0, 3, statsRow, false, MouseWheel.None, false, true);
        var sbHit = MouseInput.HitTest(sidebarFrame.Mouse, sbClick);
        Eq(MouseHitKind.SidebarBody, sbHit.Kind, "sidebar body row hits SidebarBody");
        Eq("stats", sbHit.Action, "sidebar body row carries its mapped action");
        ui.Mouse(sbClick, sidebarFrame.ViewportRows, sidebarFrame.MaxScroll, sidebarFrame.PickerRows, sbHit);
        Require(ui.View().Lines.Any(l => l.Kind == "info"), "clicking sidebar stats row runs /stats");

        // Right-pane interactive effort selection in /model picker: single-click previews, double-click confirms!
        var modelSession = new EffortWorkbenchSession();
        var modelUi = new TuiController(modelSession, CancellationToken.None);
        Type(modelUi, "/model");
        modelUi.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        for (var i = 0; i < 40 && modelUi.View().Overlay is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        Eq("切换模型", modelUi.View().Overlay?.Title, "/model opens split model picker");
        var modelFrame = layout.Arrange(modelUi.View(), 110, 26);
        modelUi.UpdateLayoutMetrics(110, 0, 0, 0, 0, modelFrame);
        var highHitDef = modelFrame.Mouse!.PickerControlHits!
            .First(h => h.Kind == PickerControlHitKind.DetailOption && h.SettingKey == "effort:high");
        var firstClick = new MouseEvent(0, highHitDef.StartCol + 2, highHitDef.Row, false, MouseWheel.None, false, true, TimestampMs: 1000);
        var firstHit = MouseInput.HitTest(modelFrame.Mouse, firstClick);
        Eq(MouseHitKind.PickerControl, firstHit.Kind, "clicking right-pane effort hits PickerControl");
        modelUi.Mouse(firstClick, modelFrame.ViewportRows, modelFrame.MaxScroll, modelFrame.PickerRows, firstHit);
        Eq("high", modelUi.View().Overlay?.DetailSelectedOption, "single-click previews effort on right pane");
        Eq(null, modelSession.LastModelEffort, "single-click does not submit before double-click");

        var previewFrame = layout.Arrange(modelUi.View(), 110, 26);
        Require(previewFrame.Rows.Any(r => r.Text.Contains("▸ ● high (高)", StringComparison.Ordinal)),
            "previewed effort highlights with active marker in right detail pane");
        var secondClick = new MouseEvent(0, highHitDef.StartCol + 2, highHitDef.Row, false, MouseWheel.None, false, true, TimestampMs: 1250);
        modelUi.Mouse(secondClick, modelFrame.ViewportRows, modelFrame.MaxScroll, modelFrame.PickerRows, firstHit);
        for (var i = 0; i < 40 && modelSession.LastModelEffort is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        Eq("vendor/alpha\nhigh", modelSession.LastModelEffort, "double-clicking right-pane effort immediately confirms model + effort");
        Eq(null, modelUi.View().Overlay, "double-click closes model picker after confirming");

        // Keyboard RightArrow previews effort and Enter submits directly without secondary picker.
        modelSession.LastModelEffort = null;
        Type(modelUi, "/model");
        modelUi.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);
        for (var i = 0; i < 40 && modelUi.View().Overlay is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        modelUi.Key(new('\0', ConsoleKey.RightArrow, false, false, false), 20, 0);
        Eq("max", modelUi.View().Overlay?.DetailSelectedOption, "RightArrow cycles previewed effort in right pane");
        modelUi.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
        for (var i = 0; i < 40 && modelSession.LastModelEffort is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        Eq("vendor/alpha\nmax", modelSession.LastModelEffort, "Enter after effort preview confirms model + previewed effort directly");
        // Bottom toolbar toggle for async `⬢ 模型` and `▣ 权限` pickers: click opens, second click collapses.
        var modelIdleFrame = layout.Arrange(modelUi.View(), 110, 26);
        var modelBtn = modelIdleFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "model");
        var modelBtnClick = new MouseEvent(0, modelBtn.Start, modelIdleFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        modelUi.Mouse(modelBtnClick, modelIdleFrame.ViewportRows, modelIdleFrame.MaxScroll, modelIdleFrame.PickerRows,
            MouseInput.HitTest(modelIdleFrame.Mouse, modelBtnClick));
        for (var i = 0; i < 40 && modelUi.View().Overlay is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        Eq("切换模型", modelUi.View().Overlay?.Title, "first click on bottom toolbar model opens model picker");
        var modelOpenFrame = layout.Arrange(modelUi.View(), 110, 26);
        var modelBtn2 = modelOpenFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "model");
        var modelBtn2Click = new MouseEvent(0, modelBtn2.Start, modelOpenFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        modelUi.Mouse(modelBtn2Click, modelOpenFrame.ViewportRows, modelOpenFrame.MaxScroll, modelOpenFrame.PickerRows,
            MouseInput.HitTest(modelOpenFrame.Mouse, modelBtn2Click));
        Eq(null, modelUi.View().Overlay, "second click on bottom toolbar model collapses model picker");

        var modeBtn = modelIdleFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "mode");
        var modeBtnClick = new MouseEvent(0, modeBtn.Start, modelIdleFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        modelUi.Mouse(modeBtnClick, modelIdleFrame.ViewportRows, modelIdleFrame.MaxScroll, modelIdleFrame.PickerRows,
            MouseInput.HitTest(modelIdleFrame.Mouse, modeBtnClick));
        for (var i = 0; i < 40 && modelUi.View().Overlay is null; i++) { Thread.Sleep(5); modelUi.Update(); }
        Eq("执行模式", modelUi.View().Overlay?.Title, "first click on bottom toolbar mode opens mode picker");
        var modeOpenFrame = layout.Arrange(modelUi.View(), 110, 26);
        var modeBtn2 = modeOpenFrame.Mouse!.ComposerToolbarZones!.First(z => z.Action == "mode");
        var modeBtn2Click = new MouseEvent(0, modeBtn2.Start, modeOpenFrame.Mouse.ComposerToolbarRow, false, MouseWheel.None, false, true);
        modelUi.Mouse(modeBtn2Click, modeOpenFrame.ViewportRows, modeOpenFrame.MaxScroll, modeOpenFrame.PickerRows,
            MouseInput.HitTest(modeOpenFrame.Mouse, modeBtn2Click));
        Eq(null, modelUi.View().Overlay, "second click on bottom toolbar mode collapses mode picker");
    }

    private sealed class EffortWorkbenchSession : TestSession, IFuiWorkbenchSession
    {
        public string? LastModelEffort { get; set; }

        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct)
        {
            if (action == "model")
            {
                IReadOnlyList<FuiChoice> models =
                [
                    new("vendor/alpha", "Alpha",
                        "EFFORT\n○ off (关)\n○ low (低)\n● high (高)\n○ max (最高)\n\nvendor/alpha",
                        Efforts: ["low", "high", "max"], CurrentEffort: "high")
                ];
                return Task.FromResult(models);
            }
            if (action == "mode")
            {
                IReadOnlyList<FuiChoice> modes =
                [
                    new("full", "完全访问"),
                    new("auto", "自动批准"),
                    new("manual", "请求编辑")
                ];
                return Task.FromResult(modes);
            }
            return Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        }

        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            if (action == "model-effort") LastModelEffort = argument;
            return Task.FromResult(new FuiActionResult($"ok:{action}={argument}"));
        }
    }

    private static void LifecycleAndBounds()
    {
        Eq(true, TerminalSurface.MouseOnSequence.Contains("?1000h", StringComparison.Ordinal) &&
            TerminalSurface.MouseOnSequence.Contains("?1006h", StringComparison.Ordinal), "startup enables SGR mouse");
        Eq(true, TerminalSurface.RestoreSequence(true).Contains(TerminalSurface.MouseOffSequence, StringComparison.Ordinal),
            "dispose restoration turns mouse off");
        Eq(true, TerminalSurface.MouseOffSequence.IndexOf("?1006l", StringComparison.Ordinal) <
            TerminalSurface.MouseOffSequence.IndexOf("?1000l", StringComparison.Ordinal), "SGR is disabled before tracking");
        Eq(false, MouseInput.CanEnableMouse(true, false, true, true, null), "redirected input cannot enable mouse");
        Eq(false, MouseInput.CanEnableMouse(false, true, true, true, null), "redirected output cannot enable mouse");
        Eq(false, MouseInput.CanEnableMouse(false, false, false, true, null), "unattached Windows console cannot enable mouse");
        Eq(false, MouseInput.CanEnableMouse(false, false, false, false, "dumb"), "dumb terminal cannot enable mouse");
        Eq(true, MouseInput.CanEnableMouse(false, false, false, false, "xterm-256color"), "interactive terminal can enable mouse");

        var layout = new TerminalLayout();
        var tiny = layout.Arrange(new TuiView("/", "S", "M", "", [], "", 0, 0, null), 1, 1);
        Eq(false, MouseInput.HitTest(tiny.Mouse, new MouseEvent(0, 0, 0, false, MouseWheel.None, false, true)).Kind
            == MouseHitKind.PickerItem, "tiny frame cannot fabricate a picker hit");
        Eq(false, MouseInput.TryParse("\x1b[<0;1;1M".Replace('0', '\u0001'), out _), "control character is rejected");
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var c in text) ui.Key(new(c, (ConsoleKey)0, false, false, false), 10, 30);
    }

    private static void Key(TuiController ui, ConsoleKey key) =>
        ui.Key(new('\0', key, false, false, false), 10, 30);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static ConsoleKey TypedKey(char c) => c switch
    {
        >= 'a' and <= 'z' => ConsoleKey.A + (c - 'a'),
        >= 'A' and <= 'Z' => ConsoleKey.A + (c - 'A'),
        >= '0' and <= '9' => ConsoleKey.D0 + (c - '0'),
        '[' => ConsoleKey.Oem4,
        '<' => ConsoleKey.OemComma,
        ';' => ConsoleKey.Oem1,
        _ => (ConsoleKey)0
    };

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{context}: expected [{expected}], got [{actual}]");
    }

    private class TestSession : ITuiSession
    {
        public string Project => "project";
        public string Id => "session-id";
        public string? Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public Channel<TuiEvent> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>();
        public ChannelReader<TuiEvent> Events => Channel.Reader;
        public List<string> Sent { get; } = [];
        public List<(string Id, bool Allow)> Answers { get; } = [];
        public List<string> SessionAnswers { get; } = [];
        public Task SendAsync(string text, CancellationToken ct) { Sent.Add(text); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) { Answers.Add((id, allow)); return Task.CompletedTask; }
        public Task RespondForSessionAsync(string id, CancellationToken ct) { SessionAnswers.Add(id); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
