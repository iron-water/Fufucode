using System.Diagnostics;

namespace Fufucode.Fui;

// OMP-style above-composer live docks: Plan/Todo spine, live Shell/background command output,
// pending Steer/Queue pills, and animated Working... + 1-line streaming Thinking bar.
internal static class FuiComposerDocks
{
    private static readonly string[] Starburst = ["✳", "✶", "✻", "✽", "✢", "✦"];
    private static readonly string[] BrailleSpinner = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧"];

    internal static List<ScreenRow> BuildRows(TuiView view, int columns, int maxRows, bool hasOverlay)
    {
        var result = new List<ScreenRow>();
        if (columns < 12 || maxRows <= 0 || view.Approval is not null || hasOverlay)
            return result;

        // 1. Plan / Todo dock (matches OMP ui/dock/todo.tsx).
        if (view.PlanDock is { HasItems: true } plan &&
            !string.Equals(view.PlanDockMode, "hide", StringComparison.OrdinalIgnoreCase) &&
            result.Count < maxRows)
        {
            AppendPlanDock(result, plan, view.PlanDockMode, columns, maxRows - result.Count);
        }

        // 2. Live !cmd Shell dock (matches OMP ui/dock/pending-shell.tsx).
        if (view.ShellDock is { } shell && result.Count < maxRows)
        {
            AppendShellDock(result, shell, columns, maxRows - result.Count);
        }

        // 3. Detached background run_command jobs (S2 async steer).
        if (view.BackgroundCommands is { Count: > 0 } bgCommands && result.Count < maxRows)
        {
            AppendBackgroundCommands(result, bgCommands, columns, maxRows - result.Count);
        }

        // 4. Queued / Steering pills right above composer.
        if (view.QueuedEntries is { Count: > 0 } queued && result.Count < maxRows)
        {
            AppendQueuedPills(result, queued, columns, maxRows - result.Count);
        }

        // 5. Animated Thinking (1-line live stream) + Working... shimmer (OMP frame/working.tsx).
        if (view.Busy && result.Count < maxRows)
        {
            AppendActivityDock(result, view, columns, maxRows - result.Count);
        }

        return result;
    }

    private static void AppendPlanDock(List<ScreenRow> target, FuiPlanSnapshot plan, string mode,
        int columns, int budget)
    {
        if (budget <= 0) return;
        var expanded = string.Equals(mode, "expanded", StringComparison.OrdinalIgnoreCase);
        var active = plan.Items.FirstOrDefault(item => item.State == FuiPlanItemState.InProgress);
        var headerSummary = active is not null
            ? $" · {TerminalText.SingleLine(active.Title)}"
            : plan.Completed == plan.Items.Count ? " · 全部完成" : "";
        var headerPrefix = $" ≡ TODO {plan.Completed}/{plan.Items.Count}";
        var headerSpans = new List<StyledSpan>
        {
            new(headerPrefix, Ink.Header),
            new(TerminalText.Clip(headerSummary, Math.Max(0, columns - TerminalText.Width(headerPrefix))), Ink.Info)
        };
        target.Add(ToRow(headerSpans, Ink.Header, columns));
        budget--;
        if (budget <= 0) return;

        var maxItems = expanded ? Math.Min(plan.Items.Count, budget) : Math.Min(3, budget);
        if (maxItems <= 0) return;

        // Compact mode prioritizes in-progress + pending items so the user sees what is happening now.
        var shown = expanded
            ? plan.Items.Take(maxItems).ToList()
            : plan.Items.Where(i => i.State != FuiPlanItemState.Completed).Take(maxItems).ToList();
        if (shown.Count == 0 && !expanded)
            shown = plan.Items.TakeLast(Math.Min(2, maxItems)).ToList();

        for (var i = 0; i < shown.Count && budget > 0; i++)
        {
            var item = shown[i];
            var branch = i == shown.Count - 1 ? " └─ " : " ├─ ";
            var glyphInk = item.State switch
            {
                FuiPlanItemState.Completed => Ink.ToolSuccess,
                FuiPlanItemState.InProgress => Ink.ToolRunning,
                _ => Ink.Quiet
            };
            var textInk = item.State switch
            {
                FuiPlanItemState.Completed => Ink.Quiet,
                FuiPlanItemState.InProgress => Ink.Plain,
                _ => Ink.Info
            };
            var prefix = branch + item.Glyph + " ";
            var title = TerminalText.Clip(TerminalText.SingleLine(item.Title), Math.Max(1, columns - TerminalText.Width(prefix)));
            var spans = new List<StyledSpan>
            {
                new(branch, Ink.CodeFence),
                new(item.Glyph + " ", glyphInk),
                new(title, textInk)
            };
            target.Add(ToRow(spans, textInk, columns));
            budget--;
        }
    }

