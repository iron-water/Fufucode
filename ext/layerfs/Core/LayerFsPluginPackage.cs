using System.Globalization;
using System.Text.Json;
using Fufucode.Core.Plugins;

namespace Fufucode.Plugins.LayerFs;

/// <summary>
/// LayerFS 无头核心插件包：
/// 提供桥接环境探测与项目列表声明式数据面板，不含任何 Avalonia 依赖。
/// </summary>
public sealed class LayerFsPluginPackage : IPluginPackage
{
    public const string PluginId = "workspace.layerfs";

    public string Id => PluginId;
    public string Version => "1.0.0";

    public Task ActivateAsync(IPluginScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();

        var dataRoot = ResolveDataRoot(scope.Context);
        var settingsFile = Path.Combine(dataRoot, "layerfs", "settings.json");
        var bridgePath = Path.Combine(scope.Context.PackageDirectory, "Bridge", "layerfs-bridge.mjs");
        var installScriptPath = Path.Combine(scope.Context.PackageDirectory, "install-wsl.sh");
        var dockerfilePath = Path.Combine(scope.Context.PackageDirectory, "Runtime.Dockerfile");

        var gate = new object();
        var lastProbeSummary = "未检查";
        IReadOnlyList<string> lastRows = [];

        LayerFsSettings LoadSettings()
        {
            try
            {
                if (!File.Exists(settingsFile)) return new LayerFsSettings();
                return JsonSerializer.Deserialize<LayerFsSettings>(File.ReadAllText(settingsFile)) ?? new LayerFsSettings();
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                return new LayerFsSettings();
            }
        }

        string? CheckPrerequisites()
        {
            if (!OperatingSystem.IsWindows())
                return "当前平台不支持 WSL2 桥接。";
            if (!File.Exists(bridgePath))
                return "缺少桥接脚本：Bridge/layerfs-bridge.mjs";
            return null;
        }

        scope.AddDataPanel(new PluginDataPanel(
            PluginId,
            "layerfs.status",
            "LayerFS",
            () =>
            {
                var settings = LoadSettings();
                string probeSummary;
                IReadOnlyList<string> rows;
                lock (gate)
                {
                    probeSummary = lastProbeSummary;
                    rows = lastRows;
                }

                return new PluginDataPanelSnapshot(
                    "LayerFS",
                    [
                        new PluginPanelMetric("平台", OperatingSystem.IsWindows() ? "Windows" : "非 Windows"),
                        new PluginPanelMetric("WSL 发行版", settings.Distribution),
                        new PluginPanelMetric("桥接脚本", File.Exists(bridgePath) ? "存在" : "缺失"),
                        new PluginPanelMetric("安装脚本", File.Exists(installScriptPath) ? "存在" : "缺失"),
                        new PluginPanelMetric("容器镜像定义", File.Exists(dockerfilePath) ? "存在" : "缺失"),
                        new PluginPanelMetric("环境探测", probeSummary),
                    ],
                    rows,
                    [
                        new PluginPanelAction("status", "检查环境", async ct =>
                        {
                            if (CheckPrerequisites() is { } unavailable)
                            {
                                lock (gate)
                                {
                                    lastProbeSummary = "不可用";
                                    lastRows = [unavailable];
                                }
                                return unavailable;
                            }

                            var settingsSnapshot = LoadSettings();
                            try
                            {
                                using var client = new LayerFsClient(bridgePath, settingsSnapshot);
                                var result = await client.CallAsync(new { action = "status" }).WaitAsync(ct);
                                var missingCount = result.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.Array
                                    ? missing.GetArrayLength()
                                    : 0;
                                var dockerLevel = result.TryGetProperty("docker", out var docker) && docker.TryGetProperty("level", out var lvl)
                                    ? lvl.GetString() ?? "unknown"
                                    : "unknown";
                                var dockerVersion = result.TryGetProperty("docker", out docker) && docker.TryGetProperty("version", out var ver)
                                    ? ver.GetString() ?? "-"
                                    : "-";
                                var summary = missingCount == 0 && string.Equals(dockerLevel, "ok", StringComparison.OrdinalIgnoreCase)
                                    ? $"就绪 (Docker {dockerVersion})"
                                    : $"未就绪 (missing={missingCount}, docker={dockerLevel})";

                                lock (gate)
                                {
                                    lastProbeSummary = summary;
                                    lastRows = [$"{settingsSnapshot.Distribution} ({settingsSnapshot.User}) · {summary}"];
                                }
                                return summary;
                            }
                            catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or ArgumentException or JsonException)
                            {
                                var msg = error.Message;
                                lock (gate)
                                {
                                    lastProbeSummary = "失败";
                                    lastRows = [msg];
                                }
                                return msg;
                            }
                        }),
                        new PluginPanelAction("projects", "查询项目", async ct =>
                        {
                            if (CheckPrerequisites() is { } unavailable)
                            {
                                lock (gate)
                                {
                                    lastProbeSummary = "不可用";
                                    lastRows = [unavailable];
                                }
                                return unavailable;
                            }

                            var settingsSnapshot = LoadSettings();
                            try
                            {
                                using var client = new LayerFsClient(bridgePath, settingsSnapshot);
                                var result = await client.CallAsync(new { action = "projects" }).WaitAsync(ct);
                                var projectNames = result.ValueKind == JsonValueKind.Array
                                    ? result.EnumerateArray()
                                        .Select(item => item.TryGetProperty("name", out var n) ? n.GetString() : null)
                                        .Where(n => !string.IsNullOrWhiteSpace(n))
                                        .Cast<string>()
                                        .ToArray()
                                    : Array.Empty<string>();
                                var summary = $"项目数：{projectNames.Length.ToString(CultureInfo.InvariantCulture)}";
                                lock (gate)
                                {
                                    lastProbeSummary = summary;
                                    lastRows = projectNames;
                                }
                                return projectNames.Length == 0 ? "尚无 LayerFS 项目。" : summary;
                            }
                            catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or ArgumentException or JsonException)
                            {
                                var msg = error.Message;
                                lock (gate)
                                {
                                    lastProbeSummary = "失败";
                                    lastRows = [msg];
                                }
                                return msg;
                            }
                        }),
                    ]);
            }));

        return Task.CompletedTask;
    }

    internal static string ResolveDataRoot(PluginPackageContext context) =>
        string.IsNullOrWhiteSpace(context.DataRoot)
            ? Path.GetDirectoryName(Path.GetDirectoryName(context.PackageDirectory)) ?? context.PackageDirectory
            : context.DataRoot;
}
