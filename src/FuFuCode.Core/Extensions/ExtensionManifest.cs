using System.Collections.ObjectModel;
using System.Text.Json;

namespace FuFuCode.Core.Extensions;

/// <summary>端标识：扩展的端部件按它挂载，市场按它决定是否列出。</summary>
public static class ExtensionFaces
{
    public const string App = "app";
    public const string Fui = "fui";
    public const string Cli = "cli";
}

/// <summary>
/// manifest.json（sdk 2）是扩展的唯一真源：名称、分类、权限、默认启用、部件、依赖与提示片段都只在这里声明。
/// <c>fumo</c> 是全端生效的无头部件，<c>faces</c> 按端给出端部件，<c>bin</c> 是不被任何端加载、按需启动的独立宿主程序；三者至少一个。
/// </summary>
public sealed record ExtensionManifest
{
    public const int Sdk = 2;
    private static readonly IReadOnlyDictionary<string, string> NoFaces =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string Category { get; init; } = ExtensionCategories.Tool;
    public string Author { get; init; } = "";
    public IReadOnlyList<string> Permissions { get; init; } = [];
    public bool EnabledByDefault { get; init; }
    /// <summary>无头部件程序集（全端加载）。</summary>
    public string? Fumo { get; init; }
    /// <summary>端部件：端标识 → 程序集文件名。</summary>
    public IReadOnlyDictionary<string, string> Faces { get; init; } = NoFaces;
    /// <summary>独立宿主可执行文件名（不含扩展名时按平台补 .exe）；不被任何端加载，由调用方按需启动。</summary>
    public string? Bin { get; init; }
    /// <summary><c>bin</c> 承担的 CLI 子命令（如 <c>ui</c>）：CLI 按命令找提供者，不认识具体扩展。</summary>
    public string? Command { get; init; }
    /// <summary>必须先启用的其他扩展 id。</summary>
    public IReadOnlyList<string> Requires { get; init; } = [];
    /// <summary>启用时追加到会话 System 尾部的片段。</summary>
    public string? Prompt { get; init; }

    /// <summary>该扩展在某一端是否有内容：有无头部件或有该端的部件。</summary>
    public bool IsOfferedOn(string? face) => Fumo is not null || face is not null && Faces.ContainsKey(face);

    public string? FaceAssembly(string? face) => face is not null && Faces.TryGetValue(face, out var dll) ? dll : null;

    public static ExtensionManifest Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Parse(File.ReadAllText(path));
    }

    public static ExtensionManifest Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException error) { throw new InvalidDataException("扩展清单不是有效的 JSON。", error); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("扩展清单根节点必须是对象。");
            var sdk = root.TryGetProperty("sdk", out var sdkValue) && sdkValue.ValueKind == JsonValueKind.Number ? sdkValue.GetInt32() : 0;
            if (sdk != Sdk) throw new InvalidDataException($"扩展清单 sdk 必须为 {Sdk}。");
            var id = Required(root, "id");
            ExtensionPathGuard.Segment(id);
            var fumo = Optional(root, "fumo");
            var faces = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("faces", out var facesValue) && facesValue.ValueKind != JsonValueKind.Null)
            {
                if (facesValue.ValueKind != JsonValueKind.Object) throw new InvalidDataException("扩展清单 faces 必须是对象。");
                foreach (var face in facesValue.EnumerateObject())
                {
                    if (face.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(face.Value.GetString()))
                        throw new InvalidDataException($"扩展清单 faces.{face.Name} 必须是程序集文件名。");
                    faces[face.Name.Trim()] = ExtensionPathGuard.Segment(face.Value.GetString()!.Trim());
                }
            }
            if (fumo is not null) ExtensionPathGuard.Segment(fumo);
            var bin = Optional(root, "bin");
            if (bin is not null) ExtensionPathGuard.Segment(bin);
            var command = Optional(root, "command");
            if (command is not null && bin is null) throw new InvalidDataException("扩展清单的 command 需要同时声明 bin。");
            if (fumo is null && faces.Count == 0 && bin is null)
                throw new InvalidDataException("扩展清单至少要声明 fumo、faces 或 bin 之一。");
            return new ExtensionManifest
            {
                Id = id,
                Version = Required(root, "version"),
                Name = Required(root, "name"),
                Description = Optional(root, "description") ?? "",
                Category = Optional(root, "category") ?? ExtensionCategories.Tool,
                Author = Optional(root, "author") ?? "",
                Permissions = Strings(root, "permissions"),
                EnabledByDefault = root.TryGetProperty("enabledByDefault", out var enabled) && enabled.ValueKind == JsonValueKind.True,
                Fumo = fumo,
                Faces = new ReadOnlyDictionary<string, string>(faces),
                Bin = bin,
                Command = command,
                Requires = Strings(root, "requires"),
                Prompt = Optional(root, "prompt"),
            };
        }
    }

    private static string Required(JsonElement root, string name) =>
        Optional(root, name) ?? throw new InvalidDataException($"扩展清单缺少字段 {name}。");

    private static string? Optional(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"扩展清单字段 {name} 必须是字符串。");
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static IReadOnlyList<string> Strings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return [];
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"扩展清单字段 {name} 必须是字符串数组。");
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!.Trim()
            : throw new InvalidDataException($"扩展清单字段 {name} 只能包含非空字符串。")).ToArray();
    }
}

/// <summary>市场分组；清单里的 category 取这些值之一，未知值按工具扩展显示。</summary>
public static class ExtensionCategories
{
    public const string Backend = "backend";
    public const string Agent = "agent";
    public const string Service = "service";
    public const string Automation = "automation";

    public const string Workspace = "workspace";
    public const string Tool = "tool";
}
