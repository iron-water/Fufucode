using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Backend;

/// <summary>One selectable choice in an <c>ask_user</c> interactive question.</summary>
public sealed record UserQuestionOption(
    string Label,
    string? Description = null,
    bool Recommended = false);

/// <summary>One structured question presented by the <c>ask_user</c> primitive.</summary>
public sealed record UserQuestionItem(
    string Id,
    string? Header,
    string Question,
    IReadOnlyList<UserQuestionOption> Options,
    bool MultiSelect = false,
    bool AllowCustom = true);

/// <summary>Host-agnostic interactive Q&amp;A request issued by the <c>ask_user</c> primitive.</summary>
public sealed record UserQuestionRequest(
    string? Title,
    IReadOnlyList<UserQuestionItem> Questions);

/// <summary>Structured answer for one <c>ask_user</c> question.</summary>
public sealed record UserQuestionAnswer(
    string QuestionId,
    IReadOnlyList<string> Selected,
    string? CustomText = null);

/// <summary>Structured human response returned from a host TUI/GUI Q&amp;A component.</summary>
public sealed record UserQuestionResponse(
    bool Cancelled,
    IReadOnlyList<UserQuestionAnswer> Answers,
    string? Note = null);

public sealed partial class ProductionToolDispatcher
{
    public const string AskUserToolName = "ask_user";
    private const int MaxAskUserQuestions = 4;
    private const int MaxAskUserOptions = 8;
    private static readonly JsonSerializerOptions AskUserJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Host-injected interactive Q&amp;A callback. Wired by <c>NativeCSharpChatSession</c> to the
    /// session UI request channel so TUI/GUI hosts can render native interactive components while
    /// keeping FUMO completely UI-agnostic. Null in headless CLI / subagent contexts.
    /// </summary>
    public Func<UserQuestionRequest, CancellationToken, Task<UserQuestionResponse>>? AskUserHandler { get; set; }

    private static readonly Primitive AskUser = new(new(new(AskUserToolName,
            "向用户发起结构化交互式提问（支持 1-4 个问题、单选/多选选项、推荐标注与自由输入），用于澄清需求或确认关键设计决策；仅在存在真实歧义或高影响分叉时调用，不要用于简单是非确认。",
            """
            {
                "type": "object",
                "properties": {
                    "title": {
                        "type": "string",
                        "description": "可选的简短问答标题（例如“确认实现方案”）。"
                    },
                    "questions": {
                        "type": "array",
                        "minItems": 1,
                        "maxItems": 4,
                        "description": "要询问用户的问题列表（1 到 4 个）。",
                        "items": {
                            "type": "object",
                            "properties": {
                                "id": {
                                    "type": "string",
                                    "description": "可选问题标识，省略时自动分配 q1..q4。"
                                },
                                "header": {
                                    "type": "string",
                                    "description": "可选简短页签标签（最多 16 字符，例如“存储方式”）。"
                                },
                                "question": {
                                    "type": "string",
                                    "description": "清晰完整的问题正文。"
                                },
                                "options": {
                                    "type": "array",
                                    "maxItems": 8,
                                    "description": "候选项列表（留空则直接展示自由文本输入框）。",
                                    "items": {
                                        "type": "object",
                                        "properties": {
                                            "label": { "type": "string", "description": "简短选项名称。" },
                                            "description": { "type": "string", "description": "可选的补充说明或权衡。" },
                                            "recommended": { "type": "boolean", "description": "是否为推荐选项。" }
                                        },
                                        "required": ["label"]
                                    }
                                },
                                "multi_select": {
                                    "type": "boolean",
                                    "description": "是否允许选择多个选项（默认 false 单选）。"
                                },
                                "allow_custom": {
                                    "type": "boolean",
                                    "description": "是否额外提供“其他（自定义输入）”自由填写项（默认 true）。"
                                }
                            },
                            "required": ["question"]
                        }
                    }
                },
                "required": ["questions"]
            }
            """), ToolEffect.Session) { MaxResultChars = 16 * 1024 },
        static (d, c, t) => d.ExecuteAskUserAsync(c, t));

    private async Task<PureToolResult> ExecuteAskUserAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        if (!TryParseAskUserRequest(call.ArgumentsJson, out var request, out var parseError))
            return new PureToolResult(call.Id, false, parseError);

        var handler = AskUserHandler;
        if (handler is null)
        {
            return new PureToolResult(call.Id, false,
                "当前运行环境未挂载交互式问答界面（无界面 CLI 或子代理上下文）；请直接在文本回复中向用户提问，或基于合理默认方案继续。");
        }

        UserQuestionResponse response;
        try
        {
            response = await handler(request!, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"交互式问答调用失败：{ex.Message}");
        }

        if (response.Cancelled)
        {
            var cancelJson = JsonSerializer.Serialize(new
            {
                status = "cancelled",
                message = string.IsNullOrWhiteSpace(response.Note)
                    ? "用户取消了交互式问答。请不要立即重复弹出相同问题，可直接向用户说明或按安全默认继续。"
                    : response.Note
            }, AskUserJsonOptions);
            return new PureToolResult(call.Id, true, cancelJson);
        }

        var answerById = response.Answers.ToDictionary(a => a.QuestionId, StringComparer.OrdinalIgnoreCase);
        var formattedAnswers = request!.Questions.Select(q =>
        {
            answerById.TryGetValue(q.Id, out var ans);
            var selected = ans?.Selected?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [];
            var custom = string.IsNullOrWhiteSpace(ans?.CustomText) ? null : ans!.CustomText!.Trim();
            return new
            {
                id = q.Id,
                header = q.Header,
                question = q.Question,
                selected,
                customText = custom
            };
        }).ToArray();

