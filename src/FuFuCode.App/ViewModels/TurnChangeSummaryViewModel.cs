using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.App.Infrastructure;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.ViewModels;

/// <summary>单个文件的改动量。写入按新增行统计；编辑按替换前后的行数分别统计。</summary>
public sealed partial class TurnFileChangeViewModel : ViewModelBase
{
    private readonly List<string> _toolCallIds = new();
    private readonly List<(string Before, string After)> _previews = new();

    internal void AddPreview(string inputJson)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            var root = document.RootElement;
            string? Read(params string[] keys)
            {
                foreach (var key in keys)
                    if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                        return value.GetString();
                return null;
            }
            if (root.TryGetProperty("edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
            {
                foreach (var edit in edits.EnumerateArray()) AddPreview(edit.GetRawText());
                return;
            }
            var before = Read("old_string", "old_str", "original");
            var after = Read("new_string", "new_str", "replacement", "content", "text", "file_text");
            if (after is not null) _previews.Add((before ?? string.Empty, after));
        }
        catch (JsonException) { }
    }

    public TurnFileChangeViewModel(string path, int additions, int deletions)
    {
        Path = path;
        Additions = additions;
        Deletions = deletions;
    }

    public string Path { get; }

    public int Additions { get; private set; }

    public int Deletions { get; private set; }

    public bool HasAdditions => Additions > 0;

    public bool HasDeletions => Deletions > 0;

    public string AdditionsText => "+" + Additions;

    public string DeletionsText => "-" + Deletions;

    internal void Merge(int additions, int deletions)
    {
        Additions += additions;
        Deletions += deletions;
    }

    internal void AddToolCall(string toolCallId)
    {
        if (!string.IsNullOrEmpty(toolCallId)) _toolCallIds.Add(toolCallId);
    }

    /// <summary>
    /// 展开后展示的内联 diff。与变更面板共用同一份行模型与渲染控件，
    /// 这样卡里的行号、增删底色、语法着色和面板里看到的是同一套。
    /// </summary>
    [ObservableProperty]
    private DiffViewModel? _diffModel;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _hasDiff;

    [ObservableProperty]
    private string _diffNote = string.Empty;

    public bool HasNote => DiffNote.Length > 0;

    /// <summary>折叠箭头用正向属性，避免运行期绑定不支持取反。</summary>
    public bool IsCollapsed => !IsExpanded;

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(IsCollapsed));

    partial void OnDiffNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));

    /// <summary>用第一次改动前的备份与当前磁盘内容做对比；着色需要知道当前深浅主题。</summary>
    public void ToggleDiff(bool dark)
    {
        if (IsExpanded) { IsExpanded = false; return; }

        if (DiffModel is null) LoadDiff(dark);
        IsExpanded = true;
    }

    private void LoadDiff(bool dark)
    {
        if (_previews.Count > 0)
        {
            var language = System.IO.Path.GetExtension(Path).TrimStart('.');
            var previewModel = DiffViewModel.FromTexts(_previews[0].Before, _previews[0].After, language, dark);
            foreach (var preview in _previews.Skip(1))
            {
                previewModel.Rows.Add(DiffRowViewModel.Note("下一处修改"));
                foreach (var row in DiffViewModel.FromTexts(preview.Before, preview.After, language, dark).Rows)
                    previewModel.Rows.Add(row);
            }
            DiffModel = previewModel;
            HasDiff = previewModel.Rows.Any(row => row.IsBody);
            DiffNote = HasDiff ? string.Empty : "内容无变化";
            return;
        }
        DiffNote = "工具未提供文件预览；可用 workspace(action=\"diff\") 比较检查点。";
    }
}

/// <summary>
/// 回合结束时的变更总结卡（对齐 Codex）：标题是"已编辑 N 个文件"，
/// 列出每个文件的增减行数，默认只显示前三条，可展开。
///
/// 撤销使用当前会话的影子检查点，不使用全局的工具调用 ID 作为文件索引。
/// </summary>
public sealed partial class TurnChangeSummaryViewModel : ViewModelBase
{
    /// <summary>折叠时展示的文件行数，与 Codex 一致。</summary>
    private const int CollapsedRows = 3;

    private readonly List<string> _toolCallIds = new();

    public ObservableCollection<TurnFileChangeViewModel> Files { get; } = new();

    public ObservableCollection<TurnFileChangeViewModel> VisibleFiles { get; } = new();

    public bool HasChanges => Files.Count > 0;

    public string HeaderText => "已编辑 " + Files.Count + " 个文件";

    public bool HasHiddenFiles => Files.Count > CollapsedRows;

