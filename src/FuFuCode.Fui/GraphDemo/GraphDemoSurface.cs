using System.Collections.Concurrent;
using System.Text;

namespace FuFuCode.Fui.GraphDemo;

/// <summary>
/// Demo 專用的最小終端表面：沿用 FUI 既有的能力判定與 Windows 模式切換，
/// 自己負責「整屏接管 + 滑鼠上報 + 格差量輸出」。
/// 不發未協商協定：只開 alt screen、隱藏游標、SGR 滑鼠（1000/1002/1006），
/// 退出時無條件還原。
/// </summary>
internal sealed class GraphDemoSurface : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly ConcurrentQueue<ConsoleKeyInfo> _rawKeys = new();
    private readonly PasteKeys _keys = new();
    private readonly object _gate = new();
    private readonly Stream? _rawOutput = Console.OpenStandardOutput();
    private readonly bool _changedCtrlC;
    private readonly Encoding? _encoding;
    private readonly int _originalCodePage = Console.OutputEncoding.CodePage;
    private TerminalSurface.WindowsModes? _modes;
    private Thread? _inputThread;
    private volatile bool _disposed;
    private bool _alt;

    internal GraphDemoSurface()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _modes = new();
                _modes.Enable();
            }
            if (Console.OutputEncoding.CodePage != Encoding.UTF8.CodePage)
            {
                _originalCodePage = Console.OutputEncoding.CodePage;
                _encoding = Console.OutputEncoding;
                Console.OutputEncoding = Utf8;
            }
            if (!Console.TreatControlCAsInput)
            {
                Console.TreatControlCAsInput = true;
                _changedCtrlC = true;
            }
            AppDomain.CurrentDomain.ProcessExit += OnExit;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            _alt = true;
            Write("\x1b[0m\x1b[?1049h\x1b[?25l" + TerminalSurface.MouseOnSequence + "\x1b[2J\x1b[H");
            var thread = new Thread(ReadInput)
            {
                Name = "GraphDemoInput",
                IsBackground = true
            };
            thread.Start();
            _inputThread = thread;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal int Cols => Math.Max(20, Console.WindowWidth);
    internal int Rows => Math.Max(8, Console.WindowHeight);
    private int _lastCols, _lastRows;

    /// <summary>终端尺寸是否自上一帧以来发生变化。第一次调用也会返回 <c>true</c>。</summary>
    internal bool SizeChanged
    {
        get
        {
            var cols = Cols;
            var rows = Rows;
            if (cols == _lastCols && rows == _lastRows) return false;
            _lastCols = cols;
            _lastRows = rows;
            return true;
        }
    }

    private void ReadInput()
    {
        while (!_disposed)
        {
            ConsoleKeyInfo key;
            try { key = Console.ReadKey(intercept: true); }
            catch (Exception error) when (error is InvalidOperationException or IOException or ObjectDisposedException) { break; }
            if (_disposed) break;
            _rawKeys.Enqueue(key);
        }
    }

    /// <summary>排空輸入：滑鼠事件先出，然後才是按鍵；key 回傳 <c>true</c> 表示這一輪有輸入。</summary>
    internal void Pump(List<MouseEvent> mouse, List<ConsoleKeyInfo> keys)
    {
        var now = Environment.TickCount64;
        for (var i = 0; i < 4096 && _rawKeys.TryDequeue(out var raw); i++) _keys.Feed(raw, now);
        while (_keys.TryReadMouse(out var item)) mouse.Add(item);
        while (true)
        {
            var key = _keys.Read();
            if (key is null) break;
            keys.Add(key.Value);
        }
        _keys.FlushExpired(now);
    }

    /// <summary>輸出這一幀。回傳實際寫出的 UTF-8 位元組數（含同步標記，是真實流量）。</summary>
    internal int WriteFrame(CellGrid grid, TuiTheme theme, bool diff, out int changedCells, out double diffMs)
    {
        lock (_gate)
        {
            changedCells = 0;
            diffMs = 0;
            if (_disposed) return 0;
            var payload = DemoRaster.Diff(diff ? _previous : null, grid, theme, out var stats);
            if (diff) _previous = grid;
            changedCells = stats.ChangedCells;
            diffMs = stats.DiffMs;
            if (payload.Length == 0) return 0;
            var framed = "\x1b[?2026h" + payload + "\x1b[?2026l";
            var bytes = Utf8.GetByteCount(framed);
            Write(framed);
            return bytes;
        }
    }

    internal void ForceFullRepaint() => _previous = null;
    private CellGrid? _previous;

    private void Write(string value)
    {
        if (value.Length == 0) return;
        var bytes = Utf8.GetBytes(value);
        if (_rawOutput is { } stream)
        {
            stream.Write(bytes, 0, bytes.Length);
            return;
        }
        var text = Utf8.GetString(bytes);
        Console.Out.Write(text);
        Console.Out.Flush();
    }

    private void OnExit(object? sender, EventArgs args) => Dispose();

    private void OnUnhandled(object sender, UnhandledExceptionEventArgs args) => Dispose();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            AppDomain.CurrentDomain.ProcessExit -= OnExit;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
            if (_alt)
            {
                Try(() => Write("\x1b[0m" + TerminalSurface.MouseOffSequence + "\x1b[?1049l\x1b[?25h"));
                _alt = false;
            }
            if (_changedCtrlC) Try(() => Console.TreatControlCAsInput = false);
            if (_encoding is not null) Try(() => Console.OutputEncoding = _encoding);
            _modes?.Restore();
            if (_rawOutput is { } stream) Try(stream.Dispose);
        }
    }

    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException) { }
    }
}
