using Fufucode.Core.Plugins;

namespace Fufucode.Fui.Tests;

internal static class RenderingPromptTests
{
    internal static void Run()
    {
        var guide = FuiSystemPromptProvider.RenderContract;
        foreach (var marker in new[]
                 {
                     "FUI 终端渲染契约", "GFM 表格", "csharp", "LaTeX", "mermaid", "SIXEL",
                     "不要输出 ANSI/OSC", "Shift+Tab"
                 })
        {
            if (!guide.Contains(marker, StringComparison.Ordinal))
                throw new Exception($"FUI renderer guide lost marker: {marker}");
        }

        var provider = new FuiSystemPromptProvider(new StaticPrompt("插件人格保留"));
        Check(provider.Current!.StartsWith("FUI 终端渲染契约", StringComparison.Ordinal) ||
              provider.Current.Contains("# FUI 终端渲染契约", StringComparison.Ordinal),
            "renderer guide is the primary FUI prompt");
        Check(provider.Current.Contains("插件人格保留", StringComparison.Ordinal),
            "plugin personas survive the renderer prompt");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class StaticPrompt(string text) : IPluginSystemPromptProvider
    {
        public string? Current => text;
    }
}