    private static void AppendShellDock(List<ScreenRow> target, FuiShellDock shell, int columns, int budget)
    {
        if (budget <= 0) return;
        var spin = BrailleSpinner[(int)(Environment.TickCount64 / 80 % BrailleSpinner.Length)];
        var elapsed = FormatElapsed(DateTimeOffset.UtcNow - shell.StartedAt);
        var modeTag = shell.IncludeInContext ? "!" : "!!";
        var prefix = $" {spin} {modeTag}$ ";
        var suffix = $"  {elapsed}  Esc 取消";
        var cmdBudget = Math.Max(6, columns - TerminalText.Width(prefix) - TerminalText.Width(suffix));
        var cmd = TerminalText.Clip(TerminalText.SingleLine(shell.Command), cmdBudget);
        var spans = new List<StyledSpan>
        {
            new($" {spin} ", Ink.ToolRunning),
            new($"{modeTag}$ ", Ink.Header),
            new(cmd, Ink.Plain),
            new(suffix, Ink.Quiet)
        };
        target.Add(ToRow(spans, Ink.ToolRunning, columns));
        budget--;

        var maxOut = Math.Min(4, budget);
        var start = Math.Max(0, shell.OutputLines.Count - maxOut);
        for (var i = start; i < shell.OutputLines.Count && budget > 0; i++)
        {
            var line = TerminalText.Clip(TerminalText.SingleLine(shell.OutputLines[i]), Math.Max(1, columns - 4));
            var outSpans = new List<StyledSpan>
            {
                new(" │ ", Ink.CodeFence),
                new(line, Ink.Quiet)
            };
            target.Add(ToRow(outSpans, Ink.Quiet, columns));
            budget--;
        }
    }

    private static void AppendBackgroundCommands(List<ScreenRow> target, IReadOnlyList<FuiBackgroundCommand> commands,
        int columns, int budget)
    {
        var spin = BrailleSpinner[(int)(Environment.TickCount64 / 100 % BrailleSpinner.Length)];
        for (var i = 0; i < commands.Count && i < 2 && budget > 0; i++)
        {
            var bg = commands[i];
            var elapsed = FormatElapsed(DateTimeOffset.UtcNow - bg.StartedAt);
            var prefix = $" {spin} 后台 $ ";
            var suffix = $" · {elapsed}";
            var cmd = TerminalText.Clip(TerminalText.SingleLine(bg.Command),
                Math.Max(6, columns - TerminalText.Width(prefix) - TerminalText.Width(suffix)));
            var spans = new List<StyledSpan>
            {
                new($" {spin} ", Ink.ToolRunning),
                new("后台 $ ", Ink.Header),
                new(cmd, Ink.Info),
                new(suffix, Ink.Quiet)
            };
            target.Add(ToRow(spans, Ink.Info, columns));
            budget--;
        }
    }

    private static void AppendQueuedPills(List<ScreenRow> target, IReadOnlyList<FuiQueueEntry> queued,
        int columns, int budget)
    {
        var maxShow = Math.Min(2, budget);
        for (var i = 0; i < queued.Count && i < maxShow; i++)
        {
            var item = queued[i];
            var badge = item.Steering ? " ↳ 插队: " : " ⇥ 排队: ";
            var badgeInk = item.Steering ? Ink.Header : Ink.Info;
            var more = i == maxShow - 1 && queued.Count > maxShow ? $" (+{queued.Count - maxShow})" : "";
            var body = TerminalText.Clip(TerminalText.SingleLine(item.Text),
                Math.Max(4, columns - TerminalText.Width(badge) - TerminalText.Width(more)));
            var spans = new List<StyledSpan>
            {
                new(badge, badgeInk),
                new(body, Ink.Plain)
            };
            if (more.Length > 0) spans.Add(new(more, Ink.Quiet));
            target.Add(ToRow(spans, badgeInk, columns));
        }
    }

