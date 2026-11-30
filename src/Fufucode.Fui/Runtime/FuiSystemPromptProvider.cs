using System.Reflection;
using Fufucode.Core.Plugins;

namespace Fufucode.Fui;

/// <summary>
/// Preserves exact system-prompt parity between FUI, Desktop App, and CLI.
/// FUI intentionally does NOT inject terminal-only rendering instructions into
/// the immutable system prompt so shared sessions and LLM prompt caches remain
/// byte-for-byte identical across App and FUI.
/// </summary>
internal sealed class FuiSystemPromptProvider(IPluginSystemPromptProvider? plugins) : IPluginSystemPromptProvider
{
    private const string ResourceName = "Fufucode.Fui.RENDERER.md";
    private static readonly Lazy<string> Guide = new(LoadGuide);

    /// <summary>Local documentation reference only; never injected into model prompts.</summary>
    internal static string RenderContract => Guide.Value;

    public string? Current => plugins?.Current;

    private static string LoadGuide()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("FUI renderer guide is missing from the executable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
