using System.Text;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class TerminalTests
{
    internal static void Run()
    {
        CleanAndMeasure();
        EditAndRecall();
        LiteralPaste();
        UndoAndRedo();
        PasteUndo();
        KillAndYank();
        UnicodeKillAndYank();
        HistoryAndTake();
        UndoLimit();
        LayoutAndDiff();
        VisualHierarchy();
        FormulaTests.Run();
    }

    private static void CleanAndMeasure()
    {
        var hostile = "A\x1b[31mB\x1b[0m\u009b2J\x1b]52;c;discard\a\x1bPdata\x1b\\\u009fdiscard\u009c\b\u202eC\tD\r\nE\rF\x1b[12";
        Eq("ABC    D\nE\nF", TerminalText.Clean(hostile), "clean control strings and CRLF");
        Eq("safe", TerminalText.Clean("safe\x1b]unterminated"), "unfinished OSC is never displayed");
        Eq("A    中", TerminalText.Clean("A\t\x1b[31m中", 7, out var caret), "clean draft");
        Eq(5, caret, "map raw caret to sanitized cells");
        Eq(7, TerminalText.Width("中e\u0301👩‍💻🇹🇼"), "grapheme display widths");
        Eq(2, TerminalText.Width("❤️"), "variation selector");
        Eq("a…", TerminalText.Clip("a中c", 2), "no half CJK in clipping");
        Eq("…中", TerminalText.Clip("path/中", 3, tail: true), "path tail");
        var lines = new List<TerminalText.Slice>();
        TerminalText.Wrap("中a\n👩‍💻", 1, 0, lines);
        Eq("…|a|…", string.Join('|', lines.Select(x => x.Text)), "one-cell viewport progresses");
    }

    private static void EditAndRecall()
    {
        var c = new Composer();
        Type(c, "中e\u0301👩‍💻");
        c.Edit(Key(ConsoleKey.LeftArrow));
        Eq(3, c.Cursor, "skip entire emoji cluster");
        c.Edit(Key(ConsoleKey.Backspace));
        Eq("中👩‍💻", c.Text, "remove combining cluster");
        c.Edit(Key(ConsoleKey.Delete));
        Eq("中", c.Take(), "right delete and take");
        Type(c, "aa");
        c.Edit(new('\r', ConsoleKey.Enter, false, true, false));
        Type(c, "中b");
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq(2, c.Cursor, "multiline up before recalling history");
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq(5, c.Cursor, "restore preferred visual column");
        c.Edit(Key(ConsoleKey.Home));
        c.Edit(Key(ConsoleKey.LeftArrow));
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq("中", c.Text, "older history");
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq("aa\n中b", c.Text, "restore unsent draft");
        Eq(2, c.Cursor, "restore draft caret");
        c.Clear();
        Type(c, "foo bar");
        c.Edit(Key(ConsoleKey.LeftArrow, control: true));
        Eq(4, c.Cursor, "word left");
        c.Edit(Key(ConsoleKey.Backspace, control: true));
        Eq("bar", c.Text, "delete preceding word");
        c.Edit(Key(ConsoleKey.End));
        c.Edit(new('\n', ConsoleKey.J, false, false, true));
        Eq("bar\n", c.Take(), "Ctrl+J is not a submission");

        // Boundary Up/Down jump-to-start / jump-to-end when cursor is in the middle of first/last line (even with history).
        Type(c, "hello world");
        c.SetCursor(5); // middle of single line: "hello| world"
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq(11, c.Cursor, "DownArrow from middle of single line jumps to line end");
        c.SetCursor(5); // back to middle
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq(0, c.Cursor, "UpArrow from middle of single line jumps to line start");
        Eq("hello world", c.Text, "UpArrow from middle jumps to start before recalling history");
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq("bar\n", c.Text, "second UpArrow from start recalls older history");
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq("hello world", c.Text, "DownArrow restores unfinished draft");

        // Multiline: last-line middle Down -> end; first-line middle Up -> start; Shift extends selection.
        c.Replace("第一行内容\n第二行中间", 9); // "第二行|中间" (middle of last line)
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq(c.Text.Length, c.Cursor, "DownArrow from middle of last multiline row jumps to end");
        c.SetCursor(2); // "第一|行内容" (middle of first line)
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq(0, c.Cursor, "UpArrow from middle of first multiline row jumps to start");
        c.SetCursor(9);
        c.Edit(Key(ConsoleKey.DownArrow, shift: true));
        Eq("中间", c.SelectedText, "Shift+Down from middle of last line selects to end");
        c.SetCursor(2);
        c.Edit(Key(ConsoleKey.UpArrow, shift: true));
        Eq("第一", c.SelectedText, "Shift+Up from middle of first line selects to start");

        // No history at all: UpArrow even from end of single line jumps cleanly to start.
        var fresh = new Composer();
        Type(fresh, "abc");
        fresh.Edit(Key(ConsoleKey.UpArrow));
        Eq(0, fresh.Cursor, "UpArrow with no history jumps from end to start");
        fresh.Edit(Key(ConsoleKey.DownArrow));
        Eq(3, fresh.Cursor, "DownArrow from start jumps to end");
    }

    private static void LiteralPaste()
    {
        var parser = new PasteKeys();
        var now = 0L;
        void Raw(string s) { foreach (var c in s) parser.Feed(new(c, c == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false), ++now); }
        Raw("\x1b[200~中\r\ny\n/quit\x1b[31m");
        parser.Feed(Key(ConsoleKey.F2), ++now);
        if (parser.Read() != null) throw new Exception("incomplete paste dispatched a command");
        Raw("\x1b[201~");
        parser.Feed(Key(ConsoleKey.F2), ++now);
        var actual = new StringBuilder();
        var functionKey = false;
        while (parser.Read() is { } key)
        {
            if (key.Key == ConsoleKey.F2) { functionKey = true; break; }
            Eq((ConsoleKey)0, key.Key, "pasted keystrokes have no command identity");
            actual.Append(key.KeyChar);
        }
        Eq(true, functionKey, "physical F2 follows literal paste");
        Eq("中\ny\n/quit", actual.ToString(), "bracketed paste content");
        Raw("\x1b"); parser.FlushExpired(now + 100);
        Eq(ConsoleKey.Escape, parser.Read()?.Key, "standalone Escape is eventually delivered");
        void Vt(string s) { foreach (var c in s) parser.Feed(new(c, (ConsoleKey)0, false, false, false), ++now); }
        Vt("\x1b[A\x1b[1;5D\x1b[6~\x1bOP\x1bOQ\x1bOR\x1b\r\n\x03\x04");
        foreach (var (code, mods) in new (ConsoleKey, ConsoleModifiers)[]
        {
            (ConsoleKey.UpArrow, 0), (ConsoleKey.LeftArrow, ConsoleModifiers.Control), (ConsoleKey.PageDown, 0),
            (ConsoleKey.F1, 0), (ConsoleKey.F2, 0), (ConsoleKey.F3, 0), (ConsoleKey.Enter, ConsoleModifiers.Alt),
            (ConsoleKey.J, ConsoleModifiers.Control), (ConsoleKey.C, ConsoleModifiers.Control), (ConsoleKey.D, ConsoleModifiers.Control)
        })
        {
            var key = parser.Read();
            Eq(code, key?.Key, "VT key"); Eq(mods, key?.Modifiers, "VT modifier");
        }
        Vt("\x00\x1b[32;5u\x1b[27;5;32~\x1b[2;2~");
        var completionKey = parser.Read();
        Eq(ConsoleKey.Spacebar, completionKey?.Key, "Ctrl+Space VT key");
        Eq(ConsoleModifiers.Control, completionKey?.Modifiers, "Ctrl+Space VT modifier");
        completionKey = parser.Read();
        Eq(ConsoleKey.Spacebar, completionKey?.Key, "Ctrl+Space CSI-u key");
        Eq(ConsoleModifiers.Control, completionKey?.Modifiers, "Ctrl+Space CSI-u modifier");
        completionKey = parser.Read();
        Eq(ConsoleKey.Spacebar, completionKey?.Key, "Ctrl+Space modifyOtherKeys key");
        Eq(ConsoleModifiers.Control, completionKey?.Modifiers, "Ctrl+Space modifyOtherKeys modifier");
        var insertKey = parser.Read();
        Eq(ConsoleKey.Insert, insertKey?.Key, "Shift+Insert VT key");
        Eq(ConsoleModifiers.Shift, insertKey?.Modifiers, "Shift+Insert VT modifier");
        Vt("\x1b[200~\x1bOQ\r/quit\x1b[201~");
        while (parser.Read() is { } key) Eq((ConsoleKey)0, key.Key, "pasted VT function keys never become commands");
        Vt("\x1b"); parser.FlushExpired(now + 100);
        Eq(ConsoleKey.Escape, parser.Read()?.Key, "raw Escape");
    }

    private static void UndoAndRedo()
    {
        var c = new Composer();
        Type(c, "abc");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "a continuous typed run is one undo unit");
        Eq(0, c.Cursor, "undo restores its caret");

        c.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("abc", c.Text, "redo restores the typed run");
        Eq(3, c.Cursor, "redo restores its caret");
        c.Edit(Key(ConsoleKey.Z, control: true));
        c.Edit(Key(ConsoleKey.Z, alt: true));
        Eq("abc", c.Text, "Alt+Z is a VT-encodable redo fallback");

        c.Edit(Key(ConsoleKey.LeftArrow));
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "moving the caret does not add an undo unit");

        c.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        c.Edit(Key(ConsoleKey.Z, control: true));
        Type(c, "d");
        c.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("d", c.Text, "new input clears redo");

        var multiple = new Composer();
        Type(multiple, "a");
        multiple.Edit(Key(ConsoleKey.LeftArrow));
        multiple.Edit(Key(ConsoleKey.RightArrow));
        Type(multiple, "b");
        multiple.Edit(Key(ConsoleKey.Z, control: true));
        multiple.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", multiple.Text, "multiple edit units undo in order");
        multiple.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        multiple.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("ab", multiple.Text, "multiple edit units redo in order");
    }

    private static void PasteUndo()
    {
        var c = new Composer();
        Paste(c, "first\nsecond");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "a literal paste is one undo unit");
        c.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("first\nsecond", c.Text, "redo restores the paste");

        Type(c, "!");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("first\nsecond", c.Text, "typed input after a paste is its own unit");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "paste remains independently undoable");

        var unicode = new Composer();
        Paste(unicode, "👩‍💻");
        unicode.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", unicode.Text, "pasted surrogate cluster undoes whole");
        unicode.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("👩‍💻", unicode.Text, "pasted surrogate cluster redoes whole");

        var parser = new PasteKeys();
        var now = 0L;
        foreach (var ch in "\x1b[200~中\r\nsecond\x1b[201~")
            parser.Feed(new(ch, ch == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false), ++now);
        var bracketed = new Composer();
        while (parser.Read() is { } key) bracketed.Edit(key);
        Eq("中\nsecond", bracketed.Text, "bracketed paste reaches the composer as literal text");
        bracketed.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", bracketed.Text, "bracketed paste is one undo unit");
    }

    private static void KillAndYank()
    {
        var lineStart = new Composer();
        Type(lineStart, "alpha beta");
        lineStart.Edit(Key(ConsoleKey.U, control: true));
        Eq("", lineStart.Text, "Ctrl+U kills to line start");
        lineStart.Edit(Key(ConsoleKey.Y, control: true));
        Eq("alpha beta", lineStart.Text, "Ctrl+Y yanks Ctrl+U text");

        var lineEnd = new Composer();
        Type(lineEnd, "gamma delta");
        lineEnd.Edit(Key(ConsoleKey.Home));
        lineEnd.Edit(Key(ConsoleKey.K, control: true));
        Eq("", lineEnd.Text, "Ctrl+K kills to line end");
        lineEnd.Edit(Key(ConsoleKey.Y, control: true));
        Eq("gamma delta", lineEnd.Text, "Ctrl+Y yanks Ctrl+K text");

        var word = new Composer();
        Type(word, "one two");
        word.Edit(Key(ConsoleKey.W, control: true));
        Eq("one ", word.Text, "Ctrl+W kills the previous word");
        word.Edit(Key(ConsoleKey.Y, control: true));
        Eq("one two", word.Text, "Ctrl+Y yanks Ctrl+W text");

        var merged = new Composer();
        Type(merged, "one two three");
        merged.Edit(Key(ConsoleKey.W, control: true));
        merged.Edit(Key(ConsoleKey.W, control: true));
        Eq("one ", merged.Text, "consecutive Ctrl+W kills both words");
        merged.Edit(Key(ConsoleKey.Y, control: true));
        Eq("one two three", merged.Text, "same-direction kills merge in the ring");

        var pop = new Composer();
        Type(pop, "new");
        pop.Edit(Key(ConsoleKey.U, control: true));
        Type(pop, "old");
        pop.Edit(Key(ConsoleKey.U, control: true));
        pop.Edit(Key(ConsoleKey.Y, control: true));
        Eq("old", pop.Text, "yank starts with the newest kill");
        pop.Edit(Key(ConsoleKey.Y, alt: true));
        Eq("new", pop.Text, "Alt+Y replaces it with the older kill");
        pop.Edit(Key(ConsoleKey.Y, alt: true));
        Eq("old", pop.Text, "Alt+Y wraps through the ring");
        pop.Edit(Key(ConsoleKey.Z, control: true));
        Eq("new", pop.Text, "yank-pop is undoable");
        pop.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq("old", pop.Text, "yank-pop is redoable");
    }

    private static void UnicodeKillAndYank()
    {
        const string text = "中e\u0301👩‍💻";
        var line = new Composer();
        Type(line, text);
        line.Edit(Key(ConsoleKey.Home));
        line.Edit(Key(ConsoleKey.K, control: true));
        Eq("", line.Text, "Ctrl+K removes complete Unicode clusters");
        line.Edit(Key(ConsoleKey.Y, control: true));
        Eq(text, line.Text, "yank restores complete Unicode clusters");
        Eq(text.Length, line.Cursor, "yank caret stays after the complete cluster");
        line.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", line.Text, "Unicode yank is undoable");
        line.Edit(Key(ConsoleKey.Z, control: true, shift: true));
        Eq(text, line.Text, "Unicode yank is redoable");

        var word = new Composer();
        Type(word, "前 e\u0301 👩‍💻");
        word.Edit(Key(ConsoleKey.W, control: true));
        Eq("前 e\u0301 ", word.Text, "Ctrl+W removes the whole emoji cluster");
        word.Edit(Key(ConsoleKey.Y, control: true));
        Eq("前 e\u0301 👩‍💻", word.Text, "yank restores the whole emoji cluster");

        var composing = new Composer();
        Type(composing, "前 e\u0301");
        composing.Edit(Key(ConsoleKey.W, control: true));
        Eq("前 ", composing.Text, "Ctrl+W removes the whole combining cluster");
        composing.Edit(Key(ConsoleKey.Y, control: true));
        Eq("前 e\u0301", composing.Text, "yank restores the combining cluster");
    }

    private static void HistoryAndTake()
    {
        var c = new Composer();
        Type(c, "submitted");
        Eq("submitted", c.Take(), "take records the submitted draft");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "undo cannot revive a taken draft");

        Type(c, "working");
        c.Edit(Key(ConsoleKey.UpArrow));
        Eq("submitted", c.Text, "up recalls submitted history");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("submitted", c.Text, "history recall is not an undo unit");
        c.Edit(Key(ConsoleKey.DownArrow));
        Eq("working", c.Text, "down restores the unfinished draft");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("working", c.Text, "history navigation clears the prior draft edit stack");

        Eq("working", c.Take(), "take the second draft");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("", c.Text, "a second take also clears undo");
    }

    private static void UndoLimit()
    {
        var c = new Composer();
        for (var i = 0; i < 101; i++)
        {
            Type(c, "a");
            if (i < 100)
            {
                c.Edit(Key(ConsoleKey.LeftArrow));
                c.Edit(Key(ConsoleKey.RightArrow));
            }
        }
        Eq(101, c.Text.Length, "one edit unit per character");
        for (var i = 0; i < 100; i++) c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("a", c.Text, "undo stack keeps its newest hundred snapshots");
        c.Edit(Key(ConsoleKey.Z, control: true));
        Eq("a", c.Text, "undo beyond the retained depth is a no-op");
    }

    private static void LayoutAndDiff()
    {
        var layout = new TerminalLayout();
        var lines = Enumerable.Range(0, 14).Select(i => new TuiLine("info", $"message-{i:D2}")).ToList();
        var view = new TuiView("C:/projects/示例", "session-abc", "model-a", "生成中", lines, "中e\u0301", 3, 0, null);
        var frame = layout.Arrange(view, 80, 9);
        Eq(4, frame.ViewportRows, "rows reserved for header/status/boxed composer/bottom toolbar");
        Eq(23, frame.MaxScroll, "scroll extent includes stable block breathing room");
        Eq(true, frame.Rows.Skip(1).Any(row => row.Text.EndsWith("message-12")), "follow newest");
        Eq(true, frame.Rows[4].Text.EndsWith("message-13"), "last visible message");
        Eq(true, frame.Rows[0].Text.Contains("示例") && frame.Rows[0].Text.Contains("session-abc") &&
                 frame.Rows[^1].Text.Contains("⬢ 模型"), "header metadata + compact model action on bottom toolbar");
        Eq(true, frame.Rows[0].Text.StartsWith("FUI ", StringComparison.Ordinal), "terminal client brand");
        Eq(7, frame.CursorColumn, "caret cell counts CJK and composer rail, not UTF-16");
        Eq("", TerminalSurface.Diff(frame, layout.Arrange(view, 80, 9), true), "idle frame writes nothing");
        var older = layout.Arrange(view with { Scroll = int.MaxValue }, 80, 9);
        Eq(true, older.Rows.Skip(1).Any(row => row.Text.EndsWith("message-00")), "scroll clamp at head");
        Eq(frame.Rows[^1], older.Rows[^1], "composer fixed during scrolling");
        var streaming = view with { Lines = [.. lines.Take(13), new("info", "message-13 revised")] };
        var next = layout.Arrange(streaming, 80, 9);
        var diff = TerminalSurface.Diff(frame, next, true);
        Eq(true, diff.Contains("\x1b[2K") && diff.Contains("message-13 revised") && !diff.Contains("message-09") &&
                !diff.Contains("\x1b[2J") && !diff.Contains("示例"), "changed rows are erased before painting");
        Eq(true, TerminalSurface.Diff(next, layout.Arrange(view, 35, 8), true).Contains("\x1b[2J"), "resize clears stale geometry");
        var approval = view with { Approval = new string('中', 240) };
        var prompt = layout.Arrange(approval, 38, 11);
        Eq(true, prompt.Rows.Any(r => r.Ink == Ink.Approval && r.Text.Contains("! F2", StringComparison.Ordinal)),
            "approval action visible");
        Eq(true, prompt.CanApprove, "painted request details enable an explicit grant");
        Eq(false, layout.Arrange(approval, 80, 2).CanApprove, "keys alone cannot arm a grant");
        Eq(false, layout.Arrange(approval, 7, 20).CanApprove, "clipped action keys cannot arm a grant");
        var write = view with { Approval = "是否允许执行工具 write_file？\n{\"path\":\"review.txt\"}" };
        var titleOnly = layout.Arrange(write, 66, 6);
        Eq(true, titleOnly.Rows.Any(r => r.Ink == Ink.Approval && r.Text.Contains("write_file")), "six rows show the tool name");
        Eq(false, titleOnly.CanApprove, "a tool name alone cannot arm a grant");
        Eq(false, titleOnly.Rows.Any(r => r.Text.Contains("F2")), "a title-only frame offers no allow shortcut");
        Eq(true, layout.Arrange(write, 66, 7).CanApprove, "the grant is available when the argument row is painted");
        var wrappedTitle = write with { Approval = new string('中', 60) + "\n{\"path\":\"review.txt\"}" };
        Eq(false, layout.Arrange(wrappedTitle, 24, 11).CanApprove, "wrapping a title does not turn its continuation into arguments");
        Eq(true, layout.Arrange(wrappedTitle, 24, 30).CanApprove, "a taller viewport can show arguments below a wrapped title");
        foreach (var (w, h) in new[] { (1, 1), (2, 2), (9, 4), (38, 11), (100, 25) })
        {
            var tiny = layout.Arrange(approval with { Draft = "中\n\t👩‍💻", Cursor = 100 }, w, h);
            Eq(h, tiny.Rows.Length, "window height");
            Eq(true, tiny.CursorRow >= -1 && tiny.CursorRow < h && tiny.CursorColumn >= 0 && tiny.CursorColumn < w, "caret inside viewport");
            Eq(true, tiny.Rows.All(r => TerminalText.Width(r.Text) < w && !r.Text.Any(char.IsControl)), "no overflow or terminal injection");
        }
        var working = new TerminalLayout();
        var text = "";
        foreach (var chunk in new[] { "abcdefghijklmno", "e", "\u0301", "\n中", "👨", "‍👩‍👧‍👦", "\x1b[3", "1mOK", "\x1b]0;", "hidden", "\aVISIBLE", "\r\nlast\n" })
        {
            text += chunk;
            var sample = view with { Lines = [new("assistant", text)] };
            var fresh = new TerminalLayout().Arrange(sample, 17, 14);
            Eq(true, fresh.Rows.SequenceEqual(working.Arrange(sample, 17, 14).Rows), "streaming equals fresh wrap, including split controls/graphemes");
        }
    }

    private static void VisualHierarchy()
    {
        var layout = new TerminalLayout();
        var lines = new[]
        {
            new TuiLine("user", "用户中👩‍💻"),
            new TuiLine("assistant", "## 回答\n正文 👩‍💻"),
            new TuiLine("thinking", "内部推理"),
            new TuiLine("tool", "read [完成] {\"path\":\"src/中文.cs\"}\nONLY-IN-TOOL"),
            new TuiLine("error", "错误 \x1b[31mred"),
            new TuiLine("info", "提示")
        };
        var view = new TuiView("C:/项目", "S1", "model", "运行中", lines, "草稿中e\u0301", 4, 0, null);
        var frame = layout.Arrange(view, 80, 24);
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.User && r.Text.Contains("用户中")), "user card keeps Chinese/emoji text");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.Assistant && r.Text.Contains("正文")), "assistant card keeps markdown body style");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.User && r.Text.StartsWith("▌ ", StringComparison.Ordinal)) &&
                 !frame.Rows.Any(r => r.Text.StartsWith("▌ 你", StringComparison.Ordinal)),
            "user content uses the OMP-style accent band without the redundant label");
        Eq(true, frame.Rows.Any(r => r.Text.StartsWith("◆ FUMO", StringComparison.Ordinal)),
            "assistant content uses a role marker instead of a full frame");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.Thinking && r.Text.StartsWith("┆", StringComparison.Ordinal)), "thinking uses a quiet rail");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.Tool && r.Text.Contains("读取") && r.Text.Contains("src/中文.cs") && r.Text.Contains('✓')),
            "tool card exposes verb, status glyph and target summary");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.Error && r.Text.Contains("错误")), "error card is visibly distinct");
        Eq(true, frame.Rows.Any(r => r.Ink == Ink.Info && r.Text.Contains("提示")), "info uses its own quiet style");
        Eq(false, frame.Rows.Any(r => r.Text.Contains("ONLY-IN-TOOL")), "collapsed tool keeps its body hidden");
        var expanded = layout.Arrange(view with { ExpandTools = true, DetailedTools = true }, 80, 30);
        Eq(true, expanded.Rows.Any(r => r.Text.Contains("ONLY-IN-TOOL")), "expanded tool shows its body");
        Eq(true, expanded.Rows.Any(r => r.Text.Contains("│") && r.Text.Contains("ONLY-IN-TOOL")), "expanded tool body stays inside the card rail");
        var changed = view with { Lines = [.. lines.Take(5), new("error", "changed")] };
        var cardDiff = TerminalSurface.Diff(frame, layout.Arrange(changed, 80, 24), true);
        Eq(true, cardDiff.Contains("changed") && !cardDiff.Contains("\x1b[2J"), "card redraw only repaints changed rows");
        Eq(true, TerminalSurface.Diff(frame, layout.Arrange(view, 40, 10), true).Contains("\x1b[2J"),
            "card resize resets stale geometry");
        var live = new TerminalLayout();
        var userText = "";
        foreach (var chunk in new[] { "用户", "中", "👩", "‍💻", "\n下一行", "\x1b[3", "1mred" })
        {
            userText += chunk;
            var sample = view with { Lines = [new("user", userText)] };
            Eq(true, new TerminalLayout().Arrange(sample, 80, 24).Rows.SequenceEqual(live.Arrange(sample, 80, 24).Rows),
                "streaming user card equals a fresh card, including split controls");
        }

        foreach (var (w, h) in new[] { (1, 1), (20, 4), (80, 24), (120, 30) })
        {
            var small = layout.Arrange(view, w, h);
            Eq(h, small.Rows.Length, "card layout keeps window height");
            Eq(true, small.Rows.All(r => TerminalText.Width(r.Text) < w && !r.Text.Any(char.IsControl)),
                $"card layout never overflows or injects controls ({w}x{h})");
            Eq(true, small.CursorRow >= -1 && small.CursorRow < h && small.CursorColumn >= 0 && small.CursorColumn < w,
                "card layout keeps the caret in the viewport");
            Eq(true, TerminalSurface.Diff(null, small, true) is not null, "first card frame paints safely");
        }

        var scrolled = layout.Arrange(view with { Scroll = int.MaxValue }, 80, 24);
        Eq(frame.Rows[^1], scrolled.Rows[^1], "composer remains fixed while scrolling cards");
        Eq(true, scrolled.Rows.Any(r => r.Ink == Ink.Status && r.Text.StartsWith("╭─", StringComparison.Ordinal)),
            "status is embedded in the boxed composer top rail");
        Eq(true, scrolled.Rows[^3].Text.Contains("│ › ", StringComparison.Ordinal), "composer uses the boxed input rail");
        Eq(true, scrolled.Rows[^2].Text.StartsWith("╰", StringComparison.Ordinal), "composer has a closing border");
        Eq(true, scrolled.Rows[^1].Text.Contains("⊞ 工具", StringComparison.Ordinal), "bottom toolbar anchors beneath closing border");

        var rhythm = layout.Arrange(view with
        {
            Lines = [new("user", "问题"), new("assistant", "回答")],
            Draft = "",
            Cursor = 0
        }, 80, 20);
        var userRow = Array.FindIndex(rhythm.Rows, row => row.Ink == Ink.User && row.Text.StartsWith("▌ 问题", StringComparison.Ordinal));
        var assistantRow = Array.FindIndex(rhythm.Rows, row => row.Text.StartsWith("◆ FUMO", StringComparison.Ordinal));
        Eq(true, userRow >= 0 && assistantRow > userRow, "role bands preserve transcript order");
        Eq(true, rhythm.Rows[assistantRow - 1].Text.Trim().Length == 0, "turns are separated by breathing room");

        var empty = view with { Lines = [], Draft = "", Cursor = 0, ShowWelcome = false };
        var boxes = new[]
        {
            (Shape: "box", Status: "╭─", Prompt: "│ › ", Bottom: true),
            (Shape: "band", Status: "▌", Prompt: "▌ › ", Bottom: false),
            (Shape: "rail", Status: "▏", Prompt: "▎ › ", Bottom: false),
            (Shape: "borderless", Status: "  ", Prompt: "❯ ", Bottom: false)
        };
        foreach (var item in boxes)
        {
            var shaped = layout.Arrange(empty with { ComposerShape = item.Shape }, 72, 16);
            Eq(true, shaped.Rows.Any(row => row.Ink == Ink.Status && row.Text.StartsWith(item.Status, StringComparison.Ordinal)),
                $"{item.Shape} status rail");
            Eq(true, shaped.Rows.Any(row => row.Ink == Ink.Composer && row.Text.Contains(item.Prompt, StringComparison.Ordinal)),
                $"{item.Shape} composer rail");
            Eq(item.Bottom, shaped.Rows[^2].Text.StartsWith("╰", StringComparison.Ordinal),
                $"{item.Shape} closing rule sits above the bottom toolbar only when boxed");
            Eq(true, shaped.Rows[^1].Text.Contains("工具", StringComparison.Ordinal) &&
                     shaped.Rows[^1].Text.Contains("设置", StringComparison.Ordinal),
                $"{item.Shape} renders dedicated bottom action toolbar below composer");
            Eq(false, shaped.Rows.Any(row => row.Text.Contains("Ctrl+Enter 提交", StringComparison.Ordinal) ||
                                             row.Text.Contains("Enter 换行", StringComparison.Ordinal)),
                $"{item.Shape} omits idle Enter/Ctrl+Enter hint noise");
            Eq("", TerminalSurface.Diff(shaped, layout.Arrange(empty with { ComposerShape = item.Shape }, 72, 16), true),
                $"{item.Shape} idle frame is stable");
        }
        var enterNewline = layout.Arrange(empty with { EnterScheme = FuiEnterProfiles.IdleNewlineId }, 72, 16);
        Eq(true, enterNewline.Rows[^2].Text.StartsWith("╰───", StringComparison.Ordinal) &&
                 enterNewline.Rows[^2].Text.EndsWith("───╯", StringComparison.Ordinal),
            "idle boxed composer renders a clean bottom border without Enter hints");
        var busyNewline = layout.Arrange(view with
        {
            Draft = "",
            Cursor = 0,
            Status = "生成中",
            Busy = true,
            EnterScheme = FuiEnterProfiles.IdleNewlineId
        }, 80, 18);
        Eq(true, busyNewline.Rows[^2].Text.StartsWith("╰───", StringComparison.Ordinal) &&
                 busyNewline.Rows[^2].Text.EndsWith("───╯", StringComparison.Ordinal) &&
                 !busyNewline.Rows[^2].Text.Contains("插队", StringComparison.Ordinal) &&
                 !busyNewline.Rows[^2].Text.Contains("Esc 停止", StringComparison.Ordinal),
            "busy boxed composer renders a clean bottom border without residual keyboard hints");
        var busySend = layout.Arrange(view with
        {
            Draft = "",
            Cursor = 0,
            Status = "生成中",
            Busy = true,
            EnterScheme = FuiEnterProfiles.IdleSendId
        }, 80, 18);
        Eq(true, busySend.Rows[^2].Text.StartsWith("╰───", StringComparison.Ordinal) &&
                 busySend.Rows[^2].Text.EndsWith("───╯", StringComparison.Ordinal) &&
                 !busySend.Rows[^2].Text.Contains("插话", StringComparison.Ordinal),
            "Enter-sends busy boxed composer renders a clean bottom border without residual hints");
        var inlineEdit = layout.Arrange(view with { InlineEditHint = "重命名会话" }, 80, 18);
        Eq(true, inlineEdit.Rows[^2].Text.Contains("✎ 重命名会话", StringComparison.Ordinal),
            "explicit inline-edit mode still displays its active prompt on the composer bottom border");

        // Multi-line boxed composer keeps intact left and right vertical borders on EVERY draft line.
        var multiLineBox = layout.Arrange(view with
        {
            Draft = "line1\nline2\nline3\nline4",
            Cursor = 23,
            ComposerShape = "box"
        }, 80, 20);
        var boxTop = multiLineBox.Rows.First(r => r.Ink == Ink.Status && r.Text.StartsWith("╭─", StringComparison.Ordinal));
        var boxBottom = multiLineBox.Rows[^2];
        var boxDraftRows = multiLineBox.Rows.Where(r => r.Ink == Ink.Composer).ToArray();
        Eq(4, boxDraftRows.Length, "multi-line draft renders 4 composer rows");
        Eq(TerminalText.Width(boxTop.Text), TerminalText.Width(boxBottom.Text),
            "boxed composer top and bottom borders share identical display width");
        foreach (var draftRow in boxDraftRows)
        {
            Eq(true, draftRow.Text.StartsWith("│ ", StringComparison.Ordinal) &&
                     draftRow.Text.EndsWith(" │", StringComparison.Ordinal) &&
                     TerminalText.Width(draftRow.Text) == TerminalText.Width(boxTop.Text),
                $"boxed composer row preserves closed left and right borders: [{draftRow.Text}]");
        }

        var streaming = layout.Arrange(view with
        {
            Lines = [new("assistant", "LIVE")],
            Draft = "",
            Cursor = 0,
            Status = "生成中",
            Busy = true,
            BusySinceTimestamp = Environment.TickCount64
        }, 80, 18);
        Eq(true, streaming.Rows.Any(row => row.Text.Contains("◆ FUMO · 生成中", StringComparison.Ordinal)),
            "live assistant identifies the active turn");
        Eq(true, streaming.Rows.Any(row => row.Ink == Ink.Status && row.Text.Contains("生成中", StringComparison.Ordinal)),
            "live status remains visible");
        var settled = layout.Arrange(view with
        {
            Lines = [new("assistant", "LIVE")],
            Draft = "",
            Cursor = 0,
            Busy = false
        }, 80, 18);
        var liveDiff = TerminalSurface.Diff(streaming, settled, true);
        Eq(true, liveDiff.Contains("◆ FUMO") && !liveDiff.Contains("\x1b[2J"),
            "finishing a turn repaints only the affected hierarchy");
        Eq(true, layout.Arrange(view with { Status = "失败" }, 80, 18).Rows.Any(row =>
                row.Ink == Ink.Status && row.Text.Contains("× 失败", StringComparison.Ordinal)),
            "failed turns use a distinct terminal state");
        Eq(true, layout.Arrange(view with
            {
                Status = "生成中",
                Busy = true,
                BusySinceTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                LiveTokensPerSecond = 64.2
            }, 80, 18).Rows.Any(row =>
                row.Ink == Ink.Status && row.Text.Contains("生成中 · 64.2 tok/s", StringComparison.Ordinal) &&
                !row.Text.Contains("0.0s", StringComparison.Ordinal)),
            "busy status displays real-time token speed instead of redundant elapsed timer");
        Eq(true, layout.Arrange(view with
            {
                Status = "已完成",
                LastTurnTokensPerSecond = 58.6
            }, 80, 18).Rows.Any(row =>
                row.Ink == Ink.Status && row.Text.Contains("● 已完成 · 58.6 tok/s", StringComparison.Ordinal)),
            "completed status keeps the measured token speed");

        var approval = view with { Approval = "是否允许执行工具 read？\n{\"path\":\"src/中文.cs\"}" };
        var titleOnly = layout.Arrange(approval, 66, 6);
        Eq(false, titleOnly.CanApprove, "approval requires a painted argument row");
        Eq(true, titleOnly.Rows.Any(r => r.Ink == Ink.Approval && r.Text.Contains("read")), "approval shows the tool name");
        var armed = layout.Arrange(approval, 66, 7);
        Eq(true, armed.CanApprove, "approval arms only after the argument row is painted");
        Eq(true, armed.Rows.Any(r => r.Ink == Ink.Approval && r.Text.Contains("! F2", StringComparison.Ordinal)),
            "approval keeps the explicit allow key");
        Eq(true, armed.Rows.Any(row => row.Ink == Ink.Composer), "approval leaves the composer anchored");
        Eq(true, armed.Rows.Any(row => row.Ink == Ink.Status && row.Text.Contains("! 等待许可", StringComparison.Ordinal)),
            "approval changes the persistent state row");
        var duplicate = "是否允许执行工具 write_file？\n{\"path\":\"review.txt\"}";
        var focused = layout.Arrange(view with
        {
            Lines = [new("approval", duplicate)],
            Approval = duplicate
        }, 80, 20);
        Eq(1, focused.Rows.Count(row => row.Text.Contains("是否允许执行工具 write_file", StringComparison.Ordinal)),
            "the active approval owns its request row instead of duplicating it in the transcript");

        var welcome = layout.Arrange(view with { Lines = [], ShowWelcome = true }, 80, 24);
        Eq(true, welcome.Rows.Any(row => row.Text.Contains("███████╗", StringComparison.Ordinal)) &&
                welcome.Rows.Any(row => row.Text.Trim() == "FUMO"),
            "empty session renders the FUI welcome lockup");
        var quiet = layout.Arrange(view with { Lines = [], ShowWelcome = false }, 80, 24);
        Eq(false, quiet.Rows.Any(row => row.Text.Trim() == "FUMO"),
            "welcome lockup can be disabled");
        var longHeader = layout.Arrange(view with
        {
            Project = "C:/very/long/source/layout/project-name",
            Model = "model-right",
            Lines = [],
            Draft = "",
            Cursor = 0
        }, 80, 18);
        Eq(true, longHeader.Rows[0].Text.StartsWith("FUI  ▸ project-name", StringComparison.Ordinal) &&
                !longHeader.Rows[0].Text.Contains("model-right", StringComparison.Ordinal),
            "header keeps a readable project identity without duplicating the model on top-right");
        Eq(true, longHeader.Rows[^1].Text.Contains("⬢ 模型", StringComparison.Ordinal) &&
                longHeader.Rows[^1].Text.Contains("model-right", StringComparison.Ordinal) &&
                longHeader.Rows[^1].Text.Contains("▣ 权限", StringComparison.Ordinal) &&
                longHeader.Rows[^1].Text.Contains("⊞ 工具", StringComparison.Ordinal) &&
                !longHeader.Rows[^1].Text.Contains("✚ 诊断", StringComparison.Ordinal) &&
                longHeader.Rows[^1].Text.Contains("⚙ 设置", StringComparison.Ordinal),
            "bottom toolbar below composer exposes 4 clean buttons plus active model display on the right without doctor duplication");
        var topBorder = longHeader.Rows.First(r => r.Ink == Ink.Status && r.Text.StartsWith("╭─", StringComparison.Ordinal));
        Eq(true, topBorder.Text.EndsWith("● 运行中 ─╮", StringComparison.Ordinal),
            "status pill is pinned to the top-right corner of the composer border");
        Eq(false, longHeader.Rows[0].Text.Contains("C:/very/long/source/layout", StringComparison.Ordinal),
            "header does not spend the row on an unusable clipped absolute path");
    }

    private static ConsoleKeyInfo Key(ConsoleKey key, bool control = false, bool shift = false, bool alt = false) =>
        new('\0', key, shift, alt, control);

    private static void Type(Composer c, string text)
    {
        foreach (var ch in text) c.Edit(new(ch, TypedKey(ch), false, false, false));
    }

    private static void Paste(Composer c, string text)
    {
        foreach (var ch in text) c.Edit(new(ch, (ConsoleKey)0, false, false, false));
    }

    private static ConsoleKey TypedKey(char c) => c switch
    {
        >= 'a' and <= 'z' => ConsoleKey.A + (c - 'a'),
        >= 'A' and <= 'Z' => ConsoleKey.A + (c - 'A'),
        ' ' => ConsoleKey.Spacebar,
        '\t' => ConsoleKey.Tab,
        '\n' or '\r' => ConsoleKey.Enter,
        _ => ConsoleKey.Oem1
    };

    private static void Eq<T>(T expected, T actual, string context)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{context}: expected [{expected}], got [{actual}]");
    }
}
