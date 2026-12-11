using FuFuCode.App.Abstractions.Graph;

namespace FuFuCode.Fui.GraphDemo;

internal sealed record GraphDemoOptions
{
    internal int Modules { get; init; } = 200;
    internal int Seed { get; init; } = 42;
    internal int Relations { get; init; } = -1;
    internal int Tickets { get; init; } = -1;
    internal int Responsibilities { get; init; } = -1;
    internal int Depth { get; init; } = 3;
    internal DemoLod Lod { get; init; } = DemoLod.Near;
    internal DemoLayoutStrategy Strategy { get; init; } = DemoLayoutStrategy.Relayout;
    internal int UpdatesPerSecond { get; init; } = 20;
    internal bool Live { get; init; } = true;
    internal bool Organization { get; init; }
    internal int Cols { get; init; }
    internal int Rows { get; init; }
}

internal sealed record DemoChrome(int Cols, int Rows, bool Narrow, CellRect Toolbar, CellRect Status, CellRect Tabs,
    CellRect Canvas, CellRect Left, CellRect Right, CellRect Bottom)
{
    internal bool ShowsCanvas => !Canvas.IsEmpty;
    internal bool ShowsLeft => !Left.IsEmpty;
    internal bool ShowsRight => !Right.IsEmpty;
    internal bool ShowsBottom => !Bottom.IsEmpty;
}

/// <summary>
/// Demo 的全部狀態與互動規則。刻意不依賴終端：真實終端與 headless 量測/回放
/// 餵同一組 <see cref="ConsoleKeyInfo"/> / <see cref="MouseEvent"/>，走同一條狀態機。
/// </summary>
internal sealed class GraphDemoApp
{
    /// <summary>工具列的麵包屑起始欄位（與 <see cref="TryCrumbAt"/> 共用）。</summary>
    internal const int CrumbStart = 12;

    private const int LeftWidth = 26;
    private const int RightWidth = 34;
    private const int BottomRows = 8;
    private const int NarrowThreshold = 100;

    private readonly GraphDemoOptions _options;
    private GraphDemoLayout _layout;
    private readonly DemoScene?[] _scenes = new DemoScene?[4];
    private readonly DemoRouteStats[] _routeStats = new DemoRouteStats[4];
    private readonly List<DemoCrumb> _crumbs = [];
    private readonly HashSet<string> _selection = new(StringComparer.Ordinal);
    private readonly List<(string Id, int X, int Y)> _displacementSamples = [];
    private readonly Random _random;
    private GraphSnapshot _snapshot;
    private Dictionary<string, DemoActivity> _activity;
    private int _seed;
    private long _liveDue;
    private int _cols;
    private int _rows;
    private bool _showLeft = true, _showRight = true, _showBottom = true, _showMinimap = true;
    private bool _listMode, _organization, _help, _diffRepaint = true, _live, _focusMode;
    private int _narrowPage;
    private string? _hoverId, _focusedId, _lastClickId;
    private long _lastClickMs = long.MinValue;
    private int _panX, _panY;
    private bool _panning, _marqueeing;
    private CellPoint _dragOrigin, _dragCurrent;
    private int _panStartX, _panStartY;

    internal GraphDemoApp(GraphDemoOptions options)
    {
        _options = options;
        _layout = new GraphDemoLayout(options.Strategy);
        _seed = options.Seed;
        _random = new Random(options.Seed ^ 0x5f3a);
        _live = options.Live;
        _organization = options.Organization;
        Lod = options.Lod;
        _snapshot = GraphDemoData.Build(options.Modules, options.Seed, options.Relations, options.Tickets,
            options.Responsibilities, options.Depth);
        _activity = DemoActivity.Build(_snapshot);
        _crumbs.Add(new DemoCrumb(null, _snapshot.Title));
        _cols = options.Cols > 0 ? options.Cols : 120;
        _rows = options.Rows > 0 ? options.Rows : 32;
        RecomputeChrome();
    }

    internal GraphSnapshot Snapshot => _snapshot;
    internal Dictionary<string, DemoActivity> Activity => _activity;
    internal DemoLayoutStrategy Strategy => _layout.Strategy;
    internal DemoLod Lod { get; private set; }
    internal int PanX => _panX;
    internal int PanY => _panY;
    internal IReadOnlyCollection<string> Selection => _selection;
    internal string? FocusedId => _focusedId;
    internal string? HoverId => _hoverId;
    internal bool ListMode => _listMode;
    internal bool OrganizationMode => _organization;
    internal bool HelpVisible => _help;
    internal bool DiffRepaint => _diffRepaint;
    internal bool Live => _live;
    internal bool FocusMode => _focusMode;
    internal int NarrowPage => _narrowPage;
    internal bool ShowMinimap => _showMinimap;
    internal bool ShowLeft => _showLeft;
    internal bool ShowRight => _showRight;
    internal bool ShowBottom => _showBottom;
    internal IReadOnlyList<DemoCrumb> Crumbs => _crumbs;
    internal DemoChrome Chrome { get; private set; } = null!;
    internal DemoRouteStats RouteStats { get; private set; } = DemoRouteStats.Empty;
    internal (bool Active, CellPoint Start, CellPoint End) Marquee => (_marqueeing, _dragOrigin, _dragCurrent);

