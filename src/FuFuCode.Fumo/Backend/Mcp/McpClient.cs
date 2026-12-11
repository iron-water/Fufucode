using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace FuFuCode.Core.Backend;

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
                clientInfo = new { name = "FuFuCode", version = "1.0" }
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
        "项目级 MCP 配置需要同时信任当前项目，并在 ~/.fumo/mcp.json 中将 trustProjectConfig 设为 true。";

    private sealed record SessionServer(McpServerConfig Config, JsonElement? Raw, bool RequiresProjectTrust = false);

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
    private readonly Func<bool>? _projectTrusted;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpScopedServer> _diskServers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SessionServer> _sessionOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<McpScopedServer> _allServers = [];
    private IReadOnlyList<McpServerConfig> _servers = [];
    private IReadOnlyList<McpScopedServer> _diskSources = [];
    private IReadOnlyList<string> _errors = [];
    private IReadOnlyList<McpConfigIssue> _issues = [];
    private bool _trustProjectConfig;
    private bool _lastProjectTrusted;
    private McpConfigStamp _lastStamp;
    private Task? _reaper;
    private bool _disposed;

    private McpManager(
        string? workspaceRoot,
        string? userHome,
        string? executionRoot,
        bool liveDisk,
        Func<McpServerConfig, IMcpTransport>? transportFactory,
        Func<bool>? projectTrusted = null,
        IReadOnlyList<McpServerConfig>? sessionServers = null)
    {
        _workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        _userHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHome);
        _executionRoot = string.IsNullOrWhiteSpace(executionRoot) ? null : Path.GetFullPath(executionRoot);
        _liveDisk = liveDisk;
        _transportFactory = transportFactory;
        _projectTrusted = projectTrusted;
        if (sessionServers is not null)
        {
            foreach (var config in sessionServers)
                _sessionOverrides[config.Name] = new SessionServer(config, Raw: null);
            ReconcileLocked([]);
        }
        else
        {
            RefreshDiskLocked([]);
        }
    }

    /// <summary>从 `~/.fumo/mcp.json` 与（受信任的）项目配置加载（静态快照）。</summary>
    public static McpManager Load(string? workspaceRoot, string? userHome = null) =>
        new(workspaceRoot, userHome, null, liveDisk: false, transportFactory: null);

    /// <summary>从 `~/.fumo/mcp.json` 与（受信任的）项目配置加载，并启用按服务器增量热同步。</summary>
    public static McpManager LoadLive(
        string? workspaceRoot,
        string? userHome = null,
        string? executionRoot = null,
        Func<McpServerConfig, IMcpTransport>? transportFactory = null,
        Func<bool>? projectTrusted = null) =>
        new(workspaceRoot, userHome, executionRoot, liveDisk: true, transportFactory, projectTrusted);

    /// <summary>测试/组合根可直接注入服务器列表（支持 <c>session</c> 作用域热增删改）。</summary>
    public static McpManager Create(
        IReadOnlyList<McpServerConfig> servers,
        string? userHome = null,
        Func<McpServerConfig, IMcpTransport>? transportFactory = null) =>
        new(null, userHome, null, liveDisk: false, transportFactory, sessionServers: servers);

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

    public async Task<IReadOnlyList<DynamicCapabilityEntry>> ListDynamicAsync(CancellationToken ct)
    {
        await SyncFromDiskIfChangedAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var effective = _allServers.ToDictionary(entry => entry.Config.Name, StringComparer.OrdinalIgnoreCase);
            var entries = new List<DynamicCapabilityEntry>();
            foreach (var source in _diskSources)
                AddServer(source.Config, source.Scope, canSave: false);
            foreach (var session in _sessionOverrides.Values)
            {
                if (session.RequiresProjectTrust && !_trustProjectConfig)
                    entries.Add(new(DynamicCapabilityKind.Mcp, session.Config.Name, "session", "blocked",
                        UntrustedProjectMessage, CanRemove: true));
                else
                    AddServer(session.Config, "session", canSave: session.Raw is { ValueKind: JsonValueKind.Object });
            }

            foreach (var issue in _issues)
                entries.Add(new(DynamicCapabilityKind.Mcp, issue.ServerName ?? "mcp.json", issue.Scope, "error",
                    issue.Detail, CanRemove: issue.ServerName is not null));
            if (_lastStamp.ProjectExists && !_trustProjectConfig)
                entries.Add(new(DynamicCapabilityKind.Mcp, "mcp.json", "project", "blocked", UntrustedProjectMessage));

            return entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Scope, StringComparer.Ordinal)
                .ToArray();

            void AddServer(McpServerConfig config, string scope, bool canSave)
            {
                string status;
                string? detail = null;
                if (effective.TryGetValue(config.Name, out var winner) && winner.Scope != scope)
                {
                    status = "shadowed";
                    detail = config.Enabled
                        ? $"当前会话优先使用 {winner.Scope} 作用域中的同名配置。"
                        : $"此条目已停用，且被 {winner.Scope} 作用域中的同名配置覆盖。";
                }
                else if (!config.Enabled)
                {
                    status = "disabled";
                }
                else if (_connections.GetValueOrDefault(config.Name)?.Client is { IsConnected: true })
                {
                    status = "connected";
                }
                else
                {
                    status = "idle";
                    detail = "等待调用时建立连接。";
                }
                entries.Add(new(DynamicCapabilityKind.Mcp, config.Name, scope, status, detail,
                    CanSave: canSave, CanRemove: McpConfigLoader.IsValidServerName(config.Name),
                    ProjectSaveBlockedReason: canSave && !_trustProjectConfig ? UntrustedProjectMessage : null));
            }
        }
    }

    public async Task<string> ManageDynamicAsync(DynamicCapabilityAction action, string name, string scope, CancellationToken ct)
    {
        if (!McpConfigLoader.IsValidServerName(name))
            throw new McpException("MCP 服务器名称无效。");
        if (scope is not ("session" or "project" or "global"))
            throw new McpException("MCP 作用域无效，请选择 session、project 或 global。");

        try
        {
            if (action == DynamicCapabilityAction.Remove)
            {
                await SyncFromDiskIfChangedAsync(ct).ConfigureAwait(false);
                return await RemoveServerAsync(name, scope, ct).ConfigureAwait(false);
            }

            var destination = action switch
            {
                DynamicCapabilityAction.SaveProject => "project",
                DynamicCapabilityAction.SaveGlobal => "global",
                _ => throw new McpException("不支持此 MCP 管理操作。")
            };
            if (scope != "session")
                throw new McpException("请从 session 作用域选择要保存的 MCP 服务器。");

            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            List<Connection> toDispose = [];
            try
            {
                SessionServer session;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    session = _sessionOverrides.GetValueOrDefault(name)
                        ?? throw new McpException($"session 作用域中不存在 MCP 服务器 '{name}'。");
                }
                if (session.Raw is not { ValueKind: JsonValueKind.Object } raw)
                    throw new McpException($"MCP 服务器 '{name}' 缺少原始 JSON 配置，无法保存。");

                var (anchor, path) = GetWritableConfig(destination);
                McpConfigLoader.AddServerToFile(anchor, path, session.Config.Name, raw);
                RefreshDiskLocked(toDispose);
                return $"已保存 MCP 服务器 {destination}:{session.Config.Name}。当前会话仍优先使用同名 session 条目。";
            }
            finally
            {
                _syncGate.Release();
                await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException ||
                                      error is InvalidOperationException and not ObjectDisposedException)
        {
            throw new McpException("无法修改 MCP 配置，请检查 mcp.json 的格式和文件权限。", inner: error);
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
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Connection> toDispose = [];
        try
        {
            lock (_gate)
                if (_disposed) return false;

            var stamp = McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
            var projectTrusted = IsCurrentProjectTrusted();
            if (stamp == _lastStamp && projectTrusted == _lastProjectTrusted &&
                (!projectTrusted || _workspaceRoot is null ||
                 McpConfigLoader.IsProjectConfigTrusted(_userHome) == _trustProjectConfig))
                return false;

            RefreshDiskLocked(toDispose, stamp, projectTrusted);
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
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_liveDisk) RefreshDiskLocked(toDispose);

            lock (_gate)
            {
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
            await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        }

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
        var raw = rawServerElement?.Clone();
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
                    _sessionOverrides[normalized.Name] = new SessionServer(normalized, raw);
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (raw is null)
                    throw new McpException("持久化写入需要原始服务器 JSON 对象。");
                var (anchor, path) = GetWritableConfig(scope);
                McpConfigLoader.UpsertServerInFile(anchor, path, normalized.Name, raw.Value);

                deferred = RefreshAfterWrite(normalized.Name, toDispose);
                lock (_gate)
                    shadowedBySession = _allServers.Any(entry => entry.Scope == "session" &&
                        StringComparer.OrdinalIgnoreCase.Equals(entry.Config.Name, normalized.Name));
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
                    if (!_sessionOverrides.Remove(name))
                        throw new McpException($"session 作用域中不存在 MCP 服务器 '{name}'。");
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var (anchor, path) = GetWritableConfig(scope);
                if (!McpConfigLoader.RemoveServerFromFile(anchor, path, name))
                    throw new McpException($"{scope} 作用域中不存在 MCP 服务器 '{name}'。");

                deferred = RefreshAfterWrite(name, toDispose);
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
                    var session = _sessionOverrides.GetValueOrDefault(name);
                    if (session is null && _diskServers.TryGetValue(name, out var disk))
                        session = new SessionServer(disk.Config, Raw: null, RequiresProjectTrust: disk.Scope == "project");
                    if (session is null)
                        throw new McpException($"未找到 MCP 服务器 '{name}'。");
                    if (session.RequiresProjectTrust && !CanWriteProject())
                        throw new UnauthorizedAccessException(UntrustedProjectMessage);

                    var prev = _connections.GetValueOrDefault(name);
                    var raw = session.Raw;
                    if (raw is { } original && session.Config.Enabled != enabled)
                    {
                        var node = JsonNode.Parse(original.GetRawText(), documentOptions: new JsonDocumentOptions
                        {
                            AllowTrailingCommas = true,
                            CommentHandling = JsonCommentHandling.Skip
                        })!.AsObject();
                        node["enabled"] = enabled;
                        raw = JsonSerializer.SerializeToElement(node);
                    }
                    _sessionOverrides[session.Config.Name] = session with
                    {
                        Config = session.Config with { Enabled = enabled },
                        Raw = raw
                    };
                    ReconcileLocked(toDispose);
                    deferred = prev is { Retired: true, InFlight: > 0 };
                }
            }
            else if (scope is "project" or "global")
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var (anchor, path) = GetWritableConfig(scope);
                if (!McpConfigLoader.ToggleServerInFile(anchor, path, name, enabled))
                    throw new McpException($"{scope} 作用域中不存在 MCP 服务器 '{name}'。");

                deferred = RefreshAfterWrite(name, toDispose);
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

    private bool IsCurrentProjectTrusted() => _projectTrusted?.Invoke() ?? true;

    private bool CanWriteProject() => IsCurrentProjectTrusted() && McpConfigLoader.IsProjectConfigTrusted(_userHome);

    private (string Anchor, string Path) GetWritableConfig(string scope)
    {
        if (scope == "global") return (_userHome, McpConfigLoader.UserConfigPath(_userHome));
        if (_workspaceRoot is null)
            throw new McpException("当前会话未绑定项目根目录，无法修改 project 作用域。");
        if (!CanWriteProject())
            throw new UnauthorizedAccessException(UntrustedProjectMessage);
        return (_workspaceRoot, McpConfigLoader.ProjectConfigPath(_workspaceRoot));
    }

    private bool RefreshAfterWrite(string name, List<Connection> toDispose)
    {
        Connection? previous;
        lock (_gate)
            previous = _connections.GetValueOrDefault(name);
        RefreshDiskLocked(toDispose);
        lock (_gate)
            return previous is { Retired: true, InFlight: > 0 };
    }

    // 调用者持有 _syncGate，或仍在构造管理器。
    private void RefreshDiskLocked(List<Connection> toDispose, McpConfigStamp? stamp = null, bool? projectTrusted = null)
    {
        var currentStamp = stamp ?? McpConfigLoader.ComputeStamp(_workspaceRoot, _userHome);
        var currentTrust = projectTrusted ?? IsCurrentProjectTrusted();
        var sources = McpConfigLoader.LoadSources(_workspaceRoot, _userHome, _executionRoot, currentTrust);
        lock (_gate)
        {
            _diskServers.Clear();
            foreach (var entry in sources.Servers)
                _diskServers[entry.Config.Name] = entry;
            _diskSources = sources.Servers;
            _trustProjectConfig = sources.TrustProjectConfig;
            _errors = sources.Errors;
            _issues = sources.Issues;
            _lastStamp = currentStamp;
            _lastProjectTrusted = currentTrust;
            ReconcileLocked(toDispose);
        }
    }

    private void ReconcileLocked(List<Connection> toDispose)
    {
        var merged = new Dictionary<string, McpScopedServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in _diskServers)
            merged[name] = entry;
        foreach (var (name, session) in _sessionOverrides)
        {
            if (!session.RequiresProjectTrust || _trustProjectConfig)
                merged[name] = new McpScopedServer(session.Config, "session");
        }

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
        await SyncFromDiskIfChangedAsync(cancellationToken).ConfigureAwait(false);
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
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                reaper = _reaper;
                foreach (var connection in _connections.Values)
                    RetireConnectionLocked(connection, toDispose);
                _connections.Clear();
            }
        }
        finally
        {
            _syncGate.Release();
        }
        _lifetime.Cancel();
        if (reaper is not null)
        {
            try { await reaper.ConfigureAwait(false); } catch { }
        }
        await DisposeConnectionsAsync(toDispose).ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
