using System.Reflection;
using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

/// <summary>
/// Adds FUI's concrete rendering contract to every FUMO turn, while preserving
/// the existing live plugin-persona provider.
/// </summary>
internal sealed class FuiSystemPromptProvider(IPluginSystemPromptProvider? plugins) : IPluginSystemPromptProvider
{
    private const string ResourceName = "Fufucode.Fui.RENDERER.md";
    private static readonly Lazy<string> Guide = new(LoadGuide);

    internal static string RenderContract => Guide.Value;

    public string? Current => PluginSystemPromptComposer.AppendTo(Guide.Value, plugins?.Current);

    private static string LoadGuide()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("FUI renderer guide is missing from the executable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
