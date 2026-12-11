using FuFuCode.App.Abstractions.Graph;

namespace FuFuCode.Fui.GraphDemo;

// 字元格座標：1 格 = 1 個終端字元單元。世界座標與螢幕座標都用它，
// 平移就是整數格位移，不需要 APP 那套 double/DPI 換算。
internal readonly record struct CellPoint(int X, int Y);

internal readonly record struct CellRect(int X, int Y, int Cols, int Rows)
{
    internal static readonly CellRect Empty = new(0, 0, 0, 0);
    internal int Right => X + Cols;
    internal int Bottom => Y + Rows;
    internal int CenterX => X + Cols / 2;
    internal int CenterY => Y + Rows / 2;
    internal bool IsEmpty => Cols <= 0 || Rows <= 0;
    internal bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;
    internal bool Intersects(CellRect other) =>
        X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
    internal CellRect Inflate(int n) => new(X - n, Y - n, Cols + 2 * n, Rows + 2 * n);
    internal CellRect Union(CellRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var x = Math.Min(X, other.X);
        var y = Math.Min(Y, other.Y);
        return new(x, y, Math.Max(Right, other.Right) - x, Math.Max(Bottom, other.Bottom) - y);
    }
    internal CellRect Intersect(CellRect other)
    {
        var x = Math.Max(X, other.X);
        var y = Math.Max(Y, other.Y);
        var r = Math.Min(Right, other.Right);
        var b = Math.Min(Bottom, other.Bottom);
        return r <= x || b <= y ? Empty : new(x, y, r - x, b - y);
    }
}

/// <summary>
/// 終端無法連續縮放，改用 4 級語義縮放（LOD）。級別同時決定節點尺寸與繪製內容，
/// 因此背景排版也必須按級別重算（見 GraphDemoLayout）。
/// </summary>
internal enum DemoLod
{
    Far = 0,
    Compact = 1,
    Near = 2,
    Detail = 3
}

/// <summary>一個 LOD 的排版度量，單位是字元格。</summary>
internal readonly record struct DemoMetrics(int NodeCols, int NodeRows, int Gap, int GroupPad, int GroupHeaderRows)
{
    //   遠：1 格狀態點；中：單行 [名稱 ●]；近：多行框；詳：多行框 + 來源路徑與關係數。
    internal static DemoMetrics For(DemoLod lod) => lod switch
    {
        DemoLod.Far => new(1, 1, 2, 1, 1),
        DemoLod.Compact => new(18, 1, 2, 1, 1),
        DemoLod.Near => new(28, 5, 3, 1, 2),
        _ => new(36, 8, 4, 1, 2)
    };
}

internal enum DemoLayoutStrategy
{
    /// <summary>照抄 APP 的 GraphSceneBuilder：每次從頭排版。</summary>
    Relayout,
    /// <summary>根模組釘在穩定格位上，新模組填空位，刪除只留下空洞。</summary>
    Anchored
}

internal sealed record DemoNode(GraphModule Module, CellRect Bounds, bool IsReference);

internal sealed record DemoGroup(GraphModule Module, CellRect Bounds)
{
    /// <summary>標題列是分組的可命中區域（與 APP 一致）。</summary>
    internal CellRect Header => new(Bounds.X, Bounds.Y, Bounds.Cols, Math.Min(2, Bounds.Rows));
}

/// <summary>
/// 連線。Route 為正交折線（世界座標，含兩端箭頭前一格）；IsUpperLevel 表示端點之一被展開成分組。
/// </summary>
internal sealed record DemoEdge(GraphRelation Relation, CellRect Source, CellRect Target, bool IsUpperLevel,
    IReadOnlyList<CellPoint> Route, string Label, int Index)
{
    internal bool IsSelfLoop => Relation.SourceId == Relation.TargetId;

    /// <summary>路由找不到完全避障的路径时置位（此时连线会被节点覆盖，统计里也会计数）。</summary>
    internal bool RouteBlocked { get; init; }
}

