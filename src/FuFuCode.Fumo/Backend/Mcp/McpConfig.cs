using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FuFuCode.Core.Backend;

/// <summary>MCP 服务器的认证方式。</summary>
public sealed record McpAuthConfig(
    string Type,
    string? TokenEnvironmentVariable = null,
    string? Token = null,
    string? GrantType = null,
    string? TokenUrl = null,
    string? AuthorizationUrl = null,
    string? ClientId = null,
    string? ClientSecret = null,
    IReadOnlyList<string>? Scopes = null,
    int? RedirectPort = null);

/// <summary>一个 MCP 服务器配置。</summary>
public sealed record McpServerConfig(
    string Name,
    string Transport,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? WorkingDirectory = null,
    string? Url = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    McpAuthConfig? Auth = null,
    bool Enabled = true,
    int TimeoutSeconds = 60,
    string ProtocolVersion = "2025-06-18");

/// <summary>带来源作用域（<c>session</c> / <c>project</c> / <c>global</c>）的 MCP 服务器配置。</summary>
public sealed record McpScopedServer(McpServerConfig Config, string Scope);

/// <summary>磁盘 MCP 配置加载快照（含停用项、信任开关与解析错误）。</summary>
public sealed record McpConfigSnapshot(
    IReadOnlyList<McpScopedServer> AllServers,
    bool TrustProjectConfig,
    IReadOnlyList<string> Errors);

internal sealed record McpConfigIssue(string Scope, string? ServerName, string Detail);

internal sealed record McpConfigSources(
    IReadOnlyList<McpScopedServer> Servers,
    bool TrustProjectConfig,
    IReadOnlyList<string> Errors,
    IReadOnlyList<McpConfigIssue> Issues);

/// <summary>用户级与项目级 <c>mcp.json</c> 的轻量 stat 印记。</summary>
public readonly record struct McpConfigStamp(
    bool UserExists,
    long UserLength,
    long UserTicks,
    bool ProjectExists,
    long ProjectLength,
    long ProjectTicks);

/// <summary>MCP 工具描述（inputSchema 保留原始 JSON 文本，按需给模型）。</summary>
public sealed record McpToolInfo(string Name, string Description, string InputSchemaJson);

/// <summary>MCP 工具调用结果。</summary>
public sealed record McpCallResult(bool Success, string Content);

/// <summary>
/// MCP 配置加载与原子写入：用户级 + 项目级。项目级服务器默认不加载，除非用户配置里
/// 显式设置 <c>trustProjectConfig: true</c>（避免克隆仓库即执行任意命令；模型永远不能修改此开关）。
/// </summary>
public static class McpConfigLoader
{
    private static readonly Regex ValidServerName = new("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object WriteGate = new();

    public static string UserConfigPath(string userHome) =>
        Path.Combine(userHome, ".fumo", "mcp.json");

    public static string ProjectConfigPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, ".fumo", "mcp.json");

    public static bool IsValidServerName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        ValidServerName.IsMatch(name) &&
        !name.Contains("..", StringComparison.Ordinal);

    /// <summary>轻量读取用户级与项目级 <c>mcp.json</c> 的存在性、长度与 mtime，不读文件内容。</summary>
    public static McpConfigStamp ComputeStamp(string? workspaceRoot, string? userHome = null)
    {
        var resolvedHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        var (ue, ul, ut) = StatFile(UserConfigPath(resolvedHome));
        var (pe, pl, pt) = string.IsNullOrWhiteSpace(workspaceRoot)
            ? (false, 0L, 0L)
            : StatFile(ProjectConfigPath(workspaceRoot));
        return new McpConfigStamp(ue, ul, ut, pe, pl, pt);
    }

