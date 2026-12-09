using System.Globalization;

namespace Fufucode.Fui;

/// <summary>
/// Real-time LLM decode throughput (<c>tok/s</c>) tracker following standard industry methodology:
/// <list type="bullet">
///   <item>Excludes TTFT (Time To First Token): decode clock begins only on the first generated output delta.</item>
///   <item>Excludes tool-execution pauses: idle gaps exceeding <see cref="BurstGapSeconds"/> close the prior burst and start a fresh sliding window when generation resumes.</item>
///   <item>Real-time display uses a fencepost-unbiased 3.0s sliding window with gentle EMA smoothing.</item>
///   <item>On turn completion, reconciles against authoritative provider output tokens over active generation time when reported, falling back to BPE-calibrated streaming token estimates.</item>
/// </list>
/// </summary>
internal sealed class FuiTokenSpeedTracker
{
    private const double WindowSeconds = 3.0;
    private const double BurstGapSeconds = 1.5;
    private const double MinWindowSpanSeconds = 0.25;
    private const double MinActiveDurationSeconds = 0.15;
    private const double EmaAlpha = 0.35;

    private readonly Queue<(double TimeSec, double Tokens)> _window = new();
    private double _windowTokens;
    private double _turnStartSec = -1;
    private double _burstStartSec = -1;
    private double _lastDeltaSec = -1;
    private double _activeGenerationSec;
    private double _turnEstimatedTokens;
    private long? _turnStartAuthoritativeOutput;
    private double? _liveSpeed;
    private double? _peakSpeed;
    private double? _lastTurnSpeed;
    private bool _turnActive;

    internal double? LiveTokensPerSecond => _liveSpeed;
    internal double? PeakTokensPerSecond => _peakSpeed;
    internal double? LastTurnTokensPerSecond => _lastTurnSpeed;

    internal void Reset()
    {
        _window.Clear();
        _windowTokens = 0;
        _turnStartSec = -1;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _activeGenerationSec = 0;
        _turnEstimatedTokens = 0;
        _turnStartAuthoritativeOutput = null;
        _liveSpeed = null;
        _peakSpeed = null;
        _lastTurnSpeed = null;
        _turnActive = false;
    }

    internal void BeginTurn(double nowSec, long? currentAuthoritativeOutput = null)
    {
        if (_turnActive)
        {
            if (_turnStartAuthoritativeOutput is null && currentAuthoritativeOutput is not null)
                _turnStartAuthoritativeOutput = currentAuthoritativeOutput;
            return;
        }
        _turnActive = true;
        _window.Clear();
        _windowTokens = 0;
        _turnStartSec = nowSec;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _activeGenerationSec = 0;
        _turnEstimatedTokens = 0;
        _turnStartAuthoritativeOutput = currentAuthoritativeOutput;
        _liveSpeed = null;
        _peakSpeed = null;
    }

