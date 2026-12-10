using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.Core.Diagnostics;

namespace Fufucode.Core.Backend;

/// <summary>
/// 纯 C# 原生 Agent 执行循环（Agent Loop 状态机）：
/// 对标 Claude Code / ClawSharp 的多轮工具迭代架构。
/// 循环执行：[请求模型] -> [调度工具] -> [回填结果入上下文] -> [再次请求模型]，直至终态或最大轮次。
/// </summary>
public sealed class NativeAgentLoop
{
    private IPureModelClient _modelClient;
    private readonly IPureToolDispatcher? _toolDispatcher;
    private int? _maxIterations;
    private bool _streamingEnabled;

    /// <summary>
    /// 可选的模型调用轮次预算。null 表示由模型终态、取消、超时或外部宿主结束。
    /// 这是测试/无人值守脚本的显式保险丝，不是交互主会话的默认终止条件。
    /// </summary>
    public int? MaxIterations
    {
        get => _maxIterations;
        set => _maxIterations = value is > 0 ? value : null;
    }

    /// <summary>通过增量回调观察模型的文本与工具分片（默认关闭，仅走一次性请求）。</summary>
    public bool StreamingEnabled => _streamingEnabled;

    /// <summary>已完成的一次模型请求次数（含无工具调用的终态轮）。</summary>
    public int CompletedModelCalls { get; private set; }

    public NativeAgentLoop(
        IPureModelClient modelClient,
        IPureToolDispatcher? toolDispatcher = null,
        int? maxIterations = null,
        bool enableStreaming = true)
    {
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        _toolDispatcher = toolDispatcher;
        _maxIterations = maxIterations is > 0 ? maxIterations : null;
        // 只有客户端真正声明支持流式时才启用流式路径，避免对旧的 IPureModelClient 实现在运行时失败。
        _streamingEnabled = enableStreaming && modelClient is IStreamingModelClient;
    }

    /// <summary>
    /// Replaces the endpoint client only between turns. Preserve loop limits and
    /// counters; streaming capability follows the new client.
    /// </summary>
    public void SetModelClient(IPureModelClient modelClient)
    {
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        _streamingEnabled = modelClient is IStreamingModelClient;
    }

