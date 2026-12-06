using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;
using Fufucode.Extensions.Speech;

var failures = 0;
var tests = new (string, Func<Task>)[]
{
    ("failed state persistence is not reported as success", StateFailure),
    ("tool conflict does not leave partial tools", ToolsConflict),
    ("dispose handle cannot revoke another extension's tool", ToolsOwner),
    ("invalid manifest sdk is surfaced as scan error", InvalidManifestScanError),
    ("missing assembly is reported as failed and not active", MissingAssemblyFails),
    ("service extension assembly loads and withdraws service on disable", ServiceManifest),
    ("failed activation is not reported active and records error", FailedActivation),
    ("disabled extension is not initialized on rescan", DisabledRescan),
    ("partial activation rolls back contributions cleanly", PartialActivationRollback),
    ("dependency ordering starts provider before consumer and stops consumer first", DependencyOrdering),
};
foreach (var (name, run) in tests)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failures++; Console.WriteLine($"FAIL {name}: {e.Message}"); }
}
Console.WriteLine($"Review regressions: {tests.Length - failures} passed, {failures} failed");
return failures == 0 ? 0 : 1;

static void Check(bool value, string message) { if (!value) throw new Exception(message); }
static void Reject(Action action)
{
    try { action(); } catch { return; }
    throw new Exception("operation unexpectedly succeeded");
}

static Task StateFailure()
{
    using var f = new Fixture();
    Directory.CreateDirectory(Path.Combine(f.DataRoot, "extensions.json"));
    using var store = new ExtensionStateStore(f.DataRoot, watch: false);
    Reject(() => store.SetEnabled("agent.browser-use", true));
    Check(store.Explicit("agent.browser-use") is null, "failed write changed in-memory state");
    return Task.CompletedTask;
}

static Task ToolsConflict()
{
    var tools = new ExtensionTools();
    using var first = tools.Add("ext.a", new Provider("owned"));
    Reject(() => tools.Add("ext.b", new Provider("ghost", "owned")));
    Check(tools.Capabilities.Select(c => c.Descriptor.Name).SequenceEqual(["owned"]), "rejected registration left a ghost tool");
    return Task.CompletedTask;
}

static Task ToolsOwner()
{
    var tools = new ExtensionTools();
    using var first = tools.Add("ext.a", new Provider("owned"));
    var second = tools.Add("ext.b", new Provider("other"));
    second.Dispose();
    Check(tools.Capabilities.Select(c => c.Descriptor.Name).SequenceEqual(["owned"]), "disposing another handle removed owner's tool");
    return Task.CompletedTask;
}

static Task InvalidManifestScanError()
{
    using var f = new Fixture();
    var badDir = Directory.CreateDirectory(Path.Combine(f.ExtRoot, "bad-v1")).FullName;
    File.WriteAllText(Path.Combine(badDir, "manifest.json"), """{"id":"legacy.v1","version":"1.0.0","entryAssembly":"legacy.dll"}""");
    var catalog = ExtensionCatalog.Scan([f.ExtRoot]);
    Check(catalog.All.Count == 0 && catalog.Errors.Count == 1, "legacy v1 manifest must fail scan and be surfaced in Errors");
    return Task.CompletedTask;
}

static async Task MissingAssemblyFails()
{
    using var f = new Fixture();
    f.WriteManifest("missing", "fixture.missing", enabledByDefault: true, fumo: "missing.dll");
    await using var runtime = f.Runtime();
    await runtime.StartAsync(projectPath: null);
    var status = runtime.Status("fixture.missing");
    Check(status is { Phase: ExtensionPhase.Failed, Error.Length: > 0 } && !runtime.IsActive("fixture.missing"),
        "missing DLL must enter Failed state with real diagnostic");
}

static async Task ServiceManifest()
{
    using var f = new Fixture();
    var assembly = typeof(SpeechExtension).Assembly;
    var extDir = Directory.CreateDirectory(Path.Combine(f.ExtRoot, "speech")).FullName;
    File.Copy(assembly.Location, Path.Combine(extDir, Path.GetFileName(assembly.Location)));
    File.WriteAllText(Path.Combine(extDir, "manifest.json"), JsonSerializer.Serialize(new
    {
        sdk = 2,
        id = "service.speech-synthesis",
        name = "语音朗读",
        version = "1.0.0",
        category = "service",
        enabledByDefault = false,
        fumo = Path.GetFileName(assembly.Location),
    }));
    await using var runtime = f.Runtime();
    await runtime.StartAsync(projectPath: null);
    Check(runtime.Services.Get<ISpeechService>() is null, "disabled speech extension must not provide service");
    await runtime.SetEnabledAsync("service.speech-synthesis", true);
    Check(runtime.IsActive("service.speech-synthesis"), "enabled speech extension must become active");
    Check(runtime.Services.Get<ISpeechService>() is not null, "activated speech extension registered its service");
    await runtime.SetEnabledAsync("service.speech-synthesis", false);
    Check(runtime.Services.Get<ISpeechService>() is null, "disabled speech extension withdrew its service");
}

