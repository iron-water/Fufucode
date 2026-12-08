using System.Collections.Generic;
using System.Text.Json;
using Fufucode.Core;

namespace Fufucode.App.Integration;

/// <summary>Pi 会话启用的用户扩展列表，按项目存进 desktop.db（键 app.enabled-extensions:&lt;projectId&gt;）。</summary>
internal static class ExtensionPreferences
{
    internal static string EnabledKey(string projectId) => $"app.enabled-extensions:{projectId}";

    public static IReadOnlyList<string> LoadEnabled(DesktopMetadataStore metadata, string projectId) =>
        LoadList(metadata.GetPreference(EnabledKey(projectId)));

    public static void SaveEnabled(DesktopMetadataStore metadata, string projectId,
        IReadOnlyList<string> paths) =>
        metadata.SetPreference(EnabledKey(projectId), JsonSerializer.Serialize(paths));

    private static IReadOnlyList<string> LoadList(string? raw)
    {
        if (raw is null)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(raw) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
