using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Fufucode.App.Abstractions.Graph;

public interface IGraphOrganizationService
{
    GraphOrganizationSnapshot SendOrganizationMessage(string commandId, GraphMessageDraft message, GraphExecutionIdentity? hostIdentity = null);
    GraphOrganizationSnapshot ResolveOrganizationRequest(string commandId, string messageId, GraphRequestStatus status, string reason, GraphExecutionIdentity? hostIdentity = null);
}

public sealed record GraphValidationProposal(string TicketId, string RunId, string Executable,
    string[] Arguments, int TimeoutSeconds, string[] CoveredCriteria, string Reason);

public sealed record GraphResponsibility(string Id, GraphExecutionRole Role, string[] ModuleIds, string? TicketId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AdditionalTicketIds { get; init; }

    [JsonIgnore]
    public IEnumerable<string> OwnedTickets => (TicketId is null ? Array.Empty<string>() : new[] { TicketId }).Concat(AdditionalTicketIds ?? []);

    public bool OwnsTicket(string ticketId) => TicketId == ticketId || AdditionalTicketIds?.Contains(ticketId, StringComparer.Ordinal) == true;
}
[JsonConverter(typeof(JsonStringEnumConverter<GraphCommunicationTopology>))]
public enum GraphCommunicationTopology { Open, Hierarchy, SharedLead, WorkDependency, SharedLeadOrDependency }

public sealed record GraphResponsibilitySettings(string ResponsibilityId)
{
    public int? AnswerBatchSize { get; init; }
    public int? AnswerIterations { get; init; }
    public int? SummaryCharacters { get; init; }
    public GraphCommunicationTopology? CommunicationTopology { get; init; }
    public bool? WakeOnBlockingRequest { get; init; }
    public string? Model { get; init; }
}
public enum GraphMessageStatus { Received, Delivered, Read, Applied, Rejected }
public enum GraphCommunicationKind { Notify, Request, Control }
[JsonConverter(typeof(JsonStringEnumConverter<GraphRequestPurpose>))]
public enum GraphRequestPurpose { Fact, Decision, Action }
public enum GraphRequestStatus { Open, Resolved, Declined, Cancelled }
public enum GraphControlStatus { Effective, Superseded, Revoked }
public enum GraphControlKind { Veto, Stop }
[JsonConverter(typeof(JsonStringEnumConverter<GraphHumanDecision>))]
public enum GraphHumanDecision { Goal, Direction, HighRiskAuthorization, FinalAcceptance }

[JsonConverter(typeof(JsonStringEnumConverter<GraphReferenceKind>))]
public enum GraphReferenceKind { Entry, Run, Patch, VerificationReceipt }

public sealed record GraphReference(GraphReferenceKind Kind, string Id);

public sealed record GraphMessageAddress(string? TicketId = null, string? ModuleId = null, GraphExecutionRole? Role = null);
public sealed record GraphMessageDraft(string RecipientId, bool HumanRecipient, string Kind, string Text, string? TicketId, string? ModuleId, long Revision)
{
    // Kind is a topic, never an authority claim. Old payloads remain ordinary notifications.
    public GraphCommunicationKind Communication { get; init; } = GraphCommunicationKind.Notify;
    public GraphMessageAddress? Address { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InReplyTo { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BlocksTicketId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphHumanDecision? HumanDecision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphReference[]? References { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompletionTicketId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphRequestPurpose? Purpose { get; init; }
}
public sealed record GraphOrganizationMessage(long Sequence, string Id, string SenderId, GraphMessageDraft Content, GraphMessageStatus Status, string? Resolution)
{
    public GraphRequestStatus? RequestStatus { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BlockingRunId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResponsibleSenderId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RoutedForLeadTriage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FallbackRecipientId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssignedRecipientId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SenderTicketId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswerRunId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphReference[]? ResolutionReferences { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SentUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ClosedUtc { get; init; }
    [JsonIgnore]
    public string EffectiveSenderId => ResponsibleSenderId ?? SenderId;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsOpenRequest => Content.Communication == GraphCommunicationKind.Request && RequestStatus is null or GraphRequestStatus.Open;
}
public sealed record GraphOrganizationControl(string Id, string DecisionId, string TicketId, GraphControlKind Kind,
    string Reason, GraphControlStatus Status);
public sealed record GraphWorkDependency(string TicketId, string DependsOnTicketId);
public sealed record GraphCompletionBarrier(string TicketId, long Watermark, bool RequiresReview);
public sealed record GraphOrganizationSnapshot(string ProjectId, long Version, GraphResponsibility[] Responsibilities, GraphWorkDependency[] Dependencies, GraphOrganizationMessage[] Messages, GraphCompletionBarrier[] Barriers)
{
    public GraphOrganizationControl[] Controls { get; init; } = [];
    public GraphResponsibilitySettings[] Settings { get; init; } = [];
    public GraphHandoff[] Handoffs { get; init; } = [];
}
