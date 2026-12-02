using System;
using System.IO;

namespace Fufucode.Core.Plugins;

/// <summary>
/// 统一插件分发载荷探测器：依次搜索随宿主同级发布的 <c>ext/&lt;id&gt;</c>、
/// 兼容旧分布目录 <c>plugins-dist/&lt;id&gt;</c> 与 <c>plugins/&lt;id&gt;</c>、
/// 开发期构建输出 <c>out/ext/&lt;id&gt;</c> / <c>out/plugins-dist/&lt;id&gt;</c>，以及用户分发缓存。
/// </summary>
public static class PluginPayloadLocator
{
    public static string? FindPayload(string id, string dataRoot) =>
        FindPayload(id, dataRoot, AppContext.BaseDirectory);

    internal static string? FindPayload(string id, string dataRoot, string baseDirectory)
    {
        var safeId = PluginPathGuard.Segment(id);
        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));

        // (1) AppContext.BaseDirectory/ext/<id>
        var directExt = Path.Combine(normalizedBase, "ext", safeId);
        if (HasManifest(directExt)) return directExt;

        // (2) walking up 1..4 ancestor directories looking for sibling ext/<id>
        // (covers <InstallRoot>/app, <InstallRoot>/cli, <InstallRoot>/fui/versions/<ver>)
        var current = normalizedBase;
        for (var depth = 1; depth <= 4; depth++)
        {
            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
            var siblingExt = Path.Combine(current, "ext", safeId);
            if (HasManifest(siblingExt)) return siblingExt;
        }

        // (3) AppContext.BaseDirectory/plugins-dist/<id> and AppContext.BaseDirectory/plugins/<id>
        var pluginsDist = Path.Combine(normalizedBase, "plugins-dist", safeId);
        if (HasManifest(pluginsDist)) return pluginsDist;
        var pluginsDir = Path.Combine(normalizedBase, "plugins", safeId);
        if (HasManifest(pluginsDir)) return pluginsDir;

        // (4) walking ancestors for out/ext/<id> and out/plugins-dist/<id>
        current = normalizedBase;
        var directOutExt = Path.Combine(current, "out", "ext", safeId);
        if (HasManifest(directOutExt)) return directOutExt;
        var directOutDist = Path.Combine(current, "out", "plugins-dist", safeId);
        if (HasManifest(directOutDist)) return directOutDist;

        for (var depth = 1; depth <= 8; depth++)
        {
            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
            var outExt = Path.Combine(current, "out", "ext", safeId);
            if (HasManifest(outExt)) return outExt;
            var outDist = Path.Combine(current, "out", "plugins-dist", safeId);
            if (HasManifest(outDist)) return outDist;
        }

        // (5) dataRoot/distribution/<id>
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var distribution = Path.Combine(Path.GetFullPath(dataRoot), "distribution", safeId);
            if (HasManifest(distribution)) return distribution;
        }

        return null;
    }

    private static bool HasManifest(string directory) =>
        File.Exists(Path.Combine(directory, "manifest.json"));
}
