using System.Collections.Concurrent;
using System.Net;
using Fufucode.Core.Reading;

namespace Fufucode.Fui;

// Bounded asynchronous HTTP(S) image fetcher & cache for terminal display rendering.
// Never blocks the UI loop; triggers a controller redraw callback once a remote image arrives.
internal static class RemoteImageCache
{
    private const int MaxEntries = 64;
    private const int MaxDownloadBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    private sealed class Entry
    {
        public volatile bool Loading;
        public ResolvedImage? Image;
        public long TouchedTick;
    }

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.Ordinal);
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        return new HttpClient(handler) { Timeout = Timeout };
    }

    internal static bool IsLoading(string url) =>
        Cache.TryGetValue(NormalizeUrl(url), out var entry) && entry.Loading;

    internal static ResolvedImage? TryGetOrFetch(string url, Action? onUpdated = null)
    {
        var normalized = NormalizeUrl(url);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        if (Cache.TryGetValue(normalized, out var existing))
        {
            existing.TouchedTick = Environment.TickCount64;
            return existing.Image;
        }

        PruneIfNeeded();
        var created = new Entry { Loading = true, TouchedTick = Environment.TickCount64 };
        if (!Cache.TryAdd(normalized, created))
            return Cache.TryGetValue(normalized, out var raced) ? raced.Image : null;

        _ = Task.Run(async () =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.TryAddWithoutValidation("User-Agent", "Fufucode-FUI/1.0");
                request.Headers.TryAddWithoutValidation("Accept", "image/*,*/*;q=0.8");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return;
                if (response.Content.Headers.ContentLength is > MaxDownloadBytes) return;

                var contentType = response.Content.Headers.ContentType?.MediaType;
                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxDownloadBytes) return;
                    buffer.Write(chunk, 0, read);
                }
                var bytes = buffer.ToArray();
                if (bytes.Length == 0) return;

                var mime = ResolveMime(contentType, uri.AbsolutePath, bytes);
                if (mime == "image/svg+xml")
                {
                    if (ImageDecoder.UnpackAndAuditSvg(bytes) is not null)
                        created.Image = new(DisplayLabel(uri), mime, bytes);
                }
                else if (ImageDecoder.TryDecode(bytes, mime, ImageRaster.MaxDisplayWidth, ImageRaster.MaxDisplayHeight) is { } decoded)
                {
                    created.Image = new(DisplayLabel(uri), mime ?? "image/png", bytes, decoded);
                }
            }
            catch
            {
                // Leave created.Image = null so failed URLs stay cached and fall back cleanly.
            }
            finally
            {
                created.Loading = false;
                created.TouchedTick = Environment.TickCount64;
                onUpdated?.Invoke();
            }
        });

        return null;
    }

    internal static void SeedForTesting(string url, ResolvedImage? image)
    {
        var normalized = NormalizeUrl(url);
        Cache[normalized] = new Entry { Loading = false, Image = image, TouchedTick = Environment.TickCount64 };
    }

    internal static void ClearForTesting() => Cache.Clear();

    private static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim();
        return trimmed.StartsWith("//", StringComparison.Ordinal) ? "https:" + trimmed : trimmed;
    }

    private static string? ResolveMime(string? contentType, string path, byte[] bytes)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return contentType.ToLowerInvariant();
        if (ImageFormats.MimeForPath(path) is { } byExt) return byExt;
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F') return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') return "image/webp";
        if (bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M') return "image/bmp";
        return null;
    }

    private static string DisplayLabel(Uri uri)
    {
        var name = Path.GetFileName(uri.AbsolutePath);
        return string.IsNullOrWhiteSpace(name) ? uri.Host : name;
    }

    private static void PruneIfNeeded()
    {
        if (Cache.Count < MaxEntries) return;
        foreach (var pair in Cache.OrderBy(kv => kv.Value.TouchedTick).Take(MaxEntries / 4).ToArray())
            Cache.TryRemove(pair.Key, out _);
    }
}
