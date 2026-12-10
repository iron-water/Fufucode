using Fufucode.App.Abstractions.Graph;

namespace Fufucode.Fui.GraphDemo;

/// <summary>
/// 把 APP 的 <c>GraphSceneBuilder.Build</c>（src/Fufucode.App/Features/Graph/GraphPresentation.cs）
/// 移植到字元格座標。遞迴結構與展開規則保持一比一：
/// <list type="bullet">
/// <item>有子節點的模組展開成分組（受 depth 限制），否則成為節點；</item>
/// <item>葉子兄弟節點排兩欄，巢狀分組各自佔一整列；</item>
/// <item>關係端點被展開時，連線標記為 IsUpperLevel；範圍外端點生成 reference 節點。</item>
/// </list>
/// 差異只在根層打包：APP 用「依尺寸順流換列」，這裡用整數格位（<see cref="DemoLayoutStrategy"/>），
/// 這樣才有可比較的「新增/刪除後位移」數字。
/// </summary>
internal sealed class GraphDemoLayout(DemoLayoutStrategy strategy = DemoLayoutStrategy.Relayout)
{
    private const int RootColumns = 4;
    private readonly DemoLayoutStrategy _strategy = strategy;
    private readonly Dictionary<string, int> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _slotOwners = new();
    private readonly List<int> _columnWidths = [];
    private readonly List<int> _rowHeights = [];

    internal DemoLayoutStrategy Strategy => _strategy;
    internal int SlotCount => _slotOwners.Count;

