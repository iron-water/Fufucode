using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Features.FilePreview;
using Fufucode.App.Integration;
using Fufucode.Core;
using Fufucode.Core.Extensions;
using Fufucode.Core.Hosting;
using Fufucode.Daemon;

namespace Fufucode.App.Settings.Tests;

/// <summary>
/// 真实宿主（进程内 <see cref="HostRuntime"/>）+ 夹具无头扩展：App 的扩展详情页经宿主协议读写设置、
/// 执行面板动作，文件预览把扩展认领的图表文件交给宿主渲染。
/// </summary>
internal static class HostExtensionDetailTests
{
    private const string ExtensionId = "tool.host-detail-fixture";

    public static int Run(Action<bool, string> check) => RunAsync(check).GetAwaiter().GetResult();

    private static async Task<int> RunAsync(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-host-detail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        void Check(bool condition, string name) { check(condition, name); passed++; }
        try
        {
            var layout = new AppDataLayout(Directory.CreateDirectory(Path.Combine(root, "data")).FullName);
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            var payload = Directory.CreateDirectory(Path.Combine(extRoot, "host-detail-fixture")).FullName;
            await File.WriteAllTextAsync(Path.Combine(payload, "manifest.json"), JsonSerializer.Serialize(new
            {
                sdk = 2, id = ExtensionId, name = "宿主详情夹具", version = "1.0.0", category = "tool",
                enabledByDefault = true, fumo = "Fixture.dll",
            }));
            var fixture = new FixtureExtension();
            await using var runtime = await HostRuntime.StartAsync(new(layout)
            {
                ExtensionRoots = [extRoot],
                ExtensionFactories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    [ExtensionId] = () => [fixture],
                },
            });
            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "app-test") { StartHost = false });

            var source = new ExtensionDetailSource(client, local: null);
            var detail = await source.LoadAsync(ExtensionId, hostSide: true);
            var field = detail.Sections.SelectMany(s => s.Fields).SingleOrDefault();
            Check(detail.HostError is null && field is { Origin: ExtensionDetailOrigin.Host, Value: "slow", Kind: ExtensionSettingKind.Choice },
                "详情页经宿主读出无头扩展的设置项");
            await source.WriteAsync(ExtensionId, field!, "fast");
            Check(fixture.Mode == "fast" &&
                  (await source.LoadAsync(ExtensionId, hostSide: true)).Sections.Single().Fields.Single().Value == "fast",
                "详情页经宿主写回设置，扩展内收到新值");
            var panel = detail.Panels.Single();
            var result = await source.RunAsync(ExtensionId, panel.Actions.Single());
            Check(panel.Origin == ExtensionDetailOrigin.Host && result == "pong 1", "详情页经宿主执行面板动作并拿到结果");

            var offline = await new ExtensionDetailSource(
                new RemoteHostClient(new RemoteSessionOptions(new AppDataLayout(Path.Combine(root, "nohost")), "app-test") { StartHost = false }),
                local: null).LoadAsync(ExtensionId, hostSide: true);
            Check(offline.HostError is { Length: > 0 } && offline.Sections.Count == 0, "宿主不可达时如实给出原因");

            var host = AppExtensionHost.Acquire(layout.Root);
            try
            {
                Check(await host.SyncWithHostAsync(), "App 扩展宿主同步到真实宿主");
                Check(host.HostDiagrams.Any(d => d.ExtensionId == ExtensionId && d.FileSuffixes.Contains(".fdiag")),
                    "App 缓存宿主图表扩展认领的文件后缀");
                var file = Path.Combine(root, "graph.fdiag");
                await File.WriteAllTextAsync(file, "A->B");
                using var registry = FilePreviewRegistry.CreateDefault(null);
                var request = new FilePreviewRequest(root, file);
                var provider = registry.Resolve(request);
                Check(provider is ExtensionDiagramFilePreviewProvider, "扩展认领的图表文件由图表预览接管");
                var preview = await provider!.LoadAsync(request, CancellationToken.None);
                Check(!preview.IsError && preview.Kind == FilePreviewKind.Image && preview.Bytes is { Length: > 8 } png &&
                      png.AsSpan(0, 4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }) && fixture.LastSource == "A->B",
                    "图表文件经宿主渲染为 SVG 再安全栅格化成 PNG");
                fixture.Script = true;
                var unsafePreview = await provider.LoadAsync(request, CancellationToken.None);
                Check(unsafePreview.IsError && unsafePreview.Error!.Contains("脚本"), "扩展返回带脚本的 SVG 被拒绝");
                Check(registry.Resolve(new FilePreviewRequest(root, Path.Combine(root, "note.txt"))) is not ExtensionDiagramFilePreviewProvider,
                    "未认领的后缀不走图表预览");
            }
            finally
            {
                await host.ReleaseAsync();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return passed;
    }

    private sealed class FixtureExtension : IExtension
    {
        public string Mode { get; private set; } = "slow";
        public string? LastSource { get; private set; }
        public bool Script { get; set; }
        private int _pings;

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            scope.AddSettings(new ExtensionSettingsSection("demo", "演示", [
                new ExtensionSettingField("mode", "模式", ExtensionSettingKind.Choice, () => Mode,
                    (value, _) => { Mode = value; return ValueTask.CompletedTask; }, ["slow", "fast"]),
            ]));
            scope.AddPanel(new ExtensionPanel("status", "状态", () => new ExtensionPanelSnapshot("状态", [], [],
                [new ExtensionPanelAction("ping", "Ping", _ => ValueTask.FromResult($"pong {++_pings}"))])));
            scope.AddDiagramRenderer(new DiagramRenderer(["fake-diag"], [".fdiag"], request =>
            {
                LastSource = request.SourceText;
                var body = Script ? "<script>alert(1)</script>" : "<rect width=\"40\" height=\"20\" fill=\"#3a7\"/>";
                return new DiagramRenderResult(true, "image/svg+xml",
                    Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"20\">{body}</svg>"), null);
            }));
            return Task.CompletedTask;
        }
    }
}