    private static (bool Exists, long Length, long Ticks) StatFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return (false, 0, 0);
            var info = new FileInfo(path);
            return (true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            return (false, -1, -1);
        }
    }

    /// <summary>仅读取用户配置中的 <c>trustProjectConfig</c> 标志。</summary>
    public static bool IsProjectConfigTrusted(string? userHome = null)
    {
        var resolvedHome = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        var userPath = UserConfigPath(resolvedHome);
        if (!File.Exists(userPath)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(userPath), ReadOptions);
            return ReadProjectTrust(document.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>加载并合并已启用配置；同名服务器项目级覆盖用户级。</summary>
    public static IReadOnlyList<McpServerConfig> Load(string? workspaceRoot, string? userHome = null, string? executionRoot = null) =>
        LoadDetailed(workspaceRoot, userHome, executionRoot)
            .AllServers
            .Where(entry => entry.Config.Enabled)
            .Select(entry => entry.Config)
            .ToArray();

    /// <summary>加载并合并完整快照（含已停用服务器、来源作用域、<c>trustProjectConfig</c> 与解析错误）。</summary>
    public static McpConfigSnapshot LoadDetailed(string? workspaceRoot, string? userHome = null, string? executionRoot = null)
    {
        var sources = LoadSources(workspaceRoot, userHome, executionRoot, projectTrusted: true);
        var ordered = sources.Servers
            .GroupBy(entry => entry.Config.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .OrderBy(entry => entry.Config.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new McpConfigSnapshot(ordered, sources.TrustProjectConfig, sources.Errors);
    }

    internal static McpConfigSources LoadSources(
        string? workspaceRoot, string? userHome, string? executionRoot, bool projectTrusted)
    {
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var entries = new List<McpScopedServer>();
        var errors = new List<string>();
        var issues = new List<McpConfigIssue>();
        var trustProject = LoadScope(UserConfigPath(userHome), "global") && projectTrusted;
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && trustProject)
            LoadScope(ProjectConfigPath(workspaceRoot), "project");
        return new McpConfigSources(entries, trustProject, errors, issues);

        bool LoadScope(string path, string scope)
        {
            if (!File.Exists(path)) return false;
            var (servers, trust, parseErrors) = Parse(path, scope, issues);
            errors.AddRange(parseErrors);
            foreach (var server in servers.GroupBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
                         .Select(group => group.Last()))
            {
                try
                {
                    var normalized = scope != "project" || executionRoot is null
                        ? server
                        : server with
                        {
                            WorkingDirectory = string.IsNullOrEmpty(server.WorkingDirectory)
                                ? executionRoot
                                : Path.GetFullPath(server.WorkingDirectory, executionRoot)
                        };
                    entries.Add(new McpScopedServer(normalized, scope));
                }
                catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
                {
                    errors.Add($"{path}: 服务器 '{server.Name}' 的工作目录无效。");
                    AddIssue(scope, issues, server.Name, "服务器工作目录无效。");
                }
            }
            return trust;
        }
    }

    /// <summary>解析单个配置文件；返回服务器、项目信任开关与错误列表。</summary>
    public static (IReadOnlyList<McpServerConfig> Servers, bool TrustProjectConfig,
        IReadOnlyList<string> Errors) Parse(string path) => Parse(path, string.Empty, null);

    private static (IReadOnlyList<McpServerConfig> Servers, bool TrustProjectConfig,
        IReadOnlyList<string> Errors) Parse(string path, string scope, List<McpConfigIssue>? issues)
    {
        var servers = new List<McpServerConfig>();
        var errors = new List<string>();
        var trustProject = false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), ReadOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{path}: 顶层必须是 JSON 对象。");
                AddIssue(scope, issues, null, "配置文件的顶层必须是 JSON 对象。");
                return (servers, false, errors);
            }

            trustProject = ReadProjectTrust(root);
            if (!root.TryGetProperty("servers", out var serversElement))
                return (servers, trustProject, errors);
            if (serversElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{path}: 'servers' 必须是 JSON 对象。");
                AddIssue(scope, issues, null, "配置文件中的 servers 必须是 JSON 对象。");
                return (servers, trustProject, errors);
            }

            foreach (var entry in serversElement.EnumerateObject())
            {
                try
                {
                    var server = ParseServer(entry.Name, entry.Value, path);
                    if (server is not null) servers.Add(server);
                }
                catch (Exception error)
                {
                    errors.Add($"{path}: 服务器 '{entry.Name}' 配置无效：{error.Message}");
                    AddIssue(scope, issues, entry.Name, "服务器配置无效，请检查 mcp.json 中的配置。");
                }
            }
        }
        catch (Exception error)
        {
            errors.Add($"{path}: {error.Message}");
            var detail = error is JsonException json
                ? $"JSON 格式错误（第 {json.LineNumber + 1} 行）。"
                : "无法读取 MCP 配置文件，请检查文件权限。";
            AddIssue(scope, issues, null, detail);
        }

        return (servers, trustProject, errors);
    }

    private static bool ReadProjectTrust(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("trustProjectConfig", out var trust) && trust.ValueKind == JsonValueKind.True;

    private static void AddIssue(string scope, List<McpConfigIssue>? issues, string? name, string detail) =>
        issues?.Add(new McpConfigIssue(scope, IsValidServerName(name) ? name : null, detail));

    /// <summary>解析并校验单个服务器配置对象（供 <c>mcp(action=upsert_server)</c> 与文件加载复用）。</summary>
    public static McpServerConfig ParseServerElement(string name, JsonElement element)
    {
        if (!IsValidServerName(name))
            throw new InvalidDataException("服务器名称无效：须匹配 ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$ 且不能包含 '..'。");
        return ParseServer(name, element, "runtime")!;
    }

    /// <summary>生成规范化配置指纹，供按服务器增量 diff 复用未改动连接。</summary>
    public static string ConfigFingerprint(McpServerConfig config)
    {
        var payload = new
        {
            name = config.Name.ToLowerInvariant(),
            transport = config.Transport,
            command = config.Command,
            args = config.Args,
            env = config.Env?.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new[] { kv.Key.ToLowerInvariant(), kv.Value }).ToArray(),
            cwd = config.WorkingDirectory,
            url = config.Url,
            headers = config.Headers?.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new[] { kv.Key.ToLowerInvariant(), kv.Value }).ToArray(),
            auth = config.Auth is null
                ? null
                : new
                {
                    config.Auth.Type,
                    config.Auth.TokenEnvironmentVariable,
                    config.Auth.Token,
                    config.Auth.GrantType,
                    config.Auth.TokenUrl,
                    config.Auth.AuthorizationUrl,
                    config.Auth.ClientId,
                    config.Auth.ClientSecret,
                    scopes = config.Auth.Scopes,
                    config.Auth.RedirectPort
                },
            enabled = config.Enabled,
            timeout = config.TimeoutSeconds,
            protocol = config.ProtocolVersion
        };
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>生成脱敏摘要：不输出 token、clientSecret、header 值、env 值或 URL 查询串。</summary>
    public static string RedactServerSummary(McpServerConfig config)
    {
        var parts = new List<string>();
        if (string.Equals(config.Transport, "http", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(config.Url, UriKind.Absolute, out var uri))
                parts.Add(uri.GetLeftPart(UriPartial.Path));
            else if (!string.IsNullOrWhiteSpace(config.Url))
                parts.Add("(invalid-url)");
        }
        else if (!string.IsNullOrWhiteSpace(config.Command))
        {
            var argCount = config.Args?.Count ?? 0;
            parts.Add(argCount > 0 ? $"{config.Command} ({argCount} args)" : config.Command);
        }

        if (config.Auth is { } auth)
        {
            var authDesc = auth.Type switch
            {
                "bearer" when !string.IsNullOrWhiteSpace(auth.TokenEnvironmentVariable) => $"auth=bearer(env:{auth.TokenEnvironmentVariable})",
                "bearer" => "auth=bearer([REDACTED])",
                "oauth" => $"auth=oauth({auth.GrantType ?? "authorization_code"})",
                _ => $"auth={auth.Type}"
            };
            parts.Add(authDesc);
        }

        if (config.Headers is { Count: > 0 } headers)
            parts.Add("headers=[" + string.Join(", ", headers.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)) + "]");

        if (config.Env is { Count: > 0 } env)
            parts.Add("env=[" + string.Join(", ", env.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)) + "]");

        return string.Join(" · ", parts);
    }

    /// <summary>原子写入或更新单个服务器配置；严格保留既有 <c>trustProjectConfig</c> 与其它条目。</summary>
    public static void UpsertServerInFile(string anchorDir, string filePath, string name, JsonElement rawServerObject) =>
        WriteServerInFile(anchorDir, filePath, name, rawServerObject, overwrite: true);

    internal static void AddServerToFile(string anchorDir, string filePath, string name, JsonElement rawServerObject) =>
        WriteServerInFile(anchorDir, filePath, name, rawServerObject, overwrite: false);

    private static void WriteServerInFile(
        string anchorDir, string filePath, string name, JsonElement rawServerObject, bool overwrite)
    {
        if (!IsValidServerName(name))
            throw new InvalidDataException("服务器名称无效。");
        if (rawServerObject.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("服务器配置必须是 JSON 对象。");
        if (rawServerObject.TryGetProperty("trustProjectConfig", out _))
            throw new UnauthorizedAccessException("模型不能修改 trustProjectConfig；请由人类在 ~/.fumo/mcp.json 中手动配置。");

        lock (WriteGate)
        {
            EnsureSafeConfigPath(anchorDir, filePath);
            var root = LoadMutableRoot(filePath);
            var servers = EnsureServersObject(root);
            if (!overwrite && FindServerKey(servers, name) is not null)
                throw new McpException($"目标作用域已存在同名 MCP 服务器 '{name}'，请先移除该条目再保存。");

            var node = JsonNode.Parse(rawServerObject.GetRawText(), documentOptions: ReadOptions) as JsonObject
                       ?? throw new InvalidDataException("服务器配置必须是 JSON 对象。");
            RemoveCaseInsensitive(servers, name);
            servers[name] = node;
            WriteAtomic(filePath, root);
        }
    }

    /// <summary>原子移除单个服务器配置；保留既有 <c>trustProjectConfig</c> 与其它条目。</summary>
    public static bool RemoveServerFromFile(string anchorDir, string filePath, string name)
    {
        if (!IsValidServerName(name))
            throw new InvalidDataException("服务器名称无效。");
        lock (WriteGate)
        {
            if (!File.Exists(filePath)) return false;
            EnsureSafeConfigPath(anchorDir, filePath);
            var root = LoadMutableRoot(filePath);
            if (root["servers"] is not JsonObject servers) return false;
            if (!RemoveCaseInsensitive(servers, name)) return false;
            WriteAtomic(filePath, root);
            return true;
        }
    }

    /// <summary>原子切换单个服务器的 <c>enabled</c> 标志；保留既有 <c>trustProjectConfig</c> 与原始占位符。</summary>
    public static bool ToggleServerInFile(string anchorDir, string filePath, string name, bool enabled)
    {
        if (!IsValidServerName(name))
            throw new InvalidDataException("服务器名称无效。");
        lock (WriteGate)
        {
            if (!File.Exists(filePath)) return false;
            EnsureSafeConfigPath(anchorDir, filePath);
            var root = LoadMutableRoot(filePath);
            if (root["servers"] is not JsonObject servers) return false;
            var matchedKey = FindServerKey(servers, name);
            if (matchedKey is null || servers[matchedKey] is not JsonObject entry) return false;
            entry["enabled"] = enabled;
            WriteAtomic(filePath, root);
            return true;
        }
    }

    private static JsonObject LoadMutableRoot(string filePath)
    {
        if (!File.Exists(filePath)) return new JsonObject();
        var raw = File.ReadAllText(filePath);
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        var parsed = JsonNode.Parse(raw, documentOptions: ReadOptions);
        return parsed as JsonObject ?? throw new InvalidDataException($"{filePath}: 顶层必须是 JSON 对象。");
    }

    private static JsonObject EnsureServersObject(JsonObject root)
    {
        if (root["servers"] is JsonObject existing) return existing;
        if (root["servers"] is not null)
            throw new InvalidDataException("现有 mcp.json 的 'servers' 字段不是 JSON 对象，拒绝覆盖。");
        var created = new JsonObject();
        root["servers"] = created;
        return created;
    }

    private static string? FindServerKey(JsonObject servers, string name) =>
        servers.Select(kv => kv.Key).FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    private static bool RemoveCaseInsensitive(JsonObject obj, string name)
    {
        var keys = obj.Select(kv => kv.Key)
            .Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var key in keys) obj.Remove(key);
        return keys.Length > 0;
    }

    private static void EnsureSafeConfigPath(string anchorDir, string filePath)
    {
        var fullAnchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchorDir));
        var fullFile = Path.GetFullPath(filePath);
        var relative = Path.GetRelativePath(fullAnchor, fullFile);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException($"MCP 配置路径越出基准目录：{filePath}");

        var current = fullAnchor;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("MCP 配置路径不接受符号链接或联接点：" + current);
        }
    }

    private static void WriteAtomic(string filePath, JsonObject root)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            .GetBytes(root.ToJsonString(WriteOptions) + "\n");
        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static McpServerConfig? ParseServer(string name, JsonElement element, string source)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("服务器必须是对象。");
        var transport = String(element, "transport") ?? (Has(element, "url") ? "http" : "stdio");
        if (transport is not ("stdio" or "http"))
            throw new InvalidDataException($"不支持的传输方式 '{transport}'（仅支持 stdio / http）。");
        var enabled = !element.TryGetProperty("enabled", out var enabledElement) ||
                      enabledElement.ValueKind != JsonValueKind.False;
        var timeout = element.TryGetProperty("timeoutSeconds", out var timeoutElement) &&
                      timeoutElement.TryGetInt32(out var requested) && requested > 0
            ? Math.Clamp(requested, 1, 600)
            : 60;

        var command = String(element, "command");
        var url = String(element, "url");
        if (transport == "stdio" && string.IsNullOrWhiteSpace(command)) throw new InvalidDataException("stdio 服务器缺少 command。");
        if (transport == "http")
        {
            if (string.IsNullOrWhiteSpace(url)) throw new InvalidDataException("http 服务器缺少 url。");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidDataException($"http 服务器 url 无效：'{url}'。");
        }

        return new McpServerConfig(
            name,
            transport,
            command,
            StringArray(element, "args"),
            StringMap(element, "env"),
            String(element, "cwd"),
            url,
            StringMap(element, "headers"),
            ParseAuth(element, source),
            enabled,
            timeout,
            String(element, "protocolVersion") ?? "2025-06-18");
    }

    private static McpAuthConfig? ParseAuth(JsonElement element, string source)
    {
        if (!element.TryGetProperty("auth", out var auth) || auth.ValueKind != JsonValueKind.Object) return null;
        var type = String(auth, "type");
        if (string.IsNullOrWhiteSpace(type)) return null;

        return type switch
        {
            "bearer" => new McpAuthConfig("bearer",
                TokenEnvironmentVariable: String(auth, "tokenEnv"),
                Token: String(auth, "token")),
            "oauth" => new McpAuthConfig("oauth",
                GrantType: String(auth, "grant") ?? "authorization_code",
                TokenUrl: String(auth, "tokenUrl"),
                AuthorizationUrl: String(auth, "authorizationUrl"),
                ClientId: String(auth, "clientId"),
                ClientSecret: String(auth, "clientSecret"),
                Scopes: StringArray(auth, "scopes"),
                RedirectPort: auth.TryGetProperty("redirectPort", out var port) && port.TryGetInt32(out var value)
                    ? value
                    : null),
            _ => throw new InvalidDataException($"不支持的认证类型 '{type}'。")
        };
    }

    private static bool Has(JsonElement element, string name) => element.TryGetProperty(name, out _);

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string>? StringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return null;
        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToArray();
    }

    private static IReadOnlyDictionary<string, string>? StringMap(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
            map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? ExpandEnvironment(property.Value.GetString() ?? string.Empty)
                : property.Value.GetRawText();
        return map;
    }

    /// <summary>展开 `${VAR}`；变量不存在时保留空串，避免把字面量误当凭据。</summary>
    private static string ExpandEnvironment(string value)
    {
        if (!value.Contains("${", StringComparison.Ordinal)) return value;
        return Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}",
            match => Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? string.Empty);
    }
}
