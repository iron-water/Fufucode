using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>单个 MCP 服务器连接：初始化、工具发现与调用。</summary>
public sealed class McpClient : IAsyncDisposable
{
    private readonly McpServerConfig _config;
    private readonly IMcpTransport _transport;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private bool _started;

    public McpClient(McpServerConfig config, IMcpTransport transport)
    {
        _config = config;
        _transport = transport;
    }

    public string Name => _config.Name;
    public bool IsConnected => _transport.IsConnected;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started) return;
            var result = await _transport.RequestAsync("initialize", McpJson.Params(new
            {
                protocolVersion = _config.ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "Fufucode", version = "1.0" }
            }), cancellationToken).ConfigureAwait(false);

            if (result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("protocolVersion", out var version) &&
                version.ValueKind == JsonValueKind.String &&
                !string.Equals(version.GetString(), _config.ProtocolVersion, StringComparison.Ordinal))
            {
                // 服务器可以选择较低协议版本；继续使用服务器返回的版本。
            }

            await _transport.NotifyAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _startGate.Release();
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();
        string? cursor = null;

        for (var page = 0; page < 20; page++)
        {
            var parameters = cursor is null ? McpJson.Params(new { }) : McpJson.Params(new { cursor });
            var result = await _transport.RequestAsync("tools/list", parameters, cancellationToken)
                .ConfigureAwait(false);
            if (result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty("tools", out var list) || list.ValueKind != JsonValueKind.Array)
                break;

            foreach (var tool in list.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                var name = String(tool, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var description = String(tool, "description") ?? string.Empty;
                var schema = tool.TryGetProperty("inputSchema", out var inputSchema)
                    ? inputSchema.GetRawText()
                    : "{\"type\":\"object\"}";
                tools.Add(new McpToolInfo(name!, description, schema));
            }

            cursor = result.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String
                ? next.GetString()
                : null;
            if (string.IsNullOrEmpty(cursor)) break;
        }

        return tools;
    }

    public async Task<McpCallResult> CallToolAsync(string tool, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        var result = await _transport.RequestAsync("tools/call", McpJson.Params(new
        {
            name = tool,
            arguments
        }), cancellationToken).ConfigureAwait(false);

        var isError = result.ValueKind == JsonValueKind.Object &&
                      result.TryGetProperty("isError", out var errorFlag) &&
                      errorFlag.ValueKind == JsonValueKind.True;

        var content = new StringBuilder();
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var type = String(block, "type");
                switch (type)
                {
                    case "text":
                        content.AppendLine(String(block, "text") ?? string.Empty);
                        break;
                    case "image":
                        content.AppendLine("[MCP 返回了图片内容，当前内核不展示。]");
                        break;
                    case "resource":
                        content.AppendLine(RenderResource(block));
                        break;
                    default:
                        content.AppendLine(block.GetRawText());
                        break;
                }
            }
        }

        if (content.Length == 0 && result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("structuredContent", out var structured))
            content.AppendLine(structured.GetRawText());

        return new McpCallResult(!isError, content.ToString().TrimEnd());
    }

    private static string RenderResource(JsonElement block)
    {
        if (!block.TryGetProperty("resource", out var resource) || resource.ValueKind != JsonValueKind.Object)
            return "[MCP 资源]";
        if (resource.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            return text.GetString() ?? string.Empty;
        var uri = String(resource, "uri") ?? string.Empty;
        return $"[MCP 资源：{uri}]";
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}

/// <summary>单个 MCP 服务器的运行时状态快照。</summary>
public sealed record McpServerStatus(McpServerConfig Config, string Scope, bool Connected, int InFlight);

/// <summary>
/// MCP 服务器管理器：懒启动、按服务器增量热重载、在途调用延迟释放与空闲回收。
/// 未改动服务器在配置变更后保留原连接与子进程/HTTP 会话；没有服务器时不启动任何进程。
/// </summary>
public sealed class McpManager : IAsyncDisposable
{
    private const string UntrustedProjectMessage =
        "项目级 MCP 配置未获用户信任（~/.fumo/mcp.json 中 trustProjectConfig 未设为 true）。" +
        "模型不能修改 trustProjectConfig；请改用 scope='session'，或由人类在 ~/.fumo/mcp.json 中手动启用 trustProjectConfig。";

    private sealed class Connection(McpServerConfig config, string scope, string fingerprint)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public McpServerConfig Config { get; } = config;
        public string Scope { get; set; } = scope;
        public string Fingerprint { get; } = fingerprint;
        public McpClient? Client { get; set; }
        public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
        public int InFlight;
        public bool Retired;
        public bool Disposed;
    }

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    private readonly string? _workspaceRoot;
    private readonly string _userHome;
    private readonly string? _executionRoot;
    private readonly bool _liveDisk;
    private readonly Func<McpServerConfig, IMcpTransport>? _transportFactory;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpScopedServer> _diskServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, McpServerConfig> _sessionOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<McpScopedServer> _allServers = [];
    private IReadOnlyList<McpServerConfig> _servers = [];
    private IReadOnlyList<string> _errors = [];
    private bool _trustProjectConfig;
    private McpConfigStamp _lastStamp;
    private Task? _reaper;
    private bool _disposed;

    private McpManager(
        string? workspaceRoot,
        string? userHome,
        string? executionRoot,
        bool liveDisk,
        McpConfigSnapshot initial,
        McpConfigStamp initialStamp,
        Func<McpServerConfig, IMcpTransport>? transportFactory)
    {
        _workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        _userHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHome);
        _executionRoot = string.IsNullOrWhiteSpace(executionRoot) ? null : Path.GetFullPath(executionRoot);
        _liveDisk = liveDisk;
        _transportFactory = transportFactory;
        _trustProjectConfig = initial.TrustProjectConfig;
        _errors = initial.Errors;
        _lastStamp = initialStamp;
        foreach (var entry in initial.AllServers)
            _diskServers[entry.Config.Name] = entry;

        var retired = new List<Connection>();
        ReconcileLocked(retired);
    }

    /// <summary>从 `~/.fumo/mcp.json` 与（受信任的）项目配置加载（静态快照）。</summary>
    public static McpManager Load(string? workspaceRoot, string? userHome = null) =>
        new(workspaceRoot, userHome, null, liveDisk: false,
            McpConfigLoader.LoadDetailed(workspaceRoot, userHome),
            McpConfigLoader.ComputeStamp(workspaceRoot, userHome),
            transportFactory: null);

    /// <summary>从 `~/.fumo/mcp.json` 与（受信任的）项目配置加载，并启用按服务器增量热同步。</summary>
    public static McpManager LoadLive(
        string? workspaceRoot,
        string? userHome = null,
        string? executionRoot = null,
        Func<McpServerConfig, IMcpTransport>? transportFactory = null) =>
        new(workspaceRoot, userHome, executionRoot, liveDisk: true,
            McpConfigLoader.LoadDetailed(workspaceRoot, userHome, executionRoot),
            McpConfigLoader.ComputeStamp(workspaceRoot, userHome),
            transportFactory);

    /// <summary>测试/组合根可直接注入服务器列表（支持 <c>session</c> 作用域热增删改）。</summary>
    public static McpManager Create(
        IReadOnlyList<McpServerConfig> servers,
        string? userHome = null,
        Func<McpServerConfig, IMcpTransport>? transportFactory = null)
    {
        var scoped = servers.Select(s => new McpScopedServer(s, "session")).ToArray();
        return new McpManager(null, userHome, null, liveDisk: false,
            new McpConfigSnapshot(scoped, TrustProjectConfig: false, Errors: []),
            default,
            transportFactory);
    }

    public IReadOnlyList<McpServerConfig> Servers { get { lock (_gate) return _servers; } }
    public bool HasServers { get { lock (_gate) return _servers.Count > 0; } }
    public bool TrustProjectConfig { get { lock (_gate) return _trustProjectConfig; } }
    public IReadOnlyList<string> ConfigErrors { get { lock (_gate) return _errors; } }

    /// <summary>返回全部有效服务器（含已停用项）的作用域与连接状态快照。</summary>
    public IReadOnlyList<McpServerStatus> ListStatuses()
    {
        lock (_gate)
        {
            return _allServers.Select(entry =>
            {
                var hasConn = _connections.TryGetValue(entry.Config.Name, out var conn);
                return new McpServerStatus(
                    entry.Config,
                    entry.Scope,
                    hasConn && conn!.Client is { IsConnected: true },
                    hasConn ? conn!.InFlight : 0);
            }).ToArray();
        }
    }

    public McpServerConfig? Find(string name)
    {
        lock (_gate)
            return _servers.FirstOrDefault(server => string.Equals(server.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>系统提示词中的紧凑服务器目录（只列名字与传输方式，不列工具）。</summary>
    public string BuildPromptSection()
    {
        var servers = Servers;
        if (servers.Count == 0) return string.Empty;
        var builder = new StringBuilder();
        builder.AppendLine("# MCP 服务器");
        builder.AppendLine("使用 mcp 工具按需查看、调用或运行时热管理服务器（无需 /reload）。");
        foreach (var server in servers)
            builder.Append("- ").Append(server.Name).Append("（").Append(server.Transport).AppendLine("）");
        return builder.ToString().TrimEnd();
    }

    /// <summary>轻量检测 <c>mcp.json</c> 印记；如有变化按服务器做增量 diff（未改动服务器不断连）。</summary>
    public async Task<bool> SyncFromDiskIfChangedAsync(CancellationToken cancellationToken = default)
    {
        if (!_liveDisk) return false;
        var stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
        lock (_gate)
        {
            if (_disposed || stamp == _lastStamp) return false;
        }

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        try
        {
            stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
            lock (_gate)
            {
                if (_disposed || stamp == _lastStamp) return false;
            }
            var snapshot = McpConfigLoader.LoadDetailed(_workspaceRoot, _userHome, _executionRoot);
            lock (_gate)
            {
                if (_disposed) return false;
                ApplyDiskSnapshotLocked(snapshot, stamp, toDispose);
            }
        }
        finally
        {
            _syncGate.Release();
        }

        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 重新加载磁盘配置（若绑定磁盘），并可选强制重连指定单个服务器；
    /// 其它未改动服务器保持既有连接不断开。
    /// </summary>
    public async Task<string> ReloadAsync(string? serverName = null, CancellationToken cancellationToken = default)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        int enabledCount, totalCount;
        bool deferred = false;
        try
        {
            McpConfigSnapshot? snapshot = _liveDisk
                ? McpConfigLoader.LoadDetailed(_workspaceRoot, _userHome, _executionRoot)
                : null;
            var stamp = _liveDisk ? McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome) : default;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (snapshot is not null)
                    ApplyDiskSnapshotLocked(snapshot, stamp, toDispose);

                if (!string.IsNullOrWhiteSpace(serverName))
                {
                    if (_connections.TryGetValue(serverName, out var existing))
                    {
                        RetireConnectionLocked(existing, toDispose);
                        deferred = existing.InFlight > 0;
                        _connections[existing.Config.Name] = new Connection(existing.Config, existing.Scope, existing.Fingerprint);
                    }
                    else if (_allServers.Any(s => string.Equals(s.Config.Name, serverName, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new McpException($"MCP 服务器 '{serverName}' 当前已停用，无法重连。");
                    }
                    else
                    {
                        throw new McpException($"未知 MCP 服务器：'{serverName}'。");
                    }
                }

                enabledCount = _servers.Count;
                totalCount = _allServers.Count;
            }
        }
        finally
        {
            _syncGate.Release();
        }

        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(serverName))
        {
            return deferred
                ? $"已标记 MCP 服务器 '{serverName}' 下次调用重连（旧连接待在途调用完成后自动释放；其它服务器未受影响）。"
                : $"已重置 MCP 服务器 '{serverName}' 连接（其它服务器未受影响）。";
        }
        return $"已完成增量重载：共 {totalCount} 个服务器（启用 {enabledCount} 个，回收变更连接 {toDispose.Count} 个）。";
    }

    /// <summary>新增或更新单个 MCP 服务器并按需仅替换该服务器连接。</summary>
    public async Task<string> UpsertServerAsync(
        McpServerConfig config,
        JsonElement? rawServerElement,
        string scope,
        CancellationToken cancellationToken = default)
    {
        if (!McpConfigLoader.IsValidServerName(config.Name))
            throw new McpException("服务器名称无效。");

        var normalized = NormalizeExecutionRoot(config, scope);
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        bool shadowedBySession = false;
        bool unchanged = false;
        bool deferred = false;
        try
        {
            if (scope == "session")
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var prev = _connections.GetValueOrDefault(normalized.Name);
                    var fp = McpConfigLoader.ConfigFingerprint(normalized);
                    unchanged = prev is not null && normalized.Enabled && prev.Fingerprint == fp;
                    _sessionOverrides[normalized.Name] = normalized;
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                if (rawServerElement is null)
                    throw new McpException("持久化写入需要原始服务器 JSON 对象。");
                if (scope == "project")
                {
                    if (_workspaceRoot is null)
                        throw new McpException("当前会话未绑定项目根目录，无法写入 project 作用域。");
                    if (!McpConfigLoader.IsProjectConfigTrusted(_userHome))
                        throw new UnauthorizedAccessException(UntrustedProjectMessage);
                    McpConfigLoader.UpsertServerInFile(_workspaceRoot, McpConfigLoader.ProjectConfigPath(_workspaceRoot), normalized.Name, rawServerElement.Value);
                }
                else
                {
                    McpConfigLoader.UpsertServerInFile(_userHome, McpConfigLoader.UserConfigPath(_userHome), normalized.Name, rawServerElement.Value);
                }

                var snapshot = McpConfigLoader.LoadDetailed(_workspaceRoot, _userHome, _executionRoot);
                var stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var prev = _connections.GetValueOrDefault(normalized.Name);
                    ApplyDiskSnapshotLocked(snapshot, stamp, toDispose);
                    shadowedBySession = _sessionOverrides.ContainsKey(normalized.Name);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else
            {
                throw new McpException($"无效作用域 '{scope}'；仅支持 session / project / global。");
            }
        }
        finally
        {
            _syncGate.Release();
        }

        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        var notes = new List<string>();
        if (unchanged) notes.Add("配置未变化，保留现有连接");
        if (deferred) notes.Add("旧连接将在途调用结束后释放");
        if (shadowedBySession) notes.Add("当前存在同名 session 覆盖，仍优先使用 session 版本");
        var suffix = notes.Count > 0 ? $"（{string.Join("；", notes)}）" : "";
        return $"已热更新 MCP 服务器 {scope}:{normalized.Name}（立即生效，无需 /reload）。{suffix}";
    }

    /// <summary>移除指定作用域中的单个 MCP 服务器；其它服务器保持连接。</summary>
    public async Task<string> RemoveServerAsync(string name, string scope, CancellationToken cancellationToken = default)
    {
        if (!McpConfigLoader.IsValidServerName(name))
            throw new McpException("服务器名称无效。");

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        bool deferred = false;
        try
        {
            if (scope == "session")
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var prev = _connections.GetValueOrDefault(name);
                    var removed = _sessionOverrides.Remove(name);
                    if (!removed && !_liveDisk && _diskServers.TryGetValue(name, out var staticEntry) && staticEntry.Scope == "session")
                        removed = _diskServers.Remove(name);
                    if (!removed)
                        throw new McpException($"session 作用域中不存在 MCP 服务器 '{name}'。");
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                bool removed;
                if (scope == "project")
                {
                    if (_workspaceRoot is null)
                        throw new McpException("当前会话未绑定项目根目录，无法修改 project 作用域。");
                    removed = McpConfigLoader.RemoveServerFromFile(_workspaceRoot, McpConfigLoader.ProjectConfigPath(_workspaceRoot), name);
                }
                else
                {
                    removed = McpConfigLoader.RemoveServerFromFile(_userHome, McpConfigLoader.UserConfigPath(_userHome), name);
                }
                if (!removed)
                    throw new McpException($"{scope} 作用域中不存在 MCP 服务器 '{name}'。");

                var snapshot = McpConfigLoader.LoadDetailed(_workspaceRoot, _userHome, _executionRoot);
                var stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var prev = _connections.GetValueOrDefault(name);
                    ApplyDiskSnapshotLocked(snapshot, stamp, toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else
            {
                throw new McpException($"无效作用域 '{scope}'；仅支持 session / project / global。");
            }
        }
        finally
        {
            _syncGate.Release();
        }

        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        var suffix = deferred ? "（旧连接将在途调用结束后释放）" : "";
        return $"已移除 MCP 服务器 {scope}:{name}（立即生效，其它服务器未受影响）。{suffix}";
    }

    /// <summary>启用或停用单个 MCP 服务器；不丢失配置。</summary>
    public async Task<string> ToggleServerAsync(string name, bool enabled, string scope, CancellationToken cancellationToken = default)
    {
        if (!McpConfigLoader.IsValidServerName(name))
            throw new McpException("服务器名称无效。");

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        bool deferred = false;
        try
        {
            if (scope == "session")
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    McpServerConfig? baseConfig = null;
                    if (_sessionOverrides.TryGetValue(name, out var sess)) baseConfig = sess;
                    else if (_diskServers.TryGetValue(name, out var disk)) baseConfig = disk.Config;
                    if (baseConfig is null)
                        throw new McpException($"未找到 MCP 服务器 '{name}'。");
                    var prev = _connections.GetValueOrDefault(name);
                    _sessionOverrides[baseConfig.Name] = baseConfig with { Enabled = enabled };
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                bool updated;
                if (scope == "project")
                {
                    if (_workspaceRoot is null)
                        throw new McpException("当前会话未绑定项目根目录，无法修改 project 作用域。");
                    if (enabled && !McpConfigLoader.IsProjectConfigTrusted(_userHome))
                        throw new UnauthorizedAccessException(UntrustedProjectMessage);
                    updated = McpConfigLoader.ToggleServerInFile(_workspaceRoot, McpConfigLoader.ProjectConfigPath(_workspaceRoot), name, enabled);
                }
                else
                {
                    updated = McpConfigLoader.ToggleServerInFile(_userHome, McpConfigLoader.UserConfigPath(_userHome), name, enabled);
                }
                if (!updated)
                    throw new McpException($"{scope} 作用域中不存在 MCP 服务器 '{name}'。");

                var snapshot = McpConfigLoader.LoadDetailed(_workspaceRoot, _userHome, _executionRoot);
                var stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var prev = _connections.GetValueOrDefault(name);
                    ApplyDiskSnapshotLocked(snapshot, stamp, toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else
            {
                throw new McpException($"无效作用域 '{scope}'；仅支持 session / project / global。");
            }
        }
        finally
        {
            _syncGate.Release();
        }

        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        var state = enabled ? "启用" : "停用";
        var suffix = deferred ? "（旧连接将在途调用结束后释放）" : "";
        return $"已{state} MCP 服务器 {scope}:{name}（立即生效）。{suffix}";
    }

    private McpServerConfig NormalizeExecutionRoot(McpServerConfig config, string scope)
    {
        if (_executionRoot is null || scope is not ("project" or "session") || !string.Equals(config.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
            return config;
        return config with
        {
            WorkingDirectory = string.IsNullOrEmpty(config.WorkingDirectory)
                ? _executionRoot
                : Path.GetFullPath(config.WorkingDirectory, _executionRoot)
        };
    }

    private void ApplyDiskSnapshotLocked(McpConfigSnapshot snapshot, McpConfigStamp stamp, List<Connection> toDispose)
    {
        _diskServers.Clear();
        foreach (var entry in snapshot.AllServers)
            _diskServers[entry.Config.Name] = entry;
        _trustProjectConfig = snapshot.TrustProjectConfig;
        _errors = snapshot.Errors;
        _lastStamp = stamp;
        ReconcileLocked(toDispose);
    }

    private void ReconcileLocked(List<Connection> toDispose)
    {
        var merged = new Dictionary<string, McpScopedServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in _diskServers)
            merged[name] = entry;
        foreach (var (name, config) in _sessionOverrides)
            merged[name] = new McpScopedServer(config, "session");

        var enabledKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in merged.Values)
        {
            if (!entry.Config.Enabled) continue;
            enabledKeys.Add(entry.Config.Name);
            var fp = McpConfigLoader.ConfigFingerprint(entry.Config);
            if (_connections.TryGetValue(entry.Config.Name, out var existing) &&
                string.Equals(existing.Fingerprint, fp, StringComparison.Ordinal))
            {
                existing.Scope = entry.Scope;
                continue;
            }
            if (existing is not null)
                RetireConnectionLocked(existing, toDispose);
            _connections[entry.Config.Name] = new Connection(entry.Config, entry.Scope, fp);
        }

        foreach (var key in _connections.Keys.Where(k => !enabledKeys.Contains(k)).ToArray())
        {
            if (_connections.Remove(key, out var stale))
                RetireConnectionLocked(stale, toDispose);
        }

        _allServers = merged.Values
            .OrderBy(entry => entry.Config.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _servers = _allServers
            .Where(entry => entry.Config.Enabled)
            .Select(entry => entry.Config)
            .ToArray();

        if (!_disposed && _reaper is null && _connections.Count > 0)
            _reaper = ReapLoopAsync(_lifetime.Token);
    }

    private static void RetireConnectionLocked(Connection connection, List<Connection> toDispose)
    {
        connection.Retired = true;
        if (connection.InFlight == 0 && !connection.Disposed)
        {
            connection.Disposed = true;
            toDispose.Add(connection);
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(string serverName,
        CancellationToken cancellationToken)
    {
        var (connection, client) = await AcquireLeaseAsync(serverName, cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLeaseAsync(connection).ConfigureAwait(false);
        }
    }

    public async Task<McpCallResult> CallAsync(string serverName, string tool, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var (connection, client) = await AcquireLeaseAsync(serverName, cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.CallToolAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseLeaseAsync(connection).ConfigureAwait(false);
        }
    }

    private async Task<(Connection Connection, McpClient Client)> AcquireLeaseAsync(string serverName, CancellationToken cancellationToken)
    {
        Connection connection;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_connections.TryGetValue(serverName, out var found))
            {
                if (_allServers.Any(entry => string.Equals(entry.Config.Name, serverName, StringComparison.OrdinalIgnoreCase)))
                    throw new McpException($"MCP 服务器 '{serverName}' 当前已停用。");
                throw new McpException($"未知 MCP 服务器：'{serverName}'。");
            }
            found.InFlight++;
            connection = found;
        }

        try
        {
            await connection.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (connection.Client is { IsConnected: false } dead)
                {
                    connection.Client = null;
                    await dead.DisposeAsync().ConfigureAwait(false);
                }

                if (connection.Client is null)
                {
                    var transport = CreateTransport(connection.Config);
                    var client = new McpClient(connection.Config, transport);
                    try
                    {
                        await client.StartAsync(cancellationToken).ConfigureAwait(false);
                        connection.Client = client;
                    }
                    catch
                    {
                        await client.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }

                connection.LastUsed = DateTimeOffset.UtcNow;
                return (connection, connection.Client);
            }
            finally
            {
                connection.Gate.Release();
            }
        }
        catch
        {
            await ReleaseLeaseAsync(connection).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask ReleaseLeaseAsync(Connection connection)
    {
        bool shouldDispose;
        lock (_gate)
        {
            connection.InFlight--;
            shouldDispose = connection.Retired && connection.InFlight == 0 && !connection.Disposed;
            if (shouldDispose) connection.Disposed = true;
        }
        if (shouldDispose)
            await DisposeConnectionAsync(connection).ConfigureAwait(false);
    }

    private IMcpTransport CreateTransport(McpServerConfig config)
    {
        if (_transportFactory is not null)
            return _transportFactory(config);

        if (config.Transport == "stdio") return new StdioMcpTransport(config);

        OAuthTokenProvider? tokens = null;
        if (config.Auth is { Type: "oauth" } auth)
            tokens = new OAuthTokenProvider(config.Name, auth, _userHome);

        // bearer：直接作为请求头；oauth 由传输层按需获取令牌。
        var headers = new Dictionary<string, string>(config.Headers ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);
        if (config.Auth is { Type: "bearer" } bearer)
        {
            var token = bearer.Token ?? (bearer.TokenEnvironmentVariable is { Length: > 0 } variable
                ? Environment.GetEnvironmentVariable(variable)
                : null);
            if (string.IsNullOrWhiteSpace(token))
                throw new McpException($"MCP 服务器 '{config.Name}' 的 bearer token 未配置或环境变量为空。");
            headers["Authorization"] = "Bearer " + token;
        }

        var effective = config with { Headers = headers };
        return new HttpMcpTransport(effective, tokens);
    }

    private async Task ReapLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await ReapIdleAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReapIdleAsync()
    {
        Connection[] candidates;
        lock (_gate)
        {
            if (_disposed) return;
            candidates = _connections.Values.ToArray();
        }

        foreach (var connection in candidates)
        {
            lock (_gate)
            {
                if (connection.Retired || connection.InFlight > 0 ||
                    DateTimeOffset.UtcNow - connection.LastUsed < IdleTimeout)
                    continue;
                connection.InFlight++;
            }

            try
            {
                if (!await connection.Gate.WaitAsync(0).ConfigureAwait(false)) continue;
                try
                {
                    if (connection.Client is { } client)
                    {
                        connection.Client = null;
                        await client.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch { }
                finally { connection.Gate.Release(); }
            }
            finally
            {
                await ReleaseLeaseAsync(connection).ConfigureAwait(false);
            }
        }
    }

    private static async Task DisposeConnectionsAsync(List<Connection> connections)
    {
        foreach (var connection in connections)
            await DisposeConnectionAsync(connection).ConfigureAwait(false);
    }

    private static async ValueTask DisposeConnectionAsync(Connection connection)
    {
        if (connection.Client is { } client)
        {
            connection.Client = null;
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { connection.Gate.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        Task? reaper;
        var toDispose = new List<Connection>();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            reaper = _reaper;
            foreach (var connection in _connections.Values)
                RetireConnectionLocked(connection, toDispose);
            _connections.Clear();
        }
        _lifetime.Cancel();
        if (reaper is not null)
        {
            try { await reaper.ConfigureAwait(false); } catch { }
        }
        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        _lifetime.Dispose();
        _syncGate.Dispose();
    }
}