    internal void RecordDelta(string text, double nowSec)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!_turnActive) BeginTurn(nowSec);
        var tokens = EstimateTokens(text);
        if (tokens <= 0) return;

        if (_burstStartSec < 0)
        {
            // First output token ends TTFT and starts the active decode timer.
            _burstStartSec = nowSec;
            _lastDeltaSec = nowSec;
        }
        else if (nowSec - _lastDeltaSec > BurstGapSeconds)
        {
            // Pause (typically tool execution or next-step prefill): bank prior active decode duration.
            _activeGenerationSec += Math.Max(0.0, _lastDeltaSec - _burstStartSec);
            _window.Clear();
            _windowTokens = 0;
            _burstStartSec = nowSec;
            _lastDeltaSec = nowSec;
        }
        else
        {
            if (nowSec < _lastDeltaSec) nowSec = _lastDeltaSec;
            _lastDeltaSec = nowSec;
        }

        _turnEstimatedTokens += tokens;
        _window.Enqueue((nowSec, tokens));
        _windowTokens += tokens;

        while (_window.Count > 2 && nowSec - _window.Peek().TimeSec > WindowSeconds)
            _windowTokens -= _window.Dequeue().Tokens;

        if (_window.Count >= 2)
        {
            var oldest = _window.Peek();
            var span = nowSec - oldest.TimeSec;
            if (span >= MinWindowSpanSeconds)
            {
                // Exclude the fencepost anchor sample at t0 so steady streams report exact tok/s.
                var deltaTokens = _windowTokens - oldest.Tokens;
                if (deltaTokens > 0)
                {
                    var rawRate = deltaTokens / span;
                    UpdateLiveSpeed(rawRate);
                }
            }
        }
    }

    /// <summary>
    /// Fallback for non-streaming single-shot replies that emit only a final snapshot without prior append deltas.
    /// </summary>
    internal void RecordFinalFallback(string text, double nowSec)
    {
        if (!_turnActive || _turnEstimatedTokens > 0 || string.IsNullOrEmpty(text)) return;
        var tokens = EstimateTokens(text);
        if (tokens <= 0) return;
        var elapsed = _turnStartSec >= 0 ? Math.Max(0.0, nowSec - _turnStartSec) : 0.0;
        _turnEstimatedTokens = tokens;
        if (elapsed >= MinWindowSpanSeconds)
        {
            _activeGenerationSec = elapsed;
            UpdateLiveSpeed(tokens / elapsed);
        }
    }

    internal void CompleteTurn(double nowSec, long? currentAuthoritativeOutput = null)
    {
        if (!_turnActive) return;
        _turnActive = false;

        if (_burstStartSec >= 0 && _lastDeltaSec >= _burstStartSec)
            _activeGenerationSec += Math.Max(0.0, _lastDeltaSec - _burstStartSec);

        double? finalSpeed = null;
        var activeSec = _activeGenerationSec;
        if (activeSec >= MinActiveDurationSeconds)
        {
            if (_turnStartAuthoritativeOutput is { } startOut &&
                currentAuthoritativeOutput is { } endOut &&
                endOut > startOut)
            {
                finalSpeed = (endOut - startOut) / activeSec;
            }
            else if (_turnEstimatedTokens > 0)
            {
                finalSpeed = _turnEstimatedTokens / activeSec;
            }
        }
        else if (_liveSpeed is > 0)
        {
            finalSpeed = _liveSpeed;
        }
        else if (_turnStartSec >= 0 && nowSec - _turnStartSec >= MinWindowSpanSeconds)
        {
            var wall = nowSec - _turnStartSec;
            if (_turnStartAuthoritativeOutput is { } startOut &&
                currentAuthoritativeOutput is { } endOut &&
                endOut > startOut)
            {
                finalSpeed = (endOut - startOut) / wall;
            }
            else if (_turnEstimatedTokens > 0)
            {
                finalSpeed = _turnEstimatedTokens / wall;
            }
        }

        if (finalSpeed is > 0 and < 100_000)
        {
            _lastTurnSpeed = finalSpeed;
            _peakSpeed = _peakSpeed is { } pk ? Math.Max(pk, finalSpeed.Value) : finalSpeed.Value;
        }

        _window.Clear();
        _windowTokens = 0;
        _burstStartSec = -1;
        _lastDeltaSec = -1;
        _liveSpeed = null;
    }

    private void UpdateLiveSpeed(double rawRate)
    {
        if (!double.IsFinite(rawRate) || rawRate <= 0 || rawRate >= 100_000) return;
        _liveSpeed = _liveSpeed is { } prev
            ? prev * (1.0 - EmaAlpha) + rawRate * EmaAlpha
            : rawRate;
        _peakSpeed = _peakSpeed is { } pk
            ? Math.Max(pk, _liveSpeed.Value)
            : _liveSpeed.Value;
    }

    /// <summary>
    /// Multilingual BPE-calibrated streaming token estimator (~4 ASCII chars/tok, ~1.33 CJK chars/tok).
    /// </summary>
    internal static double EstimateTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double tokens = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (v == '\n')
                tokens += 0.50;
            else if (v < 0x80)
                tokens += 0.25;
            else if ((v >= 0x3000 && v <= 0x9FFF) ||
                     (v >= 0xAC00 && v <= 0xD7AF) ||
                     (v >= 0xF900 && v <= 0xFAFF) ||
                     (v >= 0xFF00 && v <= 0xFFEF) ||
                     (v >= 0x20000 && v <= 0x2FA1F))
                tokens += 0.75;
            else
                tokens += 1.0;
        }
        return tokens;
    }

    internal static string? FormatSpeed(double? tokensPerSecond)
    {
        if (tokensPerSecond is not { } rate || !double.IsFinite(rate) || rate < 0.05) return null;
        return rate >= 100
            ? rate.ToString("0", CultureInfo.InvariantCulture) + " tok/s"
            : rate.ToString("0.0", CultureInfo.InvariantCulture) + " tok/s";
    }
}
