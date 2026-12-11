using System.Diagnostics;
using System.Text;

namespace FuFuCode.Core;

/// <summary>One line of a unified diff. Kind is '+' added, '-' removed, ' ' context or '\' for a no-newline marker.</summary>
public sealed record DiffLine(char Kind, string Text);

public sealed record DiffHunk(string Header, int OldStart, int OldLines, int NewStart, int NewLines,
    IReadOnlyList<DiffLine> Lines);

/// <summary>Read-only unified diff for one file. It never writes, stages, restores or reverts anything.</summary>
public sealed record FileDiff(string Path, string? OldPath, bool? IsBinary, bool Truncated,
    IReadOnlyList<DiffHunk> Hunks, string? Error)
{
    public string? OldMode { get; init; }
    public string? NewMode { get; init; }
}

/// <summary>
/// Both text sides of one file at view time: HEAD (null when untracked) and the current worktree copy.
/// Read-only; the diff view needs it for syntax highlighting and for expanding collapsed context,
/// neither of which a unified diff alone can supply.
/// </summary>
public sealed record DiffSides(string Path, string? OldText, string? NewText, bool Truncated, string? Error)
{
    public bool HasEitherSide => OldText is not null || NewText is not null;
}

public static class DiffQuery
{
    public const int DefaultContextLines = 3;
    public const int MaximumContextLines = 64;
    /// <summary>A diff is a view, not a document: keep the payload bounded so a large file cannot stall the caller.</summary>
    public const int MaximumDiffLines = 20000;
    /// <summary>Both sides are read for highlighting; refuse anything past this instead of loading it into the UI.</summary>
    public const int MaximumSideBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Reads both sides of one file: HEAD content (null when the file is untracked or has no HEAD)
    /// and the current worktree content (null when the file was deleted). Never writes to the repository.
    /// </summary>
    public static async Task<DiffSides> SidesAsync(string projectPath, string relativePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var project = AppDataLayout.NormalizeProjectPath(projectPath);
        try
        {
            var top = await GitAsync(project, ["rev-parse", "--show-toplevel"], cancellationToken);
            if (top.Code != 0) return new(relativePath, null, null, false, "not-a-git-worktree");
            var root = Path.GetFullPath(top.Output.Trim());
            var full = Resolve(project, relativePath, out var display);
            if (full is null) return new(display, null, null, false, "path-escapes-project");
            if (HasReparsePoint(full, project)) return new(display, null, null, false, "reparse-point-refused");

            string? newText = null;
            var truncated = false;
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                if (info.Length > MaximumSideBytes) truncated = true;
                else newText = await File.ReadAllTextAsync(full, Encoding.UTF8, cancellationToken);
            }

            string? oldText = null;
            var head = await GitAsync(root, ["rev-parse", "--verify", "HEAD"], cancellationToken);
            if (head.Code == 0)
            {
                var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                var show = await GitAsync(root, ["show", "HEAD:" + relative], cancellationToken);
                // Binary or oversized blobs come back empty/failed by design; the view then falls back to plain text.
                if (show.Code == 0 && show.Output.Length <= MaximumSideBytes) oldText = show.Output;
            }
            return new(display, oldText, truncated ? null : newText, truncated, null);
        }
        catch (System.ComponentModel.Win32Exception) { return new(relativePath, null, null, false, "git-unavailable"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(relativePath, null, null, false, "unreadable");
        }
    }

    public static Task<FileDiff> FileAsync(string projectPath, string relativePath,
        int contextLines = DefaultContextLines, int maximumLines = MaximumDiffLines,
        CancellationToken cancellationToken = default) =>
        ReadFileAsync(projectPath, relativePath, contextLines, maximumLines, backgroundPreview: false, cancellationToken);

    /// <summary>Preview a single literal path in the background without invoking configured clean/process filters.</summary>
    public static Task<FileDiff> PreviewFileAsync(string projectPath, string relativePath, int maximumLines,
        CancellationToken cancellationToken = default) =>
        ReadFileAsync(projectPath, relativePath, DefaultContextLines, maximumLines, backgroundPreview: true, cancellationToken);

