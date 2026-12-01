using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Fufucode.Core;

/// <summary>
/// 与桌面端 <c>SessionOrganization</c>（<c>sessions:organization:v1</c>）、
/// <c>ProjectOrder</c>（<c>projects:order:v1</c>）和独立工作区（<c>&lt;root&gt;/workspace</c>）
/// 共享同一 <c>desktop.db</c> 键空间的只读/安全写入桥接，保证 App 与 FUI 在
/// 「分区 → 项目 → 会话」三级制下完全一致。
/// </summary>
public sealed record SessionSectionRecord(string Id, string Name);

public sealed record SessionProjectOptionsRecord(string Name, string Folder, string? SectionId = null);

public sealed record SessionPlacementRecord(string? ProjectId = null, string? SectionId = null);

public sealed record SessionOrganizationSnapshot
{
    public List<SessionSectionRecord> Sections { get; init; } = [];
    public Dictionary<string, SessionProjectOptionsRecord> Projects { get; init; } = [];
    public Dictionary<string, SessionPlacementRecord> Sessions { get; init; } = [];
    public bool ActivityView { get; init; }
    public string Priority { get; init; } = "attention";
}

public sealed record ProjectDisplayInfo(string Name, string Folder, string? SectionId, string? SectionName);

public static class SessionOrganizationBridge
{
    public const string OrganizationKey = "sessions:organization:v1";
    public const string ProjectOrderKey = "projects:order:v1";

    public static string ScratchWorkspacePath(AppDataLayout layout) =>
        Path.Combine(layout.Root, "workspace");

    public static bool IsScratchWorkspace(AppDataLayout layout, string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return false;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            var scratch = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ScratchWorkspacePath(layout)));
            return string.Equals(full, scratch, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>加载三级组织状态；若原配置损坏，返回默认空态并标记 <paramref name="corrupt"/> 为 true，绝不覆盖原损坏数据。</summary>
    public static SessionOrganizationSnapshot Load(DesktopMetadataStore store, out bool corrupt)
    {
        corrupt = false;
        var json = store.GetPreference(OrganizationKey);
        if (json is null) return new();
        try
        {
            var state = JsonSerializer.Deserialize<SessionOrganizationSnapshot>(json);
            if (state is null || state.Sections is null || state.Projects is null || state.Sessions is null ||
                state.Priority is not ("attention" or "pinned" or "scheduled") ||
                state.Sections.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Name)) ||
                state.Sections.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != state.Sections.Count ||
                state.Projects.Any(p => p.Value is null || string.IsNullOrWhiteSpace(p.Value.Name) ||
                    string.IsNullOrWhiteSpace(p.Value.Folder) || !Path.IsPathFullyQualified(p.Value.Folder)) ||
                state.Sessions.Any(s => s.Value is null))
            {
                corrupt = true;
                return new();
            }
            return state;
        }
        catch (JsonException)
        {
            corrupt = true;
            return new();
        }
    }

    public static SessionOrganizationSnapshot Load(DesktopMetadataStore store) => Load(store, out _);

    public static ProjectDisplayInfo DescribeProject(SessionOrganizationSnapshot state, ProjectRecord project)
    {
        var fallbackName = Path.GetFileName(project.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(fallbackName)) fallbackName = project.Path;
        if (!state.Projects.TryGetValue(project.Id, out var options))
            return new(fallbackName, project.Path, null, null);
        var sectionName = options.SectionId is { Length: > 0 } sid
            ? state.Sections.FirstOrDefault(s => string.Equals(s.Id, sid, StringComparison.Ordinal))?.Name
            : null;
        return new(options.Name, options.Folder, sectionName is null ? null : options.SectionId, sectionName);
    }

    public static ProjectDisplayInfo DescribeProject(DesktopMetadataStore store, ProjectRecord project) =>
        DescribeProject(Load(store), project);

    /// <summary>
    /// 同步三级制展示归属：把会话归入目标项目（清除原有独立分区挂靠）。
    /// 若目标项目归属于某分区，App 的三级视图会自动在「目标分区 → 目标项目」下展示该会话。
    /// 若原配置 JSON 损坏，则保留原配置不动。
    /// </summary>
    public static void PlaceSessionInProject(DesktopMetadataStore store, string sessionId, string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        _ = store.GetSession(sessionId);
        _ = store.GetProject(projectId);
        var state = Load(store, out var corrupt);
        if (corrupt) return;
        var sessions = new Dictionary<string, SessionPlacementRecord>(state.Sessions, StringComparer.Ordinal)
        {
            [sessionId] = new(projectId, null)
        };
        var updated = state with { Sessions = sessions };
        store.SetPreference(OrganizationKey, JsonSerializer.Serialize(updated));
    }

    /// <summary>按已保存项目顺序排列（未排过的新项目置顶，行为与桌面端 ProjectOrder.Apply 一致，但不写盘）。</summary>
    public static IReadOnlyList<ProjectRecord> OrderProjects(DesktopMetadataStore store, IReadOnlyList<ProjectRecord> projects)
    {
        if (projects.Count == 0) return [];
        var known = LoadProjectOrder(store);
        var byId = projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var ordered = known.Where(byId.ContainsKey).ToList();
        var placed = ordered.ToHashSet(StringComparer.Ordinal);
        var additions = projects.Where(p => !placed.Contains(p.Id)).Select(p => p.Id);
        return additions.Concat(ordered).Select(id => byId[id]).ToArray();
    }

    /// <summary>将项目提到项目列表顶部（自动新建项目后在 App 中立即可见，且不被未登记旧项目顶掉）。</summary>
    public static void PromoteProjectOrder(DesktopMetadataStore store, string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var list = LoadProjectOrder(store)
            .Where(id => !string.Equals(id, projectId, StringComparison.Ordinal))
            .ToList();
        var known = list.ToHashSet(StringComparer.Ordinal);
        known.Add(projectId);
        foreach (var existing in store.ListProjects())
        {
            if (known.Add(existing.Id))
                list.Add(existing.Id);
        }
        list.Insert(0, projectId);
        store.SetPreference(ProjectOrderKey, JsonSerializer.Serialize(list));
    }

    private static List<string> LoadProjectOrder(DesktopMetadataStore store)
    {
        var json = store.GetPreference(ProjectOrderKey);
        if (json is null) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
