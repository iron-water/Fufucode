using System.IO.Compression;
using System.Security;
using System.Text;
using FuFuCode.Core.Extensions;
using SkiaSharp;

namespace FuFuCode.Fui.Tests;

internal static class DiagramPluginTests
{
    internal static async Task RunAsync()
    {
        await TestMissingExtensionsReportNotApplicableAsync();
        await TestDisabledAndEnabledStateInExtensionsJsonAsync();
        await TestManifestValidationAndEnvVarDiscoveryAsync();
        await TestPlantUmlDiagramsAndThemesAsync();
        await TestDrawioRawCompressedFilesAndPassthroughAsync();
    }

    private static async Task TestMissingExtensionsReportNotApplicableAsync()
    {
        var root = NewTempDir("diag-missing");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.Fui,
                Roots = [],
                WatchState = false,
            });
            await runtime.StartAsync(projectPath: null);
            using var host = new FuiDiagramHost(runtime);
            var cell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);

            Check(!host.HasActiveRenderers, "empty ExtensionRuntime must have zero active diagram renderers");
            Check(!host.CanHandleLanguage("plantuml") && !host.CanHandleLanguage("drawio"),
                "host without diagram extensions must not claim to handle optional diagram languages");
            Check(!host.CanHandleFile("arch.drawio") && !host.CanHandleFile("seq.puml"),
                "host without diagram extensions must not claim to handle optional diagram files");

            var pumlMissing = host.RenderFence("plantuml", "@startuml\nAlice -> Bob: hi\n@enduml", 80, cell);
            Check(pumlMissing.Status == DiagramHostStatus.NotApplicable && pumlMissing.Raster is null && pumlMissing.Payload is null,
                $"missing PlantUML extension must return NotApplicable, got {pumlMissing.Status}: {pumlMissing.Notice}");

            var drawioMissing = host.RenderFence("drawio", "<mxGraphModel><root><mxCell id=\"0\"/></root></mxGraphModel>", 80, cell);
            Check(drawioMissing.Status == DiagramHostStatus.NotApplicable && drawioMissing.Raster is null && drawioMissing.Payload is null,
                $"missing Draw.io extension must return NotApplicable, got {drawioMissing.Status}: {drawioMissing.Notice}");

            var fileMissing = host.RenderFile("architecture.drawio", 80, cell);
            Check(fileMissing.Status == DiagramHostStatus.NotApplicable && fileMissing.Raster is null,
                "missing Draw.io extension for .drawio file must return NotApplicable");

            var nonDiagram = host.RenderFence("csharp", "Console.WriteLine(1);", 80, cell);
            Check(nonDiagram.Status == DiagramHostStatus.NotApplicable && nonDiagram.Notice is null && nonDiagram.Raster is null,
                "ordinary code fence must return NotApplicable");
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static async Task TestDisabledAndEnabledStateInExtensionsJsonAsync()
    {
        var root = NewTempDir("diag-state");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            var extRoot = root.CreateSubdirectory("ext").FullName;
            CopyBuiltExtensionTo(extRoot, "diagram-plantuml", "FuFuCode.Extensions.DiagramPlantUml");
            var cell = new ImageCells(10, 20, 0xF2F1EE, 0x10141A);

            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.Fui,
                Roots = [extRoot],
                WatchState = false,
            });
            await runtime.StartAsync(projectPath: null);
            using var host = new FuiDiagramHost(runtime);

            // 1. Default disabled (enabledByDefault: false) -> NotApplicable
            var status = runtime.Status("diagram.plantuml");
            Check(status is { Enabled: false, Phase: ExtensionPhase.Disabled },
                "diagram.plantuml must default to disabled");
            var disabledRes = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(disabledRes.Status == DiagramHostStatus.NotApplicable && disabledRes.Raster is null,
                $"disabled extension must return NotApplicable, got {disabledRes.Status}");

            // 2. Enable via runtime -> renders cleanly
            await runtime.SetEnabledAsync("diagram.plantuml", true);
            Check(host.CanHandleLanguage("plantuml") && host.CanHandleLanguage("puml") && host.CanHandleFile("seq.puml"),
                "enabled PlantUML extension must register its languages and file suffixes");
            var enabledRes = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(enabledRes.Status == DiagramHostStatus.Rendered && enabledRes.Raster is not null,
                $"enabled extension must render cleanly, got {enabledRes.Status}: {enabledRes.Notice}");

            // 3. Disable again -> renderer revoked cleanly
            await runtime.SetEnabledAsync("diagram.plantuml", false);
            Check(!host.CanHandleLanguage("plantuml"), "disabling extension must revoke diagram renderer immediately");
            var afterDisable = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(afterDisable.Status == DiagramHostStatus.NotApplicable && afterDisable.Raster is null,
                "disabled extension must stop rendering immediately");
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static async Task TestManifestValidationAndEnvVarDiscoveryAsync()
    {
        var root = NewTempDir("diag-env");
        var previousEnv = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        try
        {
            var dataRoot = root.CreateSubdirectory("empty-data").FullName;
            var overrideRoot = root.CreateSubdirectory("override-ext").FullName;

            var pumlDir = CopyBuiltExtensionTo(overrideRoot, "diagram-plantuml", "FuFuCode.Extensions.DiagramPlantUml");
            var drawioDir = CopyBuiltExtensionTo(overrideRoot, "diagram-drawio", "FuFuCode.Extensions.DiagramDrawio");

            // Validate Core ExtensionManifest v2 compatibility for both extensions
            var pumlManifest = ExtensionManifest.Load(Path.Combine(pumlDir, "manifest.json"));
            Check(pumlManifest.Id == "diagram.plantuml" &&
                  pumlManifest.Fumo == "FuFuCode.Extensions.DiagramPlantUml.dll" &&
                  !pumlManifest.EnabledByDefault,
                "diagram.plantuml manifest must parse via Core ExtensionManifest v2");

            var drawioManifest = ExtensionManifest.Load(Path.Combine(drawioDir, "manifest.json"));
            Check(drawioManifest.Id == "diagram.drawio" &&
                  drawioManifest.Fumo == "FuFuCode.Extensions.DiagramDrawio.dll" &&
                  !drawioManifest.EnabledByDefault,
                "diagram.drawio manifest must parse via Core ExtensionManifest v2");

            // Discover via FUFUCODE_EXTENSION_ROOT environment variable
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, overrideRoot);
            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.Fui,
                WatchState = false,
            });
            await runtime.StartAsync(projectPath: null);
            Check(runtime.Catalog.All.Count == 2 &&
                  runtime.Catalog.Find("diagram.plantuml") is not null &&
                  runtime.Catalog.Find("diagram.drawio") is not null,
                "FUFUCODE_EXTENSION_ROOT must discover both diagram extensions");

            await runtime.SetEnabledAsync("diagram.plantuml", true);
            await runtime.SetEnabledAsync("diagram.drawio", true);
            using var host = new FuiDiagramHost(runtime);

            var puml = host.RenderFencePayload("puml", "Alice -> Bob : env ok", isDark: true);
            Check(puml.Status == DiagramHostStatus.Rendered && puml.Payload?.SvgText?.Contains("<svg", StringComparison.Ordinal) == true,
                "PlantUML loaded via FUFUCODE_EXTENSION_ROOT must render SVG");

            var drawio = host.RenderFencePayload("mxgraph", BuildSampleRawMxGraphXml(), isDark: true);
            Check(drawio.Status == DiagramHostStatus.Rendered && drawio.Payload?.SvgText?.Contains("<svg", StringComparison.Ordinal) == true,
                "Draw.io loaded via FUFUCODE_EXTENSION_ROOT must render SVG");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, previousEnv);
            DeleteQuietly(root);
        }
    }

    private static async Task TestPlantUmlDiagramsAndThemesAsync()
    {
        var root = NewTempDir("diag-puml");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            var extRoot = root.CreateSubdirectory("ext").FullName;
            CopyBuiltExtensionTo(extRoot, "diagram-plantuml", "FuFuCode.Extensions.DiagramPlantUml");

            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.Fui,
                Roots = [extRoot],
                WatchState = false,
            });
            await runtime.StartAsync(projectPath: null);
            await runtime.SetEnabledAsync("diagram.plantuml", true);
            using var host = new FuiDiagramHost(runtime);

            var darkCell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);
            var lightCell = new ImageCells(10, 20, Foreground: 0x1E293B, Background: 0xF8F9FA);

            // 1. Sequence diagram
            const string sequencePuml = """
                @startuml 登录流程
                autonumber
                actor 用户 as User
                participant "API 网关" as GW
                database MySQL as DB
                User -> GW : 提交凭据
                activate GW
                GW -> DB : 查询账号
                alt 校验通过
                  DB --> GW : UserRecord
                  note over GW, DB : 命中二级缓存
                  GW -> GW : 签发 Token
                  GW --> User : 200 OK
                else 密码错误
                  DB --> GW : Empty
                  GW --> User : 401 Unauthorized
                end
                deactivate GW
                @enduml
                """;
            var seqDark = host.RenderFence("plantuml", sequencePuml, 90, darkCell);
            CheckValidSvgAndSixel(seqDark, "diagram.plantuml", "PlantUML sequence", ["登录流程", "API 网关", "提交凭据", "命中二级缓存"]);

            var seqHalfBlock = host.RenderFence("plantuml", sequencePuml, 72, cell: null, isDark: true);
            Check(seqHalfBlock.Status == DiagramHostStatus.Rendered &&
                  seqHalfBlock.Raster is { Strips.Count: > 0 } &&
                  seqHalfBlock.Raster.Strips.Any(s => s.Contains('▀')) &&
                  seqHalfBlock.Raster.Strips.All(s => !s.Contains("\x1bP", StringComparison.Ordinal)),
                "PlantUML sequence half-block fallback must emit Unicode half-blocks with zero SIXEL escapes");

            var seqLight = host.RenderFence("plantuml", sequencePuml, 90, lightCell);
            CheckValidSvgAndSixel(seqLight, "diagram.plantuml", "PlantUML sequence light", ["API 网关"]);
            Check(seqDark.Payload!.SvgText != seqLight.Payload!.SvgText &&
                  seqDark.Payload.SvgText!.Contains("#141923", StringComparison.OrdinalIgnoreCase) &&
                  seqLight.Payload.SvgText!.Contains("#FFFFFF", StringComparison.OrdinalIgnoreCase),
                "PlantUML must adapt background colors for dark vs light terminal themes");

            // 2. Class diagram
            const string classPuml = """
                @startuml
                package "Core" {
                  interface IStore {
                    +Get(id: string): Entity
                  }
                  class OrderService {
                    -repo: IStore
                    +CreateOrder(cmd): Result
                  }
                  class LineItem {
                    +Sku: string
                    +Qty: int
                  }
                }
                IStore <|.. OrderService
                OrderService *-- LineItem : contains
                OrderService --> AuditLog : records
                @enduml
                """;
            var clsRes = host.RenderFence("plantuml", classPuml, 96, darkCell);
            CheckValidSvgAndSixel(clsRes, "diagram.plantuml", "PlantUML class", ["IStore", "OrderService", "LineItem", "CreateOrder"]);

            // 3. Activity diagram
            const string activityPuml = """
                @startuml
                start
                :解析输入;
                if (校验通过?) then (是)
                  :执行渲染;
                  while (存在子任务?) is (是)
                    :处理子任务;
                  endwhile (否)
                else (否)
                  :返回错误提示;
                endif
                stop
                @enduml
                """;
            var actRes = host.RenderFence("plantuml", activityPuml, 90, darkCell);
            CheckValidSvgAndSixel(actRes, "diagram.plantuml", "PlantUML activity", ["解析输入", "校验通过?", "执行渲染", "返回错误提示"]);

            // 4. Use case & Component diagram
            const string compPuml = """
                @startuml
                actor 开发者 as Dev
                package "FuFuCode" {
                  [FUI 宿主] --> [扩展主机] : 动态加载
                  [扩展主机] ..> (PlantUML 渲染)
                }
                Dev --> [FUI 宿主]
                @enduml
                """;
            var compRes = host.RenderFence("puml", compPuml, 90, darkCell);
            CheckValidSvgAndSixel(compRes, "diagram.plantuml", "PlantUML component/usecase", ["开发者", "FUI 宿主", "扩展主机", "PlantUML 渲染"]);

            // 5. .puml file rendering
            var pumlFile = Path.Combine(root.FullName, "sample.puml");
            File.WriteAllText(pumlFile, "Alice -> Bob : file ok", Encoding.UTF8);
            var fileRes = host.RenderFile(pumlFile, 80, darkCell);
            CheckValidSvgAndSixel(fileRes, "diagram.plantuml", "PlantUML .puml file", ["Alice", "Bob", "file ok"]);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static async Task TestDrawioRawCompressedFilesAndPassthroughAsync()
    {
        var root = NewTempDir("diag-drawio");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            var extRoot = root.CreateSubdirectory("ext").FullName;
            CopyBuiltExtensionTo(extRoot, "diagram-drawio", "FuFuCode.Extensions.DiagramDrawio");

            await using var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.Fui,
                Roots = [extRoot],
                WatchState = false,
            });
            await runtime.StartAsync(projectPath: null);
            await runtime.SetEnabledAsync("diagram.drawio", true);
            using var host = new FuiDiagramHost(runtime);

            var darkCell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);
            var lightCell = new ImageCells(10, 20, Foreground: 0x1E293B, Background: 0xF8F9FA);

            Check(host.CanHandleLanguage("drawio") && host.CanHandleLanguage("mxgraph"),
                "enabled Draw.io extension must register drawio & mxgraph fences");
            Check(host.CanHandleFile("arch.drawio") && host.CanHandleFile("arch.drawio.xml") &&
                  host.CanHandleFile("arch.drawio.svg") && host.CanHandleFile("arch.drawio.png"),
                "enabled Draw.io extension must register drawio file suffixes");

            // 1. Raw <mxGraphModel> XML
            var rawXml = BuildSampleRawMxGraphXml();
            var rawDark = host.RenderFence("drawio", rawXml, 96, darkCell);
            CheckValidSvgAndSixel(rawDark, "diagram.drawio", "Draw.io raw mxGraphModel", ["入口节点", "路由判断", "业务数据库", "命中"]);

            var rawHalfBlock = host.RenderFence("mxgraph", rawXml, 72, cell: null, isDark: true);
            Check(rawHalfBlock.Status == DiagramHostStatus.Rendered &&
                  rawHalfBlock.Raster is { Strips.Count: > 0 } &&
                  rawHalfBlock.Raster.Strips.Any(s => s.Contains('▀')) &&
                  rawHalfBlock.Raster.Strips.All(s => !s.Contains("\x1bP", StringComparison.Ordinal)),
                "Draw.io half-block fallback must emit Unicode half-blocks with zero SIXEL escapes");

            var rawLight = host.RenderFence("drawio", rawXml, 96, lightCell);
            CheckValidSvgAndSixel(rawLight, "diagram.drawio", "Draw.io raw light", ["入口节点", "业务数据库"]);
            Check(rawDark.Payload!.SvgText!.Contains("#141923", StringComparison.OrdinalIgnoreCase) &&
                  rawLight.Payload!.SvgText!.Contains("#FFFFFF", StringComparison.OrdinalIgnoreCase),
                "Draw.io must adapt background for dark vs light terminal themes");

            // 2. Standard compressed Draw.io <mxfile>
            var compressedMxFile = BuildCompressedDrawioMxFile("系统架构", BuildCompressedInnerMxGraphXml());
            var compRes = host.RenderFence("drawio", compressedMxFile, 96, darkCell);
            CheckValidSvgAndSixel(compRes, "diagram.drawio", "Draw.io compressed base64-deflate", ["系统架构", "边缘网关", "核心服务", "gRPC"]);

            // 3. .drawio and .drawio.xml file paths + RenderFileBytes
            var drawioPath = Path.Combine(root.FullName, "arch.drawio");
            File.WriteAllText(drawioPath, compressedMxFile, Encoding.UTF8);
            var drawioFileRes = host.RenderFile(drawioPath, 96, darkCell);
            CheckValidSvgAndSixel(drawioFileRes, "diagram.drawio", ".drawio file path", ["边缘网关", "核心服务"]);

            var drawioXmlPath = Path.Combine(root.FullName, "flow.drawio.xml");
            File.WriteAllText(drawioXmlPath, rawXml, Encoding.UTF8);
            var drawioXmlRes = host.RenderFile(drawioXmlPath, 96, darkCell);
            CheckValidSvgAndSixel(drawioXmlRes, "diagram.drawio", ".drawio.xml file path", ["入口节点", "路由判断"]);

            var drawioBytesRes = host.RenderFileBytes(Encoding.UTF8.GetBytes(compressedMxFile), "embedded.drawio", 96, darkCell);
            CheckValidSvgAndSixel(drawioBytesRes, "diagram.drawio", "RenderFileBytes .drawio", ["边缘网关", "核心服务"]);

            // 4. .drawio.svg pass-through
            var cleanSvgPath = Path.Combine(root.FullName, "clean.drawio.svg");
            File.WriteAllText(cleanSvgPath,
                """<svg xmlns="http://www.w3.org/2000/svg" width="80" height="40" viewBox="0 0 80 40"><rect x="4" y="4" width="72" height="32" rx="6" fill="#38bdf8"/></svg>""",
                Encoding.UTF8);
            var cleanSvgRes = host.RenderFile(cleanSvgPath, 80, darkCell);
            CheckValidSvgAndSixel(cleanSvgRes, "diagram.drawio", ".drawio.svg clean pass-through", ["<rect"]);

            // 5. .drawio.svg containing <foreignObject> + embedded content="<mxfile...>"
            var embeddedSvgPath = Path.Combine(root.FullName, "exported.drawio.svg");
            var escapedContent = SecurityElement.Escape(compressedMxFile);
            File.WriteAllText(embeddedSvgPath,
                $"""<svg xmlns="http://www.w3.org/2000/svg" width="200" height="100" content="{escapedContent}"><switch><foreignObject width="100" height="40"><div>HTML</div></foreignObject></switch></svg>""",
                Encoding.UTF8);
            var embeddedSvgRes = host.RenderFile(embeddedSvgPath, 96, darkCell);
            CheckValidSvgAndSixel(embeddedSvgRes, "diagram.drawio", ".drawio.svg foreignObject safe re-render", ["边缘网关", "核心服务"]);
            Check(!embeddedSvgRes.Payload!.SvgText!.Contains("foreignObject", StringComparison.OrdinalIgnoreCase),
                "re-rendered .drawio.svg must strip foreignObject so FUI SVG audit passes");

            // 6. .drawio.png pass-through
            var pngPath = Path.Combine(root.FullName, "diagram.drawio.png");
            File.WriteAllBytes(pngPath, CreateSamplePngBytes(24, 16));
            var pngRes = host.RenderFile(pngPath, 80, darkCell);
            Check(pngRes.Status == DiagramHostStatus.Rendered &&
                  pngRes.ExtensionId == "diagram.drawio" &&
                  pngRes.Payload is { MediaType: "image/png", Data.Length: > 16 } &&
                  pngRes.Raster is { Strips.Count: > 0 } &&
                  pngRes.Raster.Strips.Any(s => s.StartsWith("\x1bP0;1;0q", StringComparison.Ordinal)),
                $".drawio.png pass-through must decode and emit SIXEL, got {pngRes.Status}: {pngRes.Notice}");
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static void CheckValidSvgAndSixel(DiagramHostResult result, string expectedExtensionId, string label, string[] expectedSubstrings)
    {
        Check(result.Status == DiagramHostStatus.Rendered,
            $"{label}: expected Rendered, got {result.Status} ({result.Notice})");
        Check(result.ExtensionId == expectedExtensionId,
            $"{label}: expected extensionId {expectedExtensionId}, got {result.ExtensionId}");
        Check(result.Payload is { MediaType: "image/svg+xml", Data.Length: > 64, SvgText.Length: > 64 },
            $"{label}: missing SVG payload");
        Check(ImageDecoder.AuditSvgXml(result.Payload!.Data),
            $"{label}: generated SVG failed FUI security audit");
        foreach (var token in expectedSubstrings)
        {
            Check(result.Payload.SvgText!.Contains(token, StringComparison.Ordinal),
                $"{label}: SVG missing expected text '{token}'");
        }
        Check(result.Raster is { Strips.Count: > 0 } &&
              result.Raster.Strips.Any(s => s.StartsWith("\x1bP0;1;0q", StringComparison.Ordinal)),
            $"{label}: SVG failed to rasterize to SIXEL strips");
    }

    private static string BuildSampleRawMxGraphXml() => """
        <mxGraphModel dx="800" dy="500" grid="1" gridSize="10">
          <root>
            <mxCell id="0" />
            <mxCell id="1" parent="0" />
            <mxCell id="n1" value="入口节点" style="rounded=1;whiteSpace=wrap;html=1;fillColor=#dae8fc;strokeColor=#6c8ebf;" vertex="1" parent="1">
              <mxGeometry x="20" y="60" width="120" height="50" as="geometry" />
            </mxCell>
            <mxCell id="n2" value="路由判断" style="rhombus;whiteSpace=wrap;html=1;fillColor=#fff2cc;strokeColor=#d6b656;" vertex="1" parent="1">
              <mxGeometry x="200" y="45" width="110" height="80" as="geometry" />
            </mxCell>
            <mxCell id="n3" value="业务数据库" style="shape=cylinder3;whiteSpace=wrap;html=1;fillColor=#d5e8d4;strokeColor=#82b366;" vertex="1" parent="1">
              <mxGeometry x="380" y="50" width="110" height="70" as="geometry" />
            </mxCell>
            <mxCell id="n4" value="监控上报" style="ellipse;whiteSpace=wrap;html=1;fillColor=#f8cecc;strokeColor=#b85450;" vertex="1" parent="1">
              <mxGeometry x="205" y="180" width="100" height="50" as="geometry" />
            </mxCell>
            <mxCell id="e1" value="" style="edgeStyle=orthogonalEdgeStyle;endArrow=classic;html=1;" edge="1" parent="1" source="n1" target="n2">
              <mxGeometry relative="1" as="geometry" />
            </mxCell>
            <mxCell id="e2" value="命中" style="edgeStyle=orthogonalEdgeStyle;endArrow=classic;html=1;" edge="1" parent="1" source="n2" target="n3">
              <mxGeometry relative="1" as="geometry">
                <Array as="points">
                  <mxPoint x="345" y="85" />
                </Array>
              </mxGeometry>
            </mxCell>
            <mxCell id="e3" value="" style="dashed=1;endArrow=open;html=1;" edge="1" parent="1" source="n2" target="n4">
              <mxGeometry relative="1" as="geometry" />
            </mxCell>
            <mxCell id="e3lbl" value="异步日志" style="edgeLabel;html=1;align=center;verticalAlign=middle;" vertex="1" connectable="0" parent="e3">
              <mxGeometry x="0" relative="1" as="geometry" />
            </mxCell>
          </root>
        </mxGraphModel>
        """;

    private static string BuildCompressedInnerMxGraphXml() => """
        <mxGraphModel dx="600" dy="400">
          <root>
            <mxCell id="0"/>
            <mxCell id="1" parent="0"/>
            <mxCell id="g1" value="边缘网关" style="rounded=1;fillColor=#dae8fc;strokeColor=#6c8ebf;" vertex="1" parent="1">
              <mxGeometry x="30" y="40" width="120" height="50" as="geometry"/>
            </mxCell>
            <mxCell id="g2" value="核心服务" style="rounded=1;fillColor=#d5e8d4;strokeColor=#82b366;" vertex="1" parent="1">
              <mxGeometry x="240" y="40" width="120" height="50" as="geometry"/>
            </mxCell>
            <mxCell id="ge1" value="gRPC" style="edgeStyle=orthogonalEdgeStyle;endArrow=classic;" edge="1" parent="1" source="g1" target="g2">
              <mxGeometry relative="1" as="geometry"/>
            </mxCell>
          </root>
        </mxGraphModel>
        """;

    private static string BuildCompressedDrawioMxFile(string diagramName, string mxGraphModelXml)
    {
        var encoded = Uri.EscapeDataString(mxGraphModelXml);
        var utf8 = Encoding.UTF8.GetBytes(encoded);
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(utf8, 0, utf8.Length);
        var base64 = Convert.ToBase64String(ms.ToArray());
        return $"""<mxfile host="fufucode-test"><diagram id="d1" name="{SecurityElement.Escape(diagramName)}">{base64}</diagram></mxfile>""";
    }

    private static byte[] CreateSamplePngBytes(int w, int h)
    {
        using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(20, 30, 50));
            using var paint = new SKPaint { Color = new SKColor(56, 189, 248) };
            canvas.DrawRect(4, 3, w - 8, h - 6, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string CopyBuiltExtensionTo(string extRoot, string projectSlug, string assemblyName)
    {
        var builtDir = FindBuiltExtensionDirectory(projectSlug, assemblyName);
        var targetDir = Directory.CreateDirectory(Path.Combine(extRoot, projectSlug)).FullName;
        var dllName = assemblyName + ".dll";
        File.Copy(Path.Combine(builtDir, dllName), Path.Combine(targetDir, dllName), overwrite: true);
        File.Copy(Path.Combine(builtDir, "manifest.json"), Path.Combine(targetDir, "manifest.json"), overwrite: true);
        return targetDir;
    }

    private static string FindBuiltExtensionDirectory(string projectSlug, string assemblyName)
    {
        var dllName = assemblyName + ".dll";
        var candidates = new List<string>();

        var repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            candidates.Add(Path.Combine(repoRoot, "out", "ext", projectSlug));
            candidates.Add(Path.Combine(repoRoot, "ext", projectSlug, "bin", "Release", "net11.0"));
            candidates.Add(Path.Combine(repoRoot, "ext", projectSlug, "bin", "Debug", "net11.0"));
        }

        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, dllName)) && File.Exists(Path.Combine(dir, "manifest.json")))
                return dir;
        }

        throw new FileNotFoundException(
            $"未找到已构建的扩展输出目录 ({dllName} + manifest.json)。请先构建 ext/{projectSlug}。",
            dllName);
    }

    private static string? FindRepoRoot()
    {
        var starts = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var start in starts)
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; depth < 10 && dir is not null; depth++, dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "ext")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "src", "FuFuCode.Fui")))
                {
                    return dir.FullName;
                }
            }
        }
        return null;
    }

    private static DirectoryInfo NewTempDir(string prefix)
    {
        var baseDir = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") is { Length: > 0 } root
            ? root
            : Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(baseDir, $"{prefix}-{Guid.NewGuid():N}"));
    }

    private static void DeleteQuietly(DirectoryInfo dir)
    {
        try
        {
            if (dir.Exists) dir.Delete(recursive: true);
        }
        catch { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DiagramPluginTests failed: " + message);
    }
}
