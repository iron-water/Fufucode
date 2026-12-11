using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Fui;

/// <summary>
/// Content-addressed local cache for large folded paste blocks (<c>&lt;dataRoot&gt;/fui/paste-cache/</c>),
/// inspired by Claude Code's <c>paste-cache</c> and OMP's blob store. Draft history entries record compact
/// <c>hash:&lt;sha256&gt;</c> references instead of duplicating megabytes of pasted logs into SQLite.
/// </summary>
internal sealed class PasteCacheStore
{
    internal const int DiskThresholdChars = 512;
    private const long MaxCacheBytes = 16 * 1024 * 1024;
    private const int MaxMemoryEntries = 32;

    private readonly string? _cacheDirectory;
    private readonly ConcurrentDictionary<string, string> _memory = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _trimGate = new();
    private int _writeCounter;

    internal PasteCacheStore(string? dataRoot)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            try
            {
                _cacheDirectory = Path.Combine(dataRoot, "fui", "paste-cache");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                _cacheDirectory = null;
            }
        }
    }

    internal static string ComputeHash(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    internal string Store(string content)
    {
        var hash = ComputeHash(content);
        RememberInMemory(hash, content);
        if (_cacheDirectory is null || content.Length < DiskThresholdChars)
            return hash;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var target = EntryPath(hash);
            if (!File.Exists(target))
            {
                var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                File.Move(tmp, target, overwrite: true);
            }
            else
            {
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            }
            if (Interlocked.Increment(ref _writeCounter) % 16 == 0)
                TrimDiskBudget();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Memory cache already holds this entry; disk failure must never block drafting.
        }
        return hash;
    }

    internal bool TryGet(string hash, out string content)
    {
        content = "";
        if (!IsValidHash(hash)) return false;
        if (_memory.TryGetValue(hash, out var cached))
        {
            content = cached;
            return true;
        }
        if (_cacheDirectory is null) return false;
        try
        {
            var path = EntryPath(hash);
            if (!File.Exists(path)) return false;
            var text = File.ReadAllText(path, Encoding.UTF8);
            RememberInMemory(hash, text);
            content = text;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string EntryPath(string hash) => Path.Combine(_cacheDirectory!, hash[..24] + ".txt");

    private void RememberInMemory(string hash, string content)
    {
        if (content.Length > 2 * 1024 * 1024) return;
        if (_memory.Count >= MaxMemoryEntries) _memory.Clear();
        _memory[hash] = content;
    }

    private void TrimDiskBudget()
    {
        if (_cacheDirectory is null || !Directory.Exists(_cacheDirectory)) return;
        lock (_trimGate)
        {
            try
            {
                var files = new DirectoryInfo(_cacheDirectory)
                    .EnumerateFiles("*.txt")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();
                long total = 0;
                foreach (var file in files)
                {
                    total += file.Length;
                    if (total <= MaxCacheBytes) continue;
                    try { file.Delete(); } catch { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsValidHash(string hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length < 24 || hash.Length > 64) return false;
        foreach (var ch in hash)
            if (!char.IsAsciiHexDigit(ch)) return false;
        return true;
    }
}
