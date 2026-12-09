namespace Fufucode.Core;

/// <summary>
/// FUMO 内核的高级设置（设置 → 高级）。
/// Shell 为空时按 PowerShell 7 → Windows PowerShell → cmd 取第一个存在的；显式设置时只用该解释器。
/// </summary>
public sealed record FumoSettings(
    string? Shell = null,
    // 是否加载解释器的用户配置（PowerShell $PROFILE、cmd AutoRun、bash --login）；默认关闭，命令可复现且启动快。
    bool LoadShellProfile = false,
    // run_command 未指定 timeout_seconds 时的超时（秒）。
    int CommandTimeoutSeconds = FumoSettings.DefaultCommandTimeoutSeconds,
    // 允许模型通过线协议使用自身服务端联网搜索（不新增内核工具，不支持时自动降级）。
    bool NativeWebSearch = true,
    // 影子 Git 检查点模式：auto（默认，自动护栏与规模熔断）| on（开启，绕过默认规模熔断）| off（关闭）。
    string Checkpoints = FumoSettings.CheckpointsAuto,
    // 项目约定（AGENTS.md / CLAUDE.md / GEMINI.md 及祖先链）注入系统提示的总字符预算；项目 .fumo/kernel.json 可覆盖。
    int ProjectDocMaxChars = FumoSettings.DefaultProjectDocMaxChars,
    // RULES.md 恒定生效规则正文的总字符预算；项目 .fumo/kernel.json 可覆盖。
    int RulesMaxChars = FumoSettings.DefaultRulesMaxChars)
{
    public const int DefaultCommandTimeoutSeconds = 300;
    public const int MaxCommandTimeoutSeconds = 3600;
    public const int DefaultProjectDocMaxChars = 32_000;
    public const int MaxProjectDocMaxChars = 200_000;
    public const int DefaultRulesMaxChars = 8_000;
    public const int MaxRulesMaxChars = 100_000;
    public const string CheckpointsAuto = "auto";
    public const string CheckpointsOn = "on";
    public const string CheckpointsOff = "off";

    public static IReadOnlyList<string> CheckpointsModes { get; } =
        [CheckpointsAuto, CheckpointsOn, CheckpointsOff];

    public string EffectiveCheckpoints =>
        string.IsNullOrWhiteSpace(Checkpoints) ? CheckpointsAuto : Checkpoints;

    public static bool IsValidCheckpointsMode(string? value) =>
        value is CheckpointsAuto or CheckpointsOn or CheckpointsOff;

    public static string NormalizeCheckpointsMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return CheckpointsAuto;
        var normalized = value.Trim().ToLowerInvariant();
        if (!IsValidCheckpointsMode(normalized))
            throw new ArgumentException($"不支持的影子 Git 检查点模式：{value}。可选：auto、on、off。");
        return normalized;
    }
}
