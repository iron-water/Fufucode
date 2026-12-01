using System.Diagnostics;

namespace Fufucode.Fui;

// Mirrors oh-my-pi (packages/tui/src/term/transcript-wheel.ts):
// Converts fullscreen mouse wheel reports into transcript rows.
// Notch-reporting terminals (Windows/Linux/SSH) follow pi's velocity curve:
//   1 row per isolated notch, accelerating up to 6 rows/report on a fast spin.
// Local macOS terminals already apply OS acceleration, so a sustained gesture
// ramps by 0.3 rows per report within 40ms up to 6 rows.
internal sealed class TranscriptWheel
{
    internal const double RampGapMs = 40.0;
    internal const double RampStep = 0.3;
    internal const int MaxLines = 6;
    internal const double GestureGapMs = 200.0;
    internal const double BurstGuardMs = 5.0;
    internal const double VelocityNumerator = 100.0;
    internal const int AltMultiplier = 5;

    private readonly bool _accelerate;
    private double _lastMs = double.NegativeInfinity;
    private int _direction;
    private double _average;
    private double _fraction;
    private double _ramp = 1.0;

    internal TranscriptWheel() : this(DefaultAccelerate()) { }

    internal TranscriptWheel(bool accelerate) => _accelerate = accelerate;

    internal bool Accelerate => _accelerate;

    internal static bool DefaultAccelerate() =>
        !(OperatingSystem.IsMacOS() &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CLIENT")) &&
          string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY")));

    internal static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    internal void Reset()
    {
        _lastMs = double.NegativeInfinity;
        _average = 0;
        _fraction = 0;
        _ramp = 1.0;
    }

    internal int Lines(int direction, double nowMs, int fixedLines = 0)
    {
        if (fixedLines > 0)
        {
            Reset();
            return fixedLines;
        }

        var gap = nowMs - _lastMs;
        var sameGesture = direction == _direction && gap >= 0;
        _direction = direction;
        _lastMs = nowMs;

        if (!_accelerate)
        {
            _ramp = sameGesture && gap <= RampGapMs
                ? Math.Min(MaxLines, _ramp + RampStep)
                : 1.0;
            return (int)Math.Floor(_ramp);
        }

        if (!sameGesture || gap > GestureGapMs)
        {
            _average = 0;
            _fraction = 0;
            return 1;
        }

        if (gap < BurstGuardMs) return 1;

        _average = _average != 0 ? (_average + gap) / 2.0 : gap;
        var total = Math.Max(1.0, Math.Min(MaxLines, VelocityNumerator / _average)) + _fraction;
        var lines = (int)Math.Floor(total);
        _fraction = total - lines;
        return lines;
    }
}