    public string MoreLabel => !HasHiddenFiles
        ? string.Empty
        : IsExpanded
            ? "收起"
            : "再显示 " + (Files.Count - CollapsedRows) + " 个文件";

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _undoFeedback = string.Empty;

    [ObservableProperty]
    private bool _isUndone;

    public bool CanUndo => _toolCallIds.Count > 0 && !IsUndone;

    public bool HasUndoFeedback => UndoFeedback.Length > 0;

    partial void OnIsExpandedChanged(bool value) => RefreshVisibleFiles();

    partial void OnUndoFeedbackChanged(string value) => OnPropertyChanged(nameof(HasUndoFeedback));

    partial void OnIsUndoneChanged(bool value) => OnPropertyChanged(nameof(CanUndo));

    internal void Add(string toolCallId, string path, int additions, int deletions, string? inputJson = null)
    {
        if (!string.IsNullOrWhiteSpace(toolCallId)) _toolCallIds.Add(toolCallId);

        var existing = Files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal));
        if (existing is null)
        {
            var created = new TurnFileChangeViewModel(path, additions, deletions);
            created.AddToolCall(toolCallId);
            if (inputJson is not null) created.AddPreview(inputJson);
            Files.Add(created);
        }
        else
        {
            existing.Merge(additions, deletions);
            existing.AddToolCall(toolCallId);
            if (inputJson is not null) existing.AddPreview(inputJson);
        }

        NotifyShapeChanged();
    }

    internal void Clear()
    {
        Files.Clear();
        VisibleFiles.Clear();
        _toolCallIds.Clear();
        UndoFeedback = string.Empty;
        IsUndone = false;
        IsExpanded = false;
        NotifyShapeChanged();
    }

    internal void ToggleExpanded()
    {
        if (!HasHiddenFiles) return;
        IsExpanded = !IsExpanded;
    }

    /// <summary>把本回合改过的文件恢复到各自在首次写入前的状态。</summary>
    internal async Task UndoAsync(NativeCSharpChatSession? chat)
    {
        if (!CanUndo) return;
        if (chat?.WorkspaceTimeline is not { IsAvailable: true })
        {
            UndoFeedback = chat?.WorkspaceTimeline?.UnavailableReason is { Length: > 0 } reason
                ? "此会话未启用工作区检查点：" + reason
                : "此会话没有工作区历史";
            return;
        }
        var matches = chat.KernelEvents.Read().Where(e => e.Kind == "before" && e.Call is not null && _toolCallIds.Contains(e.Call.Id)).ToArray();
        if (matches.Length == 0 || matches.GroupBy(e => e.Call!.Id).Any(g => g.Count() > 1))
        { UndoFeedback = "无法唯一定位本轮检查点"; return; }
        try
        {
            var first = matches[0];
            if (!await chat.ConfirmExternalActionAsync("还原工作区", "此检查点之后的文件改动都将被还原。" + ShadowGitHistory.RestoreNotice,
                    WorkspaceTimeline.ToolName, first.Checkpoint!)) return;
            await chat.ReplayAsync(first.Sequence, CancellationToken.None);
            IsUndone = true;
            UndoFeedback = "工作区文件已还原";
        }
        catch (Exception error) { UndoFeedback = error.Message; }
    }

    private void NotifyShapeChanged()
    {
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(HasHiddenFiles));
        OnPropertyChanged(nameof(MoreLabel));
        OnPropertyChanged(nameof(CanUndo));
        RefreshVisibleFiles();
    }

    private void RefreshVisibleFiles()
    {
        VisibleFiles.Clear();
        var take = IsExpanded || !HasHiddenFiles ? Files.Count : CollapsedRows;
        foreach (var file in Files.Take(take)) VisibleFiles.Add(file);
        OnPropertyChanged(nameof(MoreLabel));
    }

    /// <summary>
    /// 从工具入参推算改动行数。
    /// 编辑：old_string 的行数算删除、new_string 的行数算新增；
    /// 写入：content 的行数算新增（覆盖前的行数不在入参里，故不猜测删除）。
    /// </summary>
    internal static (int Additions, int Deletions) EstimateStats(JsonElement arguments, bool isWrite)
    {
        static int Lines(JsonElement root, params string[] properties)
        {
            foreach (var property in properties)
            {
                if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) continue;
                var text = value.GetString();
                if (string.IsNullOrEmpty(text)) return 0;
                var count = 1;
                foreach (var ch in text) if (ch == '\n') count++;
                return count;
            }
            return 0;
        }

        // 写入类工具的入参字段也因后端而异；按常见命名依次尝试。
        return isWrite
            ? (Lines(arguments, "content", "text", "file_text"), 0)
            : (Lines(arguments, "new_string", "new_str", "replacement"),
               Lines(arguments, "old_string", "old_str", "original"));
    }
}
