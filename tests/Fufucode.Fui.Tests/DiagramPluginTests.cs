using System.IO.Compression;
using System.Security;
using System.Text;
using Fufucode.Core.Plugins;
using SkiaSharp;

namespace Fufucode.Fui.Tests;

internal static class DiagramPluginTests
{
    internal static Task RunAsync()
    {
        TestMissingPluginsReportHonestly();
        TestDisabledAndUninstalledStateInPluginsJson();
        TestManifestValidationAndEnvVarDiscovery();
        TestPlantUmlDiagramsAndThemes();
        TestDrawioRawCompressedFilesAndPassthrough();
        return Task.CompletedTask;
    }

    private static void TestMissingPluginsReportHonestly()
    {
        var root = NewTempDir("diag-missing");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            using var host = new FuiDiagramPluginHost(dataRoot, readEnvironmentOverride: false);
            var cell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);

            Check(host.DiscoverPlugins().Count == 0, "empty dataRoot must discover zero diagram plugins");
            Check(host.CanHandleLanguage("plantuml") && host.CanHandleLanguage("puml") && host.CanHandleLanguage("drawio") && host.CanHandleLanguage("mxgraph"),
                "CanHandleLanguage should recognize known optional diagram languages");
            Check(!host.CanHandleLanguage("csharp") && !host.CanHandleLanguage("json"),
                "CanHandleLanguage must ignore ordinary code languages");
            Check(host.CanHandleFile("arch.drawio") && host.CanHandleFile("arch.drawio.xml") &&
                  host.CanHandleFile("arch.drawio.svg") && host.CanHandleFile("arch.drawio.png") &&
                  host.CanHandleFile("seq.puml"),
                "CanHandleFile should recognize known optional diagram file extensions");
            Check(!host.CanHandleFile("Program.cs"), "CanHandleFile must ignore unrelated files");

            var pumlMissing = host.RenderFence("plantuml", "@startuml\nAlice -> Bob: hi\n@enduml", 80, cell);
            Check(pumlMissing.Status == DiagramPluginStatus.PluginMissing &&
                  pumlMissing.PluginId == "diagram.plantuml" &&
                  pumlMissing.Raster is null &&
                  pumlMissing.Payload is null &&
                  pumlMissing.Notice is not null &&
                  pumlMissing.Notice.Contains("PlantUML", StringComparison.Ordinal) &&
                  pumlMissing.Notice.Contains("diagram.plantuml", StringComparison.Ordinal),
                $"missing PlantUML plugin must honestly report PluginMissing, got {pumlMissing.Status}: {pumlMissing.Notice}");

            var drawioMissing = host.RenderFence("drawio", "<mxGraphModel><root><mxCell id=\"0\"/></root></mxGraphModel>", 80, cell);
            Check(drawioMissing.Status == DiagramPluginStatus.PluginMissing &&
                  drawioMissing.PluginId == "diagram.drawio" &&
                  drawioMissing.Raster is null &&
                  drawioMissing.Payload is null &&
                  drawioMissing.Notice is not null &&
                  drawioMissing.Notice.Contains("Draw.io", StringComparison.Ordinal) &&
                  drawioMissing.Notice.Contains("diagram.drawio", StringComparison.Ordinal),
                $"missing Draw.io plugin must honestly report PluginMissing, got {drawioMissing.Status}: {drawioMissing.Notice}");

            var fileMissing = host.RenderFile("architecture.drawio", 80, cell);
            Check(fileMissing.Status == DiagramPluginStatus.PluginMissing &&
                  fileMissing.PluginId == "diagram.drawio" &&
                  fileMissing.Raster is null,
                "missing Draw.io plugin for .drawio file must report PluginMissing");

