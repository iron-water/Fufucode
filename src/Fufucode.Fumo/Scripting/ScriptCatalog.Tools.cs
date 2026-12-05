using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Fufucode.Core.Backend;

public sealed partial class ScriptCatalog
{
    public IEnumerable<Capability> ManagementTools()
    {
        yield return Meta("kernel_inspect", "查看代、前缀、缓存用量、上下文预算、审批、脚本及挂载错误。", "{}", Inspect, ToolEffect.Read, 32 * 1024);
        yield return Meta("plugin_scaffold", "生成脚本模板和宿主契约类型注解。", """{"language":{"type":"string"}}""", Scaffold, ToolEffect.Read, 32 * 1024);
        yield return Meta("plugin_test", "在一次性解释器中用样本验证工具。", """{"tool":{"type":"object"},"sample":{"type":"object"}}""", Test, ToolEffect.Session, 32 * 1024);
        yield return Meta("plugin_mount", "验证并挂载工具，默认仅当前会话；持久化需要授权。", """{"tool":{"type":"object"},"scope":{"enum":["session","project","global"]},"sample":{"type":"object"}}""", Mount, ToolEffect.Session, 8 * 1024);
        yield return Meta("plugin_unmount", "移除指定作用域的覆盖。", """{"name":{"type":"string"},"scope":{"enum":["session","project","global"]}}""", Unmount, ToolEffect.Session, 4 * 1024);
        yield return Meta("plugin_call", "按名字执行已发现的脚本，无须修改本代工具前缀。", """{"name":{"type":"string"},"arguments":{"type":"object"}}""", Call, ToolEffect.Unknown, 48 * 1024);
    }
    private static Capability Meta(string name, string description, string properties, Func<JsonElement, CancellationToken, Task<string>> execute,
        ToolEffect effect = ToolEffect.Session, int? maxResultChars = null) => new(CapabilityDescriptor.Meta(new(name, description, "{\"type\":\"object\",\"properties\":" + properties + "}"), effect) with { MaxResultChars = maxResultChars },
        async (call, ct) =>
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            if (args.RootElement.ValueKind != JsonValueKind.Object)
                return new(call.Id, false, "工具参数必须是 JSON 对象。");
            return new(call.Id, true, await execute(args.RootElement, ct).ConfigureAwait(false));
        });
    private async Task<string> Inspect(JsonElement args, CancellationToken ct)
    {
        await _change.WaitAsync(ct); try { var sample = log.InspectContext(); return JsonSerializer.Serialize(new { generation = log.CurrentGeneration, approval = permissions().Level.ToString(),
            prefix = sample.Request?.Prefix, cache = new { state = sample.State.ToString(), generation = sample.Generation,
                sampleSequence = sample.SampleSequence, promptTokens = sample.PromptTokens, cachedTokens = sample.CachedTokens,
                hitRate = sample.HitRate, reason = sample.CacheUnknownReason },
            context = new { capacityTokens = sample.Request?.CapacityTokens, remainingTokens = sample.RemainingTokens,
                windowShare = sample.WindowShare, eventCount = log.Count },
            grants = authority.Effective.ToString(), tools = Capabilities.Select(c => c.Descriptor.Definition), modules = _services.Status, errors = _errors,
            loadedCSharpVersions = DynamicCSharp.LoadedVersions, restartSuggested = DynamicCSharp.LoadedVersions >= 64 }); }
        finally { _change.Release(); }
    }
    private static Task<string> Scaffold(JsonElement args, CancellationToken ct)
    {
        var language = args.GetProperty("language").GetString();
        string code = language switch { "lua" => "return input", "js" or "csharp" => "return input;", "json" => "{\"constant\":true}", _ => throw new NotSupportedException(language) };
        return Task.FromResult(JsonSerializer.Serialize(new { tool = new { name = "echo_json", description = "返回输入", parameters = new { type = "object" }, language, source = code },
            typescript = ScriptTypes.Generate(lua: false), lua = ScriptTypes.Generate(lua: true) }));
    }
    private static ScriptTool From(JsonElement args) => Validate(args.GetProperty("tool").Deserialize<ScriptTool>(Json) ?? throw new InvalidDataException("缺少工具描述符"));
    private static string Sample(JsonElement args) => args.TryGetProperty("sample", out var s) ? s.GetRawText() : "{}";
    private async Task<string> Test(JsonElement args, CancellationToken ct)
    { var tool = From(args); authority.Demand(Grant(tool)); return await _runtime.RunAsync(tool, Sample(args), new Bindings(tool, new Snapshot(log, permissions()), new Notifications(new())), ct, log.CurrentGeneration); }
    private async Task<string> Mount(JsonElement args, CancellationToken ct)
    {
        var tool = From(args); var scope = Scope(args); await Test(args, ct);
        await _change.WaitAsync(ct);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(tool, Json);
            if (scope != "session")
            {
                authority.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
                var folder = Folder(scope); EnsureLocal(folder); Directory.CreateDirectory(folder);
                var target = Path.Combine(folder, tool.Name + ".json"); EnsureLocal(target);
                var temp = target + "." + Guid.NewGuid().ToString("N");
                try { await File.WriteAllBytesAsync(temp, bytes, ct); File.Move(temp, target, true); }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            await Register(scope, tool, Convert.ToHexString(SHA256.HashData(bytes)), ct);
            return $"已挂载 {scope}:{tool.Name}；本代使用 plugin_call。";
        }
        finally { _change.Release(); }
    }
    private async Task<string> Unmount(JsonElement args, CancellationToken ct)
    {
        var name = args.GetProperty("name").GetString()!; var scope = Scope(args);
        await _change.WaitAsync(ct); try
        {
            if (!_sources.ContainsKey((scope, name))) throw new KeyNotFoundException(name);
            if (scope != "session")
            {
                authority.Demand(scope == "project" ? ModelGrant.SaveProject : ModelGrant.SaveGlobal);
                var file = Path.Combine(Folder(scope), name + ".json"); EnsureLocal(file); File.Delete(file);
            }
            await Remove(scope, name); return $"已撤回 {scope}:{name}";
        } finally { _change.Release(); }
    }
    private async Task<string> Call(JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("name", out var nameElem) || nameElem.ValueKind != JsonValueKind.String || nameElem.GetString() is not { Length: > 0 } name)
            throw new ArgumentException("缺少必需参数 'name'。");
        var c = Capabilities.FirstOrDefault(c => c.Descriptor.Name == name) ?? throw new KeyNotFoundException(name);
        var argumentsJson = args.TryGetProperty("arguments", out var argElem) && argElem.ValueKind != JsonValueKind.Null
            ? (argElem.ValueKind == JsonValueKind.Object ? argElem.GetRawText() : throw new ArgumentException("参数 'arguments' 必须是 JSON 对象。"))
            : "{}";
        var r = await c.Execute(new(Guid.NewGuid().ToString("N"), name, argumentsJson), ct).ConfigureAwait(false);
        return r.Success ? r.Content : throw new InvalidOperationException(r.Content);
    }
    private static string Scope(JsonElement args) => !args.TryGetProperty("scope", out var s) ? "session" : s.GetString() switch
        { "global" => "global", "project" => "project", "session" => "session", _ => throw new ArgumentException("作用域无效。") };
}

internal static class ScriptTypes
{
    internal static string Generate(bool lua)
    {
        var text = new StringBuilder(lua ? "---@type string\ninput = ''\n" : "declare const input: string;\n");
        foreach (var method in typeof(IScriptServices).GetMethods().OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            var name = method.Name == nameof(IScriptServices.Read) ? "service" : "emit";
            var parameters = method.GetParameters();
            if (lua)
            {
                foreach (var p in parameters) text.AppendLine($"---@param {p.Name} string");
                if (method.ReturnType != typeof(void)) text.AppendLine("---@return string?");
                text.AppendLine($"function {name}({string.Join(", ", parameters.Select(p => p.Name))}) end");
            }
            else text.AppendLine($"declare function {name}({string.Join(", ", parameters.Select(p => p.Name + ": string"))}): {(method.ReturnType == typeof(void) ? "void" : "string | null")};");
        }
        return text.ToString();
    }
}
