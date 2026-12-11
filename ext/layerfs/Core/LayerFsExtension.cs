using System.Globalization;
using System.Text.Json;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.LayerFs;

/// <summary>LayerFS 无头部件：桥接环境探测与项目列表的声明式面板。</summary>
public sealed class LayerFsExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var settingsFile = LayerFsSettings.FileIn(scope.Context.DataDirectory);
        var bridgePath = Path.Combine(scope.Context.Directory, "Bridge", "layerfs-bridge.mjs");
        var installScriptPath = Path.Combine(scope.Context.Directory, "install-wsl.sh");
        var dockerfilePath = Path.Combine(scope.Context.Directory, "Runtime.Dockerfile");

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

        scope.AddPanel(new ExtensionPanel(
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

                return new ExtensionPanelSnapshot(
                    "LayerFS",
                    [
                        new ExtensionPanelMetric("平台", OperatingSystem.IsWindows() ? "Windows" : "非 Windows"),
                        new ExtensionPanelMetric("WSL 发行版", settings.Distribution),
                        new ExtensionPanelMetric("桥接脚本", File.Exists(bridgePath) ? "存在" : "缺失"),
                        new ExtensionPanelMetric("安装脚本", File.Exists(installScriptPath) ? "存在" : "缺失"),
                        new ExtensionPanelMetric("容器镜像定义", File.Exists(dockerfilePath) ? "存在" : "缺失"),
                        new ExtensionPanelMetric("环境探测", probeSummary),
                    ],
                    rows,
                    [
                        new ExtensionPanelAction("status", "检查环境", async ct =>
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
                        new ExtensionPanelAction("projects", "查询项目", async ct =>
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

}
