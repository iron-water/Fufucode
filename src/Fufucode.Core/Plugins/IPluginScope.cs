using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Plugins;

/// <summary>
/// 可逆插件激活作用域（Cordis Fiber 风格）：插件与宿主视图适配器只向作用域登记贡献或清理回调；
/// 激活失败回滚或停用卸载时，作用域按后进先出（LIFO）顺序自动撤回全部副作用。
/// </summary>
public interface IPluginScope : IAsyncDisposable
{
    PluginPackageContext Context { get; }
    void Provide<T>(T value) where T : class;
    void On<T>(Func<T, CancellationToken, ValueTask> handler) where T : notnull;
    void AddTools(IPluginToolHandler handler);
    void AddPromptSection(Func<string?> provider);
    void AddSettingsSection(PluginSettingsSection section);
    void AddDataPanel(PluginDataPanel panel);
    void AddPage(PluginPageContribution page);
    void AddContent(PluginContentContribution content);
    void AddComposer(PluginComposerContribution composer);
    void AddSkin(PluginSkinContribution skin);
    void SetSpeechService(ISpeechService service);
    void OnDispose(Action cleanup);
    void OnDisposeAsync(Func<ValueTask> cleanup);
}

/// <summary><see cref="IPluginScope"/> 的标准可逆作用域实现。</summary>
public sealed class PluginScope : IPluginScope
{
    private readonly PluginToolRegistry? _toolRegistry;
    private readonly Func<PluginPageContribution, PluginPageContribution?>? _registerPage;
    private readonly Action<PluginPageContribution>? _unregisterPage;
    private readonly Action<PluginComposerContribution>? _registerComposer;
    private readonly Action<PluginComposerContribution>? _unregisterComposer;

    private readonly object _gate = new();
    private readonly List<Func<ValueTask>> _disposers = [];
    private readonly List<IPluginToolHandler> _handlers = [];
    private PluginPageContribution? _pageContribution;
    private PluginComposerContribution? _composerContribution;
    private int _settingsCount;
    private int _dataPanelCount;
    private int _disposed;