            var nonDiagram = host.RenderFence("csharp", "Console.WriteLine(1);", 80, cell);
            Check(nonDiagram.Status == DiagramPluginStatus.NotApplicable && nonDiagram.Notice is null && nonDiagram.Raster is null,
                "ordinary code fence must return NotApplicable");
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static void TestDisabledAndUninstalledStateInPluginsJson()
    {
        var root = NewTempDir("diag-state");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            InstallPluginPayload(dataRoot, "diagram.plantuml", "diagram-plantuml", "Fufucode.Extensions.DiagramPlantUml");
            var pluginsJson = Path.Combine(dataRoot, "plugins.json");
            var cell = new ImageCells(10, 20, 0xF2F1EE, 0x10141A);

            // 1. Installed but disabled -> honest PluginDisabled
            File.WriteAllText(pluginsJson, """
                {
                  "version": 1,
                  "states": {
                    "diagram.plantuml": { "id": "diagram.plantuml", "isInstalled": true, "isEnabled": false }
                  }
                }
                """);
            using var host = new FuiDiagramPluginHost(dataRoot, readEnvironmentOverride: false);
            var discovered = host.DiscoverPlugins();
            Check(discovered.Count == 1 && discovered[0].Id == "diagram.plantuml" && !discovered[0].IsEnabled,
                "disabled plugin should be discovered with IsEnabled=false");
            var disabledRes = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(disabledRes.Status == DiagramPluginStatus.PluginDisabled &&
                  disabledRes.Raster is null &&
                  disabledRes.Notice is not null &&
                  disabledRes.Notice.Contains("已停用", StringComparison.Ordinal),
                $"disabled plugin must return PluginDisabled, got {disabledRes.Status}");

            // 2. Marked uninstalled in plugins.json -> honest PluginMissing
            File.WriteAllText(pluginsJson, """
                {
                  "version": 1,
                  "states": {
                    "diagram.plantuml": { "id": "diagram.plantuml", "isInstalled": false, "isEnabled": false }
                  }
                }
                """);
            var uninstalledRes = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(uninstalledRes.Status == DiagramPluginStatus.PluginMissing && uninstalledRes.Raster is null,
                "uninstalled plugin in plugins.json must report PluginMissing");

            // 3. Enabled -> renders cleanly
            File.WriteAllText(pluginsJson, """
                {
                  "version": 1,
                  "states": {
                    "diagram.plantuml": { "id": "diagram.plantuml", "isInstalled": true, "isEnabled": true }
                  }
                }
                """);
            var enabledRes = host.RenderFence("plantuml", "Alice -> Bob : hello", 80, cell);
            Check(enabledRes.Status == DiagramPluginStatus.Rendered && enabledRes.Raster is not null,
                $"enabled plugin must render cleanly, got {enabledRes.Status}: {enabledRes.Notice}");
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    private static void TestManifestValidationAndEnvVarDiscovery()
    {
        var root = NewTempDir("diag-env");
        var previousEnv = Environment.GetEnvironmentVariable(FuiDiagramPluginHost.PluginDirsEnvironmentVariable);
        try
        {
            var emptyData = root.CreateSubdirectory("empty-data").FullName;
            var overrideRoot = root.CreateSubdirectory("override-plugins").FullName;

            var pumlDir = CopyBuiltPluginTo(overrideRoot, "diagram.plantuml", "diagram-plantuml", "Fufucode.Extensions.DiagramPlantUml");
            var drawioDir = CopyBuiltPluginTo(overrideRoot, "diagram.drawio", "diagram-drawio", "Fufucode.Extensions.DiagramDrawio");

            // Validate Core PluginManifest compatibility for both plugins
            var pumlManifest = PluginManifest.Load(Path.Combine(pumlDir, "manifest.json"));
            Check(pumlManifest.Id == "diagram.plantuml" && pumlManifest.HasHeadlessEntry &&
                  pumlManifest.EntryAssembly == "Fufucode.Extensions.DiagramPlantUml.dll",
                "diagram.plantuml manifest must parse via Core PluginManifest");

            var drawioManifest = PluginManifest.Load(Path.Combine(drawioDir, "manifest.json"));
            Check(drawioManifest.Id == "diagram.drawio" && drawioManifest.HasHeadlessEntry &&
                  drawioManifest.EntryAssembly == "Fufucode.Extensions.DiagramDrawio.dll",
                "diagram.drawio manifest must parse via Core PluginManifest");

            // Discover via FUFUCODE_PLUGIN_DIRS environment variable
            Environment.SetEnvironmentVariable(FuiDiagramPluginHost.PluginDirsEnvironmentVariable, overrideRoot);
            using var host = new FuiDiagramPluginHost(emptyData, readEnvironmentOverride: true);
            var plugins = host.DiscoverPlugins();
            Check(plugins.Count == 2 &&
                  plugins.Any(p => p.Id == "diagram.plantuml" && p.FromOverride) &&
                  plugins.Any(p => p.Id == "diagram.drawio" && p.FromOverride),
                "FUFUCODE_PLUGIN_DIRS must discover both diagram plugins");

            var puml = host.RenderFencePayload("puml", "Alice -> Bob : env ok", isDark: true);
            Check(puml.Status == DiagramPluginStatus.Rendered && puml.Payload?.SvgText?.Contains("<svg", StringComparison.Ordinal) == true,
                "PlantUML loaded via FUFUCODE_PLUGIN_DIRS must render SVG");

            var drawio = host.RenderFencePayload("mxgraph", BuildSampleRawMxGraphXml(), isDark: true);
            Check(drawio.Status == DiagramPluginStatus.Rendered && drawio.Payload?.SvgText?.Contains("<svg", StringComparison.Ordinal) == true,
                "Draw.io loaded via FUFUCODE_PLUGIN_DIRS must render SVG");
        }
        finally
        {
            Environment.SetEnvironmentVariable(FuiDiagramPluginHost.PluginDirsEnvironmentVariable, previousEnv);
            DeleteQuietly(root);
        }
    }

    private static void TestPlantUmlDiagramsAndThemes()
    {
        var root = NewTempDir("diag-puml");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            InstallPluginPayload(dataRoot, "diagram.plantuml", "diagram-plantuml", "Fufucode.Extensions.DiagramPlantUml");

            using var host = new FuiDiagramPluginHost(dataRoot, readEnvironmentOverride: false);
            var darkCell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);
            var lightCell = new ImageCells(10, 20, Foreground: 0x1E293B, Background: 0xF8F9FA);

            // 1. Sequence diagram (actors, participants, database, autonumber, note over, alt/else/end, self-call)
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
            Check(seqHalfBlock.Status == DiagramPluginStatus.Rendered &&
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

            // 2. Class diagram (interface, class, fields/methods, inheritance, composition, association)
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

            // 3. Activity diagram (start, actions, if/then/else/endif, while/endwhile, stop)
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
                package "Fufucode" {
                  [FUI 宿主] --> [插件主机] : 动态加载
                  [插件主机] ..> (PlantUML 渲染)
                }
                Dev --> [FUI 宿主]
                @enduml
                """;
            var compRes = host.RenderFence("puml", compPuml, 90, darkCell);
            CheckValidSvgAndSixel(compRes, "diagram.plantuml", "PlantUML component/usecase", ["开发者", "FUI 宿主", "插件主机", "PlantUML 渲染"]);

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

    private static void TestDrawioRawCompressedFilesAndPassthrough()
    {
        var root = NewTempDir("diag-drawio");
        try
        {
            var dataRoot = root.CreateSubdirectory("data").FullName;
            InstallPluginPayload(dataRoot, "diagram.drawio", "diagram-drawio", "Fufucode.Extensions.DiagramDrawio");

            using var host = new FuiDiagramPluginHost(dataRoot, readEnvironmentOverride: false);
            var darkCell = new ImageCells(10, 20, Foreground: 0xF2F1EE, Background: 0x10141A);
            var lightCell = new ImageCells(10, 20, Foreground: 0x1E293B, Background: 0xF8F9FA);

            // 1. Raw <mxGraphModel> XML with rectangles, rounded, ellipse, rhombus, cylinder, waypoints, orthogonal routing, dashed edge & labels
            var rawXml = BuildSampleRawMxGraphXml();
            var rawDark = host.RenderFence("drawio", rawXml, 96, darkCell);
            CheckValidSvgAndSixel(rawDark, "diagram.drawio", "Draw.io raw mxGraphModel", ["入口节点", "路由判断", "业务数据库", "命中"]);

            var rawHalfBlock = host.RenderFence("mxgraph", rawXml, 72, cell: null, isDark: true);
            Check(rawHalfBlock.Status == DiagramPluginStatus.Rendered &&
                  rawHalfBlock.Raster is { Strips.Count: > 0 } &&
                  rawHalfBlock.Raster.Strips.Any(s => s.Contains('▀')) &&
                  rawHalfBlock.Raster.Strips.All(s => !s.Contains("\x1bP", StringComparison.Ordinal)),
                "Draw.io half-block fallback must emit Unicode half-blocks with zero SIXEL escapes");

            var rawLight = host.RenderFence("drawio", rawXml, 96, lightCell);
            CheckValidSvgAndSixel(rawLight, "diagram.drawio", "Draw.io raw light", ["入口节点", "业务数据库"]);
            Check(rawDark.Payload!.SvgText!.Contains("#141923", StringComparison.OrdinalIgnoreCase) &&
                  rawLight.Payload!.SvgText!.Contains("#FFFFFF", StringComparison.OrdinalIgnoreCase),
                "Draw.io must adapt background for dark vs light terminal themes");

            // 2. Standard compressed Draw.io <mxfile><diagram>base64(deflateRaw(encodeURIComponent(xml)))</diagram></mxfile>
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

            // 4. .drawio.svg pass-through (clean SVG)
            var cleanSvgPath = Path.Combine(root.FullName, "clean.drawio.svg");
            File.WriteAllText(cleanSvgPath,
                """<svg xmlns="http://www.w3.org/2000/svg" width="80" height="40" viewBox="0 0 80 40"><rect x="4" y="4" width="72" height="32" rx="6" fill="#38bdf8"/></svg>""",
                Encoding.UTF8);
            var cleanSvgRes = host.RenderFile(cleanSvgPath, 80, darkCell);
            CheckValidSvgAndSixel(cleanSvgRes, "diagram.drawio", ".drawio.svg clean pass-through", ["<rect"]);

            // 5. .drawio.svg containing <foreignObject> + embedded content="<mxfile...>" -> safely re-rendered without foreignObject!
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
            Check(pngRes.Status == DiagramPluginStatus.Rendered &&
                  pngRes.PluginId == "diagram.drawio" &&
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

    private static void CheckValidSvgAndSixel(DiagramPluginResult result, string expectedPluginId, string label, string[] expectedSubstrings)
    {
        Check(result.Status == DiagramPluginStatus.Rendered,
            $"{label}: expected Rendered, got {result.Status} ({result.Notice})");
        Check(result.PluginId == expectedPluginId,
            $"{label}: expected pluginId {expectedPluginId}, got {result.PluginId}");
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

    private static string InstallPluginPayload(string dataRoot, string pluginId, string projectSlug, string assemblyName)
    {
        var pluginsRoot = Path.Combine(dataRoot, "plugins");
        return CopyBuiltPluginTo(pluginsRoot, pluginId, projectSlug, assemblyName);
    }

    private static string CopyBuiltPluginTo(string parentDir, string pluginId, string projectSlug, string assemblyName)
    {
        var builtDir = FindBuiltPluginDirectory(projectSlug, assemblyName, pluginId);
        var targetDir = Directory.CreateDirectory(Path.Combine(parentDir, pluginId)).FullName;
        var dllName = assemblyName + ".dll";
        File.Copy(Path.Combine(builtDir, dllName), Path.Combine(targetDir, dllName), overwrite: true);
        File.Copy(Path.Combine(builtDir, "manifest.json"), Path.Combine(targetDir, "manifest.json"), overwrite: true);
        return targetDir;
    }

    private static string FindBuiltPluginDirectory(string projectSlug, string assemblyName, string pluginId)
    {
        var dllName = assemblyName + ".dll";
        var candidates = new List<string>();

        // 1. Sibling artifacts layout: <artifacts>/bin/<AssemblyName>/<config>[/net11.0]
        var baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var current = baseDir;
        for (var i = 0; i < 4; i++)
        {
            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
            var sibling = Path.Combine(current, assemblyName);
            if (Directory.Exists(sibling))
            {
                candidates.Add(Path.Combine(sibling, "release"));
                candidates.Add(Path.Combine(sibling, "Release"));
                candidates.Add(Path.Combine(sibling, "debug"));
                candidates.Add(Path.Combine(sibling, "Debug"));
                candidates.Add(Path.Combine(sibling, "Release", "net11.0"));
                candidates.Add(Path.Combine(sibling, "Debug", "net11.0"));
            }
        }

        // 2. Repo tree layout: <repo>/ext/<slug>/bin/{Release,Debug}/net11.0 and <repo>/out/ext/<id>
        var repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            candidates.Add(Path.Combine(repoRoot, "ext", projectSlug, "bin", "Release", "net11.0"));
            candidates.Add(Path.Combine(repoRoot, "ext", projectSlug, "bin", "Debug", "net11.0"));
            candidates.Add(Path.Combine(repoRoot, "out", "ext", pluginId));
        }

        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, dllName)) && File.Exists(Path.Combine(dir, "manifest.json")))
                return dir;
        }

        throw new FileNotFoundException(
            $"未找到已构建的插件输出目录 ({dllName} + manifest.json)。请先构建 ext/{projectSlug}。",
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
                    Directory.Exists(Path.Combine(dir.FullName, "src", "Fufucode.Fui")))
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
        catch
        {
            // Ignore transient cleanup failures.
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DiagramPluginTests failed: " + message);
    }
}
