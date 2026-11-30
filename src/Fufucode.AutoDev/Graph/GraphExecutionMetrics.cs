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
        var observed = settled.Select(run => (Run: run, Receipt: receipts[run.Id].FirstOrDefault())).ToArray();
        var coordination = observed.Where(item => item.Receipt.Route is "project-planning" or "scope-planning" or "request-answer").ToArray();
        var withRoute = observed.Where(item => item.Receipt.Route is not null).ToArray();
        var comparableElapsed = withRoute.Sum(item => item.Run.EndedUtc!.Value - item.Run.StartedUtc);
        var coordinationElapsed = coordination.Sum(item => item.Run.EndedUtc!.Value - item.Run.StartedUtc);
        double Tokens(GraphModelUsage? usage) => usage is null ? 0 : (double)usage.InputTokens + usage.OutputTokens;
        var comparableTokens = withRoute.Sum(item => Tokens(item.Receipt.Usage));
        var coordinationTokens = coordination.Sum(item => Tokens(item.Receipt.Usage));
        var messages = snapshot.Organization?.Messages ?? [];
        var independentReviews = snapshot.Entries.Where(entry => entry is { Kind: "independent-review", Actor: "host-verifier" })
            .Select(entry => GraphStorage.Deserialize<GraphIndependentReviewReceipt>(entry.Text)).ToArray();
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
            byResponsibility = observed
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
            coordination = new
            {
                runs = coordination.Length, elapsedMilliseconds = coordinationElapsed, tokens = coordinationTokens,
                observedRunTimeShare = comparableElapsed > 0 ? coordinationElapsed / (double?)comparableElapsed : null,
                observedTokenShare = comparableTokens > 0 ? coordinationTokens / (double?)comparableTokens : null,
                runsWithoutRoute = settled.Length - withRoute.Length,
                routedRunsWithoutTokenUsage = withRoute.Count(item => item.Receipt.Usage is null)
            },
            communication = ReadCommunication(messages, snapshot),
            independentVerification = independentReviews.GroupBy(review => (review.RequestedModel, review.Model))
                .Select(group => new
                {
                    group.Key.RequestedModel, group.Key.Model,
                    outcomes = group.GroupBy(review => review.Status).ToDictionary(items => items.Key, items => items.Count()),
                    inputTokens = group.Sum(review => review.Usage?.InputTokens ?? 0),
                    outputTokens = group.Sum(review => review.Usage?.OutputTokens ?? 0),
                    reviewsWithoutTokenUsage = group.Count(review => review.Usage is null)
                }).ToArray(),
            integratedFileCoupling = ReadIntegratedFileCoupling(snapshot.Entries,
                runId => receipts[runId].FirstOrDefault().ResponsibilityId),
            runsWithoutTokenUsage = settled.Length - metadata.Count(item => item.Usage is not null)
        };
    }

    private static object ReadIntegratedFileCoupling(IEnumerable<GraphEntry> entries, Func<string, string?> responsibility)
    {
        var ownersByPath = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var observed = 0;
        var missing = 0;
        foreach (var entry in entries.Where(entry => entry is { Kind: "integration-version", Actor: "host" }))
        {
            using var document = JsonDocument.Parse(entry.Text);
            var root = document.RootElement;
            var owner = root.TryGetProperty("runId", out var run) && run.GetString() is { } runId ? responsibility(runId) : null;
            if (owner is null || !root.TryGetProperty("changedFiles", out var files) || files.ValueKind != JsonValueKind.Array)
            {
                missing++;
                continue;
            }
            observed++;
            foreach (var file in files.EnumerateArray())
            {
                if (file.GetString() is not { Length: > 0 } path) continue;
                if (!ownersByPath.TryGetValue(path, out var owners)) ownersByPath.Add(path, owners = new(StringComparer.Ordinal));
                owners.Add(owner);
            }
        }
        var pathsByPair = new Dictionary<(string First, string Second), List<string>>();
        foreach (var (path, owners) in ownersByPath.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var sorted = owners.Order(StringComparer.Ordinal).ToArray();
            for (var i = 0; i < sorted.Length; i++)
                for (var j = i + 1; j < sorted.Length; j++)
                {
                    var pair = (sorted[i], sorted[j]);
                    if (!pathsByPair.TryGetValue(pair, out var paths)) pathsByPair.Add(pair, paths = []);
                    paths.Add(path);
                }
        }
        return new
        {
            measuredIntegrations = observed,
            integrationsWithoutPathOrResponsibility = missing,
            byResponsibilityPair = pathsByPair.OrderBy(pair => pair.Key.First, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Second, StringComparer.Ordinal)
                .Select(pair => new { pair.Key.First, pair.Key.Second, sharedFiles = pair.Value.ToArray() }).ToArray()
        };
    }

    private static object ReadCommunication(GraphOrganizationMessage[] messages, GraphSnapshot snapshot)
    {
        var requests = messages.Where(item => item.Content.Communication == GraphCommunicationKind.Request).ToArray();
        var replies = messages.Where(item => item.Content.InReplyTo is not null)
            .Join(requests, item => item.Content.InReplyTo, request => request.Id, (reply, request) => (Reply: reply, Request: request));
        var betweenResponsibilities = replies.Where(pair =>
                pair.Request.SenderId is not ("human" or "host") && pair.Reply.SenderId is not ("human" or "host") &&
                pair.Reply.Content.RecipientId != pair.Reply.SenderId)
            .GroupBy(pair => (Requester: pair.Reply.Content.RecipientId, Responder: pair.Reply.SenderId))
            .OrderBy(group => group.Key.Requester, StringComparer.Ordinal).ThenBy(group => group.Key.Responder, StringComparer.Ordinal)
            .Select(group => new
            {
                group.Key.Requester, group.Key.Responder,
                roundTrips = group.Count(),
                blockingRoundTrips = group.Count(pair => pair.Request.BlockingRunId is not null),
                wait = MeasureWait(group.Select(pair => pair.Request))
            }).ToArray();
        return new
        {
            notifications = messages.Count(item => item.Content.Communication == GraphCommunicationKind.Notify),
            requests = requests.Length,
            openRequests = requests.Count(item => item.IsOpenRequest),
            blockingRequests = requests.Count(item => item.Content.BlocksTicketId is not null),
            wait = MeasureWait(requests.Where(item => !item.IsOpenRequest)),
            phases = ReadRequestPhases(snapshot, requests),
            byResponsibilityPair = betweenResponsibilities,
            byTicket = messages.Where(item => item.Content.TicketId is not null)
                .GroupBy(item => item.Content.TicketId)
                .Select(group => new { ticketId = group.Key, messages = group.Count(),
                    requests = group.Count(item => item.Content.Communication == GraphCommunicationKind.Request),
                    openRequests = group.Count(item => item.IsOpenRequest) }).ToArray()
        };
    }

    private static object ReadRequestPhases(GraphSnapshot snapshot, GraphOrganizationMessage[] requests)
    {
        var runsByTicket = snapshot.Runs.ToLookup(run => run.TicketId);
        var runsById = snapshot.Runs.ToDictionary(run => run.Id, StringComparer.Ordinal);
        var batches = snapshot.Entries.Where(entry => entry is { Kind: "request-answer-batch", Actor: "host", TicketId: not null })
            .SelectMany(entry =>
            {
                using var data = JsonDocument.Parse(entry.Text);
                return data.RootElement.GetProperty("questions").EnumerateArray()
                    .Select(id => (RequestId: id.GetString()!, AnswerTicket: entry.TicketId!)).ToArray();
            }).ToLookup(item => item.RequestId);
        var resumed = snapshot.Entries.Where(entry => entry is { Kind: "request-resumed", Actor: "host", Reference: not null })
            .ToLookup(entry => entry.Reference!);
        var admitted = snapshot.Entries.Where(entry => entry is { Kind: "request-answer-admitted", Actor: "host", Reference: not null })
            .ToDictionary(entry => entry.Reference!, entry => GraphStorage.Deserialize<string[]>(entry.Text), StringComparer.Ordinal);
        long? Difference(long? start, long? end) => start is { } from && end is { } to && to >= from ? to - from : null;
        var phases = requests.Select(request =>
        {
            var blockedAt = request.BlockingRunId is { } block ? runsById.GetValueOrDefault(block)?.EndedUtc : request.SentUtc;
            var attempts = batches[request.Id].SelectMany(batch => runsByTicket[batch.AnswerTicket])
                .Where(run => !admitted.TryGetValue(run.Id, out var assigned) || assigned.Contains(request.Id)).ToArray();
            if (request.AnswerRunId is { } answer && runsById.TryGetValue(answer, out var replyingRun) && !attempts.Any(run => run.Id == answer))
                attempts = [..attempts, replyingRun];
            var start = blockedAt is { } queued && attempts.Length > 0 ? Math.Max(queued, attempts.Min(run => run.StartedUtc)) : (long?)null;
            var closed = request.ClosedUtc;
            var answerElapsed = Difference(start, closed);
            var answerActive = answerElapsed is not null ? attempts.Sum(run => Math.Max(0,
                Math.Min(run.EndedUtc ?? closed!.Value, closed!.Value) - Math.Max(run.StartedUtc, start!.Value))) : (long?)null;
            var resume = resumed[request.Id].Select(entry =>
            {
                using var data = JsonDocument.Parse(entry.Text);
                return runsById.GetValueOrDefault(data.RootElement.GetProperty("runId").GetString()!);
            }).FirstOrDefault(run => run is not null);
            return new
            {
                requestId = request.Id, blockingTicketId = request.Content.BlocksTicketId, attempts = attempts.Length,
                queueMilliseconds = Difference(blockedAt, start), answerElapsedMilliseconds = answerElapsed,
                answerActiveMilliseconds = answerActive, resumeMilliseconds = Difference(closed, resume?.StartedUtc),
                resumedRunId = resume?.Id, resumedRunStatus = resume?.Status
            };
        }).ToArray();
        return phases;
    }

    private static object MeasureWait(IEnumerable<GraphOrganizationMessage> requests)
    {
        var count = 0;
        var missing = 0;
        long total = 0;
        foreach (var request in requests)
        {
            if (request.SentUtc is { } sent && request.ClosedUtc is { } closed && closed >= sent)
            {
                count++;
                total += closed - sent;
            }
            else missing++;
        }
        return new { measuredRequests = count, requestsWithoutTimestamps = missing, meanMilliseconds = count == 0 ? null : (double?)total / count };
    }

    private static (string? RunId, string? ResponsibilityId, string? Role, string? Route, GraphModelUsage? Usage) Parse(string receipt)
    {
        using var document = JsonDocument.Parse(receipt);
        var root = document.RootElement;
        string? Text(string field) => root.TryGetProperty(field, out var value) ? value.GetString() : null;
        return (Text("id"), Text("responsibilityId"), Text("role"), Text("ticketRoute"), root.TryGetProperty("modelUsage", out var usage) && usage.ValueKind == JsonValueKind.Object
            ? GraphStorage.Deserialize<GraphModelUsage>(usage.GetRawText()) : null);
    }
}
