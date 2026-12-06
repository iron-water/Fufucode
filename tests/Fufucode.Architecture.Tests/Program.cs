using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.Architecture.Tests;

/// <summary>
/// 扩展体系的两把量尺（docs/design/extension-cleanup-plan.md 第 3 节）：
/// 拔除测试——宿主源码里不得出现扩展的 id、程序集名与源码路径；
/// 新增测试——每个挂载点用一个宿主不认识的夹具扩展走真实安装与激活路径，贡献必须生效。
/// 现有违规记在基线文件里，只减不增：多了是新违规，少了要求同步收紧基线（--shrink）。
/// </summary>
internal static class Program
{
    private static int _failures;

    private static async Task<int> Main(string[] args)
    {
        var shrink = args.Contains("--shrink");
        var root = FindRepositoryRoot();
        var baselines = Path.Combine(root, "tests", "Fufucode.Architecture.Tests");
        RemovalCheck.Run(root, Path.Combine(baselines, "removal-baseline.tsv"), shrink);
        await AdditionCheck.RunAsync(Path.Combine(baselines, "addition-baseline.tsv"), shrink);
        Console.WriteLine(_failures == 0 ? "PASS" : $"FAIL ({_failures})");
        return _failures == 0 ? 0 : 1;
    }

    internal static void Fail(string message)
    {
        _failures++;
        Console.WriteLine("FAIL " + message);
    }

    internal static void Pass(string message) => Console.WriteLine("ok   " + message);

    private static string FindRepositoryRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Fufucode.sln"))) return dir.FullName;
        }
        throw new InvalidOperationException("找不到仓库根目录（Fufucode.sln）。");
    }

    /// <summary>基线写回：只在没有任何新增违规时调用，保证基线单调收紧。</summary>
    internal static void WriteBaseline(string path, string header, IEnumerable<string> lines)
    {
        var text = new StringBuilder(header).Append('\n');
        foreach (var line in lines) text.Append(line).Append('\n');
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        Console.WriteLine("基线已收紧：" + path);
    }

    internal static IEnumerable<string> ReadBaseline(string path) => File.Exists(path)
        ? File.ReadAllLines(path).Where(line => line.Length > 0 && !line.StartsWith('#'))
        : [];
}

/// <summary>拔除测试：扫描 src/ 下全部宿主源码，按（扩展 id, 文件）计数违规。</summary>
internal static class RemovalCheck
{
    private const string Header = "# 拔除测试基线：<扩展 id>\t<宿主文件>\t<违规次数>。只减不增，收紧用 --shrink。";
    private static readonly string[] SourceExtensions = [".cs", ".axaml", ".xaml", ".csproj", ".props", ".targets"];

    private sealed record Extension(string Id, IReadOnlyList<Regex> Patterns);

    public static void Run(string root, string baselinePath, bool shrink)
    {
        var extensions = LoadExtensions(root);
        var actual = new SortedDictionary<(string Id, string File), int>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories))
        {
            if (!SourceExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj")) continue;
            var text = File.ReadAllText(file);
            foreach (var extension in extensions)
            {
                var count = extension.Patterns.Sum(pattern => pattern.Matches(text).Count);
                if (count > 0) actual[(extension.Id, relative)] = count;
            }
        }

        var baseline = new Dictionary<(string Id, string File), int>();
        foreach (var line in Program.ReadBaseline(baselinePath))
        {
            var parts = line.Split('\t');
            baseline[(parts[0], parts[1])] = int.Parse(parts[2]);
        }

        // 首次建基线：基线文件不存在时 --shrink 直接记录现状。
        var bootstrap = shrink && !File.Exists(baselinePath);
        var increased = false;
        var stale = 0;
        foreach (var ((id, file), count) in actual.Where(_ => !bootstrap))
        {
            var allowed = baseline.GetValueOrDefault((id, file));
            if (count > allowed)
            {
                increased = true;
                Program.Fail($"拔除：{file} 新增引用扩展 {id}（{allowed} → {count}）");
            }
            else if (count < allowed) stale++;
        }
        stale += baseline.Keys.Count(key => !actual.ContainsKey(key));

        if (shrink && !increased)
            Program.WriteBaseline(baselinePath, Header,
                actual.Select(pair => $"{pair.Key.Id}\t{pair.Key.File}\t{pair.Value}"));
        else if (stale > 0)
            Program.Fail($"拔除：{stale} 条基线已过期（违规减少了），运行 --shrink 收紧基线");
        if (!increased)
            Program.Pass($"拔除：无新增违规（现存 {actual.Values.Sum()} 处 / " +
                $"{actual.Keys.Select(k => k.File).Distinct().Count()} 文件 / {actual.Keys.Select(k => k.Id).Distinct().Count()} 个扩展）");
    }

    private static List<Extension> LoadExtensions(string root)
    {
        var result = new List<Extension>();
        foreach (var directory in Directory.EnumerateDirectories(Path.Combine(root, "ext")))
        {
            var slug = Path.GetFileName(directory);
            // 仅本机私有扩展（*.local，被 .gitignore 排除）不纳入跨机共享基线，避免干净克隆与 CI 误报过期。
            if (slug.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) continue;
            string? id = null;
            var manifest = Path.Combine(directory, "manifest.json");
            if (File.Exists(manifest))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                if (document.RootElement.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String)
                    id = value.GetString();
            }
            // 源码路径：宿主工程把扩展源码编进来，或按路径探测扩展载荷。
            var patterns = new List<Regex> { new(@"(?<![\w.-])ext[\\/]" + Regex.Escape(slug) + @"(?![\w-])") };
            if (!string.IsNullOrWhiteSpace(id)) patterns.Add(new Regex("\"" + Regex.Escape(id) + "\""));
            foreach (var project in Directory.EnumerateFiles(directory, "*.csproj", SearchOption.AllDirectories))
            {
                var assembly = Path.GetFileNameWithoutExtension(project);
                var declared = Regex.Match(File.ReadAllText(project), "<AssemblyName>([^<]+)</AssemblyName>");
                if (declared.Success) assembly = declared.Groups[1].Value.Trim();
                patterns.Add(new Regex(@"(?<![\w.])" + Regex.Escape(assembly) + @"(?![\w.])"));
            }
            result.Add(new Extension(id ?? slug, patterns));
        }
        return result;
    }
}

