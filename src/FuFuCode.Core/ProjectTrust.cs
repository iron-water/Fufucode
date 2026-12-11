using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

public enum ProjectTrustDecision { Trust, DoNotTrust }

/// <summary>Application-owned trust decision for Pi's protected project resources.</summary>
public sealed record ProjectTrustStatus(string ProjectPath, ProjectTrustDecision? Decision,
    IReadOnlyList<string> ProtectedResources)
{
    public bool RequiresDecision => Decision is null && ProtectedResources.Count > 0;
}

/// <summary>
/// 项目信任的单一读写口径：<c>desktop.db</c> 里 <c>project-trust:&lt;projectId&gt;</c> 的偏好，加上受保护资源探测。
/// 宿主、App、CLI 与 FUI 都直接读写同一份，且每次判定都重新读库——别处写入的决定立刻生效，
/// 不需要某个进程先重启或换版本。
/// </summary>
public static class ProjectTrustState
{
    /// <summary>元数据偏好键：一个项目一条决定（<c>trust</c> / <c>deny</c>）。</summary>
    public static string PreferenceKey(string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return "project-trust:" + projectId;
    }

    /// <summary>按托管视图身份归一项目记录，避免同一项目因路径别名被记成两份。</summary>
    public static ProjectRecord Resolve(DesktopMetadataStore metadata, string dataRoot, string projectPath)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var identity = new WorkspaceService(dataRoot).Lookup(projectPath)?.Identity.ProjectPath ?? projectPath;
        return metadata.GetOrCreateProject(identity);
    }

    /// <summary>当前信任状态：已存决定（可能为空）与本次触发信任门槛的资源。</summary>
    public static ProjectTrustStatus Inspect(DesktopMetadataStore metadata, string dataRoot, string projectPath)
    {
        var project = Resolve(metadata, dataRoot, projectPath);
        var decision = metadata.GetPreference(PreferenceKey(project.Id)) switch
        {
            "trust" => ProjectTrustDecision.Trust,
            "deny" => ProjectTrustDecision.DoNotTrust,
            null => (ProjectTrustDecision?)null,
            _ => throw new InvalidOperationException($"Invalid project trust decision for {project.Path}.")
        };
        return new ProjectTrustStatus(project.Path, decision, ProjectTrustResources.Find(project.Path).ToArray());
    }

    /// <summary>保存人类的显式决定；下一次打开会话时生效。</summary>
    public static ProjectTrustStatus Decide(DesktopMetadataStore metadata, string dataRoot, string projectPath,
        ProjectTrustDecision decision)
    {
        if (!Enum.IsDefined(decision)) throw new ArgumentOutOfRangeException(nameof(decision));
        var project = Resolve(metadata, dataRoot, projectPath);
        metadata.SetPreference(PreferenceKey(project.Id), decision == ProjectTrustDecision.Trust ? "trust" : "deny");
        return Inspect(metadata, dataRoot, project.Path);
    }
}

public sealed class ProjectTrustDecisionRequiredException : InvalidOperationException
{
    public ProjectTrustDecisionRequiredException(ProjectTrustStatus status)
        : base($"Project trust must be decided before opening {status.ProjectPath}.") => Status = status;

    public ProjectTrustStatus Status { get; }
}

/// <summary>A denied project cannot explicitly load executable extension code from inside itself.</summary>
public sealed class ProjectExtensionNotTrustedException : InvalidOperationException
{
    public ProjectExtensionNotTrustedException(ProjectTrustStatus status, string extensionPath)
        : base($"Project-local extension requires a trusted project: {extensionPath}.")
    {
        Status = status;
        ExtensionPath = extensionPath;
    }

    public ProjectTrustStatus Status { get; }
    public string ExtensionPath { get; }
}

internal static class ProjectTrustResources
{
    private static readonly string[] PiEntries =
        ["settings.json", "extensions", "skills", "prompts", "themes", "SYSTEM.md", "APPEND_SYSTEM.md"];

    public static IReadOnlyList<string> Find(string projectPath)
    {
        var result = new List<string>();
        var fumoDirectory = Path.Combine(projectPath, ".fumo");
        foreach (var name in new[] { "workspace.json", "mcp.json", "tools", "skills" })
        {
            var candidate = Path.Combine(fumoDirectory, name);
            if (Exists(candidate)) result.Add(candidate);
        }
        var claudeSkills = Path.Combine(projectPath, ".claude", "skills");
        if (Directory.Exists(claudeSkills)) result.Add(claudeSkills);

        var piDirectory = Path.Combine(projectPath, ".pi");
        foreach (var entry in PiEntries)
        {
            var candidate = Path.Combine(piDirectory, entry);
            if (Exists(candidate)) result.Add(candidate);
        }

        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var userSkills = Path.GetFullPath(Path.Combine(home, ".agents", "skills"));
        for (var directory = projectPath; directory is not null; directory = Directory.GetParent(directory)?.FullName)
        {
            var skills = Path.Combine(directory, ".agents", "skills");
            if (!PathKey(skills).Equals(PathKey(userSkills), StringComparison.Ordinal) && Exists(skills))
                result.Add(skills);
        }
        return result.ToArray();
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static string PathKey(string path) => AppDataLayout.PathKey(Path.GetFullPath(path));
}
