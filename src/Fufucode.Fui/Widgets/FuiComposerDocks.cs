using System.Diagnostics;

namespace Fufucode.Fui;

// OMP-style above-composer live docks: Plan/Todo spine, live Shell/background command output,
// pending Steer/Queue pills, and animated Working... + 1-line streaming Thinking bar.
internal static class FuiComposerDocks
{
    // Fufucode signature Thinking notes: bouncing musical rhythm pairs (left note, right note, accent slot).
    private static readonly (string Left, string Right, int Accent)[] ThinkingNotes =
    [
        ("♩", "♪", 1),
        ("♪", "♫", 1),
        ("♫", "♬", 0),
        ("♬", "♪", 0),
        ("·", "♫", 1),
        ("♪", "♬", 1),
        ("♫", "♪", 0),
        ("♩", "·", 0)
    ];

    // Purple character-fracture & reassembly glyphs for the Thinking word animation:
    // As fracture deepens (0.0 -> 1.0), characters crack -> split -> disperse into shards and turn progressively paler purple.
    private static readonly char[] FractureCrackedChars = ['┬', 'ħ', 'ı', 'ŋ', 'ķ', 'ı', 'ŋ', 'ǥ'];
    private static readonly char[] FractureSplitGlyphs = ['▞', '▚', '╱', '╲', '▙', '▜', '▛', '▟'];
    private static readonly char[] FractureShardGlyphs = ['░', '⁖', '⁘', '⊹', '⠁', '⠈', '⠐', '⠠'];

    // Fufucode signature Working EDM audio spectrum equalizer bars (8 vertical heights).
    private static readonly char[] EqualizerBlocks = ['▁', '▂', '▃', '▄', '▅', '▆', '▇', '█'];
    private static readonly double[] EqFreqs = [0.0095, 0.0135, 0.0110, 0.0160, 0.0125, 0.0085];
    private static readonly double[] EqPhases = [0.0, 1.3, 2.7, 0.8, 3.9, 5.1];
    private static readonly string[] BrailleSpinner = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧"];

    internal static List<ScreenRow> BuildRows(TuiView view, int columns, int maxRows, bool hasOverlay) =>
        BuildRows(view, columns, maxRows, hasOverlay, out _);

    internal static List<ScreenRow> BuildRows(TuiView view, int columns, int maxRows, bool hasOverlay,
        out List<string?> rowActions)
    {
        var result = new List<ScreenRow>();
        rowActions = new List<string?>();
        if (columns < 12 || maxRows <= 0 || view.Approval is not null || hasOverlay)
            return result;

        // 1. Plan / Todo dock (matches OMP ui/dock/todo.tsx).
        if (view.PlanDock is { HasItems: true } plan &&
            !string.Equals(view.PlanDockMode, "hide", StringComparison.OrdinalIgnoreCase) &&
            result.Count < maxRows)
        {
            AppendPlanDock(result, rowActions, plan, view.PlanDockMode, columns, maxRows - result.Count);
        }

        // 2. Live !cmd Shell dock (matches OMP ui/dock/pending-shell.tsx).
        if (view.ShellDock is { } shell && result.Count < maxRows)
        {
            AppendShellDock(result, rowActions, shell, view.Project, columns, maxRows - result.Count);
        }

        // 3. Detached background run_command jobs (S2 async steer).
        if (view.BackgroundCommands is { Count: > 0 } bgCommands && result.Count < maxRows)
        {
            AppendBackgroundCommands(result, rowActions, bgCommands, view.Project, columns, maxRows - result.Count);
        }

        // 4. Queued / Steering pills right above composer.
        if (view.QueuedEntries is { Count: > 0 } queued && result.Count < maxRows)
        {
            AppendQueuedPills(result, rowActions, queued, columns, maxRows - result.Count);
        }

        // 5. Animated Thinking (1-line live stream) + Working... shimmer (OMP frame/working.tsx).
        if (view.Busy && result.Count < maxRows)
        {
            AppendActivityDock(result, rowActions, view, columns, maxRows - result.Count);
        }

        return result;
    }