        var resultJson = JsonSerializer.Serialize(new
        {
            status = "answered",
            title = request.Title,
            answers = formattedAnswers,
            note = string.IsNullOrWhiteSpace(response.Note) ? null : response.Note
        }, AskUserJsonOptions);
        return new PureToolResult(call.Id, true, resultJson);
    }

    public static bool TryParseAskUserRequest(string argumentsJson, out UserQuestionRequest? request, out string error)
    {
        request = null;
        error = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "工具参数必须是 JSON 对象。";
                return false;
            }

            string? title = null;
            if (root.TryGetProperty("title", out var titleElem) && titleElem.ValueKind != JsonValueKind.Null)
            {
                if (titleElem.ValueKind != JsonValueKind.String)
                {
                    error = "参数 'title' 必须是字符串。";
                    return false;
                }
                var trimmed = titleElem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (trimmed.Length > 80)
                    {
                        error = "参数 'title' 过长，最多 80 字符。";
                        return false;
                    }
                    title = trimmed;
                }
            }

            if (!root.TryGetProperty("questions", out var questionsElem) || questionsElem.ValueKind != JsonValueKind.Array)
            {
                error = "缺少必需参数 'questions' 数组。";
                return false;
            }

            var qCount = questionsElem.GetArrayLength();
            if (qCount < 1 || qCount > MaxAskUserQuestions)
            {
                error = $"参数 'questions' 需包含 1 到 {MaxAskUserQuestions} 个问题（当前：{qCount}）。";
                return false;
            }

            var questions = new List<UserQuestionItem>(qCount);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var item in questionsElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = $"questions[{index}] 必须是 JSON 对象。";
                    return false;
                }

                if (!item.TryGetProperty("question", out var qElem) ||
                    qElem.ValueKind != JsonValueKind.String ||
                    qElem.GetString()?.Trim() is not { Length: > 0 } questionText)
                {
                    error = $"questions[{index}] 缺少非空 'question' 字符串。";
                    return false;
                }
                if (questionText.Length > 600)
                {
                    error = $"questions[{index}].question 过长，最多 600 字符。";
                    return false;
                }

                var rawId = ReadOptionalString(item, "id");
                var id = string.IsNullOrWhiteSpace(rawId) ? $"q{index + 1}" : rawId.Trim();
                if (!seenIds.Add(id))
                    id = $"{id}_{index + 1}";

                var header = ReadOptionalString(item, "header")?.Trim();
                if (!string.IsNullOrEmpty(header) && header.Length > 24)
                    header = header[..24];

                var multiSelect = ReadOptionalBool(item, "multi_select")
                    ?? ReadOptionalBool(item, "multiSelect")
                    ?? ReadOptionalBool(item, "is_multi_select")
                    ?? false;

                var allowCustom = ReadOptionalBool(item, "allow_custom")
                    ?? ReadOptionalBool(item, "allowCustom")
                    ?? true;

                var options = new List<UserQuestionOption>();
                if (item.TryGetProperty("options", out var optsElem) && optsElem.ValueKind != JsonValueKind.Null)
                {
                    if (optsElem.ValueKind != JsonValueKind.Array)
                    {
                        error = $"questions[{index}].options 必须是数组。";
                        return false;
                    }
                    if (optsElem.GetArrayLength() > MaxAskUserOptions)
                    {
                        error = $"questions[{index}].options 最多允许 {MaxAskUserOptions} 个选项。";
                        return false;
                    }
                    var optIndex = 0;
                    foreach (var opt in optsElem.EnumerateArray())
                    {
                        if (opt.ValueKind == JsonValueKind.String)
                        {
                            var strLabel = opt.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(strLabel))
                                options.Add(new UserQuestionOption(strLabel));
                        }
                        else if (opt.ValueKind == JsonValueKind.Object)
                        {
                            if (!opt.TryGetProperty("label", out var labelElem) ||
                                labelElem.ValueKind != JsonValueKind.String ||
                                labelElem.GetString()?.Trim() is not { Length: > 0 } label)
                            {
                                error = $"questions[{index}].options[{optIndex}] 缺少非空 'label'。";
                                return false;
                            }
                            if (label.Length > 140)
                            {
                                error = $"questions[{index}].options[{optIndex}].label 过长，最多 140 字符。";
                                return false;
                            }
                            var desc = ReadOptionalString(opt, "description")?.Trim();
                            if (!string.IsNullOrEmpty(desc) && desc.Length > 300)
                                desc = desc[..300];
                            var recommended = ReadOptionalBool(opt, "recommended") ?? false;
                            options.Add(new UserQuestionOption(label, string.IsNullOrEmpty(desc) ? null : desc, recommended));
                        }
                        else
                        {
                            error = $"questions[{index}].options[{optIndex}] 必须是对象或字符串。";
                            return false;
                        }
                        optIndex++;
                    }
                }

                questions.Add(new UserQuestionItem(id, string.IsNullOrEmpty(header) ? null : header, questionText, options, multiSelect, allowCustom));
                index++;
            }

            request = new UserQuestionRequest(title, questions);
            return true;
        }
        catch (JsonException ex)
        {
            error = $"参数 JSON 解析失败：{ex.Message}";
            return false;
        }
    }

    private static string? ReadOptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool? ReadOptionalBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop)
            ? prop.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;
}