    internal DemoScene Build(GraphSnapshot snapshot, IReadOnlyList<string>? scope, int depth, DemoLod lod)
    {
        var metrics = DemoMetrics.For(lod);
        var modules = snapshot.Modules.GroupBy(m => m.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var children = modules.Values.Where(m => m.ParentId != null && modules.ContainsKey(m.ParentId))
            .GroupBy(m => m.ParentId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var nodes = new List<DemoNode>();
        var groups = new List<DemoGroup>();
        var represented = new HashSet<string>(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        var roots = scope is { Count: > 0 }
            ? scope.Where(modules.ContainsKey).Select(id => modules[id]).ToList()
            : modules.Values.Where(m => m.ParentId == null || !modules.ContainsKey(m.ParentId)).ToList();
        if (scope is not { Count: > 0 })
        {
            // 損壞的環狀 ParentId 不能讓畫面卡死：不可達的模組也當根展示。
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            void Visit(string id)
            {
                if (!reachable.Add(id)) return;
                if (children.TryGetValue(id, out var nested)) foreach (var child in nested) Visit(child.Id);
            }
            foreach (var root in roots) Visit(root.Id);
            foreach (var module in modules.Values)
                if (!reachable.Contains(module.Id)) { roots.Add(module); Visit(module.Id); }
        }

        var maxDepth = Math.Clamp(depth, 0, Math.Max(1, modules.Count));

        // 先在原點排版每個根，得到相對座標與尺寸，再統一搬到格位上。
        var placements = new List<(GraphModule Root, CellRect Size, int NodeStart, int NodeEnd, int GroupStart, int GroupEnd)>();
        foreach (var root in roots)
        {
            var nodeStart = nodes.Count;
            var groupStart = groups.Count;
            var size = Layout(root, maxDepth, 0, 0, new HashSet<string>(StringComparer.Ordinal));
            if (size.IsEmpty) continue;
            placements.Add((root, size, nodeStart, nodes.Count, groupStart, groups.Count));
        }

        Place(placements, lod, metrics, nodes, groups);

        // reference 節點：關係端點在目前範圍外時補在右側，保留 authority 的原始 id。
        var endpoint = new Dictionary<string, CellRect>(StringComparer.Ordinal);
        foreach (var node in nodes) endpoint[node.Module.Id] = node.Bounds;
        foreach (var group in groups) endpoint[group.Module.Id] = group.Bounds;
        var visible = endpoint.Keys.ToHashSet(StringComparer.Ordinal);
        var relevant = snapshot.Relations
            .Where(r => visible.Contains(r.SourceId) || visible.Contains(r.TargetId)).ToArray();
        CellRect ReferenceArea()
        {
            if (endpoint.Count == 0) return new CellRect(0, 0, 24, 1);
            return endpoint.Values.Aggregate(CellRect.Empty, (current, box) => current.Union(box));
        }
        var area = ReferenceArea();
        var referenceX = area.Right + metrics.Gap + 2;
        var referenceY = area.Y;
        foreach (var module in relevant.SelectMany(r => new[] { r.SourceId, r.TargetId }).Distinct(StringComparer.Ordinal)
                     .Where(id => !endpoint.ContainsKey(id)).Select(id => modules.GetValueOrDefault(id))
                     .Where(m => m is not null).Cast<GraphModule>())
        {
            var reference = new CellRect(referenceX + 1, referenceY, metrics.NodeCols, metrics.NodeRows);
            nodes.Add(new DemoNode(module, reference, true));
            endpoint[module.Id] = reference;
            referenceY += metrics.NodeRows + 1;
        }

        var edges = relevant.Where(r => endpoint.ContainsKey(r.SourceId) && endpoint.ContainsKey(r.TargetId))
            .Select((relation, index) => new DemoEdge(relation, endpoint[relation.SourceId], endpoint[relation.TargetId],
                expanded.Contains(relation.SourceId) || expanded.Contains(relation.TargetId), [],
                DemoLabels.RelationKind(relation.Kind) + (string.IsNullOrWhiteSpace(relation.Label) ? "" : " · " + relation.Label),
                index))
            .ToArray();

        var bounds = nodes.Select(n => n.Bounds).Concat(groups.Select(g => g.Bounds))
            .Aggregate(CellRect.Empty, (current, box) => current.Union(box));
        if (bounds.IsEmpty) bounds = new CellRect(0, 0, Math.Max(8, metrics.NodeCols), Math.Max(1, metrics.NodeRows));
        return new DemoScene(nodes, groups, edges, bounds.Inflate(1), lod);

        CellRect Layout(GraphModule module, int remaining, int x, int y, HashSet<string> path)
        {
            if (represented.Contains(module.Id) || expanded.Contains(module.Id)) return CellRect.Empty;
            if (!path.Add(module.Id) || remaining <= 0 || !children.TryGetValue(module.Id, out var nested) || nested.Length == 0)
            {
                represented.Add(module.Id);
                nodes.Add(new DemoNode(module, new CellRect(x, y, metrics.NodeCols, metrics.NodeRows), false));
                return new CellRect(x, y, metrics.NodeCols, metrics.NodeRows);
            }
            expanded.Add(module.Id);
            var start = groups.Count;
            groups.Add(new DemoGroup(module, CellRect.Empty));
            var width = Math.Max(metrics.NodeCols + 2 * metrics.GroupPad, TitleWidth(module.Name) + 4);
            var contentRows = 0;
            var rowHeight = 0;
            // 葉子兄弟排兩欄；巢狀分組維持自己的邊界，各自一列。
            var leafGrid = remaining == 1 || nested.All(m => !children.ContainsKey(m.Id));
            for (var i = 0; i < nested.Length; i++)
            {
                var column = leafGrid ? i % 2 : 0;
                var childX = x + metrics.GroupPad + column * (metrics.NodeCols + metrics.Gap);
                var childY = y + metrics.GroupHeaderRows + contentRows;
                var size = Layout(nested[i], remaining - 1, childX, childY,
                    new HashSet<string>(path, StringComparer.Ordinal));
                if (size.IsEmpty) continue;
                rowHeight = Math.Max(rowHeight, size.Rows);
                width = Math.Max(width, metrics.GroupPad + column * (metrics.NodeCols + metrics.Gap) + size.Cols +
                    metrics.GroupPad);
                if (!leafGrid || column == 1 || i == nested.Length - 1)
                {
                    contentRows += rowHeight + 1;
                    rowHeight = 0;
                }
            }
            if (contentRows > 0) contentRows--; // 最後一列不需要尾隨間隔
            var groupBounds = new CellRect(x, y, width, metrics.GroupHeaderRows + Math.Max(metrics.NodeRows, contentRows) + 1);
            groups[start] = new DemoGroup(module, groupBounds);
            return groupBounds;
        }

        int TitleWidth(string name) => TerminalText.Width(name) + 2;
    }

    private void Place(List<(GraphModule Root, CellRect Size, int NodeStart, int NodeEnd, int GroupStart, int GroupEnd)> placements,
        DemoLod lod, DemoMetrics metrics, List<DemoNode> nodes, List<DemoGroup> groups)
    {
        if (placements.Count == 0) return;
        if (_strategy == DemoLayoutStrategy.Relayout)
        {
            var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(placements.Count)), 1, RootColumns);
            var column = 0;
            var x = 1;
            var y = 1;
            var rowHeight = 0;
            foreach (var placement in placements)
            {
                Shift(placement, placement.Size.X, placement.Size.Y, x, y, nodes, groups);
                rowHeight = Math.Max(rowHeight, placement.Size.Rows);
                x += placement.Size.Cols + metrics.Gap;
                if (++column == columns)
                {
                    column = 0;
                    x = 1;
                    y += rowHeight + metrics.Gap;
                    rowHeight = 0;
                }
            }
            return;
        }

        // Anchored：模組 id 綁定固定格位；欄寬/列高只增不減，既有根模組永遠不會被別人擠走。
        foreach (var placement in placements)
        {
            var slot = AcquireSlot(placement.Root.Id);
            var column = slot % RootColumns;
            var row = slot / RootColumns;
            EnsureGeometry(row, column, placement.Size);
            var x = 1 + _columnWidths.Take(column).Sum();
            var y = 1 + _rowHeights.Take(row).Sum();
            Shift(placement, 0, 0, x, y, nodes, groups);
        }

        int AcquireSlot(string id)
        {
            if (_slots.TryGetValue(id, out var existing)) return existing;
            var slot = 0;
            while (_slotOwners.ContainsKey(slot)) slot++;
            _slots[id] = slot;
            _slotOwners[slot] = id;
            return slot;
        }

        void EnsureGeometry(int row, int column, CellRect size)
        {
            while (_columnWidths.Count <= column) _columnWidths.Add(0);
            while (_rowHeights.Count <= row) _rowHeights.Add(0);
            _columnWidths[column] = Math.Max(_columnWidths[column], size.Cols + metrics.Gap);
            _rowHeights[row] = Math.Max(_rowHeights[row], size.Rows + 1);
        }
    }

    /// <summary>把相對座標的節點與分組整體位移，delta 由 <paramref name="fromX"/>/<paramref name="fromY"/> 與目標原點決定。</summary>
    private static void Shift((GraphModule Root, CellRect Size, int NodeStart, int NodeEnd, int GroupStart, int GroupEnd) placement,
        int fromX, int fromY, int toX, int toY, List<DemoNode> nodes, List<DemoGroup> groups)
    {
        var dx = toX - fromX;
        var dy = toY - fromY;
        if (dx == 0 && dy == 0) return;
        for (var i = placement.NodeStart; i < placement.NodeEnd; i++)
            nodes[i] = nodes[i] with { Bounds = Offset(nodes[i].Bounds, dx, dy) };
        for (var i = placement.GroupStart; i < placement.GroupEnd; i++)
            groups[i] = groups[i] with { Bounds = Offset(groups[i].Bounds, dx, dy) };
    }

    private static CellRect Offset(CellRect rect, int dx, int dy) => new(rect.X + dx, rect.Y + dy, rect.Cols, rect.Rows);

    /// <summary>釋放已消失模組的格位（Anchored 策略下刪除模組時保留空洞，不重排別人）。</summary>
    internal void Forget(ISet<string> liveModuleIds)
    {
        foreach (var (id, slot) in _slots.Where(pair => !liveModuleIds.Contains(pair.Key)).ToArray())
        {
            _slots.Remove(id);
            _slotOwners.Remove(slot);
        }
    }
}
