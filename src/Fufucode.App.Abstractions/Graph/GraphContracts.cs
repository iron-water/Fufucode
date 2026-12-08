using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Fufucode.App.Abstractions.Graph;

public sealed record GraphModule(string Id, string? ParentId, string Name, string Summary,
    string[] SourcePaths, long UpdatedUtc);
public sealed record GraphRelation(string Id, string SourceId, string TargetId, string Kind, string Label);
public sealed record GraphTicket(string Id, string Title, string Goal, string Status,
    string[] ModuleIds, string[] Acceptance, string? SessionId, long CreatedUtc, long UpdatedUtc);
public sealed record GraphEntry(string Id, string? TicketId, string? ModuleId, string Kind,
    string Actor, string Text, string? Reference, long CreatedUtc);
public sealed record GraphRevision(long Version, string Summary, long CreatedUtc);
public sealed record GraphRun(string Id, string TicketId, string Status, string? SessionId,
    string? Detail, long StartedUtc, long? EndedUtc);
public sealed record GraphSnapshot(string ProjectId, string ProjectPath, string Title, string Purpose,
    string ProjectStatus, long Revision, bool IsHistorical, IReadOnlyList<GraphModule> Modules,
    IReadOnlyList<GraphRelation> Relations, IReadOnlyList<GraphTicket> Tickets,
    IReadOnlyList<GraphEntry> Entries, IReadOnlyList<GraphRevision> Revisions,
    IReadOnlyList<GraphRun> Runs)
{
    public GraphOrganizationSnapshot? Organization { get; init; }
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<GraphSupervisionLevel>))]
public enum GraphSupervisionLevel { Lenient, Standard, Strict }

public sealed record GraphAdaptationPolicy
{
    public int BlockingRequestsPerTicket { get; init; } = 3;
    public int AnswerBatchSize { get; init; } = 4;
    public int AnswerIterations { get; init; } = 6;
    public int MessageCharacters { get; init; } = 2048;
    public const int DefaultSummaryCharacters = 22000;
    public int SummaryCharacters { get; init; } = DefaultSummaryCharacters;
    public int StrictPauseAfter { get; init; } = 2;
    public int StandardPauseAfter { get; init; } = 3;
    public string[] AllowedRebindModels { get; init; } = [];
}

public sealed record GraphOptions
{
    public bool Enabled { get; init; } = true;
    public bool AutoAdvance { get; init; }
    public int Concurrency { get; init; } = 1;
    public int BudgetMinutes { get; init; } = 60;
    public double ComputeQuota { get; init; } = 1;
    public string Model { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Backend { get; init; }
    public int ScanDepth { get; init; } = 6;
    public int ValidationTimeoutSeconds { get; init; } = 120;
    public GraphSupervisionLevel Supervision { get; init; } = GraphSupervisionLevel.Standard;
    public bool AutoPublish { get; init; }
    public GraphAdaptationPolicy Adaptation { get; init; } = new();
    public GraphGatePolicy Gates { get; init; } = new();
    public bool AllowLeadGateChanges { get; init; }
    public GraphReorganizationPolicy Reorganization { get; init; } = new();
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<GraphExecutionRole>))]
public enum GraphExecutionRole { Executor, ProjectLead, ScopeLead }

/// <summary>Issued by the host, never deserialized from model tool arguments. No TicketLead role exists.</summary>
public sealed record GraphExecutionIdentity(string ResponsibilityId, GraphExecutionRole Role,
    string[] ModuleIds, string TicketId, string RunId)
{
    // Issued only for the initial work ticket, never inferred from model output or a role name.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnsPurposeWork { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RequestBatch { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanWrite => Role == GraphExecutionRole.Executor || Role == GraphExecutionRole.ProjectLead && OwnsPurposeWork;
}

