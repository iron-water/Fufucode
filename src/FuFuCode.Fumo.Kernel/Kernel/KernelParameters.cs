using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

public sealed record KernelParameters(double CompactionThreshold = .85, int PhysicalHistoryChars = 2_000_000,
    int RecentMessages = 8, int ToolHeadChars = 48 * 1024, int ToolTailChars = 16 * 1024,
    int? ProjectDocMaxChars = null, int? RulesMaxChars = null)
{
    public static KernelParameters Load(string root)
    {
        var path = Path.Combine(root, ".fumo", "kernel.json");
        if (!File.Exists(path)) return new();
        var value = JsonSerializer.Deserialize<KernelParameters>(File.ReadAllBytes(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
        return value is { CompactionThreshold: > 0 and <= 1, PhysicalHistoryChars: > 0, RecentMessages: > 0,
            ToolHeadChars: > 0 and <= 1_000_000, ToolTailChars: > 0 and <= 1_000_000,
            ProjectDocMaxChars: null or (> 0 and <= 1_000_000),
            RulesMaxChars: null or (> 0 and <= 1_000_000) } ? value : throw new InvalidDataException($"无效的内核参数：{path}");
    }
}