    // ── 量測欄位（狀態列與 headless 量測共用） ─────────────────────────────
    internal long FrameCount { get; private set; }
    internal long UpdateCount { get; private set; }
    internal int LastBytes { get; set; }
    internal int LastChangedCells { get; set; }
    internal double LastBuildMs { get; set; }
    internal double LastDiffMs { get; set; }
    internal double LastLayoutMs { get; private set; }
    internal double LastRouteMs { get; private set; }
    internal double AverageDisplacement { get; private set; }
    internal double MaxDisplacement { get; private set; }
    internal int DisplacementSamples { get; private set; }
    internal int NodeCount => Scene.Nodes.Count;
    internal int EdgeCount => Scene.Edges.Count;
    internal int GroupCount => Scene.Groups.Count;
    internal bool SceneChanged { get; private set; } = true;
    internal int UpdateRate => _options.UpdatesPerSecond;
    internal int HiddenEdgeLabels { get; set; }
    internal int HiddenEdges { get; private set; }
    internal double LastFps { get; private set; }
    internal string SiteLabel => "排版 " + (Strategy == DemoLayoutStrategy.Anchored ? "稳定" : "重排");
    internal bool MinimapVisible => _showMinimap && Chrome.ShowsCanvas && !Chrome.Canvas.IsEmpty &&
        Chrome.Canvas.Cols >= 40 && Chrome.Canvas.Rows >= 12 && !_organization;
    private readonly Queue<long> _paintTimestamps = new();

    internal DemoScene Scene
    {
        get
        {
            var index = (int)Lod;
            if (_scenes[index] is not { } cached) BuildScene(Lod);
            RouteStats = _routeStats[index];
            return _scenes[index]!;
        }
    }

    private DemoScene BuildScene(DemoLod lod)
    {
        var index = (int)lod;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var scene = _layout.Build(_snapshot, Scope(), _options.Depth, lod);
        LastLayoutMs = stopwatch.Elapsed.TotalMilliseconds;
        scene = ApplyEdgeBudget(scene, lod);
        stopwatch.Restart();
        var routing = GraphDemoRouter.Route(scene);
        LastRouteMs = stopwatch.Elapsed.TotalMilliseconds;
        _scenes[index] = routing.Scene;
        _routeStats[index] = routing.Stats;
        return routing.Scene;
    }

    /// <summary>
    /// 连线预算。终端一个字符就是一格，同一平面上叠几百条线会变成噪声（APP 靠贝塞尔曲线与半透明缓解），
    /// 因此按「越短越先画」限制条数，并记录被隐藏的条数。远景/中景不画连线。
    /// </summary>
    private DemoScene ApplyEdgeBudget(DemoScene scene, DemoLod lod)
    {
        var total = scene.Edges.Count;
        var budget = lod switch
        {
            DemoLod.Far => 0,
            DemoLod.Compact => 40,
            _ => Math.Max(40, Chrome.Canvas.Cols * Chrome.Canvas.Rows / 40)
        };
        if (budget <= 0 || total == 0)
        {
            HiddenEdges = total;
            return scene with { Edges = [] };
        }
        if (total <= budget)
        {
            HiddenEdges = 0;
            return scene;
        }
        // 距离上限：超过 4 个节点宽度的连线在文本里就是噪声（全局关系靠属性面板与 minimap 读）。
        var metrics = DemoMetrics.For(lod);
        var cap = (metrics.NodeCols + metrics.Gap) * (lod == DemoLod.Compact ? 6 : 4);
        int Distance(DemoEdge edge) =>
            Math.Abs(edge.Source.CenterX - edge.Target.CenterX) + Math.Abs(edge.Source.CenterY - edge.Target.CenterY);
        var eligible = scene.Edges.Where(edge => Distance(edge) <= cap).ToArray();
        var kept = eligible
            .OrderBy(Distance)
            .ThenBy(edge => edge.Index)
            .Take(budget)
            .OrderBy(edge => edge.Index)
            .ToArray();
        HiddenEdges = total - kept.Length;
        return scene with { Edges = kept };
    }

    internal DemoRouteStats CurrentRouteStats => _routeStats[(int)Lod];

    internal string Breadcrumb
    {
        get
        {
            var parts = new List<string>();
            foreach (var crumb in _crumbs) parts.Add(crumb.Name);
            if (_organization) parts.Add("责任视图");
            return string.Join(" › ", parts);
        }
    }

