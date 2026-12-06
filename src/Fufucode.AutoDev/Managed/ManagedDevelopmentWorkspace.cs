using System.Diagnostics;
using System.Security.Cryptography;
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

internal static class ManagedFileGuard
{
    internal static bool SamePath(string a, string b) => string.Equals(
        Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
        Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool IsWithin(string child, string parent)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(child));
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static void RejectLinks(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            if ((current.Exists || File.Exists(current.FullName)) && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Symbolic links/reparse points are not supported: " + path);
    }

    internal static string FileHash(string path, bool checkLinks = false)
    {
        if (checkLinks) RejectLinks(path);
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static bool FileMatches(string path, string expectedHash, long expectedSize)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            return stream.Length == expectedSize &&
                Convert.ToHexString(SHA256.HashData(stream)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal static class ManagedDevelopmentWorkspace
{
    internal sealed record GitResult(int Code, byte[] Bytes)
    { public string Text => Encoding.UTF8.GetString(Bytes); }

    internal static string ReadHead(string repository)
    {
        var result = Git(repository, ["rev-parse", "HEAD"], CancellationToken.None, allowFailure: true).GetAwaiter().GetResult();
        if (result.Code != 0) throw new InvalidOperationException("Cannot read target HEAD.");
        return result.Text.Trim();
    }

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
