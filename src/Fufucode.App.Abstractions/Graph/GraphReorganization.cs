using System.Text.Json.Serialization;

namespace Fufucode.App.Abstractions.Graph;

[JsonConverter(typeof(JsonStringEnumConverter<GraphReorganizationKind>))]
public enum GraphReorganizationKind { Rescope, Promote, Demote, Spawn, Retire, Split, Merge }

public sealed record GraphReorganizationPolicy
{
    public int? MaximumResponsibilities { get; init; }
    public int? TopologyChangesPerWindow { get; init; }
    public int? TopologyWindowMinutes { get; init; }
    public int MinimumCompletedTicketsBetweenChanges { get; init; }
    public double SplitMinimumBenefitRatio { get; init; } = 1;
    public double MergeMinimumBenefitRatio { get; init; } = 1;
    public bool RequireModelTrialForCapacityChanges { get; init; } = true;
}

public sealed record GraphReorganizationEstimate(string Unit, double ExpectedBenefit, double HandoffCost,
    double CoordinationCost, double StabilityCost, string LowerLevelAssessment, string? EvidenceRunId = null)
{
    public bool ModelCapacityConcern { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphRequestTransfer(string MessageId, string? RecipientId = null, string? ResponsibleSenderId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphReorganizationPlan(GraphReorganizationKind Operation, string[] Sources,
    GraphResponsibility[] Responsibilities, GraphRequestTransfer[] Requests, GraphReorganizationEstimate Estimate);

public sealed record GraphHandoff(string Id, GraphReorganizationKind Operation, string ResponsibilityId,
    string[] SourceIds, string[] Commitments, string? AcceptedRunId = null);
