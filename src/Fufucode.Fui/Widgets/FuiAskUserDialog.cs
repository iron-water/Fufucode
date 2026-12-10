using System.Text.Encodings.Web;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Backend;

namespace Fufucode.Fui;

/// <summary>
/// Interactive multi-question TUI component for the FUMO <c>ask_user</c> primitive tool
/// (modeled after Claude Code / OMP / Codex interactive user prompts: question tabs,
/// single-select radio + multi-select checkbox with descriptions and recommended badges,
/// inline free-text "其他（自定义输入）", full keyboard + mouse navigation).
/// </summary>
internal static class FuiAskUserDialog
{
    private const string ChoiceFieldId = "choice";
    private const string CustomFieldId = "custom";
    private const string CustomOptionValue = "__fui_custom__";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class QuestionState
    {
        public required UserQuestionItem Question { get; init; }
        public int SelectedIndex { get; set; }
        public HashSet<int> CheckedIndices { get; } = [];
        public string CustomText { get; set; } = "";
        public bool Touched { get; set; }
    }

    internal static FuiDialog? TryCreate(
        TuiEvent.DialogRequest request,
        Action<PiExtensionUiResponse> respond)
    {
        if (string.IsNullOrWhiteSpace(request.PayloadJson) ||
            !ProductionToolDispatcher.TryParseAskUserRequest(request.PayloadJson, out var parsed, out _) ||
            parsed is null || parsed.Questions.Count == 0)
        {
            return null;
        }

        var states = parsed.Questions.Select(q =>
        {
            var recIdx = 0;
            for (var i = 0; i < q.Options.Count; i++)
            {
                if (q.Options[i].Recommended)
                {
                    recIdx = i;
                    break;
                }
            }
            var st = new QuestionState
            {
                Question = q,
                SelectedIndex = recIdx
            };
            if (q.MultiSelect && q.Options.Count > 0 && q.Options[recIdx].Recommended)
                st.CheckedIndices.Add(recIdx);
            return st;
        }).ToArray();

        var activeIndex = 0;
        FuiDialog? dialog = null;

        void CaptureCurrentPage()
        {
            if (dialog is null) return;
            var st = states[activeIndex];
            var choiceField = dialog.FindField(ChoiceFieldId);
            if (choiceField is not null)
            {
                if (st.Question.MultiSelect)
                {
                    st.CheckedIndices.Clear();
                    foreach (var idx in choiceField.CheckedIndices)
                        st.CheckedIndices.Add(idx);
                    if (st.CheckedIndices.Count > 0) st.Touched = true;
                }
                else
                {
                    st.SelectedIndex = choiceField.SelectedIndex;
                    st.Touched = true;
                }
            }
            var customField = dialog.FindField(CustomFieldId);
            if (customField is not null)
            {
                st.CustomText = customField.TextValue;
                if (!string.IsNullOrWhiteSpace(st.CustomText)) st.Touched = true;
            }
        }

        string BuildTitle(int idx)
        {
            var baseTitle = !string.IsNullOrWhiteSpace(parsed.Title)
                ? parsed.Title!
                : "模型提问";
            return states.Length > 1
                ? $"{baseTitle} · 问题 {idx + 1}/{states.Length}"
                : baseTitle;
        }

        FuiDialogTab[]? BuildTabs()
        {
            if (states.Length <= 1) return null;
            return states.Select((st, idx) =>
            {
                var tabLabel = !string.IsNullOrWhiteSpace(st.Question.Header)
                    ? st.Question.Header!
                    : TerminalText.Clip(TerminalText.SingleLine(st.Question.Question), 12);
                var answered = IsAnswered(st);
                return new FuiDialogTab(st.Question.Id, tabLabel, Completed: answered);
            }).ToArray();
        }

        (List<FuiDialogField> Fields, List<FuiDialogButton> Buttons, string FooterHint) BuildPage(int idx)
        {
            var st = states[idx];
            var q = st.Question;
            var fields = new List<FuiDialogField>(4)
            {
                FuiDialogField.Note("question", q.Question)
            };

            if (q.Options.Count > 0)
            {
                var opts = new List<FuiDialogOption>(q.Options.Count + (q.AllowCustom ? 1 : 0));
                for (var i = 0; i < q.Options.Count; i++)
                {
                    var o = q.Options[i];
                    opts.Add(new FuiDialogOption(
                        o.Label,
                        $"{i + 1}. {o.Label}",
                        Description: o.Description,
                        Recommended: o.Recommended));
                }
                if (q.AllowCustom)
                {
                    opts.Add(new FuiDialogOption(
                        CustomOptionValue,
                        $"{q.Options.Count + 1}. ✎ 其他（在下方输入自定义回答）",
                        Description: "选中此项并在下方输入框填写你的自定义说明"));
                }

                if (q.MultiSelect)
                {
                    fields.Add(FuiDialogField.Checkbox(
                        ChoiceFieldId,
                        "可多选（Space 勾选 · 数字键快速切换）：",
                        opts,
                        st.CheckedIndices,
                        onLiveChange: f =>
                        {
                            st.CheckedIndices.Clear();
                            foreach (var c in f.CheckedIndices) st.CheckedIndices.Add(c);
                            st.Touched = true;
                        }));
                }
                else
                {
                    fields.Add(FuiDialogField.Radio(
                        ChoiceFieldId,
                        "请选择一项（↑↓ / 数字键 / 双击选项确认）：",
                        opts,
                        Math.Clamp(st.SelectedIndex, 0, opts.Count - 1),
                        onLiveChange: f =>
                        {
                            st.SelectedIndex = f.SelectedIndex;
                            st.Touched = true;
                        }));
                }

                if (q.AllowCustom)
                {
                    fields.Add(FuiDialogField.TextInput(
                        CustomFieldId,
                        "自定义回答 / 补充说明（可选）：",
                        st.CustomText,
                        placeholder: "输入自定义回答或额外约束…",
                        multiline: false,
                        onLiveChange: f =>
                        {
                            st.CustomText = f.TextValue;
                            if (!string.IsNullOrWhiteSpace(f.TextValue))
                            {
                                st.Touched = true;
                                // Auto-select the "Other" option when typing custom text on single-select.
                                if (!q.MultiSelect && dialog?.FindField(ChoiceFieldId) is { } cf && cf.Options.Count > q.Options.Count)
                                {
                                    cf.SelectedIndex = q.Options.Count;
                                    st.SelectedIndex = q.Options.Count;
                                }
                            }
                        }));
                }
            }
            else
            {
                fields.Add(FuiDialogField.TextInput(
                    CustomFieldId,
                    "请输入你的回答：",
                    st.CustomText,
                    placeholder: "输入回答后按 Enter 提交",
                    multiline: false,
                    onLiveChange: f =>
                    {
                        st.CustomText = f.TextValue;
                        if (!string.IsNullOrWhiteSpace(f.TextValue)) st.Touched = true;
                    }));
            }

            var buttons = new List<FuiDialogButton>(4);
            if (states.Length == 1)
            {
                buttons.Add(new("submit", "提交回答", Primary: true));
                buttons.Add(new("cancel", "取消"));
            }
            else
            {
                var isLast = idx == states.Length - 1;
                if (idx > 0)
                    buttons.Add(new("prev", "← 上一题"));
                if (!isLast)
                {
                    buttons.Add(new("next", "下一题 →", Primary: true));
                    buttons.Add(new("submit", "提交全部"));
                }
                else
                {
                    buttons.Add(new("submit", "提交全部回答", Primary: true));
                }
                buttons.Add(new("cancel", "取消"));
            }

            var footer = states.Length > 1
                ? "↑↓ 选择 · 双击选项确认 · ←→/点击页签 切题 · Space 勾选 · Tab 自定义 · Enter 下一题/提交 · Esc 取消"
                : q.MultiSelect
                    ? "↑↓ 移动 · Space 勾选 · Tab 切自定义输入 · Enter 提交 · Esc 取消"
                    : "↑↓ / 数字键选择 · 双击选项确认 · Tab 切自定义输入 · Enter 提交 · Esc 取消";
            return (fields, buttons, footer);
        }

        void SwitchTo(int targetIdx)
        {
            if (dialog is null || targetIdx < 0 || targetIdx >= states.Length) return;
            CaptureCurrentPage();
            activeIndex = targetIdx;
            var (fields, buttons, footer) = BuildPage(activeIndex);
            dialog.ReplacePage(BuildTitle(activeIndex), SubtitleFor(states[activeIndex]), fields, buttons, BuildTabs(), activeIndex, footer);
        }

        string BuildAnswersJson()
        {
            CaptureCurrentPage();
            var answers = states.Select(st =>
            {
                var q = st.Question;
                var selected = new List<string>();
                string? customText = string.IsNullOrWhiteSpace(st.CustomText) ? null : st.CustomText.Trim();
                if (q.Options.Count > 0)
                {
                    if (q.MultiSelect)
                    {
                        foreach (var i in st.CheckedIndices.OrderBy(x => x))
                        {
                            if (i >= 0 && i < q.Options.Count)
                                selected.Add(q.Options[i].Label);
                        }
                    }
                    else if (st.SelectedIndex >= 0 && st.SelectedIndex < q.Options.Count)
                    {
                        selected.Add(q.Options[st.SelectedIndex].Label);
                    }
                }
                return new
                {
                    questionId = q.Id,
                    selected,
                    customText
                };
            }).ToArray();

            return JsonSerializer.Serialize(new
            {
                cancelled = false,
                answers
            }, JsonOptions);
        }

        var (initialFields, initialButtons, initialFooter) = BuildPage(0);
        dialog = new FuiDialog(
            id: $"ask_user:{request.Id}",
            title: BuildTitle(0),
            fields: initialFields,
            buttons: initialButtons,
            subtitle: SubtitleFor(states[0]),
            footerHint: initialFooter,
            isExtensionDialog: true,
            tabs: BuildTabs(),
            activeTabIndex: 0,
            onTabSelected: (idx, _) => SwitchTo(idx),
            onBeforeSubmit: (buttonId, dlg) =>
            {
                // If user selected the "Other (custom)" radio option and hit Enter without typing yet,
                // focus the custom input box instead of submitting an empty custom answer.
                var st = states[activeIndex];
                if (buttonId is "submit" or "next" &&
                    !st.Question.MultiSelect &&
                    st.Question.Options.Count > 0 &&
                    st.Question.AllowCustom &&
                    dlg.FocusedField?.Id == ChoiceFieldId &&
                    dlg.FocusedField.SelectedIndex == st.Question.Options.Count &&
                    string.IsNullOrWhiteSpace(dlg.FindField(CustomFieldId)?.TextValue))
                {
                    var customIdx = -1;
                    for (var i = 0; i < dlg.Fields.Count; i++)
                        if (dlg.Fields[i].Id == CustomFieldId) { customIdx = i; break; }
                    if (customIdx >= 0)
                    {
                        dlg.FocusField(customIdx);
                        return false;
                    }
                }

                if (buttonId == "prev")
                {
                    SwitchTo(Math.Max(0, activeIndex - 1));
                    return false;
                }
                if (buttonId == "next")
                {
                    SwitchTo(Math.Min(states.Length - 1, activeIndex + 1));
                    return false;
                }
                return true;
            },
            onSubmit: (buttonId, _) =>
            {
                if (buttonId == "cancel")
                {
                    respond(PiExtensionUiResponse.Cancel());
                    return;
                }
                respond(PiExtensionUiResponse.WithValue(BuildAnswersJson()));
            },
            onCancel: _ => respond(PiExtensionUiResponse.Cancel()));

        return dialog;
    }

    private static string SubtitleFor(QuestionState st)
    {
        var mode = st.Question.Options.Count == 0
            ? "自由输入"
            : st.Question.MultiSelect ? "多选题" : "单选题";
        return string.IsNullOrWhiteSpace(st.Question.Header)
            ? $"模型交互问答 · {mode}"
            : $"{st.Question.Header} · {mode}";
    }

    private static bool IsAnswered(QuestionState st)
    {
        if (!string.IsNullOrWhiteSpace(st.CustomText)) return true;
        if (st.Question.Options.Count == 0) return false;
        return st.Question.MultiSelect ? st.CheckedIndices.Count > 0 : st.Touched;
    }
}
