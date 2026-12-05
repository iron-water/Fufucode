using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fufucode.App.Abstractions;
using Fufucode.App.Infrastructure;

namespace Fufucode.App.ViewModels;

/// <summary>消息内容块（文本/思考/工具调用）的展示模型，与 Abstractions 的 MessageBlockKind 一一对应。</summary>
public abstract class BlockViewModel : ViewModelBase
{
}

public sealed class TextBlockViewModel : BlockViewModel
{
    private readonly IClipboardService _clipboard;
    private string _text = string.Empty;
    private bool _isFinal;
    private bool _isAbsorbed;

    /// <summary>是否是回合的最终总结。最终总结保持完整颜色与展开。</summary>
    public bool IsFinal
    {
        get => _isFinal;
        set => SetProperty(ref _isFinal, value);
    }

    /// <summary>回合结束后被最终总结弱化的中间过程文字；内容仍保留，可展开查看。</summary>
    public bool IsAbsorbed
    {
        get => _isAbsorbed;
        set => SetProperty(ref _isAbsorbed, value);
    }

    public TextBlockViewModel(IClipboardService clipboard)
    {
        _clipboard = clipboard;
    }

    public string Text
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, value))
            {
                RebuildSegments();
            }
        }
    }

    public ObservableCollection<TextSegmentViewModel> Segments { get; } = new();

    /// <summary>
    /// 增量对齐分段：流式刷新尽量原地改文本，只在分段结构真的变化时才增删条目。
    /// 之前每次 delta 都 Clear() 再重建，Avalonia 会销毁并重建全部文本控件，
    /// 表现为整段文字闪一下——这是输出闪烁的根因。
    /// </summary>
    private void RebuildSegments()
    {
        var next = new List<TextSegmentViewModel>();
        foreach (var segment in TextSegmenter.Split(Text))
        {
            if (segment.IsCode)
            {
                // 扩展声明过的围栏语言交给扩展渲染；未启用扩展时退回代码块，内容不丢。
                next.Add(Integration.AppExtensionHost.CurrentContents.Items.Any(c =>
                        string.Equals(c.FenceLanguage, segment.Language, StringComparison.OrdinalIgnoreCase))
                    ? new PluginContentSegmentViewModel(segment.Language, segment.Text)
                    : new CodeSegmentViewModel(_clipboard, segment.Text, segment.Language));
                continue;
            }

            // 段首尾的整行空白不渲染：代码围栏两侧的空行会抬高块间距；段内空行保留。
            var plain = segment.Text.Trim('\r', '\n');
            if (plain.Length > 0)
            {
                next.Add(new PlainSegmentViewModel(plain));
            }
        }

        // 同类型同位置的段原地更新，保留已有控件实例（以及代码块的展开状态）。
        var shared = Math.Min(Segments.Count, next.Count);
        for (var index = 0; index < shared; index++)
        {
            switch (Segments[index], next[index])
            {
                case (PlainSegmentViewModel existing, PlainSegmentViewModel updated):
                    existing.Text = updated.Text;
                    break;
                case (CodeSegmentViewModel existing, CodeSegmentViewModel updated):
                    existing.Language = updated.Language;
                    existing.Code = updated.Code;
                    break;
                default:
                    while (Segments.Count > index) Segments.RemoveAt(Segments.Count - 1);
                    for (var remainder = index; remainder < next.Count; remainder++) Segments.Add(next[remainder]);
                    return;
            }
        }

        while (Segments.Count > next.Count) Segments.RemoveAt(Segments.Count - 1);
        for (var index = shared; index < next.Count; index++) Segments.Add(next[index]);
    }
}

public sealed partial class ThinkingBlockViewModel : BlockViewModel
{
    private string _text = string.Empty;
    private bool _userExpanded;
    private bool _isLive = true;

    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    /// <summary>思考仍在生成：思考框保持展开，让增量文本能直接跟随显示。</summary>
    public bool IsLive
    {
        get => _isLive;
        set
        {
            if (!SetProperty(ref _isLive, value)) return;
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(IsCollapsed));
            OnPropertyChanged(nameof(CanToggle));
        }
    }

    /// <summary>生成期间自动展开，回合结束后由收束逻辑统一收起。</summary>
    public bool IsExpanded => IsLive || _userExpanded;

    public bool CanToggle => true;

    public bool IsCollapsed => !IsExpanded;

    [RelayCommand]
    private void ToggleExpanded()
    {
        _userExpanded = !_userExpanded;
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(IsCollapsed));
    }

    /// <summary>回合结束：清除手动展开状态并收起思考内容。</summary>
    public void CollapseOnTurnSettled()
    {
        var wasExpanded = IsExpanded;
        var wasLive = IsLive;
        _userExpanded = false;
        IsLive = false;
        if (!wasLive && wasExpanded && !IsExpanded)
        {
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(IsCollapsed));
        }
    }

    public void Settle() => CollapseOnTurnSettled();
}

