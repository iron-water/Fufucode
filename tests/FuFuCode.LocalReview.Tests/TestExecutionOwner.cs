using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions.Automation;
using FuFuCode.App.Abstractions.Automation.Harnesses;

namespace FuFuCode.LocalReview.Tests;

internal sealed class TestExecutionOwner(Func<string, HarnessRuntime> runtimeResolver) : IExecutionOwner
{
    private long _sequence;

    public string OwnerId => "local-review.test-owner";
    public bool SupportsHarness(string harness) => !string.IsNullOrWhiteSpace(harness);

    public async Task<ExecutionOutcome> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = request.EvidenceDirectory ?? request.OwnerDataRoot;
        var scratchRoot = Path.Combine(root, "scratch");
        var evidenceRoot = Path.Combine(root, "evidence");
        var runId = $"host-{Interlocked.Increment(ref _sequence):D6}-{Guid.NewGuid():N}";
        var threadId = "host-thread-" + runId;
        var taskId = "host-task-" + runId;
        Directory.CreateDirectory(scratchRoot);
        Directory.CreateDirectory(evidenceRoot);
        var worktree = Directory.CreateDirectory(Path.Combine(scratchRoot, runId)).FullName;
        var evidenceDir = Directory.CreateDirectory(Path.Combine(evidenceRoot, runId)).FullName;
        await File.WriteAllTextAsync(Path.Combine(evidenceDir, "dispatch.json"),
            JsonSerializer.Serialize(new { runId, request.ProjectId, request.Harness, request.Model }),
            new UTF8Encoding(false), CancellationToken.None);

        var runtime = request.Runtime ?? runtimeResolver(request.Harness);
        var psi = new ProcessStartInfo(runtime.Executable)
        {
            WorkingDirectory = worktree,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in runtime.PrefixArguments) psi.ArgumentList.Add(arg);
        if (runtime.Environment is not null)
            foreach (var (key, value) in runtime.Environment)
                psi.Environment[key] = value;

        using var process = Process.Start(psi) ?? throw new IOException("Failed to start review fixture process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardInput.WriteAsync(request.Prompt.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            return new ExecutionOutcome(runId, threadId, taskId, ExecutionStatus.Unknown, null,
                "cancelled during execution", worktree, RetainedWorktree: true);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        await File.WriteAllTextAsync(Path.Combine(evidenceDir, "stdout.log"), stdout, new UTF8Encoding(false), CancellationToken.None);
        if (!string.IsNullOrEmpty(stderr))
            await File.WriteAllTextAsync(Path.Combine(evidenceDir, "stderr.log"), stderr, new UTF8Encoding(false), CancellationToken.None);

        string? output = null;
        var sawTerminal = false;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "item.completed" && doc.RootElement.TryGetProperty("item", out var item) &&
                    item.TryGetProperty("type", out var itemType) && itemType.GetString() == "agent_message" &&
                    item.TryGetProperty("text", out var text))
                {
                    output = text.GetString();
                }
                else if (type == "turn.completed")
                {
                    sawTerminal = true;
                }
            }
            catch (JsonException) { }
        }

        if (process.ExitCode != 0 || !sawTerminal)
        {
            return new ExecutionOutcome(runId, threadId, taskId, ExecutionStatus.Unknown, output,
                string.IsNullOrWhiteSpace(stderr) ? "missing terminal event" : stderr.Trim(),
                worktree, RetainedWorktree: true);
        }

        try { if (Directory.Exists(worktree)) Directory.Delete(worktree, recursive: true); } catch { }
        return new ExecutionOutcome(runId, threadId, taskId, ExecutionStatus.Completed, output, null, null, RetainedWorktree: false);
    }
}
