using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fui;

internal enum FuiChoiceControlKind { Toggle, Slider, Choice, Checkbox }

internal sealed record FuiChoiceControl(
    FuiChoiceControlKind Kind,
    bool BoolValue = false,
    double NumericValue = 0,
    double Min = 0,
    double Max = 100,
    double Step = 1,
    double CoarseStep = 5,
    string ValueLabel = "",
    string? SettingKey = null);

internal sealed record FuiChoice(string Value, string Label, string? Detail = null, string? ParentSessionId = null,
    string? SearchText = null, IReadOnlyList<string>? Efforts = null, string? CurrentEffort = null,
    long? ContextLength = null)
{
    public FuiTreePosition? TreePosition { get; init; }
    public FuiChoiceControl? Control { get; init; }
    public DynamicCapabilityEntry? DynamicCapability { get; init; }
    public ProjectTrustDecision? ProjectTrustDecision { get; init; }
}
internal readonly record struct FuiTreePosition(int Depth, bool? Expanded);
internal enum FuiOverlayKind { Picker, Slash, Outline, Transcript, Copy, Context, Capabilities, Extensions, Mcp, Jobs, Help }
internal sealed record FuiOverlay(string Title, string Query, IReadOnlyList<FuiChoice> Items, int Selected,
    string? Message = null, string? Footer = null, FuiOverlayKind Kind = FuiOverlayKind.Picker,
    string? DetailSelectedOption = null, int DetailScroll = 0);
internal sealed record FuiActionResult(string? Notice = null, ITuiSession? Replacement = null);

internal static class FuiChoiceGroups
{
    private const string Prefix = "__group__:";

    internal static FuiChoice Header(string label) => new(Prefix + label, label);

    internal static bool IsGroup(FuiChoice choice) =>
        choice.Value.StartsWith(Prefix, StringComparison.Ordinal) ||
        choice.Value.StartsWith("settings-group:", StringComparison.Ordinal) ||
        FuiAgentActivityRoster.IsGroupChoice(choice) ||
        FuiContextWorkbench.IsGroupChoice(choice) ||
        FuiRuntimeCatalog.IsGroupChoice(choice);
}

// Selections carry the backend's ID, never a truncated screen label. A replacement is owned by
// the caller only after the action succeeds; a failed switch must leave the active session usable.
internal interface IFuiWorkbenchSession
{
    Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct);
    Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct);
}

internal interface IFuiExtensionSession
{
    FuFuCode.Core.Extensions.ExtensionRuntime Extensions { get; }
    void AttachExtensionInteraction(FuiExtensionInteraction.ISink sink);
    void DetachExtensionInteraction(FuiExtensionInteraction.ISink sink);
}

internal interface IFuiAppSettingsSession
{
    FuFuCode.Core.AppSettingsStore AppSettings { get; }
}
