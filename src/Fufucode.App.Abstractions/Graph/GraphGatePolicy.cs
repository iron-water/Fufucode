using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Fufucode.App.Abstractions.Graph;

[JsonConverter(typeof(JsonStringEnumConverter<GraphFailureAction>))]
public enum GraphFailureAction { Observe, Pause, Ignore }

[JsonConverter(typeof(JsonStringEnumConverter<GraphFailureMatch>))]
public enum GraphFailureMatch { SameStatusAndDetail, SameStatus, FailedOrInterrupted }

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<GraphWakeEvent>))]
public enum GraphWakeEvent { None = 0, Failed = 1, Interrupted = 2, Unknown = 4, HumanInput = 8, Attention = 16 }

[JsonConverter(typeof(JsonStringEnumConverter<GraphVerificationRequirement>))]
public enum GraphVerificationRequirement { Evidence, LocalEvidence, HostVerified }

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<GraphVerificationRisk>))]
public enum GraphVerificationRisk { None = 0, MultipleModules = 1, PriorFailedRun = 2, PriorUnknownRun = 4 }

[JsonConverter(typeof(JsonStringEnumConverter<GraphHumanAttentionPolicy>))]
public enum GraphHumanAttentionPolicy { ExistingRouting, LeadTriage }

[JsonConverter(typeof(JsonStringEnumConverter<GraphRequestCompletionRequirement>))]
public enum GraphRequestCompletionRequirement { HostVerifiedWork, AcceptedWork }

public sealed record GraphWakeAllowance(int Limit, int WindowMinutes);

[JsonConverter(typeof(JsonStringEnumConverter<GraphRequestExhaustion>))]
public enum GraphRequestExhaustion { Hold, Replan, Escalate }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphRequestPolicy
{
    public GraphCommunicationTopology? Fact { get; init; }
    public GraphCommunicationTopology? Decision { get; init; }
    public GraphCommunicationTopology? Action { get; init; }
    public bool PrioritizeOpenRequests { get; init; } = true;
    public int BatchWindowMilliseconds { get; init; }
    public int RetryLimit { get; init; }
    public int RetryDelayMilliseconds { get; init; }
    public GraphRequestExhaustion OnExhaustion { get; init; } = GraphRequestExhaustion.Replan;
    public bool ReplanAtProjectLead { get; init; } = true;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphIndependentReviewPolicy
{
    public bool Required { get; init; }
    public GraphVerificationRisk OnRisk { get; init; }
    public string? Model { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }
    public bool RequireDifferentModel { get; init; }
    public int PatchCharacters { get; init; } = 30000;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GraphGatePolicy
{
    public GraphSupervisionLevel? Supervision { get; init; }
    public GraphFailureAction? FailureAction { get; init; }
    public GraphFailureMatch FailureMatch { get; init; }
    public int? FailureThreshold { get; init; }
    public GraphWakeEvent ProjectWakeEvents { get; init; } =
        GraphWakeEvent.Failed | GraphWakeEvent.Interrupted | GraphWakeEvent.Unknown | GraphWakeEvent.HumanInput;
    public int ProjectWakeThreshold { get; init; } = 1;
    public GraphWakeEvent ScopeWakeEvents { get; init; } = GraphWakeEvent.Failed | GraphWakeEvent.Interrupted;
    public int ScopeWakeThreshold { get; init; } = 1;
    public bool WakeForBlockingRequests { get; init; } = true;
    public int? WakeLimit { get; init; }
    public Dictionary<string, GraphWakeAllowance> WakeByResponsibility { get; init; } = new(StringComparer.Ordinal);
    public GraphVerificationRequirement Verification { get; init; }
    public GraphVerificationRisk HostVerificationOn { get; init; }
    public GraphHumanAttentionPolicy HumanAttention { get; init; }
    public bool RouteUnassignedRequests { get; init; }
    public GraphRequestCompletionRequirement RequestCompletion { get; init; }
    public GraphIndependentReviewPolicy IndependentReview { get; init; } = new();
    public GraphRequestPolicy Requests { get; init; } = new();
}
