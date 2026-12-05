using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fufucode.Core.Services;

namespace Fufucode.Core.Backend;

/// <summary>脚本按作用域登记；写入或执行都重新检查授权，磁盘内容和自报效应均不被当作可信实现。</summary>
public sealed partial class ScriptCatalog(string project, string data, ModelAuthority authority, KernelEventLog log, Func<KernelPermissions> permissions) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly KernelServices _services = new();
    private readonly ScriptRuntime _runtime = new();
    private readonly SemaphoreSlim _change = new(1);
    private readonly Dictionary<(string Scope, string Name), (IAsyncDisposable Lease, string Hash)> _sources = [];
    private readonly Dictionary<string, string> _errors = [];
    private bool _disposed;
    private IAsyncDisposable[]? _bindings;
    public IEnumerable<Capability> Capabilities => _services.All<Capability>().Reverse().DistinctBy(c => c.Descriptor.Name, StringComparer.Ordinal);
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
        { "kernel_inspect", "kernel_configure", "approval_tighten", "context_remaining", "workspace_restore", "workspace_diff", "recall", "plugin_scaffold", "plugin_test", "plugin_mount", "plugin_unmount", "plugin_call", "kernel_rollback", SkillRegistry.ToolName, McpGatewayDispatcher.ToolName, NativeSubagentContract.ToolName };

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await BindServicesAsync(ct).ConfigureAwait(false);
            foreach (var (scope, dir) in new[] { ("global", Folder("global")), ("project", Folder("project")) })
            {
                var seen = new HashSet<string>();
                if (Directory.Exists(dir))
                {
                    EnsureLocal(dir);
                    foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
                    {
                        var name = Path.GetFileNameWithoutExtension(file); seen.Add(name);
                        try
                        {
                            EnsureLocal(file); if (new FileInfo(file).Length > 128_000) throw new InvalidDataException("脚本清单过大。");
                            var bytes = await File.ReadAllBytesAsync(file, ct); var hash = Convert.ToHexString(SHA256.HashData(bytes));
                            if (_sources.TryGetValue((scope, name), out var old) && old.Hash == hash) continue;
                            var spec = JsonSerializer.Deserialize<ScriptTool>(bytes, Json) ?? throw new InvalidDataException("空脚本清单。");
                            if (spec.Name != name) throw new InvalidDataException("文件名与工具名不一致。");
                            await Register(scope, spec, hash, ct); _errors.Remove(file);
                        }
                        catch (Exception e) when (e is not OperationCanceledException) { await Remove(scope, name); _errors[file] = e.Message; }
                    }
                }
                foreach (var key in _sources.Keys.Where(k => k.Scope == scope && !seen.Contains(k.Name)).ToArray()) await Remove(key.Scope, key.Name);
            }
        }
        finally { _change.Release(); }
    }
    private string Folder(string scope) => scope == "project" ? Path.Combine(project, ".fumo", "tools") : Path.Combine(data, "tools");
    private static void EnsureLocal(string path)
    {
        for (FileSystemInfo? file = new FileInfo(path); file is not null; file = file is FileInfo f ? f.Directory : ((DirectoryInfo)file).Parent)
            if (File.Exists(file.FullName) || Directory.Exists(file.FullName))
                if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException("脚本目录不接受链接：" + file.FullName);
    }
    private static ScriptTool Validate(ScriptTool tool)
    {
        if (tool.Name is null || !Regex.IsMatch(tool.Name, "^[a-z][a-z0-9_]{0,63}$") || Reserved.Contains(tool.Name) ||
            tool.Parameters.ValueKind != JsonValueKind.Object || !tool.Parameters.TryGetProperty("type", out var type) || type.GetString() != "object" ||
            string.IsNullOrWhiteSpace(tool.Description) || string.IsNullOrWhiteSpace(tool.Source) || tool.Source.Length > 32_768)
            throw new InvalidDataException("无效的脚本描述符或受保护工具名。");
        return tool;
    }
    private ModelGrant Grant(ScriptTool tool) => tool.Language switch
    { "js" or "lua" or "json" => ModelGrant.SessionScripts, "csharp" => ModelGrant.SessionCSharp, _ => throw new NotSupportedException("未知脚本语言：" + tool.Language) };
    private async ValueTask Register(string scope, ScriptTool tool, string hash, CancellationToken ct)
    {
        await BindServicesAsync(ct).ConfigureAwait(false);
        Validate(tool); authority.Demand(Grant(tool));
        var required = tool.Requires ?? []; var optional = tool.Optional ?? [];
        if (required.Concat(optional).Any(s => s is not ("kernel" or "events"))) throw new InvalidDataException("未知的 JSON 服务契约。");
        static Type Contract(string name) => name == "kernel" ? typeof(IScriptSnapshot) : typeof(IScriptNotifications);
        var lease = await _services.RegisterAsync(new($"{scope}:{tool.Name}:{Guid.NewGuid():N}", [new(typeof(Capability), ServiceCardinality.Collection)], required.Select(Contract).ToArray(), optional.Select(Contract).ToArray(), (life, activationToken) =>
        {
            var bindings = new Bindings(tool, life.Get<IScriptSnapshot>(), life.Get<IScriptNotifications>());
            var faulty = new System.Collections.Concurrent.ConcurrentDictionary<long, int>();
            async Task<string> Run(string json, CancellationToken token)
            {
                using var lease = life.EnterCall();
                authority.Demand(Grant(tool));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
                var generation = log.CurrentGeneration;
                if (faulty.GetValueOrDefault(generation) >= 3) throw new InvalidOperationException("本代工具已连续故障三次，需重新挂载或换代。");
                try { var result = await _runtime.RunAsync(tool, json, bindings, linked.Token, generation).ConfigureAwait(false); faulty.TryRemove(generation, out _); return result; }
                catch (Exception e) when (!linked.IsCancellationRequested) { faulty.AddOrUpdate(generation, 1, (_, n) => n + 1); log.Append(new("plugin-fault", Detail: tool.Name + ": " + e.Message)); throw; }
            }
            life.Provide(new Capability(CapabilityDescriptor.External(new(tool.Name, tool.Description, tool.Parameters.GetRawText())),
                async (call, token) => new(call.Id, true, await Run(call.ArgumentsJson, token))));
            if (tool.Topic is { Length: > 0 } topic)
                life.On<ScriptNotice>(async (notice, token) => { if (notice.Topic == topic && notice.Publisher != tool.Name) _ = await Run(notice.Json, token); });
            return ValueTask.CompletedTask;
        }, scope switch { "session" => 3, "project" => 2, _ => 1 }), ct);
        await Remove(scope, tool.Name); _sources[(scope, tool.Name)] = (lease, hash);
        log.Append(new("tool-mounted", Detail: $"{scope}:{tool.Name}:{hash}"));
    }
    private async ValueTask Remove(string scope, string name)
    {
        if (_sources.Remove((scope, name), out var old)) { await old.Lease.DisposeAsync(); log.Append(new("tool-unmounted", Detail: scope + ":" + name)); }
    }
    private interface IScriptSnapshot { string Inspect(); }
    private interface IScriptNotifications { void Publish(ScriptNotice notice); }
    private sealed record Snapshot(KernelEventLog Log, KernelPermissions Permissions) : IScriptSnapshot
    { public string Inspect() => JsonSerializer.Serialize(new { generation = Log.CurrentGeneration, approval = Permissions.Level.ToString() }); }
    private sealed record Notifications(KernelEventBus Events) : IScriptNotifications
    { public void Publish(ScriptNotice notice) => Events.Publish(notice); }
    private async ValueTask BindServicesAsync(CancellationToken ct)
    {
        if (_bindings is not null) return;
        _bindings = [await _services.ProvideAsync<IScriptSnapshot>(new Snapshot(log, permissions()), ct).ConfigureAwait(false),
            await _services.ProvideAsync<IScriptNotifications>(new Notifications(_services.Events), ct).ConfigureAwait(false)];
    }
    private sealed class Bindings(ScriptTool tool, IScriptSnapshot? snapshot, IScriptNotifications? bus) : IScriptServices
    {
        private bool Declared(string name) => (tool.Requires ?? []).Contains(name) || (tool.Optional ?? []).Contains(name);
        public string? Read(string name) => Declared(name) && name == "kernel" ? snapshot?.Inspect() : null;
        public void Emit(string topic, string json)
        {
            if (!Declared("events") || bus is null) throw new UnauthorizedAccessException("未声明或无法取得 events 服务。");
            if (topic.Length > 128 || json.Length > 32_768) throw new ArgumentException("通知过大。");
            using var doc = JsonDocument.Parse(json); bus.Publish(new ScriptNotice(tool.Name, topic, doc.RootElement.GetRawText()));
        }
    }
    public async ValueTask DisposeAsync() { await _change.WaitAsync(); try { _disposed = true; await _services.DisposeAsync(); } finally { _change.Release(); } }
}