    private static void AppendPlanDock(List<ScreenRow> target, List<string?> actions, FuiPlanSnapshot plan, string mode,
        int columns, int budget)
    {
        if (budget <= 0) return;
        var expanded = string.Equals(mode, "expanded", StringComparison.OrdinalIgnoreCase);
        var countText = $"{plan.Completed}/{plan.Items.Count}";
        var maxItems = budget > 1
            ? (expanded ? Math.Min(plan.Items.Count, budget - 1) : Math.Min(3, budget - 1))
            : 0;
        var allCompleted = plan.Completed == plan.Items.Count;

        // Compact mode prioritizes in-progress + pending items; collapse single remaining step or
        // completed summary directly into the header row so the active step is never printed twice.
        var shown = !expanded && allCompleted
            ? []
            : maxItems <= 0
                ? []
                : expanded
                    ? plan.Items.Take(maxItems).ToList()
                    : plan.Items.Where(i => i.State != FuiPlanItemState.Completed).Take(maxItems).ToList();

        var inlineItem = !expanded && shown.Count == 1 ? shown[0] : null;
        if (inlineItem is not null)
        {
            var glyphInk = inlineItem.State == FuiPlanItemState.InProgress ? Ink.ToolRunning : Ink.ToolPath;
            var textInk = inlineItem.State == FuiPlanItemState.InProgress ? Ink.ToolTitle : Ink.ToolTarget;
            var lead = $"╭── TODO {countText} · {inlineItem.Glyph} ";
            var title = TerminalText.Clip(TerminalText.SingleLine(inlineItem.Title),
                Math.Max(0, columns - TerminalText.Width(lead)));
            var singleSpans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new("TODO ", Ink.ToolTitle),
                new(countText, Ink.ToolWarn),
                new(" · ", Ink.Quiet),
                new(inlineItem.Glyph + " ", glyphInk),
                new(title, textInk)
            };
            target.Add(ToRow(singleSpans, Ink.ToolTitle, columns));
            actions.Add("plan-dock-toggle");
            return;
        }

        var active = plan.Items.FirstOrDefault(item => item.State == FuiPlanItemState.InProgress);
        var headerSummary = allCompleted
            ? " · 全部完成"
            : shown.Count == 0 && active is not null
                ? $" · {TerminalText.SingleLine(active.Title)}"
                : "";
        var headerLead = "╭── TODO ";
        var usedHead = TerminalText.Width(headerLead) + TerminalText.Width(countText);
        var headerSpans = new List<StyledSpan>
        {
            new("╭── ", Ink.ToolBorder),
            new("TODO ", Ink.ToolTitle),
            new(countText, Ink.ToolWarn)
        };
        if (headerSummary.Length > 0)
            headerSpans.Add(new(TerminalText.Clip(headerSummary, Math.Max(0, columns - usedHead)), Ink.ToolPath));
        target.Add(ToRow(headerSpans, Ink.ToolTitle, columns));
        actions.Add("plan-dock-toggle");
        budget--;
        if (budget <= 0 || shown.Count == 0) return;

