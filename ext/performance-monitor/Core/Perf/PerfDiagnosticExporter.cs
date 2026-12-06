using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Fufucode.Extensions.PerformanceMonitor;

/// <summary>
/// 性能监控诊断包导出器：汇总统计、异常列表以及脱敏后的 perf/host/turns JSONL 原文打包为 zip。
/// 供无头核心包的数据面板动作与 Avalonia 设置/页面宿主共用。
/// </summary>
internal static class PerfDiagnosticExporter
{
    public static string Export(PerfRecorder recorder, string dataRoot)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        recorder.Flush(TimeSpan.FromSeconds(1));
        var exportDirectory = Path.Combine(dataRoot, "exports");
        Directory.CreateDirectory(exportDirectory);
        var path = Path.Combine(exportDirectory, $"fufucode-perf-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteSummary(archive, recorder);
        AppendLogs(archive, recorder.DataRoot, dataRoot);
        return path;
    }

    private static void WriteSummary(ZipArchive archive, PerfRecorder recorder)
    {
        var summary = archive.CreateEntry("summary.json");
        using var stream = summary.Open();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("exportedAt", DateTimeOffset.Now);
        writer.WriteString("mode", recorder.Settings.Mode);
        writer.WriteBoolean("captureCommandText", recorder.Settings.CaptureCommandText);
        writer.WriteNumber("spansInMemory", recorder.Ring.Count);
        writer.WriteNumber("spansTotal", recorder.Ring.TotalWritten);
        writer.WriteNumber("ringOverwritten", recorder.Ring.Overwritten);
        writer.WriteNumber("writerDropped", recorder.Dropped);
        writer.WriteStartArray("anomalies");
        foreach (var anomaly in recorder.Anomalies())
        {
            writer.WriteStartObject();
            writer.WriteString("rule", anomaly.Rule);
            writer.WriteString("span", anomaly.SpanName);
            writer.WriteNumber("valueMs", Math.Round(anomaly.ValueMs, 1));
            if (anomaly.BaselineMs is { } baseline) writer.WriteNumber("baselineMs", Math.Round(baseline, 1));
            writer.WriteString("detail", Redactor.Text(anomaly.Detail));
            writer.WriteString("kind", anomaly.Kind.ToString());
            writer.WriteString("timestampUtc", anomaly.TimestampUtc);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("stats");
        foreach (var stats in recorder.Aggregator.All())
        {
            writer.WriteStartObject();
            writer.WriteString("name", stats.Name);
            writer.WriteNumber("samples", stats.Samples);
            writer.WriteNumber("p50", Math.Round(stats.P50, 2));
            writer.WriteNumber("p95", Math.Round(stats.P95, 2));
            writer.WriteNumber("max", Math.Round(stats.Max, 2));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void AppendLogs(ZipArchive archive, string recorderRoot, string dataRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[] { recorderRoot, dataRoot };
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            AppendMatched(archive, root, "perf-*.jsonl", "raw/", seen);
            AppendMatched(archive, root, "host-*.jsonl", "host/", seen);
            AppendMatched(archive, root, "turns-*.jsonl", "turns/", seen);
        }
    }

    private static void AppendMatched(
        ZipArchive archive,
        string directory,
        string pattern,
        string entryPrefix,
        HashSet<string> seen)
    {
        foreach (var file in Directory.EnumerateFiles(directory, pattern))
        {
            var fullPath = Path.GetFullPath(file);
            if (!seen.Add(fullPath)) continue;

            var entry = archive.CreateEntry(entryPrefix + Path.GetFileName(file));
            using var output = entry.Open();
            using var reader = new StreamReader(file, Encoding.UTF8);
            using var writer = new StreamWriter(output, new UTF8Encoding(false));
            string? line;
            while ((line = reader.ReadLine()) is not null) writer.WriteLine(Redactor.Text(line));
        }
    }
}
