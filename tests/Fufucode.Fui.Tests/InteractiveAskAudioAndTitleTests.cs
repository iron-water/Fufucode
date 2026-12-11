using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Hosting;
using Fufucode.Fui;

namespace Fufucode.Fui.Tests;

internal static class InteractiveAskAudioAndTitleTests
{
    internal static async Task RunAsync()
    {
        AudioSynthesizerProducesValidWavForAllPresets();
        await MultiEventNotificationsAndSoundAuditionAsync();
        DynamicTitleBarAndRenameModes();
        await EveryTurnAutoTitleAndManualAiRenameAsync();
        await AskUserPrimitiveAndTuiWidgetEndToEndAsync();
        AskUserMouseDoubleClickTests();
        AskUserToolCardProjection();
        MutedGrayContrastAndNoDoubleDimming();
        await HostElevationHeaderDialogAndRestartAsync();
    }

    private static void AudioSynthesizerProducesValidWavForAllPresets()
    {
        foreach (var preset in FuiAudioPlayer.Presets)
        {
            if (preset.Id == FuiAudioPlayer.OffId) continue;
            var wav = FuiAudioPlayer.SynthesizeWav(preset.Id);
            Require(wav.Length > 44, $"preset {preset.Id} generates non-empty WAV");
            Require(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" &&
                    Encoding.ASCII.GetString(wav, 8, 4) == "WAVE" &&
                    Encoding.ASCII.GetString(wav, 12, 4) == "fmt " &&
                    Encoding.ASCII.GetString(wav, 36, 4) == "data",
                $"preset {preset.Id} emits valid RIFF/WAVE PCM header");
        }
        Eq("chime", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Complete), "default complete chime");
        Eq("pulse", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Attention), "default attention chime");
        Eq("alert", FuiAudioPlayer.SoundIdFor(FuiSettings.Default, FuiNotificationEventKind.Error), "default error chime");
        Eq("off", FuiAudioPlayer.SoundIdFor(FuiSettings.Default with { NotificationSound = false }, FuiNotificationEventKind.Complete),
            "master sound switch mutes all chimes");
    }

    private static async Task MultiEventNotificationsAndSoundAuditionAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-notify-audio-");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            var played = new List<(string Timbre, bool Sync)>();
            var desktopNotices = new List<string>();
            var session = new WaveDialogSession();
            var ui = new TuiController(
                session,
                CancellationToken.None,
                dataRoot: root.FullName,
                settings: store,
                notification: (_, _, body) => desktopNotices.Add(body),
                soundPlayer: (timbre, sync) => played.Add((timbre, sync)));

            // 1. Completed turn plays complete chime.
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "ok"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "chime"), "completed turn triggers default complete chime");
            Require(desktopNotices.Any(n => n.Contains("回合已完成", StringComparison.Ordinal)), "completed turn emits desktop notification");

            // 2. Approval / Q&A plays distinct attention chime.
            played.Clear();
            session.Emit(new TuiEvent.Approval("ap-1", "allow run_command?"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "pulse"), "approval request triggers distinct attention chime");
            session.Emit(new TuiEvent.ApprovalClosed("ap-1"));
            ui.Update();
            ui.Painted(0, true);

            // 3. Failed turn plays distinct error chime.
            played.Clear();
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Failed, "HTTP 500"));
            ui.Update();
            Require(played.Any(p => p.Timbre == "alert"), "failed turn triggers distinct error chime");

            // 4. Settings sound audition: open /settings notifications, press Enter on sound-complete, move down => immediate preview!
            played.Clear();
            Type(ui, "/settings notifications");
            Submit(ui);
            var view = ui.View();
            Require(view.Overlay is { Title: var title } && title.Contains("通知与提示音", StringComparison.Ordinal),
                $"/settings notifications opens dedicated notification & audio submenu (got overlay={view.Overlay?.Title ?? "<null>"}, draft={view.Draft})");

            // Select "sound-complete" and press Enter to open 1-click audition picker.
            var items = view.Overlay!.Items;
            var completeIdx = -1;
            for (var i = 0; i < items.Count; i++)
                if (items[i].Value == "sound-complete") { completeIdx = i; break; }
            Require(completeIdx >= 0, "sound-complete setting listed in notifications submenu");
            for (var step = 0; step < items.Count && ui.View().Overlay!.Selected != completeIdx; step++)
                ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            ui.Update();
            Require(ui.View().Overlay is { Title: var pickTitle } && pickTitle.Contains("试听", StringComparison.Ordinal),
                "Enter on sound setting opens live audition picker");

            // Moving down to "marimba" plays live preview immediately.
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 20, 0);
            ui.Update();
            Require(played.Any(p => p.Timbre == "marimba"), "moving cursor in sound picker immediately auditions timbre");

            // Pressing Enter saves "marimba" to disk!
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            ui.Update();
            Eq("marimba", FuiSettingsStore.Load(root.FullName).Current.SoundOnComplete,
                "chosen timbre persists cleanly to settings.json");
            await Task.CompletedTask;
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void DynamicTitleBarAndRenameModes()
    {
        var baseView = new TuiView(@"C:\Projects\Fufucode", "s1", "m", "就绪", [], "", 0, 0, null, SessionTitle: "测试标题");
        var busy0 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true }, 0);
        var busy1 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true }, 350);
        Require(busy0.StartsWith("◐ ", StringComparison.Ordinal) && busy1.StartsWith("◓ ", StringComparison.Ordinal),
            "working terminal title bar rotates live spinner glyph across ticks");

        var think0 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true, LiveThinkingLine = "正在分析" }, 0);
        var think1 = FuiTerminalTitle.FormatWindowTitle(baseView with { Busy = true, LiveThinkingLine = "正在分析" }, 350);
        Require(think0.StartsWith("♪ ", StringComparison.Ordinal) && think1.StartsWith("♫ ", StringComparison.Ordinal),
            "thinking terminal title bar animates musical note glyph dynamically");

        var errTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Status = "回合失败" }, 1000);
        Require(errTitle.StartsWith("× ", StringComparison.Ordinal), "failed idle state reflects × glyph in title bar");

        var intTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Status = "已中断" }, 1000);
        Require(intTitle.StartsWith("■ ", StringComparison.Ordinal), "interrupted idle state reflects ■ glyph in title bar");

        var localConfirm = new FuiDialogView("confirm:config-reset", "确认重置", null, [], [], 0, 0, 0, "", IsExtensionDialog: false);
        var localTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Dialog = localConfirm }, 0);
        Require(localTitle.StartsWith("✦ ", StringComparison.Ordinal), "local confirm dialog with colon ID does not trigger ask_user glyph");

        var extDialog = new FuiDialogView("ask_user:d1", "模型提问", null, [], [], 0, 0, 0, "", IsExtensionDialog: true);
        var askTitle = FuiTerminalTitle.FormatWindowTitle(baseView with { Dialog = extDialog }, 0);
        Require(askTitle.StartsWith("? ", StringComparison.Ordinal), "extension dialog triggers ask_user glyph in title bar");
    }

    private static async Task EveryTurnAutoTitleAndManualAiRenameAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-title-modes-");
        try
        {
            var store = FuiSettingsStore.Load(root.FullName);
            store.Update(s => s with { AutoTitleMode = "every" });
            var session = new WaveDialogSession();
            var ui = new TuiController(session, CancellationToken.None, dataRoot: root.FullName, settings: store);

            // Turn 1
            session.Emit(new TuiEvent.Message("u1", "user", "第一步：修表格"));
            session.Emit(new TuiEvent.Message("a1", "assistant", "已修复表格渲染"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-1"; });
            Eq(1, session.GenerateCalls, "every-turn mode names turn 1");

            // Turn 2 updates title again because NameUserSet == false!
            session.Emit(new TuiEvent.Message("u2", "user", "第二步：加音频通知"));
            session.Emit(new TuiEvent.Message("a2", "assistant", "已实现提示音系统"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-2"; });
            Eq(2, session.GenerateCalls, "every-turn mode updates title after turn 2");

            // Manual user lock prevents automatic overwrite on turn 3
            session.UserLockedName = true;
            session.Emit(new TuiEvent.Message("u3", "user", "第三步：别改我的名字"));
            session.Emit(new TuiEvent.Message("a3", "assistant", "好的"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            ui.Update();
            await Task.Delay(80);
            ui.Update();
            Eq(2, session.GenerateCalls, "every-turn mode respects manually renamed title");

            // Human-triggered /rename auto overrides and unlocks UserLockedName so every-mode resumes!
            Type(ui, "/rename auto");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-3"; });
            Eq(3, session.GenerateCalls, "/rename auto triggers manual AI summarize & rename");
            Require(!session.UserLockedName, "/rename auto clears manual name lock");

            // Turn 4 updates again after unlock
            session.Emit(new TuiEvent.Message("u4", "user", "第四步：交回自动命名"));
            session.Emit(new TuiEvent.Message("a4", "assistant", "已交回"));
            session.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { ui.Update(); return session.SessionTitle == "AI标题-4"; });
            Eq(4, session.GenerateCalls, "every-turn mode resumes automatic rename after /rename auto unlock");

            // Bare /rename opens 2-option rename mode menu (manual vs AI) in every/first modes.
            Type(ui, "/rename");
            Submit(ui);
            Require(ui.View().Overlay is { Items.Count: 2 } menu &&
                    menu.Items.Any(c => c.Value == "manual") &&
                    menu.Items.Any(c => c.Value == "ai"),
                "bare /rename offers both manual input and AI summarize rename");
            ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 0);

            // Full-auto every-X-turns (X = 3): Turn 1 names immediately, Turns 2 & 3 skip, Turn 4 updates.
            store.Update(s => s with { AutoTitleMode = "every", AutoTitleInterval = 3 });
            var intervalSession = new WaveDialogSession();
            var intervalUi = new TuiController(intervalSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            intervalSession.Emit(new TuiEvent.Message("u1", "user", "第1轮任务"));
            intervalSession.Emit(new TuiEvent.Message("a1", "assistant", "第1轮完成"));
            intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { intervalUi.Update(); return intervalSession.SessionTitle == "AI标题-1"; });
            Eq(1, intervalSession.GenerateCalls, "every-X-turns names untitled session immediately on turn 1");

            for (var t = 2; t <= 3; t++)
            {
                intervalSession.Emit(new TuiEvent.Message($"u{t}", "user", $"第{t}轮"));
                intervalSession.Emit(new TuiEvent.Message($"a{t}", "assistant", $"回复{t}"));
                intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
                intervalUi.Update();
                await Task.Delay(60);
                intervalUi.Update();
                Eq(1, intervalSession.GenerateCalls, $"every-3-turns skips turn {t}");
            }

            intervalSession.Emit(new TuiEvent.Message("u4", "user", "第4轮总结"));
            intervalSession.Emit(new TuiEvent.Message("a4", "assistant", "完成第4轮"));
            intervalSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            await WaitUntilAsync(() => { intervalUi.Update(); return intervalSession.SessionTitle == "AI标题-2"; });
            Eq(2, intervalSession.GenerateCalls, "every-3-turns refreshes title after 3 additional completed turns");

            // Semi-auto ("semi"): no automatic naming on turn completion; bare /rename triggers AI summarize directly.
            store.Update(s => s with { AutoTitleMode = "semi" });
            var semiSession = new WaveDialogSession();
            var semiUi = new TuiController(semiSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            semiSession.Emit(new TuiEvent.Message("u1", "user", "半自动命名测试"));
            semiSession.Emit(new TuiEvent.Message("a1", "assistant", "收到"));
            semiSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            semiUi.Update();
            await Task.Delay(60);
            semiUi.Update();
            Eq(0, semiSession.GenerateCalls, "semi-auto mode does not auto-name after turn completion");
            Type(semiUi, "/rename");
            Submit(semiUi);
            await WaitUntilAsync(() => { semiUi.Update(); return semiSession.SessionTitle == "AI标题-1"; });
            Eq(1, semiSession.GenerateCalls, "semi-auto bare /rename directly triggers AI summarize & rename");

            // Full-manual ("off"): no automatic naming; bare /rename goes straight to inline manual edit.
            store.Update(s => s with { AutoTitleMode = "off" });
            var manualSession = new WaveDialogSession();
            var manualUi = new TuiController(manualSession, CancellationToken.None, dataRoot: root.FullName, settings: store);
            manualSession.Emit(new TuiEvent.Message("u1", "user", "全人工命名测试"));
            manualSession.Emit(new TuiEvent.Message("a1", "assistant", "收到"));
            manualSession.Emit(new TuiEvent.TurnFinished(FuiTurnOutcome.Completed, "done"));
            manualUi.Update();
            await Task.Delay(60);
            manualUi.Update();
            Eq(0, manualSession.GenerateCalls, "full-manual mode does not auto-name");
            Type(manualUi, "/rename");
            Submit(manualUi);
            Require(manualUi.View().Overlay is null && manualUi.View().InlineEditHint is not null,
                "full-manual bare /rename enters direct inline manual rename without picker");

            // Verify autoTitleInterval persists through settings JSON round-trip.
            store.Update(s => s with { AutoTitleMode = "every", AutoTitleInterval = 5 });
            var reloaded = FuiSettingsStore.Load(root.FullName).Current;
            Eq("every", reloaded.AutoTitleMode, "AutoTitleMode persists");
            Eq(5, reloaded.AutoTitleInterval, "AutoTitleInterval persists");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static async Task AskUserPrimitiveAndTuiWidgetEndToEndAsync()
    {
        // 1. Primitive descriptor & PlanSafe verification + headless fallback + handler round-trip.
        var desc = ProductionToolDispatcher.Describe("ask_user");
        Require(desc.PlanSafe && !desc.ChangesWorkspace && desc.Source == ToolSource.Primitive,
            "ask_user is a PlanSafe FUMO kernel primitive alongside update_plan");
        Require(ProductionToolDispatcher.GetBuiltinToolDefinitions().Any(d => d.Name == "ask_user"),
            "ask_user is registered in builtin tool definitions");

        var tempDir = Directory.CreateTempSubdirectory("fui-ask-prim-");
        try
        {
            var dispatcher = new ProductionToolDispatcher(tempDir.FullName) { Mode = PermissionMode.Plan };
            const string askArgs = """
                {
                  "title": "确认实现细节",
                  "questions": [
                    {
                      "id": "arch",
                      "header": "存储方案",
                      "question": "希望使用哪种本地存储？",
                      "options": [
                        { "label": "SQLite", "description": "单文件事务安全", "recommended": true },
                        { "label": "JSONL", "description": "纯文本易查看" }
                      ]
                    },
                    {
                      "id": "features",
                      "header": "附加能力",
                      "question": "需要哪些辅助能力？",
                      "multi_select": true,
                      "options": [
                        { "label": "提示音" },
                        { "label": "桌面通知" }
                      ]
                    }
                  ]
                }
                """;

            // Headless without handler returns clean error without hanging.
            var noUiRes = await dispatcher.DispatchAsync(new PureToolCall("c0", "ask_user", askArgs));
            Require(!noUiRes.Success && noUiRes.Content.Contains("交互式问答界面", StringComparison.Ordinal),
                "ask_user fails cleanly in headless mode without blocking");

            // With handler in Plan mode succeeds cleanly!
            dispatcher.AskUserHandler = (req, _) => Task.FromResult(new UserQuestionResponse(
                Cancelled: false,
                Answers:
                [
                    new UserQuestionAnswer("arch", ["SQLite"]),
                    new UserQuestionAnswer("features", ["提示音", "桌面通知"], "音量适中")
                ]));
            var okRes = await dispatcher.DispatchAsync(new PureToolCall("c1", "ask_user", askArgs));
            Require(okRes.Success &&
                    okRes.Content.Contains("\"status\":\"answered\"", StringComparison.Ordinal) &&
                    okRes.Content.Contains("SQLite", StringComparison.Ordinal) &&
                    okRes.Content.Contains("音量适中", StringComparison.Ordinal),
                "ask_user executes in Plan mode and returns structured answers JSON");

            // 2. Interactive TUI multi-question widget keyboard flow + attention chime!
            var played = new List<string>();
            var session = new WaveDialogSession();
            var ui = new TuiController(session, CancellationToken.None, soundPlayer: (t, _) => played.Add(t));
            session.Emit(new TuiEvent.DialogRequest("req-1", "ask_user", "确认实现细节", PayloadJson: askArgs));
            ui.Update();

            Require(played.Contains("pulse"), "opening ask_user Q&A dialog plays attention chime");
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.Tabs is { Count: 2 },
                "multi-question ask_user opens tabbed interactive FuiDialog");

            var frame = new TerminalLayout().Arrange(ui.View(), 100, 28);
            var text = string.Join('\n', frame.Rows.Select(r => r.Text));
            Require(text.Contains("存储方案", StringComparison.Ordinal) &&
                    text.Contains("附加能力", StringComparison.Ordinal) &&
                    text.Contains("★ 推荐", StringComparison.Ordinal) &&
                    text.Contains("单文件事务安全", StringComparison.Ordinal),
                "FuiDialogPanel renders question tabs, recommended badge, and option descriptions");

            // Question 1: press Down to choose "JSONL", then Enter advances to Question 2!
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 28, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 28, 0);
            ui.Update();
            Require(ui.ActiveDialog is not null && ui.ActiveDialog.ActiveTabIndex == 1,
                "Enter on question 1 advances smoothly to question 2 without closing");

            // Question 2 (multi-select): Space checks option 1 ("提示音"), Down + Space checks option 2 ("桌面通知"), Enter submits!
            ui.Key(new(' ', ConsoleKey.Spacebar, false, false, false), 28, 0);
            ui.Key(new('\0', ConsoleKey.DownArrow, false, false, false), 28, 0);
            ui.Key(new(' ', ConsoleKey.Spacebar, false, false, false), 28, 0);
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 28, 0);
            ui.Update();

            Require(ui.ActiveDialog is null, "Enter on final question submits and closes Q&A dialog");
            Require(session.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } json } &&
                    json.Contains("JSONL", StringComparison.Ordinal) &&
                    json.Contains("提示音", StringComparison.Ordinal) &&
                    json.Contains("桌面通知", StringComparison.Ordinal),
                "submitted Q&A response carries all multi-question selections back to FUMO");
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    private static void AskUserMouseDoubleClickTests()
    {
        static void ClickRadio(TuiController ui, TerminalLayout layout, int subIndex, double timestampMs)
        {
            var frame = layout.Arrange(ui.View(), 100, 28);
            ui.UpdateLayoutMetrics(100, 0, 0, 0, 0, frame);
            var hitInfo = frame.Mouse!.DialogHits!
                .First(h => h.Kind == FuiDialogHitKind.RadioOption && h.SubIndex == subIndex);
            var ev = new MouseEvent(0, hitInfo.StartCol + 2, hitInfo.Row, false, MouseWheel.None, false, true, timestampMs);
            ui.Mouse(ev, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, ev));
            ui.Update();
        }

        // 1. Single-question ask_user: single click selects without submitting; clicking another option does not submit;
        //    double-clicking an option confirms and submits immediately.
        var singleArgs = """
            {
              "title": "选择构建方式",
              "questions": [
                {
                  "id": "build",
                  "header": "构建",
                  "question": "选择默认构建配置",
                  "allow_custom": true,
                  "options": [
                    { "label": "Debug", "description": "快速增量构建" },
                    { "label": "Release", "description": "优化发布构建", "recommended": true }
                  ]
                }
              ]
            }
            """;
        var layout = new TerminalLayout();
        var session1 = new WaveDialogSession();
        var ui1 = new TuiController(session1, CancellationToken.None);
        session1.Emit(new TuiEvent.DialogRequest("req-dbl-1", "ask_user", "选择构建方式", PayloadJson: singleArgs));
        ui1.Update();
        Require(ui1.ActiveDialog is not null, "single-question ask_user dialog opens");

        // Single click option 0 (Debug) -> selects Debug, stays open.
        ClickRadio(ui1, layout, subIndex: 0, timestampMs: 1000);
        Require(ui1.ActiveDialog is not null && ui1.ActiveDialog.FindField("choice")?.SelectedIndex == 0,
            "single click selects option 0 without closing dialog");
        Require(session1.LastDialogResponse is null, "single click does not submit response");

        // Rapid click on a DIFFERENT option (option 1: Release) -> switches selection, stays open (not double-click).
        ClickRadio(ui1, layout, subIndex: 1, timestampMs: 1120);
        Require(ui1.ActiveDialog is not null && ui1.ActiveDialog.FindField("choice")?.SelectedIndex == 1,
            "rapid click on different option switches choice without submitting");
        Require(session1.LastDialogResponse is null, "switching options does not trigger double-click submit");

        // Second click on option 1 within 650ms -> double-click confirms & submits!
        ClickRadio(ui1, layout, subIndex: 1, timestampMs: 1280);
        Require(ui1.ActiveDialog is null, "double-click on radio option submits and closes single-question ask_user dialog");
        Require(session1.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } json1 } &&
                json1.Contains("\"Release\"", StringComparison.Ordinal),
            "double-click submit sends the double-clicked option value");

        // 2. Double-clicking "其他（自定义输入）" with empty custom text focuses the custom input instead of submitting empty.
        var sessionCustom = new WaveDialogSession();
        var uiCustom = new TuiController(sessionCustom, CancellationToken.None);
        sessionCustom.Emit(new TuiEvent.DialogRequest("req-dbl-custom", "ask_user", "选择构建方式", PayloadJson: singleArgs));
        uiCustom.Update();
        ClickRadio(uiCustom, layout, subIndex: 2, timestampMs: 2000);
        ClickRadio(uiCustom, layout, subIndex: 2, timestampMs: 2150);
        Require(uiCustom.ActiveDialog is not null && uiCustom.ActiveDialog.FocusedField?.Id == "custom",
            "double-clicking 'Other' with empty custom text focuses custom input rather than submitting empty");
        Require(sessionCustom.LastDialogResponse is null, "empty custom option double-click keeps dialog open");

        // 3. Multi-question ask_user: double-clicking Q1 option advances to Q2 and resets double-click state so
        //    clicking the same option index on Q2 right away does NOT accidentally submit Q2; a second click submits all!
        var multiArgs = """
            {
              "title": "两题确认",
              "questions": [
                {
                  "id": "q1",
                  "header": "第一题",
                  "question": "选数据库",
                  "allow_custom": false,
                  "options": [
                    { "label": "SQLite" },
                    { "label": "JSONL" }
                  ]
                },
                {
                  "id": "q2",
                  "header": "第二题",
                  "question": "选主题",
                  "allow_custom": false,
                  "options": [
                    { "label": "Dark" },
                    { "label": "Light" }
                  ]
                }
              ]
            }
            """;
        var sessionMulti = new WaveDialogSession();
        var uiMulti = new TuiController(sessionMulti, CancellationToken.None);
        sessionMulti.Emit(new TuiEvent.DialogRequest("req-dbl-multi", "ask_user", "两题确认", PayloadJson: multiArgs));
        uiMulti.Update();
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3000);
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3150);
        Require(uiMulti.ActiveDialog is not null && uiMulti.ActiveDialog.ActiveTabIndex == 1,
            "double-clicking Q1 radio option advances smoothly to Q2");
        Require(sessionMulti.LastDialogResponse is null, "Q1 double-click does not submit before Q2");

        // Immediate single click on Q2 option 1 (only 100ms after Q1 double-click!) must NOT confirm Q2 yet.
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3250);
        Require(uiMulti.ActiveDialog is not null && uiMulti.ActiveDialog.ActiveTabIndex == 1,
            "first click on Q2 option 1 does not inherit Q1 double-click state");
        Require(sessionMulti.LastDialogResponse is null, "Q2 single click keeps dialog open");

        // Second click on Q2 option 1 confirms and submits both answers.
        ClickRadio(uiMulti, layout, subIndex: 1, timestampMs: 3420);
        Require(uiMulti.ActiveDialog is null, "double-click on final question radio submits and closes dialog");
        Require(sessionMulti.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: { Length: > 0 } jsonMulti } &&
                jsonMulti.Contains("\"JSONL\"", StringComparison.Ordinal) &&
                jsonMulti.Contains("\"Light\"", StringComparison.Ordinal),
            "multi-question double-click response contains selections from both questions");

        // 4. Extension "select" radio dialog also supports double-click confirm.
        var sessionSel = new WaveDialogSession();
        var uiSel = new TuiController(sessionSel, CancellationToken.None);
        sessionSel.Emit(new TuiEvent.DialogRequest("req-sel-1", "select", "选择目标", Options: ["Alpha", "Beta"]));
        uiSel.Update();
        ClickRadio(uiSel, layout, subIndex: 1, timestampMs: 4000);
        Require(uiSel.ActiveDialog is not null, "single click in select dialog keeps dialog open");
        ClickRadio(uiSel, layout, subIndex: 1, timestampMs: 4180);
        Require(uiSel.ActiveDialog is null &&
                sessionSel.LastDialogResponse is { Kind: PiExtensionUiResponseKind.Value, Value: "Beta" },
            "double-click in select dialog confirms chosen option");
    }

    private static void AskUserToolCardProjection()
    {
        var card = ToolCallProjection.Project(new ToolCallSnapshot(
            "ask_user",
            """{"title":"架构确认","questions":[{"id":"q1","header":"方案","question":"选哪套方案？"}]}""",
            ToolCallStatus.Completed,
            Output: """{"status":"answered","answers":[{"id":"q1","header":"方案","selected":["SQLite"]}]}"""));
        Eq(ToolCardKind.AskUser, card.Kind, "ask_user classifies as ToolCardKind.AskUser");
        Eq("问答", card.Verb, "ask_user verb is 问答");
        Require(card.Sections.Any(s => s.Title == "回答" && s.Lines.Any(l => l.Text.Contains("SQLite", StringComparison.Ordinal))),
            "ask_user tool card projects structured answers cleanly");
    }

    private static void MutedGrayContrastAndNoDoubleDimming()
    {
        var dark = TuiTheme.Resolve("dark", colorTerm: "truecolor");
        var quietStyle = dark.Style(Ink.Quiet);
        Require(!quietStyle.StartsWith("\x1b[2;", StringComparison.Ordinal) &&
                !quietStyle.StartsWith("\x1b[2m", StringComparison.Ordinal) &&
                quietStyle == "\x1b[38;2;166;176;188m",
            $"TrueColor Quiet ink avoids ANSI SGR 2 double-dimming and uses crisp #A6B0BC (got {quietStyle.Replace("\x1b", "\\x1b")})");
    }

    private static async Task HostElevationHeaderDialogAndRestartAsync()
    {
        var previousOverride = HostElevation.IsElevatedOverrideForTesting;
        try
        {
            var layout = new TerminalLayout();
            var baseView = new TuiView(@"C:\Projects\Fufucode", "s1", "m", "就绪", [], "", 0, 0, null);

            // 1. Normal client + normal host -> no elevation badge.
            var normalFrame = layout.Arrange(baseView with { ClientIsElevated = false, HostIsElevated = false }, 100, 20);
            Require(!normalFrame.Rows[0].Text.Contains("宿主", StringComparison.Ordinal) &&
                    !normalFrame.Rows[0].Text.Contains("管理员", StringComparison.Ordinal),
                "matched normal terminal + normal host shows no elevation badge");

            // 2. Admin client + normal host -> amber mismatch badge + clickable header zone.
            var adminOnUserFrame = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = false }, 100, 20);
            Require(adminOnUserFrame.Rows[0].Text.Contains("⚠ 宿主普通权限", StringComparison.Ordinal),
                "admin terminal connected to normal host shows mismatch badge in header");
            Require(adminOnUserFrame.Mouse?.HeaderZones?.Any(z => z.Action == "host-elevation") == true,
                "mismatch header badge exposes clickable host-elevation action");
            var adminOnUserNarrow = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = false }, 64, 20);
            Require(adminOnUserNarrow.Rows[0].Text.Contains("⚠ 普通宿主", StringComparison.Ordinal),
                "narrow terminal uses compact mismatch badge");

            // 3. Normal client + admin host -> red caution badge.
            var userOnAdminFrame = layout.Arrange(baseView with { ClientIsElevated = false, HostIsElevated = true }, 100, 20);
            Require(userOnAdminFrame.Rows[0].Text.Contains("⚠ 宿主管理员", StringComparison.Ordinal),
                "normal terminal connected to elevated host shows warning badge in header");

            // 4. Admin client + admin host -> matched admin badge.
            var bothAdminFrame = layout.Arrange(baseView with { ClientIsElevated = true, HostIsElevated = true }, 100, 20);
            Require(bothAdminFrame.Rows[0].Text.Contains("⚡ 管理员", StringComparison.Ordinal),
                "matched admin terminal + admin host shows active admin badge");

            // 5. TuiController startup mismatch notice (emitted once per epoch), /host dialog, and restart trigger.
            HostElevation.IsElevatedOverrideForTesting = () => true;
            var session = new WaveDialogSession { HostIsElevated = false, HostPid = 4321, HostEpoch = "epoch-a" };
            var ui = new TuiController(session, CancellationToken.None);
            var noticeCount = ui.View().Lines.Count(l => l.Kind == "info" && l.Text.Contains("FumoHost 为普通用户权限", StringComparison.Ordinal));
            Eq(1, noticeCount, "admin terminal on normal host emits one startup mismatch notice");

            // Subsequent status events for the same epoch must not duplicate the notice.
            session.Emit(new TuiEvent.Status("就绪", false));
            ui.Update();
            Eq(1, ui.View().Lines.Count(l => l.Kind == "info" && l.Text.Contains("FumoHost 为普通用户权限", StringComparison.Ordinal)),
                "same host epoch does not duplicate elevation mismatch notice");

            // /host opens dialog with live elevation snapshot and primary restart button.
            Type(ui, "/host");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return ui.ActiveDialog?.Id == "host-elevation"; });
            Require(ui.ActiveDialog!.Buttons.Any(b => b.Id == "restart" && b.Primary),
                "/host dialog promotes restart button when permissions mismatch");

            // Confirming primary button restarts host (graceful) and aligns elevation.
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 0);
            await WaitUntilAsync(() => { ui.Update(); return session.RestartCalls == 1; });
            Eq(false, session.LastRestartForce, "primary restart button uses graceful host restart");
            Require(ui.View().Lines.Any(l => l.Text.Contains("已重启 FumoHost", StringComparison.Ordinal)),
                "host restart reports completion notice");

            // /host restart force passes force: true.
            Type(ui, "/host restart force");
            Submit(ui);
            await WaitUntilAsync(() => { ui.Update(); return session.RestartCalls == 2; });
            Eq(true, session.LastRestartForce, "/host restart force forwards force=true");
        }
        finally
        {
            HostElevation.IsElevatedOverrideForTesting = previousOverride;
        }
    }

    private static void Type(TuiController ui, string text)
    {
        foreach (var ch in text)
            ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 0);
    }

    private static void Submit(TuiController ui) =>
        ui.Key(new('\r', ConsoleKey.Enter, false, false, true), 20, 0);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(15);
        }
        throw new InvalidOperationException("Timed out waiting for async condition.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected <{expected}>, got <{actual}>");
    }

    private sealed class WaveDialogSession : ITuiSession, IFuiDialogSession, IFuiSessionTitleSession, IFuiSessionSyncSession, IFuiWorkbenchSession, IFuiStatusProvider, IFuiHostControlSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Project => @"C:\Projects\Fufucode";
        public string Id => "wave-ask-1";
        public string? Model => "test/model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public string? SessionTitle { get; private set; }
        public int GenerateCalls { get; private set; }
        public bool UserLockedName { get; set; }
        public bool? HostIsElevated { get; set; }
        public int? HostPid { get; set; }
        public string? HostEpoch { get; set; }
        public int RestartCalls { get; private set; }
        public bool LastRestartForce { get; private set; }
        public PiExtensionUiResponse? LastDialogResponse { get; private set; }

        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
        {
            LastDialogResponse = response;
            return Task.CompletedTask;
        }
        public Task<string?> GenerateAutoTitleAsync(string userPrompt, string assistantReply, string? preferredModel, CancellationToken ct)
        {
            GenerateCalls++;
            return Task.FromResult<string?>($"AI标题-{GenerateCalls}");
        }
        public Task RenameSessionAsync(string title, CancellationToken ct)
        {
            SessionTitle = title;
            return Task.CompletedTask;
        }
        public Task RenameSessionByAiAsync(string title, bool unlockUserSet, CancellationToken ct)
        {
            SessionTitle = title;
            if (unlockUserSet) UserLockedName = false;
            return Task.CompletedTask;
        }
        public string? LoadPersistedDraft() => null;
        public void SavePersistedDraft(string text) { }
        public bool CanAutoTitle() => !UserLockedName && GenerateCalls == 0;
        public bool IsNameUserSet => UserLockedName;
        public void MarkAutoTitleAttempted() { }
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string command, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string command, string argument, CancellationToken ct) =>
            Task.FromResult(new FuiActionResult("ok"));
        public Task<FuiHostElevationSnapshot> ReadHostElevationAsync(CancellationToken ct) =>
            Task.FromResult(new FuiHostElevationSnapshot(
                HostElevation.IsCurrentProcessElevated(),
                HostIsElevated ?? false,
                HostPid ?? 1000,
                HostEpoch ?? "test-epoch",
                LiveSessions: 1,
                ActiveTurns: 0,
                WaitingTurns: 0));
        public Task<HostWelcome> RestartHostAsync(bool force, CancellationToken ct)
        {
            RestartCalls++;
            LastRestartForce = force;
            var elevated = HostElevation.IsCurrentProcessElevated();
            HostIsElevated = elevated;
            HostPid = 9000 + RestartCalls;
            HostEpoch = $"epoch-restarted-{RestartCalls}";
            return Task.FromResult(new HostWelcome(HostProtocol.Version, HostEpoch, HostPid.Value, @"C:\Data", elevated));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
