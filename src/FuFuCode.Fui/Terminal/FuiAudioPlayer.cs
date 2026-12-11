using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace FuFuCode.Fui;

internal sealed record FuiSoundPreset(string Id, string Label, string Description);

internal enum FuiNotificationEventKind
{
    Complete,
    Attention,
    Error,
    Background
}

/// <summary>
/// Pure-BCL in-process notification chime synthesizer and Windows <c>winmm.dll</c> audio player.
/// Generates 16-bit 44.1 kHz PCM WAV buffers in pinned memory once per timbre (zero external
/// dependencies, zero temporary files, sub-millisecond async playback).
/// </summary>
internal static class FuiAudioPlayer
{
    private const int SampleRate = 44100;
    private const uint SndSync = 0x0000;
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;

    internal const string OffId = "off";
    internal const string DefaultCompleteId = "chime";
    internal const string DefaultAttentionId = "pulse";
    internal const string DefaultErrorId = "alert";
    internal const string DefaultBackgroundId = "ping";

    internal static readonly FuiSoundPreset[] Presets =
    [
        new("chime", "清脆风铃", "上行 C6→E6→G6 三音风铃，轻盈清脆（默认完成音）"),
        new("marimba", "木琴双音", "温润木琴 G5→C6 五度双音，短促利落"),
        new("bell", "柔和铜铃", "清亮 A5 泛音铜铃，余韵悠长"),
        new("chord", "温暖和弦", "柔和 Fmaj7 琶音和弦，舒缓悦耳"),
        new("ping", "水滴轻鸣", "极简清透 E6→B6 单滴轻鸣（默认后台任务音）"),
        new("pulse", "双脉冲提示", "清晰 D5→A5 叩问双音，易于辨识需人工确认（默认问答/审批音）"),
        new("glass", "水晶叩问", "明亮高音 B5→D#6 水晶双点提示"),
        new("alert", "低沉告警", "下行 E4→C4 沉稳双音，清晰提醒报错或异常（默认错误/崩溃音）"),
        new(OffId, "静音", "此事件不播放提示音")
    ];

    internal static readonly string[] PresetIds = Presets.Select(p => p.Id).ToArray();

    private static readonly ConcurrentDictionary<string, PinnedWave> WaveCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Global test hook: suppresses actual OS speaker output during automated tests.</summary>
    internal static bool SuppressPlaybackForTests { get; set; }

    internal static bool IsSupported => OperatingSystem.IsWindows();