internal sealed record DemoScene(IReadOnlyList<DemoNode> Nodes, IReadOnlyList<DemoGroup> Groups,
    IReadOnlyList<DemoEdge> Edges, CellRect Bounds, DemoLod Lod)
{
    internal static readonly DemoScene Empty = new([], [], [], new CellRect(0, 0, 40, 10), DemoLod.Near);

    internal int Columns => Nodes.Count + Groups.Count;

    /// <summary>命中測試：節點優先（與 APP 的 GraphScene.Hit 同序），然後是分組標題列。</summary>
    internal string? Hit(int x, int y)
    {
        for (var i = Nodes.Count - 1; i >= 0; i--)
            if (Nodes[i].Bounds.Contains(x, y)) return Nodes[i].Module.Id;
        for (var i = Groups.Count - 1; i >= 0; i--)
            if (Groups[i].Header.Contains(x, y)) return Groups[i].Module.Id;
        return null;
    }

    internal CellRect? FindBounds(string id)
    {
        foreach (var node in Nodes) if (node.Module.Id == id) return node.Bounds;
        foreach (var group in Groups) if (group.Module.Id == id) return group.Bounds;
        return null;
    }

    internal bool HasChildren(string id) => Groups.Any(g => g.Module.Id == id) ||
        Nodes.Any(n => n.Module.ParentId == id);
}

/// <summary>
/// 模組活動狀態。來源：src/FuFuCode.App/Features/Graph/GraphPresentation.cs 的
/// GraphActivityKind / GraphModuleActivity —— 該檔在 App 程式集內且引用 Avalonia，
/// 因此這裡按原語義複製一份最小實作（不改判定規則）。
/// </summary>
internal enum DemoActivityKind
{
    Running,
    Attention
}

internal sealed record DemoActivity(DemoActivityKind Kind, int Count, string Detail)
{
    internal string Label => (Kind == DemoActivityKind.Attention ? "待处理" : "运行中") + (Count > 1 ? " " + Count : "");

    private static readonly HashSet<string> RunningStatus = new(StringComparer.Ordinal)
    { "running", "Running", "Active", "stopping", "StopRequested" };

    private static readonly HashSet<string> AttentionStatus = new(StringComparer.Ordinal)
    {
        "completed", "Review", "blocked", "failed", "Failed", "Interrupted", "NeedsReconciliation",
        "ReplanRequired", "WaitingPerson", "Proposed", "NeedsPurpose"
    };

    internal static Dictionary<string, DemoActivity> Build(GraphSnapshot snapshot)
    {
        var result = new Dictionary<string, DemoActivity>(StringComparer.Ordinal);
        foreach (var group in snapshot.Tickets
                     .SelectMany(ticket => ticket.ModuleIds.Distinct(StringComparer.Ordinal).Select(id => (id, ticket)))
                     .GroupBy(pair => pair.id, pair => pair.ticket, StringComparer.Ordinal))
        {
            var attention = group.Where(t => AttentionStatus.Contains(t.Status)).ToArray();
            var running = group.Where(t => RunningStatus.Contains(t.Status)).ToArray();
            var relevant = attention.Length > 0 ? attention : running;
            if (relevant.Length == 0) continue;
            result[group.Key] = new(attention.Length > 0 ? DemoActivityKind.Attention : DemoActivityKind.Running,
                relevant.Length, string.Join(Environment.NewLine,
                    relevant.Select(t => DemoLabels.Status(t.Status) + " · " + t.Title)));
        }
        return result;
    }
}

internal sealed record DemoCrumb(string? Id, string Name);

/// <summary>
/// 標籤。來源：src/FuFuCode.App/Features/Graph/GraphPresentation.cs 的 GraphLabels（同樣因為 Avalonia 依賴而複製）。
/// </summary>
internal static class DemoLabels
{
    internal static string RelationKind(string kind) => kind switch
    {
        "dependency" => "依赖", "dataflow" or "data-flow" or "data_flow" => "数据流",
        "ProjectReference" => "项目引用", "Import" => "导入", "Compile" => "编译引用", _ => kind
    };

    internal static string Status(string status) => status switch
    {
        "open" or "pending" => "待处理", "running" => "运行中", "completed" => "待验收",
        "accepted" => "已验收", "vetoed" => "已否决", "failed" => "失败", "stopped" => "已停止",
        "blocked" => "阻塞", "Running" => "运行中", "Review" => "待验收", "WaitingPerson" => "等待处理",
        "NeedsPurpose" => "待设置目的", "Proposed" => "待授权", "Failed" => "失败", _ => status
    };

    internal static string ModuleSummary(string summary) => summary.StartsWith("Directory:", StringComparison.Ordinal)
        ? "目录：" + summary[10..].TrimStart()
        : summary.StartsWith("File:", StringComparison.Ordinal) ? "文件：" + summary[5..].TrimStart() : summary;

    internal static string Time(long utc)
    {
        try { return DateTimeOffset.FromUnixTimeMilliseconds(utc).ToLocalTime().ToString("MM-dd HH:mm"); }
        catch (ArgumentOutOfRangeException) { return utc.ToString(); }
    }
}
