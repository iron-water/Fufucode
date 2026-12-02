using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;

namespace Fufucode.Core.Plugins;

/// <summary>
/// 插件清单模型：解析并校验 manifest.json。
/// 要求存在非空 id 与 version，且至少声明无头入口（entryAssembly）或宿主视图适配器（adapters）之一；
/// 所有程序集文件名均通过 <see cref="PluginPathGuard.Segment"/> 校验。
/// </summary>
public sealed record PluginManifest
{
    private static readonly IReadOnlyDictionary<string, string> EmptyAdapters =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public PluginManifest(
        string id,
        string version,
        string? entryAssembly = null,
        string? packageType = null,
        IReadOnlyDictionary<string, string>? adapters = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidDataException("插件清单缺少有效的 id。");
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException("插件清单缺少有效的 version。");

        var normalizedEntry = string.IsNullOrWhiteSpace(entryAssembly) ? null : PluginPathGuard.Segment(entryAssembly.Trim());
        var normalizedType = string.IsNullOrWhiteSpace(packageType) ? null : packageType.Trim();

        IReadOnlyDictionary<string, string> normalizedAdapters;
        if (adapters is null || adapters.Count == 0)
        {
            normalizedAdapters = EmptyAdapters;
        }
        else
        {
            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in adapters)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new InvalidDataException("插件清单 adapters 包含空适配器键名。");
                if (string.IsNullOrWhiteSpace(value))
                    throw new InvalidDataException($"插件清单 adapters['{key}'] 缺少程序集文件名。");
                copy[key.Trim()] = PluginPathGuard.Segment(value.Trim());
            }
            normalizedAdapters = new ReadOnlyDictionary<string, string>(copy);
        }

        if (normalizedEntry is null && normalizedAdapters.Count == 0)
            throw new InvalidDataException("插件清单必须至少声明 entryAssembly 或 adapters。");

        Id = id.Trim();
        Version = version.Trim();
        EntryAssembly = normalizedEntry;
        PackageType = normalizedType;
        Adapters = normalizedAdapters;
    }

    public string Id { get; }
    public string Version { get; }
    public string? EntryAssembly { get; }
    public string? PackageType { get; }
    public IReadOnlyDictionary<string, string> Adapters { get; }

    public bool HasHeadlessEntry => !string.IsNullOrWhiteSpace(EntryAssembly);

    public bool IsAdapterOnly => !HasHeadlessEntry && Adapters.Count > 0;

    public bool TryGetAdapter(string adapterKey, out string dllName)
    {
        if (string.IsNullOrWhiteSpace(adapterKey))
        {
            dllName = string.Empty;
            return false;
        }
        if (Adapters.TryGetValue(adapterKey.Trim(), out var found))
        {
            dllName = found;
            return true;
        }
        dllName = string.Empty;
        return false;
    }

    public static PluginManifest Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("插件清单 JSON 格式无效。", error);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("插件清单根节点必须是 JSON 对象。");

            string? id = null;
            string? version = null;
            string? entryAssembly = null;
            string? packageType = null;
            Dictionary<string, string>? adapters = null;

            foreach (var prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                {
                    id = ReadRequiredString(prop.Value, "id");
                }
                else if (string.Equals(prop.Name, "version", StringComparison.OrdinalIgnoreCase))
                {
                    version = ReadRequiredString(prop.Value, "version");
                }
                else if (string.Equals(prop.Name, "entryAssembly", StringComparison.OrdinalIgnoreCase))
                {
                    entryAssembly = ReadOptionalString(prop.Value, "entryAssembly");
                }
                else if (string.Equals(prop.Name, "packageType", StringComparison.OrdinalIgnoreCase))
                {
                    packageType = ReadOptionalString(prop.Value, "packageType");
                }
                else if (string.Equals(prop.Name, "adapters", StringComparison.OrdinalIgnoreCase))
                {
                    adapters = ReadAdapters(prop.Value);
                }
            }

            return new PluginManifest(
                id ?? string.Empty,
                version ?? string.Empty,
                entryAssembly,
                packageType,
                adapters);
        }
    }

    public static PluginManifest Load(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        return Parse(File.ReadAllText(manifestPath));
    }

    private static string ReadRequiredString(JsonElement element, string fieldName)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"插件清单字段 '{fieldName}' 必须是字符串。");
        return element.GetString() ?? string.Empty;
    }

    private static string? ReadOptionalString(JsonElement element, string fieldName)
    {
        if (element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"插件清单字段 '{fieldName}' 必须是字符串或 null。");
        return element.GetString();
    }

    private static Dictionary<string, string>? ReadAdapters(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("插件清单字段 'adapters' 必须是 JSON 对象。");

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in element.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"插件清单 adapters['{entry.Name}'] 必须是字符串。");
            dict[entry.Name] = entry.Value.GetString() ?? string.Empty;
        }
        return dict;
    }
}