/// <summary>
/// 新增测试：对每个挂载点造一个宿主不认识的夹具扩展，走真实的安装→激活路径，检查贡献是否出现。
/// 基线列出当前已知走不通的挂载点。
/// </summary>
internal static class AdditionCheck
{
    private const string Header = "# 新增测试基线：当前走不通的挂载点（每行一个）。只减不增，收紧用 --shrink。";

    private enum Mount { Tools, PromptSection, SettingsSection, DataPanel }

    public static async Task RunAsync(string baselinePath, bool shrink)
    {
        var bootstrap = shrink && !File.Exists(baselinePath);
        var expected = Program.ReadBaseline(baselinePath).Select(line => line.Split('\t')[0]).ToHashSet();
        var failing = new SortedSet<string>(StringComparer.Ordinal);
        var increased = false;
        foreach (var mount in Enum.GetValues<Mount>())
        {
            var name = mount.ToString();
            var reason = await TryMountAsync(mount);
            if (reason is null)
            {
                Program.Pass($"新增：夹具扩展的 {name} 贡献无需改宿主即生效");
                continue;
            }
            failing.Add(name);
            if (bootstrap || expected.Contains(name)) Console.WriteLine($"base 新增：{name} 仍走不通（基线内）：{reason}");
            else
            {
                increased = true;
                Program.Fail($"新增：{name} 走不通：{reason}");
            }
        }
        var stale = expected.Where(name => !failing.Contains(name)).ToArray();
        if (shrink && !increased) Program.WriteBaseline(baselinePath, Header, failing);
        else if (stale.Length > 0)
            Program.Fail("新增：基线已过期（" + string.Join(", ", stale) + " 已能通过），运行 --shrink 收紧基线");
    }

    private static async Task<string?> TryMountAsync(Mount mount)
    {
        var id = "fixture." + mount.ToString().ToLowerInvariant();
        var root = Path.Combine(Path.GetTempPath(), "fufucode-arch-" + Guid.NewGuid().ToString("N"));
        var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
        var payload = Directory.CreateDirectory(Path.Combine(extRoot, id)).FullName;
        File.WriteAllText(Path.Combine(payload, "manifest.json"),
            JsonSerializer.Serialize(new
            {
                sdk = 2,
                id,
                version = "1.0.0",
                name = "Fixture " + mount,
                category = "tool",
                enabledByDefault = true,
                fumo = "Fixture.dll",
            }));
        File.WriteAllBytes(Path.Combine(payload, "Fixture.dll"), []);
        var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
        await using var runtime = new ExtensionRuntime(new()
        {
            DataRoot = dataRoot,
            Face = null,
            Roots = [extRoot],
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                [id] = () => [new FixtureExtension(mount)],
            },
            WatchState = false,
        });
        try
        {
            await runtime.StartAsync(projectPath: null);
            var status = runtime.Status(id);
            if (status is null) return "未发现夹具扩展";
            if (status.Error is { Length: > 0 } error) return "激活失败：" + error;
            if (!status.IsActive) return $"未激活（phase={status.Phase}）";
            var visible = mount switch
            {
                Mount.Tools => runtime.Tools.Capabilities.Any(c => c.Descriptor.Name == FixtureExtension.ToolName),
                Mount.PromptSection => runtime.ComposePrompt()?.Contains(FixtureExtension.PromptText, StringComparison.Ordinal) == true,
                Mount.SettingsSection => runtime.Settings.For(id).Count > 0,
                Mount.DataPanel => runtime.Panels.For(id).Count > 0,
                _ => false,
            };
            return visible ? null : "已激活但贡献不可见";
        }
        catch (Exception error)
        {
            return error.GetType().Name + "：" + error.Message;
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FixtureExtension(Mount mount) : IExtension
    {
        public const string ToolName = "fixture_tool";
        public const string PromptText = "fixture prompt section";

        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken = default)
        {
            switch (mount)
            {
                case Mount.Tools:
                    scope.AddTools(ExtensionToolScopeExtensions.Tool(
                        ToolName,
                        "fixture",
                        """{"type":"object"}""",
                        (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok"))));
                    break;
                case Mount.PromptSection:
                    scope.AddPromptSection(() => PromptText);
                    break;
                case Mount.SettingsSection:
                    scope.AddSettings(new ExtensionSettingsSection("fixture", "Fixture", []));
                    break;
                case Mount.DataPanel:
                    scope.AddPanel(new ExtensionPanel("fixture", "Fixture",
                        () => new ExtensionPanelSnapshot("Fixture", [], [], [])));
                    break;
            }
            return Task.CompletedTask;
        }
    }
}