    internal void SetViewport(int cols, int rows)
    {
        if (cols == _cols && rows == _rows) return;
        _cols = Math.Max(20, cols);
        _rows = Math.Max(8, rows);
        RecomputeChrome();
        ClampPan();
        SceneChanged = true;
    }

    internal void Invalidate()
    {
        Array.Clear(_scenes);
        Array.Clear(_routeStats);
        _depths = null;
        SceneChanged = true;
    }

    /// <summary>目前範圍（鑽入分組後的 id 鏈）。null 表示根範圍。</summary>
    internal IReadOnlyList<string>? Scope()
    {
        if (_organization) return [];
        var ids = _crumbs.Skip(1).Select(c => c.Id).Where(id => id is not null).Select(id => id!).ToArray();
        return ids.Length == 0 ? null : ids;
    }

    internal DemoActivity? ActivityOf(string id) => _activity.GetValueOrDefault(id);

    private Dictionary<string, int>? _depths;

    /// <summary>模組在樹中的深度（根 = 0），給巢狀分組的視覺降級用。</summary>
    internal int DepthOf(string moduleId)
    {
        if (_depths is null)
        {
            _depths = new Dictionary<string, int>(StringComparer.Ordinal);
            var byId = _snapshot.Modules.GroupBy(m => m.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var module in _snapshot.Modules)
            {
                var depth = 0;
                var current = module;
                for (var guard = 0; guard < 64 && current.ParentId is { } parent && byId.TryGetValue(parent, out var up); guard++)
                {
                    depth++;
                    current = up;
                }
                _depths[module.Id] = depth;
            }
        }
        return _depths.GetValueOrDefault(moduleId);
    }

    /// <summary>缩放到指定级别（与 <see cref="Zoom"/> 同一条重定位路径）。</summary>
    internal void SetLod(DemoLod lod)
    {
        if (lod == Lod) return;
        Zoom((int)lod - (int)Lod);
    }

    /// <summary>把整张场景置中到画布（fit 的最后一步也走这里）。</summary>
    internal void CenterView()
    {
        if (_organization)
        {
            // 责任视图自己有一套版面，从左上角开始看最清楚。
            _panX = 1;
            _panY = 1;
            SceneChanged = true;
            return;
        }
        var scene = Scene;
        var canvas = Chrome.Canvas;
        _panX = scene.Bounds.X - (canvas.Cols - scene.Bounds.Cols) / 2;
        _panY = scene.Bounds.Y - (canvas.Rows - scene.Bounds.Rows) / 2;
        ClampPan();
        SceneChanged = true;
    }

    internal int CurrentLayoutSlotCount => _layout.SlotCount;

    internal void Fit()
    {
        var canvas = Chrome.Canvas;
        if (canvas.IsEmpty) return;
        // 規則：fit 取「能整張塞進畫布」的最大 LOD（資訊最多的那一級），然後置中。
        for (var level = 3; level >= 0; level--)
        {
            var candidate = SceneAt((DemoLod)level);
            if (candidate.Bounds.Cols <= canvas.Cols && candidate.Bounds.Rows <= canvas.Rows)
            {
                Lod = (DemoLod)level;
                CenterView();
                return;
            }
        }
        Lod = DemoLod.Far;
        var far = SceneAt(DemoLod.Far);
        _panX = far.Bounds.X;
        _panY = far.Bounds.Y;
        SceneChanged = true;
    }

    private DemoScene SceneAt(DemoLod lod)
    {
        var index = (int)lod;
        return _scenes[index] ?? BuildScene(lod);
    }

    /// <summary>縮放：換 LOD 後把原本畫面中心的世界座標留在中心，避免畫面跳走。</summary>
    internal void Zoom(int delta)
    {
        var next = Math.Clamp((int)Lod + delta, 0, 3);
        if (next == (int)Lod) return;
        var canvas = Chrome.Canvas;
        var anchorX = _panX + canvas.Cols / 2;
        var anchorY = _panY + canvas.Rows / 2;
        Lod = (DemoLod)next;
        var scene = Scene;
        // 換級後世界尺度變了，用「原中心在本級排版中的相對位置」重新置中。
        _panX = scene.Bounds.X + Math.Clamp(anchorX - scene.Bounds.X, 0, Math.Max(0, scene.Bounds.Cols - canvas.Cols)) -
            canvas.Cols / 2;
        _panY = scene.Bounds.Y + Math.Clamp(anchorY - scene.Bounds.Y, 0, Math.Max(0, scene.Bounds.Rows - canvas.Rows)) -
            canvas.Rows / 2;
        ClampPan();
        SceneChanged = true;
    }