public sealed record GraphRunRequest(string RunId, string TicketId, string ProjectId,
    string ProjectPath, string Prompt, GraphOptions Options, string? SessionId = null)
{
    public GraphExecutionIdentity? Identity { get; init; }
    public GraphResponsibilitySettings? ResponsibilitySettings { get; init; }
    public long OrganizationVersion { get; init; }
    public bool HandoffRequired { get; init; }
    public string? BaseCommit { get; init; }
    public string? RetryCheckpoint { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public Action<string,string,string>? ObserveWorkspace { get; init; }
}
public sealed record GraphRunResult(string Status, string Output, string? Error = null,
    string? SessionId = null)
{
    public string? CandidateManifestPath { get; init; }
    public string? DeliveryStatus { get; init; }
    public bool NoSideEffectsDispatched { get; init; }
    public bool CleanRequestCheckpoint { get; init; }
    public GraphModelUsage? ModelUsage { get; init; }
}

public sealed record GraphModelUsage(string? Model, long InputTokens, long OutputTokens);

public interface IGraphRunExecutor
{
    Task<GraphRunResult> ExecuteAsync(GraphRunRequest request, Action<string>? progress,
        CancellationToken cancellationToken);
}

/// <summary>Project authority. Views submit commands and consume versioned snapshots.</summary>
public interface IGraphProjectService : IDisposable
{
    event Action? Changed;
    void SetProject(string projectId, string projectPath);
    GraphSnapshot ReadSnapshot(long? revision = null);
    GraphOptions ReadOptions();
    Task SaveOptionsAsync(GraphOptions options, CancellationToken cancellationToken = default);
    Task ScanAsync(CancellationToken cancellationToken = default);
    void SetPurpose(string purpose);
    GraphModule UpsertModule(string? id, string? parentId, string name, string summary, string[] sourcePaths);
    void RemoveModule(string moduleId);
    GraphRelation UpsertRelation(string? id, string sourceId, string targetId, string kind, string label);
    void RemoveRelation(string relationId);
    GraphTicket CreateTicket(string title, string goal, string[] moduleIds, string[] acceptance);
    void AddEntry(string? ticketId, string? moduleId, string kind, string text, string? reference = null);
    void LinkSession(string ticketId, string sessionId);
    string BuildContext(string? moduleId, string? ticketId, long? revision = null);
    Task RunTicketAsync(string ticketId, CancellationToken cancellationToken = default);
    Task StopTicketAsync(string ticketId, CancellationToken cancellationToken = default);
    Task SetAutonomyAsync(bool running, CancellationToken cancellationToken = default);
    Task StopAllAsync(CancellationToken cancellationToken = default);
    void VetoTicket(string ticketId, string reason);
    void LiftVeto(string ticketId, string reason);
    void ReconcileTicket(string ticketId, string resolution);
    void AcceptTicket(string ticketId, string evidenceReference);
}

/// <summary>Host-owned candidate validation, integration, and internal completion boundary.</summary>
public interface IGraphDeliveryRuntime
{
    Task<string> ValidateCandidateAsync(string ticketId, string manifestPath, string executable,
        string[] arguments, TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<string> IntegrateCandidateAsync(string ticketId, CancellationToken cancellationToken = default);
    Task<string> CompleteInternalAsync(string ticketId, string[] coveredCriteria,
        string continuation, string continuationReason, CancellationToken cancellationToken = default);
}

/// <summary>Shared parsers for persisted executor run-result and agent validation-proposal entry payloads.</summary>
public static class GraphRunEntry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string? TryGetDeliveryStatus(GraphEntry entry)
    {
        try
        {
            using var data = JsonDocument.Parse(entry.Text);
            return data.RootElement.TryGetProperty("deliveryStatus", out var status) && status.ValueKind == JsonValueKind.String
                ? status.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    public static string? TryGetCandidateManifestPath(GraphEntry entry, bool requireAbsolute = false)
    {
        try
        {
            using var data = JsonDocument.Parse(entry.Text);
            if (!data.RootElement.TryGetProperty("candidateManifestPath", out var path) || path.ValueKind != JsonValueKind.String)
                return null;
            var value = path.GetString();
            if (value is null) return null;
            return !requireAbsolute || Path.IsPathFullyQualified(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public static GraphValidationProposal? TryParseValidationProposal(GraphEntry entry)
    {
        try { return JsonSerializer.Deserialize<GraphValidationProposal>(entry.Text, Json); }
        catch (JsonException) { return null; }
    }
}
