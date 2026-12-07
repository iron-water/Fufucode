using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fufucode.Core.Security;

/// <summary>
/// 跨端共享的「始终允许」放行表存储（<c>&lt;dataRoot&gt;/approval-rules.json</c>）。
/// 按「项目路径 + 工具名」记录用户已批准的普通工具放行规则；绝不覆盖需要安全中心确认的请求。
/// </summary>
public static partial class ApprovalRuleStore
{
    public sealed record Rule(string Project, string Tool);

    public sealed record Document(int Version = 1, IReadOnlyList<Rule>? Rules = null);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(Document))]
    private sealed partial class Context : JsonSerializerContext;

    private static readonly object Gate = new();

    public static string FilePathFor(string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), "approval-rules.json");

    public static string NormalizeProject(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return "";
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath)).ToLowerInvariant(); }
        catch (Exception) { return projectPath.Trim().ToLowerInvariant(); }
    }

    public static IReadOnlyList<Rule> List(string dataRoot)
    {
        var path = FilePathFor(dataRoot);
        lock (Gate)
            return ReadUnlocked(path)
                .OrderBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Tool, StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    public static bool Add(string dataRoot, string projectPath, string tool)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(tool)) return false;
        var path = FilePathFor(dataRoot);
        var normalized = new Rule(NormalizeProject(projectPath), tool.Trim().ToLowerInvariant());
        lock (Gate)
        {
            var current = ReadUnlocked(path);
            if (current.Any(r => EqualsRule(r, normalized))) return true;
            current.Add(normalized);
            return TryWriteUnlocked(path, current);
        }
    }

    public static bool Remove(string dataRoot, string projectPath, string tool)
    {
        var path = FilePathFor(dataRoot);
        var target = new Rule(NormalizeProject(projectPath), tool.Trim().ToLowerInvariant());
        lock (Gate)
        {
            var current = ReadUnlocked(path);
            var removed = current.RemoveAll(r => EqualsRule(r, target));
            if (removed == 0) return true;
            return current.Count == 0 ? TryDeleteUnlocked(path) : TryWriteUnlocked(path, current);
        }
    }

    public static bool Clear(string dataRoot)
    {
        var path = FilePathFor(dataRoot);
        lock (Gate) return TryDeleteUnlocked(path);
    }

    private static bool EqualsRule(Rule a, Rule b) =>
        string.Equals(a.Project, b.Project, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Tool, b.Tool, StringComparison.OrdinalIgnoreCase);

    private static List<Rule> ReadUnlocked(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var document = JsonSerializer.Deserialize(File.ReadAllText(path), Context.Default.Document);
            var result = new List<Rule>();
            var seen = new HashSet<(string Project, string Tool)>();
            foreach (var rule in document?.Rules ?? [])
            {
                if (string.IsNullOrWhiteSpace(rule.Project) || string.IsNullOrWhiteSpace(rule.Tool)) continue;
                var proj = NormalizeProject(rule.Project);
                var tool = rule.Tool.Trim().ToLowerInvariant();
                if (seen.Add((proj, tool))) result.Add(new Rule(proj, tool));
            }
            return result;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static bool TryWriteUnlocked(string path, IReadOnlyList<Rule> rules)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new Document(1, rules), Context.Default.Document));
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryDeleteUnlocked(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