    internal void Pan(int dx, int dy)
    {
        _panX += dx;
        _panY += dy;
        ClampPan();
        SceneChanged = true;
    }

    private void ClampPan()
    {
        var scene = Scene;
        var canvas = Chrome.Canvas;
        var margin = 4;
        _panX = Math.Clamp(_panX, scene.Bounds.X - canvas.Cols + margin, scene.Bounds.Right - margin);
        _panY = Math.Clamp(_panY, scene.Bounds.Y - canvas.Rows + margin, scene.Bounds.Bottom - margin);
    }

    #region 輸入

    internal bool Key(ConsoleKeyInfo key)
    {
        if (_help)
        {
            _help = false;
            return true;
        }
        var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (control && key.Key == ConsoleKey.C) return false;
        if (key.Key == ConsoleKey.F1 || key.KeyChar == '?') { _help = true; return true; }
        if (key.Key == ConsoleKey.Escape)
        {
            // 依 FUI 慣例：先關閉、清除，最後才是退出。
            if (_focusMode) { _focusMode = false; return true; }
            if (_selection.Count > 0) { _selection.Clear(); return true; }
            if (_listMode) { _listMode = false; return true; }
            if (_organization) { _organization = false; Invalidate(); return true; }
            if (_crumbs.Count > 1) { PopScope(); return true; }
            return false;
        }
        if (key.Key == ConsoleKey.Tab)
        {
            _focusMode = !_focusMode;
            if (_focusMode && _focusedId is null) _focusedId = Scene.Nodes.FirstOrDefault()?.Module.Id;
            return true;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            var target = _focusedId ?? _selection.FirstOrDefault();
            if (target is not null) Enter(target);
            return true;
        }
        if (key.Key is ConsoleKey.Backspace) { if (_crumbs.Count > 1) PopScope(); return true; }

        switch (char.ToLowerInvariant(key.KeyChar))
        {
            case 'h': Pan(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -8 : -1, 0); return true;
            case 'j': Pan(0, key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? 8 : 1); return true;
            case 'k': Pan(0, key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -8 : -1); return true;
            case 'l': Pan(key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? 8 : 1, 0); return true;
            case '+': case '=': Zoom(1); return true;
            case '-': case '_': Zoom(-1); return true;
            case 'f': Fit(); return true;
            case 'v': _listMode = !_listMode; return true;
            case 'm': _showMinimap = !_showMinimap; return true;
            case 'o':
                _organization = !_organization;
                Invalidate();
                if (_organization) CenterView();
                else Fit();
                return true;
            case 'x': _live = !_live; _liveDue = 0; return true;
            case 'd': _diffRepaint = !_diffRepaint; SceneChanged = true; return true;
            case 't':
                // 切換排版策略，並立刻用「插入一個模組」量測位移，讓穩定性差異看得見。
                ToggleStrategy();
                InsertModule();
                return true;
            case 'i': InsertModule(); return true;
            case 'u': RemoveModule(); return true;
            case 's':
                if (_focusedId is { } focused)
                {
                    if (!_selection.Remove(focused)) _selection.Add(focused);
                }
                return true;
            case '1': TogglePanel(0); return true;
            case '2': TogglePanel(1); return true;
            case '3': TogglePanel(2); return true;
            case 'q': return false;
        }
        switch (key.Key)
        {
            case ConsoleKey.LeftArrow:
            case ConsoleKey.RightArrow:
            case ConsoleKey.UpArrow:
            case ConsoleKey.DownArrow:
                var (dx, dy) = key.Key switch
                {
                    ConsoleKey.LeftArrow => (-1, 0),
                    ConsoleKey.RightArrow => (1, 0),
                    ConsoleKey.UpArrow => (0, -1),
                    _ => (0, 1)
                };
                if (_focusMode) MoveFocus(dx, dy);
                else
                {
                    var step = key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? 8 : 1;
                    Pan(dx * step, dy * step);
                }
                return true;
            case ConsoleKey.Delete: RemoveModule(); return true;
            case ConsoleKey.Home: _panX = Scene.Bounds.X; ClampPan(); SceneChanged = true; return true;
            case ConsoleKey.End: _panX = Math.Max(Scene.Bounds.X, Scene.Bounds.Right - Chrome.Canvas.Cols); ClampPan(); SceneChanged = true; return true;
            case ConsoleKey.PageUp: Zoom(1); return true;
            case ConsoleKey.PageDown: Zoom(-1); return true;
        }
        return true;
    }

    private void TogglePanel(int index)
    {
        if (Chrome.Narrow)
        {
            _narrowPage = index;
            RecomputeChrome();
            return;
        }
        if (index == 0) _showLeft = !_showLeft;
        else if (index == 1) _showRight = !_showRight;
        else _showBottom = !_showBottom;
        RecomputeChrome();
        ClampPan();
        SceneChanged = true;
    }