static async Task FailedActivation()
{
    using var f = new Fixture();
    f.WriteManifest("fail", "fixture.fail", enabledByDefault: true);
    await using var runtime = f.Runtime(new() { ["fixture.fail"] = () => [new TestExtension { Fail = true }] });
    await runtime.StartAsync(projectPath: null);
    var status = runtime.Status("fixture.fail");
    Check(status is { Phase: ExtensionPhase.Failed, Error.Length: > 0 } && !runtime.IsActive("fixture.fail"),
        "activation failure must record error and not be active");
}

static async Task DisabledRescan()
{
    using var f = new Fixture();
    f.WriteManifest("dis", "fixture.disabled", enabledByDefault: false);
    var starts = 0;
    await using var runtime = f.Runtime(new() { ["fixture.disabled"] = () => [new TestExtension { Started = () => starts++ }] });
    await runtime.StartAsync(projectPath: null);
    await runtime.RescanAsync();
    Check(starts == 0 && !runtime.IsActive("fixture.disabled"), "disabled extension must never initialize on rescan");
}

static async Task PartialActivationRollback()
{
    using var f = new Fixture();
    f.WriteManifest("partial", "fixture.partial", enabledByDefault: true);
    await using var runtime = f.Runtime(new() { ["fixture.partial"] = () => [new PartialExtension()] });
    await runtime.StartAsync(projectPath: null);
    Check(!runtime.IsActive("fixture.partial"), "failed activation is not reported as active");
    Check(runtime.Status("fixture.partial")?.Error is { Length: > 0 }, "failed activation is reported in status error");
    Check(runtime.Panels.For("fixture.partial").Count == 0, "panel contribution registered before failure is withdrawn");
    Check(runtime.Tools.ByExtension.Count == 0, "tool contribution registered before failure is withdrawn");
}

static async Task DependencyOrdering()
{
    using var f = new Fixture();
    var events = new List<string>();
    f.WriteManifest("base", "fixture.base", enabledByDefault: true);
    f.WriteManifest("consumer", "fixture.consumer", enabledByDefault: true, requires: ["fixture.base"]);
    await using var runtime = f.Runtime(new()
    {
        ["fixture.base"] = () => [new TestExtension { Started = () => events.Add("start:base"), Stopped = () => events.Add("stop:base") }],
        ["fixture.consumer"] = () => [new TestExtension { Started = () => events.Add("start:consumer"), Stopped = () => events.Add("stop:consumer") }],
    });
    await runtime.StartAsync(projectPath: null);
    Check(events.SequenceEqual(["start:base", "start:consumer"]), "base must start before dependent consumer");
    await runtime.SetEnabledAsync("fixture.base", false);
    Check(events.SequenceEqual(["start:base", "start:consumer", "stop:consumer", "stop:base"]),
        "disabling base must stop consumer first, then base");
}

sealed class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "fufucode-review-" + Guid.NewGuid().ToString("N"));
    public string DataRoot { get; }
    public string ExtRoot { get; }

    public Fixture()
    {
        DataRoot = Directory.CreateDirectory(Path.Combine(Root, "data")).FullName;
        ExtRoot = Directory.CreateDirectory(Path.Combine(Root, "ext")).FullName;
    }

    public ExtensionRuntime Runtime(Dictionary<string, Func<IReadOnlyList<IExtension>>>? factories = null) =>
        new(new()
        {
            DataRoot = DataRoot,
            Face = ExtensionFaces.App,
            Roots = [ExtRoot],
            Factories = factories,
            WatchState = false,
        });

    public void WriteManifest(string slug, string id, bool enabledByDefault, string fumo = "fixture.dll", string[]? requires = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(ExtRoot, slug)).FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new
        {
            sdk = 2,
            id,
            name = id,
            version = "1.0.0",
            category = "tool",
            enabledByDefault,
            fumo,
            requires = requires ?? [],
        }));
    }

    public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
}

sealed class Provider(params string[] names) : ICapabilityProvider
{
    public IEnumerable<Capability> Capabilities => names.Select(n =>
        ExtensionToolScopeExtensions.Tool(n, n, "{}", (_, _) => throw new NotSupportedException()));
}

sealed class PartialExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
    {
        scope.AddPanel(new ExtensionPanel("partial", "Partial", () => new ExtensionPanelSnapshot("Partial", [], [], [])));
        scope.AddTools(ExtensionToolScopeExtensions.Tool("partial_tool", "partial", "{}", (_, _) => throw new NotSupportedException()));
        throw new InvalidOperationException("fixture activation failed midway");
    }
}

sealed class TestExtension : IExtension
{
    public bool Fail { get; init; }
    public Action? Started { get; init; }
    public Action? Stopped { get; init; }
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
    {
        if (Fail) throw new InvalidOperationException("fixture initialization failed");
        Started?.Invoke();
        if (Stopped is not null) scope.OnDispose(Stopped);
        return Task.CompletedTask;
    }
}
