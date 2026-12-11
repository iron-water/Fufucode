using FuFuCode.Core.Extensions;

namespace FuFuCode.Core.Hosting;

/// <summary>
/// 经 <c>FumoHost</c> WS RPC 访问定时任务存储的轻量代理，避免桌面端在自己进程内重复加载无头扩展。
/// </summary>
public sealed class RemoteScheduleStore(RemoteHostClient client) : IScheduleStore
{
    private readonly RemoteHostClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private readonly object _gate = new();
    private IReadOnlyList<ScheduledTaskItem> _tasks = [];
    private string? _loadError;

    public IReadOnlyList<ScheduledTaskItem> Tasks
    {
        get { lock (_gate) return _tasks; }
    }

    public string? LoadError
    {
        get { lock (_gate) return _loadError; }
    }

    public void Reload()
    {
        try
        {
            var snap = Task.Run(() => _client.SchedulesListAsync()).GetAwaiter().GetResult();
            Apply(snap);
        }
        catch (Exception ex) when (ex is HostUnavailableException or HostRequestException or TimeoutException)
        {
            lock (_gate) _loadError = ex.GetBaseException().Message;
        }
    }

    public void Save(IReadOnlyList<ScheduledTaskItem> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var snap = Task.Run(() => _client.SchedulesSaveAsync(tasks)).GetAwaiter().GetResult();
        Apply(snap);
    }

    public bool TryClaim(string id, string state)
    {
        var result = Task.Run(() => _client.SchedulesClaimAsync(id, state)).GetAwaiter().GetResult();
        if (result.Claimed) Reload();
        return result.Claimed;
    }

    public void Update(string id, Func<ScheduledTaskItem, ScheduledTaskItem> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        Mutate(tasks => tasks.Select(t => t.Id == id ? edit(t) : t).ToArray());
    }

    public void Mutate(Func<IReadOnlyList<ScheduledTaskItem>, IReadOnlyList<ScheduledTaskItem>> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var current = Task.Run(() => _client.SchedulesListAsync()).GetAwaiter().GetResult();
        if (!current.Available)
            throw new InvalidOperationException("定时任务扩展当前未在 FumoHost 中启用。");
        if (current.LoadError is not null)
            throw new InvalidOperationException("计划任务文件不可覆盖：" + current.LoadError);
        var next = edit(current.Tasks);
        var saved = Task.Run(() => _client.SchedulesSaveAsync(next)).GetAwaiter().GetResult();
        Apply(saved);
    }

    public void Apply(HostSchedulesSnapshot snapshot)
    {
        lock (_gate)
        {
            _tasks = snapshot.Tasks;
            _loadError = snapshot.LoadError;
        }
    }
}

/// <summary>
/// 经 <c>FumoHost</c> WS RPC 访问语音朗读服务的轻量代理，由宿主单点持有音频合成扩展。
/// </summary>
public sealed class RemoteSpeechService(RemoteHostClient client) : ISpeechService
{
    private readonly RemoteHostClient _client = client ?? throw new ArgumentNullException(nameof(client));
    private bool _isSpeaking;
    private bool _isPaused;
    private int _rate;
    private int _volume = 100;
    private string _status = "未朗读";

    public bool IsSpeaking => _isSpeaking;
    public bool IsPaused => _isPaused;

    public int Rate
    {
        get => _rate;
        set
        {
            _rate = Math.Clamp(value, -10, 10);
            _ = PushConfigAsync(_rate, null);
        }
    }

    public int Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 100);
            _ = PushConfigAsync(null, _volume);
        }
    }

    public string Status => _status;

    public event Action? Changed;

    public void ApplyStatus(HostSpeechStatus snapshot)
    {
        _isSpeaking = snapshot.IsSpeaking;
        _isPaused = snapshot.IsPaused;
        _rate = snapshot.Rate;
        _volume = snapshot.Volume;
        _status = string.IsNullOrWhiteSpace(snapshot.Status) ? "未朗读" : snapshot.Status;
        Changed?.Invoke();
    }

    public async Task SpeakAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _isSpeaking = true;
        _isPaused = false;
        _status = "正在启动朗读";
        Changed?.Invoke();
        try
        {
            var result = await _client.SpeechSpeakAsync(text, _rate, _volume).ConfigureAwait(false);
            ApplyStatus(result);
        }
        catch
        {
            _isSpeaking = false;
            _isPaused = false;
            _status = "朗读失败";
            Changed?.Invoke();
            throw;
        }
    }

    public async Task PauseAsync()
    {
        var result = await _client.SpeechPauseAsync().ConfigureAwait(false);
        ApplyStatus(result);
    }

    public async Task ResumeAsync()
    {
        var result = await _client.SpeechResumeAsync().ConfigureAwait(false);
        ApplyStatus(result);
    }

    public void Stop()
    {
        try
        {
            var result = Task.Run(() => _client.SpeechStopAsync()).GetAwaiter().GetResult();
            ApplyStatus(result);
        }
        catch
        {
            _isSpeaking = false;
            _isPaused = false;
            _status = "已停止";
            Changed?.Invoke();
        }
    }

    public void Dispose() { }

    private async Task PushConfigAsync(int? rate, int? volume)
    {
        try
        {
            var status = await _client.SpeechConfigureAsync(rate, volume).ConfigureAwait(false);
            ApplyStatus(status);
        }
        catch { }
    }
}