    /// <summary>方向性焦點：沿方向投影為正、側向距離加權最小者（與 APP GraphCanvas.MoveSpatialFocus 同規則）。</summary>
    internal void MoveFocus(int dx, int dy)
    {
        var items = Scene.Nodes.Select(n => (n.Module.Id, n.Bounds)).Concat(Scene.Groups.Select(g => (g.Module.Id, g.Bounds)))
            .ToArray();
        if (items.Length == 0) return;
        var current = items.FirstOrDefault(item => item.Id == _focusedId);
        if (current.Id is null)
        {
            _focusedId = items[0].Id;
            EnsureVisible(_focusedId);
            return;
        }
        var best = (Id: (string?)null, Score: double.MaxValue);
        foreach (var item in items)
        {
            if (item.Id == current.Id) continue;
            var deltaX = item.Bounds.CenterX - current.Bounds.CenterX;
            var deltaY = item.Bounds.CenterY - current.Bounds.CenterY;
            var along = deltaX * dx + deltaY * dy;
            if (along <= 0) continue;
            var across = Math.Abs(deltaX * dy - deltaY * dx);
            var score = along + across * 3.0;
            if (score < best.Score) best = (item.Id, score);
        }
        if (best.Id is null) return;
        _focusedId = best.Id;
        EnsureVisible(best.Id);
    }

    internal void EnsureVisible(string id)
    {
        if (Scene.FindBounds(id) is not { } box) return;
        var canvas = Chrome.Canvas;
        if (box.X - _panX < 1 || box.Right - _panX > canvas.Cols - 1 ||
            box.Y - _panY < 1 || box.Bottom - _panY > canvas.Rows - 1)
        {
            _panX = box.CenterX - canvas.Cols / 2;
            _panY = box.CenterY - canvas.Rows / 2;
            ClampPan();
        }
        SceneChanged = true;
    }

    /// <summary>進入分組（更新麵包屑）。沒有子節點時只選取。</summary>
    internal void Enter(string id)
    {
        var module = _snapshot.Modules.FirstOrDefault(m => m.Id == id);
        if (module is null) return;
        var hasChildren = _snapshot.Modules.Any(m => m.ParentId == id);
        Select(id, additive: false);
        if (!hasChildren) return;
        _crumbs.Add(new DemoCrumb(id, module.Name));
        _selection.Clear();
        _focusedId = null;
        Invalidate();
        Fit();
    }

    private void PopScope()
    {
        if (_crumbs.Count <= 1) return;
        var removed = _crumbs[^1];
        _crumbs.RemoveAt(_crumbs.Count - 1);
        _selection.Clear();
        _focusedId = removed.Id;
        Invalidate();
        Fit();
    }

    internal void Select(string? id, bool additive)
    {
        if (id is null) { if (!additive) _selection.Clear(); return; }
        if (!additive) _selection.Clear();
        if (!_selection.Add(id)) _selection.Remove(id);
        _focusedId = id;
    }

