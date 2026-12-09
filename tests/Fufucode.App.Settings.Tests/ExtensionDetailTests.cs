using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Integration;
using Fufucode.App.ViewModels;
using Fufucode.Core.Extensions;

namespace Fufucode.App.Settings.Tests;

/// <summary>
/// 设置 → 扩展 → 某扩展：扩展贡献的设置分区与面板经详情页读出、写回与执行动作，
/// 三级路由与面包屑落在扩展名上。宿主侧协议由 Daemon.Tests 用真实宿主覆盖。
/// </summary>
internal static class ExtensionDetailTests
{
    private const string ExtensionId = "tool.detail-fixture";

    public static int Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-detail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        void Check(bool condition, string name) { check(condition, name); passed++; }
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            PluginGatingTests.SeedExtension(extRoot, "detail-fixture", ExtensionId, "详情夹具", ExtensionCategories.Tool);
            var fixture = new FixtureExtension();
            var runtime = new ExtensionRuntime(new()
            {
                DataRoot = dataRoot,
                Face = ExtensionFaces.App,
                Roots = [extRoot],
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    [ExtensionId] = () => [fixture],
                },
                WatchState = false,
            });
            try
            {
                runtime.StartAsync(projectPath: null).GetAwaiter().GetResult();
                var settings = new SettingsPageViewModel { ExtensionRuntimeAccessor = () => runtime };
                settings.Attach(PluginGatingTests.BuildContext(dataRoot));
                var item = settings.MarketplacePlugins.Single(p => p.Id == ExtensionId);
                settings.TogglePluginEnabledAsync(item).GetAwaiter().GetResult();

                settings.SelectCategory("marketplace");
                settings.OpenPage("marketplace.tools");
                Check(settings.ShowMarketplaceGroup && !settings.ShowExtensionDetail, "分类二级页不显示扩展详情");
                settings.OpenExtensionDetail(item);
                Check(settings.ShowExtensionDetail && !settings.ShowMarketplaceGroup &&
                      settings.CurrentPageId == "marketplace.tools.tool~detail-fixture",
                    "打开扩展进入三级页，点号不拆出假层级");
                Check(settings.Breadcrumb == "扩展 › 工具扩展 › 详情夹具", "面包屑落在扩展名上");

                var detail = settings.ExtensionDetail!;
                detail.RefreshAsync().GetAwaiter().GetResult();
                var loaded = detail.Detail!;
                var fields = loaded.Sections.SelectMany(s => s.Fields).ToArray();
                Check(loaded.HostError is null && loaded.Sections.Count == 1 && fields.Length == 4 &&
                      fields.Select(f => f.Kind).SequenceEqual(new[]
                      {
                          ExtensionSettingKind.Toggle, ExtensionSettingKind.Choice,
                          ExtensionSettingKind.Number, ExtensionSettingKind.Text,
                      }) && fields.All(f => f.Origin == ExtensionDetailOrigin.Local),
                    "详情页读出扩展贡献的四类设置项");
                Check(fields[1].Choices.SequenceEqual(new[] { "slow", "fast" }) && fields[2].Min == 1 && fields[2].Max == 10,
                    "选项与数值范围随设置项带出");

                detail.WriteAsync(fields[0], "true").GetAwaiter().GetResult();
                detail.WriteAsync(fields[1], "fast").GetAwaiter().GetResult();
                detail.WriteAsync(fields[2], "7").GetAwaiter().GetResult();
                Check(fixture.Values["enabled"] == "true" && fixture.Values["mode"] == "fast" && fixture.Values["limit"] == "7",
                    "写回走到扩展自己的写入函数");
                var reread = detail.Detail!.Sections.SelectMany(s => s.Fields).ToArray();
                Check(reread[0].Value == "true" && reread[1].Value == "fast" && reread[2].Value == "7",
                    "写回后详情页重新读到新值");

                detail.WriteAsync(fields[2], "99").GetAwaiter().GetResult();
                Check(detail.StatusIsError && detail.Status?.Contains("不能大于") == true && fixture.Values["limit"] == "7",
                    "扩展拒绝的值如实报错且不落盘");

                var panel = detail.Detail!.Panels.Single();
                Check(panel.Title == "状态" && panel.Metrics.Single().Value == "0" && panel.Rows.SequenceEqual(new[] { "就绪" }),
                    "面板快照带出指标与行");
                detail.RunAsync(panel.Actions.Single()).GetAwaiter().GetResult();
                Check(!detail.StatusIsError && detail.Status == "pong 1" &&
                      detail.Detail!.Panels.Single().Metrics.Single().Value == "1",
                    "执行面板动作后显示结果并刷新快照");

                settings.TogglePluginEnabledAsync(item).GetAwaiter().GetResult();
                detail.RefreshAsync().GetAwaiter().GetResult();
                Check(detail.Detail!.Sections.Count == 0 && detail.Detail.Panels.Count == 0,
                    "停用后扩展贡献随之撤销");
            }
            finally
            {
                runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        return passed;
    }

    private sealed class FixtureExtension : IExtension
    {
        public Dictionary<string, string> Values { get; } = new()
        {
            ["enabled"] = "false", ["mode"] = "slow", ["limit"] = "3", ["label"] = "a",
        };
        private int _pings;

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            ExtensionSettingField Field(string key, ExtensionSettingKind kind, IReadOnlyList<string>? choices = null,
                double? min = null, double? max = null) =>
                new(key, key, kind, () => Values[key], (value, _) =>
                {
                    if (kind == ExtensionSettingKind.Number && double.Parse(value) > max)
                        throw new ArgumentException($"'{key}' 不能大于 {max}。");
                    Values[key] = value;
                    return ValueTask.CompletedTask;
                }, choices, min, max);
            scope.AddSettings(new ExtensionSettingsSection("demo", "演示", [
                Field("enabled", ExtensionSettingKind.Toggle),
                Field("mode", ExtensionSettingKind.Choice, ["slow", "fast"]),
                Field("limit", ExtensionSettingKind.Number, min: 1, max: 10),
                Field("label", ExtensionSettingKind.Text),
            ]));
            scope.AddPanel(new ExtensionPanel("status", "状态", () => new ExtensionPanelSnapshot("状态",
                [new ExtensionPanelMetric("ping", _pings.ToString())], ["就绪"],
                [new ExtensionPanelAction("ping", "Ping", _ => ValueTask.FromResult($"pong {++_pings}"))])));
            return Task.CompletedTask;
        }
    }
}
