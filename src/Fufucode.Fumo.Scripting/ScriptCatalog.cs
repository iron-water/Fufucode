using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fufucode.Core.Services;

namespace Fufucode.Core.Backend;

/// <summary>脚本按作用域登记；写入或执行都重新检查授权，磁盘内容和自报效应均不被当作可信实现。</summary>
public sealed partial class ScriptCatalog(string project, string data, ModelAuthority authority, KernelEventLog log,
    Func<KernelPermissions> permissions, Func<bool>? projectTrusted = null) : IAsyncDisposable, IKernelInspector
{
    private const string ProjectBlocked = "项目未受信任，不能加载、执行或保存项目脚本。";
    private const int MaxManifestBytes = 128_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly KernelServices _services = new();
    private readonly ScriptRuntime _runtime = new();
    private readonly SemaphoreSlim _change = new(1);
    private readonly Dictionary<(string Scope, string Name), (IAsyncDisposable Lease, string Hash, ScriptTool Tool)> _sources = [];
    private readonly Dictionary<(string Scope, string Name), (string Status, string Detail)> _manifestIssues = [];
    private bool _disposed;
    private IAsyncDisposable[]? _bindings;
    private bool IsProjectTrusted => projectTrusted?.Invoke() ?? true;

    public IEnumerable<Capability> Capabilities
    {
        get
        {
            bool? trusted = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var capability in _services.All<Capability>().Reverse())
            {
                if (capability.Descriptor.Origin == "script:project")
                {
                    trusted ??= IsProjectTrusted;
                    if (trusted == false) continue;
                }
                if (names.Add(capability.Descriptor.Name)) yield return capability;
            }
        }
    }

    private void DemandScopeTrust(string scope)
    {
        if (scope == "project" && !IsProjectTrusted) throw new UnauthorizedAccessException(ProjectBlocked);
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _change.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshCatalogAsync(ct).ConfigureAwait(false);
        }
        finally { _change.Release(); }
    }
    private async Task RefreshCatalogAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsProjectTrusted)
            foreach (var key in _sources.Keys.Where(k => k.Scope == "project").ToArray())
                await Remove(key.Scope, key.Name);
        await BindServicesAsync(ct).ConfigureAwait(false);
        await RefreshScopeAsync("global", ct).ConfigureAwait(false);
        await RefreshScopeAsync("project", ct).ConfigureAwait(false);
    }

    private async Task RefreshScopeAsync(string scope, CancellationToken ct)
    {
        var folder = Folder(scope);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _manifestIssues.Keys.Where(k => k.Scope == scope).ToArray()) _manifestIssues.Remove(key);
        string[] files;
        try
        {
            EnsureLocal(folder);
            files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _manifestIssues[(scope, string.Empty)] = ("error", e.Message);
            files = [];
        }
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file);
            seen.Add(name);
            await LoadManifestAsync(scope, name, file, ct).ConfigureAwait(false);
        }
        foreach (var key in _sources.Keys.Where(k => k.Scope == scope && !seen.Contains(k.Name)).ToArray())
            await Remove(key.Scope, key.Name);
    }

    private async Task LoadManifestAsync(string scope, string name, string file, CancellationToken ct)
    {
        var key = (scope, name);
        if (scope == "project" && !IsProjectTrusted)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("blocked", ProjectBlocked);
            return;
        }
        try
        {
            EnsureLocal(file);
            if (new FileInfo(file).Length > MaxManifestBytes) throw new InvalidDataException("脚本清单过大。");
            var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            DemandScopeTrust(scope);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            if (_sources.TryGetValue(key, out var old) && old.Hash == hash) return;
            var spec = JsonSerializer.Deserialize<ScriptTool>(bytes, Json) ?? throw new InvalidDataException("空脚本清单。");
            if (spec.Name != name) throw new InvalidDataException("文件名与工具名不一致。");
            try { await Register(scope, spec, hash, ct); }
            catch (UnauthorizedAccessException e) when (scope != "project" || IsProjectTrusted)
            {
                await Remove(scope, name);
                _manifestIssues[key] = ("disabled", e.Message);
            }
        }
        catch (UnauthorizedAccessException) when (scope == "project" && !IsProjectTrusted)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("blocked", ProjectBlocked);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await Remove(scope, name);
            _manifestIssues[key] = ("error", e.Message);
        }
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
        if (tool.Name is null || !Regex.IsMatch(tool.Name, "^[a-z][a-z0-9_]{0,63}$") || CapabilityNames.IsMeta(tool.Name) ||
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
        DemandScopeTrust(scope);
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
                DemandScopeTrust(scope);
                using var lease = life.EnterCall();
                authority.Demand(Grant(tool));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
                var generation = log.CurrentGeneration;
                if (faulty.GetValueOrDefault(generation) >= 3) throw new InvalidOperationException("本代工具已连续故障三次，需重新挂载或换代。");
                try { var result = await _runtime.RunAsync(tool, json, bindings, linked.Token, generation).ConfigureAwait(false); faulty.TryRemove(generation, out _); return result; }
                catch (Exception e) when (!linked.IsCancellationRequested) { faulty.AddOrUpdate(generation, 1, (_, n) => n + 1); log.Append(new("plugin-fault", Detail: tool.Name + ": " + e.Message)); throw; }
            }
            life.Provide(new Capability(CapabilityDescriptor.External(new(tool.Name, tool.Description, tool.Parameters.GetRawText()), ToolSource.Script, $"script:{scope}"),
                async (call, token) => new(call.Id, true, await Run(call.ArgumentsJson, token))));
            if (tool.Topic is { Length: > 0 } topic)
                life.On<ScriptNotice>(async (notice, token) => { if (notice.Topic == topic && notice.Publisher != tool.Name) _ = await Run(notice.Json, token); });
            return ValueTask.CompletedTask;
        }, scope switch { "session" => 3, "project" => 2, _ => 1 }), ct);
        await Remove(scope, tool.Name); _sources[(scope, tool.Name)] = (lease, hash, tool);
        _manifestIssues.Remove((scope, tool.Name));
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
