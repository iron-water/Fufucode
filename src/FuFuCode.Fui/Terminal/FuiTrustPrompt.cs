using System.Text;
using FuFuCode.Core;

namespace FuFuCode.Fui;

/// <summary>
/// 项目信任的终端确认。跑在 <see cref="TerminalSurface"/> 之前（控制台还是 cooked 模式），
/// 逐行输出 + 逐键选择，不需要整屏绘制或 raw 模式，所以键不会被会话的输入泵抢走。
/// </summary>
internal static class FuiTrustPrompt
{
    internal enum Choice { Trust, DoNotTrust, Quit }

    /// <summary>列表最多显示的资源数；其余只报总数。</summary>
    private const int MaxListedResources = 8;

    /// <summary>选项标签的显示宽度（单元格），让右侧说明对齐。</summary>
    private const int LabelCells = 14;

    /// <summary>问一次并返回人类的决定；null 表示放弃（不记录任何决定）。</summary>
    internal static ProjectTrustDecision? Ask(ProjectTrustStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var previousEncoding = Console.OutputEncoding;
        var changedEncoding = previousEncoding.CodePage != Encoding.UTF8.CodePage;
        try
        {
            // 终端此时还没由 TerminalSurface 切到 UTF-8：先切，否则中文在非中文代码页上会变成问号。
            if (changedEncoding) Console.OutputEncoding = new UTF8Encoding(false);
            foreach (var line in Lines(status)) Console.WriteLine(line);
            switch (ReadChoice())
            {
                case Choice.Trust:
                    Console.WriteLine("已记录：信任此项目。");
                    return ProjectTrustDecision.Trust;
                case Choice.DoNotTrust:
                    Console.WriteLine("已记录：不信任此项目，项目资源不会加载。");
                    return ProjectTrustDecision.DoNotTrust;
                default:
                    Console.WriteLine("未记录信任决定。");
                    return null;
            }
        }
        finally
        {
            if (changedEncoding)
            {
                try { Console.OutputEncoding = previousEncoding; }
                catch (Exception e) when (e is IOException or InvalidOperationException or NotSupportedException) { }
            }
        }
    }

    /// <summary>提示正文（无界面依赖，可单测）：路径、受保护资源与三个选项。</summary>
    internal static IReadOnlyList<string> Lines(ProjectTrustStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var project = status.ProjectPath;
        var lines = new List<string>
        {
            "",
            "  是否信任此项目？",
            "  " + project,
            "",
            "  检测到以下受保护的项目资源：",
        };
        foreach (var resource in status.ProtectedResources.Take(MaxListedResources))
            lines.Add("    " + Display(resource, project));
        if (status.ProtectedResources.Count > MaxListedResources)
            lines.Add($"    …共 {status.ProtectedResources.Count} 项");
        lines.Add("");
        lines.Add(Option("1", "信任此项目", "允许加载项目技能、脚本与 MCP 配置"));
        lines.Add(Option("2", "不信任此项目", "停用项目技能、脚本与 MCP，照常开始"));
        lines.Add(Option("3", "退出", "不记录信任决定"));
        lines.Add("");
        lines.Add("  按 1 / 2 / 3 或 y / n / q");
        return lines;
    }

    /// <summary>按键到选项的映射（无控制台依赖，可单测）。</summary>
    internal static Choice? ChoiceFor(ConsoleKeyInfo key) => key.Key switch
    {
        ConsoleKey.D1 or ConsoleKey.NumPad1 or ConsoleKey.Y => Choice.Trust,
        ConsoleKey.D2 or ConsoleKey.NumPad2 or ConsoleKey.N => Choice.DoNotTrust,
        ConsoleKey.D3 or ConsoleKey.NumPad3 or ConsoleKey.Q or ConsoleKey.Escape => Choice.Quit,
        _ => key.KeyChar switch
        {
            '1' or 'y' or 'Y' => Choice.Trust,
            '2' or 'n' or 'N' => Choice.DoNotTrust,
            '3' or 'q' or 'Q' => Choice.Quit,
            _ => null
        }
    };

    private static Choice? ReadChoice()
    {
        while (true)
        {
            ConsoleKeyInfo key;
            try { key = Console.ReadKey(intercept: true); }
            catch (Exception e) when (e is InvalidOperationException or IOException or ObjectDisposedException) { return null; }
            if (ChoiceFor(key) is { } choice) return choice;
        }
    }

    private static string Option(string key, string label, string detail) =>
        $"  {key}  {label}{new string(' ', Math.Max(2, LabelCells - TerminalText.Width(label)))}{detail}";

    /// <summary>项目内的资源显示相对路径，项目外的资源保留绝对路径。</summary>
    private static string Display(string resource, string project)
    {
        var root = Path.TrimEndingDirectorySeparator(project) + Path.DirectorySeparatorChar;
        return resource.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? resource[root.Length..] : resource;
    }
}
