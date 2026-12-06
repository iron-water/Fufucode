using System.Diagnostics;
using System.Text;

namespace Fufucode.Core.Automation;

public enum ManagedWorkspaceStatus
{
    Ready, CandidateReady, Integrated, Cancelled, Failed, Removed
}

public sealed record ManagedWorkspaceManifest(
    string RepositoryPath, string BaseHead, string WorktreePath, string? Branch,
    string PatchPath, string[] ChangedFiles, string PatchHash, long PatchSize,
    ManagedWorkspaceStatus Status, string? Error = null, string? CandidateCommit = null, string? CandidateRef = null);

internal static class ManagedDevelopmentWorkspace
{
    internal sealed record GitResult(int Code, byte[] Bytes)
    { public string Text => Encoding.UTF8.GetString(Bytes); }

    internal static async Task<GitResult> Git(string cwd, string[] arguments, CancellationToken token,
        string? index = null, bool allowFailure = false, byte[]? input = null)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        if (index is not null) info.Environment["GIT_INDEX_FILE"] = index;
        info.ArgumentList.Add("--no-optional-locks");
        info.ArgumentList.Add("-c"); info.ArgumentList.Add("core.longpaths=true");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start Git.");
        using var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output);
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (input is not null)
            {
                await process.StandardInput.BaseStream.WriteAsync(input, token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(token);
            await read;
            var stderr = await error;
            if (process.ExitCode != 0 && !allowFailure) throw new IOException($"Git {arguments[0]} failed ({process.ExitCode}): {stderr.Trim()}");
            return new(process.ExitCode, output.ToArray());
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(read, error);
            throw;
        }
    }
}
