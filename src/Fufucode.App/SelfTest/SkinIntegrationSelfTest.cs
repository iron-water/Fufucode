using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Fufucode.App.Features.Skins;
using Fufucode.App.Infrastructure;
using Fufucode.App.Views;

namespace Fufucode.App.SelfTest;

internal static class SkinIntegrationSelfTest
{
    internal static async Task RunAsync(Action<string> pass, Action<string> fail)
    {
        void Check(bool ok, string name) { if (ok) pass("Skins: " + name); else fail("Skins: " + name); }
        string? StoredSkin(WorkbenchAppearance appearance) => JsonNode.Parse(appearance.Serialize())?["skin"]?.GetValue<string>();
        var root = Path.Combine(Path.GetTempPath(), "fufucode-skins-integration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        // 1. 隔离边界：活动皮肤目录仅保留 Fluent，五套老皮肤插件全部隔离并可解释回退。
        Check(SkinCatalog.All.Count == 1 && SkinCatalog.All[0].Id == SkinId.Fluent,
            "active skin catalog contains only Fluent baseline");
        foreach (var legacy in new[] { "metro", "material3", "m3", "aero", "luna", "xp", "liquidglass", "liquid-glass", "glass" })
        {
            var resolved = SkinCatalog.Resolve(legacy);
            Check(!SkinCatalog.TryParse(legacy, out var parsed) && SkinCatalog.IsQuarantined(parsed)
                  && resolved.Skin == SkinId.Fluent && resolved.FellBack && resolved.RequestedKey == legacy,
                $"legacy skin '{legacy}' is quarantined and falls back to Fluent");
        }

        // 2. 配置兼容性：持久化的老皮肤键在读写中保持原值不被静默销毁，运行时回退 Fluent。
        Check(StoredSkin(WorkbenchAppearance.Parse("{\"version\":1,\"surface\":\"flat\"}")) == "fluent",
            "legacy material config gets independent Fluent default");
        Check(StoredSkin(WorkbenchAppearance.Parse("{\"version\":1,\"skin\":\"future-skin\"}")) == "future-skin",
            "unknown skin identity survives parse/serialization");
        var store = new WorkbenchAppearanceStore(Path.Combine(root, "config"));
        store.Replace("{\"version\":1,\"skin\":\"metro\",\"surface\":\"classic\",\"future\":7}", false);
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        store.AttachProject(project);
        store.Replace("{\"version\":1,\"skin\":\"material3\"}", true);
        Check(StoredSkin(store.Current) == "material3" && store.Current.SkinResolution.Skin == SkinId.Fluent
              && store.Current.Surface == "classic",
            "quarantined project skin preserves stored value while resolving to Fluent");
        store.Save(store.Current with { FontSize = 15 }, true);
        Check(JsonNode.Parse(store.ScopeJson(true))?["surface"] is null
              && JsonNode.Parse(store.ScopeJson(false))?["future"]?.GetValue<int>() == 7,
            "ordinary skin-scope edits preserve sparse overlay and unknown fields");
        store.ClearProjectOverrides();
        Check(StoredSkin(store.Current) == "metro" && store.Current.SkinResolution.Skin == SkinId.Fluent,
            "clearing project override restores global skin key and still resolves to Fluent");

        var previousRoot = Program.SelfTestDataRoot;
        Program.SelfTestDataRoot = Path.Combine(root, "app");
        var window = new MainWindow { Width = 1100, Height = 800 };
        window.Show();
        try
        {
            async Task Ready()
            {
                await Task.Delay(80);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            Color? Resource(Window target, string key) => target.TryFindResource(key, target.ActualThemeVariant, out var value)
                ? value switch { ISolidColorBrush brush => brush.Color, Color color => color, _ => null } : null;
            var c = window.CustomizationForTesting;
            void Select(string skin, string theme = "light")
            {
                var json = JsonNode.Parse(c.Current.Serialize())!.AsObject();
                json["skin"] = skin; json["theme"] = theme;
                c.Json = json.ToJsonString(); c.ApplyJson();
            }

            await Ready();
            var baseline = Resource(window, "AppWindowBackground");
            var baseStyles = window.Styles.Count;
            var baseDictionaries = window.Resources.MergedDictionaries.Count;
            Check(!window.FindControl<Border>("CustomStatusBar")!.IsVisible, "fresh main status strip stays hidden");

            // 尝试切换到已隔离的 liquid-glass / aero：不得注入额外皮肤字典或玻璃表面。
            Select("liquid-glass", "dark"); await Ready();
            Check(window.Styles.Count == baseStyles && window.Resources.MergedDictionaries.Count == baseDictionaries,
                "quarantined liquid-glass adds no skin styles or dictionaries");
            Check(!window.GetVisualDescendants().OfType<Features.Skins.LiquidGlass.LiquidGlassSurface>().Any(),
                "quarantined liquid-glass never attaches LiquidGlassSurface");
            Select("aero", "light"); await Ready();
            Check(Resource(window, "AppWindowBackground") == baseline
                  && !window.FindControl<CaptionAssetButton>("CaptionClose")!.UseSkinGlyph,
                "quarantined aero visibly stays on Fluent baseline");

            // 切回 Fluent 并验证基础自定义与渲染帧正常。
            Select("fluent", "dark"); await Ready();
            c.Change(s => s with { Accent = "#087E66" }); await Ready();
            Check(Resource(window, "AppAccent") == Color.Parse("#087E66"), "Fluent custom accent applies cleanly");
            using (var frame = window.CaptureRenderedFrame())
                Check(frame is not null, "Fluent main frame renders cleanly");
        }
        finally { window.Close(); Program.SelfTestDataRoot = previousRoot; }
    }
}
