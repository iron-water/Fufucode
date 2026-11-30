using System.Text.Json;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core.Automation.Rebirth;
using static Fufucode.Plugins.AutoDev.Graph.GraphStorage;

namespace Fufucode.Plugins.AutoDev.Graph;

public sealed partial class GraphProjectService
{
    internal sealed record MessageReferenceTarget(GraphReference Reference, GraphEntry? Entry, GraphRun? Run);

    internal MessageReferenceTarget ReadMessageReference(GraphReference reference)
    {
        lock (_gate) return ResolveMessageReference(WithoutCorrespondence(ReadSnapshot()), reference);
    }

    private static MessageReferenceTarget ResolveMessageReference(GraphSnapshot graph, GraphReference reference)
    {
        if (reference is null || string.IsNullOrWhiteSpace(reference.Id) || !Enum.IsDefined(reference.Kind))
            throw new ArgumentException("A reference needs a supported kind and an exact Graph ID.");
        if (reference.Kind == GraphReferenceKind.Run)
        {
            var run = graph.Runs.SingleOrDefault(run => run.Id == reference.Id);
            if (run is not null) return new(reference, null, run);
        }
        else
        {
            var entry = graph.Entries.SingleOrDefault(entry => entry.Id == reference.Id);
            if (entry is not null && reference.Kind switch
            {
                GraphReferenceKind.Entry => true,
                GraphReferenceKind.Patch => IsPatchEntry(entry),
                GraphReferenceKind.VerificationReceipt => entry.Actor == "host-verifier" &&
                    entry.Kind is "host-verification" or "goal-verification",
                _ => false
            })
                return new(reference, entry, null);
        }
        throw new ArgumentException($"Unknown project {reference.Kind} reference: {reference.Id}.");
    }

    private static bool IsPatchEntry(GraphEntry entry)
    {
        if (entry is { Kind: "integration-version", Actor: "host" }) return true;
        if (entry is not { Kind: "run-result", Actor: "executor" }) return false;
        using var data = JsonDocument.Parse(entry.Text);
        return data.RootElement.TryGetProperty("candidateManifestPath", out var path) && path.ValueKind == JsonValueKind.String;
    }

    private void ValidateMessageReferences(GraphReference[]? references, string? completionTicketId = null)
    {
        if (references is not { Length: > 0 } && completionTicketId is null) return;
        var graph = WithoutCorrespondence(ReadSnapshot());
        var targets = (references ?? []).Select(reference => ResolveMessageReference(graph, reference)).ToArray();
        if (targets.Select(target => target.Reference).Distinct().Count() != targets.Length)
            throw new ArgumentException("Duplicate Graph reference.");
        if (completionTicketId is null) return;

        var context = Current;
        var c = _connection!;
        var tx = _transaction!;
        var authority = context.Kernel.ReadSnapshot(context.AuthorityId);
        var ticket = Ticket(context, completionTicketId);
        var run = authority.Runs.LastOrDefault(r => r.TicketId == ticket.Id);
        if (ticket.Status != RebirthTicketStatus.Done || run?.Status != RebirthRunStatus.Completed ||
            IsMandateInvalidated(context, c, tx, ticket.Id) ||
            authority.Decisions.Any(decision => decision.Kind == RebirthDecisionKind.Veto && decision.Status == "Active" &&
                (decision.TicketId == ticket.Id || decision.Target == "ticket:" + ticket.Id ||
                    decision.Target == "route:" + ticket.Route || decision.Target == "project:" + context.AuthorityId)))
            throw new InvalidOperationException("Completion requires a current Done ticket with a completed run: " + ticket.Id);

        var receipts = targets.Where(target => target.Reference.Kind == GraphReferenceKind.VerificationReceipt &&
            target.Entry!.TicketId == ticket.Id).Select(target => target.Entry!).ToArray();
        var verifiedEvidenceIds = graph.Entries.Where(entry => entry.TicketId == ticket.Id &&
            entry.Kind == "evidence-source" && entry.Actor == "host-verifier").Select(entry =>
            {
                using var payload = JsonDocument.Parse(entry.Text);
                return payload.RootElement.GetProperty("id").GetString();
            }).ToHashSet(StringComparer.Ordinal);
        var coverage = new HashSet<string>(StringComparer.Ordinal);
        foreach (var receipt in receipts)
        {
            var (receiptRun, source) = receipt.Kind == "host-verification"
                ? HostReceiptSource(Deserialize<HostCheck>(receipt.Text), ticket.AcceptanceDigest)
                : GoalReceiptSource(Deserialize<GoalCheck>(receipt.Text));
            if (receiptRun != run.Id || source is null || !File.Exists(source)) continue;
            foreach (var evidence in authority.Evidence.Where(e => e.RunId == run.Id && e.TicketId == ticket.Id && e.Passed && e.Valid &&
                e.Kind == RebirthEvidenceKind.Test && e.AcceptanceDigest == ticket.AcceptanceDigest && e.Reference == source))
                if (verifiedEvidenceIds.Contains(evidence.Id) && EvidenceSourceMatches(c, tx, evidence.Id)) coverage.Add(evidence.Criterion);
        }

        var policy = Options(context, c, tx).Gates.RequestCompletion;
        if (policy == GraphRequestCompletionRequirement.HostVerifiedWork && (coverage.Count == 0 || !coverage.IsSupersetOf(ticket.Acceptance)))
            throw new InvalidOperationException("Cite current VerificationReceipt IDs covering the completed ticket's acceptance criteria.");
        if (policy == GraphRequestCompletionRequirement.AcceptedWork && coverage.Count == 0 && !targets.Any(target => target.Run?.Id == run.Id))
            throw new InvalidOperationException("Cite the applied ticket's completed Run or a current VerificationReceipt.");
    }

    private static (string Run, string? Source) HostReceiptSource(HostCheck check, string acceptanceDigest) =>
        (check.RunId, check.AcceptanceDigest == acceptanceDigest ? check.Reference : null);

    private static (string Run, string Source) GoalReceiptSource(GoalCheck check) => (check.RunId, check.Reference);
}
