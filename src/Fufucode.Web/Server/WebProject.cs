using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Plugins;

namespace Fufucode.Web;

internal sealed class WebProject : IAsyncDisposable
{
    private readonly PersistentSessionManager manager;
    private readonly PluginPackageManager plugins;
    private readonly ProjectRecord project;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, WebSession> open = new(StringComparer.Ordinal);

    public WebProject(string path, AppDataLayout layout)
    {
        FileChangeJournal.Configure(layout.Root);
        manager = new("", "", layout) { NativeClientName = "web" };
        project = manager.Metadata.GetOrCreateProject(AppDataLayout.NormalizeProjectPath(path));
        var state = new PluginStateStore(layout);
        var tools = new PluginToolRegistry(new PluginCapabilityGateway(state));
        plugins = new(layout, tools, state, hostSupportsUi: false);
        plugins.InitializeInstalledPlugins(project.Path, seedDefaults: false);
        manager.NativePluginToolProviders = () => [tools];
        manager.NativeSystemPromptProvider = new PluginStateSystemPromptProvider(state);
    }

    public IEnumerable<SessionRecord> Sessions()
    {
        var archived = ProjectArchive.LoadSet(manager.Metadata);
        return manager.Metadata.ListSessions(project.Id).Where(s => s.Backend == BackendId.NativeCSharp &&
            !SessionArchive.IsArchived(manager.Metadata, s, archived));
    }

    public async Task<WebSession?> OpenAsync(string? id, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (id != null)
            {
                if (!Sessions().Any(s => s.Id == id)) return null;
                if (open.TryGetValue(id, out var existing))
                {
                    existing.Refresh();
                    return existing;
                }
            }
            var live = id == null
                ? await manager.CreateAsync(project.Path, cancellationToken: ct, backend: BackendId.NativeCSharp)
                : await manager.ResumeAsync(id, ct);
            var view = new WebSession(live);
            open.Add(live.Session.Id, view);
            return view;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in open.Values) await session.DisposeAsync();
        await plugins.DisposeAsync();
        gate.Dispose();
    }
}
