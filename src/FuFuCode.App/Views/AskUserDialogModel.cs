using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.App;

/// <summary>
/// <c>ask_user</c> 交互问答对话框的纯状态机与应答序列化模型。
/// 与 <see cref="FuFuCode.Core.Backend.NativeCSharpChatSession"/> 的
/// <c>DispatchAskUserAsync</c> 契约严格对齐。
/// </summary>
public sealed class AskUserDialogModel
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly QuestionState[] _states;

    private AskUserDialogModel(string? title, QuestionState[] states)
    {
        BaseTitle = string.IsNullOrWhiteSpace(title) ? "模型提问" : title.Trim();
        _states = states;
    }

    public string BaseTitle { get; }

    public int QuestionCount => _states.Length;

    public int ActiveIndex { get; private set; }

    public UserQuestionItem CurrentQuestion => _states[ActiveIndex].Question;

    public static bool TryCreate(JsonElement payload, out AskUserDialogModel? model)
    {
        model = null;
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!ProductionToolDispatcher.TryParseAskUserRequest(payload.GetRawText(), out var parsed, out _) ||
            parsed is null || parsed.Questions.Count == 0)
        {
            return false;
        }

        var states = parsed.Questions.Select(question =>
        {
            var recommendedIndex = 0;
            var hasRecommended = false;
            for (var i = 0; i < question.Options.Count; i++)
            {
                if (question.Options[i].Recommended)
                {
                    recommendedIndex = i;
                    hasRecommended = true;
                    break;
                }
            }

            var state = new QuestionState
            {
                Question = question,
                SelectedIndex = question.Options.Count > 0 ? recommendedIndex : -1,
            };

            if (question.MultiSelect && hasRecommended)
            {
                for (var i = 0; i < question.Options.Count; i++)
                {
                    if (question.Options[i].Recommended)
                    {
                        state.CheckedIndices.Add(i);
                    }
                }
            }

            return state;
        }).ToArray();

        model = new AskUserDialogModel(parsed.Title, states);
        return true;
    }

    public string DialogTitleFor(int index)
    {
        var idx = Math.Clamp(index, 0, _states.Length - 1);
        return _states.Length > 1
            ? $"{BaseTitle}（{idx + 1}/{_states.Length}）"
            : BaseTitle;
    }

    public string TabLabel(int index)
    {
        var question = _states[index].Question;
        if (!string.IsNullOrWhiteSpace(question.Header))
        {
            return question.Header!.Trim();
        }

        return $"问题 {index + 1}";
    }

    public bool IsAnswered(int index)
    {
        var state = _states[index];
        if (!string.IsNullOrWhiteSpace(state.CustomText))
        {
            return true;
        }

        if (state.Question.Options.Count == 0)
        {
            return false;
        }

        return state.Question.MultiSelect ? state.CheckedIndices.Count > 0 : state.Touched;
    }

    public bool SelectQuestion(int index)
    {
        if (index < 0 || index >= _states.Length || index == ActiveIndex)
        {
            return false;
        }

        ActiveIndex = index;
        return true;
    }

    public bool MovePrevious() => SelectQuestion(ActiveIndex - 1);

    public bool MoveNext() => SelectQuestion(ActiveIndex + 1);

    public int GetSelectedIndex(int index) => _states[index].SelectedIndex;

    public bool IsCustomSelected(int index)
    {
        var state = _states[index];
        return !state.Question.MultiSelect &&
               state.Question.Options.Count > 0 &&
               state.Question.AllowCustom &&
               state.SelectedIndex == state.Question.Options.Count;
    }

    public void SelectOption(int questionIndex, int optionIndex)
    {
        var state = _states[questionIndex];
        var max = state.Question.AllowCustom
            ? state.Question.Options.Count
            : state.Question.Options.Count - 1;
        if (optionIndex < 0 || optionIndex > max)
        {
            return;
        }

        state.SelectedIndex = optionIndex;
        state.Touched = true;
    }

    public bool IsChecked(int questionIndex, int optionIndex) =>
        _states[questionIndex].CheckedIndices.Contains(optionIndex);

    public void SetChecked(int questionIndex, int optionIndex, bool isChecked)
    {
        var state = _states[questionIndex];
        if (optionIndex < 0 || optionIndex >= state.Question.Options.Count)
        {
            return;
        }

        if (isChecked)
        {
            state.CheckedIndices.Add(optionIndex);
        }
        else
        {
            state.CheckedIndices.Remove(optionIndex);
        }

        state.Touched = true;
    }

    public string GetCustomText(int questionIndex) => _states[questionIndex].CustomText;

    public bool SetCustomText(int questionIndex, string? text)
    {
        var state = _states[questionIndex];
        state.CustomText = text ?? string.Empty;
        var switchedToCustom = false;
        if (!string.IsNullOrWhiteSpace(state.CustomText))
        {
            state.Touched = true;
            if (!state.Question.MultiSelect &&
                state.Question.Options.Count > 0 &&
                state.Question.AllowCustom &&
                state.SelectedIndex != state.Question.Options.Count)
            {
                state.SelectedIndex = state.Question.Options.Count;
                switchedToCustom = true;
            }
        }

        return switchedToCustom;
    }

    public UserQuestionItem QuestionAt(int index) => _states[index].Question;

    public string BuildResponseJson()
    {
        var answers = _states.Select(state =>
        {
            var question = state.Question;
            var selected = new List<string>();
            var customText = string.IsNullOrWhiteSpace(state.CustomText)
                ? null
                : state.CustomText.Trim();

            if (question.Options.Count > 0)
            {
                if (question.MultiSelect)
                {
                    foreach (var optionIndex in state.CheckedIndices.OrderBy(i => i))
                    {
                        if (optionIndex >= 0 && optionIndex < question.Options.Count)
                        {
                            selected.Add(question.Options[optionIndex].Label);
                        }
                    }
                }
                else if (state.SelectedIndex >= 0 && state.SelectedIndex < question.Options.Count)
                {
                    selected.Add(question.Options[state.SelectedIndex].Label);
                }
            }

            return new
            {
                questionId = question.Id,
                selected,
                customText,
            };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            cancelled = false,
            answers,
        }, JsonOptions);
    }

    private sealed class QuestionState
    {
        public required UserQuestionItem Question { get; init; }
        public int SelectedIndex { get; set; }
        public HashSet<int> CheckedIndices { get; } = [];
        public string CustomText { get; set; } = string.Empty;
        public bool Touched { get; set; }
    }
}