public sealed partial class ToolCallBlockViewModel : BlockViewModel
{
    /// <summary>超过此行数的工具输出默认折叠。</summary>
    public const int CollapseOutputLineThreshold = 15;

    private const double CollapsedOutputHeight = 160;

    /// <summary>展示用输出上限：首尾各保留 8 KB，超出部分以标记代替，避免大输出长期驻留 UI 层。</summary>
    internal const int OutputDisplayHeadChars = 8 * 1024;
    internal const int OutputDisplayTailChars = 8 * 1024;

    private string _toolCallId = string.Empty;
    private string _toolName = string.Empty;
    private string _inputJson = string.Empty;
    private string? _statusText;
    private ToolCallStatus _status = ToolCallStatus.Pending;
    private string? _output;
    private string? _fullOutput;
    private ToolCallBlock? _sourceBlock;
    private ToolCallBlock? _lastSnapshot;
    private string? _lastSnapshotOutput;
    private bool _isErrorOutput;
    private bool _outputExpanded;
    private int _outputLineCount;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    /// <summary>后端报告的真实耗时；存在时优先于 UI 本地近似计时。</summary>
    private long? _reportedDurationMs;

    /// <summary>
    /// 该块是否在“运行中”被观察到。历史回放的块第一次就是终态，
    /// 本地时间戳没有意义（重建发生在同一瞬间），不能用它算出 0 ms。
    /// </summary>
    private bool _sawLiveStatus;

    /// <summary>块创建即视为工具开始时间；后端协议里没有可靠的起止时间戳。</summary>
    public ToolCallBlockViewModel() => _startedAt = DateTimeOffset.Now;

    /// <summary>单张工具卡是否展开明细。默认收起，点击卡片切换。</summary>
    [ObservableProperty]
    private bool _isExpanded;

