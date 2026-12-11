using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Backend.Tests;

/// <summary>
/// 上下文注入通道：权限/模式段、APPEND_SYSTEM.md、RULES.md、worktree 与 GEMINI.md 识别。
/// 从 LongHorizonTests 拆出——那个 case 一度塞了 8 个会话、200 多行，改一处要读全文。
/// </summary>
internal static class ContextInjectionTests
{
    internal static async Task RunAsync(Checks checks)
    {
        await PermissionSectionAsync(checks);
        await InstructionChannelsAsync(checks);
        await ContextFileDiscoveryAsync(checks);
    }

    /// <summary>新建临时目录、发一轮、取回系统提示。</summary>
    private static async Task<string> SendAsync(string root, string sessionId, string? mode = null)
    {
        var engine = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("ok"));
        await using var session = new NativeCSharpChatSession(engine, sessionId, "m", workspaceRoot: root);
        // 必须走 SetExecutionModeAsync：构造函数末的 RestoreExecutionMode 会覆盖 engine.Mode。
        if (mode is not null) await session.SetExecutionModeAsync(mode);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); };
        await session.SendAsync("hi");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return engine.GetState().History!.First(m => m.Role == PureAgentRole.System).Content;
    }

    private static string TempRoot(string prefix) =>
        Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));

    private static async Task PermissionSectionAsync(Checks checks)
    {
        var root = TempRoot("fumo-perm-");
        Directory.CreateDirectory(root);
        try
        {
            var system = await SendAsync(root, "perm-1");
            // 模型必须知道自己此刻的模式与审批档位，而不是从工具集变少去猜。
            checks.Check(system.Contains("## 权限与模式", StringComparison.Ordinal) &&
                         system.Contains("模式：常规", StringComparison.Ordinal) &&
                         system.Contains("审批：", StringComparison.Ordinal) &&
                         system.Contains("写入隔离：", StringComparison.Ordinal),
                "系统提示包含权限与模式段");

            // Plan 模式：工具集收窄后不再讲 shell，且模式写明只读。
            var planSystem = await SendAsync(root, "perm-2", mode: "plan");
            checks.Check(planSystem.Contains("模式：Plan（只读探索", StringComparison.Ordinal) &&
                         !planSystem.Contains("run_command 默认在", StringComparison.Ordinal),
                "Plan 模式下写明只读，且不再讲解不存在的 shell 工具");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task InstructionChannelsAsync(Checks checks)
    {
        var root = TempRoot("fumo-channels-");
        Directory.CreateDirectory(Path.Combine(root, ".fumo"));
        try
        {
            File.WriteAllText(Path.Combine(root, ".fumo", "APPEND_SYSTEM.md"), "追加档生效标记。");
            var appended = await SendAsync(root, "channels-1");
            checks.Check(appended.Contains("追加档生效标记", StringComparison.Ordinal) &&
                         appended.Contains("FUMO", StringComparison.Ordinal),
                ".fumo/APPEND_SYSTEM.md 追加到系统提示");

            // SYSTEM.md 整段替换已移除（会把权限段与工具准则一并吞掉）；改由 RULES.md 承载编码规则。
            File.WriteAllText(Path.Combine(root, ".fumo", "RULES.md"), "恒定规则正文生效。");
            var rulesDir = Path.Combine(root, ".fumo", "rules");
            Directory.CreateDirectory(rulesDir);
            File.WriteAllText(Path.Combine(rulesDir, "csharp.md"),
                "---\nname: csharp\nglobs: [\"src/**/*.cs\"]\n---\n# C# 规范\n正文不应进系统提示。\n");
            var rules = await SendAsync(root, "channels-2");
            checks.Check(rules.Contains("恒定规则正文生效", StringComparison.Ordinal),
                "RULES.md（alwaysApply）正文进系统提示");
            checks.Check(rules.Contains("src/**/*.cs", StringComparison.Ordinal) &&
                         !rules.Contains("正文不应进系统提示", StringComparison.Ordinal),
                "声明 globs 的规则只上目录，正文按需拉取");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ContextFileDiscoveryAsync(Checks checks)
    {
        // git worktree：`.git` 是文件而非目录，仍要能识别仓库根并加载该目录的约定。
        var worktreeRoot = TempRoot("fumo-wt-");
        Directory.CreateDirectory(worktreeRoot);
        try
        {
            File.WriteAllText(Path.Combine(worktreeRoot, ".git"), "gitdir: C:/nonexistent/.git/worktrees/x");
            File.WriteAllText(Path.Combine(worktreeRoot, "AGENTS.md"), "# worktree 规则\nworktree 约定生效。");
            var system = await SendAsync(worktreeRoot, "discover-1");
            checks.Check(system.Contains("worktree 约定生效", StringComparison.Ordinal),
                "`.git` 为文件（git worktree）时仍加载该目录约定");
        }
        finally
        {
            Directory.Delete(worktreeRoot, recursive: true);
        }

        // GEMINI.md 与 CLAUDE.md 同一性质：目录里只有它时也要加载。
        var geminiRoot = TempRoot("fumo-gemini-");
        Directory.CreateDirectory(geminiRoot);
        try
        {
            File.WriteAllText(Path.Combine(geminiRoot, "GEMINI.md"), "# Gemini 规则\ngemini 约定生效。");
            var system = await SendAsync(geminiRoot, "discover-2");
            checks.Check(system.Contains("gemini 约定生效", StringComparison.Ordinal),
                "GEMINI.md 与 CLAUDE.md 同级被识别");
        }
        finally
        {
            Directory.Delete(geminiRoot, recursive: true);
        }
    }
}