    internal bool Mouse(MouseEvent mouse, long nowMs)
    {
        var point = new CellPoint(mouse.Column, mouse.Row);
        if (mouse.Wheel != MouseWheel.None)
        {
            Zoom(mouse.Wheel == MouseWheel.Up ? 1 : -1);
            return true;
        }
        if (mouse.IsLeftDrag)
        {
            if (!_panning && !_marqueeing)
            {
                // 起始手勢：畫布內按下後拖曳。Shift 走框選，否則平移。
                if (!Chrome.Canvas.Contains(mouse.Column, mouse.Row))
                {
                    if (Chrome.ShowsLeft && Chrome.Left.Contains(mouse.Column, mouse.Row)) return true;
                    return true;
                }
                _dragOrigin = point;
                _panStartX = _panX;
                _panStartY = _panY;
                if (mouse.Shift) _marqueeing = true;
                else _panning = true;
            }
            _dragCurrent = point;
            if (_panning)
            {
                _panX = _panStartX - (point.X - _dragOrigin.X);
                _panY = _panStartY - (point.Y - _dragOrigin.Y);
                ClampPan();
            }
            SceneChanged = true;
            return true;
        }
        if (mouse.IsLeftRelease)
        {
            if (_marqueeing)
            {
                var box = Normalize(_dragOrigin, _dragCurrent);
                var canvas = Chrome.Canvas;
                _selection.Clear();
                foreach (var node in Scene.Nodes)
                {
                    var screen = new CellRect(node.Bounds.X - _panX - canvas.X, node.Bounds.Y - _panY - canvas.Y,
                        node.Bounds.Cols, node.Bounds.Rows);
                    if (box.Intersects(screen)) _selection.Add(node.Module.Id);
                }
            }
            _panning = false;
            _marqueeing = false;
            SceneChanged = true;
            return true;
        }
        if (!mouse.LeftClick) return false;

        // 點擊：工具列 / 麵包屑 / 面板 / 分頁 / 畫布。
        if (Chrome.Toolbar.Contains(mouse.Column, mouse.Row))
        {
            if (TryCrumbAt(mouse.Column)) return true;
            if (mouse.Column > Chrome.Cols - 24) { Fit(); return true; }
            return true;
        }
        if (Chrome.Tabs.Contains(mouse.Column, mouse.Row))
        {
            var index = Math.Clamp((mouse.Column - Chrome.Tabs.X) / 12, 0, 3);
            TogglePanel(index);
            return true;
        }
        if (Chrome.ShowsLeft && Chrome.Left.Contains(mouse.Column, mouse.Row))
        {
            var row = mouse.Row - Chrome.Left.Y - 1;
            var entry = OverviewAt(row);
            if (entry is not null) { Select(entry, additive: false); EnsureVisible(entry); }
            return true;
        }
        if (Chrome.ShowsBottom && Chrome.Bottom.Contains(mouse.Column, mouse.Row)) return true;
        if (Chrome.ShowsRight && Chrome.Right.Contains(mouse.Column, mouse.Row)) return true;
        if (!Chrome.Canvas.Contains(mouse.Column, mouse.Row)) return true;

        var world = new CellPoint(mouse.Column - Chrome.Canvas.X + _panX, mouse.Row - Chrome.Canvas.Y + _panY);
        var hit = Scene.Hit(world.X, world.Y);
        var doubleClick = hit == _lastClickId && nowMs - _lastClickMs < 500;
        _lastClickId = hit;
        _lastClickMs = nowMs;
        if (hit is null) { _selection.Clear(); SceneChanged = true; return true; }
        if (doubleClick) Enter(hit);
        else Select(hit, mouse.Ctrl);
        EnsureVisible(hit);
        return true;
    }

    private bool TryCrumbAt(int column)
    {
        // 麵包屑從 CrumbStart 開始，每段以「 › 」分隔；點到哪一段就回到那一層。
        var start = CrumbStart;
        for (var i = 0; i < _crumbs.Count; i++)
        {
            var width = TerminalText.Width(_crumbs[i].Name);
            if (column >= start && column < start + width)
            {
                while (_crumbs.Count > i + 1) _crumbs.RemoveAt(_crumbs.Count - 1);
                _selection.Clear();
                Invalidate();
                Fit();
                return true;
            }
            start += width + 3;
        }
        return false;
    }

