namespace Fufucode.Fui.GraphDemo;

internal sealed record DemoRouteStats(int Edges, int BlockedEdges, int Crossings, int Overlaps, int Bends,
    int RoutedCells, int CandidateEvaluations, long ElapsedTicks)
{
    internal static readonly DemoRouteStats Empty = new(0, 0, 0, 0, 0, 0, 0, 0);
    internal double ElapsedMs => ElapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
}

internal sealed record DemoRouting(DemoScene Scene, DemoRouteStats Stats);

/// <summary>
/// 正交路由。APP 用三次貝茲曲線，終端只能畫格線，因此改成：
/// 對每條連線生成少量候選折線（L 形、Z 形、繞行 U 形、上下相鄰時走垂直），
/// 用「穿過節點 / 與已排連線交叉 / 同向重疊 / 轉彎 / 長度」加權評分取最優，
/// 排好一條就把佔用寫回網格，讓後面的連線自然避開。
/// 節點本身不阻擋畫布繪製，但路由結果不應穿過節點內部。
/// </summary>
internal sealed class GraphDemoRouter
{
    private const long BlockedCost = 1_000_000;
    private const int NearCost = 3;
    private const int CrossCost = 60;
    private const int OverlapCost = 12;
    private const int BendCost = 4;

    private readonly int _originX, _originY, _cols, _rows;
    private readonly bool[] _blocked;
    private readonly bool[] _near;
    private readonly int[] _usedHorizontal;
    private readonly int[] _usedVertical;
    private readonly List<CellPoint> _work = [];
    private readonly List<CellPoint> _best = [];
    private int _crossings, _overlaps, _bends, _cells, _candidates, _blockedEdges;
    private int _bfsBudget = 24;

    /// <summary>上一次 <see cref="RouteEdge"/> 的结果是否穿过了节点。</summary>
    private bool LastRouteBlocked { get; set; }

    private GraphDemoRouter(CellRect area)
    {
        _originX = area.X;
        _originY = area.Y;
        _cols = Math.Max(1, area.Cols);
        _rows = Math.Max(1, area.Rows);
        _blocked = new bool[_cols * _rows];
        _near = new bool[_cols * _rows];
        _usedHorizontal = new int[_cols * _rows];
        _usedVertical = new int[_cols * _rows];
    }

