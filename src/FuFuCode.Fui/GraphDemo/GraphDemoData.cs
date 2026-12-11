using System.Text;
using FuFuCode.App.Abstractions.Graph;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// 假資料生成器。同一個 seed 產生完全相同的 GraphSnapshot（含 id 順序），
/// 因此排版位移與量測數據可以重現。模組名稱刻意混合 CJK、拉丁與 emoji，
/// 用來暴露框線對齊問題。
/// </summary>
internal static class GraphDemoData
{
    private static readonly string[] DomainNames =
    [
        "文本渲染", "TUI 排版", "🎯 目标解析", "Mermaid 图表", "终端能力", "内核服务",
        "插件总线", "工作区历史", "模型路由", "数据管道", "会话存储", "事件日志",
        "审批闸门", "沙箱执行", "能力总线", "富渲染"
    ];

    private static readonly string[] LeafNames =
    [
        "折行", "字宽", "框线", "配色", "键盘", "鼠标", "粘贴", "滚动", "缩放", "缓存",
        "调度", "回退", "校验", "索引", "压缩", "快照", "timeout", "retry", "patch", "Sixel",
        "🧪 实验", "👩‍💻 协作", "🚦 状态", "📦 打包", "🔍 检索", "🪄 生成"
    ];

    private static readonly string[] Summaries =
    [
        "Directory: src/FuFuCode.Fui/GraphDemo", "File: TerminalSurface.cs", "按格差量重绘",
        "语义缩放的离散等级", "正交路由避障", "分组的叠加与命中", "焦点导引与面包屑",
        "面板停靠与窄屏折叠", "缺省降级路径", "索引与增量排版"
    ];

