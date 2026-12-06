using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fufucode.Core.Extensions;

/// <summary>
/// <c>&lt;dataRoot&gt;/extensions.json</c>：只保存用户显式的启用/停用，默认值来自清单。
/// 其他进程（App、FUI、CLI）写入后经文件监视在本进程触发 <see cref="Changed"/>。
/// </summary>
public sealed class ExtensionStateStore : IDisposable
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly FileSystemWatcher? _watcher;
    private Dictionary<string, bool> _explicit = new(StringComparer.OrdinalIgnoreCase);

    public ExtensionStateStore(string dataRoot, bool watch = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        Directory.CreateDirectory(dataRoot);
        _path = Path.Combine(dataRoot, "extensions.json");
        _explicit = Read();
        if (!watch) return;
        _watcher = new FileSystemWatcher(dataRoot, "extensions.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
        };
        _watcher.Changed += (_, _) => Reload();
        _watcher.Created += (_, _) => Reload();
        _watcher.Renamed += (_, _) => Reload();
        _watcher.Deleted += (_, _) => Reload();
        _watcher.EnableRaisingEvents = true;
    }

    /// <summary>显式状态发生变化（本进程写入或其他进程写入后重读）。可能在后台线程触发。</summary>
    public event Action? Changed;

    public string FilePath => _path;

    public bool? Explicit(string id)
    {
        lock (_gate) return _explicit.TryGetValue(id, out var value) ? value : null;
    }

    public bool IsEnabled(ExtensionManifest manifest) => Explicit(manifest.Id) ?? manifest.EnabledByDefault;

    public void SetEnabled(string id, bool enabled)
    {
        ExtensionPathGuard.Segment(id);
        lock (_gate)
        {
            if (_explicit.TryGetValue(id, out var current) && current == enabled) return;
            var next = new Dictionary<string, bool>(_explicit, StringComparer.OrdinalIgnoreCase) { [id] = enabled };
            Write(next);
            _explicit = next;
        }
        Changed?.Invoke();
    }

    /// <summary>撤销显式选择，回到清单默认值。</summary>
    public void Reset(string id)
    {
        lock (_gate)
        {
            if (!_explicit.ContainsKey(id)) return;
            var next = new Dictionary<string, bool>(_explicit, StringComparer.OrdinalIgnoreCase);
            next.Remove(id);
            Write(next);
            _explicit = next;
        }
        Changed?.Invoke();
    }

    public void Reload()
    {
        var changed = false;
        lock (_gate)
        {
            Dictionary<string, bool> loaded;
            try { loaded = Read(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; } // 写入方正在替换文件；替换完成会再触发一次。
            if (loaded.Count == _explicit.Count && loaded.All(p => _explicit.TryGetValue(p.Key, out var v) && v == p.Value)) return;
            _explicit = loaded;
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    private Dictionary<string, bool> Read()
    {
        if (!File.Exists(_path)) return new(StringComparer.OrdinalIgnoreCase);
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        var file = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize(json, ExtensionStateJson.Default.ExtensionStateFile);
        return new(file?.Enabled ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private void Write(Dictionary<string, bool> states)
    {
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new ExtensionStateFile(new(states, StringComparer.Ordinal)),
                ExtensionStateJson.Default.ExtensionStateFile));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, _path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(15);
                }
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void Dispose() => _watcher?.Dispose();
}

internal sealed record ExtensionStateFile(Dictionary<string, bool> Enabled);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ExtensionStateFile))]
internal partial class ExtensionStateJson : JsonSerializerContext;
