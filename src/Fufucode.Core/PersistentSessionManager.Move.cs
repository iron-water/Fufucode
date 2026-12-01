using System.Text.Json;
using System.Text.Json.Nodes;
using Fufucode.Core.Backend;

namespace Fufucode.Core;

/// <summary>
/// 会话移动到目标项目的结果。支持带完整历史、图片资产的既有 FUMO 会话跨项目迁移，
/// 目标目录尚未建项时自动建立项目，并同步桌面端「分区 → 项目 → 会话」三级制归属。
/// </summary>
public sealed record SessionMoveResult(
    PersistentSession Session,
    ProjectRecord SourceProject,
    ProjectRecord TargetProject,
    bool CreatedProject,
    string TargetProjectName,
    string? TargetSectionName,
    bool MovedFile,
    int RelocatedAssets);

public sealed partial class PersistentSessionManager
{
    /// <summary>
    /// 将既有或新建的 FUMO 会话移动到指定项目（按 <paramref name="targetProjectId"/> 或目录 <paramref name="targetPath"/>）。
    /// 当目标目录尚未登记为项目时自动建立项目，并同步更新 <c>desktop.db</c>、<c>.assets</c> 图片引用、
    /// <c>project.json</c> 收养标记、项目排序与三级制展示分组；任意一步失败均完整回滚。
    /// </summary>
    public async Task<SessionMoveResult> MoveSessionAsync(
        PersistentSession session,
        string? targetProjectId = null,
        string? targetPath = null,
        bool createDirectoryIfMissing = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        if (session.Session.Backend != BackendId.NativeCSharp)
            throw new NotSupportedException("当前仅 FUMO 会话支持移动到其他项目或文件夹。");
        if (session.Coordinator.Snapshot.Activity != ActivityState.Idle)
            throw new InvalidOperationException("会话仍在运行；请等待结束或先停止后再移动。");
        if (string.IsNullOrWhiteSpace(targetProjectId) && string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("请指定目标项目或目标目录路径。");

        var sourceProject = session.Project;
        var sessionId = session.Session.Id;
        var target = ResolveMoveTarget(sourceProject.Path, targetProjectId, targetPath, createDirectoryIfMissing, out var createdProject);

        if (string.Equals(target.Id, sourceProject.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("当前会话已经在该项目中。");

        var extensions = ValidateUserExtensions();
        var trust = RequireTrustDecision(target, extensions);

        var sourceFumoDir = Path.Combine(_layout.ProjectSessionsDirectory(sourceProject.Id), "fumo");
        var targetFumoDir = Path.Combine(_layout.ProjectSessionsDirectory(target.Id), "fumo");
        var sourceFile = NativeSessionFactory.SessionFilePath(_layout, sourceProject.Id, sessionId);
        var targetFile = NativeSessionFactory.SessionFilePath(_layout, target.Id, sessionId);
        var sourceAssetsDir = sourceFile + ".assets";
        var targetAssetsDir = targetFile + ".assets";

        if (_metadata.IsSessionFileRegisteredToAnother(targetFile, sessionId))
            throw new IOException("目标项目中已存在同 ID 的另一条会话记录，已拒绝移动以避免覆盖。");
        if (File.Exists(targetFile))
            throw new IOException($"目标项目已存在同名会话文件：{targetFile}");
        if (Directory.Exists(targetAssetsDir))
            throw new IOException($"目标项目已存在同名会话资产目录：{targetAssetsDir}");

        SessionTurnLock? moveLock = null;
        if (Directory.Exists(sourceFumoDir))
        {
            if (!SessionTurnLock.TryAcquire(sourceFumoDir, sessionId, NativeClientName, out moveLock, out var holder))
                throw new InvalidOperationException($"该会话正由其他端运行中（{holder ?? "其他客户端"}），请等待其结束后再移动。");
        }

        var originalSessionRow = _metadata.GetSession(sessionId);
        var previousOrgJson = _metadata.GetPreference(SessionOrganizationBridge.OrganizationKey);
        var previousArchive = ProjectArchive.IsArchived(_metadata, target.Id);
        byte[]? originalJsonBytes = null;
        var movedAssets = false;
        var movedFile = false;
        var updatedDb = false;
        var relocatedAssets = 0;

        try
        {
            Directory.CreateDirectory(targetFumoDir);
            SessionAdoption.WriteMarker(_layout, target.Id, target.Path);

            if (Directory.Exists(sourceAssetsDir))
            {
                MoveDirectorySafe(sourceAssetsDir, targetAssetsDir);
                movedAssets = true;
            }

            if (File.Exists(sourceFile))
            {
                originalJsonBytes = File.ReadAllBytes(sourceFile);
                File.Move(sourceFile, targetFile, overwrite: false);
                movedFile = true;
                relocatedAssets = RewriteMovedSessionAssetPaths(targetFile, sourceAssetsDir, targetAssetsDir);
            }

            _metadata.MoveSession(sessionId, target.Id, movedFile ? targetFile : null);
            updatedDb = true;

            if (previousArchive)
                ProjectArchive.SetArchived(_metadata, target.Id, archived: false);
            if (createdProject)
                SessionOrganizationBridge.PromoteProjectOrder(_metadata, target.Id);
            SessionOrganizationBridge.PlaceSessionInProject(_metadata, sessionId, target.Id);

            // 释放旧目录回合锁，随后按新项目工作区重新打开同一会话 ID。
            moveLock?.Dispose();
            moveLock = null;

            var refreshed = _metadata.GetSession(sessionId);
            var opened = await OpenAsync(target, refreshed, trust, extensions, createNew: false, cancellationToken)
                .ConfigureAwait(false);
            session.MarkRelocated();

            // 参考 OMP announceSessionMove：对已有历史的会话注入工作区变更上下文提示，让模型立即感知新目录。
            if (opened.Chat is NativeCSharpChatSession reopenedNative && reopenedNative.GetHistoryMessages().Count > 0)
            {
                reopenedNative.AddUserContextNote(
                    $"<workspace_moved from=\"{sourceProject.Path}\" to=\"{target.Path}\">\n" +
                    $"当前会话的工作目录已从 {sourceProject.Path} 移动到 {target.Path}。后续所有文件读写与命令执行均以新目录为准。\n" +
                    "</workspace_moved>");
            }

            var display = SessionOrganizationBridge.DescribeProject(_metadata, target);
            return new SessionMoveResult(
                opened,
                sourceProject,
                target,
                createdProject,
                display.Name,
                display.SectionName,
                movedFile,
                relocatedAssets);
        }
        catch
        {
            try
            {
                if (updatedDb)
                    _metadata.MoveSession(sessionId, sourceProject.Id, originalSessionRow.FilePath);
            }
            catch { }

            try
            {
                if (previousOrgJson is not null)
                    _metadata.SetPreference(SessionOrganizationBridge.OrganizationKey, previousOrgJson);
                else if (updatedDb)
                    SessionOrganizationBridge.PlaceSessionInProject(_metadata, sessionId, sourceProject.Id);
            }
            catch { }

            try
            {
                if (previousArchive)
                    ProjectArchive.SetArchived(_metadata, target.Id, archived: true);
            }
            catch { }

            try
            {
                if (movedFile && File.Exists(targetFile) && !File.Exists(sourceFile))
                {
                    if (originalJsonBytes is not null)
                        File.WriteAllBytes(sourceFile, originalJsonBytes);
                    else
                        File.Move(targetFile, sourceFile, overwrite: false);
                    if (File.Exists(targetFile)) File.Delete(targetFile);
                }
            }
            catch { }

            try
            {
                if (movedAssets && Directory.Exists(targetAssetsDir) && !Directory.Exists(sourceAssetsDir))
                    MoveDirectorySafe(targetAssetsDir, sourceAssetsDir);
            }
            catch { }

            throw;
        }
        finally
        {
            moveLock?.Dispose();
        }
    }

    /// <summary>解析用户输入的移动路径（支持引号、~ 与相对路径）。</summary>
    public static string ResolveMoveDirectoryPath(string rawInput, string baseDirectory)
    {
        var trimmed = rawInput.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            trimmed = trimmed[1..^1].Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("目标目录路径不能为空。");

        string expanded;
        if (trimmed == "~")
        {
            expanded = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        else if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            expanded = Path.Combine(home, trimmed[2..]);
        }
        else if (Path.IsPathRooted(trimmed))
        {
            expanded = Path.GetFullPath(trimmed);
        }
        else
        {
            expanded = Path.GetFullPath(trimmed, baseDirectory);
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
    }

    private ProjectRecord ResolveMoveTarget(string currentProjectPath, string? targetProjectId, string? targetPath,
        bool createDirectoryIfMissing, out bool createdProject)
    {
        if (!string.IsNullOrWhiteSpace(targetProjectId))
        {
            var project = _metadata.GetProject(targetProjectId.Trim());
            if (!Directory.Exists(project.Path))
                throw new DirectoryNotFoundException($"目标项目目录已不存在：{project.Path}");
            if (SessionOrganizationBridge.IsScratchWorkspace(_layout, project.Path))
                throw new InvalidOperationException("不能将正式项目会话移入临时无项目工作区。");
            createdProject = false;
            return project;
        }

        var resolved = ResolveMoveDirectoryPath(targetPath!, currentProjectPath);
        if (File.Exists(resolved))
            throw new IOException($"目标路径是文件而非目录：{resolved}");
        if (!Directory.Exists(resolved))
        {
            if (!createDirectoryIfMissing)
                throw new DirectoryNotFoundException($"目标目录不存在：{resolved}");
            var parent = Path.GetDirectoryName(resolved);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                throw new DirectoryNotFoundException($"父目录不存在，无法创建目录：{resolved}");
            Directory.CreateDirectory(resolved);
        }

        if (SessionOrganizationBridge.IsScratchWorkspace(_layout, resolved))
            throw new InvalidOperationException("不能将正式项目会话移入临时无项目工作区。");

        var existing = _metadata.TryGetProject(resolved);
        if (existing is null)
        {
            // 兼容桌面端通过「编辑项目」修改过目录映射的已有项目。
            var org = SessionOrganizationBridge.Load(_metadata);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var (projId, opts) in org.Projects)
            {
                var optFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(opts.Folder));
                if (string.Equals(optFolder, resolved, cmp))
                {
                    try
                    {
                        var candidate = _metadata.GetProject(projId);
                        if (Directory.Exists(candidate.Path))
                        {
                            existing = candidate;
                            break;
                        }
                    }
                    catch (KeyNotFoundException) { }
                }
            }
        }

        if (existing is not null)
        {
            createdProject = false;
            return existing;
        }

        createdProject = true;
        return _metadata.GetOrCreateProject(resolved);
    }

    private static void MoveDirectorySafe(string sourceDir, string destinationDir)
    {
        try
        {
            Directory.Move(sourceDir, destinationDir);
        }
        catch (IOException)
        {
            Directory.CreateDirectory(destinationDir);
            foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, dir)));
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(destinationDir, Path.GetRelativePath(sourceDir, file)), overwrite: false);
            Directory.Delete(sourceDir, recursive: true);
        }
    }

    private static int RewriteMovedSessionAssetPaths(string targetJsonFile, string oldAssetsDir, string newAssetsDir)
    {
        var raw = File.ReadAllText(targetJsonFile);
        if (string.IsNullOrWhiteSpace(raw)) return 0;

        JsonNode? root;
        try { root = JsonNode.Parse(raw); }
        catch (JsonException) { return 0; }
        if (root is not JsonObject obj) return 0;

        var messages = (obj["messages"] ?? obj["Messages"]) as JsonArray;
        if (messages is null) return 0;

        var oldRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldAssetsDir));
        var oldPrefix = oldRoot + Path.DirectorySeparatorChar;
        var newRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newAssetsDir));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var rewritten = 0;
        foreach (var msgNode in messages)
        {
            if (msgNode is not JsonObject msgObj) continue;
            var images = (msgObj["Images"] ?? msgObj["images"]) as JsonArray;
            if (images is null) continue;
            foreach (var imgNode in images)
            {
                if (imgNode is not JsonObject imgObj) continue;
                var propName = imgObj.ContainsKey("FilePath") ? "FilePath"
                    : imgObj.ContainsKey("filePath") ? "filePath"
                    : null;
                if (propName is null) continue;
                var existingPath = imgObj[propName]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(existingPath)) continue;
                string normalized;
                try { normalized = Path.GetFullPath(existingPath); }
                catch { continue; }
                if (!normalized.StartsWith(oldPrefix, cmp)) continue;
                var relative = normalized[oldPrefix.Length..];
                imgObj[propName] = Path.Combine(newRoot, relative);
                rewritten++;
            }
        }

        if (rewritten > 0)
        {
            AtomicJsonFile.Write(targetJsonFile, writer => root.WriteTo(writer));
        }
        return rewritten;
    }
}
