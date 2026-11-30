using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Automation.Rebirth;
using Fufucode.Plugins.AutoDev.Graph;

namespace Fufucode.App.Integration;

internal static class GraphGoalVerification
{
    internal static async Task<string> VerifyAsync(AppDataLayout layout, GraphProjectService graph, string ticketId,
        GraphValidationSpec check, string[] coveredCriteria, CancellationToken token)
    {
        graph.RequireDeliveryAuthorization(ticketId);
        var evidence = graph.ReadGoalEvidence(ticketId);
        if (evidence.Basis is null)
            throw new InvalidOperationException("Goal evidence is incomplete. " + string.Join(" | ", evidence.Pending));
        if (!evidence.Acceptance.ToHashSet(StringComparer.Ordinal).SetEquals(coveredCriteria))
            throw new ArgumentException("Bind the approved check to every exact parent acceptance criterion.");
        var path = graph.ReadSnapshot().ProjectPath;
        using var mandate = new GraphValidationAuthorization(graph, ticketId, token);
        var ct = mandate.Token;
        var policy = await GraphDevelopmentHost.CreateRepositoryValidationPolicyAsync(path, ct).ConfigureAwait(false);
        var result = await ManagedDevelopmentWorkspace.CreateFromBaseAsync(path,
            Path.Combine(layout.Root, "auto-dev", "workspaces"), evidence.IntegratedCommit!, cancellationToken: ct).ConfigureAwait(false);
        if (result.Workspace is not { } workspace || result.Status != ManagedWorkspaceStatus.Ready)
            throw new InvalidOperationException("Could not create the integrated goal validation workspace. " + result.Error);
        var tree = workspace.Manifest.WorktreePath;
        var environment = "graph-goal/" + evidence.IntegratedCommit;
        var digest = RebirthKernel.AcceptanceDigest(evidence.Acceptance);
        var runner = new ManagedValidation(Path.Combine(layout.Root, "auto-dev", "validation", Guid.NewGuid().ToString("N")),
            environment, new(ticketId, evidence.RunId!, digest), (_, checkToken) =>
            {
                checkToken.ThrowIfCancellationRequested();
                graph.RequireDeliveryAuthorization(ticketId);
                return Task.FromResult(true); // This exact check was supplied explicitly by the operator.
            }, policy: policy);
        var contract = new ManagedValidationContract(Guid.NewGuid().ToString("N"), ticketId, evidence.RunId!, digest,
            tree, ManagedValidation.Fingerprint(tree, policy), check.Executable, check.Arguments, check.Timeout, environment, policy.Digest);
        var receipt = await runner.RunAsync(contract, ct).ConfigureAwait(false);
        if (receipt.Status != ManagedValidationStatus.Passed)
            throw new InvalidOperationException("Goal check " + receipt.Status + ". " + receipt.Error + " " + receipt.StandardError?.Path);
        GraphIndependentReviewReceipt? independentReview = null;
        if (graph.ReadIndependentReviewBinding(ticketId, evidence.RunId!) is not null)
        {
            var parents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var commit in evidence.Children.Where(child => child.State == "Integrated").Select(child => child.VerifiedCommit!).Distinct())
                parents.Add((await ManagedDevelopmentWorkspace.Git(path, ["rev-parse", "--verify", commit + "^1"], ct).ConfigureAwait(false)).Text.Trim());
            var baseline = parents.Count == 1 ? parents.Single() : (await ManagedDevelopmentWorkspace.Git(path,
                ["merge-base", "--octopus", ..parents.Order(StringComparer.Ordinal)], ct).ConfigureAwait(false)).Text.Trim();
            var tickets = graph.ReadSnapshot().Tickets.ToDictionary(ticket => ticket.Id, StringComparer.Ordinal);
            independentReview = await GraphIndependentVerification.ReviewAsync(graph, ticketId, evidence.RunId!, path,
                baseline, evidence.IntegratedCommit!, receipt, ct, new
                {
                    parentRunId = evidence.RunId,
                    parentDeliveryStatus = "DelegatedWork",
                    delegation = evidence.Children.Select(child => new
                    {
                        child.ParentId, child.TicketId, child.State, child.DelegatingRun, child.DeliveryRun, child.VerifiedCommit,
                        tickets[child.TicketId].ModuleIds, tickets[child.TicketId].Acceptance, child.CoveredCriteria
                    }),
                    verifiedCommand = new { check.Executable, check.Arguments, coveredCriteria }
                }).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        graph.RecordGoalVerification(evidence, runner, receipt, independentReview);
        return receipt.StandardOutput!.Path;
    }
}
