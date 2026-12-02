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
            """), ToolEffect.Session),
        static (d, c, t) => Task.FromResult(d.ExecuteUpdatePlan(c)));

    private PureToolResult ExecuteUpdatePlan(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            if (!doc.RootElement.TryGetProperty("steps", out var stepsElem) || stepsElem.ValueKind != JsonValueKind.Array)
                return new PureToolResult(call.Id, false, "缺少必需参数 'steps' 数组。");

            if (stepsElem.GetArrayLength() > 50)
                return new PureToolResult(call.Id, false, "计划步骤过多，最多允许 50 个。");

            var steps = new List<PlanStep>();
            var inProgressCount = 0;
            foreach (var step in stepsElem.EnumerateArray())
            {
                if (!step.TryGetProperty("title", out var titleElem) || titleElem.GetString() is not { Length: > 0 } title)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含非空 'title'。");
                if (title.Length > 200)
                    return new PureToolResult(call.Id, false, "步骤标题过长，最多 200 字符。");

                if (!step.TryGetProperty("status", out var statusElem) || statusElem.GetString() is not { } rawStatus)
                    return new PureToolResult(call.Id, false, "每个步骤必须包含 'status'。");
                var status = rawStatus.ToLowerInvariant();

                if (status is not ("pending" or "in_progress" or "completed"))
                    return new PureToolResult(call.Id, false, $"无效的状态 '{status}'，仅支持 pending / in_progress / completed。");

                if (status == "in_progress") inProgressCount++;
                steps.Add(new PlanStep(title, status));
            }

            if (inProgressCount > 1)
                return new PureToolResult(call.Id, false, "同时最多只能有 1 个步骤处于 'in_progress' 状态。");

            string? notes = null;
            if (doc.RootElement.TryGetProperty("notes", out var notesElem) && notesElem.GetString() is { } n)
                notes = n;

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