    public bool IsCollapsed => !IsExpanded;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(IsCollapsed));

    public void ToggleExpanded() => IsExpanded = !IsExpanded;

    /// <summary>工具调用 id：工具组用它做稳定身份与结果回填。</summary>
    public string ToolCallId
    {
        get => _toolCallId;
        set => SetProperty(ref _toolCallId, value);
    }

    public string ToolName
    {
        get => _toolName;
        set => SetProperty(ref _toolName, value);
    }

    /// <summary>工具入参。流式期间可能是尚未组装完成的 JSON 片段，只能当临时文本展示。</summary>
    public string InputJson
    {
        get => _inputJson;
        set
        {
            if (SetProperty(ref _inputJson, value)) OnPropertyChanged(nameof(InputDisplay));
        }
    }

    public string InputDisplay
    {
        get
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(InputJson);
                if (document.RootElement.TryGetProperty("command", out var command) && command.ValueKind == System.Text.Json.JsonValueKind.String)
                    return command.GetString() ?? InputJson;
            }
            catch (System.Text.Json.JsonException) { }
            return InputJson;
        }
    }

    public string? StatusText
    {
        get => _statusText;
        set
        {
            if (!SetProperty(ref _statusText, value)) return;
            OnPropertyChanged(nameof(HasStatusText));
        }
    }

    /// <summary>状态点旁边是否要显示文字；空状态不占位。</summary>
    public bool HasStatusText => !string.IsNullOrWhiteSpace(StatusText);

    public ToolCallStatus Status
    {
        get => _status;
        set
        {
            if (SetProperty(ref _status, value))
            {
                // 工具卡耗时：进入终态时记一次结束时间，供界面显示"用了多久"。
                if (value is ToolCallStatus.Pending or ToolCallStatus.Running)
                {
                    _startedAt ??= DateTimeOffset.Now;
                }
                else
                {
                    _startedAt ??= DateTimeOffset.Now;
                    _finishedAt ??= DateTimeOffset.Now;
                    OnPropertyChanged(nameof(HasDuration));
                    OnPropertyChanged(nameof(DurationText));
                }

                BadgeTone = StatusColors.ForToolCall(value);
                IsRunning = value is ToolCallStatus.Pending or ToolCallStatus.Running;
                OnPropertyChanged(nameof(BadgeTone));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(BadgeIsAttention));
                OnPropertyChanged(nameof(BadgeIsSuccess));
                OnPropertyChanged(nameof(BadgeIsCritical));
                OnPropertyChanged(nameof(BadgeIsNeutral));
            }
        }
    }

    /// <summary>语义色调，XAML 徽章按类映射到主题令牌（不直接携带画笔）。</summary>
    public StatusTone BadgeTone { get; private set; } = StatusTone.Accent;

    public bool BadgeIsAttention => BadgeTone == StatusTone.Accent;
    public bool BadgeIsSuccess => BadgeTone == StatusTone.Success;
    public bool BadgeIsCritical => BadgeTone == StatusTone.Critical;
    public bool BadgeIsNeutral => BadgeTone == StatusTone.Neutral;

    public bool IsRunning { get; private set; }

    /// <summary>后端报告的真实耗时；null 表示未知。</summary>
    public long? ReportedDurationMs => _reportedDurationMs;

    /// <summary>
    /// 写入后端测得的真实耗时。FUMO 在工具派发/完成时记录；Pi/Claude 等未提供时保持 null，
    /// UI 继续使用本地近似计时。
    /// </summary>
    public void SetReportedDuration(long? durationMs)
    {
        if (durationMs is null || durationMs == _reportedDurationMs) return;
        _reportedDurationMs = Math.Max(0, durationMs.Value);
        OnPropertyChanged(nameof(ReportedDurationMs));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(DurationText));
    }

    /// <summary>工具耗时只在终态显示；后端有真实耗时，或本地拿到了起止时间。</summary>
    public bool HasDuration => _reportedDurationMs is not null ||
        (_sawLiveStatus && _startedAt is { } start && _finishedAt is { } end && end >= start);

    public string DurationText
    {
        get
        {
            var ms = _reportedDurationMs ??
                (_sawLiveStatus && _startedAt is { } start && _finishedAt is { } end && end >= start
                    ? (long)(end - start).TotalMilliseconds
                    : (long?)null);
            if (ms is not { } value) return string.Empty;
            return value switch
            {
                < 1_000 => $"{value} ms",
                < 60_000 => $"{value / 1000d:0.0} s",
                _ => $"{(int)(value / 60_000)} min {(int)(value % 60_000 / 1000)} s",
            };
        }
    }

    /// <summary>展示用输出文本（已按首尾 8 KB 截断）。完整文本见 <see cref="GetFullOutput"/>。</summary>
    public string? Output
    {
        get => _output;
        set => SetOutput(value, null, value);
    }

    public bool IsErrorOutput
    {
        get => _isErrorOutput;
        set => SetProperty(ref _isErrorOutput, value);
    }

    public bool HasOutput => !string.IsNullOrEmpty(Output);

    /// <summary>输出是单张图片（data URI / 图片地址 / 本地图片路径）时显示缩略图。</summary>
    public bool HasImageOutput => IsImageReference(GetFullOutput());

    /// <summary>缩略图数据源：用完整输出，避免长 data URI 被展示截断。</summary>
    public string? ImageOutputSource => HasImageOutput ? GetFullOutput() : null;

    /// <summary>图片输出只用缩略图呈现，不再重复显示路径文本。</summary>
    public bool ShowTextOutput => HasOutput && !HasImageOutput;

    private static bool IsImageReference(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var value = text.Trim();
        if (value.Contains('\n', StringComparison.Ordinal)) return false;
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return true;

        var path = value.Split('?')[0];
        var extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg")) return false;
        return value.StartsWith("http", StringComparison.OrdinalIgnoreCase) || System.IO.File.Exists(value);
    }

    /// <summary>输出是否被截断展示。</summary>
    public bool IsOutputTruncated { get; private set; }

    public bool CanCollapseOutput { get; private set; }

    public bool IsOutputExpanded
    {
        get => _outputExpanded;
        set
        {
            if (SetProperty(ref _outputExpanded, value))
            {
                RefreshOutputUi();
            }
        }
    }

    public double OutputMaxHeight { get; private set; } = double.PositiveInfinity;

    public string? OutputToggleLabel { get; private set; }

    /// <summary>应用一次终态快照（BlockFinished 或 MessageFinished 的工具块）。</summary>
    public void ApplySnapshot(ToolCallBlock block)
    {
        if (block.Status is ToolCallStatus.Pending or ToolCallStatus.Running) _sawLiveStatus = true;
        ToolCallId = block.ToolCallId;
        ToolName = block.ToolName;
        InputJson = block.InputJson;
        Status = block.Status;
        StatusText = block.StatusText;
        // 同一快照重复应用（如 ToolCallStatusChanged 带来的重复刷新）不重复截断/分配
        if (!ReferenceEquals(block, _lastSnapshot) || !ReferenceEquals(block.Output, _lastSnapshotOutput))
        {
            _lastSnapshot = block;
            _lastSnapshotOutput = block.Output;
            SetOutput(block.Output, block, null);
        }
        IsErrorOutput = block.IsErrorOutput;
        SetReportedDuration(block.DurationMs);
    }

    /// <summary>
    /// 返回完整输出（供复制/导出）。未截断时退回展示文本；截断时优先读取保留的源快照，
    /// 源快照已被替换后，另存的完整文本是兜底。
    /// </summary>
    public string? GetFullOutput()
    {
        if (!IsOutputTruncated) return _output;
        return _sourceBlock?.Output ?? _fullOutput ?? _output;
    }

    private void SetOutput(string? value, ToolCallBlock? sourceBlock, string? rememberFull)
    {
        var display = CapOutput(value, out var truncated);
        if (truncated != IsOutputTruncated)
        {
            IsOutputTruncated = truncated;
            OnPropertyChanged(nameof(IsOutputTruncated));
        }

        _sourceBlock = truncated ? sourceBlock : null;
        _fullOutput = truncated ? rememberFull : null;

        if (SetProperty(ref _output, display, nameof(Output)))
        {
            RecomputeOutputCollapse();
            OnPropertyChanged(nameof(HasOutput));
            OnPropertyChanged(nameof(HasImageOutput));
            OnPropertyChanged(nameof(ShowTextOutput));
            OnPropertyChanged(nameof(ImageOutputSource));
        }
    }

    /// <summary>首尾各保留 <see cref="OutputDisplayHeadChars"/>/<see cref="OutputDisplayTailChars"/> 字符，中间以标记代替。</summary>
    internal static string? CapOutput(string? value, out bool truncated)
    {
        truncated = false;
        if (value is null || value.Length <= OutputDisplayHeadChars + OutputDisplayTailChars)
        {
            return value;
        }

        truncated = true;
        var omitted = value.Length - OutputDisplayHeadChars - OutputDisplayTailChars;
        return string.Concat(
            value.AsSpan(0, OutputDisplayHeadChars),
            $"\n… 已省略 {omitted:N0} 个字符（复制获取完整输出）…\n",
            value.AsSpan(value.Length - OutputDisplayTailChars));
    }

    private void RecomputeOutputCollapse()
    {
        _outputLineCount = TextSegmenter.CountLines(Output);
        var canCollapse = _outputLineCount > CollapseOutputLineThreshold;
        if (canCollapse != CanCollapseOutput)
        {
            CanCollapseOutput = canCollapse;
            OnPropertyChanged(nameof(CanCollapseOutput));
            if (!canCollapse && !IsOutputExpanded)
            {
                IsOutputExpanded = true;
                return;
            }
        }
        RefreshOutputUi();
    }

    private void RefreshOutputUi()
    {
        OutputMaxHeight = CollapsedOutputHeight;
        OutputToggleLabel = IsOutputExpanded ? "收起" : $"展开（{_outputLineCount} 行）";
        OnPropertyChanged(nameof(OutputMaxHeight));
        OnPropertyChanged(nameof(OutputToggleLabel));
    }

    [RelayCommand]
    private void ToggleOutput() => IsOutputExpanded = !IsOutputExpanded;

    /// <summary>回合结束时收起工具输出，避免过程内容继续占用正文空间。</summary>
    public void CollapseOnTurnSettled() => IsExpanded = false;
}
