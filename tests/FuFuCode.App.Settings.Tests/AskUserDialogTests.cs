using System;
using System.Linq;
using System.Text.Json;
using FuFuCode.App;

namespace FuFuCode.App.Settings.Tests;

internal static class AskUserDialogTests
{
    public static void Run(Action<bool, string> check)
    {
        // 1. 多题混合（单选带推荐与自定义 + 多选带推荐 + 自由输入）
        var payload = JsonSerializer.SerializeToElement(new
        {
            title = "确认部署方案",
            questions = new object[]
            {
                new
                {
                    id = "q_target",
                    header = "目标环境",
                    question = "选择默认部署环境",
                    multiSelect = false,
                    allowCustom = true,
                    options = new object[]
                    {
                        new { label = "本地目录", description = "更新 C:\\CustomPrograms\\FuFuCode", recommended = false },
                        new { label = "隔离沙箱", description = "使用独立数据根", recommended = true },
                    },
                },
                new
                {
                    id = "q_checks",
                    header = "验证项",
                    question = "需要执行哪些回归检查",
                    multiSelect = true,
                    allowCustom = true,
                    options = new object[]
                    {
                        new { label = "离线单测", description = "test-offline", recommended = true },
                        new { label = "架构守卫", description = "Architecture.Tests", recommended = true },
                        new { label = "截图回归", description = "无头截图", recommended = false },
                    },
                },
                new
                {
                    id = "q_note",
                    header = "备注",
                    question = "输入补充约束",
                    multiSelect = false,
                    allowCustom = true,
                    options = Array.Empty<object>(),
                },
            },
        });

        var created = AskUserDialogModel.TryCreate(payload, out var model);
        check(created && model is not null, "ask_user 载荷解析成功");
        if (model is null) return;

        check(model.QuestionCount == 3 && model.ActiveIndex == 0, "多题模型正确初始化题数与当前题");
        check(model.DialogTitleFor(0) == "确认部署方案（1/3）", "多题标题带当前进度");
        check(model.GetSelectedIndex(0) == 1, "单选默认预选推荐项");
        check(model.IsChecked(1, 0) && model.IsChecked(1, 1) && !model.IsChecked(1, 2),
            "多选默认预勾选所有推荐项");

        // 单选输入自定义文本自动切到“其他”
        var switched = model.SetCustomText(0, "仅发布 CLI");
        check(switched && model.IsCustomSelected(0), "单选输入自定义文本自动切到其他选项");

        // 切题、多选修改、自由输入
        check(model.MoveNext() && model.ActiveIndex == 1, "下一题切换成功");
        model.SetChecked(1, 1, false);
        model.SetChecked(1, 2, true);
        check(model.MoveNext() && model.ActiveIndex == 2, "切到第 3 题");
        model.SetCustomText(2, "跳过 FUI 重启");
        check(model.MovePrevious() && model.ActiveIndex == 1, "上一题切换成功");

        // 校验序列化结果与 NativeCSharpChatSession.DispatchAskUserAsync 契约一致
        var json = model.BuildResponseJson();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        check(root.GetProperty("cancelled").ValueKind == JsonValueKind.False, "提交 JSON 含 cancelled=false");
        var answers = root.GetProperty("answers").EnumerateArray().ToArray();
        check(answers.Length == 3, "提交 JSON 返回全部 3 题答案");

        check(answers[0].GetProperty("questionId").GetString() == "q_target" &&
              answers[0].GetProperty("selected").GetArrayLength() == 0 &&
              answers[0].GetProperty("customText").GetString() == "仅发布 CLI",
            "第 1 题选其他时 selected 为空、customText 保留裁剪值");

        var q2Selected = answers[1].GetProperty("selected").EnumerateArray()
            .Select(e => e.GetString()).ToArray();
        check(answers[1].GetProperty("questionId").GetString() == "q_checks" &&
              q2Selected.SequenceEqual(["离线单测", "截图回归"]),
            "第 2 题多选按原顺序输出勾选项");

        check(answers[2].GetProperty("questionId").GetString() == "q_note" &&
              answers[2].GetProperty("selected").GetArrayLength() == 0 &&
              answers[2].GetProperty("customText").GetString() == "跳过 FUI 重启",
            "第 3 题自由输入写入 customText");

        // 2. 单题常规单选
        var singlePayload = JsonSerializer.SerializeToElement(new
        {
            questions = new object[]
            {
                new
                {
                    id = "q1",
                    question = "是否继续？",
                    options = new object[]
                    {
                        new { label = "继续" },
                        new { label = "跳过" },
                    },
                },
            },
        });
        check(AskUserDialogModel.TryCreate(singlePayload, out var single) && single is not null,
            "单题省略 title/multiSelect/allowCustom 可正常解析");
        if (single is not null)
        {
            check(single.DialogTitleFor(0) == "模型提问", "单题无 title 时使用默认标题且不带计数");
            single.SelectOption(0, 1);
            using var singleDoc = JsonDocument.Parse(single.BuildResponseJson());
            var singleSel = singleDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString();
            check(singleSel == "跳过", "单选切换后输出选中标签");
        }

        // 3. 空/非法载荷拒绝
        var emptyPayload = JsonSerializer.SerializeToElement(new { questions = Array.Empty<object>() });
        check(!AskUserDialogModel.TryCreate(emptyPayload, out _), "空问题列表被拒绝");
    }
}
