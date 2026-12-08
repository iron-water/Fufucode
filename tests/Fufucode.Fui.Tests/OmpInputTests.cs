using System.Text;
using System.Threading.Channels;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Security;
using Fufucode.Fui;
using SkiaSharp;

namespace Fufucode.Fui.Tests;

internal static class OmpInputTests
{
    private static readonly byte[] TinyPng = CreateTinyPng();

    private static byte[] CreateTinyPng()
    {
        using var bitmap = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.SetPixel(0, 0, SKColors.Red);
        bitmap.SetPixel(1, 0, SKColors.Green);
        bitmap.SetPixel(0, 1, SKColors.Blue);
        bitmap.SetPixel(1, 1, SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    internal static async Task RunAsync()
    {
        FoldedPasteNeverBecomesCommand();
        SqliteInputHistoryAndCleanup();
        await ExtractorAllowsHumanAttachmentsRegardlessOfSecurityPolicyAsync();
        await PartialQueueFailureDoesNotDuplicateAsync();
        await DequeuePreservesDraftAtomsAndImagesAsync();
        await ShellPermissionAndCancelAsync();
        await DroppedPathAndImageChipsAsync();
        WheelScrollStepIsOneLine();
    }

    private static void FoldedPasteNeverBecomesCommand()
    {
        var session = new InputTestSession();
        var controller = new TuiController(session, CancellationToken.None);
        var pastedSlash = "/help\n" + string.Join("\n", Enumerable.Range(2, 12).Select(i => $"line {i}"));
        Require(controller.PasteText(pastedSlash), "long paste inserts folded atom");
        Require(controller.View().Draft.StartsWith("[📄 #1", StringComparison.Ordinal),
            "long paste collapses into an atom token");

        controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
        controller.Update();
        Eq(1, session.Sent.Count, "submitting folded paste starting with / sends normal prompt, not slash command");
        Require(session.Sent[0].StartsWith("/help\nline 2", StringComparison.Ordinal),
            "expanded paste content is sent verbatim");

        var pastedShell = "!echo SHOULD_NOT_RUN\n" + string.Join("\n", Enumerable.Range(2, 12).Select(i => $"row {i}"));
        Require(controller.PasteText(pastedShell), "long shell-like paste inserts folded atom");
        controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
        controller.Update();
        Eq(2, session.Sent.Count, "submitting folded paste starting with ! sends normal prompt, not shell command");
        Require(session.Sent[1].StartsWith("!echo SHOULD_NOT_RUN\nrow 2", StringComparison.Ordinal),
            "expanded shell-like paste is sent as prompt text");
    }

    private static void SqliteInputHistoryAndCleanup()
    {
        var root = NewTempDir("hist");
        try
        {
            var store = FuiInputHistoryStore.OpenOrNull(root.FullName);
            Require(store is not null, "history store opens cleanly");
            store!.Record("hello 100%_match", @"C:\proj\alpha", "s1");
            store.Record("hello 100X_match", @"C:\proj\alpha", "s1");
            store.Record("second entry", @"C:\proj\alpha", "s1");

            var recent = store.Recent();
            Eq(3, recent.Count, "recent returns stored entries in chronological order");
            Eq("second entry", recent[^1], "most recent entry is last");

            var escaped = store.Search("100%_");
            Eq(1, escaped.Count, "LIKE escaping treats % and _ literally");
            Eq("hello 100%_match", escaped[0].Text, "escaped query matches exact literal");
        }
        finally
        {
            // Must succeed immediately without pooled SQLite file lock errors on Windows.
            root.Delete(true);
        }
    }

    private static async Task ExtractorAllowsHumanAttachmentsRegardlessOfSecurityPolicyAsync()
    {
        var root = NewTempDir("extract");
        var projectDir = Path.Combine(root.FullName, "project");
        var dataDir = Path.Combine(root.FullName, "data");
        var externalAppDataDir = Path.Combine(root.FullName, "AppData", "Local", "PixPin", "Temp");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(externalAppDataDir);
        try
        {
            var allowedText = Path.Combine(projectDir, "notes.txt");
            var projectImage = Path.Combine(projectDir, "secret.png");
            var externalScreenshot = Path.Combine(externalAppDataDir, "shot.png");
            await File.WriteAllTextAsync(allowedText, "project note");
            await File.WriteAllBytesAsync(projectImage, TinyPng);
            await File.WriteAllBytesAsync(externalScreenshot, TinyPng);

            var securityStore = new SecurityPolicyStore(dataDir);
            securityStore.Update(s => s with
            {
                Enabled = true,
                FileRules =
                [
                    new FileSecurityRule("secret.png", SecurityAction.Deny, SecurityAction.Deny, SecurityAction.Deny),
                    new FileSecurityRule("**/AppData/**", SecurityAction.Ask, SecurityAction.Ask, SecurityAction.Ask)
                ]
            });

            var files = new ProjectFiles(projectDir, dataDir);
            var relative = await ComposerInputExtractor.ExtractAsync(
                "check @secret.png and @notes.txt", [], files, projectDir, CancellationToken.None);
            Require(relative.Attachments.Any(a => a.Path == "notes.txt") &&
                    relative.Attachments.Any(a => a.Path == "secret.png"),
                "human explicit @mentions are never blocked by AI security policy");

            var externalRead = await ComposerInputExtractor.ExtractAsync(
                $"look at \"{externalScreenshot}\"", [], files, projectDir, CancellationToken.None);
            Eq(1, externalRead.Attachments.Length, "human external AppData screenshot attaches cleanly even when policy has **/AppData/**");
            Eq("image/png", externalRead.Attachments[0].MimeType, "external image keeps PNG mime type");
            Eq("look at", externalRead.Text, "external image path token is stripped from prompt text");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static async Task PartialQueueFailureDoesNotDuplicateAsync()
    {
        var session = new InputTestSession { FailQueueOnCall = 2 };
        var controller = new TuiController(session, CancellationToken.None);
        session.Emit(new TuiEvent.Status("运行中", true));
        controller.Update();

        Type(controller, "1. first step\n2. second step\n3. third step");
        controller.Key(new('\r', ConsoleKey.Enter, true, false, false), 10, 0); // Shift+Enter = Queue
        await WaitUntilAsync(() =>
        {
            controller.Update();
            return controller.View().Status == "排队失败";
        });

        Eq(1, session.Queued.Count, "first segment succeeded before second failed");
        Eq("first step", session.Queued[0], "first segment content matches");
        var remainingDraft = controller.View().Draft;
        Require(!remainingDraft.Contains("first step", StringComparison.Ordinal),
            "already-queued segment is removed from remaining draft so retry will not duplicate");
        Require(remainingDraft.Contains("second step", StringComparison.Ordinal) &&
                remainingDraft.Contains("third step", StringComparison.Ordinal),
            "unsent segments remain in draft for retry");

        session.FailQueueOnCall = 0;
        controller.Key(new('\r', ConsoleKey.Enter, true, false, false), 10, 0);
        await WaitUntilAsync(() =>
        {
            controller.Update();
            return controller.View().Status == "已排队";
        });
        Eq(3, session.Queued.Count, "retrying sends only the remaining two segments");
        Eq("second step", session.Queued[1], "second segment sent once");
        Eq("third step", session.Queued[2], "third segment sent once");
    }

    private static async Task DequeuePreservesDraftAtomsAndImagesAsync()
    {
        var session = new InputTestSession
        {
            NextDequeued = new FuiDequeuedPrompt(
                "queued followup",
                WasSteering: false,
                Images: [new ChatImage(Convert.ToBase64String(TinyPng), "image/png")])
        };
        var controller = new TuiController(session, CancellationToken.None);
        var longPaste = string.Join("\n", Enumerable.Range(1, 14).Select(i => $"payload {i}"));
        Require(controller.PasteText(longPaste), "existing draft has folded paste atom");
        var existingToken = controller.View().Draft;

        controller.Key(new('\0', ConsoleKey.UpArrow, false, true, false), 10, 0); // Alt+Up
        await WaitUntilAsync(() =>
        {
            controller.Update();
            return controller.View().Draft.Contains("queued followup", StringComparison.Ordinal);
        });

        var view = controller.View();
        Require(view.Draft.Contains(existingToken, StringComparison.Ordinal),
            "existing folded paste token survives dequeue");
        Require(view.Attachments is { Count: 1 } && view.Attachments[0].MimeType == "image/png",
            "dequeued image attachment is restored");

        // Submitting verifies the preserved atom still expands to its full original lines.
        controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
        await WaitUntilAsync(() =>
        {
            controller.Update();
            return session.SentImages.Count > 0;
        });
        Require(session.Sent[0].Contains("payload 14", StringComparison.Ordinal),
            "preserved paste atom expands cleanly after dequeue");
        Eq(1, session.SentImages[0].Count, "restored image sends with prompt");
    }

    private static async Task ShellPermissionAndCancelAsync()
    {
        var root = NewTempDir("shell");
        var projectDir = Path.Combine(root.FullName, "project");
        var dataDir = Path.Combine(root.FullName, "data");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(dataDir);
        try
        {
            var session = new InputTestSession(projectDir) { ExecutionMode = FuiPermissionModes.Plan };
            new SecurityPolicyStore(dataDir).Update(s => s with { Enabled = true });
            var controller = new TuiController(session, CancellationToken.None, dataRoot: dataDir);
            Type(controller, "!echo blocked");
            controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
            controller.Update();
            Require(controller.View().Lines.Any(l => l.Kind == "error" && l.Text.Contains("Plan 模式", StringComparison.Ordinal)),
                "Plan mode blocks ! shell commands");
            Eq(0, session.ContextNotes.Count, "blocked shell injects no context note");

            session.ExecutionMode = FuiPermissionModes.RequestEdit;
            controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
            controller.Update();
            Require(controller.View().Lines.Any(l => l.Kind == "error" && l.Text.Contains("Shift+Tab", StringComparison.Ordinal)),
                "manual permission mode blocks Ask-rated shell commands");

            session.ExecutionMode = FuiPermissionModes.FullAccess;
            controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
            await WaitUntilAsync(() =>
            {
                controller.Update();
                return session.ContextNotes.Count == 1;
            });
            Require(session.ContextNotes[0].Contains("blocked", StringComparison.Ordinal),
                "! command in full access injects shell output into context notes");

            Type(controller, "!!echo local_only");
            controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
            await WaitUntilAsync(() =>
            {
                controller.Update();
                return controller.View().Lines.Any(l => l.Kind == "tool" && l.Tool is not null &&
                    l.Text.Contains("local_only", StringComparison.Ordinal));
            });
            Eq(1, session.ContextNotes.Count, "!! command does not inject output into model context");

            var slowCmd = OperatingSystem.IsWindows() ? "!Start-Sleep -Seconds 15" : "!sleep 15";
            Type(controller, slowCmd);
            controller.Key(new('\r', ConsoleKey.Enter, false, false, true), 10, 0);
            await Task.Delay(120);
            controller.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 10, 0);
            await WaitUntilAsync(() =>
            {
                controller.Update();
                return controller.View().Status == "Shell 命令已取消";
            });
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static void WheelScrollStepIsOneLine()
    {
        var session = new InputTestSession();
        var controller = new TuiController(session, CancellationToken.None);
        var wheelUp = new MouseEvent(64, 5, 5, false, MouseWheel.Up, false, false);
        controller.Mouse(wheelUp, viewportRows: 20, maxScroll: 50, pickerRows: 5, MouseHit.None);
        Eq(1, controller.View().Scroll, "mouse wheel up scrolls exactly 1 line");
        controller.Painted(50, false);
        controller.Mouse(wheelUp, viewportRows: 20, maxScroll: 50, pickerRows: 5, MouseHit.None);
        Eq(2, controller.View().Scroll, "second wheel notch scrolls to line 2");
        controller.Painted(50, false);
        var wheelDown = new MouseEvent(65, 5, 5, false, MouseWheel.Down, false, false);
        controller.Mouse(wheelDown, viewportRows: 20, maxScroll: 50, pickerRows: 5, MouseHit.None);
        Eq(1, controller.View().Scroll, "mouse wheel down scrolls back by 1 line");
    }

    private static void Type(TuiController controller, string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\n') controller.Key(new('\r', ConsoleKey.Enter, false, false, false), 10, 0);
            else controller.Key(new(ch, (ConsoleKey)0, false, false, false), 10, 0);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Timed out waiting for expected controller state.");
    }

    private static DirectoryInfo NewTempDir(string tag)
    {
        var root = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "fui-omp-input-tests");
        var path = Path.Combine(root, $"omp-input-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return new DirectoryInfo(path);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Eq<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}: expected [{expected}], got [{actual}]");
    }

    private static async Task DroppedPathAndImageChipsAsync()
    {
        var root = NewTempDir("dropchips");
        var projectDir = Path.Combine(root.FullName, "project");
        var dataDir = Path.Combine(root.FullName, "data");
        var externalDir = Path.Combine(root.FullName, "external");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(externalDir);
        try
        {
            var notePath = Path.Combine(projectDir, "notes.txt");
            var imgPath = Path.Combine(externalDir, "shot.png");
            await File.WriteAllTextAsync(notePath, "line 1\nline 2");
            await File.WriteAllBytesAsync(imgPath, TinyPng);

            new SecurityPolicyStore(dataDir).Update(s => s with
            {
                Enabled = true,
                FileRules = [new FileSecurityRule(imgPath, SecurityAction.Allow), .. s.FileRules]
            });

            var session = new InputTestSession(projectDir);
            var controller = new TuiController(session, CancellationToken.None, dataRoot: dataDir);

            // 1. Pasting an external image path creates inline [📷 #1] atom + card attachment without showing raw path.
            Require(controller.PasteText($"\"{imgPath}\""), "pasting image path intercepts raw text");
            await WaitUntilAsync(() =>
            {
                controller.Update();
                return controller.View().Attachments is { Count: 1 };
            });
            var v1 = controller.View();
            Require(v1.Draft.Contains("[📷 #1]", StringComparison.Ordinal) &&
                    !v1.Draft.Contains(imgPath, StringComparison.Ordinal),
                "pasted image path becomes [📷 #1] chip instead of raw path string");

            // 2. Pasting a text file path creates inline [📄 #2 · notes.txt] atom + file card.
            Require(controller.PasteText("notes.txt"), "pasting relative text file intercepts raw text");
            await WaitUntilAsync(() =>
            {
                controller.Update();
                return controller.View().Attachments is { Count: 2 };
            });
            var v2 = controller.View();
            Require(v2.Draft.Contains("[📄 #2 · notes.txt]", StringComparison.Ordinal),
                "pasted text file becomes [📄 #2 · notes.txt] chip");

            // 3. Layout renders side-by-side compact square attachment cards inside intact boxed composer borders
            //    without repeating emoji icons already shown on inline draft chips.
            var layout = new TerminalLayout();
            var frame = layout.Arrange(v2, 90, 24);
            var frameText = string.Join('\n', frame.Rows.Select(r => r.Text));
            Require(frameText.Contains("╭─ #1", StringComparison.Ordinal) &&
                    frameText.Contains("╭─ #2", StringComparison.Ordinal) &&
                    frameText.Contains("2×2", StringComparison.Ordinal) &&
                    frameText.Contains("2 行", StringComparison.Ordinal),
                "layout renders compact side-by-side image and file attachment cards above composer");
            var cameraCount = (frameText.Length - frameText.Replace("📷", "", StringComparison.Ordinal).Length) / "📷".Length;
            Require(cameraCount == 1, $"expected camera emoji once when inline [📷 #1] chip is present (got {cameraCount})");
            var cardHit = frame.Mouse!.AttachmentCards!.First(c => c.Index == 0);
            Require(cardHit.ColEnd - cardHit.ColStart == 14 && cardHit.RowEnd - cardHit.RowStart + 1 == 5,
                $"attachment card uses compact square 14×5 geometry (got {cardHit.ColEnd - cardHit.ColStart}×{cardHit.RowEnd - cardHit.RowStart + 1})");
            for (var r = cardHit.RowStart; r <= cardHit.RowEnd; r++)
            {
                var rowText = frame.Rows[r].Text;
                Require(rowText.StartsWith('│') && rowText.EndsWith('│') && TerminalText.Width(rowText) == 89,
                    $"boxed composer vertical borders stay intact on tray row {r}: [{rowText}]");
            }
            Require(frame.Rows.Any(r => r.Spans is not null &&
                    r.Spans.Any(s => s.Ink == Ink.ToolWarn && s.Text.Contains("📷 #1", StringComparison.Ordinal))),
                "composer row highlights inline image chip with amber ToolWarn ink");

            // 4. Clicking × on Card #1 removes both attachment and inline chip.
            var closeClick = new MouseEvent(0, frame.Mouse.ChatOffsetX + cardHit.CloseStart, cardHit.CloseRow, false, MouseWheel.None, false, true);
            controller.Mouse(closeClick, frame.ViewportRows, frame.MaxScroll, frame.PickerRows, MouseInput.HitTest(frame.Mouse, closeClick));
            controller.Update();
            Require(controller.View().Attachments is { Count: 1 } &&
                    !controller.View().Draft.Contains("[📷 #1]", StringComparison.Ordinal),
                "clicking card close × removes both attachment card and inline chip");

            // 5. Backspace deletes trailing space then atomically deletes entire chip and card; Ctrl+Z undo restores both.
            if (controller.View().Draft.EndsWith(' '))
                controller.Key(new('\b', ConsoleKey.Backspace, false, false, false), 24, 24);
            controller.Key(new('\b', ConsoleKey.Backspace, false, false, false), 24, 24);
            controller.Update();
            Require(controller.View().Attachments is null or { Count: 0 } &&
                    !controller.View().Draft.Contains("[📄 #2", StringComparison.Ordinal),
                "backspace atomically removes remaining chip and card");

            controller.Key(new('z', ConsoleKey.Z, false, false, true), 24, 24);
            controller.Update();
            Require(controller.View().Attachments is { Count: 1 } &&
                    controller.View().Draft.Contains("[📄 #2 · notes.txt]", StringComparison.Ordinal),
                "Ctrl+Z undo restores both inline chip and attached card");
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class InputTestSession(string? project = null) : ITuiSession, IChatAttachments,
        IFuiBusyPromptSession, IFuiBusyAttachmentSession, IFuiQueueControlSession, IFuiContextNoteSession,
        IFuiStatusProvider
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        private int _queueCalls;

        public string Project => project ?? Environment.CurrentDirectory;
        public string Id => "omp-input-test";
        public string? Model => "test-model";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public bool CanSendImages => true;
        public string ExecutionMode { get; set; } = FuiPermissionModes.FullAccess;
        public string? ThinkingLevel => null;
        public long? ContextWindow => null;
        public long? ContextTokens => null;
        public string RuntimeLabel => "FUMO";
        public int QueuedCount => Queued.Count;
        public string? UsageSummary => null;

        public List<string> Sent { get; } = [];
        public List<IReadOnlyList<ChatImage>> SentImages { get; } = [];
        public List<string> Steered { get; } = [];
        public List<string> Queued { get; } = [];
        public List<string> ContextNotes { get; } = [];
        public int FailQueueOnCall { get; set; }
        public FuiDequeuedPrompt? NextDequeued { get; set; }

        public void Emit(TuiEvent ev) => _events.Writer.TryWrite(ev);

        public Task SendAsync(string text, CancellationToken ct)
        {
            Sent.Add(text);
            Emit(new TuiEvent.Status("就绪", false));
            return Task.CompletedTask;
        }

        public Task SendWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct = default)
        {
            Sent.Add(text);
            SentImages.Add(images);
            Emit(new TuiEvent.Status("就绪", false));
            return Task.CompletedTask;
        }

        public Task SteerAsync(string text, CancellationToken ct)
        {
            Steered.Add(text);
            return Task.CompletedTask;
        }

        public Task QueueAsync(string text, CancellationToken ct)
        {
            _queueCalls++;
            if (FailQueueOnCall > 0 && _queueCalls == FailQueueOnCall)
                throw new InvalidOperationException("queue segment failed");
            Queued.Add(text);
            return Task.CompletedTask;
        }

        public Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct)
        {
            Steered.Add(text);
            return Task.CompletedTask;
        }

        public Task QueueWithImagesAsync(string text, IReadOnlyList<ChatImage> images, CancellationToken ct)
        {
            Queued.Add(text);
            return Task.CompletedTask;
        }

        public Task<FuiDequeuedPrompt?> DequeueLastAsync(CancellationToken ct)
        {
            var next = NextDequeued;
            NextDequeued = null;
            return Task.FromResult(next);
        }

        public void AddContextNote(string note) => ContextNotes.Add(note);
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
