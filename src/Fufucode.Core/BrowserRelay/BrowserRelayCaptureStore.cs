using System.Text;

namespace Fufucode.Core.BrowserRelay;

/// <summary>
/// App / FUI / CLI 共享的浏览器采集落盘与文本格式化辅助类。
/// </summary>
public static class BrowserRelayCaptureStore
{
    public const int MaxImageBytes = 10 * 1024 * 1024;

    public static string CapturesDirectory(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Path.Combine(layout.Root, "browser-captures");
    }

    public static (string FormattedText, IReadOnlyList<string> SavedImagePaths) SaveAndFormat(
        AppDataLayout layout,
        BrowserRelayCollectRequest request)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(request);

        var savedImages = new List<string>();
        if (request.Images is { Count: > 0 })
        {
            var dir = CapturesDirectory(layout);
            Directory.CreateDirectory(dir);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            for (var i = 0; i < request.Images.Count; i++)
            {
                var img = request.Images[i];
                if (string.IsNullOrWhiteSpace(img.Data)) continue;
                var raw = img.Data;
                var comma = raw.IndexOf(',');
                if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
                    raw = raw[(comma + 1)..];
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(raw);
                }
                catch
                {
                    continue;
                }
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes) continue;
                var ext = img.MimeType.ToLowerInvariant() switch
                {
                    "image/jpeg" or "image/jpg" => ".jpg",
                    "image/webp" => ".webp",
                    "image/gif" => ".gif",
                    _ => ".png"
                };
                var file = Path.Combine(dir, $"capture-{stamp}-{Guid.NewGuid().ToString("N")[..6]}-{i + 1}{ext}");
                File.WriteAllBytes(file, bytes);
                savedImages.Add(file);
            }
        }

        var sb = new StringBuilder();
        var kindLabel = string.IsNullOrWhiteSpace(request.Kind) ? "网页引用" : request.Kind;
        sb.AppendLine($"【来自设备浏览器扩展 · {kindLabel}】");
        if (!string.IsNullOrWhiteSpace(request.Title)) sb.AppendLine("标题：" + request.Title);
        if (!string.IsNullOrWhiteSpace(request.Url)) sb.AppendLine("地址：" + request.Url);
        if (!string.IsNullOrWhiteSpace(request.Selector)) sb.AppendLine("选择器：" + request.Selector);
        if (savedImages.Count > 0)
        {
            foreach (var p in savedImages)
                sb.AppendLine("截图：" + p);
        }
        if (!string.IsNullOrWhiteSpace(request.Content))
            sb.AppendLine().Append(request.Content.TrimEnd());

        return (sb.ToString().TrimEnd(), savedImages);
    }
}
