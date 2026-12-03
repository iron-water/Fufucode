using System.Security.Cryptography;
using System.Text;

namespace Fufucode.Core;

/// <summary>Product-owned paths. Tests may supply an isolated root.</summary>
public sealed class AppDataLayout
{
    /// <summary>
    /// 数据根目录的环境变量覆盖。实验性测试安装包用它指向自己的数据根
    /// （<c>%LOCALAPPDATA%\FufucodeTest</c>），从而与正式安装的会话/设置互不覆盖。
    /// 显式传入 <c>root</c> 时优先于环境变量。
    /// </summary>
    public const string RootEnvironmentVariable = FumoDataRoot.EnvironmentVariable;

    public AppDataLayout(string? root = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot());
    }

    /// <summary>未显式指定时的数据根：环境变量覆盖 → <c>%LOCALAPPDATA%\Fufucode</c>。</summary>
    public static string DefaultRoot() => FumoDataRoot.Default();

    public string Root { get; }
    public string WorkspaceRoot => Backend.WorkspacePool.For(Root).Root;
    public string RuntimeDirectory => Path.Combine(Root, "runtime");
    /// <summary>后端无关的代理配置目录（FUMO 与后端插件共用）。</summary>
    public string AgentDirectory => Path.Combine(Root, "agent");

    /// <summary>历史 Pi 代理目录：只读兼容，用于迁移前数据与旧配置。</summary>
    public string LegacyPiAgentDirectory => Path.Combine(Root, "pi-agent");
    public string SessionsDirectory => Path.Combine(Root, "sessions");
    public string DatabasePath => Path.Combine(Root, "desktop.db");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string ExportsDirectory => Path.Combine(Root, "exports");
    public string PluginsDirectory => Path.Combine(Root, "plugins");
    public string PluginDirectory(string pluginId) => Path.Combine(PluginsDirectory, pluginId);
    public string PluginStagingDirectory(string pluginId) => Path.Combine(PluginsDirectory, ".staging", pluginId);
    public string ProjectSessionsDirectory(string projectId) => Path.Combine(SessionsDirectory, projectId);
    public string UpdatesDirectory => Path.Combine(Root, "updates");
    public string UpdateStagingDirectory(string version) => Path.Combine(UpdatesDirectory, ".staging", version);
    public string UpdateBackupDirectory => Path.Combine(UpdatesDirectory, "backup");

    public void EnsureCreated()
    {
        foreach (var path in new[] { Root, RuntimeDirectory, AgentDirectory,
            SessionsDirectory, LogsDirectory, ExportsDirectory, PluginsDirectory, UpdatesDirectory }) Directory.CreateDirectory(path);
    }

    public static string NormalizeProjectPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        return full;
    }

    internal static string PathKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    public static bool IsUnderDirectory(string path, string directory)
    {
        var full = Path.GetFullPath(path);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}

/// <summary>An OS file-share lease prevents two Fufucode processes from writing one external-backend session.</summary>
public sealed class SessionLease : IDisposable
{
    private readonly FileStream? _stream;
    private SessionLease(FileStream? stream) => _stream = stream;

    /// <summary>
    /// Shared cooperative lease for native FUMO sessions: multiple clients (App + FUI) may keep the
    /// same session open while active writes are serialized by <see cref="SessionTurnLock"/>.
    /// </summary>
    public static SessionLease Shared(string directory, string id) => Open(directory, id, shared: true);

    public static SessionLease Acquire(string sessionDirectory, string sessionId) => Open(sessionDirectory, sessionId, shared: false);

    private static SessionLease Open(string sessionDirectory, string sessionId, bool shared)
    {
        if (sessionId.Length == 0 || sessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-'))
            throw new ArgumentException("Invalid session ID.", nameof(sessionId));
        var lockDirectory = Path.Combine(sessionDirectory, ".locks");
        Directory.CreateDirectory(lockDirectory);
        // Hash the ID to avoid special Windows device names and case aliases in lock file names.
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.ToUpperInvariant())));
        try
        {
            return new SessionLease(new FileStream(Path.Combine(lockDirectory, name + ".lock"),
                FileMode.OpenOrCreate, shared ? FileAccess.Read : FileAccess.ReadWrite, shared ? FileShare.Read : FileShare.None));
        }
        catch (IOException error)
        {
            throw new InvalidOperationException("This session is already owned by another process.", error);
        }
    }

    public void Dispose() => _stream?.Dispose();
}

/// <summary>
/// Turn-scoped cross-process write lock for shared native FUMO sessions.
/// Held only while a client is actively running a turn or compacting history so Desktop App and FUI
/// can keep the same session open concurrently without racing on disk writes.
/// </summary>
public sealed class SessionTurnLock : IDisposable
{
    private readonly FileStream _stream;
    private readonly FileStream _owner;
    private SessionTurnLock(FileStream stream, FileStream owner) => (_stream, _owner) = (stream, owner);

    private static string LockPath(string sessionDirectory, string sessionId)
    {
        var lockDirectory = Path.Combine(sessionDirectory, ".locks");
        Directory.CreateDirectory(lockDirectory);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.ToUpperInvariant())));
        return Path.Combine(lockDirectory, name + ".turn.lock");
    }

    public static bool TryAcquire(string sessionDirectory, string sessionId, string clientName,
        out SessionTurnLock? turnLock, out string? holderInfo)
    {
        turnLock = null;
        holderInfo = null;
        if (string.IsNullOrWhiteSpace(sessionDirectory) || string.IsNullOrWhiteSpace(sessionId))
            return false;
        var path = LockPath(sessionDirectory, sessionId);
        FileStream stream;
        try
        {
            // Unix 上 FileShare.Read 只取得共享锁，阻止不了第二个写者。锁文件只作互斥，不在释放时删除。
            stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            holderInfo = TryReadHolder(path);
            return false;
        }

        FileStream? owner = null;
        try
        {
            // 诊断信息独立可读；写完才交出锁，释放时先撤掉信息，再放行下一位写者。
            owner = new FileStream(path + ".owner", FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete,
                4096, FileOptions.DeleteOnClose);
            owner.Write(Encoding.UTF8.GetBytes($"{clientName}|pid={Environment.ProcessId}|{DateTimeOffset.UtcNow:O}"));
            owner.Flush();
            turnLock = new SessionTurnLock(stream, owner);
            return true;
        }
        catch
        {
            try { owner?.Dispose(); } finally { stream.Dispose(); }
            throw;
        }
    }

    public static bool IsBusy(string sessionDirectory, string sessionId, out string? holderInfo)
    {
        holderInfo = null;
        if (string.IsNullOrWhiteSpace(sessionDirectory) || string.IsNullOrWhiteSpace(sessionId))
            return false;
        var path = LockPath(sessionDirectory, sessionId);
        if (!File.Exists(path)) return false;
        try
        {
            // 探针与其他探针兼容，但遇到真正的独占写者仍会失败。
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return false;
        }
        catch (IOException)
        {
            holderInfo = TryReadHolder(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string? TryReadHolder(string path)
    {
        try
        {
            using var reader = new FileStream(path + ".owner", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(reader, Encoding.UTF8);
            var text = sr.ReadToEnd().Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        try { _owner.Dispose(); } finally { _stream.Dispose(); }
    }
}