    /// <summary>左側 overview 的可見行對應的模組 id（樹先序展開）。</summary>
    internal List<(string Id, int Depth, bool HasChildren)> OverviewRows()
    {
        var rows = new List<(string, int, bool)>();
        var children = _snapshot.Modules.Where(m => m.ParentId is not null)
            .GroupBy(m => m.ParentId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var modules = _snapshot.Modules.GroupBy(m => m.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var roots = modules.Values.Where(m => m.ParentId == null || !modules.ContainsKey(m.ParentId)).ToArray();
        void Walk(GraphModule module, int depth, HashSet<string> path)
        {
            if (!path.Add(module.Id) || rows.Count > 400) return;
            var kids = children.TryGetValue(module.Id, out var nested) ? nested : [];
            rows.Add((module.Id, depth, kids.Length > 0));
            foreach (var child in kids) Walk(child, depth + 1, path);
        }
        foreach (var root in roots) Walk(root, 0, new HashSet<string>(StringComparer.Ordinal));
        return rows;
    }

    private string? OverviewAt(int row)
    {
        if (row < 0) return null;
        var rows = OverviewRows();
        return row < rows.Count ? rows[row].Id : null;
    }

    private static CellRect Normalize(CellPoint a, CellPoint b)
    {
        var x = Math.Min(a.X, b.X);
        var y = Math.Min(a.Y, b.Y);
        return new CellRect(x, y, Math.Abs(a.X - b.X) + 1, Math.Abs(a.Y - b.Y) + 1);
    }

    #endregion

    #region 資料變動

    internal void Advance(long nowMs)
    {
        if (!_live) return;
        var interval = Math.Max(10, 1000 / Math.Max(1, _options.UpdatesPerSecond));
        if (_liveDue == 0) _liveDue = nowMs + interval;
        if (nowMs < _liveDue) return;
        _liveDue = nowMs + interval;
        UpdateCount++;
        // 大部分是高頻狀態/訊息更新（不影響排版），少量是 Spawn/Split 這類改組。
        if (_random.Next(20) == 0) InsertModule();
        else MutateStatus();
    }

    private void MutateStatus()
    {
        var modules = _snapshot.Modules;
        if (modules.Count == 0) return;
        var target = modules[_random.Next(modules.Count)];
        var statuses = new[] { "running", "completed", "blocked", "failed", "open", "Running", "Review" };
        var status = statuses[_random.Next(statuses.Length)];
        var existing = _snapshot.Tickets.FirstOrDefault(t => t.ModuleIds.Contains(target.Id));
        if (existing is null)
        {
            var ticket = new GraphTicket("t" + (_snapshot.Tickets.Count + 1).ToString("D4"),
                "票据 " + (UpdateCount % 997) + "：" + target.Name, "高频更新演练", status, [target.Id], ["对齐"],
                null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _snapshot = _snapshot with { Tickets = [.. _snapshot.Tickets, ticket] };
        }
        else
        {
            var tickets = _snapshot.Tickets.Select(t => t.Id == existing.Id
                ? t with { Status = status, UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Title = "票据 " + (UpdateCount % 997) + "：" + target.Name }
                : t).ToArray();
            _snapshot = _snapshot with { Tickets = tickets };
        }
        var entries = _snapshot.Entries;
        var entry = new GraphEntry("e" + (entries.Count + 1).ToString("D5"),
            _snapshot.Tickets.FirstOrDefault(t => t.ModuleIds.Contains(target.Id))?.Id, target.Id, "message",
            UpdateCount % 2 == 0 ? "agent" : "human", "第 " + UpdateCount + " 次状态变更：" + DemoLabels.Status(status),
            null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _snapshot = _snapshot with { Entries = [.. entries, entry] };
        _activity = DemoActivity.Build(_snapshot);
        SceneChanged = true;
    }

    internal void InsertModule()
    {
        var previous = CapturePositions();
        var id = "m9" + (_snapshot.Modules.Count + 1).ToString("D3");
        var parents = _snapshot.Modules.Where(m => _snapshot.Modules.Any(c => c.ParentId == m.Id)).ToArray();
        var parent = parents.Length > 0 && _random.Next(4) != 0 ? parents[_random.Next(parents.Length)].Id : null;
        var module = new GraphModule(id, parent, "新增 " + (UpdateCount + 1), "Directory: src/demo/new",
            ["src/demo/new/"], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var kind = parent is null ? "dependency" : "dataflow";
        var relation = new GraphRelation("r9" + (_snapshot.Relations.Count + 1).ToString("D3"),
            id, _snapshot.Modules[_random.Next(_snapshot.Modules.Count)].Id, kind, "");
        _snapshot = _snapshot with
        {
            Modules = [.. _snapshot.Modules, module],
            Relations = [.. _snapshot.Relations, relation]
        };
        if (Strategy == DemoLayoutStrategy.Anchored)
            _layout.Forget(_snapshot.Modules.Select(m => m.Id).ToHashSet(StringComparer.Ordinal));
        Invalidate();
        MeasureDisplacement(previous);
    }

    internal void RemoveModule()
    {
        if (_snapshot.Modules.Count <= 2) return;
        var previous = CapturePositions();
        var candidates = _snapshot.Modules.Where(m => !_snapshot.Modules.Any(c => c.ParentId == m.Id)).ToArray();
        if (candidates.Length == 0) return;
        var victim = candidates[_random.Next(candidates.Length)];
        _snapshot = _snapshot with
        {
            Modules = _snapshot.Modules.Where(m => m.Id != victim.Id).ToArray(),
            Relations = _snapshot.Relations.Where(r => r.SourceId != victim.Id && r.TargetId != victim.Id).ToArray(),
            Tickets = _snapshot.Tickets.Select(t => t with { ModuleIds = t.ModuleIds.Where(id => id != victim.Id).ToArray() })
                .Where(t => t.ModuleIds.Length > 0).ToArray()
        };
        _selection.Remove(victim.Id);
        if (_focusedId == victim.Id) _focusedId = null;
        _activity = DemoActivity.Build(_snapshot);
        if (Strategy == DemoLayoutStrategy.Anchored)
            _layout.Forget(_snapshot.Modules.Select(m => m.Id).ToHashSet(StringComparer.Ordinal));
        Invalidate();
        MeasureDisplacement(previous);
    }

    private void ToggleStrategy()
    {
        SetStrategy(Strategy == DemoLayoutStrategy.Relayout ? DemoLayoutStrategy.Anchored : DemoLayoutStrategy.Relayout);
        // 策略切換後舊格位沒有意義，重建時從空表開始，位移才有可比性。
    }

    internal void SetStrategy(DemoLayoutStrategy strategy)
    {
        if (strategy == Strategy) return;
        _layout = new GraphDemoLayout(strategy);
        Invalidate();
    }

    private Dictionary<string, CellPoint> CapturePositions()
    {
        var positions = new Dictionary<string, CellPoint>(StringComparer.Ordinal);
        foreach (var node in Scene.Nodes) positions[node.Module.Id] = new CellPoint(node.Bounds.CenterX, node.Bounds.CenterY);
        foreach (var group in Scene.Groups) positions[group.Module.Id] = new CellPoint(group.Bounds.CenterX, group.Bounds.CenterY);
        return positions;
    }

    private void MeasureDisplacement(Dictionary<string, CellPoint> previous)
    {
        var moved = 0.0;
        var max = 0.0;
        var samples = 0;
        foreach (var node in Scene.Nodes)
        {
            if (!previous.TryGetValue(node.Module.Id, out var before)) continue;
            var delta = Math.Abs(node.Bounds.CenterX - before.X) + Math.Abs(node.Bounds.CenterY - before.Y);
            moved += delta;
            max = Math.Max(max, delta);
            samples++;
        }
        foreach (var group in Scene.Groups)
        {
            if (!previous.TryGetValue(group.Module.Id, out var before)) continue;
            var delta = Math.Abs(group.Bounds.CenterX - before.X) + Math.Abs(group.Bounds.CenterY - before.Y);
            moved += delta;
            max = Math.Max(max, delta);
            samples++;
        }
        AverageDisplacement = samples == 0 ? 0 : moved / samples;
        MaxDisplacement = max;
        DisplacementSamples = samples;
    }

    #endregion

    private void RecomputeChrome()
    {
        var narrow = _cols < NarrowThreshold;
        var toolbar = new CellRect(0, 0, _cols, 1);
        var status = new CellRect(0, _rows - 1, _cols, 1);
        var body = new CellRect(0, 1, _cols, Math.Max(0, _rows - 2));
        if (narrow)
        {
            var tabs = new CellRect(0, 1, _cols, 1);
            var content = new CellRect(0, 2, _cols, Math.Max(0, body.Rows - 1));
            var page = _narrowPage switch
            {
                1 => new DemoChrome(_cols, _rows, true, toolbar, status, tabs, CellRect.Empty, content, CellRect.Empty, CellRect.Empty),
                2 => new DemoChrome(_cols, _rows, true, toolbar, status, tabs, CellRect.Empty, CellRect.Empty, content, CellRect.Empty),
                3 => new DemoChrome(_cols, _rows, true, toolbar, status, tabs, CellRect.Empty, CellRect.Empty, CellRect.Empty, content),
                _ => new DemoChrome(_cols, _rows, true, toolbar, status, tabs, content, CellRect.Empty, CellRect.Empty, CellRect.Empty)
            };
            Chrome = page;
            return;
        }

        var bottomRows = _showBottom && body.Rows >= 16 ? Math.Min(BottomRows, body.Rows / 2) : 0;
        var upperRows = body.Rows - bottomRows;
        var bottom = bottomRows > 0 ? new CellRect(0, body.Y + upperRows, _cols, bottomRows) : CellRect.Empty;
        var showLeft = _showLeft && _cols >= LeftWidth + 40;
        var showRight = _showRight && _cols >= LeftWidth + RightWidth + 50;
        var left = showLeft ? new CellRect(0, body.Y, LeftWidth, upperRows) : CellRect.Empty;
        var right = showRight ? new CellRect(_cols - RightWidth, body.Y, RightWidth, upperRows) : CellRect.Empty;
        var canvasX = showLeft ? LeftWidth : 0;
        var canvasCols = Math.Max(10, _cols - canvasX - (showRight ? RightWidth : 0));
        var canvas = new CellRect(canvasX, body.Y, canvasCols, upperRows);
        Chrome = new DemoChrome(_cols, _rows, false, toolbar, status, CellRect.Empty, canvas, left, right, bottom);
    }

    /// <summary>畫布可見區域（世界座標），給 minimap 與 culling 用。</summary>
    internal CellRect VisibleWorld()
    {
        var canvas = Chrome.Canvas;
        return new CellRect(_panX, _panY, canvas.Cols, canvas.Rows);
    }

    internal void MarkPainted(int bytes, int changedCells, double buildMs, double diffMs)
    {
        FrameCount++;
        LastBytes = bytes;
        LastChangedCells = changedCells;
        LastBuildMs = buildMs;
        LastDiffMs = diffMs;
        SceneChanged = false;
        var now = Environment.TickCount64;
        _paintTimestamps.Enqueue(now);
        while (_paintTimestamps.Count > 32) _paintTimestamps.Dequeue();
        if (_paintTimestamps.Count >= 2)
        {
            var span = now - _paintTimestamps.Peek();
            LastFps = span <= 0 ? 0 : (_paintTimestamps.Count - 1) * 1000.0 / span;
        }
    }

    internal void SetHover(string? id)
    {
        if (_hoverId == id) return;
        _hoverId = id;
        SceneChanged = true;
    }
}
