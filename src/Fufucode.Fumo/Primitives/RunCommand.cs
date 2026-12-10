using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private const int RunCommandMaxResultChars = 48 * 1024;
    private const int CommandOutputTotalChars = 40 * 1024;
    private const int CommandStdoutBaseChars = 30 * 1024;
    private const int CommandStderrBaseChars = 10 * 1024;
    private const int CommandHeadMaxLines = 40;
    private const int CommandTailMaxLines = 120;

    private static readonly Primitive RunCommand = new(new(new("run_command",
            "执行构建、测试等 shell 命令，返回退出码和输出头尾（优先保留尾部错误与摘要）。超时终止进程树并保留已捕获的部分输出。读写优先用文件工具。用 description 说明命令意图供人类审批与审计。",
            """
            {
                "type": "object",
                "properties": {
                    "escalate": { "type": "boolean", "description": "明确请求在写入隔离之外执行，须经当前审批服务。" },
                    "justification": { "type": "string", "description": "配合 escalate 使用：说明为何必须在写入隔离之外执行" },
                    "prefix_rule": {
                        "type": "array",
                        "items": { "type": "string" },
                        "description": "配合 escalate 使用：建议人类按本会话复用的简单命令词元前缀（如 [\"git\", \"pull\"]）；须与 command 开头一致，复合命令与嵌套解释器不会复用"
                    },
                    "command": { "type": "string", "description": "要执行的命令；默认已在当前工作区根目录运行，无需前缀 cd（仅在需更换目录时用 cwd）" },
                    "description": { "type": "string", "description": "用自然语言说明这条命令做什么（例如“运行离线回归测试”），人类审批与审计时展示；不要重复命令原文" },
                    "cwd": { "type": "string", "description": "起始目录，相对路径按工作区解析；工作区外的目录需用户授权" },
                    "shell": { "type": "string", "enum": ["pwsh", "powershell", "cmd", "git-bash", "sh", "bash"], "description": "省略时用系统提示中的默认 shell；只在需要其他语法时指定" },
                    "timeout_seconds": { "type": "integer", "description": "1–3600，省略时用设置中的默认值" }
                },
                "required": ["command"]
            }
            """), ToolEffect.Execute, Detachable: true) { MaxResultChars = RunCommandMaxResultChars },
        static (d, c, t) => d.ExecuteRunCommandAsync(c, t));

    private async Task<PureToolResult> ExecuteRunCommandAsync(PureToolCall call, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
        if (!doc.RootElement.TryGetProperty("command", out var cmdElem) ||
            cmdElem.ValueKind != JsonValueKind.String ||
            cmdElem.GetString() is not { } cmd ||
            string.IsNullOrWhiteSpace(cmd))
            return new PureToolResult(call.Id, false, "缺少必需参数 'command'。");

        // 面向人类的意图描述：审批弹窗与审计展示它，而不是原始命令。缺席不影响执行。
        string? description = null;
        if (doc.RootElement.TryGetProperty("description", out var descElem) && descElem.ValueKind == JsonValueKind.String)
            description = descElem.GetString();

        var escalate = Security.CommandPrefixGrants.IsEscalateRequested(doc.RootElement);
        string? justification = null;
        if (doc.RootElement.TryGetProperty("justification", out var justElem) && justElem.ValueKind == JsonValueKind.String)
            justification = justElem.GetString();

        var workingDirectory = _workspaceRoot;
        if (doc.RootElement.TryGetProperty("cwd", out var cwdElem) && cwdElem.ValueKind == JsonValueKind.String &&
            cwdElem.GetString() is { Length: > 0 } relativeCwd)
        {
            // 工作区外的起始目录须已授权到本会话或由审批绑定到这次调用；此处是启动前的最后复核。
            var resolved = Security.CommandDirectoryGrants.AuthorizeStart(SecurityEvaluator?.CommandDirectories, call,
                _workspaceRoot, relativeCwd, out var cwdError);
            if (resolved is null) return new PureToolResult(call.Id, false, cwdError);
            workingDirectory = resolved;
        }

        var fumo = FumoSettingsProvider?.Invoke() ?? FumoRuntimeSettings.Current;
        // 构建/测试命令经常超过 2 分钟；默认值来自 设置 → 高级（默认 300 秒）。
        var timeoutSeconds = Math.Clamp(fumo.CommandTimeoutSeconds, 1, FumoSettings.MaxCommandTimeoutSeconds);
        if (doc.RootElement.TryGetProperty("timeout_seconds", out var timeoutElem) &&
            timeoutElem.ValueKind != JsonValueKind.Null)
        {
            if (timeoutElem.ValueKind != JsonValueKind.Number ||
                !timeoutElem.TryGetInt32(out var requestedTimeout) ||
                requestedTimeout < 1)
                return new PureToolResult(call.Id, false,
                    $"参数 'timeout_seconds' 必须是 1–{FumoSettings.MaxCommandTimeoutSeconds} 的整数。");
            // 上限 3600 秒：完整构建/测试套件可能远超 10 分钟，600 秒的硬顶会误杀正常任务。
            timeoutSeconds = Math.Clamp(requestedTimeout, 1, FumoSettings.MaxCommandTimeoutSeconds);
        }

        // 模型可按次指定 shell；否则用设置中的默认解释器（未设置时 pwsh 7 → Windows PowerShell → cmd）。
        string? requestedShell = null;
        if (doc.RootElement.TryGetProperty("shell", out var shellElem) && shellElem.ValueKind == JsonValueKind.String &&
            shellElem.GetString() is { Length: > 0 } shellId)
            requestedShell = shellId;
        var shell = CommandShells.Resolve(requestedShell ?? fumo.Shell, out var shellError);
        if (shell is null) return new PureToolResult(call.Id, false, $"无法启动命令解释器：{shellError}");

        string? tempScript;
        ProcessStartInfo psi;
        try
        {
            (psi, tempScript) = CommandShells.CreateStartInfo(shell, cmd, workingDirectory,
                new CommandShellLaunchOptions(fumo.LoadShellProfile, ProcessEnvironment));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PureToolResult(call.Id, false, $"无法准备命令脚本：{ex.Message}");
        }
        try
        {
            return await RunShellProcessAsync(call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                description, escalate, justification, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public Services.KernelServices? CommandServices { get; init; }
    public Func<PureToolCall, ISandboxExecutionService?>? WriteIsolation { get; init; }

    private Task<PureToolResult> RunShellProcessAsync(PureToolCall call, ProcessStartInfo psi, string cmd,
        ResolvedCommandShell shell, string workingDirectory, int timeoutSeconds,
        string? description, bool escalate, string? justification, CancellationToken ct)
    {
        if (WriteIsolation?.Invoke(call) is { } isolated)
            return Isolated();
        if (CommandServices is { } registry && registry.Get<ISandboxExecutionService>() is not null)
            return registry.Call<ISandboxExecutionService, PureToolResult>((provider, token) => new(
                RunProcessAsync(provider.StartAsync, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                    description, escalate, justification, token)), ct).AsTask();
        return RunProcessAsync(LocalCommandProcess.Start, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
            description, escalate, justification, ct);

        async Task<PureToolResult> Isolated()
        {
            var result = await RunProcessAsync(isolated.StartAsync, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                description, escalate, justification, ct).ConfigureAwait(false);
            return result with { Content = "[此命令在写入隔离下执行]\n" + result.Content };
        }
    }

    private async Task<PureToolResult> RunProcessAsync(Func<ProcessStartInfo, CancellationToken, ValueTask<ICommandProcess>> launch,
        PureToolCall call, ProcessStartInfo psi, string cmd,
        ResolvedCommandShell shell, string workingDirectory, int timeoutSeconds,
        string? description, bool escalate, string? justification, CancellationToken ct)
    {
        var scheduledDeadline = InvocationDeadline.Active;
        scheduledDeadline?.SetDefault(TimeSpan.FromSeconds(timeoutSeconds));
        using var timeoutCts = scheduledDeadline is null ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var span = PerfTracer.Step("tool.process", "tool", "run_command");
        span.Tag("command", cmd);
        if (Head(description ?? string.Empty, 120) is { Length: > 0 } intent) span.Tag("description", intent);
        if (escalate) span.Tag("escalate", true);
        if (Head(justification ?? string.Empty, 120) is { Length: > 0 } why) span.Tag("justification", why);
        span.Tag("shell", shell.Kind.Id);
        span.Tag("cwd", workingDirectory);
        span.Tag("timeoutSeconds", timeoutSeconds);

        var startedAt = Stopwatch.GetTimestamp();
        ICommandProcess process;
        try
        {
            process = await launch(psi, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (scheduledDeadline?.IsTimedOut == true || timeoutCts.IsCancellationRequested)
        {
            span.Tag("exitCode", -1);
            span.Tag("timedOut", true);
            span.Fail("timeout");
            InvalidateWorkspaceIndex();
            var reason = scheduledDeadline?.WasOverridden == true
                ? "命令在启动阶段超时，已中止。"
                : $"命令在启动阶段超时（超过 {timeoutSeconds} 秒），已中止。";
            return new PureToolResult(call.Id, false, reason + "\nExitCode: aborted\nSTDOUT:\n\nSTDERR:");
        }
        catch (OperationCanceledException) { span.Cancel(); throw; }
        catch (Exception ex)
        {
            span.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"进程启动失败：{ex.Message}");
        }
        using var owned = process;
        try { HostExecutionAudit?.Invoke(call, "process-started", process.Id); }
        catch
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        span.Tag("startMs", (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

        // 有界读取：只保留头部 32KB 与尾部 32KB，中间内容边读边丢弃（仍需排空管道，防止子进程因管道写满而卡死）。
        var stdoutTask = ReadHeadTailAsync(process.StandardOutput, CommandOutputHeadChars, CommandOutputTailChars, linkedCts.Token);
        var stderrTask = ReadHeadTailAsync(process.StandardError, CommandOutputHeadChars, CommandOutputTailChars, linkedCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception terminationError)
                {
                    throw new IOException("MANAGED_PROCESS_TERMINATION_UNKNOWN: process tree termination was not confirmed.", terminationError);
                }
                timedOut = true;
            }
        }

        // 根进程退出后不能让仍持有 stdout 的后代把排空管道卡住；先终止 Job 中剩余进程。
        if (process.HasExited && process is IJobProcess) process.Kill();
        if (process.HasExited) HostExecutionAudit?.Invoke(call, "process-exited", process.Id);

        // 区分"调度器 InvocationDeadline 超时"与"父回合/用户取消"：
        // 在 KernelScheduler 下 ct 链接了 deadline.Token，若直接看 ct.IsCancellationRequested
        // 会抛出 OperationCanceledException 并丢弃已捕获的部分输出与索引失效。
        var deadlineTimedOut = scheduledDeadline?.IsTimedOut == true;
        if (ct.IsCancellationRequested && !deadlineTimedOut) { span.Cancel(); throw new OperationCanceledException(ct); }
        if (deadlineTimedOut || timeoutCts.IsCancellationRequested) timedOut = true;

        var stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        var stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);

        span.Tag("exitCode", timedOut ? -1 : process.ExitCode);
        span.Tag("timedOut", timedOut);
        span.Tag("stdoutBytes", stdout.TotalChars);
        span.Tag("stderrBytes", stderr.TotalChars);
        span.Tag("dropped", stdout.Dropped || stderr.Dropped);
        // 性能页只带一个有界头部（tag 上限 256 字符），完整输出仍在工具结果里。
        if (Head(stdout.Head, 220) is { Length: > 0 } stdoutHead) span.Tag("stdoutHead", stdoutHead);
        if (Head(stderr.Head, 220) is { Length: > 0 } stderrHead) span.Tag("stderrHead", stderrHead);
        if (timedOut) span.Fail("timeout");
        else if (process.ExitCode != 0) span.Tag("ok", false);

        // 命令可能改动了工作区：文件索引必须失效。
        InvalidateWorkspaceIndex();
        if (timedOut)
        {
            var partial = BuildTimedOutCommandOutput(stdout, stderr);
            var headline = scheduledDeadline?.WasOverridden == true
                ? "命令执行超时已被强行终止。"
                : $"命令执行超时（超过 {timeoutSeconds} 秒）已被强行终止。";
            return new PureToolResult(call.Id, false, headline + "\n" + partial);
        }

        // 进程已启动并运行到退出：非零退出码属于命令自身返回语义，不把 run_command 标记为工具失败。
        var output = BuildCommandOutput(process.ExitCode, stdout, stderr);
        return new PureToolResult(call.Id, true, output) { ExitCode = process.ExitCode };
    }

    private const int CommandOutputHeadChars = 32 * 1024;
    private const int CommandOutputTailChars = 32 * 1024;

    private static string Head(string value, int limit) =>
        value.Length <= limit ? value : value[..SafeSliceLength(value, limit)];

    internal readonly record struct CapturedOutput(string Head, string Tail, bool Dropped, long TotalChars);

    /// <summary>
    /// 读取命令输出：头部累积到 headLimit；其后内容进入尾部环形缓冲（tailLimit），溢出时丢弃最旧的尾部字符。
    /// 只统计总长度，不保留中间内容，内存上限约 headLimit + tailLimit。
    /// </summary>
    private static async Task<CapturedOutput> ReadHeadTailAsync(StreamReader reader, int headLimit, int tailLimit,
        CancellationToken ct)
    {
        var head = new StringBuilder(capacity: Math.Min(headLimit, 8192));
        var tail = new CircularCharBuffer(tailLimit);
        var buffer = new char[8192];
        long total = 0;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                var toHead = Math.Min(read, headLimit - head.Length);
                if (toHead > 0) head.Append(buffer, 0, toHead);
                if (toHead < read) tail.Append(buffer.AsSpan(toHead, read - toHead));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return new CapturedOutput(head.ToString(), tail.ToString(), total > (long)headLimit + tailLimit, total);
    }

    private static async Task<CapturedOutput> SafeReadAsync(Task<CapturedOutput> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return new CapturedOutput(string.Empty, string.Empty, false, 0); }
    }

    private static readonly System.Text.RegularExpressions.Regex AnsiEscapeRegex = new(
        @"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[@-Z\\-_]|\x9B[0-?]*[ -/]*[@-~]",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string StripAnsi(string text) =>
        string.IsNullOrEmpty(text) ? text : AnsiEscapeRegex.Replace(text, string.Empty);

    internal static string BuildCommandOutput(int exitCode, CapturedOutput stdout, CapturedOutput stderr) =>
        BuildCommandOutputCore(exitCode, stdout, stderr, timedOut: false);

    internal static string BuildTimedOutCommandOutput(CapturedOutput stdout, CapturedOutput stderr) =>
        BuildCommandOutputCore(-1, stdout, stderr, timedOut: true);

    private static string BuildCommandOutputCore(int exitCode, CapturedOutput stdout, CapturedOutput stderr, bool timedOut)
    {
        // 动态共享 40KB 输出池：另一条流为空或很短时，把富余预算让给真正有输出的流（如 stderr 编译报错）。
        var stdOutNeed = (int)Math.Min(stdout.TotalChars, CommandOutputTotalChars);
        var stdErrNeed = (int)Math.Min(stderr.TotalChars, CommandOutputTotalChars);
        int outBudget;
        int errBudget;
        if (stdOutNeed + stdErrNeed <= CommandOutputTotalChars)
        {
            outBudget = CommandOutputTotalChars;
            errBudget = CommandOutputTotalChars;
        }
        else if (stdErrNeed <= CommandStderrBaseChars)
        {
            errBudget = stdErrNeed;
            outBudget = CommandOutputTotalChars - errBudget;
        }
        else if (stdOutNeed <= CommandStdoutBaseChars)
        {
            outBudget = stdOutNeed;
            errBudget = CommandOutputTotalChars - outBudget;
        }
        else
        {
            outBudget = CommandStdoutBaseChars;
            errBudget = CommandStderrBaseChars;
        }

        var outText = StripAnsi(FormatCapturedOutput(stdout, outBudget));
        var errText = StripAnsi(FormatCapturedOutput(stderr, errBudget));
        var code = timedOut
            ? "aborted"
            : exitCode < 0
                ? $"{exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)} (0x{unchecked((uint)exitCode):X8})"
                : exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"ExitCode: {code}\nSTDOUT:\n{outText}\nSTDERR:\n{errText}".Trim();
    }

    /// <summary>把“头部 + 尾部”的有界快照格式化成与 <see cref="TruncateOutput"/> 相同形状的显示文本（头 1/3、尾 2/3）。</summary>
    internal static string FormatCapturedOutput(CapturedOutput captured, int maxChars)
    {
        // 未超出 head+tail 容量时，两段拼起来就是完整输出。
        if (captured.TotalChars <= captured.Head.Length + captured.Tail.Length)
            return TruncateOutput(captured.Head + captured.Tail, maxChars);

        var headBudget = Math.Max(1, maxChars / 3);
        var tailBudget = Math.Max(1, maxChars - headBudget);

        var head = new StringBuilder();
        var used = 0;
        foreach (var line in captured.Head.Split('\n').Take(CommandHeadMaxLines))
        {
            if (used + line.Length + 1 > headBudget) break;
            head.Append(line).Append('\n');
            used += line.Length + 1;
        }
        // 单行超长导致 0 行入选时退回安全字符切片，避免返回空白头。
        if (head.Length == 0 && captured.Head.Length > 0)
            head.Append(captured.Head, 0, SafeSliceLength(captured.Head, headBudget)).Append('\n');

        var tailLines = new List<string>();
        used = 0;
        foreach (var line in captured.Tail.Split('\n').TakeLast(CommandTailMaxLines).Reverse())
        {
            if (used + line.Length + 1 > tailBudget) break;
            tailLines.Add(line);
            used += line.Length + 1;
        }
        var tail = new StringBuilder(used);
        if (tailLines.Count > 0)
        {
            for (var i = tailLines.Count - 1; i >= 0; i--)
                tail.Append(tailLines[i]).Append('\n');
        }
        else if (captured.Tail.Length > 0)
        {
            var start = SafeTailSliceStart(captured.Tail, Math.Max(0, captured.Tail.Length - tailBudget));
            tail.Append(captured.Tail, start, captured.Tail.Length - start).Append('\n');
        }

        // 统计实际未展示的全部字符数（含环形缓冲丢弃与头尾二次裁剪部分）。
        var shownChars = (long)head.Length + tail.Length;
        var omitted = Math.Max(0, captured.TotalChars - shownChars);
        return head + $"\n... [中间内容已折叠截断（总输出 {captured.TotalChars} 字符，折叠 {omitted} 字符）] ...\n\n" + tail;
    }

    internal static string TruncateOutput(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;

        var headBudget = Math.Max(1, maxChars / 3);
        var tailBudget = Math.Max(1, maxChars - headBudget);

        // 不切分整串：逐行扫描，先收集头部，再从末尾反向收集尾部（头 1/3、尾 2/3，优先保留尾部错误与摘要）。
        var head = new StringBuilder();
        var used = 0;
        var lineCount = 0;
        var headKept = 0;
        var headDone = false;
        var pos = 0;
        while (pos <= text.Length)
        {
            var newline = text.IndexOf('\n', pos);
            var end = newline < 0 ? text.Length : newline;
            lineCount++;
            var lineLength = end - pos;
            if (!headDone)
            {
                if (headKept >= CommandHeadMaxLines || used + lineLength + 1 > headBudget) headDone = true;
                else
                {
                    head.Append(text, pos, lineLength).Append('\n');
                    used += lineLength + 1;
                    headKept++;
                }
            }
            if (newline < 0) break;
            pos = newline + 1;
        }

        if (lineCount <= CommandHeadMaxLines + CommandTailMaxLines)
        {
            var headSlice = SafeSliceLength(text, headBudget);
            var tailStart = SafeTailSliceStart(text, Math.Max(headSlice, text.Length - tailBudget));
            if (tailStart <= headSlice)
                return text[..SafeSliceLength(text, maxChars)] + $"\n... [已截断，总长度 {text.Length} 字符] ...";
            var omittedChars = text.Length - headSlice - (text.Length - tailStart);
            return text[..headSlice] +
                   $"\n... [中间 {omittedChars} 字符已折叠截断（总长度 {text.Length} 字符）] ...\n" +
                   text[tailStart..];
        }

        var tailSegments = new List<(int Start, int Length)>();
        used = 0;
        var lineStart = text.Length;
        if (lineStart > 0 && text[^1] != '\n')
        {
            var lastNewline = text.LastIndexOf('\n');
            lineStart = lastNewline < 0 ? 0 : lastNewline + 1;
        }
        var lineEnd = text.Length;
        var maxTailLines = Math.Min(CommandTailMaxLines, lineCount - headKept);
        for (var examined = 0; examined < maxTailLines; examined++)
        {
            var lineLength = lineEnd - lineStart;
            if (used + lineLength + 1 > tailBudget) break;
            tailSegments.Add((lineStart, lineLength));
            used += lineLength + 1;
            if (lineStart == 0) break;
            var newline = lineStart - 1;
            lineEnd = newline;
            lineStart = newline == 0 ? 0 : text.LastIndexOf('\n', newline - 1) + 1;
        }

        if (head.Length == 0)
        {
            head.Append(text, 0, SafeSliceLength(text, headBudget)).Append('\n');
            headKept = 1;
        }

        var tail = new StringBuilder(used);
        var tailKept = tailSegments.Count;
        if (tailSegments.Count > 0)
        {
            for (var i = tailSegments.Count - 1; i >= 0; i--)
                tail.Append(text, tailSegments[i].Start, tailSegments[i].Length).Append('\n');
        }
        else
        {
            var start = SafeTailSliceStart(text, Math.Max(0, text.Length - tailBudget));
            tail.Append(text, start, text.Length - start).Append('\n');
            tailKept = 1;
        }

        var omitted = Math.Max(0, lineCount - headKept - tailKept);
        return head + $"\n... [中间 {omitted} 行已折叠截断（总输出 {text.Length} 字符）] ...\n\n" + tail;
    }

    /// <summary>固定容量字符环形缓冲：追加 O(1)，溢出时丢弃最旧字符，只保留最近 tailLimit 个字符。</summary>
    private sealed class CircularCharBuffer(int capacity)
    {
        private readonly char[] _buffer = new char[capacity];
        private int _start;
        private int _count;

        public void Append(ReadOnlySpan<char> source)
        {
            while (!source.IsEmpty)
            {
                // 保留最近 capacity 个字符：先丢弃放不下的最旧字符，再写入。
                var overflow = _count + source.Length - capacity;
                var drop = overflow > 0 ? Math.Min(overflow, _count) : 0;
                _start = (_start + drop) % capacity;
                _count -= drop;

                var take = Math.Min(source.Length, capacity - _count);
                var write = (_start + _count) % capacity;
                var first = Math.Min(take, capacity - write);
                source[..first].CopyTo(_buffer.AsSpan(write, first));
                if (take > first) source.Slice(first, take - first).CopyTo(_buffer);
                _count += take;
                source = source[take..];
            }
        }

        public override string ToString()
        {
            if (_count == 0) return string.Empty;
            var first = Math.Min(_count, capacity - _start);
            return first == _count
                ? new string(_buffer, _start, _count)
                : string.Concat(_buffer.AsSpan(_start, first), _buffer.AsSpan(0, _count - first));
        }
    }

    private static int SafeSliceLength(string text, int length)
    {
        if (length <= 0) return 0;
        if (length >= text.Length) return text.Length;
        // 不要劈开代理对。
        return char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
    }

    private static int SafeTailSliceStart(string text, int start)
    {
        if (start <= 0) return 0;
        if (start >= text.Length) return text.Length;
        return char.IsLowSurrogate(text[start]) ? start + 1 : start;
    }
}