        for (var i = 0; i < shown.Count && budget > 0; i++)
        {
            var item = shown[i];
            var branch = i == shown.Count - 1 ? "╰── " : "├── ";
            var glyphInk = item.State switch
            {
                FuiPlanItemState.Completed => Ink.ToolSuccess,
                FuiPlanItemState.InProgress => Ink.ToolRunning,
                _ => Ink.ToolPath
            };
            var textInk = item.State switch
            {
                FuiPlanItemState.Completed => Ink.ToolPath,
                FuiPlanItemState.InProgress => Ink.ToolTitle,
                _ => Ink.ToolTarget
            };
            var prefix = branch + item.Glyph + " ";
            var title = TerminalText.Clip(TerminalText.SingleLine(item.Title), Math.Max(1, columns - TerminalText.Width(prefix)));
            var spans = new List<StyledSpan>
            {
                new(branch, Ink.ToolBorder),
                new(item.Glyph + " ", glyphInk),
                new(title, textInk)
            };
            target.Add(ToRow(spans, textInk, columns));
            actions.Add("plan");
            budget--;
        }
    }

    private static void AppendShellDock(List<ScreenRow> target, List<string?> actions, FuiShellDock shell, string? project,
        int columns, int budget)
    {
        if (budget <= 0) return;
        var spin = BrailleSpinner[(int)(Environment.TickCount64 / 80 % BrailleSpinner.Length)];
        var elapsed = FormatElapsed(DateTimeOffset.UtcNow - shell.StartedAt);
        var modeTag = shell.IncludeInContext ? "!" : "!!";
        var prefix = $"╭── {spin} {modeTag}$ ";
        var suffix = $"  {elapsed}  Esc 取消";
        var cmdBudget = Math.Max(6, columns - TerminalText.Width(prefix) - TerminalText.Width(suffix));
        var rawCmd = ToolCallProjection.SummarizeCommandTarget(shell.Command) ?? TerminalText.SingleLine(shell.Command);
        var cmd = TerminalText.Clip(TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(rawCmd), project), cmdBudget);
        var spans = new List<StyledSpan>
        {
            new("╭── ", Ink.ToolBorder),
            new($"{spin} ", Ink.ToolRunning),
            new($"{modeTag}$ ", Ink.ToolWarn),
            new(cmd, Ink.ToolTarget),
            new(suffix, Ink.ToolPath)
        };
        target.Add(ToRow(spans, Ink.ToolRunning, columns));
        actions.Add("shell-cancel");
        budget--;

        var maxOut = Math.Min(4, budget);
        var start = Math.Max(0, shell.OutputLines.Count - maxOut);
        for (var i = start; i < shell.OutputLines.Count && budget > 0; i++)
        {
            var line = TerminalText.Clip(TerminalText.SingleLine(shell.OutputLines[i]), Math.Max(1, columns - 3));
            var outSpans = new List<StyledSpan>
            {
                new("│  ", Ink.ToolBorder),
                new(line, Ink.ToolTarget)
            };
            target.Add(ToRow(outSpans, Ink.ToolTarget, columns));
            actions.Add("shell-cancel");
            budget--;
        }
    }

    private static void AppendBackgroundCommands(List<ScreenRow> target, List<string?> actions,
        IReadOnlyList<FuiBackgroundCommand> commands, string? project, int columns, int budget)
    {
        var spin = BrailleSpinner[(int)(Environment.TickCount64 / 100 % BrailleSpinner.Length)];
        for (var i = 0; i < commands.Count && i < 2 && budget > 0; i++)
        {
            var bg = commands[i];
            var elapsed = FormatElapsed(DateTimeOffset.UtcNow - bg.StartedAt);
            var prefix = $"╭── {spin} 后台 $ ";
            var suffix = $" · {elapsed}";
            var summary = ToolCallProjection.SummarizeCommandTarget(bg.Command) ?? TerminalText.SingleLine(bg.Command);
            var cmd = TerminalText.Clip(TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(summary), project),
                Math.Max(6, columns - TerminalText.Width(prefix) - TerminalText.Width(suffix)));
            var spans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new($"{spin} ", Ink.ToolRunning),
                new("后台 ", Ink.ToolTitle),
                new("$ ", Ink.ToolWarn),
                new(cmd, Ink.ToolTarget),
                new(suffix, Ink.ToolPath)
            };
            target.Add(ToRow(spans, Ink.ToolTarget, columns));
            actions.Add("bg");
            budget--;
        }
    }

    private static void AppendQueuedPills(List<ScreenRow> target, List<string?> actions, IReadOnlyList<FuiQueueEntry> queued,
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
            actions.Add("dequeue");
        }
    }

    private static void AppendActivityDock(List<ScreenRow> target, List<string?> actions, TuiView view, int columns, int budget)
    {
        var tick = Environment.TickCount64;
        // Row 1: Fufucode Thinking — bouncing purple musical notes + purple character fracture & reassembly animation
        // (intact rich purple -> hairline crack -> split blocks -> pale lilac shards -> reassembled).
        if (budget >= 2 && !string.IsNullOrWhiteSpace(view.LiveThinkingLine))
        {
            var isLight = string.Equals(view.Theme, "light", StringComparison.OrdinalIgnoreCase);
            var spans = BuildFractureThinkingSpans(tick, isLight, out var prefixWidth);
            var snippet = TerminalText.Clip(TerminalText.SingleLine(view.LiveThinkingLine),
                Math.Max(4, columns - prefixWidth - 3));
            spans.Add(new(" · ", Ink.Quiet));
            spans.Add(new(snippet, Ink.Thinking));
            target.Add(ToRow(spans, Ink.Thinking, columns));
            actions.Add("thoughts");
            budget--;
        }

        if (budget <= 0) return;

        // Row 2: Fufucode Working — EDM audio spectrum equalizer bars + dark-to-bright letter sweep.
        const string word = "Working…";
        var workingSpans = new List<StyledSpan>(20) { new(" ", Ink.Plain) };
        for (var bar = 0; bar < EqFreqs.Length; bar++)
        {
            var primary = Math.Sin(tick * EqFreqs[bar] + EqPhases[bar]);
            var overtone = 0.35 * Math.Sin(tick * (EqFreqs[bar] * 1.9) + EqPhases[bar] * 1.7);
            var norm = Math.Clamp((primary + overtone + 1.35) / 2.70, 0.0, 1.0);
            var level = Math.Clamp((int)Math.Round(norm * (EqualizerBlocks.Length - 1)), 0, EqualizerBlocks.Length - 1);
            var barInk = level >= 6 ? Ink.AnimPeak
                : level >= 4 ? Ink.AnimBright
                : level >= 2 ? Ink.AnimMid
                : Ink.AnimLow;
            workingSpans.Add(new(EqualizerBlocks[level].ToString(), barInk));
        }
        workingSpans.Add(new(" ", Ink.Plain));

        // Smooth 5-step dark -> bright -> peak light sweep travelling left-to-right across "Working…".
        var sweepRange = word.Length + 8.0;
        var sweepPos = ((tick / 65.0) % sweepRange) - 4.0;
        for (var i = 0; i < word.Length; i++)
        {
            var delta = i - sweepPos;
            double intensity;
            if (delta > 1.8)
            {
                // Leading edge (not yet lit): dark.
                intensity = 0.0;
            }
            else if (delta >= -0.8)
            {
                // Rising front from dark -> peak.
                var u = 1.0 - Math.Abs(delta) / 1.8;
                intensity = Math.Clamp(0.5 * (1.0 + Math.Cos(Math.PI * (1.0 - Math.Clamp(u, 0.0, 1.0)))), 0.0, 1.0);
            }
            else
            {
                // Soft glowing trail behind the wave head.
                var trail = (-delta - 0.8) / 3.8;
                intensity = trail >= 1.0 ? 0.0 : (1.0 - trail) * (1.0 - trail) * 0.85;
            }

            var ink = intensity >= 0.85 ? Ink.AnimPeak
                : intensity >= 0.62 ? Ink.AnimBright
                : intensity >= 0.38 ? Ink.AnimMid
                : intensity >= 0.16 ? Ink.AnimLow
                : Ink.AnimDim;
            workingSpans.Add(new(word[i].ToString(), ink));
        }

        var label = !string.IsNullOrWhiteSpace(view.LiveWorkingLabel)
            ? TerminalLayout.ShortenPathsInText(TerminalText.SingleLine(view.LiveWorkingLabel), view.Project)
            : !string.IsNullOrWhiteSpace(view.LiveThinkingLine)
                ? "思考中"
                : "";
        var elapsed = view.BusySinceTimestamp is { } started
            ? FormatElapsed(Stopwatch.GetElapsedTime(started))
            : "";
        var usedWidth = 1 + EqFreqs.Length + 1 + TerminalText.Width(word);
        if (label.Length > 0)
        {
            var tailWidth = elapsed.Length > 0 ? TerminalText.Width(elapsed) + 3 : 0;
            var labelBudget = Math.Max(0, columns - usedWidth - 3 - tailWidth);
            if (labelBudget >= 4)
            {
                workingSpans.Add(new(" · ", Ink.Quiet));
                workingSpans.Add(new(TerminalText.Clip(label, labelBudget), Ink.ToolTarget));
            }
        }
        if (elapsed.Length > 0)
        {
            workingSpans.Add(new(" · ", Ink.Quiet));
            workingSpans.Add(new(elapsed, Ink.ToolPath));
        }
        target.Add(ToRow(workingSpans, Ink.ToolRunning, columns));
        actions.Add("working");
    }

    internal static List<StyledSpan> BuildFractureThinkingSpans(long tickMs, bool isLightTheme) =>
        BuildFractureThinkingSpans(tickMs, isLightTheme, out _);

    internal static List<StyledSpan> BuildFractureThinkingSpans(long tickMs, bool isLightTheme, out int prefixWidth)
    {
        const string thinkWord = "Thinking";
        // 2800ms cycle: 2150ms rolling fracture-and-reassembly wave + 650ms crisp intact hold.
        const double cycleMs = 2800.0;
        const double waveDurationMs = 2150.0;
        var phaseMs = ((tickMs % (long)cycleMs) + (long)cycleMs) % (long)cycleMs;
        var inHold = phaseMs >= waveDurationMs;
        // Wave center travels from -2.2 across 0..7 to 9.4 so every character cracks, shatters, and heals cleanly.
        var waveCenter = inHold ? -10.0 : -2.2 + (phaseMs / waveDurationMs) * 11.6;
        var subPhase = (int)(tickMs / 110);

        var noteIdx = (int)(((tickMs / 140) % ThinkingNotes.Length + ThinkingNotes.Length) % ThinkingNotes.Length);
        var (leftNote, rightNote, accentSlot) = ThinkingNotes[noteIdx];
        prefixWidth = 1 + TerminalText.Width(leftNote) + TerminalText.Width(rightNote) + 1 + thinkWord.Length;

        var spans = new List<StyledSpan>(16)
        {
            new(" ", Ink.Plain),
            new(leftNote, accentSlot == 0 ? Ink.AnimNotePeak : Ink.AnimNoteLow),
            new(rightNote, accentSlot == 1 ? Ink.AnimNotePeak : Ink.AnimNoteLow),
            new(" ", Ink.Plain)
        };

        for (var i = 0; i < thinkWord.Length; i++)
        {
            var dist = Math.Abs(i - waveCenter);
            var fracture = dist < 2.35
                ? 0.5 * (1.0 + Math.Cos((dist / 2.35) * Math.PI))
                : 0.0;
            var glyph = fracture < 0.18
                ? thinkWord[i]
                : fracture < 0.44
                    ? FractureCrackedChars[i % FractureCrackedChars.Length]
                    : fracture < 0.72
                        ? FractureSplitGlyphs[(i + subPhase) % FractureSplitGlyphs.Length]
                        : FractureShardGlyphs[(i * 3 + subPhase) % FractureShardGlyphs.Length];
            var rgb = InterpolateFracturePurple(fracture, isLightTheme);
            spans.Add(new(glyph.ToString(), Ink.Thinking, FgRgb: rgb));
        }

        return spans;
    }

    /// <summary>
    /// Interpolates purple luminance strictly upward with fracture depth:
    /// intact (0.0) = vivid rich purple; deep fracture (1.0) = luminous pale lavender.
    /// </summary>
    internal static int InterpolateFracturePurple(double fracture, bool isLightTheme)
    {
        var t = Math.Clamp(fracture, 0.0, 1.0);
        // Dark theme: #9333EA (147, 51, 234) -> #F3E8FF (243, 232, 255)
        // Light theme: #6B21A8 (107, 33, 168) -> #E9D5FF (233, 213, 255)
        var (r0, g0, b0, r1, g1, b1) = isLightTheme
            ? (107, 33, 168, 233, 213, 255)
            : (147, 51, 234, 243, 232, 255);
        var r = (int)Math.Round(r0 + (r1 - r0) * t);
        var g = (int)Math.Round(g0 + (g1 - g0) * t);
        var b = (int)Math.Round(b0 + (b1 - b0) * t);
        return (r << 16) | (g << 8) | b;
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
