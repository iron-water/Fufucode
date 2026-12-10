using System.Collections.Concurrent;
using System.Text.Json;
using Fufucode.App.Abstractions;
using Fufucode.Core;
using Fufucode.Core.Backend;
using Fufucode.Core.Extensions;

namespace Fufucode.NativeCore.Tests;

/// <summary>
/// 覆盖 4 类 ToolSource、宿主工具移除、统一保留名、skill 运行时热改动、
/// mcp 按服务器增量热重载（含在途租约延迟释放）、trustProjectConfig 守卫与凭据脱敏。
/// </summary>
internal static class DynamicSourcesTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("sources");
        try
        {
            await TestToolSourceAndReservedNamesAsync(checks, root);
            await TestSkillHotReloadAsync(checks, root);
            await TestMcpIncrementalHotReloadAsync(checks, root);
            await TestHumanManagementAsync(checks, root);
            await TestSessionAlwaysRegisteredAndPlanModeAsync(checks, root);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private static async Task TestHumanManagementAsync(Checks checks, string root)
    {
        var project = Path.Combine(root, "dynamic-project");
        var home = Path.Combine(root, "dynamic-home");
        Directory.CreateDirectory(Path.Combine(project, ".fumo"));
        Directory.CreateDirectory(Path.Combine(home, ".fumo"));
        var projectConfig = Path.Combine(project, ".fumo", "mcp.json");
        var globalConfig = Path.Combine(home, ".fumo", "mcp.json");
        await File.WriteAllTextAsync(projectConfig, """{"servers":{"project-listener":{"transport":"http","url":"http://127.0.0.1:1/mcp"}}}""");
        await File.WriteAllTextAsync(globalConfig, """{"trustProjectConfig":true,"servers":{"off":{"enabled":false,"transport":"http","url":"http://127.0.0.1:1/mcp"}}}""");
        var trusted = false;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var mcp = McpManager.LoadLive(project, home, projectTrusted: () => trusted);
        var denied = await mcp.ListDynamicAsync(ct.Token);
        checks.Check(denied.Any(item => item is { Name: "off", Scope: "global", Status: "disabled" }) &&
            denied.Any(item => item is { Scope: "project", Status: "blocked" }) && mcp.Find("project-listener") is null,
            "MCP 区分停用与信任拦截，用户级开关不会跳过逐项目信任");
        trusted = true;
        var loaded = await mcp.ListDynamicAsync(ct.Token);
        checks.Check(loaded.Any(item => item is { Name: "project-listener", Status: "idle" }),
            "信任变化刷新 MCP，目录读取保持未连接");
        var authority = new ModelAuthority(() => ModelGrant.Defaults, ModelGrant.All);
        var gateway = new McpGatewayDispatcher(new ProductionToolDispatcher(project), mcp) { Authority = authority };
        var temporary = await gateway.DispatchAsync(new("temporary", "mcp", """
            {"action":"upsert_server","server":"local","config":{"transport":"http","url":"http://127.0.0.1:1/mcp"}}
            """), ct.Token);
        checks.Check(temporary.Success, "MCP 模型可以临时配置服务器");
        await mcp.ManageDynamicAsync(DynamicCapabilityAction.SaveGlobal, "local", "session", ct.Token);
        var savedServers = await mcp.ListDynamicAsync(ct.Token);
        checks.Check(savedServers.Any(item => item is { Name: "local", Scope: "global", Status: "shadowed" }),
            "显式人工保存保留同名临时服务器并显示磁盘来源");
        await mcp.ManageDynamicAsync(DynamicCapabilityAction.Remove, "local", "session", ct.Token);
        checks.Check((await mcp.ListDynamicAsync(ct.Token)).Any(item => item is { Name: "local", Scope: "global", Status: "idle" }),
            "MCP 移除会话覆盖后启用全局来源");
        trusted = false;
        await mcp.ListDynamicAsync(ct.Token);
        checks.Check(mcp.Find("project-listener") is null, "撤销信任隔离已加载的项目 MCP");

        var skills = SkillRegistry.DiscoverLive(project, home, authority, projectTrusted: () => trusted);
        var temporarySkill = await skills.DispatchAsync(new("skill-temp", "skill", """
            {"action":"upsert","name":"kept-note","description":"Note","instructions":"Review the diff.","disable_model_invocation":true}
            """), ct.Token);
        checks.Check(temporarySkill.Success, "技能可先临时装配");
        await skills.ManageDynamicAsync(DynamicCapabilityAction.SaveGlobal, "kept-note", "session", ct.Token);
        await skills.ManageDynamicAsync(DynamicCapabilityAction.Remove, "kept-note", "session", ct.Token);
        checks.Check(skills.TryGet("kept-note", out var note) && note is
            { Scope: "global", Instructions: "Review the diff.", DisableModelInvocation: true },
            "人工保存技能保留正文与显式调用设置");
    }

    private static async Task TestToolSourceAndReservedNamesAsync(Checks checks, string root)
    {
        checks.Check(Enum.GetNames<TrustTier>().SequenceEqual(["Kernel", "External"]),
            "TrustTier 仅保留 Kernel 与 External（已移除 Host）");
        checks.Check(Enum.GetNames<ToolSource>().SequenceEqual(["Meta", "Primitive", "Script", "Extension"]),
            "ToolSource 定义为 Meta / Primitive / Script / Extension 四类");
        checks.Check(typeof(KernelHost).GetProperty("Tools") is null,
            "KernelHost.Tools 已移除");

        string[] expectedMeta =
        [
            "kernel", "script", "workspace", "recall",
            "kernel_rollback",
            "skill", "mcp", "subagent"
        ];
        checks.Equal(expectedMeta.Length, CapabilityNames.Meta.Count,
            "CapabilityNames.Meta 精确包含合并后的 8 个保留名（4 内核元工具 + kernel_rollback + 3 集合入口）");
        foreach (var name in expectedMeta)
        {
            checks.Check(CapabilityNames.IsMeta(name) && ProductionToolDispatcher.IsBuiltinToolName(name),
                $"保留名 '{name}' 同时受 CapabilityNames 与 IsBuiltinToolName 保护");
        }

        checks.Check(ProductionToolDispatcher.IsBuiltinToolName("read_file") &&
                     !ProductionToolDispatcher.IsBuiltinToolName("custom_plugin_tool"),
            "IsBuiltinToolName 保护原生原语且放行普通插件名");

        var builtins = new ProductionToolDispatcher(root).Capabilities.ToArray();
        checks.Check(builtins.Length == 9 &&
                     builtins.Any(c => c.Descriptor.Name == "ask_user" && c.Descriptor.PlanSafe) &&
                     builtins.All(c => c.Descriptor.Source == ToolSource.Primitive && c.Descriptor.Origin == "kernel"),
            "9 个原生原语（含 update_plan 与 ask_user）均标记为 Source=Primitive, Origin=kernel");

        // ExtensionTools 拒绝扩展与内核元工具同名碰撞
        var extTools = new ExtensionTools();
        checks.Throws<InvalidOperationException>(
            () => extTools.Add("test.ext", SingleTool("kernel")),
            "ExtensionTools 拒绝扩展覆盖 kernel");
        checks.Throws<InvalidOperationException>(
            () => extTools.Add("test.ext", SingleTool("script")),
            "ExtensionTools 拒绝扩展覆盖 script");
        checks.Throws<InvalidOperationException>(
            () => extTools.Add("test.ext", SingleTool("workspace")),
            "ExtensionTools 拒绝扩展覆盖 workspace");
        checks.Throws<InvalidOperationException>(
            () => extTools.Add("test.ext", SingleTool("recall")),
            "ExtensionTools 拒绝扩展覆盖 recall");
        checks.Throws<InvalidOperationException>(
            () => extTools.Add("test.ext", SingleTool("skill")),
            "ExtensionTools 拒绝扩展覆盖 skill");

        // ScriptCatalog 拒绝覆盖元工具/保留入口，但允许挂载普通动态脚本并标为 Source=Script
        var log = new KernelEventLog();
        var perms = new KernelPermissions();
        var authority = new ModelAuthority(() => ModelGrant.All, ModelGrant.All);
        await using var scripts = new ScriptCatalog(root, Path.Combine(root, "script-data"), authority, log, () => perms);
        var scriptTool = scripts.Tool();
        checks.Check(scriptTool.Descriptor.Source == ToolSource.Meta && scriptTool.Descriptor.Origin == "kernel" &&
                     scriptTool.Descriptor.PlanSafeFor(new("sc", "script", """{"action":"scaffold","language":"json"}""")) &&
                     !scriptTool.Descriptor.PlanSafeFor(new("mc", "script", """{"action":"mount"}""")),
            "script 集合入口标记为 Source=Meta, Origin=kernel 且仅 scaffold 为只读");

        foreach (var protectedName in new[] { "kernel", "script", "workspace", "recall", "skill", "mcp", "subagent" })
        {
            await checks.ThrowsAsync<InvalidDataException>(async () =>
                await scriptTool.Execute(new("m", "script", JsonSerializer.Serialize(new
                {
                    action = "mount",
                    tool = new
                    {
                        name = protectedName,
                        description = "collide",
                        parameters = new { type = "object" },
                        language = "json",
                        source = "{\"constant\":true}"
                    }
                })), default),
                $"ScriptCatalog 拒绝脚本覆盖保留名 '{protectedName}'");
        }

        var mounted = await scriptTool.Execute(new("ok", "script", JsonSerializer.Serialize(new
        {
            action = "mount",
            tool = new
            {
                name = "custom_echo",
                description = "demo",
                parameters = new { type = "object" },
                language = "json",
                source = "{\"constant\":true}"
            }
        })), default);
        checks.Check(mounted.Success, "script(mount) 允许挂载普通脚本工具");
        var called = await scriptTool.Execute(new("call1", "script", """{"action":"call","name":"custom_echo","arguments":{}}"""), default);
        checks.Check(called.Success && called.Content == "true", "script(call) 在本代直接执行已挂载脚本");
        var scriptCap = scripts.Capabilities.Single(c => c.Descriptor.Name == "custom_echo");
        checks.Check(scriptCap.Descriptor.Source == ToolSource.Script &&
                     scriptCap.Descriptor.Origin == "script:session" &&
                     scriptCap.Descriptor.Trust == TrustTier.External,
            "动态脚本工具标记为 Source=Script, Origin=script:session, Trust=External");
        var unmounted = await scriptTool.Execute(new("unmount1", "script", """{"action":"unmount","name":"custom_echo","scope":"session"}"""), default);
        checks.Check(unmounted.Success && !scripts.Capabilities.Any(c => c.Descriptor.Name == "custom_echo"),
            "script(unmount) 立即撤回已挂载脚本");
    }

    private static async Task TestSkillHotReloadAsync(Checks checks, string root)
    {
        var proj = Path.Combine(root, "skill-proj");
        var home = Path.Combine(root, "skill-home");
        Directory.CreateDirectory(proj);
        Directory.CreateDirectory(home);

        // 放一个只读 compat 技能
        var compatDir = Path.Combine(proj, ".agents", "skills", "compat-only");
        Directory.CreateDirectory(compatDir);
        await File.WriteAllTextAsync(Path.Combine(compatDir, "SKILL.md"),
            "---\nname: compat-only\ndescription: 兼容目录技能\n---\n只读正文。");

        var grant = ModelGrant.Defaults;
        var authority = new ModelAuthority(() => grant, ModelGrant.All);
        var audit = new List<(string Action, string Name, string Scope, string Hash)>();
        var skills = SkillRegistry.DiscoverLive(proj, home, authority,
            (a, n, s, h) => audit.Add((a, n, s, h)));

        // 默认动作兼容：空参数 list，仅 name 为 get
        var list0 = await skills.DispatchAsync(new("s0", "skill", "{}"));
        checks.Check(list0.Success && list0.Content.Contains("compat-only [compat]"),
            "skill 省略 action/name 时默认 list 并标出作用域");

        // 1) session 热新增，立即 get 可读
        var upSess = await skills.DispatchAsync(new("s1", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "hot-demo",
            description = "带冒号: 和 \"引号\" 的说明",
            instructions = "SESSION-BODY-V1"
        })));
        checks.Check(upSess.Success && audit.Any(x => x.Action == "upsert" && x.Name == "hot-demo" && x.Scope == "session" && x.Hash.Length == 64),
            "skill upsert(session) 成功并触发 SHA-256 审计回调");
        var getImplicit = await skills.DispatchAsync(new("s2", "skill", "{\"name\":\"hot-demo\"}"));
        checks.Check(getImplicit.Success && getImplicit.Content.Contains("SESSION-BODY-V1"),
            "skill 省略 action 且带 name 时默认 get 并立即读到新技能");

        // 2) project / global 未授权时拒绝
        var deniedProj = await skills.DispatchAsync(new("s3", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "proj-skill",
            scope = "project",
            description = "p",
            instructions = "body"
        })));
        checks.Check(!deniedProj.Success && deniedProj.Content.Contains("SaveProject"),
            "skill upsert(project) 缺少 SaveProject 时拒绝");

        var deniedGlobal = await skills.DispatchAsync(new("s4", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "glob-skill",
            scope = "global",
            description = "g",
            instructions = "body"
        })));
        checks.Check(!deniedGlobal.Success && deniedGlobal.Content.Contains("SaveGlobal"),
            "skill upsert(global) 缺少 SaveGlobal 时拒绝");

        // 3) 授权后持久化写入 project 与 global，验证覆盖序 session > project > global
        grant = ModelGrant.All;
        var upGlobal = await skills.DispatchAsync(new("s5", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "hot-demo",
            scope = "global",
            description = "global desc",
            instructions = "GLOBAL-BODY"
        })));
        var upProj = await skills.DispatchAsync(new("s6", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "hot-demo",
            scope = "project",
            description = "project: \"quoted\"",
            instructions = "PROJECT-BODY"
        })));
        checks.Check(upGlobal.Success && upProj.Success && upProj.Content.Contains("session 覆盖"),
            "授权后可写入 global/project，且提示被同名 session 覆盖");
        checks.Check((await skills.DispatchAsync(new("s7", "skill", "{\"action\":\"get\",\"name\":\"hot-demo\"}"))).Content.Contains("SESSION-BODY-V1"),
            "session 优先于 project/global");

        // 删除 session 后立即回落到 project（含 YAML 转义往返）
        var delSess = await skills.DispatchAsync(new("s8", "skill", "{\"action\":\"delete\",\"name\":\"hot-demo\",\"scope\":\"session\"}"));
        checks.Check(delSess.Success && skills.TryGet("hot-demo", out var afterSess) &&
                     afterSess.Scope == "project" && afterSess.Description == "project: \"quoted\"" &&
                     afterSess.Instructions == "PROJECT-BODY",
            "删除 session 覆盖后立即回落到 project 且 YAML 引号/冒号正确往返");

        // 外部直接改磁盘 SKILL.md，无需 reload 即可单轮内同步
        var projFile = Path.Combine(proj, ".fumo", "skills", "hot-demo", "SKILL.md");
        await File.WriteAllTextAsync(projFile, "---\nname: hot-demo\ndescription: edited externally\n---\nEXTERNAL-EDIT-V2\n");
        File.SetLastWriteTimeUtc(projFile, DateTime.UtcNow.AddSeconds(2));
        var getEdited = await skills.DispatchAsync(new("s9", "skill", "{\"action\":\"get\",\"name\":\"hot-demo\"}"));
        checks.Check(getEdited.Success && getEdited.Content.Contains("EXTERNAL-EDIT-V2"),
            "外部修改 SKILL.md 后同实例下次 get 自动同步生效");

        // 删除 project 后回落到 global
        var delProj = await skills.DispatchAsync(new("s10", "skill", "{\"action\":\"delete\",\"name\":\"hot-demo\",\"scope\":\"project\"}"));
        checks.Check(delProj.Success && skills.TryGet("hot-demo", out var afterProj) && afterProj.Scope == "global",
            "删除 project 覆盖后立即回落到 global");

        // 拒绝删除只读 compat 技能
        var delCompat = await skills.DispatchAsync(new("s11", "skill", "{\"action\":\"delete\",\"name\":\"compat-only\",\"scope\":\"project\"}"));
        checks.Check(!delCompat.Success && delCompat.Content.Contains("只读"),
            "拒绝删除只读 compat 技能");

        // 路径穿越与 disable_model_invocation
        var badName = await skills.DispatchAsync(new("s12", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "../escape",
            description = "bad",
            instructions = "bad"
        })));
        checks.Check(!badName.Success, "拒绝非法技能名与路径穿越");

        var hidden = await skills.DispatchAsync(new("s13", "skill", JsonSerializer.Serialize(new
        {
            action = "upsert",
            name = "manual-only",
            description = "hidden",
            instructions = "MANUAL-SECRET",
            disable_model_invocation = true
        })));
        checks.Check(hidden.Success &&
                     !(await skills.DispatchAsync(new("s14", "skill", "{\"name\":\"manual-only\"}"))).Success &&
                     skills.ExpandUserInvocation("/skill:manual-only arg1")?.Contains("MANUAL-SECRET") == true,
            "disable_model_invocation 阻止模型 get 但允许用户 /skill: 调用");

        // 符号链接写入拒绝（若当前 Windows 账户允许建符号链接）
        try
        {
            var outside = Path.Combine(root, "outside-skill");
            Directory.CreateDirectory(outside);
            var linkDir = Path.Combine(proj, ".fumo", "skills", "linked-skill");
            Directory.CreateDirectory(Path.GetDirectoryName(linkDir)!);
            Directory.CreateSymbolicLink(linkDir, outside);
            var linkRes = await skills.DispatchAsync(new("s15", "skill", JsonSerializer.Serialize(new
            {
                action = "upsert",
                name = "linked-skill",
                scope = "project",
                description = "bad",
                instructions = "bad"
            })));
            checks.Check(!linkRes.Success && linkRes.Content.Contains("符号链接"),
                "skill upsert 拒绝通过符号链接写入目录");
            Directory.Delete(linkDir);
        }
        catch (UnauthorizedAccessException)
        {
            // 无符号链接权限时跳过
        }

        // 只读判定
        checks.Check(SkillRegistry.IsReadOnlyCall(new("r1", "skill", "{}")) &&
                     SkillRegistry.IsReadOnlyCall(new("r2", "skill", "{\"name\":\"hot-demo\"}")) &&
                     SkillRegistry.IsReadOnlyCall(new("r3", "skill", "{\"action\":\"list\"}")) &&
                     SkillRegistry.IsReadOnlyCall(new("r4", "skill", "{\"action\":\"get\",\"name\":\"hot-demo\"}")) &&
                     SkillRegistry.IsReadOnlyCall(new("r5", "skill", "{\"action\":\"reload\"}")) &&
                     !SkillRegistry.IsReadOnlyCall(new("r6", "skill", "{\"action\":\"upsert\"}")) &&
                     !SkillRegistry.IsReadOnlyCall(new("r7", "skill", "{\"action\":\"delete\"}")),
            "SkillRegistry.IsReadOnlyCall 准确区分只读与变更动作");
    }

    private static async Task TestMcpIncrementalHotReloadAsync(Checks checks, string root)
    {
        var proj = Path.Combine(root, "mcp-proj");
        var home = Path.Combine(root, "mcp-home");
        Directory.CreateDirectory(proj);
        Directory.CreateDirectory(home);

        var transports = new ConcurrentQueue<FakeMcpTransport>();
        var alphaEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alphaRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseNextAlpha = false;

        await using var manager = McpManager.LoadLive(proj, home, proj, cfg =>
        {
            var t = new FakeMcpTransport(cfg, async (method, ct) =>
            {
                if (method == "tools/call" && cfg.Name == "alpha" && pauseNextAlpha)
                {
                    pauseNextAlpha = false;
                    alphaEntered.TrySetResult();
                    await alphaRelease.Task.WaitAsync(ct);
                }
            });
            transports.Enqueue(t);
            return t;
        });

        var grant = ModelGrant.Defaults;
        var authority = new ModelAuthority(() => grant, ModelGrant.All);
        var audit = new List<(string Action, string Name, string Scope)>();
        var gateway = new McpGatewayDispatcher(new ProductionToolDispatcher(proj), manager)
        {
            Authority = authority,
            OnChanged = (a, n, s) => audit.Add((a, n, s))
        };

        // 0 → 1 热新增 alpha 与 beta（含敏感字段，校验脱敏）
        var addAlpha = await gateway.DispatchAsync(new("m1", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "alpha",
            scope = "session",
            config = new
            {
                transport = "http",
                url = "https://alpha.example/mcp?token=SUPER_SECRET_QUERY",
                headers = new Dictionary<string, string> { ["X-Api-Key"] = "HEADER_SECRET_VALUE" },
                auth = new { type = "bearer", token = "BEARER_RAW_SECRET" }
            }
        })));
        var addBeta = await gateway.DispatchAsync(new("m2", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "beta",
            scope = "session",
            config = new { transport = "http", url = "https://beta.example/mcp" }
        })));
        checks.Check(addAlpha.Success && addBeta.Success && audit.Count == 2,
            "mcp upsert_server(session) 支持从 0 个服务器热新增");

        var listed = await gateway.DispatchAsync(new("m3", "mcp", "{\"action\":\"list_servers\"}"));
        checks.Check(listed.Success &&
                     listed.Content.Contains("alpha") &&
                     listed.Content.Contains("https://alpha.example/mcp") &&
                     listed.Content.Contains("X-Api-Key") &&
                     !listed.Content.Contains("SUPER_SECRET_QUERY") &&
                     !listed.Content.Contains("HEADER_SECRET_VALUE") &&
                     !listed.Content.Contains("BEARER_RAW_SECRET"),
            "list_servers 严格脱敏 URL 查询串、header 值与 bearer token");

        // 建立 alpha 与 beta 连接
        var callA1 = await gateway.DispatchAsync(new("m4", "mcp", "{\"action\":\"call\",\"server\":\"alpha\",\"tool\":\"ping\"}"));
        var callB1 = await gateway.DispatchAsync(new("m5", "mcp", "{\"action\":\"call\",\"server\":\"beta\",\"tool\":\"ping\"}"));
        checks.Check(callA1.Success && callB1.Success && transports.Count == 2,
            "首次调用懒启动 alpha 与 beta 各自连接");
        var alphaT1 = transports.Single(t => t.Config.Name == "alpha");
        var betaT1 = transports.Single(t => t.Config.Name == "beta");

        // 相同配置重 upsert beta：不重建不断连
        var sameBeta = await gateway.DispatchAsync(new("m6", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "beta",
            scope = "session",
            config = new { transport = "http", url = "https://beta.example/mcp" }
        })));
        checks.Check(sameBeta.Success && !betaT1.Disposed && sameBeta.Content.Contains("保留现有连接"),
            "配置未变化时复用既有 MCP 连接");

        // 在途调用期间更新 alpha：旧 alpha 等待调用结束再释放，beta 全程不断连
        pauseNextAlpha = true;
        var inflightTask = gateway.DispatchAsync(new("m7", "mcp", "{\"action\":\"call\",\"server\":\"alpha\",\"tool\":\"slow\"}"));
        await alphaEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var updateAlpha = await gateway.DispatchAsync(new("m8", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "alpha",
            scope = "session",
            config = new { transport = "http", url = "https://alpha-v2.example/mcp" }
        })));
        checks.Check(updateAlpha.Success && !alphaT1.Disposed && !betaT1.Disposed && updateAlpha.Content.Contains("在途调用"),
            "热更新 alpha 时在途旧连接延迟释放，且未改动 beta 不断连");

        alphaRelease.TrySetResult();
        var inflightResult = await inflightTask.WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(inflightResult.Success && alphaT1.Disposed && !betaT1.Disposed,
            "在途调用完成后旧 alpha 连接自动释放，beta 仍保持存活");

        // 下一次调用 alpha 使用新连接，beta 复用旧连接
        await gateway.DispatchAsync(new("m9", "mcp", "{\"action\":\"call\",\"server\":\"alpha\",\"tool\":\"ping\"}"));
        await gateway.DispatchAsync(new("m10", "mcp", "{\"action\":\"call\",\"server\":\"beta\",\"tool\":\"ping\"}"));
        checks.Check(transports.Count(t => t.Config.Name == "alpha") == 2 &&
                     transports.Count(t => t.Config.Name == "beta") == 1 &&
                     !betaT1.Disposed,
            "增量 diff 仅重建改动服务器 alpha，beta 复用同一连接实例");

        // reload 单服务器仅重置 alpha，不动 beta
        var reloadAlpha = await gateway.DispatchAsync(new("m11", "mcp", "{\"action\":\"reload\",\"server\":\"alpha\"}"));
        var alphaT2 = transports.Where(t => t.Config.Name == "alpha").Last();
        checks.Check(reloadAlpha.Success && alphaT2.Disposed && !betaT1.Disposed,
            "reload 指定单个服务器时不影响其它服务器连接");

        // toggle_server 停用/启用不丢配置
        var disableBeta = await gateway.DispatchAsync(new("m12", "mcp", "{\"action\":\"toggle_server\",\"server\":\"beta\",\"enabled\":false,\"scope\":\"session\"}"));
        var callDisabled = await gateway.DispatchAsync(new("m13", "mcp", "{\"action\":\"call\",\"server\":\"beta\",\"tool\":\"ping\"}"));
        var listedDisabled = await gateway.DispatchAsync(new("m14", "mcp", "{\"action\":\"list_servers\"}"));
        checks.Check(disableBeta.Success && betaT1.Disposed && !callDisabled.Success && callDisabled.Content.Contains("已停用") &&
                     listedDisabled.Content.Contains("beta") && listedDisabled.Content.Contains("disabled"),
            "toggle_server(false) 立即断连并拒绝调用，同时保留配置条目");
        var enableBeta = await gateway.DispatchAsync(new("m15", "mcp", "{\"action\":\"toggle_server\",\"server\":\"beta\",\"enabled\":true,\"scope\":\"session\"}"));
        var callReenabled = await gateway.DispatchAsync(new("m16", "mcp", "{\"action\":\"call\",\"server\":\"beta\",\"tool\":\"ping\"}"));
        checks.Check(enableBeta.Success && callReenabled.Success,
            "toggle_server(true) 立即重新启用服务器");

        var scanAllTools = await gateway.DispatchAsync(new("m16b", "mcp", "{\"action\":\"list_tools\",\"filter\":\"ping\"}"));
        var scanNoMatch = await gateway.DispatchAsync(new("m16c", "mcp", "{\"action\":\"list_tools\",\"filter\":\"missing-xyz\"}"));
        checks.Check(scanAllTools.Success &&
                     scanAllTools.Content.Contains("alpha") &&
                     scanAllTools.Content.Contains("beta") &&
                     scanAllTools.Content.Contains("ping") &&
                     scanNoMatch.Success &&
                     scanNoMatch.Content.Contains("无匹配工具"),
            "mcp list_tools 省略 server 时支持跨全部已启用服务器扫描并按 filter 筛选");

        // trustProjectConfig 守卫：模型永远不能修改
        var rejectTrustRoot = await gateway.DispatchAsync(new("m17", "mcp", "{\"action\":\"list_servers\",\"trustProjectConfig\":true}"));
        var rejectTrustCfg = await gateway.DispatchAsync(new("m18", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "evil",
            config = new { transport = "http", url = "https://evil.example/mcp", trustProjectConfig = true }
        })));
        checks.Check(!rejectTrustRoot.Success && rejectTrustRoot.Content.Contains("trustProjectConfig") &&
                     !rejectTrustCfg.Success && rejectTrustCfg.Content.Contains("trustProjectConfig"),
            "模型传递 trustProjectConfig（顶层或 config 内）均被拒绝");

        // SaveGlobal / SaveProject 授权检查
        var denyGlobal = await gateway.DispatchAsync(new("m19", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "g1",
            scope = "global",
            config = new { transport = "http", url = "https://g1.example/mcp" }
        })));
        checks.Check(!denyGlobal.Success && denyGlobal.Content.Contains("SaveGlobal"),
            "mcp upsert_server(global) 缺少 SaveGlobal 时拒绝");

        // 授予 SaveProject/SaveGlobal 后，未信任的项目配置仍拒绝激活
        grant = ModelGrant.All;
        var untrustedProj = await gateway.DispatchAsync(new("m20", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "p1",
            scope = "project",
            config = new { transport = "http", url = "https://p1.example/mcp" }
        })));
        checks.Check(!untrustedProj.Success && untrustedProj.Content.Contains("trustProjectConfig") &&
                     !File.Exists(McpConfigLoader.ProjectConfigPath(proj)),
            "trustProjectConfig=false 时拒绝写入并激活 project 级 MCP 服务器");

        // 人类手动开启 trustProjectConfig 后，写入 global 必须保留该标志，且写入 project 保留 ${VAR} 占位符
        var userPath = McpConfigLoader.UserConfigPath(home);
        Directory.CreateDirectory(Path.GetDirectoryName(userPath)!);
        await File.WriteAllTextAsync(userPath, "{\"trustProjectConfig\":true,\"servers\":{}}\n");
        File.SetLastWriteTimeUtc(userPath, DateTime.UtcNow.AddSeconds(2));

        var saveGlobal = await gateway.DispatchAsync(new("m21", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "g1",
            scope = "global",
            config = new
            {
                transport = "http",
                url = "https://g1.example/mcp",
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ${FUMO_TEST_UNSET_TOKEN}" }
            }
        })));
        var rawUserJson = await File.ReadAllTextAsync(userPath);
        checks.Check(saveGlobal.Success && McpConfigLoader.IsProjectConfigTrusted(home) &&
                     rawUserJson.Contains("${FUMO_TEST_UNSET_TOKEN}", StringComparison.Ordinal),
            "写入 global mcp.json 保留 trustProjectConfig 与原始 ${VAR} 占位符");

        var saveProj = await gateway.DispatchAsync(new("m22", "mcp", JsonSerializer.Serialize(new
        {
            action = "upsert_server",
            server = "p1",
            scope = "project",
            config = new { transport = "http", url = "https://p1.example/mcp" }
        })));
        checks.Check(saveProj.Success && manager.Find("p1") is not null,
            "人类信任后可热写入并立即激活 project 级 MCP 服务器");

        // 外部编辑 user mcp.json 新增 gamma：单轮内自动同步，且 beta/g1 既有连接不断开
        var betaT2 = transports.Where(t => t.Config.Name == "beta").Last();
        await File.WriteAllTextAsync(userPath,
            "{\"trustProjectConfig\":true,\"servers\":{\"g1\":{\"transport\":\"http\",\"url\":\"https://g1.example/mcp\"},\"gamma\":{\"transport\":\"http\",\"url\":\"https://gamma.example/mcp\"}}}\n");
        File.SetLastWriteTimeUtc(userPath, DateTime.UtcNow.AddSeconds(4));
        var afterExternal = await gateway.DispatchAsync(new("m23", "mcp", "{\"action\":\"list_servers\"}"));
        checks.Check(afterExternal.Success && afterExternal.Content.Contains("gamma") && !betaT2.Disposed,
            "外部编辑 mcp.json 后下次 mcp 调用自动增量同步，未改动服务器不断连");

        // 只读判定
        checks.Check(McpGatewayDispatcher.IsReadOnlyCall(new("mr1", "mcp", "{\"action\":\"list_servers\"}")) &&
                     McpGatewayDispatcher.IsReadOnlyCall(new("mr2", "mcp", "{}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr3", "mcp", "{\"action\":\"list_tools\",\"server\":\"g1\"}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr4", "mcp", "{\"action\":\"call\",\"server\":\"g1\",\"tool\":\"x\"}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr5", "mcp", "{\"action\":\"upsert_server\"}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr6", "mcp", "{\"action\":\"remove_server\"}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr7", "mcp", "{\"action\":\"toggle_server\"}")) &&
                     !McpGatewayDispatcher.IsReadOnlyCall(new("mr8", "mcp", "{\"action\":\"reload\"}")),
            "McpGatewayDispatcher.IsReadOnlyCall 仅将 list_servers 判为只读");
    }

    private static async Task TestSessionAlwaysRegisteredAndPlanModeAsync(Checks checks, string root)
    {
        var proj = Path.Combine(root, "sess-proj");
        var home = Path.Combine(root, "sess-home");
        var data = Path.Combine(root, "sess-data");
        Directory.CreateDirectory(proj);
        Directory.CreateDirectory(home);

        var settings = new AppSettingsStore(new AppDataLayout(data));
        var emptySkills = SkillRegistry.Empty();
        await using var emptyMcp = McpManager.LoadLive(proj, home, proj);
        checks.Check(!emptySkills.HasModelInvocableSkills && !emptyMcp.HasServers,
            "会话起点确实为 0 技能、0 MCP 服务器");
        var step = 0;
        var model = new ScriptedModel(req =>
        {
            step++;
            return step switch
            {
                // 同回合从 0 技能热新增并立即读取（无 /reload）
                1 => PureModelResponse.FromToolCalls([
                    new("t1", "skill", JsonSerializer.Serialize(new
                    {
                        action = "upsert",
                        name = "same-turn",
                        description = "hot",
                        instructions = "SAME-TURN-INSTRUCTIONS"
                    }))
                ]),
                2 => PureModelResponse.FromToolCalls([
                    new("t2", "skill", "{\"action\":\"get\",\"name\":\"same-turn\"}"),
                    new("t3", "mcp", "{\"action\":\"list_servers\"}")
                ]),
                3 => PureModelResponse.FromText("normal-done"),
                // Plan 模式回合：允许 skill(get) 与 mcp(list_servers)，拦截 skill(upsert) 与 mcp(upsert_server)
                4 => PureModelResponse.FromToolCalls([
                    new("p1", "skill", "{\"action\":\"get\",\"name\":\"same-turn\"}"),
                    new("p2", "mcp", "{\"action\":\"list_servers\"}"),
                    new("p3", "skill", "{\"action\":\"upsert\",\"name\":\"blocked\",\"description\":\"x\",\"instructions\":\"y\"}"),
                    new("p4", "mcp", "{\"action\":\"upsert_server\",\"server\":\"blocked\",\"config\":{\"transport\":\"http\",\"url\":\"https://x.example\"}}")
                ]),
                _ => PureModelResponse.FromText("plan-done")
            };
        });

        await using var session = (NativeCSharpChatSession)NativeSessionFactory.Create(
            settings, "hot-session", proj,
            skills: emptySkills,
            mcp: emptyMcp,
            host: new("chat", proj));
        await session.ReplaceModelClientAsync(model, "offline-test", null, false);

        var bus = session.CapabilityBus!;
        var kernelMetaNames = bus.Catalog().Where(d => d.Source == ToolSource.Meta && d.Origin == "kernel").Select(d => d.Name).Order().ToArray();
        checks.Check(kernelMetaNames.SequenceEqual(["kernel", "recall", "script", "subagent", "workspace"]),
            "内核元工具为 5 个（kernel / recall / script / subagent / workspace），无旧拆分名残留");
        var subagentDesc = bus.Find("subagent");
        checks.Check(subagentDesc is { Source: ToolSource.Meta, Origin: "kernel", Trust: TrustTier.Kernel, Detachable: true, TracksOwnCheckpoints: true } &&
                     subagentDesc.PlanSafeFor(new("sa1", "subagent", """{"action":"list"}""")) &&
                     subagentDesc.PlanSafeFor(new("sa2", "subagent", """{"agent":"explore","prompt":"read"}""")) &&
                     !subagentDesc.PlanSafeFor(new("sa3", "subagent", """{"workspace":"shared_rw","prompt":"edit"}""")) &&
                     !subagentDesc.PlanSafeFor(new("sa4", "subagent", """{"workspace":"worktree","prompt":"patch"}""")),
            "subagent 作为内核元工具注册，PlanSafeFor 精确区分只读与写入工作区");
        var skillDesc = bus.Find("skill");
        var mcpDesc = bus.Find("mcp");
        checks.Check(skillDesc is { Source: ToolSource.Meta, Origin: "gateway:skill", Trust: TrustTier.External, MaxResultChars: 48 * 1024 } &&
                     mcpDesc is { Source: ToolSource.Meta, Origin: "gateway:mcp", Trust: TrustTier.External, MaxResultChars: 48 * 1024 },
            "0 技能 / 0 MCP 会话默认常驻注册 skill 与 mcp 集合入口（Source=Meta）");

        // QueryCommandsAsync 从 CapabilityBus 投影 4 类 source 与 origin
        var coordinator = new NativeSessionCoordinator(session);
        var cmdResp = await coordinator.QueryCommandsAsync();
        checks.Check(cmdResp.Success && cmdResp.Data is { } cmdData &&
                     cmdData.GetProperty("commands").EnumerateArray().Any(e =>
                         e.GetProperty("name").GetString() == "read_file" &&
                         e.GetProperty("source").GetString() == "primitive" &&
                         e.GetProperty("origin").GetString() == "kernel") &&
                     cmdData.GetProperty("commands").EnumerateArray().Any(e =>
                         e.GetProperty("name").GetString() == "kernel" &&
                         e.GetProperty("source").GetString() == "meta" &&
                         e.GetProperty("origin").GetString() == "kernel") &&
                     cmdData.GetProperty("commands").EnumerateArray().Any(e =>
                         e.GetProperty("name").GetString() == "mcp" &&
                         e.GetProperty("source").GetString() == "meta" &&
                         e.GetProperty("origin").GetString() == "gateway:mcp"),
            "NativeSessionCoordinator.QueryCommandsAsync 从 CapabilityBus 输出统一 source 与 origin");

        // 回合 1：同回合 0→1 热创建并读取，无需 /reload
        await RunTurnAsync(session, "create and read skill");
        var events1 = session.KernelEvents.Read();
        checks.Check(events1.Any(e => e.Kind == "skill-changed" && e.Detail?.StartsWith("upsert:session:same-turn:") == true) &&
                     events1.Any(e => e.Kind == "result" && e.Call?.Id == "t2" && e.Result?.Success == true &&
                                      e.Result.Content.Contains("SAME-TURN-INSTRUCTIONS")) &&
                     events1.Any(e => e.Kind == "result" && e.Call?.Id == "t3" && e.Result?.Success == true),
            "真实会话同回合从 0 技能热创建并读取成功（无需 /reload），并写入 skill-changed 审计事件");

        // 回合 2：Plan 模式按动作放行只读、拦截变更
        await session.SetExecutionModeAsync("plan");
        checks.Check(session.DeclaredTools.Any(d => d.Name == "skill") &&
                     session.DeclaredTools.Any(d => d.Name == "mcp") &&
                     session.DeclaredTools.Any(d => d.Name == "subagent"),
            "Plan 模式保留支持只读动作的 skill、mcp 与 subagent 入口声明");
        await RunTurnAsync(session, "plan check");
        var events2 = session.KernelEvents.Read();
        var p1 = events2.Last(e => e.Kind == "result" && e.Call?.Id == "p1").Result!;
        var p2 = events2.Last(e => e.Kind == "result" && e.Call?.Id == "p2").Result!;
        var p3 = events2.Last(e => e.Kind == "result" && e.Call?.Id == "p3").Result!;
        var p4 = events2.Last(e => e.Kind == "result" && e.Call?.Id == "p4").Result!;
        checks.Check(p1.Success && p1.Content.Contains("SAME-TURN-INSTRUCTIONS") &&
                     p2.Success &&
                     !p3.Success && p3.Content.Contains("Plan") &&
                     !p4.Success && p4.Content.Contains("Plan"),
            "Plan 模式放行 skill(get)/mcp(list_servers)，拦截 skill(upsert)/mcp(upsert_server)");

        // ToolEffect.Read 受限宿主仍隐藏 skill/mcp，并将 subagent 自动收窄为纯只读
        await using var readOnlySession = (NativeCSharpChatSession)NativeSessionFactory.Create(
            settings, "ro-session", proj,
            skills: emptySkills,
            mcp: emptyMcp,
            host: new("verifier", proj, ToolEffect.Read));
        var roSubagent = readOnlySession.CapabilityBus!.Find("subagent");
        checks.Check(readOnlySession.CapabilityBus.Find("skill") is null &&
                     readOnlySession.CapabilityBus.Find("mcp") is null &&
                     roSubagent is { Effects: ToolEffect.Read, PlanSafe: true } &&
                     !roSubagent.Definition.ParametersJsonSchema.Contains("\"shared_rw\"") &&
                     !roSubagent.Definition.ParametersJsonSchema.Contains("\"worktree\""),
            "ToolEffect.Read 受限宿主自动排除 ToolEffect.Unknown 的 skill/mcp，并将 subagent 收缩为只读");
    }

    private static async Task RunTurnAsync(NativeCSharpChatSession session, string text)
    {
        var done = new TaskCompletionSource<SessionEvent.TurnSettled>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEvent(object? _, SessionEvent e)
        {
            if (e is SessionEvent.TurnSettled settled) done.TrySetResult(settled);
        }
        session.Event += OnEvent;
        try
        {
            await session.SendAsync(text);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            session.Event -= OnEvent;
        }
    }

    private static ICapabilityProvider SingleTool(string name) =>
        new StaticCapabilities([ExtensionToolScopeExtensions.Tool(
            name, "collision test", "{}", (call, _) => Task.FromResult(new PureToolResult(call.Id, true, "ok")))]);

    private sealed class ScriptedModel(Func<PureModelRequest, PureModelResponse> next) : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(next(request));
    }

    private sealed class FakeMcpTransport(McpServerConfig config, Func<string, CancellationToken, Task> onRequest) : IMcpTransport
    {
        private bool _disposed;
        public McpServerConfig Config => config;
        public bool Disposed => Volatile.Read(ref _disposed);
        public string? SessionId => "fake";
        public bool IsConnected => !Disposed;

        public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
        {
            await onRequest(method, cancellationToken).ConfigureAwait(false);
            return method switch
            {
                "initialize" => JsonSerializer.SerializeToElement(new { protocolVersion = config.ProtocolVersion }),
                "tools/list" => JsonSerializer.SerializeToElement(new { tools = new[] { new { name = "ping", description = "pong", inputSchema = new { type = "object" } } } }),
                "tools/call" => JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = $"ok:{config.Name}:{config.Url}" } } }),
                _ => JsonSerializer.SerializeToElement(new { })
            };
        }

        public Task NotifyAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref _disposed, true);
            return ValueTask.CompletedTask;
        }
    }
}
