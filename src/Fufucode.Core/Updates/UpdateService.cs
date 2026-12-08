using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.Core.Updates;

/// <summary>GitHub Release 中可直接下载校验的单个包资产（归档或安装器）。</summary>
public sealed record ReleasePackageAsset(
    string Name,
    string DownloadUrl,
    string Sha256,
    long SizeBytes,
    bool IsArchive,
    bool IsInstaller);

/// <summary>跨平台发布包检查结果：同时提供便携归档（用于热切换/CLI 原地更新）与可选安装器。</summary>
public sealed record ReleasePackageCheckResult(
    UpdateCheckStatus Status,
    string? TargetVersion,
    DateTimeOffset PublishedAt,
    string ReleaseNotes,
    ReleasePackageAsset? Archive,
    ReleasePackageAsset? Installer,
    string Message,
    string? LatestReleaseVersion = null);

/// <summary>
/// 发布通道更新：只服务 GitHub Release，不涉及本地构建。
///
/// 与 <see cref="BuildDeploymentService"/> 的分工：
/// - 更新判断"有没有值得升级的新版本"，比较版本号，可联网；
/// - 部署判断"运行的是不是这个构建"，比较构建身份，纯本地。
///
/// 仅当构建标记为发布渠道（channel=github）且写入了仓库坐标时启用；
/// 本地开发构建不会走这里。
/// </summary>
public sealed class UpdateService : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public UpdateService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsHttp = httpClient is null;
    }

    /// <summary>当前构建是否属于发布渠道（只有发布构建才检查更新）。</summary>
    public static bool IsReleaseBuild(BuildInfo? build) =>
        build is { IsReleaseChannel: true } &&
        !string.IsNullOrWhiteSpace(build.GitHubRepository);

    /// <summary>
    /// 读取 GitHub Release。资产匹配：feed.json 优先，否则匹配 *setup*.exe 并使用
    /// GitHub API 的 digest 作为 SHA-256；没有 digest 时如实留空，由下载步骤报告校验不可用。
    /// </summary>
    /// <param name="includePreReleases">
    /// true 时在全部 Release 中按版本号取最高者（含预发布），服务于实验性测试渠道；
    /// false（默认）等价于旧的 <c>/releases/latest</c>，只看正式版本。
    /// 两个渠道同仓发布时，测试构建必须能读到测试版本，而不能被"最新正式版"盖住。
    /// </param>
    public async Task<UpdateCheckResult> CheckAsync(string currentVersion, string repository,
        bool includePreReleases = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);

        try
        {
            var release = await ResolveReleaseAsync(repository, includePreReleases, cancellationToken)
                .ConfigureAwait(false);
            if (release.Error is { Length: > 0 } failure)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, null, failure);
            var version = release.Version!;
            var assets = release.Assets!;

            if (UpdateVersion.Compare(version, currentVersion) <= 0)
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null,
                    $"GitHub 最新 Release 为 v{version}，当前已是最新版本。");

            var feedAsset = assets.FirstOrDefault(a =>
                string.Equals(GetString(a, "name"), "feed.json", StringComparison.OrdinalIgnoreCase));
            if (feedAsset.ValueKind == JsonValueKind.Object &&
                GetString(feedAsset, "browser_download_url") is { Length: > 0 } feedUrl)
            {
                try
                {
                    var json = await _http.GetStringAsync(feedUrl, cancellationToken).ConfigureAwait(false);
                    var manifest = JsonSerializer.Deserialize<AppUpdateManifest>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    // feed.json 由打包脚本生成，packageUrl 是相对资产名（同一目录发布）：
                    // 下载端只认绝对地址，按 feed 自身地址补全，否则会当成不存在的本地文件。
                    if (manifest is not null &&
                        !Uri.TryCreate(manifest.PackageUrl, UriKind.Absolute, out _))
                    {
                        manifest = manifest with
                        {
                            PackageUrl = new Uri(new Uri(feedUrl, UriKind.Absolute), manifest.PackageUrl).ToString(),
                        };
                    }
                    // 发布页正文才是这次更新的真实变更说明；feed.json 里的说明是打包脚本的固定文案。
                    if (manifest is not null && !string.IsNullOrWhiteSpace(release.Notes))
                        manifest = manifest with { ReleaseNotes = release.Notes };
                    if (manifest is not null && UpdateVersion.Compare(manifest.Version, currentVersion) > 0)
                    {
                        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, manifest,
                            $"GitHub 发现新版本 v{manifest.Version}（{repository}）。");
                    }
                }
                catch (Exception)
                {
                    // feed.json 不可用时退回资产 digest 路径。
                }
            }

            var setupAsset = assets.FirstOrDefault(a =>
            {
                var name = GetString(a, "name") ?? string.Empty;
                return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                       name.Contains("setup", StringComparison.OrdinalIgnoreCase);
            });
            if (setupAsset.ValueKind != JsonValueKind.Object)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, null,
                    $"GitHub Release v{version} 未包含 setup.exe 资产。");

            var packageUrl = GetString(setupAsset, "browser_download_url");
            var digest = GetString(setupAsset, "digest");
            var size = setupAsset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
            if (packageUrl is null)
                return new UpdateCheckResult(UpdateCheckStatus.Failed, null, "GitHub Release 资产缺少下载地址。");

            var sha256 = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? digest["sha256:".Length..]
                : string.Empty;

            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable,
                new AppUpdateManifest(version, release.PublishedAt, release.Notes!, packageUrl, sha256, size,
                    MinCompatibleVersion: "1.0.0", SignaturePolicy: "Unsigned"),
                $"GitHub 发现新版本 v{version}（{repository}）。");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, null,
                $"GitHub 更新检查失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 检查指定平台可原地应用的发布归档（Windows 为 FufucodeNative.zip，Linux 为 *-linux-x64.tar.gz）
    /// 与可选安装器。Linux 上小版本可能不含 Linux 资产，此时会自动扫描最近带 Linux 资产的正式 Release。
    /// </summary>
    public async Task<ReleasePackageCheckResult> CheckPackageAsync(
        string currentVersion,
        string repository,
        bool includePreReleases = false,
        string? runtimeIdentifier = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);

        var rid = string.IsNullOrWhiteSpace(runtimeIdentifier)
            ? DefaultRuntimeIdentifier()
            : runtimeIdentifier.Trim().ToLowerInvariant();
        var isWindows = rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase);

        try
        {
            ReleaseCandidate? chosen;
            string? latestOverall = null;

            if (!includePreReleases && isWindows)
            {
                var latest = await ResolveReleaseAsync(repository, includePreReleases: false, cancellationToken)
                    .ConfigureAwait(false);
                if (latest.Error is { Length: > 0 } failure)
                    return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, null, default, string.Empty,
                        null, null, failure);
                chosen = latest;
                latestOverall = latest.Version;
            }
            else
            {
                var (candidates, error) = await ListReleasesAsync(repository, includePreReleases, cancellationToken)
                    .ConfigureAwait(false);
                if (error is { Length: > 0 })
                    return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, null, default, string.Empty,
                        null, null, error);

                var ordered = candidates
                    .OrderByDescending(c => c.Version!, Comparer<string>.Create(UpdateVersion.Compare))
                    .ToList();
                if (ordered.Count == 0)
                    return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, null, default, string.Empty,
                        null, null, $"GitHub 仓库 {repository} 没有可用的 Release。");

                latestOverall = ordered[0].Version;
                chosen = ordered.FirstOrDefault(c => FindArchiveAsset(c.Assets!, rid).ValueKind == JsonValueKind.Object);
                if (chosen is null)
                {
                    return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, null, ordered[0].PublishedAt,
                        ordered[0].Notes ?? string.Empty, null, null,
                        $"GitHub Release（最新 v{latestOverall}）未提供适用于 {rid} 的更新归档。",
                        latestOverall);
                }
            }

            var targetVersion = chosen.Version!;
            var assets = chosen.Assets!;
            var sums = await TryLoadSha256SumsAsync(assets, cancellationToken).ConfigureAwait(false);
            var archive = BuildAsset(FindArchiveAsset(assets, rid), sums, isArchive: true, isInstaller: false);
            var installer = isWindows
                ? await ResolveWindowsInstallerAssetAsync(assets, sums, cancellationToken).ConfigureAwait(false)
                : null;

            if (!force && UpdateVersion.Compare(targetVersion, currentVersion) <= 0)
            {
                var upToDateNote = !string.IsNullOrWhiteSpace(latestOverall) &&
                                   UpdateVersion.Compare(latestOverall, targetVersion) > 0
                    ? $"GitHub 最新正式版为 v{latestOverall}（不含 {rid} 资产），当前平台最新可用版本为 v{targetVersion}，已是最新。"
                    : $"GitHub 最新 Release 为 v{targetVersion}，当前已是最新版本。";
                return new ReleasePackageCheckResult(UpdateCheckStatus.UpToDate, targetVersion, chosen.PublishedAt,
                    chosen.Notes ?? string.Empty, archive, installer, upToDateNote, latestOverall);
            }

            if (archive is null && installer is null)
            {
                return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, targetVersion, chosen.PublishedAt,
                    chosen.Notes ?? string.Empty, null, null,
                    $"GitHub Release v{targetVersion} 未包含适用于 {rid} 的更新资产。",
                    latestOverall);
            }

            return new ReleasePackageCheckResult(UpdateCheckStatus.UpdateAvailable, targetVersion, chosen.PublishedAt,
                chosen.Notes ?? string.Empty, archive, installer,
                $"发现新版本 v{targetVersion}（{repository}，{rid}）。",
                latestOverall);
        }
        catch (Exception ex)
        {
            return new ReleasePackageCheckResult(UpdateCheckStatus.Failed, null, default, string.Empty,
                null, null, $"GitHub 更新检查失败：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>解析当前进程的默认打包 RID（win-x64 / linux-x64 等）。</summary>
    public static string DefaultRuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }

    /// <summary>解析 SHA256SUMS.txt 文本为 文件名 -> 小写 64 位 SHA-256 映射。</summary>
    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content)) return map;
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#')) continue;
            var space = line.IndexOfAny([' ', '\t']);
            if (space != 64) continue;
            var hex = line[..64];
            if (!hex.All(Uri.IsHexDigit)) continue;
            var name = line[(space + 1)..].Trim().TrimStart('*');
            if (name.Length > 0) map[name] = hex.ToLowerInvariant();
        }
        return map;
    }

    private async Task<(List<ReleaseCandidate> Releases, string? Error)> ListReleasesAsync(
        string repository,
        bool includePreReleases,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{repository}/releases?per_page=30";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Fufucode", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return ([], $"GitHub Release 查询失败：HTTP {(int)response.StatusCode}（仓库 {repository}）。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return ([], "GitHub Release 列表格式无效。");

        var list = new List<ReleaseCandidate>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var isPre = item.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            if (includePreReleases != isPre) continue;
            var candidate = ReadRelease(item, repository);
            if (candidate.Error is null) list.Add(candidate);
        }
        return (list, null);
    }

    private async Task<Dictionary<string, string>> TryLoadSha256SumsAsync(
        JsonElement[] assets,
        CancellationToken cancellationToken)
    {
        var sumsAsset = assets.FirstOrDefault(a =>
            string.Equals(GetString(a, "name"), "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset.ValueKind != JsonValueKind.Object) return new(StringComparer.OrdinalIgnoreCase);
        var url = GetString(sumsAsset, "browser_download_url");
        if (string.IsNullOrWhiteSpace(url)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var text = await _http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            return ParseSha256Sums(text);
        }
        catch (Exception)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static JsonElement FindArchiveAsset(JsonElement[] assets, string rid)
    {
        if (rid.StartsWith("win-", StringComparison.OrdinalIgnoreCase))
        {
            var exact = assets.FirstOrDefault(a =>
                string.Equals(GetString(a, "name"), "FufucodeNative.zip", StringComparison.OrdinalIgnoreCase));
            if (exact.ValueKind == JsonValueKind.Object) return exact;

            return assets.FirstOrDefault(a =>
            {
                var name = GetString(a, "name") ?? string.Empty;
                return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                       name.Contains("native", StringComparison.OrdinalIgnoreCase) &&
                       !name.Contains("symbol", StringComparison.OrdinalIgnoreCase) &&
                       !name.Contains("plugin", StringComparison.OrdinalIgnoreCase) &&
                       !name.Contains("slim", StringComparison.OrdinalIgnoreCase);
            });
        }

        var direct = assets.FirstOrDefault(a =>
        {
            var name = GetString(a, "name") ?? string.Empty;
            return name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) &&
                   name.Contains(rid, StringComparison.OrdinalIgnoreCase) &&
                   !name.Contains("-slim", StringComparison.OrdinalIgnoreCase);
        });
        if (direct.ValueKind == JsonValueKind.Object) return direct;

        // 兜底：同 OS 的 x64 归档（例如 linux-x64）。
        var osPrefix = rid.Split('-')[0];
        return assets.FirstOrDefault(a =>
        {
            var name = GetString(a, "name") ?? string.Empty;
            return name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) &&
                   name.Contains($"{osPrefix}-x64", StringComparison.OrdinalIgnoreCase) &&
                   !name.Contains("-slim", StringComparison.OrdinalIgnoreCase);
        });
    }

    private async Task<ReleasePackageAsset?> ResolveWindowsInstallerAssetAsync(
        JsonElement[] assets,
        Dictionary<string, string> sums,
        CancellationToken cancellationToken)
    {
        var setupAsset = assets.FirstOrDefault(a =>
        {
            var name = GetString(a, "name") ?? string.Empty;
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                   name.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
                   !name.Contains("slim", StringComparison.OrdinalIgnoreCase);
        });
        var built = BuildAsset(setupAsset, sums, isArchive: false, isInstaller: true);
        if (built is not null && !string.IsNullOrWhiteSpace(built.Sha256)) return built;

        var feedAsset = assets.FirstOrDefault(a =>
            string.Equals(GetString(a, "name"), "feed.json", StringComparison.OrdinalIgnoreCase));
        if (feedAsset.ValueKind == JsonValueKind.Object &&
            GetString(feedAsset, "browser_download_url") is { Length: > 0 } feedUrl)
        {
            try
            {
                var json = await _http.GetStringAsync(feedUrl, cancellationToken).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<AppUpdateManifest>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.PackageUrl))
                {
                    var downloadUrl = Uri.TryCreate(manifest.PackageUrl, UriKind.Absolute, out _)
                        ? manifest.PackageUrl
                        : new Uri(new Uri(feedUrl, UriKind.Absolute), manifest.PackageUrl).ToString();
                    var name = Path.GetFileName(new Uri(downloadUrl).LocalPath);
                    return new ReleasePackageAsset(
                        string.IsNullOrWhiteSpace(name) ? "Fufucode-Native-Setup.exe" : name,
                        downloadUrl,
                        manifest.Sha256 ?? string.Empty,
                        manifest.PackageSizeBytes,
                        IsArchive: false,
                        IsInstaller: true);
                }
            }
            catch (Exception)
            {
                // 忽略 feed 读取失败，退回已有 setup 资产。
            }
        }
        return built;
    }

    private static ReleasePackageAsset? BuildAsset(
        JsonElement asset,
        Dictionary<string, string> sums,
        bool isArchive,
        bool isInstaller)
    {
        if (asset.ValueKind != JsonValueKind.Object) return null;
        var name = GetString(asset, "name");
        var url = GetString(asset, "browser_download_url");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) return null;

        var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
        var digest = GetString(asset, "digest");
        var sha256 = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? digest["sha256:".Length..].Trim().ToLowerInvariant()
            : string.Empty;
        if (string.IsNullOrWhiteSpace(sha256) && sums.TryGetValue(name, out var fromSums))
            sha256 = fromSums;

        return new ReleasePackageAsset(name, url, sha256, size, isArchive, isInstaller);
    }

    /// <summary>解析出的 Release 候选；仅当 <see cref="Error"/> 为空时其余字段可用。</summary>
    private sealed record ReleaseCandidate(
        string? Version,
        JsonElement[]? Assets,
        string? Notes,
        DateTimeOffset PublishedAt,
        string? Error);

    /// <summary>
    /// 正式渠道读 <c>/releases/latest</c>（GitHub 按语义只返回非预发布版本）；
    /// 测试渠道读 <c>/releases</c> 列表，只在标了 prerelease 的条目里取版本号最高者：
    /// <c>-test.N</c> 预发布由 <c>/latest</c> 永远看不到，但也不能因此把正式版当更新装进测试安装。
    /// </summary>
    private async Task<ReleaseCandidate> ResolveReleaseAsync(string repository, bool includePreReleases,
        CancellationToken cancellationToken)
    {
        var url = includePreReleases
            ? $"https://api.github.com/repos/{repository}/releases?per_page=30"
            : $"https://api.github.com/repos/{repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Fufucode", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return new ReleaseCandidate(null, null, null, default,
                $"GitHub Release 查询失败：HTTP {(int)response.StatusCode}（仓库 {repository}）。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var root = document.RootElement;

        if (!includePreReleases) return ReadRelease(root, repository);

        if (root.ValueKind != JsonValueKind.Array)
            return new ReleaseCandidate(null, null, null, default, "GitHub Release 列表格式无效。");

        ReleaseCandidate? best = null;
        foreach (var item in root.EnumerateArray())
        {
            // 测试渠道只看测试版本的 Release：正式版的安装身份、协议名与数据根都不同，
            // 把正式版当成"更新"装进来会破坏当前安装。
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("prerelease", out var preRelease) &&
                preRelease.ValueKind == JsonValueKind.False) continue;
            var candidate = ReadRelease(item, repository);
            if (candidate.Error is not null) continue;
            if (best is null || UpdateVersion.Compare(candidate.Version!, best.Version!) > 0) best = candidate;
        }
        return best ?? new ReleaseCandidate(null, null, null, default,
            $"GitHub 仓库 {repository} 没有可用的 Release。");
    }

    private static ReleaseCandidate ReadRelease(JsonElement root, string repository)
    {
        if (!root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
            return new ReleaseCandidate(null, null, null, default, "GitHub Release 缺少 tag_name。");

        var version = NormalizeTag(tag.GetString());
        if (version is null)
            return new ReleaseCandidate(null, null, null, default,
                $"无法从 Release tag '{tag.GetString()}' 解析版本号。");
        if (!UpdateVersion.IsValid(version))
            return new ReleaseCandidate(null, null, null, default,
                $"GitHub Release tag '{tag.GetString()}' 不是合法版本号。");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return new ReleaseCandidate(null, null, null, default, "GitHub Release 不含资产列表。");

        var notes = GetString(root, "body") ?? $"GitHub Release {tag.GetString()}（{repository}）";
        var published = root.TryGetProperty("published_at", out var p) &&
                        DateTimeOffset.TryParse(p.GetString(), out var publishedAt)
            ? publishedAt
            : DateTimeOffset.UtcNow;
        // 必须 Clone：JsonElement 借用所属 JsonDocument 的内存，调用方在 ResolveReleaseAsync
        // 返回时就把它 using 掉了，不克隆的话后续读资产会抛 ObjectDisposedException
        // ——只在新版本分支用到资产，所以「已是最新」看起来一切正常，一有更新就失败。
        return new ReleaseCandidate(version, assets.EnumerateArray().Select(a => a.Clone()).ToArray(),
            notes, published, null);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Release tag → 版本号：剥掉可选的 <c>v</c> 前缀；非数字开头的一律拒绝。</summary>
    private static string? NormalizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var value = tag.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
        return value.Length > 0 && char.IsAsciiDigit(value[0]) ? value : null;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