    private static async Task<FileDiff> ReadFileAsync(string projectPath, string relativePath,
        int contextLines, int maximumLines, bool backgroundPreview, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (contextLines < 0 || contextLines > MaximumContextLines)
            throw new ArgumentOutOfRangeException(nameof(contextLines), "Context must be between 0 and 64 lines.");
        if (maximumLines < 1) throw new ArgumentOutOfRangeException(nameof(maximumLines), "The diff line limit must be positive.");
        var project = AppDataLayout.NormalizeProjectPath(projectPath);
        try
        {
            var top = await GitAsync(project, ["rev-parse", "--show-toplevel"], cancellationToken);
            if (top.Code != 0) return Failed(relativePath, false, "not-a-git-worktree");
            var root = Path.GetFullPath(top.Output.Trim());
            var full = Resolve(project, relativePath, out var display);
            if (full is null) return Failed(display, false, "path-escapes-project");
            if (HasReparsePoint(full, project)) return Failed(display, false, "reparse-point-refused");
            var path = Path.GetRelativePath(root, full).Replace('\\', '/');
            var options = new List<string>();
            if (backgroundPreview)
            {
                options.AddRange(["--literal-pathspecs", "--no-lazy-fetch", "-c", "core.untrackedCache=false"]);
                var attrs = await GitAsync(root, [.. options, "check-attr", "-z", "filter", "--", path], cancellationToken);
                var values = attrs.Output.Split('\0');
                if (attrs.Code != 0 || values.Length != 4 || values[0] != path || values[1] != "filter")
                    return Failed(display, false, "git-attributes-unavailable");
                if (values[2] is not ("unspecified" or "unset" or "set")) return Failed(display, false, "git-filtered-file");

                // Git can apply clean/process filters to a worktree diff even with --no-ext-diff and
                // --no-textconv. Neutralize every configured driver in the child in case attributes change.
                var filters = await GitAsync(root, [.. options, "config", "--null", "--name-only", "--get-regexp",
                    @"^filter\..*\.(clean|process|required)$"], cancellationToken);
                if (filters.Code is not (0 or 1)) return Failed(display, false, "git-config-unavailable");
                foreach (var key in filters.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal))
                    options.AddRange(["-c", key + (key.EndsWith(".required", StringComparison.Ordinal) ? "=false" : "=")]);
            }
            var head = await GitAsync(root, ["rev-parse", "--verify", "HEAD"], cancellationToken);
            var tracked = await GitAsync(root, [.. options, "ls-files", "--error-unmatch", "--", path], cancellationToken);
            if (head.Code != 0 || tracked.Code != 0)
            {
                if (!File.Exists(full)) return new(display, null, null, false, [], null);
                var added = await GitAsync(root, [.. options, "diff", "--no-index", "--no-ext-diff", "--no-textconv", "--no-color", $"-U{contextLines}", "--", OperatingSystem.IsWindows() ? "NUL" : "/dev/null", full], cancellationToken);
                return added.Code is 0 or 1 ? Parse(display, added.Output, maximumLines) : Failed(display, false, "git-diff-failed");
            }
            var args = new List<string> { "diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--no-color",
                $"-U{contextLines}" };
            args.Add("HEAD");
            args.Add("--");
            args.Add(path);
            var diff = await GitAsync(root, [.. options, .. args], cancellationToken);
            if (diff.Code != 0) return Failed(display, false, "git-diff-failed");
            return Parse(display, diff.Output, maximumLines);
        }
        catch (System.ComponentModel.Win32Exception) { return Failed(relativePath, false, "git-unavailable"); }
    }

    private static FileDiff Failed(string path, bool truncated, string error) =>
        new(path, null, null, truncated, [], error);

    internal static FileDiff Parse(string path, string output, int maximumLines)
    {
        var lines = output.Replace("\r\n", "\n").Split('\n');
        var hunks = new List<DiffHunk>();
        var body = new List<DiffLine>();
        var header = "";
        var oldStart = 0; var oldLines = 0; var newStart = 0; var newLines = 0;
        var active = false;
        var truncated = false;
        var emitted = 0;
        string? oldMode = null, newMode = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("old mode ", StringComparison.Ordinal)) oldMode = line[9..].Trim();
            if (line.StartsWith("new mode ", StringComparison.Ordinal)) newMode = line[9..].Trim();
            if (line.StartsWith("deleted file mode ", StringComparison.Ordinal)) oldMode = line[18..].Trim();
            if (line.StartsWith("new file mode ", StringComparison.Ordinal)) newMode = line[14..].Trim();
            if (line.StartsWith("Binary files ", StringComparison.Ordinal))
                return new(path, null, true, false, [], null) { OldMode = oldMode, NewMode = newMode };
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal) ||
                line.StartsWith("old mode ", StringComparison.Ordinal) || line.StartsWith("new mode ", StringComparison.Ordinal) ||
                line.StartsWith("similarity ", StringComparison.Ordinal) || line.StartsWith("rename ", StringComparison.Ordinal) ||
                line.StartsWith("deleted file", StringComparison.Ordinal) || line.StartsWith("new file", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }
            if (!active && (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))) continue;
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                Flush();
                var parsed = HunkHeader(line);
                header = line;
                oldStart = parsed.OldStart; oldLines = parsed.OldLines;
                newStart = parsed.NewStart; newLines = parsed.NewLines;
                active = true;
                continue;
            }
            if (!active || line.Length == 0) continue;
            if (emitted >= maximumLines) { truncated = true; break; }
            var kind = line[0] is '+' or '-' or ' ' or '\\' ? line[0] : ' ';
            body.Add(new DiffLine(kind, line[1..]));
            emitted++;
        }
        Flush();
        return new(path, null, hunks.Count == 0 ? (bool?)null : false, truncated, hunks, null) { OldMode = oldMode, NewMode = newMode };

        void Flush()
        {
            if (body.Count == 0 && header.Length == 0) return;
            hunks.Add(new DiffHunk(header, oldStart, oldLines, newStart, newLines, body.ToArray()));
            body.Clear();
            header = "";
            active = false;
        }
    }

    private static (int OldStart, int OldLines, int NewStart, int NewLines) HunkHeader(string line)
    {
        // @@ -a,b +c,d @@ optional section heading
        var end = line.IndexOf("@@", 2, StringComparison.Ordinal);
        var body = (end < 0 ? line[2..] : line[2..end]).Trim();
        var parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        static (int Start, int Count) Range(string value)
        {
            var text = value.StartsWith('-') || value.StartsWith('+') ? value[1..] : value;
            var comma = text.IndexOf(',');
            var start = int.TryParse(comma < 0 ? text : text[..comma], out var parsedStart) ? parsedStart : 0;
            var count = comma < 0 ? 1 : int.TryParse(text[(comma + 1)..], out var parsedCount) ? parsedCount : 0;
            return (start, count);
        }
        (int Start, int Count) old = parts.Length > 0 ? Range(parts[0]) : (0, 0);
        (int Start, int Count) updated = parts.Length > 1 ? Range(parts[1]) : (0, 0);
        return (old.Start, old.Count, updated.Start, updated.Count);
    }

    private static string? Resolve(string project, string relativePath, out string display)
    {
        display = relativePath.Replace('\\', '/');
        try
        {
            var full = Path.GetFullPath(Path.Combine(project, relativePath));
            // A diff is only produced for a path inside the requested project; ".." is refused.
            if (!AppDataLayout.IsUnderDirectory(full, project)) return null;
            display = Path.GetRelativePath(project, full).Replace('\\', '/');
            return full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool HasReparsePoint(string file, string root)
    {
        try
        {
            for (var current = file; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
                if (string.Equals(Path.GetFullPath(current), root, StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        return false;
    }

    private static async Task<(int Code, string Output)> GitAsync(string directory, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "--no-optional-locks", "-C", directory, "-c", "core.fsmonitor=false" }.Concat(args)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start git.");
        using var stdoutReader = process.StandardOutput;
        using var stderrReader = process.StandardError;
        var output = stdoutReader.ReadToEndAsync(cancellationToken);
        var error = stderrReader.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); throw; }
        await error;
        return (process.ExitCode, await output);
    }
}