    internal static string NormalizeId(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var norm = raw.Trim().ToLowerInvariant();
        if (norm is "none" or "mute" or "silent" or "关闭" or "静音") return OffId;
        foreach (var preset in Presets)
        {
            if (string.Equals(preset.Id, norm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(preset.Label, raw.Trim(), StringComparison.OrdinalIgnoreCase))
                return preset.Id;
        }
        return fallback;
    }

    internal static bool TryNormalizeId(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var norm = raw.Trim().ToLowerInvariant();
        if (norm is "none" or "mute" or "silent" or "关闭" or "静音")
        {
            normalized = OffId;
            return true;
        }
        foreach (var preset in Presets)
        {
            if (string.Equals(preset.Id, norm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(preset.Label, raw.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                normalized = preset.Id;
                return true;
            }
        }
        return false;
    }

    internal static string LabelFor(string? id)
    {
        var norm = NormalizeId(id, OffId);
        return Presets.FirstOrDefault(p => string.Equals(p.Id, norm, StringComparison.OrdinalIgnoreCase))?.Label ?? norm;
    }

    internal static string SoundIdFor(FuiSettings settings, FuiNotificationEventKind kind)
    {
        if (!settings.NotificationSound) return OffId;
        return kind switch
        {
            FuiNotificationEventKind.Complete => NormalizeId(settings.SoundOnComplete, DefaultCompleteId),
            FuiNotificationEventKind.Attention => NormalizeId(settings.SoundOnAttention, DefaultAttentionId),
            FuiNotificationEventKind.Error => NormalizeId(settings.SoundOnError, DefaultErrorId),
            FuiNotificationEventKind.Background => NormalizeId(settings.SoundOnBackground, DefaultBackgroundId),
            _ => OffId
        };
    }

    internal static bool Play(string? timbreId, bool synchronous = false)
    {
        var id = NormalizeId(timbreId, OffId);
        if (id == OffId || SuppressPlaybackForTests) return false;
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var wave = WaveCache.GetOrAdd(id, static key => PinnedWave.Create(SynthesizeWav(key)));
            var flags = SndMemory | SndNoDefault | (synchronous ? SndSync : SndAsync);
            return PlaySoundW(wave.Pointer, nint.Zero, flags);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Builds a valid 16-bit mono 44.1 kHz RIFF/WAVE buffer for the given preset.</summary>
    internal static byte[] SynthesizeWav(string timbreId)
    {
        var id = NormalizeId(timbreId, DefaultCompleteId);
        var samples = id switch
        {
            "marimba" => RenderNotes(0.34,
                new Note(783.99, 0.00, 0.14, 0.42, Waveform.Marimba),
                new Note(1046.50, 0.10, 0.22, 0.48, Waveform.Marimba)),
            "bell" => RenderNotes(0.46,
                new Note(880.00, 0.00, 0.44, 0.40, Waveform.Bell),
                new Note(1760.00, 0.00, 0.26, 0.14, Waveform.Sine)),
            "chord" => RenderNotes(0.48,
                new Note(698.46, 0.00, 0.42, 0.24, Waveform.Sine),
                new Note(880.00, 0.04, 0.38, 0.22, Waveform.Sine),
                new Note(1046.50, 0.08, 0.36, 0.22, Waveform.Sine),
                new Note(1318.51, 0.12, 0.34, 0.20, Waveform.Sine)),
            "ping" => RenderNotes(0.24,
                new Note(1318.51, 0.00, 0.11, 0.34, Waveform.Sine),
                new Note(1975.53, 0.055, 0.17, 0.24, Waveform.Sine)),
            "pulse" => RenderNotes(0.36,
                new Note(587.33, 0.00, 0.13, 0.40, Waveform.Triangle),
                new Note(880.00, 0.15, 0.19, 0.44, Waveform.Triangle)),
            "glass" => RenderNotes(0.30,
                new Note(987.77, 0.00, 0.11, 0.36, Waveform.Bell),
                new Note(1244.51, 0.11, 0.18, 0.40, Waveform.Bell)),
            "alert" => RenderNotes(0.44,
                new Note(329.63, 0.00, 0.18, 0.44, Waveform.WarmAlert),
                new Note(261.63, 0.20, 0.22, 0.46, Waveform.WarmAlert)),
            _ => RenderNotes(0.40, // "chime": rising C6 -> E6 -> G6
                new Note(1046.50, 0.00, 0.18, 0.32, Waveform.Bell),
                new Note(1318.51, 0.085, 0.20, 0.34, Waveform.Bell),
                new Note(1567.98, 0.17, 0.22, 0.38, Waveform.Bell))
        };

        return EncodePcm16Wav(samples);
    }

    private enum Waveform
    {
        Sine,
        Triangle,
        Bell,
        Marimba,
        WarmAlert
    }

    private readonly record struct Note(double FreqHz, double StartSec, double DurationSec, double Gain, Waveform Wave);

    private static short[] RenderNotes(double totalSeconds, params Note[] notes)
    {
        var count = Math.Max(1, (int)Math.Ceiling(totalSeconds * SampleRate));
        var mix = new double[count];
        foreach (var note in notes)
        {
            var startIdx = Math.Max(0, (int)(note.StartSec * SampleRate));
            var len = Math.Max(1, (int)(note.DurationSec * SampleRate));
            var endIdx = Math.Min(count, startIdx + len);
            var attackSamples = Math.Max(1, (int)(0.006 * SampleRate));
            for (var i = startIdx; i < endIdx; i++)
            {
                var local = i - startIdx;
                var t = local / (double)SampleRate;
                var progress = local / (double)len;
                var attack = local < attackSamples ? local / (double)attackSamples : 1.0;
                var decayRate = note.Wave switch
                {
                    Waveform.Marimba => 7.0,
                    Waveform.Bell => 5.2,
                    Waveform.WarmAlert => 3.5,
                    _ => 4.6
                };
                var envelope = attack * Math.Exp(-decayRate * progress) * (1.0 - Math.Pow(progress, 6));
                var phase = 2.0 * Math.PI * note.FreqHz * t;
                var sample = note.Wave switch
                {
                    Waveform.Triangle => 0.72 * Triangle(phase) + 0.28 * Math.Sin(phase),
                    Waveform.Bell => 0.72 * Math.Sin(phase) + 0.20 * Math.Sin(2.0 * phase) * Math.Exp(-3.0 * progress) +
                                     0.08 * Math.Sin(3.0 * phase) * Math.Exp(-5.5 * progress),
                    Waveform.Marimba => 0.80 * Math.Sin(phase) + 0.20 * Math.Sin(4.0 * phase) * Math.Exp(-10.0 * progress),
                    Waveform.WarmAlert => 0.65 * Math.Sin(phase) + 0.25 * Triangle(phase) + 0.10 * Math.Sin(2.0 * phase),
                    _ => Math.Sin(phase)
                };
                mix[i] += sample * note.Gain * envelope;
            }
        }

        // Soft peak limiter so chords never clip.
        var peak = 0.0;
        for (var i = 0; i < count; i++)
        {
            var abs = Math.Abs(mix[i]);
            if (abs > peak) peak = abs;
        }
        var scale = peak > 0.88 ? 0.88 / peak : 1.0;

        var pcm = new short[count];
        for (var i = 0; i < count; i++)
        {
            var clamped = Math.Clamp(mix[i] * scale, -1.0, 1.0);
            pcm[i] = (short)Math.Round(clamped * short.MaxValue);
        }
        return pcm;
    }

    private static double Triangle(double radians)
    {
        var frac = (radians / (2.0 * Math.PI)) % 1.0;
        if (frac < 0) frac += 1.0;
        return 4.0 * Math.Abs(frac - 0.5) - 1.0;
    }

    private static byte[] EncodePcm16Wav(short[] samples)
    {
        var dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteInt32(wav, 4, 36 + dataBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        // fmt chunk
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteInt32(wav, 16, 16); // PCM chunk size
        WriteInt16(wav, 20, 1);  // AudioFormat = PCM
        WriteInt16(wav, 22, 1);  // NumChannels = Mono
        WriteInt32(wav, 24, SampleRate);
        WriteInt32(wav, 28, SampleRate * 2); // ByteRate
        WriteInt16(wav, 32, 2);  // BlockAlign
        WriteInt16(wav, 34, 16); // BitsPerSample
        // data chunk
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteInt32(wav, 40, dataBytes);
        Buffer.BlockCopy(samples, 0, wav, 44, dataBytes);
        return wav;
    }

    private static void WriteInt16(byte[] dst, int offset, short value)
    {
        dst[offset] = (byte)(value & 0xFF);
        dst[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    private static void WriteInt32(byte[] dst, int offset, int value)
    {
        dst[offset] = (byte)(value & 0xFF);
        dst[offset + 1] = (byte)((value >> 8) & 0xFF);
        dst[offset + 2] = (byte)((value >> 16) & 0xFF);
        dst[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    private sealed class PinnedWave
    {
        private readonly byte[] _pinnedBuffer;
        private readonly GCHandle _handle;

        public nint Pointer { get; }

        private PinnedWave(byte[] wav)
        {
            _pinnedBuffer = GC.AllocateArray<byte>(wav.Length, pinned: true);
            Buffer.BlockCopy(wav, 0, _pinnedBuffer, 0, wav.Length);
            _handle = GCHandle.Alloc(_pinnedBuffer, GCHandleType.Pinned);
            Pointer = _handle.AddrOfPinnedObject();
        }

        public static PinnedWave Create(byte[] wav) => new(wav);
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern bool PlaySoundW(nint pszSound, nint hmod, uint fdwSound);
}
