using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Diagnostics;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    /// <summary>每个模型轮次独立建消息，工具调用通过轮次内索引关联，执行结果通过真实调用 ID 关联。</summary>
    private sealed class RoundRecorder(NativeCSharpChatSession session)
    {
        private string? _messageId;
        private readonly List<MessageBlock> _blocks = new();
        private int? _textIndex;
        private readonly StringBuilder _text = new();
        private int? _thinkingIndex;
        private readonly StringBuilder _thinking = new();
        private readonly Dictionary<int, ToolState> _toolsByIndex = new();
        private readonly Dictionary<string, ToolState> _toolsById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ToolState> _serverSearches = new(StringComparer.Ordinal);
        private UsageInfo? _usage;
        private bool _assistantAppended;

        /// <summary>流被瞬时故障丢弃后重启：关闭半成品消息，下一次增量从新消息开始。</summary>
        public void OnStreamRestart()
        {
            if (_messageId is null) return;
            OnTextDelta("\n\n[流式连接中断，正在重试…]\n\n");
            CloseMessage();
        }

        public void OnUsage(PureUsage usage) => _usage = new UsageInfo
        {
            // 与磁盘记录同一口径：UsageInfo 是 Pi 语义，input 为未命中缓存的输入。
            InputTokens = Bounded(NativeEntries.UncachedInput(usage)),
            OutputTokens = Bounded(usage.OutputTokens),
            CacheReadTokens = Bounded(usage.CacheReadTokens),
            CacheWriteTokens = Bounded(usage.CacheWriteTokens),
        };

        private static int? Bounded(long? value) =>
            value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;

        public void OnThinkingDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            EnsureMessage();
            if (_thinkingIndex is null)
            {
                _thinkingIndex = _blocks.Count;
                _blocks.Add(new ThinkingBlock(""));
                session.Emit(new SessionEvent.BlockStarted(_messageId!, _thinkingIndex.Value, MessageBlockKind.Thinking, null, null));
            }
            _thinking.Append(delta);
            // 最终文本只在 CloseMessage 物化，增量事件不复制累计内容。
            session.Emit(new SessionEvent.ThinkingAppended(_messageId!, _thinkingIndex.Value, delta));
        }

        public void OnTextDelta(string delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            EnsureMessage();
            if (_textIndex is null)
            {
                _textIndex = _blocks.Count;
                _blocks.Add(new TextBlock(""));
                session.Emit(new SessionEvent.BlockStarted(_messageId!, _textIndex.Value, MessageBlockKind.Text, null, null));
            }
            _text.Append(delta);
            // 累计文本在消息结束时生成一次快照。
            session.Emit(new SessionEvent.TextAppended(_messageId!, _textIndex.Value, delta));
        }

        public void OnToolCallChunk(int index, string? id, string? name, string argumentsFragment)
        {
            EnsureMessage();
            if (!_toolsByIndex.TryGetValue(index, out var tool))
            {
                tool = new ToolState(_blocks.Count, id ?? $"call_{index}", name ?? "");
                _toolsByIndex.Add(index, tool);
                // 占位只保留块顺序；参数仅在 CloseMessage 物化。
                _blocks.Add(new ToolCallBlock(tool.Id, tool.Name, "", ToolCallStatus.Pending, null, null, false));
                session.Emit(new SessionEvent.BlockStarted(
                    _messageId!, tool.ContentIndex, MessageBlockKind.ToolCall, tool.Id, tool.Name));
            }
            if (!string.IsNullOrEmpty(id) && !tool.HasExplicitId)
            {
                tool.Id = id;
                tool.HasExplicitId = true;
            }
            if (!string.IsNullOrEmpty(name) && tool.Name.Length == 0) tool.Name = name;
            tool.Arguments.Append(argumentsFragment);
            session.Emit(new SessionEvent.ToolCallAppended(_messageId!, tool.ContentIndex, tool.Id, argumentsFragment));
        }

        public void OnWebSearch(PureWebSearchEvent search)
        {
            if (string.IsNullOrEmpty(search.Id)) return;
            EnsureMessage();
            var argsJson = PureWebSearchFormat.FormatArgumentsJson(search.Query);
            if (!_serverSearches.TryGetValue(search.Id, out var state))
            {
                state = new ToolState(_blocks.Count, search.Id, "web_search")
                {
                    HasExplicitId = true,
                    Status = ToolCallStatus.Running,
                    StartedTicks = Stopwatch.GetTimestamp(),
                };
                state.Arguments.Append(argsJson);
                _serverSearches[search.Id] = state;
                _blocks.Add(new ToolCallBlock(state.Id, state.Name, argsJson, ToolCallStatus.Running, null, null, false));
                session.Emit(new SessionEvent.BlockStarted(
                    _messageId!, state.ContentIndex, MessageBlockKind.ToolCall, state.Id, state.Name));
                session.Emit(new SessionEvent.ToolCallAppended(
                    _messageId!, state.ContentIndex, state.Id, argsJson));
                session.Emit(new SessionEvent.ToolCallStatusChanged(
                    _messageId!, state.ContentIndex, state.Id, ToolCallStatus.Running, null));
            }
            else if (!string.IsNullOrWhiteSpace(search.Query) && state.Arguments.ToString() != argsJson)
            {
                state.Arguments.Clear().Append(argsJson);
            }

            if (!search.Completed) return;

            var failed = !string.IsNullOrWhiteSpace(search.Error);
            var nextStatus = failed ? ToolCallStatus.Failed : ToolCallStatus.Completed;
            var output = PureWebSearchFormat.FormatOutput(search);
            if (state.Status == nextStatus && string.Equals(state.Output, output, StringComparison.Ordinal)) return;
            state.Status = nextStatus;
            state.Output = output;
            state.DurationMs ??= state.StartedTicks is { } started
                ? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                : null;
            session.Emit(new SessionEvent.ToolCallStatusChanged(
                _messageId!, state.ContentIndex, state.Id, state.Status, output, state.DurationMs));
        }

        public void OnMessageAppended(PureAgentMessage message)
        {
            if (message.Role == PureAgentRole.User)
            {
                // 初始输入由 RunTurnAsync 回放；循环追加的 User 则是真实插话。
                CloseMessage();
                session.ReplayMessage(MessageRole.User, message.Content);
                session.PersistHistory();
                return;
            }
            if (message.Role != PureAgentRole.Assistant) return;
            EnsureMessage();
            // 非流式客户端未必产生 delta：仅在缺失时补真实聚合内容。
            if (_thinkingIndex is null && !string.IsNullOrEmpty(message.ReasoningContent))
                OnThinkingDelta(message.ReasoningContent);
            if (message.WebSearches is { Count: > 0 } searches)
            {
                foreach (var search in searches) OnWebSearch(search);
            }
            if (_textIndex is null && message.Content.Length > 0) OnTextDelta(message.Content);
            if (message.ToolCalls is { } calls)
            {
                var streamedTools = _toolsByIndex.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
                for (var i = 0; i < calls.Count; i++)
                {
                    var call = calls[i];
                    ToolState tool;
                    if (i < streamedTools.Length)
                    {
                        tool = streamedTools[i];
                    }
                    else
                    {
                        var index = _toolsByIndex.Count == 0 ? 0 : _toolsByIndex.Keys.Max() + 1;
                        OnToolCallChunk(index, call.Id, call.Name, call.ArgumentsJson);
                        tool = _toolsByIndex[index];
                    }
                    tool.Id = call.Id;
                    tool.Name = call.Name;
                    tool.Arguments.Clear().Append(call.ArgumentsJson);
                    // 兜底起点：即使派发回调没到，也能算出真实耗时（派发时 OnToolStarting 仍会补写）。
                    tool.StartedTicks ??= Stopwatch.GetTimestamp();
                    _toolsById[call.Id] = tool;
                }
            }
            _assistantAppended = true;
            // 工具轮等所有真实工具结果到齐后关闭，最终文本轮立即关闭。
            if (_toolsByIndex.Count == 0) CloseMessage();
        }

        public void OnToolStarting(PureToolCall call)
        {
            if (!_toolsById.TryGetValue(call.Id, out var tool)) return;
            tool.Status = ToolCallStatus.Running;
            tool.StartedTicks ??= Stopwatch.GetTimestamp();
            session.Emit(new SessionEvent.ToolCallStatusChanged(
                _messageId!, tool.ContentIndex, tool.Id, ToolCallStatus.Running, null));
        }

        public void OnToolCompleted(PureToolCall call, PureToolResult result)
        {
            if (_toolsById.TryGetValue(call.Id, out var tool)) CompleteTool(tool, result);
        }

        public void OnLegacyToolCompleted(PureToolResult result)
        {
            if (_toolsById.TryGetValue(result.Id, out var tool)) CompleteTool(tool, result);
        }

        private void CompleteTool(ToolState tool, PureToolResult result)
        {
            tool.Status = result.Cancelled
                ? ToolCallStatus.Cancelled
                : result.Success ? ToolCallStatus.Completed : ToolCallStatus.Failed;
            tool.Output = result.Content;
            tool.DurationMs = tool.StartedTicks is { } started
                ? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                : null;
            session.Emit(new SessionEvent.ToolCallStatusChanged(
                _messageId!, tool.ContentIndex, tool.Id, tool.Status, result.Content, tool.DurationMs));
            if (_toolsByIndex.Values.All(t => t.Status is ToolCallStatus.Completed or ToolCallStatus.Failed or ToolCallStatus.Cancelled))
                CloseMessage();
        }

        public void Finish(SessionOutcome outcome)
        {
            if (_messageId is null) return;
            foreach (var tool in _toolsByIndex.Values.Concat(_serverSearches.Values))
            {
                if (tool.Status is not (ToolCallStatus.Pending or ToolCallStatus.Running)) continue;
                tool.Status = outcome == SessionOutcome.Interrupted ? ToolCallStatus.Cancelled : ToolCallStatus.Failed;
                tool.DurationMs = tool.StartedTicks is { } started
                    ? (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                    : null;
                session.Emit(new SessionEvent.ToolCallStatusChanged(
                    _messageId, tool.ContentIndex, tool.Id, tool.Status, null, tool.DurationMs));
            }
            CloseMessage();
        }

        private void EnsureMessage()
        {
            if (_messageId is not null && _assistantAppended) CloseMessage();
            if (_messageId is not null) return;
            _messageId = Guid.NewGuid().ToString("N");
            session.Emit(new SessionEvent.MessageStarted(_messageId, MessageRole.Assistant, session.CurrentModel, 0));
        }

        private void CloseMessage()
        {
            if (_messageId is null) return;
            if (_textIndex is { } textIndex) _blocks[textIndex] = new TextBlock(_text.ToString());
            if (_thinkingIndex is { } thinkingIndex) _blocks[thinkingIndex] = new ThinkingBlock(_thinking.ToString());
            foreach (var tool in _toolsByIndex.Values) _blocks[tool.ContentIndex] = tool.Block;
            foreach (var search in _serverSearches.Values) _blocks[search.ContentIndex] = search.Block;
            for (var index = 0; index < _blocks.Count; index++)
                session.Emit(new SessionEvent.BlockFinished(_messageId, index, _blocks[index]));
            session.Emit(new SessionEvent.MessageFinished(_messageId,
                new ChatMessage(_messageId, MessageRole.Assistant, session.CurrentModel, _blocks.ToArray(), _usage, true), _usage));
            _messageId = null;
            _usage = null;
            _blocks.Clear();
            _toolsByIndex.Clear();
            _toolsById.Clear();
            _serverSearches.Clear();
            _text.Clear();
            _textIndex = null;
            _thinking.Clear();
            _thinkingIndex = null;
            _assistantAppended = false;
        }

        private sealed class ToolState(int contentIndex, string id, string name)
        {
            public int ContentIndex { get; } = contentIndex;
            public string Id { get; set; } = id;
            public bool HasExplicitId { get; set; }
            public string Name { get; set; } = name;
            public StringBuilder Arguments { get; } = new();
            public ToolCallStatus Status { get; set; } = ToolCallStatus.Pending;
            public string? Output { get; set; }
            /// <summary>实际派发时刻（Stopwatch 时间戳）；尚未开始执行时为 null。</summary>
            public long? StartedTicks { get; set; }
            /// <summary>进入终态时计算的耗时；未执行或旧路径没有起点时为 null。</summary>
            public long? DurationMs { get; set; }
            public ToolCallBlock Block => new(Id, Name, Arguments.Length == 0 ? "{}" : Arguments.ToString(),
                Status, null, Output, Status == ToolCallStatus.Failed, DurationMs);
        }
    }
}
