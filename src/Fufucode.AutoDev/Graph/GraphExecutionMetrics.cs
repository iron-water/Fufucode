using System.Text.Json;
using Fufucode.App.Abstractions.Graph;

namespace Fufucode.Plugins.AutoDev.Graph;

internal static class GraphExecutionMetrics
{
    internal static object Read(GraphSnapshot snapshot)
    {
        var settled = snapshot.Runs.Where(run => run.EndedUtc.HasValue).ToArray();
        var metadata = snapshot.Entries.Where(entry => entry.Kind == "run-result" && entry.Actor == "executor")
            .Select(entry => Parse(entry.Text)).ToArray();
        var receipts = metadata.Where(item => item.RunId is not null).ToLookup(item => item.RunId);
        var endpoints = settled.Where(run => run.EndedUtc > run.StartedUtc)
            .SelectMany(run => new[] { (At: run.StartedUtc, Change: 1), (At: run.EndedUtc!.Value, Change: -1) });
        var active = 0;
        var peak = 0;
        foreach (var endpoint in endpoints.OrderBy(e => e.At).ThenBy(e => e.Change))
        {
            active += endpoint.Change;
            peak = Math.Max(peak, active);
        }
        return new
        {
            settledRuns = settled.GroupBy(run => run.Status).ToDictionary(group => group.Key, group => group.Count()),
            runElapsedMilliseconds = settled.Sum(run => run.EndedUtc!.Value - run.StartedUtc),
            peakConcurrentSettledRuns = peak,
            integratedTickets = snapshot.Entries.Where(entry => entry.Kind == "integration-version" && entry.Actor == "host")
                .Select(entry => entry.TicketId).Distinct().Count(),
            humanAcceptances = snapshot.Entries.Where(entry => entry.Kind == "Acceptance" && entry.Actor == "human")
                .Select(entry => entry.TicketId).Distinct().Count(),
            delegatedTickets = snapshot.Entries.Where(entry => entry.Kind == "work-delegated").Select(entry => entry.Reference).Distinct().Count(),
            usage = metadata.Where(item => item.Usage is not null).GroupBy(item => (item.Role, item.Usage!.Model))
                .Select(group => new { group.Key.Role, group.Key.Model, runs = group.Count(),
                    inputTokens = group.Sum(item => item.Usage!.InputTokens), outputTokens = group.Sum(item => item.Usage!.OutputTokens) }).ToArray(),
            byResponsibility = settled.Select(run => (Run: run, Receipt: receipts[run.Id].FirstOrDefault()))
                .Where(item => item.Receipt.ResponsibilityId is not null)
                .GroupBy(item => (item.Receipt.ResponsibilityId, item.Receipt.Usage?.Model))
                .Select(group => new
                {
                    group.Key.ResponsibilityId, group.Key.Model,
                    runs = group.GroupBy(item => item.Run.Status).ToDictionary(status => status.Key, status => status.Count()),
                    elapsedMilliseconds = group.Sum(item => item.Run.EndedUtc!.Value - item.Run.StartedUtc),
                    inputTokens = group.Sum(item => item.Receipt.Usage?.InputTokens ?? 0),
                    outputTokens = group.Sum(item => item.Receipt.Usage?.OutputTokens ?? 0),
                    runsWithoutTokenUsage = group.Count(item => item.Receipt.Usage is null)
                }).ToArray(),
            runsWithoutTokenUsage = settled.Length - metadata.Count(item => item.Usage is not null)
        };
    }

    private static (string? RunId, string? ResponsibilityId, string? Role, GraphModelUsage? Usage) Parse(string receipt)
    {
        using var document = JsonDocument.Parse(receipt);
        var root = document.RootElement;
        string? Text(string field) => root.TryGetProperty(field, out var value) ? value.GetString() : null;
        return (Text("id"), Text("responsibilityId"), Text("role"), root.TryGetProperty("modelUsage", out var usage) && usage.ValueKind == JsonValueKind.Object
            ? GraphStorage.Deserialize<GraphModelUsage>(usage.GetRawText()) : null);
    }
}