    public async Task<PureAgentTurnResult> ExecuteLoopAsync(List<PureAgentMessage> conversationHistory,
        IReadOnlyList<string> toolNames, string? modelId, LoopOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new();
        long tokens = 0;
        ArgumentNullException.ThrowIfNull(conversationHistory);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(toolNames);
        // 固定本回合声明，避免请求在途或审批期间调用方修改集合扩展执行权限。
        toolNames = Array.AsReadOnly(toolNames.ToArray());
        var declaredToolNames = new HashSet<string>(toolNames, StringComparer.Ordinal);
        var definitions = options.ToolDefinitions is { } defs ? Array.AsReadOnly(defs.ToArray()) : null;

        CapabilityDescriptor Describe(PureToolCall call) => options.Describe(call.Name);
        var allToolResults = new List<PureToolResult>();
        PureUsage? lastUsage = null;
        var iterations = 0;

        while (true)
        {
            iterations++;
            cancellationToken.ThrowIfCancellationRequested();
            using var iterationSpan = PerfTracer.Step("agent.iteration", "n", PerfTracer.Invariant(iterations));

            if ((_maxIterations is { } budget && iterations > budget) || options.Budget.Tokens is { } limit && tokens >= limit)
            {
                var budgetText = $"[外部任务轮次预算已耗尽（轮次或 token）。当前执行在工具调用后停止，" +
                                 "结果可能未完成；请检查已完成的工具结果后继续。]";
                var budgetResponse = PureModelResponse.FromText(budgetText);
                var budgetMsg = new PureAgentMessage(PureAgentRole.Assistant, budgetText);
                conversationHistory.Add(budgetMsg);
                options.OnMessageAppended?.Invoke(budgetMsg);
                return new PureAgentTurnResult(PureAgentTurnStatus.Completed, budgetResponse, allToolResults,
                    "外部任务轮次预算已耗尽", lastUsage, Truncated: true);
            }

            // 交互主会话不注入人为的预算提示，也不在最后一轮禁用工具。
            // 没有显式预算时只受取消、模型错误、工具超时和模型自身终态控制。
            // Steer：在下一轮模型请求之前注入用户插队消息。
            while (NextSteering(options.TakeSteeringMessage, options.TakeSteering) is { } steerMsg)
            {
                conversationHistory.Add(steerMsg);
                options.OnMessageAppended?.Invoke(steerMsg);
            }

            // 每轮请求前给宿主一次准备机会（上下文压缩等）。必须在历史写入之后、
            // 请求序列化之前执行，且不能改变本轮已经追加的用户/工具消息语义。
            if (options.PrepareRequest is not null)
                await options.PrepareRequest(cancellationToken).ConfigureAwait(false);

            // 直接引用实时历史列表发送请求；所有变更都发生在 await 之后、请求序列化之前，
            // 因此模型客户端看到的是一致的前缀（回合闸门保证无并发写者）。
            var frame = options.Frame?.Invoke();
            var roundNames = frame?.Names ?? toolNames;
            var roundDefinitions = frame?.Tools ?? definitions;
            declaredToolNames = new(roundNames, StringComparer.Ordinal);
            var requestModel = frame?.Model ?? modelId;
            var requestMessages = options.ImageInput?.Invoke(requestModel) == false
                ? WithoutImages(conversationHistory)
                : conversationHistory.ToArray();
            var request = new PureModelRequest(requestMessages, roundNames, requestModel, roundDefinitions,
                frame is null ? options.ReasoningEffort : frame.Reasoning,
                NativeWebSearch: frame?.NativeWebSearch ?? options.NativeWebSearch);
            RequestContext? context = null;
            PureModelResponse response;
            try
            {
                using (var modelSpan = PerfTracer.Step("model.request", "tools", PerfTracer.Invariant(roundNames.Count)))
                {
                    modelSpan.Tag("model", requestModel);
                    modelSpan.Tag("streaming", _streamingEnabled);
                    modelSpan.Tag("historyMessages", conversationHistory.Count);
                    modelSpan.PublishProgress();
                    try
                    {
                        context = RequestContextCapture.Capture(request, options.ContextCapacity?.Invoke(request.ModelId));
                        options.RecordEvent?.Invoke(new("model-request") { Request = context });
                        response = await RequestModelAsync(request, options.StreamCallbacks, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { modelSpan.Cancel(); throw; }
                    catch (Exception error) { modelSpan.Fail(error.GetType().Name); throw; }
                }
                CompletedModelCalls++;
                tokens += response.Usage?.TotalTokens ?? (response.Usage?.InputTokens ?? 0) + (response.Usage?.OutputTokens ?? 0);
                lastUsage = response.Usage ?? lastUsage;
                if (response.Usage is { IsEmpty: false } usage) options.OnModelUsage?.Invoke(usage);
                iterationSpan.Tag("toolCalls", response.ToolCalls.Count);
            }
            catch (OperationCanceledException)
            {
                if (context != null) options.RecordEvent?.Invoke(new("request-failed", Detail: "本次请求已取消"));
                iterationSpan.Cancel();
                throw;
            }
            catch (ModelClientException ex) when (options.RecoverFromContextOverflow is not null &&
                                                  IsContextOverflow(ex))
            {
                // 上下文超限是可恢复错误：压缩一次后重试本轮，而不是把长任务判死。
                iterationSpan.Tag("contextOverflow", true);
                options.RecordEvent?.Invoke(new("request-failed", Detail: "本次请求超出上下文窗口"));
                if (await options.RecoverFromContextOverflow(cancellationToken).ConfigureAwait(false))
                    continue;
                return new PureAgentTurnResult(
                    PureAgentTurnStatus.Failed,
                    new PureModelResponse(null, Array.Empty<PureToolCall>()),
                    allToolResults,
                    ex.Message);
            }
            catch (Exception ex)
            {
                if (context != null) options.RecordEvent?.Invoke(new("request-failed", Detail: "本次请求失败"));
                return new PureAgentTurnResult(
                    PureAgentTurnStatus.Failed,
                    new PureModelResponse(null, Array.Empty<PureToolCall>()),
                    allToolResults,
                    ex.Message);
            }

            // 1. 没有工具调用才表示模型给出了终态回复。
            // 显式预算在本轮仍允许工具调用；下一次迭代会返回预算耗尽状态，
            // 不把未执行的工具请求伪装成完成。
            if (response.ToolCalls.Count == 0)
            {
                var finalText = response.Text ?? "";
                var finalMsg = new PureAgentMessage(PureAgentRole.Assistant, finalText,
                    Usage: response.Usage)
                {
                    EntryId = context.ResponseId,
                    ReasoningContent = response.ReasoningContent,
                    ProviderState = response.ProviderState,
                    WebSearches = response.WebSearches,
                };
                conversationHistory.Add(finalMsg);
                options.OnMessageAppended?.Invoke(finalMsg);
                if(options.EndRound is not null) await options.EndRound(cancellationToken);
                // 纯文本流期间也允许插话：模型本轮结束不代表在途用户输入已处理。
                // 先将它入历史，再继续请求，避免留到用户下一次发送才生效。
                if (NextSteering(options.TakeSteeringMessage, options.TakeSteering) is { } userMessage)
                {
                    conversationHistory.Add(userMessage);
                    options.OnMessageAppended?.Invoke(userMessage);
                    continue;
                }
                return new PureAgentTurnResult(PureAgentTurnStatus.Completed,
                    response with { Text = finalText },
                    allToolResults,
                    Usage: lastUsage);
            }

            // 2. 模型请求调用工具：先将带有 ToolCalls 的 Assistant 消息入库
            if (response.ToolCalls.Any(c => string.IsNullOrWhiteSpace(c.Id)) ||
                response.ToolCalls.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != response.ToolCalls.Count)
            {
                options.RecordEvent?.Invoke(new("request-failed", Detail: "模型返回无效的工具调用") { Usage = response.Usage });
                return new(PureAgentTurnStatus.Failed, response, allToolResults, "模型返回了空或重复的工具调用 ID。");
            }
            var assistantToolMsg = new PureAgentMessage(
                PureAgentRole.Assistant,
                response.Text ?? "",
                ToolCalls: response.ToolCalls,
                Usage: response.Usage)
            {
                EntryId = context.ResponseId,
                ReasoningContent = response.ReasoningContent,
                ProviderState = response.ProviderState,
                WebSearches = response.WebSearches,
            };
            conversationHistory.Add(assistantToolMsg);
            options.OnMessageAppended?.Invoke(assistantToolMsg);

            // 3. 执行工具调用：只读安全工具并发并行执行，写操作独占串行执行，结果严格保序回填
            //    索引遍历响应中的调用快照；历史在循环中追加不影响正在遍历的 callList。
            if (_toolDispatcher is null)
            {
                foreach (var call in response.ToolCalls)
                {
                    var failRes = new PureToolResult(call.Id, false, "当前未配置工具调度器，无法执行工具。");
                    allToolResults.Add(failRes);
                    options.OnToolCompleted?.Invoke(call, failRes);
                    var failMsg = new PureAgentMessage(PureAgentRole.Tool, failRes.Content, ToolCallId: call.Id)
                    {
                        ToolIsError = true,
                    };
                    conversationHistory.Add(failMsg);
                    options.OnMessageAppended?.Invoke(failMsg);
                }
            }
            else
            {
                var callList = response.ToolCalls;

                void Record(PureToolCall call, PureToolResult result)
                {
                    result = result with { Id = call.Id };
                    allToolResults.Add(result);
                    var descriptor = Describe(call);
                    var sequence = options.RecordEvent?.Invoke(new("result", Call: call, Result: result, ExternalEffects: descriptor.ExternalEffects));
                    // 合成结果只补协议配对；UI 在回合终态发 Cancelled，不伪造工具已执行结束。
                    if (!result.Cancelled) options.OnToolCompleted?.Invoke(call, result);
                    var toolImages = result.Images is { Count: > 0 } imgs ? imgs : null;
                    var toolMsg = new PureAgentMessage(PureAgentRole.Tool,
                        PruneToolResult(result.Content, options.Parameters, sequence, descriptor.MaxResultChars),
                        ToolCallId: call.Id, Images: toolImages)
                    {
                        ToolIsError = !result.Success,
                        ToolCancelled = result.Cancelled ? true : null,
                        ToolExitCode = result.ExitCode,
                    };
                    conversationHistory.Add(toolMsg);
                    options.OnMessageAppended?.Invoke(toolMsg);
                }

                PureToolResult? Denied(PureToolCall call)
                {
                    if (!declaredToolNames.Contains(call.Name) || roundDefinitions is not null && !roundDefinitions.Any(d => d.Name == call.Name))
                        return new PureToolResult(call.Id, false,
                            $"<tool_use_error>本次请求未声明工具 '{call.Name}'。</tool_use_error>");
                    if (options.CurrentMode?.Invoke() == PermissionMode.Plan &&
                        !Describe(call).PlanSafeFor(call))
                        return new PureToolResult(call.Id, false,
                            $"<tool_use_error>Plan 模式禁止执行工具 '{call.Name}'。</tool_use_error>");
                    return null;
                }

                async Task<PureToolResult> ExecuteOneAsync(PureToolCall call, CancellationToken toolToken)
                {
                    toolToken.ThrowIfCancellationRequested();
                    if (Denied(call) is { } denied) return denied;
                    var needsApproval = !Describe(call).PlanSafeFor(call);
                    using var toolSpan = PerfTracer.Step("tool", "tool", call.Name);
                    if (_toolDispatcher is IGuardedToolDispatcher guarded)
                        return await guarded.ExecuteCheckedAsync(call, options.ApprovalGate, needsApproval,
                            () => Denied(call), toolToken).ConfigureAwait(false);
                    if (options.ApprovalGate is not null && needsApproval)
                    {
                        bool approved;
                        using (var approvalSpan = PerfTracer.Step("tool.approval", "tool", call.Name))
                        {
                            approvalSpan.Tag("safe", Describe(call).PlanSafeFor(call));
                            approved = await options.ApprovalGate(call, toolToken).ConfigureAwait(false);
                            approvalSpan.Tag("approved", approved);
                            if (!approved) approvalSpan.Cancel();
                        }
                        if (!approved)
                        {
                            toolSpan.Fail("approval_denied");
                            toolSpan.Tag("ok", false);
                            return new PureToolResult(call.Id, false,
                                "<tool_use_error>用户拒绝了本次工具调用。</tool_use_error>");
                        }
                    }

                    try
                    {
                        toolToken.ThrowIfCancellationRequested();
                        // 审批等待期间模式可能已经切换；所有外层路由都必须重新过门。
                        if (Denied(call) is { } changed) return changed;
                        var result = await _toolDispatcher.DispatchAsync(call, toolToken).ConfigureAwait(false);
                        toolSpan.Tag("ok", result.Success);
                        toolSpan.Tag("outputChars", result.Content?.Length ?? 0);
                        if (!result.Success) toolSpan.Fail("tool_failed");
                        return result;
                    }
                    catch (OperationCanceledException) { toolSpan.Cancel(); throw; }
                    catch (Exception ex)
                    {
                        toolSpan.Fail(ex.GetType().Name);
                        return new PureToolResult(call.Id, false,
                            $"<tool_use_error>工具执行异常: {ex.Message}</tool_use_error>");
                    }
                }

                var results = await (options.Execution ?? new KernelScheduler()).RunAsync(callList, Describe,
                    options.Workspace, ExecuteOneAsync, options, cancellationToken).ConfigureAwait(false);
                for (int i = 0; i < results.Length; i++) Record(callList[i], results[i]);
                if(options.EndRound is not null) await options.EndRound(CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
            }

            // 4. 结果已全部按序回填，继续进入下一轮循环，再次请求模型！
        }
    }

    private static PureAgentMessage? NextSteering(
        Func<PureAgentMessage?>? takeSteeringMessage,
        Func<string?>? takeSteering)
    {
        if (takeSteeringMessage?.Invoke() is { } rich) return rich;
        return takeSteering?.Invoke() is { Length: > 0 } text
            ? new PureAgentMessage(PureAgentRole.User, text)
            : null;
    }

    /// <summary>
    /// 判断模型错误是否为“上下文超限”。不同网关的措辞不一致，因此同时看错误码、
    /// 错误体与消息，但必须命中上下文/长度语义，不能把所有 400 都当成可压缩恢复。
    /// </summary>
    public static bool IsContextOverflow(ModelClientException error)
    {
        if (error.Kind is not (ModelClientErrorKind.InvalidRequest or ModelClientErrorKind.Unknown or
            ModelClientErrorKind.StreamError or ModelClientErrorKind.ServerError)) return false;

        var text = string.Join(' ',
            error.ErrorCode ?? "", error.ErrorBody ?? "", error.Message ?? "");
        if (text.Length == 0) return false;

        return text.Contains("context_length", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("context length", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("maximum context", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("context window", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("too many tokens", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("input is too long", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("上下文长度", StringComparison.Ordinal) ||
               text.Contains("上下文超", StringComparison.Ordinal) ||
               text.Contains("超出上下文", StringComparison.Ordinal);
    }

    /// <summary>测试可见的裁剪入口：验证工具层输出不会被循环层二次截断。</summary>
    public static string PruneForTest(string content) => PruneToolResult(content);

    /// <summary>测试可见的参数化裁剪入口：验证工具级 <see cref="CapabilityDescriptor.MaxResultChars"/> 与 recall 指针。</summary>
    public static string PruneForTest(string content, int? maxChars, long? sequence = null) =>
        PruneToolResult(content, parameters: null, sequence: sequence, toolMaxChars: maxChars);

    private static string PruneToolResult(string content, KernelParameters? parameters = null, long? sequence = null, int? toolMaxChars = null)
    {
        int globalHead = parameters?.ToolHeadChars ?? 48 * 1024;
        int globalTail = parameters?.ToolTailChars ?? 16 * 1024;
        int globalMax = globalHead + globalTail;
        int maxChars = toolMaxChars is > 0 ? Math.Min(toolMaxChars.Value, globalMax) : globalMax;
        if (string.IsNullOrEmpty(content) || content.Length <= maxChars) return content;

        int headBudget;
        int tailBudget;
        if (maxChars == globalMax)
        {
            headBudget = globalHead;
            tailBudget = globalTail;
        }
        else
        {
            headBudget = Math.Max(1, (int)((long)maxChars * globalHead / globalMax));
            tailBudget = Math.Max(0, maxChars - headBudget);
        }

        // 按行边界裁剪：固定字符偏移会把一行/一个 token 切成两半，
        // 模型看到的是无法解析的残片。只有在没有换行（超长单行）时才退回硬切。
        var headEnd = headBudget > 0 ? content.LastIndexOf('\n', Math.Min(headBudget - 1, content.Length - 1)) : 0;
        if (headEnd < headBudget / 2) headEnd = headBudget;
        headEnd = SafeHeadLength(content, headEnd);

        var hint = sequence is { } seq
            ? $"需要完整内容请用 recall from={seq} to={seq}、offset/limit 分段读取"
            : "需要完整内容请用 offset/limit 分段读取或缩小查询范围";

        if (tailBudget == 0)
        {
            var dropped = content.Length - headEnd;
            return $"{content[..headEnd]}\n\n... [工具输出过长，已截断省略末尾 {dropped} 字符以节省上下文；{hint}] ...";
        }

        var tailSearchFrom = Math.Max(0, content.Length - tailBudget);
        var tailStart = content.IndexOf('\n', tailSearchFrom);
        tailStart = tailStart < 0 ? tailSearchFrom : tailStart + 1;
        tailStart = SafeTailStart(content, tailStart);

        if (tailStart <= headEnd)
        {
            var sliceLen = SafeHeadLength(content, maxChars);
            var dropped = content.Length - sliceLen;
            return $"{content[..sliceLen]}\n\n... [工具输出过长，已截断省略末尾 {dropped} 字符以节省上下文；{hint}] ...";
        }

        var head = content[..headEnd];
        var tail = content[tailStart..];
        var omitted = content.Length - head.Length - tail.Length;
        return $"{head}\n\n... [工具输出过长，已截断折叠 {omitted} 字符以节省上下文；{hint}] ...\n\n{tail}";
    }

    private static int SafeHeadLength(string text, int length)
    {
        if (length <= 0) return 0;
        if (length >= text.Length) return text.Length;
        return char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
    }

    private static int SafeTailStart(string text, int start)
    {
        if (start <= 0) return 0;
        if (start >= text.Length) return text.Length;
        return char.IsLowSurrogate(text[start]) ? start + 1 : start;
    }

    /// <summary>
    /// 单次模型请求：客户端支持流式且未显式关闭时走 SSE 流式路径并透传回调，
    /// 否则退回一次性请求（回调静默跳过，不伪造增量）。
    /// </summary>
    /// <summary>
    /// 模型不收图片时的发送投影：图片换成一行文字说明，历史本身（事件日志、压缩、recall）不变。
    /// 同一模型下投影是确定性的，不破坏前缀缓存。
    /// </summary>
    public static PureAgentMessage[] WithoutImages(IReadOnlyList<PureAgentMessage> history)
    {
        var result = new PureAgentMessage[history.Count];
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            result[i] = message.Images is { Count: > 0 } images
                ? message with
                {
                    Images = null,
                    Content = message.Content + (message.Content.Length > 0 ? "\n" : "") +
                              $"[{images.Count} 张图片未发送：当前模型不支持图片输入]"
                }
                : message;
        }
        return result;
    }

    private Task<PureModelResponse> RequestModelAsync(
        PureModelRequest request,
        ModelStreamCallbacks? callbacks,
        CancellationToken cancellationToken)
    {
        if (_streamingEnabled && _modelClient is IStreamingModelClient streaming)
        {
            return streaming.GenerateStreamingAsync(request, callbacks, cancellationToken);
        }

        if (callbacks is not null)
        {
            // 非流式客户端（不实现 IStreamingModelClient）：没有真实增量可分片。
            // 这里把完整文本一次性派发，使 UI 至少能显示内容——它是「一次性投递」，
            // 不是真实流式增量；工具调用同理按最终结果整条派发，不伪造分片边界。
            return GenerateNonStreamingWithTextDeltaAsync(request, callbacks, cancellationToken);
        }

        return _modelClient.GenerateAsync(request, cancellationToken);
    }

    private async Task<PureModelResponse> GenerateNonStreamingWithTextDeltaAsync(
        PureModelRequest request,
        ModelStreamCallbacks callbacks,
        CancellationToken cancellationToken)
    {
        var response = await _modelClient.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(response.Text))
        {
            callbacks.OnTextDelta?.Invoke(response.Text);
        }
        if (response.ToolCalls.Count > 0)
        {
            for (var i = 0; i < response.ToolCalls.Count; i++)
            {
                var call = response.ToolCalls[i];
                callbacks.OnToolCallChunk?.Invoke(call.Id, call.Name, call.ArgumentsJson);
                callbacks.OnToolCallChunkIndexed?.Invoke(i, call.Id, call.Name, call.ArgumentsJson);
            }
        }
        callbacks.OnCompleted?.Invoke();
        return response;
    }
}
