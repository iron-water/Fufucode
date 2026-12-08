/// <summary>可脚本化的运行时探测替身，不访问任何真实文件系统。</summary>
internal sealed class FakeRuntimeProbe : IBackendRuntimeProbe
{
    private readonly Dictionary<EngineId, BackendRuntime> _map = new();

    public FakeRuntimeProbe Set(EngineId id, bool available, string? path = null, string? version = null)
    {
        _map[id] = new BackendRuntime(available, path, version);
        return this;
    }

    public BackendRuntime Probe(EngineId id) =>
        _map.TryGetValue(id, out var runtime) ? runtime : new BackendRuntime(false, null, null);
}

