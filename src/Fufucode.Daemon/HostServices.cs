using System.Collections.Concurrent;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Daemon;

/// <summary>宿主内各会话共用的服务。</summary>
internal sealed class HostServices(PersistentSessionManager manager, ExtensionRuntime extensions, HostResourcePool resources, HostLog log)
{
    public PersistentSessionManager Manager => manager;

    public ExtensionRuntime Extensions => extensions;

    public HostResourcePool Resources => resources;

    public HostLog Log => log;

    public ICredentialResolver Credentials => manager.Credentials;

    public SessionLaunches Launches { get; } = new();
}

/// <summary>
/// 打开会话的客户端带来的装载选项：工具进程环境（§8 第 6 条）与工作区检查点模式（客户端的启动参数）。
/// <see cref="Environment"/> 为 null 时继承宿主环境；<see cref="CheckpointsMode"/> 为 null 时按项目与全局设置。
/// </summary>
internal sealed record SessionLaunch(IReadOnlyDictionary<string, string>? Environment, string? CheckpointsMode)
{
    public static SessionLaunch? Of(IReadOnlyDictionary<string, string>? environment, string? checkpointsMode) =>
        environment is null && checkpointsMode is null ? null : new(environment is null ? null : Copy(environment), checkpointsMode);

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> source)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var copy = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in source)
            if (!string.IsNullOrEmpty(name)) copy[name] = value;
        return copy;
    }
}

/// <summary>
/// 各会话的装载选项，会话装载期间固定。新建会话时还不知道会话 ID，装载期间用 <see cref="Use"/> 把选项挂在当前异步流上，
/// 绑定内核（<see cref="PersistentSessionManager.BindKernel"/>）时按会话 ID 记下。
/// </summary>
internal sealed class SessionLaunches
{
    private readonly ConcurrentDictionary<string, SessionLaunch> _sessions = new(StringComparer.Ordinal);
    private readonly AsyncLocal<SessionLaunch?> _loading = new();

    /// <summary>装载期间生效；返回值释放后恢复。</summary>
    public IDisposable Use(SessionLaunch? launch)
    {
        var previous = _loading.Value;
        _loading.Value = launch;
        return new Restore(this, previous);
    }

    /// <summary>绑定内核时调用：正在装载它的客户端给的优先，否则沿用已记下的；都没有则按宿主默认。</summary>
    public SessionLaunch? Bind(string sessionId)
    {
        if (_loading.Value is { } loading) return _sessions[sessionId] = loading;
        return Of(sessionId);
    }

    public SessionLaunch? Of(string sessionId) => _sessions.TryGetValue(sessionId, out var known) ? known : null;

    /// <summary>会话卸载后忘掉；下次由打开它的客户端重新给。</summary>
    public void Forget(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private sealed class Restore(SessionLaunches owner, SessionLaunch? previous) : IDisposable
    {
        public void Dispose() => owner._loading.Value = previous;
    }
}
