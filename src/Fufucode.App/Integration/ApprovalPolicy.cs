using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Fufucode.Core;
using Fufucode.Core.Security;

namespace Fufucode.App.Integration;

/// <summary>
/// “始终允许”规则：按项目 + 工具名记住的审批放行（持久化真源为 <see cref="ApprovalRuleStore"/>）。
/// 命中规则时不再弹窗、不再生成通知，直接以“允许”应答；需要安全中心确认的请求绝不命中。
/// </summary>
internal static class ApprovalPolicy
{
    private static readonly object Gate = new();
    private static readonly HashSet<(string Project, string Tool)> Rules = new();
    private static string? _dataRoot;
    private static bool _loaded;

    /// <summary>数据根切换（启动/自测隔离）时重载；同一路径只读一次。</summary>
    internal static void Configure(string dataRoot)
    {
        var normalizedRoot = System.IO.Path.GetFullPath(dataRoot);
        lock (Gate)
        {
            if (_loaded && string.Equals(_dataRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase)) return;
            _dataRoot = normalizedRoot;
            ReloadUnlocked();
        }
    }

    internal static void Reload()
    {
        lock (Gate)
        {
            if (_dataRoot is null) return;
            ReloadUnlocked();
        }
    }

    internal static IReadOnlyList<ApprovalRuleStore.Rule> ListRules(string? dataRoot = null)
    {
        var root = dataRoot ?? _dataRoot;
        return string.IsNullOrWhiteSpace(root) ? [] : ApprovalRuleStore.List(root);
    }

    internal static bool RemoveRule(string projectPath, string tool, string? dataRoot = null)
    {
        var root = dataRoot ?? _dataRoot;
        if (string.IsNullOrWhiteSpace(root)) return false;
        var ok = ApprovalRuleStore.Remove(root, projectPath, tool);
        lock (Gate)
        {
            if (_dataRoot is not null && string.Equals(_dataRoot, System.IO.Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                ReloadUnlocked();
        }
        return ok;
    }

    internal static bool ClearRules(string? dataRoot = null)
    {
        var root = dataRoot ?? _dataRoot;
        if (string.IsNullOrWhiteSpace(root)) return false;
        var ok = ApprovalRuleStore.Clear(root);
        lock (Gate)
        {
            if (_dataRoot is not null && string.Equals(_dataRoot, System.IO.Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                ReloadUnlocked();
        }
        return ok;
    }

    /// <summary>是否需要直接放行该审批请求。</summary>
    internal static bool IsAlwaysAllowed(ExtensionUiRequest request, string? projectPath)
    {
        if (RequiresSecurityConfirmation(request) || ToolOf(request) is not { } tool) return false;
        var project = ApprovalRuleStore.NormalizeProject(projectPath);
        lock (Gate)
        {
            if (!_loaded) return false;
            return Rules.Contains((project, tool.ToLowerInvariant()));
        }
    }

    /// <summary>记住“始终允许”；写入失败时报错，不假装已保存。</summary>
    internal static bool Remember(ExtensionUiRequest request, string? projectPath)
    {
        if (RequiresSecurityConfirmation(request) || ToolOf(request) is not { } tool || string.IsNullOrWhiteSpace(projectPath)) return false;
        var project = ApprovalRuleStore.NormalizeProject(projectPath);
        var normalizedTool = tool.ToLowerInvariant();
        lock (Gate)
        {
            if (_dataRoot is null) return false;
            if (!Rules.Add((project, normalizedTool))) return true;
            if (ApprovalRuleStore.Add(_dataRoot, project, normalizedTool)) return true;
            Rules.Remove((project, normalizedTool));
            return false;
        }
    }

    internal static bool RequiresSecurityConfirmation(ExtensionUiRequest request) =>
        request.Payload.ValueKind == JsonValueKind.Object &&
        request.Payload.TryGetProperty("securityRequired", out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>审批请求对应的工具名；非工具审批（扩展 ask）按方法名归类。</summary>
    internal static string? ToolOf(ExtensionUiRequest request)
    {
        var payload = request.Payload;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("toolName", out var tool) && tool.ValueKind == JsonValueKind.String)
        {
            var name = tool.GetString();
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        return string.IsNullOrWhiteSpace(request.Method) ? null : "dialog:" + request.Method;
    }

    /// <summary>审批正文里的工具参数原文（系统通知与页内弹窗展示同一份）。</summary>
    internal static string? DetailOf(ExtensionUiRequest request)
    {
        var payload = request.Payload;
        if (payload.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in new[] { "arguments", "message" })
        {
            if (payload.TryGetProperty(property, out var field) && field.ValueKind == JsonValueKind.String)
                return field.GetString();
        }
        return null;
    }

    private static void ReloadUnlocked()
    {
        _loaded = true;
        Rules.Clear();
        if (_dataRoot is null) return;
        foreach (var rule in ApprovalRuleStore.List(_dataRoot))
            Rules.Add((rule.Project, rule.Tool));
    }
}
