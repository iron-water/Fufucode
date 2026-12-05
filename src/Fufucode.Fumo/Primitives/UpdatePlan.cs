using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fufucode.Core.Diagnostics;
using Fufucode.Core.Shell;
namespace Fufucode.Core.Backend;

public sealed partial class ProductionToolDispatcher
{
    private static readonly Primitive UpdatePlan = new(new(new("update_plan",
            "更新多步任务计划；最多一项 in_progress，完成一步即更新。",
            """
            {
                "type": "object",
                "properties": {
                    "steps": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "title": { "type": "string" },
                                "status": { "type": "string", "enum": ["pending", "in_progress", "completed"] }
                            },
                            "required": ["title", "status"]
                        }
                    },
                    "notes": { "type": "string" }
                },
                "required": ["steps"]
            }
            """), ToolEffect.Session) { MaxResultChars = 8 * 1024 },
        static (d, c, t) => Task.FromResult(d.ExecuteUpdatePlan(c)));

    private const int MaxPlanNotesChars = 2000;

    private PureToolResult ExecuteUpdatePlan(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            if (!doc.RootElement.TryGetProperty("steps", out var stepsElem) || stepsElem.ValueKind != JsonValueKind.Array)
                return new PureToolResult(call.Id, false, "缺少必需参数 'steps' 数组。");

            if (stepsElem.GetArrayLength() > 50)
                return new PureToolResult(call.Id, false, "计划步骤过多，最多允许 50 个。");

            var steps = new List<PlanStep>();
            var inProgressCount = 0;
            var stepIndex = 0;
            foreach (var step in stepsElem.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, $"steps[{stepIndex}] 必须是对象。");
                if (!step.TryGetProperty("title", out var titleElem) ||
                    titleElem.ValueKind != JsonValueKind.String ||
                    titleElem.GetString()?.Trim() is not { Length: > 0 } title)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含非空 'title'。");
                if (title.Length > 200)
                    return new PureToolResult(call.Id, false, "步骤标题过长，最多 200 字符。");

                if (!step.TryGetProperty("status", out var statusElem) ||
                    statusElem.ValueKind != JsonValueKind.String ||
                    statusElem.GetString() is not { } rawStatus)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含 'status'。");
                var status = rawStatus.Trim().ToLowerInvariant();

                if (status is not ("pending" or "in_progress" or "completed"))
                    return new PureToolResult(call.Id, false, $"无效的状态 '{status}'，仅支持 pending / in_progress / completed。");

                if (status == "in_progress") inProgressCount++;
                steps.Add(new PlanStep(title, status));
                stepIndex++;
            }

            if (inProgressCount > 1)
                return new PureToolResult(call.Id, false, "同时最多只能有 1 个步骤处于 'in_progress' 状态。");

            string? notes = null;
            if (doc.RootElement.TryGetProperty("notes", out var notesElem) && notesElem.ValueKind != JsonValueKind.Null)
            {
                if (notesElem.ValueKind != JsonValueKind.String)
                    return new PureToolResult(call.Id, false, "参数 'notes' 必须是字符串。");
                var trimmed = notesElem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    if (trimmed.Length > MaxPlanNotesChars)
                        return new PureToolResult(call.Id, false, $"计划备注过长，最多 {MaxPlanNotesChars} 字符。");
                    notes = trimmed;
                }
            }

            CurrentPlan = new AgentPlan(steps, notes);

            var sb = new StringBuilder();
            sb.AppendLine("[计划已更新]");
            for (var i = 0; i < steps.Count; i++)
            {
                var icon = steps[i].Status switch
                {
                    "completed" => "[x]",
                    "in_progress" => "[>]",
                    _ => "[ ]"
                };
                sb.AppendLine($"{icon} {i + 1}. {steps[i].Title} ({steps[i].Status})");
            }
            if (!string.IsNullOrEmpty(notes))
                sb.AppendLine($"备注: {notes}");

            return new PureToolResult(call.Id, true, sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"更新计划失败：{ex.Message}");
        }
    }
}
