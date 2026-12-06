namespace Fufucode.Fui.Tests;

internal static class RenderingPromptTests
{
    internal static void Run()
    {
        // Local documentation asset remains readable for developers, but must NOT be injected into FUMO system prompts.
        var guide = FuiSystemPromptProvider.RenderContract;
        Check(guide.Contains("FUI 终端渲染契约", StringComparison.Ordinal), "local renderer reference asset remains intact");

        var passthrough = new FuiSystemPromptProvider(() => "扩展人格保留");
        Check(string.Equals(passthrough.Current, "扩展人格保留", StringComparison.Ordinal),
            "FUI system prompt provider must pass through extension prompts verbatim with zero terminal-only prefix");

        var empty = new FuiSystemPromptProvider(null);
        Check(empty.Current is null, "FUI system prompt provider returns null when no extensions are active (100% App parity)");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