    internal static DemoRouting Route(DemoScene scene)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var router = new GraphDemoRouter(scene.Bounds.Inflate(4));
        router.MarkNodes(scene);
        var routed = new List<DemoEdge>(scene.Edges.Count);
        foreach (var edge in scene.Edges)
        {
            var route = router.RouteEdge(edge);
            routed.Add(edge with { Route = route, RouteBlocked = router.LastRouteBlocked });
        }
        stopwatch.Stop();
        return new DemoRouting(scene with { Edges = routed },
            new DemoRouteStats(routed.Count, router._blockedEdges, router._crossings, router._overlaps,
                router._bends, router._cells, router._candidates, stopwatch.ElapsedTicks));
    }

    private void MarkNodes(DemoScene scene)
    {
        foreach (var node in scene.Nodes)
        {
            var box = node.Bounds;
            for (var y = box.Y; y < box.Bottom; y++)
                for (var x = box.X; x < box.Right; x++)
                    if (Index(x, y) is var index and >= 0) _blocked[index] = true;
            // 緊貼節點的一圈只加輕微懲罰：連線可以貼邊通過，但優先走空場。
            for (var y = box.Y - 1; y <= box.Bottom; y++)
                for (var x = box.X - 1; x <= box.Right; x++)
                    if (Index(x, y) is var index and >= 0) _near[index] = true;
        }
    }

    private int Index(int x, int y)
    {
        var localX = x - _originX;
        var localY = y - _originY;
        return localX < 0 || localY < 0 || localX >= _cols || localY >= _rows ? -1 : localY * _cols + localX;
    }

    private IReadOnlyList<CellPoint> RouteEdge(DemoEdge edge)
    {
        LastRouteBlocked = false;
        if (edge.IsSelfLoop)
        {
            var loop = SelfLoop(edge);
            if (loop is not null) { Commit(loop); return loop; }
            return [new(edge.Source.CenterX, edge.Source.Y), new(edge.Target.CenterX, edge.Target.Y)];
        }

        var rightward = edge.Target.CenterX >= edge.Source.CenterX;
        var stacked = Math.Abs(edge.Target.CenterX - edge.Source.CenterX) <= 1 &&
            (edge.Target.Bottom <= edge.Source.Y + 1 || edge.Source.Bottom <= edge.Target.Y + 1);
        var start = stacked
            ? new CellPoint(edge.Source.CenterX, edge.Target.Bottom <= edge.Source.Y ? edge.Source.Y - 1 : edge.Source.Bottom)
            : new CellPoint(rightward ? edge.Source.Right : edge.Source.X - 1, edge.Source.CenterY);
        var end = stacked
            ? new CellPoint(edge.Target.CenterX, edge.Target.Bottom <= edge.Source.Y ? edge.Target.Bottom : edge.Target.Y - 1)
            : new CellPoint(rightward ? edge.Target.X - 1 : edge.Target.Right, edge.Target.CenterY);

        _best.Clear();
        long bestCost = long.MaxValue;
        void Consider(List<CellPoint> candidate)
        {
            if (candidate.Count < 2) return;
            _candidates++;
            var cost = Score(candidate, out _, out _, out _, out _);
            if (cost >= bestCost) return;
            bestCost = cost;
            _best.Clear();
            _best.AddRange(candidate);
        }

        // 1. 直線 / 單折：兩端同一列時最短。
        if (start.Y == end.Y) Consider([start, end]);

        // 2. Z 形：在兩端之間選一條垂直走廊。
        var midXs = new List<int>(6);
        if (rightward ? end.X > start.X : end.X < start.X)
        {
            midXs.Add((start.X + end.X) / 2);
            midXs.Add(rightward ? start.X + 2 : start.X - 2);
            midXs.Add(rightward ? end.X - 2 : end.X + 2);
        }
        foreach (var midX in midXs)
        {
            if (midX == start.X || midX == end.X) continue;
            Consider([start, new(midX, start.Y), new(midX, end.Y), end]);
        }

        // 3. L 形：先垂直再水平 / 先水平再垂直。
        Consider([start, new(start.X, end.Y), end]);
        Consider([start, new(end.X, start.Y), end]);

        // 4. 繞行：只有「短边」才允許繞到上下方空走廊；长边绕行会把整個畫布圈起来。
        var span = Math.Abs(end.X - start.X);
        var verticalGap = Math.Abs(end.Y - start.Y);
        if (span <= 40 && verticalGap <= 14)
        {
            var above = Math.Min(edge.Source.Y, edge.Target.Y) - 2;
            var below = Math.Max(edge.Source.Bottom, edge.Target.Bottom) + 1;
            foreach (var row in new[] { above, below })
            {
                Consider([start, new(start.X, row), new(end.X, row), end]);
                var outX = rightward ? start.X + 3 : start.X - 3;
                var inX = rightward ? end.X - 3 : end.X + 3;
                Consider([start, new(outX, start.Y), new(outX, row), new(inX, row), new(inX, end.Y), end]);
            }
        }

        // 5. 上下相鄰：直接垂直進入目標的上/下邊。
        if (stacked)
        {
            Consider([start, new(start.X, end.Y), end]);
            Consider([start, new(start.X, end.Y), new(end.X, end.Y), end]);
        }

        if (_best.Count == 0) _best.AddRange([start, new(start.X, end.Y), end]);
        var chosen = _best.ToArray();
        var finalCost = Score(chosen, out var blocked, out var crossings, out var overlaps, out var bends);
        _ = finalCost;
        if (blocked > 0)
        {
            // 最后一手 1：网格 BFS 找一条真正可行的正交路径（只在候选全部踩节点时才会跑）。
            if (_bfsBudget > 0 && BfsRoute(start, end) is { Count: >= 2 } grid)
            {
                _bfsBudget--;
                chosen = grid.ToArray();
                _ = Score(chosen, out blocked, out crossings, out overlaps, out bends);
            }
            else
            {
                // 最后一手 2：绕到路由区的外圈（外圈一定没有节点），仍不行才承认无解。
                var marginTop = _originY;
                var marginRight = _originX + _cols - 1;
                var escape = new[]
                {
                    new[] { start, new CellPoint(start.X, marginTop), new CellPoint(end.X, marginTop), end },
                    new[] { start, new CellPoint(marginRight, start.Y), new CellPoint(marginRight, end.Y), end },
                    new[]
                    {
                        start, new CellPoint(start.X, marginTop), new CellPoint(marginRight, marginTop),
                        new CellPoint(marginRight, end.Y), end
                    }
                };
                foreach (var candidate in escape)
                {
                    var cost = Score(candidate, out var candidateBlocked, out var candidateCrossings,
                        out var candidateOverlaps, out var candidateBends);
                    if (candidateBlocked >= blocked) continue;
                    chosen = candidate;
                    blocked = candidateBlocked;
                    crossings = candidateCrossings;
                    overlaps = candidateOverlaps;
                    bends = candidateBends;
                    _ = cost;
                    if (blocked == 0) break;
                }
            }
        }
        if (blocked > 0) _blockedEdges++;
        LastRouteBlocked = blocked > 0;
        _crossings += crossings;
        _overlaps += overlaps;
        _bends += bends;
        Commit(chosen);
        return chosen;
    }

    /// <summary>
    /// 候选折線全被節點挡住時的保底：在佔用網格上做 4 鄰域 BFS，取最短路再化簡成轉折點。
    /// 只在極少數連線上跑，成本有界（visited 上限 40 萬格）。
    /// </summary>
    private List<CellPoint>? BfsRoute(CellPoint start, CellPoint end)
    {
        var startIndex = Index(start.X, start.Y);
        var endIndex = Index(end.X, end.Y);
        if (startIndex < 0 || endIndex < 0) return null;
        var previous = new int[_cols * _rows];
        Array.Fill(previous, -1);
        var queue = new Queue<int>(256);
        previous[startIndex] = startIndex;
        queue.Enqueue(startIndex);
        var visited = 0;
        while (queue.Count > 0 && visited++ < 400_000)
        {
            var current = queue.Dequeue();
            if (current == endIndex) break;
            var cx = current % _cols;
            var cy = current / _cols;
            for (var direction = 0; direction < 4; direction++)
            {
                // cx / cy 已經是網格內的局部座標，不能再丟回 Index() 二次換算。
                var nx = cx + (direction == 0 ? 1 : direction == 1 ? -1 : 0);
                var ny = cy + (direction == 2 ? 1 : direction == 3 ? -1 : 0);
                if (nx < 0 || ny < 0 || nx >= _cols || ny >= _rows) continue;
                var index = ny * _cols + nx;
                if (previous[index] >= 0) continue;
                if (_blocked[index]) continue;
                previous[index] = current;
                queue.Enqueue(index);
            }
        }
        if (previous[endIndex] < 0) return null;
        var cells = new List<CellPoint>(64);
        for (var at = endIndex;; at = previous[at])
        {
            cells.Add(new CellPoint(at % _cols + _originX, at / _cols + _originY));
            if (at == startIndex) break;
        }
        cells.Reverse();
        // 化簡：只留轉折點，省掉逐格點位。
        var simplified = new List<CellPoint>(8) { cells[0] };
        for (var i = 1; i < cells.Count - 1; i++)
        {
            var previousDirection = (
                Math.Sign(cells[i].X - cells[i - 1].X), Math.Sign(cells[i].Y - cells[i - 1].Y));
            var nextDirection = (
                Math.Sign(cells[i + 1].X - cells[i].X), Math.Sign(cells[i + 1].Y - cells[i].Y));
            if (previousDirection != nextDirection) simplified.Add(cells[i]);
        }
        simplified.Add(cells[^1]);
        return simplified;
    }

    private CellPoint[]? SelfLoop(DemoEdge edge)    {
        var box = edge.Source;
        if (box.Rows < 2 || box.Cols < 6) return null;
        var left = box.X + 2;
        var right = box.X + box.Cols - 3;
        var top = box.Y - 1;
        var high = Math.Max(_originY, box.Y - 3);
        return
        [
            new(left, box.Y), new(left, high), new(right, high), new(right, box.Y)
        ];
    }

    private long Score(IReadOnlyList<CellPoint> path, out int blocked, out int crossings, out int overlaps, out int bends)
    {
        blocked = crossings = overlaps = bends = 0;
        long cost = 0;
        for (var i = 0; i < path.Count - 1; i++)
        {
            var from = path[i];
            var to = path[i + 1];
            var dx = Math.Sign(to.X - from.X);
            var dy = Math.Sign(to.Y - from.Y);
            if (dx != 0 && dy != 0)
            {
                // 折線只允許正交段；斜線不評分也不使用。
                return long.MaxValue / 2;
            }
            var horizontal = dy == 0;
            var x = from.X;
            var y = from.Y;
            while (x != to.X || y != to.Y)
            {
                x += dx;
                y += dy;
                var index = Index(x, y);
                if (index < 0)
                {
                    blocked++;
                    cost += BlockedCost;
                    continue;
                }
                if (_blocked[index])
                {
                    blocked++;
                    cost += BlockedCost;
                }
                else if (_near[index]) cost += NearCost;
                if (horizontal)
                {
                    cost += _usedHorizontal[index] * OverlapCost + _usedVertical[index] * CrossCost;
                    crossings += _usedVertical[index];
                    overlaps += _usedHorizontal[index];
                }
                else
                {
                    cost += _usedVertical[index] * OverlapCost + _usedHorizontal[index] * CrossCost;
                    crossings += _usedHorizontal[index];
                    overlaps += _usedVertical[index];
                }
                cost += 1;
            }
            if (i > 0)
            {
                var previousDx = Math.Sign(path[i].X - path[i - 1].X);
                var previousDy = Math.Sign(path[i].Y - path[i - 1].Y);
                if (previousDx != dx || previousDy != dy) { bends++; cost += BendCost; }
            }
        }
        return cost;
    }

    private void Commit(IReadOnlyList<CellPoint> path)
    {
        for (var i = 0; i < path.Count - 1; i++)
        {
            var from = path[i];
            var to = path[i + 1];
            var dx = Math.Sign(to.X - from.X);
            var dy = Math.Sign(to.Y - from.Y);
            var horizontal = dy == 0;
            var x = from.X;
            var y = from.Y;
            while (x != to.X || y != to.Y)
            {
                x += dx;
                y += dy;
                var index = Index(x, y);
                if (index < 0) continue;
                _cells++;
                if (horizontal) _usedHorizontal[index]++;
                else _usedVertical[index]++;
            }
            // 起點也要登記方向，交叉統計才不會把端點算成空白。
            var startIndex = Index(from.X, from.Y);
            if (startIndex >= 0) { if (horizontal) _usedHorizontal[startIndex]++; else _usedVertical[startIndex]++; }
        }
    }
}
