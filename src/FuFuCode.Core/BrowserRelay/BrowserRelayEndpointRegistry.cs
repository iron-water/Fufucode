using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.BrowserRelay;

/// <summary>
/// 参照 OMP endpoints 设计的多宿主自发现注册表：
/// 每个运行中的 App / FUI / CLI 宿主在 &lt;dataRoot&gt;/browser-relay/endpoints/&lt;pid&gt;-&lt;port&gt;.json 登记自己，
/// 浏览器扩展通过 Chrome Native Messaging 免 PIN 直接列举全部活跃宿主与项目会话并精准投递。
/// </summary>
public static class BrowserRelayEndpointRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string EndpointsDirectory(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Path.Combine(layout.Root, "browser-relay", "endpoints");
    }

    public static string EndpointFilePath(AppDataLayout layout, int pid, int port) =>
        Path.Combine(EndpointsDirectory(layout), $"{pid}-{port}.json");

    public static string Register(AppDataLayout layout, BrowserRelayEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(endpoint);
        var dir = EndpointsDirectory(layout);
        Directory.CreateDirectory(dir);
        var path = EndpointFilePath(layout, endpoint.Pid, endpoint.Port);
        var tmp = Path.Combine(dir, $".ep.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(endpoint, JsonOptions), Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    public static void Unregister(string? endpointFilePath)
    {
        if (string.IsNullOrWhiteSpace(endpointFilePath)) return;
        try { if (File.Exists(endpointFilePath)) File.Delete(endpointFilePath); }
        catch { }
    }

    public static IReadOnlyList<BrowserRelayEndpoint> ListAliveEndpoints(AppDataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var dir = EndpointsDirectory(layout);
        if (!Directory.Exists(dir)) return [];

        var alive = new List<BrowserRelayEndpoint>();
        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var ep = JsonSerializer.Deserialize<BrowserRelayEndpoint>(json);
                if (ep is null || ep.Port <= 0 || !IsProcessAlive(ep.Pid))
                {
                    try { File.Delete(file); } catch { }
                    continue;
                }
                alive.Add(ep);
            }
            catch
            {
                try { File.Delete(file); } catch { }
            }
        }
        return alive.OrderByDescending(e => e.StartedAtUtc).ToArray();
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