    internal PluginScope(
        PluginPackageContext context,
        PluginToolRegistry? toolRegistry = null,
        Func<PluginPageContribution, PluginPageContribution?>? registerPage = null,
        Action<PluginPageContribution>? unregisterPage = null,
        Action<PluginComposerContribution>? registerComposer = null,
        Action<PluginComposerContribution>? unregisterComposer = null)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        _toolRegistry = toolRegistry;
        _registerPage = registerPage;
        _unregisterPage = unregisterPage;
        _registerComposer = registerComposer;
        _unregisterComposer = unregisterComposer;
    }

    public static PluginScope CreateStandalone(PluginPackageContext context, PluginToolRegistry? tools = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new PluginScope(context, tools);
    }

    public PluginPackageContext Context { get; }
    public void Provide<T>(T value) where T : class
    {
        ThrowIfDisposed();
        if (Context.Lifetime is { } life) life.Provide(value);
        else OnDisposeAsync((Context.Services ?? throw new InvalidOperationException("宿主未提供服务注册表。")).Provide(value).DisposeAsync);
    }
    public void On<T>(Func<T, CancellationToken, ValueTask> handler) where T : notnull
    {
        ThrowIfDisposed();
        OnDisposeAsync((Context.Services ?? throw new InvalidOperationException("宿主未提供事件总线。")).Events.On(handler).DisposeAsync);
    }

    public IPluginToolHandler? Handler
    {
        get { lock (_gate) return _handlers.Count > 0 ? _handlers[^1] : null; }
    }

    public int ToolCount
    {
        get { lock (_gate) return _handlers.Sum(h => h.Registrations.Count); }
    }

    public bool HasPageContribution
    {
        get { lock (_gate) return _pageContribution is not null; }
    }

    public bool HasComposerContribution
    {
        get { lock (_gate) return _composerContribution is not null; }
    }

    public bool HasSettingsSection
    {
        get { lock (_gate) return _settingsCount > 0; }
    }

    public bool HasDataPanel
    {
        get { lock (_gate) return _dataPanelCount > 0; }
    }

    public void AddTools(IPluginToolHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfDisposed();

        _toolRegistry?.Register(handler);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                _toolRegistry?.Unregister(handler);
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _handlers.Add(handler);
            _disposers.Add(() =>
            {
                _toolRegistry?.Unregister(handler);
                lock (_gate) _handlers.Remove(handler);
                return ValueTask.CompletedTask;
            });
        }
    }

    public void AddPromptSection(Func<string?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ThrowIfDisposed();

        var registration = PluginPromptRegistry.Register(Context.PluginId, provider);
        PushDisposerLocked(
            () => { registration.Dispose(); return ValueTask.CompletedTask; },
            onRejected: registration.Dispose);
    }

    public void AddSettingsSection(PluginSettingsSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        ThrowIfDisposed();

        var registration = PluginSettingsRegistry.RegisterScoped(Context.PluginId, section);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                registration.Dispose();
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _settingsCount++;
            _disposers.Add(() =>
            {
                registration.Dispose();
                lock (_gate) _settingsCount = Math.Max(0, _settingsCount - 1);
                return ValueTask.CompletedTask;
            });
        }
    }

    public void AddDataPanel(PluginDataPanel panel)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ThrowIfDisposed();

        var registration = PluginDataPanelRegistry.RegisterScoped(Context.PluginId, panel);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                registration.Dispose();
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _dataPanelCount++;
            _disposers.Add(() =>
            {
                registration.Dispose();
                lock (_gate) _dataPanelCount = Math.Max(0, _dataPanelCount - 1);
                return ValueTask.CompletedTask;
            });
        }
    }

    public void AddPage(PluginPageContribution page)
    {
        ArgumentNullException.ThrowIfNull(page);
        ThrowIfDisposed();

        var registered = _registerPage is not null ? _registerPage(page) : page;
        if (registered is null) return;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                _unregisterPage?.Invoke(registered);
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _pageContribution = registered;
            _disposers.Add(() =>
            {
                _unregisterPage?.Invoke(registered);
                lock (_gate)
                {
                    if (ReferenceEquals(_pageContribution, registered))
                        _pageContribution = null;
                }
                return ValueTask.CompletedTask;
            });
        }
    }

    public void AddContent(PluginContentContribution content)
    {
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfDisposed();

        var registration = PluginContentRegistry.RegisterScoped(Context.PluginId, content);
        PushDisposerLocked(
            () => { registration.Dispose(); return ValueTask.CompletedTask; },
            onRejected: registration.Dispose);
    }

    public void AddComposer(PluginComposerContribution composer)
    {
        ArgumentNullException.ThrowIfNull(composer);
        ThrowIfDisposed();

        _registerComposer?.Invoke(composer);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                _unregisterComposer?.Invoke(composer);
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _composerContribution = composer;
            _disposers.Add(() =>
            {
                _unregisterComposer?.Invoke(composer);
                lock (_gate)
                {
                    if (ReferenceEquals(_composerContribution, composer))
                        _composerContribution = null;
                }
                return ValueTask.CompletedTask;
            });
        }
    }

    public void AddSkin(PluginSkinContribution skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        ThrowIfDisposed();

        var registration = PluginSkinRegistry.RegisterScoped(Context.PluginId, skin);
        PushDisposerLocked(
            () => { registration.Dispose(); return ValueTask.CompletedTask; },
            onRejected: registration.Dispose);
    }

    public void SetSpeechService(ISpeechService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        ThrowIfDisposed();

        PluginPackageManager.ActiveSpeechService = service;
        PushDisposerLocked(
            () =>
            {
                if (ReferenceEquals(PluginPackageManager.ActiveSpeechService, service))
                    PluginPackageManager.ActiveSpeechService = null;
                return ValueTask.CompletedTask;
            },
            onRejected: () =>
            {
                if (ReferenceEquals(PluginPackageManager.ActiveSpeechService, service))
                    PluginPackageManager.ActiveSpeechService = null;
            });
    }

    public void OnDispose(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        OnDisposeAsync(() =>
        {
            cleanup();
            return ValueTask.CompletedTask;
        });
    }

    public void OnDisposeAsync(Func<ValueTask> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        ThrowIfDisposed();
        PushDisposerLocked(cleanup);
    }

    public async ValueTask DisposeAsync()
    {
        Func<ValueTask>[] snapshot;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            snapshot = _disposers.ToArray();
            _disposers.Clear();
        }

        List<Exception>? errors = null;
        for (var i = snapshot.Length - 1; i >= 0; i--)
        {
            try
            {
                await snapshot[i]().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors ??= [];
                errors.Add(error);
            }
        }

        if (errors is { Count: 1 })
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        if (errors is { Count: > 1 })
            throw new AggregateException("插件作用域清理过程中发生多个异常。", errors);
    }

    private void PushDisposerLocked(Func<ValueTask> disposer, Action? onRejected = null)
    {
        lock (_gate)
        {
            if (_disposed != 0)
            {
                onRejected?.Invoke();
                throw new ObjectDisposedException(nameof(PluginScope));
            }
            _disposers.Add(disposer);
        }
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