    private static void AppendActivityDock(List<ScreenRow> target, TuiView view, int columns, int budget)
    {
        var tick = Environment.TickCount64;
        // Optional row 1: 1-line live streaming Thinking preview with animated starburst.
        if (budget >= 2 && !string.IsNullOrWhiteSpace(view.LiveThinkingLine))
        {
            var star = Starburst[(int)(tick / 120 % Starburst.Length)];
            var prefix = $" {star} Thinking · ";
            var snippet = TerminalText.Clip(TerminalText.SingleLine(view.LiveThinkingLine),
                Math.Max(4, columns - TerminalText.Width(prefix)));
            var spans = new List<StyledSpan>
            {
                new($" {star} ", Ink.Header),
                new("Thinking", Ink.Info),
                new(" · ", Ink.Quiet),
                new(snippet, Ink.Thinking)
            };
            target.Add(ToRow(spans, Ink.Thinking, columns));
            budget--;
        }

        if (budget <= 0) return;

        // Row 2: Animated OMP-style shimmer "Working..." + current activity phase + elapsed.
        var spin = BrailleSpinner[(int)(tick / 80 % BrailleSpinner.Length)];
        const string word = "Working…";
        var phase = (int)(tick / 95 % (word.Length + 4));
        var workingSpans = new List<StyledSpan>
        {
            new($" {spin} ", Ink.ToolRunning)
        };
        for (var i = 0; i < word.Length; i++)
        {
            var dist = Math.Abs(i - phase);
            var ink = dist == 0 ? Ink.Header : dist == 1 ? Ink.Info : Ink.Quiet;
            workingSpans.Add(new(word[i].ToString(), ink));
        }
        var label = !string.IsNullOrWhiteSpace(view.LiveWorkingLabel)
            ? TerminalText.SingleLine(view.LiveWorkingLabel)
            : !string.IsNullOrWhiteSpace(view.LiveThinkingLine)
                ? "思考中"
                : "";
        var elapsed = view.BusySinceTimestamp is { } started
            ? FormatElapsed(Stopwatch.GetElapsedTime(started))
            : "";
        var usedWidth = 3 + TerminalText.Width(word);
        if (label.Length > 0)
        {
            var tailWidth = elapsed.Length > 0 ? TerminalText.Width(elapsed) + 3 : 0;
            var labelBudget = Math.Max(0, columns - usedWidth - 3 - tailWidth);
            if (labelBudget >= 4)
            {
                workingSpans.Add(new(" · ", Ink.Quiet));
                workingSpans.Add(new(TerminalText.Clip(label, labelBudget), Ink.Plain));
            }
        }
        if (elapsed.Length > 0)
        {
            workingSpans.Add(new(" · ", Ink.Quiet));
            workingSpans.Add(new(elapsed, Ink.Quiet));
        }
        target.Add(ToRow(workingSpans, Ink.ToolRunning, columns));
    }

    private static string FormatElapsed(TimeSpan duration) => duration.TotalMinutes >= 1
        ? $"{(int)duration.TotalMinutes}:{duration.Seconds:00}"
        : $"{Math.Max(0, duration.TotalSeconds):0.0}s";

    private static ScreenRow ToRow(List<StyledSpan> spans, Ink fallbackInk, int columns)
    {
        var remaining = Math.Max(0, columns);
        var fitted = new List<StyledSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (remaining <= 0) break;
            var clipped = TerminalText.Clip(span.Text, remaining);
            if (clipped.Length == 0) continue;
            fitted.Add(span with { Text = clipped });
            remaining -= TerminalText.Width(clipped);
        }
        var text = string.Concat(fitted.Select(s => s.Text));
        return new(text, fallbackInk, Spans: StyledSpanList.From(fitted));
    }
}
