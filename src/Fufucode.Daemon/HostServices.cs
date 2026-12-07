using System.Collections.Concurrent;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Daemon;

/// <summary>宿主内各会话共用的服务。</summary>
internal sealed class HostServices(PersistentSessionManager manager, HostLog log)
{
    public PersistentSessionManager Manager => manager;

    public HostLog Log => log;

    public ICredentialResolver Credentials => manager.Credentials;

    public SessionEnvironments Environments { get; } = new();
}

/// <summary>
/// 会话工具进程使用的环境（§8 第 6 条）：取打开该会话的客户端的环境，会话装载期间固定。
/// 新建会话时还不知道会话 ID，装载期间用 <see cref="Use"/> 把环境挂在当前异步流上，
/// 绑定内核（<see cref="PersistentSessionManager.BindKernel"/>）时按会话 ID 记下。
/// </summary>
internal sealed class SessionEnvironments
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _sessions = new(StringComparer.Ordinal);
    private readonly AsyncLocal<IReadOnlyDictionary<string, string>?> _loading = new();

    /// <summary>装载期间生效；返回值释放后恢复。</summary>
    public IDisposable Use(IReadOnlyDictionary<string, string>? environment)
    {
        var previous = _loading.Value;
        _loading.Value = environment is null ? null : Copy(environment);
        return new Restore(this, previous);
    }

    /// <summary>绑定内核时调用：正在装载它的客户端给的优先，否则沿用已记下的；都没有则继承宿主环境。</summary>
    public IReadOnlyDictionary<string, string>? Bind(string sessionId)
    {
        if (_loading.Value is { } loading) return _sessions[sessionId] = loading;
        return Of(sessionId);
    }

    public IReadOnlyDictionary<string, string>? Of(string sessionId) =>
        _sessions.TryGetValue(sessionId, out var known) ? known : null;

    /// <summary>会话卸载后忘掉；下次由打开它的客户端重新给。</summary>
    public void Forget(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> source)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var copy = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in source)
            if (!string.IsNullOrEmpty(name)) copy[name] = value;
        return copy;
    }

    private sealed class Restore(SessionEnvironments owner, IReadOnlyDictionary<string, string>? previous) : IDisposable
    {
        public void Dispose() => owner._loading.Value = previous;
    }
}