    internal static GraphSnapshot Build(int modules, int seed, int relationCount = -1, int ticketCount = -1,
        int responsibilityCount = -1, int depth = 3)
    {
        modules = Math.Clamp(modules, 1, 4000);
        var random = new Random(seed);
        var now = DateTimeOffset.UnixEpoch.AddDays(19_000).ToUnixTimeMilliseconds();
        var list = new List<GraphModule>(modules);
        // 根分組數：模組足夠多時鋪開多個領域，讓 top-level 排版真的需要多列。
        var roots = modules <= 4 ? 1 : Math.Clamp((int)Math.Round(Math.Sqrt(modules) / 1.6), 1, Math.Min(8, modules));
        var id = 0;
        var nameCursor = 0;
        var groupSerial = 0;
        string Next() => "m" + (++id).ToString("D4");
        string NextLeafName() => LeafNames[nameCursor++ % LeafNames.Length] +
            (nameCursor > LeafNames.Length ? " " + nameCursor / LeafNames.Length : "");

        var remaining = modules;
        for (var r = 0; r < roots && remaining > 0; r++)
        {
            var share = r == roots - 1 ? remaining : Math.Max(1, remaining / (roots - r));
            remaining -= share;
            var rootId = Next();
            var rootName = DomainNames[r % DomainNames.Length] + (r >= DomainNames.Length ? " " + (r + 1) : "");
            list.Add(new GraphModule(rootId, null, rootName, "Directory: src/" + Slug(rootName), [$"src/{Slug(rootName)}/"], now));
            Allocate(rootId, share - 1, Math.Max(0, depth - 1));
        }

        void Allocate(string parentId, int count, int depthLeft)
        {
            while (count > 0)
            {
                if (depthLeft <= 0 || count <= 4)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var leafName = NextLeafName();
                        list.Add(new GraphModule(Next(), parentId, leafName,
                            Summaries[(list.Count + i) % Summaries.Length],
                            [$"src/{Slug(parentId)}/{Slug(leafName)}.cs"], now));
                    }
                    return;
                }
                // 每層開 1–2 個兄弟子分組（各吃掉約 1/3），其餘留成本層葉子：
                // 這樣樹是「寬而淺」的，終端上不會變成俄羅斯娃娃。
                var subgroups = count >= 9 ? 2 : 1;
                var groupShare = Math.Max(2, count / (subgroups + 1));
                for (var g = 0; g < subgroups && count > 1; g++)
                {
                    var share = Math.Min(groupShare, count - 1);
                    var groupId = Next();
                    var groupName = DomainNames[(list.Count + depthLeft) % DomainNames.Length] + "·子域" +
                        (++groupSerial > 1 ? " " + groupSerial : "");
                    list.Add(new GraphModule(groupId, parentId, groupName, "Directory: src/sub", [$"src/sub/"], now));
                    Allocate(groupId, share - 1, depthLeft - 1);
                    count -= share;
                }
                if (count <= 0) return;
                for (var i = 0; i < Math.Min(count, 3); i++)
                {
                    var leafName = NextLeafName();
                    list.Add(new GraphModule(Next(), parentId, leafName, Summaries[(list.Count + i) % Summaries.Length],
                        [$"src/{Slug(parentId)}/{Slug(leafName)}.cs"], now));
                }
                count -= Math.Min(count, 3);
            }
        }

        var moduleIds = list.Select(m => m.Id).ToArray();
        var byParent = list.Where(m => m.ParentId is not null)
            .GroupBy(m => m.ParentId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToArray());
        var parentOf = list.Where(m => m.ParentId is not null)
            .ToDictionary(m => m.Id, m => m.ParentId!, StringComparer.Ordinal);
        // 關係局部化：先在「同一棵子樹」內連，少數跨域。真實模組圖不會是均勻隨機圖，
        // 均勻隨機會讓任何排版都變成義大利麵。
        string RootOf(string moduleId)
        {
            var current = moduleId;
            for (var guard = 0; guard < 64; guard++)
            {
                if (!parentOf.TryGetValue(current, out var parent)) return current;
                current = parent;
            }
            return current;
        }
        var byRoot = list.GroupBy(m => RootOf(m.Id), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToArray());
        relationCount = relationCount < 0 ? Math.Max(1, (int)Math.Round(modules * 0.7)) : relationCount;
        relationCount = Math.Min(relationCount, Math.Max(1, modules * 4));
        var kinds = new[] { "dependency", "dataflow", "Import", "ProjectReference" };
        var relations = new List<GraphRelation>(relationCount);
        for (var i = 0; i < relationCount; i++)
        {
            var source = moduleIds[random.Next(moduleIds.Length)];
            string target;
            var roll = random.Next(100);
            if (roll < 35 && byParent.TryGetValue(source, out var children) && children.Length > 0)
            {
                target = children[random.Next(children.Length)]; // 父 → 子
            }
            else if (roll < 75 && parentOf.TryGetValue(source, out var parent))
            {
                var siblings = byParent[parent].Where(candidate => candidate != source).ToArray();
                target = siblings.Length > 0 ? siblings[random.Next(siblings.Length)] : parent; // 同層兄弟
            }
            else if (roll < 92)
            {
                var subtree = byRoot[RootOf(source)];
                target = subtree[random.Next(subtree.Length)]; // 同子樹
            }
            else target = moduleIds[random.Next(moduleIds.Length)]; // 跨域
            if (target == source) target = moduleIds[random.Next(moduleIds.Length)];
            var kind = kinds[random.Next(kinds.Length)];
            relations.Add(new("r" + (i + 1).ToString("D4"), source, target, kind,
                i % 9 == 0 ? "批量" : i % 13 == 0 ? "冷路径" : ""));
        }

        ticketCount = ticketCount < 0 ? Math.Max(1, modules / 6) : ticketCount;
        var statuses = new[] { "running", "completed", "blocked", "failed", "open", "Review", "Running", "NeedsPurpose" };
        var tickets = new List<GraphTicket>(ticketCount);
        for (var i = 0; i < ticketCount; i++)
        {
            var owned = random.Next(1, 3);
            var picked = Enumerable.Range(0, owned).Select(_ => moduleIds[random.Next(moduleIds.Length)])
                .Distinct(StringComparer.Ordinal).ToArray();
            var status = statuses[random.Next(statuses.Length)];
            tickets.Add(new("t" + (i + 1).ToString("D3"), "票据 " + (i + 1) + "：" + LeafNames[i % LeafNames.Length],
                "把 " + picked[0] + " 的渲染路径改成分增量刷新", status, picked, ["对齐", "回归"], null,
                now - i * 60_000, now - i * 30_000));
        }

        var entries = new List<GraphEntry>();
        for (var i = 0; i < Math.Min(ticketCount * 3, 120); i++)
        {
            var ticket = tickets[i % tickets.Count];
            entries.Add(new("e" + (i + 1).ToString("D4"), ticket.Id, ticket.ModuleIds[0],
                i % 4 == 0 ? "decision" : i % 4 == 1 ? "progress" : "message",
                i % 3 == 0 ? "agent" : i % 3 == 1 ? "human" : "system",
                i % 5 == 0 ? "第 " + i + " 轮：字宽与框线对齐已验证" : "第 " + i + " 轮进展汇报", null,
                now - i * 45_000));
        }

        var revisions = Enumerable.Range(0, 12).Select(i => new GraphRevision(1200 - i,
            i == 0 ? "当前工作区检查点" : "第 " + (1200 - i) + " 版：模块与关系更新", now - i * 3_600_000L)).ToArray();

        var runs = tickets.Take(4).Select((t, i) => new GraphRun("run" + i, t.Id, i % 2 == 0 ? "running" : "completed",
            null, i == 0 ? "正在执行验证" : null, now - i * 120_000, i % 2 == 0 ? null : now - i * 60_000)).ToArray();

        var snapshot = new GraphSnapshot("demo-project", "C:\\work\\demo", "演示项目图",
            "验证终端画布能否复刻 AutoDev Graph 工作台", "Active", 1200, false, list, relations, tickets,
            entries, revisions, runs);

        responsibilityCount = responsibilityCount < 0
            ? Math.Clamp(modules / 10, 2, 12)
            : Math.Max(1, responsibilityCount);
        return snapshot with { Organization = BuildOrganization(snapshot, responsibilityCount, random) };
    }

    private static GraphOrganizationSnapshot BuildOrganization(GraphSnapshot snapshot, int count, Random random)
    {
        var modules = snapshot.Modules.Select(m => m.Id).ToArray();
        var tickets = snapshot.Tickets.Select(t => t.Id).ToArray();
        var responsibilities = new List<GraphResponsibility>(count);
        for (var i = 0; i < count; i++)
        {
            var role = i == 0 ? GraphExecutionRole.ProjectLead
                : i <= Math.Max(1, count / 3) ? GraphExecutionRole.ScopeLead
                : GraphExecutionRole.Executor;
            // 把模組切片分給每個責任人，避免所有責任人指向同一批模組。
            var slice = modules.Skip(i * modules.Length / count).Take(Math.Max(1, modules.Length / count)).ToArray();
            responsibilities.Add(new("resp" + (i + 1), role, slice, tickets.Length > i ? tickets[i] : null));
        }

        var dependencies = new List<GraphWorkDependency>();
        for (var i = 1; i < tickets.Length; i += 2)
            dependencies.Add(new(tickets[i], tickets[i - 1]));

        var messages = responsibilities.Skip(1).Take(8).Select((r, i) => new GraphOrganizationMessage(i, "msg" + i,
            "resp1", new GraphMessageDraft(r.Id, false, i % 2 == 0 ? "progress" : "decision",
                "边缘消息 " + i, tickets.Length > i ? tickets[i] : null, r.ModuleIds.FirstOrDefault(), snapshot.Revision),
            i % 3 == 0 ? GraphMessageStatus.Applied : GraphMessageStatus.Received, null)
        {
            SentUtc = snapshot.Revisions[0].CreatedUtc - i * 30_000L
        }).ToArray();

        return new(snapshot.ProjectId, 7, responsibilities.ToArray(), dependencies.ToArray(), messages);
    }

    private static string Slug(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune) && rune.IsAscii) builder.Append(char.ToLowerInvariant((char)rune.Value));
            else if (rune.Value is >= 0x4e00 and <= 0x9fff) builder.Append(rune.ToString());
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "module" : slug;
    }
}
