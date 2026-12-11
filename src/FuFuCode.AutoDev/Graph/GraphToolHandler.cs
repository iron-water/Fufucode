using System.Text.Json;
using FuFuCode.App.Abstractions.Graph;
using FuFuCode.Core.Backend;

namespace FuFuCode.AutoDev.Graph;

/// <summary>Model tool surface. Actor, acceptance, human decisions, purpose and budget are not model parameters.</summary>
public sealed class GraphToolHandler : ICapabilityProvider
{
    private readonly IGraphProjectService _service;
    private readonly string? _projectPath;
    private readonly GraphExecutionIdentity? _identity;
    public GraphToolHandler(IGraphProjectService service) => _service = service ?? throw new ArgumentNullException(nameof(service));
    /// <summary>Pin a managed run's tool scope even while the user selects another project in the UI.</summary>
    public GraphToolHandler(IGraphProjectService service, string projectPath, GraphExecutionIdentity? identity = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _projectPath = GraphStorage.Canonical(projectPath);
        _identity = identity;
    }
    private static PureToolDefinition Tool(string name, string description, string properties, string required = "") =>
        new(name, description, "{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{" + properties + "},\"required\":[" + required + "]}");
    private const string S = "{\"type\":\"string\"}";
    private const string A = "{\"type\":\"array\",\"items\":{\"type\":\"string\"}}";
    private const string ReferenceKind = "{\"type\":\"string\",\"enum\":[\"Entry\",\"Run\",\"Patch\",\"VerificationReceipt\"]}";
    private const string References = "\"references\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"kind\":" +
        ReferenceKind + ",\"id\":" + S + "},\"required\":[\"kind\",\"id\"]}}";
    private const string V = "\"expectedRevision\":{\"type\":\"integer\"}";
    public IReadOnlyList<PureToolDefinition> Definitions { get; } =
    [
        Tool("graph_propose_validation", "Propose exact verification commands and criterion coverage for this run. This records a proposal only; the host permission workflow must approve actual execution.", "\"executable\":" + S + ",\"arguments\":" + A + ",\"timeoutSeconds\":{\"type\":\"integer\"},\"coveredCriteria\":" + A + ",\"reason\":" + S, "\"executable\",\"arguments\",\"timeoutSeconds\",\"coveredCriteria\",\"reason\""),
        Tool("graph_organization", "Read project responsibilities, work dependencies, adaptation limits and organization version.", ""),
        Tool("graph_metrics", "Read host-observed run, concurrency and delivery metrics to inform organization decisions. Missing token data is reported separately.", ""),
        Tool("graph_reviews", "ProjectLead and ScopeLead read host-measured reorganization reviews and pending plans within their authority. Supply changeId to inspect one review.", "\"changeId\":" + S),
        Tool("graph_configure_gates", "An authorized ProjectLead changes project gates. An authorized ScopeLead can patch its own wakeByResponsibility entry. Project wake signals: Failed, Interrupted, Unknown, HumanInput, Attention. Scope signals: Failed, Interrupted, Attention. Attention covers routed escalations and unassigned requests. Combine signals with commas or use None.", """
            "expectedVersion":{"type":"integer"},"reason":{"type":"string"},"evidenceRunId":{"type":"string"},
            "policy":{"type":"object","additionalProperties":false,"properties":{
              "supervision":{"type":["string","null"],"enum":["Lenient","Standard","Strict",null]},
              "failureAction":{"type":["string","null"],"enum":["Observe","Pause","Ignore",null]},
              "failureMatch":{"type":"string","enum":["SameStatusAndDetail","SameStatus","FailedOrInterrupted"]},
              "failureThreshold":{"type":["integer","null"]},
              "projectWakeEvents":{"type":"string"},"projectWakeThreshold":{"type":"integer"},
              "scopeWakeEvents":{"type":"string"},"scopeWakeThreshold":{"type":"integer"},
              "wakeForBlockingRequests":{"type":"boolean"},"wakeLimit":{"type":["integer","null"]},
              "wakeByResponsibility":{"type":"object","additionalProperties":{"anyOf":[{"type":"null"},{"type":"object","properties":{
                "limit":{"type":"integer"},"windowMinutes":{"type":"integer"}},"required":["limit","windowMinutes"],"additionalProperties":false}]}},
              "verification":{"type":"string","enum":["Evidence","LocalEvidence","HostVerified"]},
              "hostVerificationOn":{"type":"string","description":"None or comma-separated MultipleModules, PriorFailedRun, PriorUnknownRun"},
              "humanAttention":{"type":"string","enum":["ExistingRouting","LeadTriage"]},"routeUnassignedRequests":{"type":"boolean"},
              "requestCompletion":{"type":"string","enum":["HostVerifiedWork","AcceptedWork"]},
              "requests":{"type":"object","description":"Adjust request routing by purpose and answer recovery","additionalProperties":false,"properties":{
                "fact":{"type":["string","null"]},"decision":{"type":["string","null"]},"action":{"type":["string","null"]},
                "batchWindowMilliseconds":{"type":"integer"},"retryLimit":{"type":"integer"},"retryDelayMilliseconds":{"type":"integer"},
                "prioritizeOpenRequests":{"type":"boolean"},
                "onExhaustion":{"type":"string","enum":["Hold","Replan","Escalate"]},"replanAtProjectLead":{"type":"boolean"}
              }},
              "independentReview":{"type":"object","additionalProperties":false,"properties":{
                "required":{"type":"boolean"},"onRisk":{"type":"string"},"model":{"type":"string"},
                "requireDifferentModel":{"type":"boolean"},"patchCharacters":{"type":"integer"}
              }}
            }}
            """, "\"expectedVersion\",\"policy\",\"reason\""),
        Tool("graph_tune_communication", "Lead changes a scoped responsibility's communication settings. Provide just the fields to change. The topology setting governs a lead's channel: Hierarchy allows parent/child and ProjectLead, SharedLead adds peers, WorkDependency adds directly dependent tickets, Open allows any recipient. SummaryCharacters bounds literal excerpts. Reset restores communication defaults.", """
            "responsibilityId":{"type":"string"},"expectedVersion":{"type":"integer"},"reason":{"type":"string"},
            "answerBatchSize":{"type":"integer"},"answerIterations":{"type":"integer"},"summaryCharacters":{"type":"integer"},
            "communicationTopology":{"type":"string","enum":["Open","Hierarchy","SharedLead","WorkDependency","SharedLeadOrDependency"]},
            "wakeOnBlockingRequest":{"type":"boolean"},"reset":{"type":"boolean"},"evidenceRunId":{"type":"string"}
            """, "\"responsibilityId\",\"expectedVersion\",\"reason\""),
        Tool("graph_rebind_model", "Lead binds a responsibility to an operator-approved model for subsequent runs. Use graph_organization for the current version and approved models. Use an empty model to restore the project model. Explain why the change is appropriate and cite a settled run if available.", "\"responsibilityId\":" + S + ",\"model\":" + S + ",\"expectedVersion\":{\"type\":\"integer\"},\"reason\":" + S + ",\"evidenceRunId\":" + S, "\"responsibilityId\",\"model\",\"expectedVersion\",\"reason\""),
        Tool("graph_reorganize", "Reorganize commitments at an idle checkpoint and specify a measurable review of the change. Rescope, Promote and Demote keep the same ID. Preserve unfinished tickets. Only ProjectLead executes topology changes. Explain why L0-L2 are insufficient and estimate costs and benefit in the same unit.", """
            "expectedVersion":{"type":"integer"},"reason":{"type":"string"},
            "plan":{"type":"object","additionalProperties":false,"properties":{
              "operation":{"type":"string","enum":["Rescope","Promote","Demote","Spawn","Retire","Split","Merge"]},
              "sources":{"type":"array","items":{"type":"string"}},
              "responsibilities":{"type":"array","items":{"type":"object","additionalProperties":false,"properties":{
                "id":{"type":"string"},"role":{"type":"string","enum":["Executor","ScopeLead"]},
                "moduleIds":{"type":"array","items":{"type":"string"}},"ticketId":{"type":"string"},
                "additionalTicketIds":{"type":"array","items":{"type":"string"}}
              },"required":["id","role","moduleIds"]}},
              "requests":{"type":"array","items":{"type":"object","additionalProperties":false,"properties":{
                "messageId":{"type":"string"},"recipientId":{"type":"string"},"responsibleSenderId":{"type":"string"}
              },"required":["messageId"]}},
              "estimate":{"type":"object","additionalProperties":false,"properties":{
                "unit":{"type":"string"},"expectedBenefit":{"type":"number"},"handoffCost":{"type":"number"},
                "coordinationCost":{"type":"number"},"stabilityCost":{"type":"number"},"lowerLevelAssessment":{"type":"string"},
                "evidenceRunId":{"type":"string"},"modelCapacityConcern":{"type":"boolean","description":"True if the reorganization addresses model capacity. Cite an alternate-model trial when the project requires one."}
              },"required":["unit","expectedBenefit","handoffCost","coordinationCost","stabilityCost","lowerLevelAssessment"]},
              "review":{"type":"object","additionalProperties":false,"properties":{
                "metric":{"type":"string","enum":["RunsPerTicket","RunMillisecondsPerTicket","TokensPerTicket"]},
                "target":{"type":"string","enum":["AtMost","AtLeast","DecreaseBy","IncreaseBy"]},
                "value":{"type":"number","description":"Absolute metric value or amount of change, in the metric's units"},
                "afterCompletedTickets":{"type":"integer"},"baselineTickets":{"type":"integer"}
              },"required":["metric","target","value","afterCompletedTickets"]}
            },"required":["operation","sources","responsibilities","requests","estimate"]}
            """, "\"expectedVersion\",\"plan\",\"reason\""),
        Tool("graph_ack_handoff", "Confirm the complete host-issued commitment list for a pending handoff to your responsibility. Read its factual references before accepting the commitments.", "\"handoffId\":" + S + ",\"commitments\":" + A, "\"handoffId\",\"commitments\""),
        Tool("graph_delegate", "Lead delegates one execution responsibility. Existing responsibilities are preserved. No TicketLead role exists.", "\"responsibilityId\":" + S + ",\"role\":{\"type\":\"string\",\"enum\":[\"Executor\",\"ScopeLead\"]},\"ticketId\":" + S + ",\"moduleIds\":" + A + ",\"expectedVersion\":{\"type\":\"integer\"},\"reason\":" + S, "\"responsibilityId\",\"moduleIds\",\"expectedVersion\",\"reason\""),
        Tool("graph_delegate_work", "Lead creates a scoped Executor ticket, assigns its owner and records existing prerequisites atomically. Use this for new implementation work. Read graph_organization for expectedVersion.", "\"title\":" + S + ",\"goal\":" + S + ",\"moduleIds\":" + A + ",\"acceptance\":" + A + ",\"dependsOnTicketIds\":" + A + ",\"expectedVersion\":{\"type\":\"integer\"},\"reason\":" + S, "\"title\",\"goal\",\"moduleIds\",\"acceptance\",\"dependsOnTicketIds\",\"expectedVersion\",\"reason\""),
        Tool("graph_dependency", "Lead records an explicit work prerequisite; module relationships are not work dependencies.", "\"ticketId\":" + S + ",\"dependsOnTicketId\":" + S + ",\"remove\":{\"type\":\"boolean\"},\"reason\":" + S, "\"ticketId\",\"dependsOnTicketId\",\"remove\",\"reason\""),
        Tool("graph_send", "Choose Notify for awareness or Request when an answer or action is needed. A Request may declare purpose Fact, Decision or Action for routing. Link shared facts by Graph ID. Set completionTicketId to confirm Done. A blocking Request targets one responsible lead and names the current Executor ticket as blocksTicketId. Under LeadTriage, human requests require humanDecision.", "\"recipientId\":" + S + ",\"communication\":{\"type\":\"string\",\"enum\":[\"Notify\",\"Request\"]},\"purpose\":{\"type\":\"string\",\"enum\":[\"Fact\",\"Decision\",\"Action\"]},\"targetTicketId\":" + S + ",\"targetModuleId\":" + S + ",\"targetRole\":{\"type\":\"string\",\"enum\":[\"ProjectLead\",\"ScopeLead\",\"Executor\"]},\"humanRecipient\":{\"type\":\"boolean\"},\"humanDecision\":{\"type\":\"string\",\"enum\":[\"Goal\",\"Direction\",\"HighRiskAuthorization\",\"FinalAcceptance\"]},\"ticketId\":" + S + ",\"blocksTicketId\":" + S + ",\"completionTicketId\":" + S + ",\"moduleId\":" + S + ",\"kind\":" + S + ",\"text\":" + S + ",\"revision\":{\"type\":\"integer\"}," + References, "\"humanRecipient\",\"communication\",\"kind\",\"text\",\"revision\""),
        Tool("graph_assign_request", "Lead assigns one owner to an open nonblocking internal request while preserving the original address. The current communication route and scope must allow it.", "\"messageId\":" + S + ",\"recipientId\":" + S + ",\"expectedVersion\":{\"type\":\"integer\"},\"reason\":" + S, "\"messageId\",\"recipientId\",\"expectedVersion\",\"reason\""),
        Tool("graph_release_responsibility", "ProjectLead removes an unused responsibility. Use graph_reorganize for explicit retirement or to transfer ongoing work.", "\"responsibilityId\":" + S + ",\"expectedVersion\":{\"type\":\"integer\"},\"reason\":" + S, "\"responsibilityId\",\"expectedVersion\",\"reason\""),
        Tool("graph_resolve_request", "Resolve, decline or cancel a collaboration request. When the request has completionTicketId, cite the completed work using VerificationReceipt entry IDs or, if requestCompletion is AcceptedWork, the completed Run ID. This records correspondence only.", "\"messageId\":" + S + ",\"status\":{\"type\":\"string\",\"enum\":[\"Resolved\",\"Declined\",\"Cancelled\"]},\"reason\":" + S + "," + References, "\"messageId\",\"status\",\"reason\""),
        Tool("graph_inbox", "Read this host-issued responsibility's addressed messages in bounded pages. Without since, returns only mail after your read cursor and advances it; pass since:0 to page through history.", "\"since\":{\"type\":\"integer\"},\"limit\":{\"type\":\"integer\"}"),
        Tool("graph_reference", "Read one exact shared Entry, Run, Patch or VerificationReceipt by ID. Use the entry ID for Patch and VerificationReceipt.", "\"kind\":" + ReferenceKind + ",\"id\":" + S, "\"kind\",\"id\""),
        Tool("graph_read", "Read a bounded project graph index by default. Page modules/entries explicitly or request full:true for the entire unabridged snapshot. Counts and omitted fields are explicit; pin revision for stable pages.", "\"revision\":{\"type\":\"integer\"},\"full\":{\"type\":\"boolean\"},\"moduleOffset\":{\"type\":\"integer\"},\"moduleLimit\":{\"type\":\"integer\"},\"includeEntries\":{\"type\":\"boolean\"},\"entryOffset\":{\"type\":\"integer\"},\"entryLimit\":{\"type\":\"integer\"}"),
        Tool("graph_context", "Read project context focused on a module or ticket; historical data stays at its revision.", "\"moduleId\":" + S + ",\"ticketId\":" + S + ",\"revision\":{\"type\":\"integer\"}"),
        Tool("graph_upsert_module", "Propose a sourced module definition within the human project mandate. Changes are attributed to agent.", "\"id\":" + S + ",\"parentId\":" + S + ",\"name\":" + S + ",\"summary\":" + S + ",\"sourcePaths\":" + A + "," + V, "\"name\",\"summary\",\"sourcePaths\",\"expectedRevision\""),
        Tool("graph_remove_module", "Remove an unreferenced leaf module; historical versions remain.", "\"moduleId\":" + S + "," + V, "\"moduleId\",\"expectedRevision\""),
        Tool("graph_upsert_relation", "Record an explicit sourced relation; never guess an unknown dependency.", "\"id\":" + S + ",\"sourceId\":" + S + ",\"targetId\":" + S + ",\"kind\":" + S + ",\"label\":" + S + "," + V, "\"sourceId\",\"targetId\",\"kind\",\"label\",\"expectedRevision\""),
        Tool("graph_remove_relation", "Remove a relation while keeping its history.", "\"relationId\":" + S + "," + V, "\"relationId\",\"expectedRevision\""),
        Tool("graph_create_ticket", "Create a concrete follow-up ticket with exact acceptance conditions under the current human purpose; does not accept or launch it.", "\"title\":" + S + ",\"goal\":" + S + ",\"moduleIds\":" + A + ",\"acceptance\":" + A, "\"title\",\"goal\",\"moduleIds\",\"acceptance\""),
        Tool("graph_add_entry", "Record agent correspondence or suggestions. This cannot record a human decision or alter purpose.", "\"ticketId\":" + S + ",\"moduleId\":" + S + ",\"kind\":{\"type\":\"string\",\"enum\":[\"message\",\"suggestion\",\"note\"]},\"text\":" + S + ",\"reference\":" + S, "\"kind\",\"text\""),
        Tool("graph_evidence", "Record an agent evidence claim for an exact criterion and real reference. In-flight claims mature only after that run settles. Human acceptance is separate.", "\"ticketId\":" + S + ",\"runId\":" + S + ",\"kind\":{\"type\":\"string\",\"enum\":[\"artifact\",\"test\",\"review\",\"note\"]},\"criterion\":" + S + ",\"reference\":" + S + ",\"passed\":{\"type\":\"boolean\"}", "\"ticketId\",\"runId\",\"kind\",\"criterion\",\"reference\",\"passed\"")
    ];

    private static readonly HashSet<string> PureReadTools = new(StringComparer.Ordinal)
    {
        "graph_read", "graph_context", "graph_organization", "graph_metrics", "graph_reviews", "graph_reference"
    };

    private static readonly HashSet<string> UnboundReadTools = new(StringComparer.Ordinal)
    {
        "graph_read", "graph_context", "graph_organization", "graph_metrics", "graph_reference"
    };

    private static readonly HashSet<string> ExecutorTools = new(StringComparer.Ordinal)
    {
        "graph_read", "graph_context", "graph_organization", "graph_metrics", "graph_reference",
        "graph_inbox", "graph_ack_handoff", "graph_send", "graph_resolve_request",
        "graph_propose_validation", "graph_add_entry", "graph_evidence"
    };

    public bool IsToolExposed(string name)
    {
        if (_identity is null) return UnboundReadTools.Contains(name);
        if (_identity.RequestBatch is not null) return IsAnswerTool(name);
        return _identity.Role switch
        {
            GraphExecutionRole.Executor => ExecutorTools.Contains(name),
            GraphExecutionRole.ScopeLead => name != "graph_release_responsibility",
            GraphExecutionRole.ProjectLead => true,
            _ => UnboundReadTools.Contains(name)
        };
    }

    public IReadOnlyList<PureToolDefinition> ExposedDefinitions =>
        Definitions.Where(d => IsToolExposed(d.Name)).ToArray();

    internal static CapabilityDescriptor Describe(PureToolDefinition definition)
    {
        var readOnly = PureReadTools.Contains(definition.Name);
        return new CapabilityDescriptor(definition, readOnly ? ToolEffect.Read : ToolEffect.Session, TrustTier.Kernel)
        {
            Source = ToolSource.Extension,
            Origin = "host:graph",
            TracksOwnCheckpoints = true,
            Resources = [new("graph:authority", readOnly ? ResourceAccess.Read : ResourceAccess.Exclusive)]
        };
    }

    /// <summary>宿主注入能力：按当前角色裁剪工具面，并以准确效应与资源锁登记（不触发工作区影子 Git 快照）。</summary>
    public IEnumerable<Capability> Capabilities =>
        Definitions.Where(d => IsToolExposed(d.Name)).Select(d => new Capability(Describe(d), ExecuteAsync));

    public Task<PureToolResult> ExecuteAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            if (_projectPath is null) return ExecuteCore(call, cancellationToken);
            if (_service is GraphProjectService concrete)
                return concrete.InProjectScope(_projectPath, () => ExecuteCore(call, cancellationToken));
            if (GraphStorage.PathKey(_service.ReadSnapshot().ProjectPath) != GraphStorage.PathKey(_projectPath))
                throw new InvalidOperationException("The tool's project scope changed.");
            return ExecuteCore(call, cancellationToken);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
        { return Task.FromResult(new PureToolResult(call.Id, false, e.Message)); }
    }

    private Task<PureToolResult> ExecuteCore(PureToolCall call, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_service.ReadOptions().Enabled) throw new InvalidOperationException("Graph is disabled.");
            var registration = Definitions.SingleOrDefault(r => r.Name == call.Name)
                ?? throw new ArgumentException("Unknown Graph tool: " + call.Name);
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var data = document.RootElement;
            using var schema = JsonDocument.Parse(registration.ParametersJsonSchema);
            Validate(data, schema.RootElement);
            ValidateExecutionIdentity(call.Name, data);
            var revision = Integer(data, "revision");
            if (call.Name == "graph_reference")
                return Success(call, GraphStorage.Serialize(((GraphProjectService)_service).ReadMessageReference(
                    new(Enum.Parse<GraphReferenceKind>(Required(data, "kind")), Required(data, "id")))));
            if (call.Name == "graph_read")
            {
                var snapshot = GraphProjectService.WithoutCorrespondence(_service.ReadSnapshot(revision));
                var full = data.TryGetProperty("full", out var fullValue) && fullValue.GetBoolean();
                if (full)
                {
                    if (data.EnumerateObject().Any(p => p.Name is not ("revision" or "full")))
                        throw new ArgumentException("full:true cannot be combined with paging or includeEntries; it returns the complete snapshot.");
                    return Success(call, GraphStorage.Serialize(snapshot));
                }
                return Success(call, GraphReadIndex.Build(snapshot, PageNumber(data, "moduleOffset", 0, 0, int.MaxValue),
                    PageNumber(data, "moduleLimit", 24, 1, 100), data.TryGetProperty("includeEntries", out var include) && include.GetBoolean(),
                    PageNumber(data, "entryOffset", 0, 0, int.MaxValue), PageNumber(data, "entryLimit", 16, 1, 100)));
            }
            if (call.Name == "graph_organization")
            {
                var organization = (GraphProjectService)_service;
                var state = organization.ReadOrganizationSnapshot();
                var options = _service.ReadOptions();
                return Success(call, GraphStorage.Serialize(new { state.ProjectId, state.Version, state.Responsibilities, state.Dependencies,
                    state.Settings, options.Adaptation, options.Reorganization, options.Model, gates = organization.ReadGates(),
                    handoffs = state.Handoffs.Where(h => h.ResponsibilityId == _identity?.ResponsibilityId).ToArray(),
                    messageCount = state.Messages.Length, inbox = "Use graph_inbox to read addressed messages; organization does not broadcast private correspondence." }));
            }
            if (call.Name == "graph_metrics")
                return Success(call, GraphStorage.Serialize(GraphExecutionMetrics.Read(_service.ReadSnapshot())));
            if (call.Name == "graph_reviews")
            {
                if (_identity?.Role is not (GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead))
                    throw new InvalidOperationException("A lead run is required to read organization reviews.");
                return Success(call, GraphStorage.Serialize(((GraphProjectService)_service).ReadOrganizationReviews(Text(data, "changeId"), _identity)));
            }
            if (call.Name == "graph_configure_gates")
            {
                var updated = ((GraphProjectService)_service).ConfigureGates(call.Id, Integer(data, "expectedVersion")!.Value,
                    data.GetProperty("policy"), Required(data, "reason"), Text(data, "evidenceRunId"), _identity!);
                return Success(call, GraphStorage.Serialize(updated));
            }
            if (call.Name == "graph_reorganize")
            {
                var plan = GraphStorage.Deserialize<GraphReorganizationPlan>(data.GetProperty("plan").GetRawText());
                var updated = ((GraphProjectService)_service).Reorganize(call.Id, Integer(data, "expectedVersion")!.Value, plan,
                    Required(data, "reason"), _identity!);
                return Success(call, GraphStorage.Serialize(new { updated.Version, updated.Responsibilities,
                    handoffs = updated.Handoffs.Where(h => plan.Responsibilities.Any(member => member.Id == h.ResponsibilityId))
                        .Select(h => new { h.Id, h.ResponsibilityId, h.AcceptedRunId }) }));
            }
            if (call.Name == "graph_ack_handoff")
                return Success(call, GraphStorage.Serialize(((GraphProjectService)_service).AcknowledgeHandoff(call.Id,
                    Required(data, "handoffId"), Strings(data, "commitments"), _identity!)));
            if (call.Name is "graph_tune_communication" or "graph_rebind_model")
            {
                var organization = (GraphProjectService)_service;
                var target = Required(data, "responsibilityId");
                var version = Integer(data, "expectedVersion")!.Value;
                var reason = Required(data, "reason");
                var evidence = Text(data, "evidenceRunId");
                var after = call.Name == "graph_tune_communication"
                    ? organization.TuneCommunication(call.Id, version, target,
                        OptionalInt(data, "answerBatchSize"), OptionalInt(data, "answerIterations"), OptionalInt(data, "summaryCharacters"),
                        Text(data, "communicationTopology") is { } mode ? Enum.Parse<GraphCommunicationTopology>(mode) : null,
                        data.TryGetProperty("wakeOnBlockingRequest", out var wake) ? wake.GetBoolean() : null,
                        data.TryGetProperty("reset", out var reset) && reset.GetBoolean(),
                        reason, evidence, _identity!)
                    : organization.RebindModel(call.Id, version, target, Required(data, "model"), reason, evidence, _identity!);
                return Success(call, GraphStorage.Serialize(new { after.Version, responsibilityId = target,
                    settings = after.Settings.SingleOrDefault(item => item.ResponsibilityId == target) }));
            }
            if (call.Name == "graph_release_responsibility")
            {
                var organization = (GraphProjectService)_service;
                var before = organization.ReadOrganizationSnapshot();
                var id = Required(data, "responsibilityId");
                var owner = before.Responsibilities.SingleOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("Unknown responsibility.");
                if (_identity?.Role != GraphExecutionRole.ProjectLead || owner.OwnedTickets.Any() || owner.ModuleIds.Length > 0)
                    throw new InvalidOperationException("Use graph_reorganize to retire a delegated responsibility.");
                var after = organization.ApplyOrganization(call.Id, Integer(data, "expectedVersion")!.Value,
                    Required(data, "reason"), before.Responsibilities.Where(r => r.Id != id).ToArray(), [id], _identity);
                return Success(call, GraphStorage.Serialize(new { after.Version, status = "released" }));
            }
            if (call.Name is "graph_delegate" or "graph_dependency" or "graph_send" or "graph_inbox" or "graph_resolve_request" or "graph_assign_request")
            {
                var organization = (GraphProjectService)_service;
                if (_identity is null) throw new InvalidOperationException("Addressed agent communication requires a host-issued identity.");
                object response;
                switch (call.Name)
                {
                    case "graph_delegate":
                        var member = new GraphResponsibility(Required(data, "responsibilityId"), Text(data, "role") is { } delegatedRole ? Enum.Parse<GraphExecutionRole>(delegatedRole) : GraphExecutionRole.Executor, Strings(data, "moduleIds"), Text(data, "ticketId"));
                        if (member.Role == GraphExecutionRole.Executor && member.TicketId is null)
                            throw new InvalidOperationException("Execution delegation requires a ticket; a scoped lead may own a module scope without one.");
                        response = organization.DelegateResponsibility(call.Id, Integer(data, "expectedVersion")!.Value,
                            Required(data, "reason"), member, _identity);
                        break;
                    case "graph_dependency": response = organization.SetWorkDependency(call.Id, Required(data, "ticketId"), Required(data, "dependsOnTicketId"), data.GetProperty("remove").GetBoolean(), Required(data, "reason"), _identity); break;
                    case "graph_send":
                        var sent = organization.SendOrganizationMessage(call.Id, new GraphMessageDraft(Text(data, "recipientId") ?? "",
                            data.GetProperty("humanRecipient").GetBoolean(), Required(data, "kind"), Required(data, "text"),
                            Text(data, "ticketId"), Text(data, "moduleId"), Integer(data, "revision")!.Value)
                        {
                            Communication = Enum.Parse<GraphCommunicationKind>(Required(data, "communication")),
                            Purpose = Text(data, "purpose") is { } purpose ? Enum.Parse<GraphRequestPurpose>(purpose) : null,
                            HumanDecision = Text(data, "humanDecision") is { } category ? Enum.Parse<GraphHumanDecision>(category) : null,
                            BlocksTicketId = Text(data, "blocksTicketId"),
                            CompletionTicketId = Text(data, "completionTicketId"),
                            References = ReadReferences(data),
                            Address = Text(data, "targetTicketId") is not null || Text(data, "targetModuleId") is not null || Text(data, "targetRole") is not null
                                ? new GraphMessageAddress(Text(data, "targetTicketId"), Text(data, "targetModuleId"), Text(data, "targetRole") is { } role ? Enum.Parse<GraphExecutionRole>(role) : null) : null
                        }, _identity);
                        var delivered = sent.Messages.Last();
                        response = new { sent.Version, status = "recorded", messageId = delivered.Id, delivered.Content.RecipientId,
                            delivered.Content.Communication, delivered.Content.HumanRecipient, delivered.Content.Address,
                            delivered.RoutedForLeadTriage, delivered.FallbackRecipientId, recipients = organization.ResolveMessageRecipients(sent, delivered) };
                        break;
                    case "graph_assign_request":
                        response = organization.AssignOrganizationRequest(call.Id, Required(data, "messageId"), Required(data, "recipientId"),
                            Integer(data, "expectedVersion")!.Value, Required(data, "reason"), _identity);
                        break;
                    case "graph_resolve_request":
                        response = organization.ResolveOrganizationRequestWithReferences(call.Id, Required(data, "messageId"),
                            Enum.Parse<GraphRequestStatus>(Required(data, "status")), Required(data, "reason"), ReadReferences(data), _identity);
                        break;
                    case "graph_inbox":
                        response = organization.ReadOrganizationInboxPage(_identity.ResponsibilityId, _identity,
                            Integer(data, "since"), Integer(data, "limit") is { } limit ? (int)Math.Clamp(limit, 1, 100) : null);
                        break;
                    default: throw new InvalidOperationException("Unknown organization operation.");
                }
                if (call.Name is "graph_delegate" or "graph_dependency") organization.WakeOrganizationQueue();
                return Success(call, GraphStorage.Serialize(response is GraphOrganizationSnapshot updated
                    ? new { updated.Version, status = "recorded", inbox = "Use graph_inbox for your addressed correspondence." }
                    : response));
            }
            if (call.Name == "graph_context")
            {
                var module = Text(data, "moduleId");
                var ticket = Text(data, "ticketId");
                return Success(call, _identity is not null && _service is GraphProjectService scopedService
                    ? scopedService.BuildExecutionContext(module, ticket, revision, _identity.ResponsibilityId)
                    : _service.BuildContext(module, ticket, revision));
            }
            if (_service is not GraphProjectService concrete)
                throw new InvalidOperationException("This Graph service cannot provide an authenticated agent mutation scope.");
            var result = concrete.ExecuteAgentCommand(call.Id, GraphStorage.Serialize(new { call.Name, arguments = data.Clone() }), Integer(data, "expectedRevision"), () =>
            {
                switch (call.Name)
                {
                    case "graph_propose_validation":
                        var proposal = new GraphValidationProposal(_identity!.TicketId, _identity.RunId,
                            Required(data, "executable"), Strings(data, "arguments"), PageNumber(data, "timeoutSeconds", 120, 1, 86400),
                            Strings(data, "coveredCriteria"), Required(data, "reason"));
                        if (!System.IO.Path.IsPathFullyQualified(proposal.Executable) || proposal.CoveredCriteria.Length == 0 ||
                            proposal.CoveredCriteria.Any(c => !_service.ReadSnapshot().Tickets.Single(t => t.Id == _identity.TicketId).Acceptance.Contains(c, StringComparer.Ordinal)))
                            throw new ArgumentException("Validation requires an absolute executable and exact current criterion coverage.");
                        _service.AddEntry(_identity.TicketId, null, "validation-proposal", GraphStorage.Serialize(proposal));
                        return new { status = "proposed-not-executed", proposal.RunId };
                    case "graph_upsert_module": return _service.UpsertModule(Text(data, "id"), Text(data, "parentId"), Required(data, "name"), Required(data, "summary"), Strings(data, "sourcePaths"));
                    case "graph_remove_module": _service.RemoveModule(Required(data, "moduleId")); return new { status = "removed" };
                    case "graph_upsert_relation": return _service.UpsertRelation(Text(data, "id"), Required(data, "sourceId"), Required(data, "targetId"), Required(data, "kind"), Required(data, "label"));
                    case "graph_remove_relation": _service.RemoveRelation(Required(data, "relationId")); return new { status = "removed" };
                    case "graph_create_ticket": return _service.CreateTicket(Required(data, "title"), Required(data, "goal"), Strings(data, "moduleIds"), Strings(data, "acceptance"));
                    case "graph_delegate_work":
                        return concrete.DelegateNewWork(call.Id, Integer(data, "expectedVersion")!.Value, Required(data, "reason"),
                            Required(data, "title"), Required(data, "goal"), Strings(data, "moduleIds"), Strings(data, "acceptance"),
                            Strings(data, "dependsOnTicketIds"), _identity!);
                    case "graph_add_entry":
                        var kind = Required(data, "kind");
                        if (kind is not ("message" or "suggestion" or "note")) throw new ArgumentException("Model entries cannot record human decisions.");
                        _service.AddEntry(Text(data, "ticketId"), Text(data, "moduleId"), kind, Required(data, "text"), Text(data, "reference"));
                        return new { status = "recorded", actor = "agent" };
                    case "graph_evidence": return concrete.RecordAgentEvidence(Required(data, "ticketId"), Required(data, "runId"), Required(data, "kind"), Required(data, "criterion"), Required(data, "reference"), data.GetProperty("passed").GetBoolean());
                    default: throw new ArgumentException("Unknown model action.");
                }
            });
            return Success(call, result);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or JsonException or System.IO.IOException or Microsoft.Data.Sqlite.SqliteException)
        { return Task.FromResult(new PureToolResult(call.Id, false, e.Message)); }
    }

    private void ValidateExecutionIdentity(string name, JsonElement data)
    {
        if (_identity?.RequestBatch is not null && !IsAnswerTool(name))
            throw new InvalidOperationException("A request answer run can only read project facts and answer its assigned requests.");
        if (name is "graph_read" or "graph_context" or "graph_organization" or "graph_metrics" or "graph_reviews" or "graph_reference") return;
        if (_identity is null)
            throw new InvalidOperationException("Graph mutations require a host-issued execution identity; ordinary discussions are read-only.");
        var run = _service.ReadSnapshot().Runs.SingleOrDefault(r => r.Id == _identity.RunId && r.TicketId == _identity.TicketId);
        if (run is null || run.Status != "Running")
            throw new InvalidOperationException("The host execution identity is no longer active.");
        if (name is "graph_ack_handoff" or "graph_inbox") return;
        if (!AllowsHandoffEffects()) throw new InvalidOperationException("Acknowledge every pending handoff before making changes.");
        if (name is "graph_send" or "graph_inbox" or "graph_resolve_request" or "graph_propose_validation") return;
        if (name == "graph_evidence")
        {
            if (Required(data, "ticketId") != _identity.TicketId || Required(data, "runId") != _identity.RunId)
                throw new InvalidOperationException("Evidence must belong to this execution, not another worker.");
            return;
        }
        if (name == "graph_add_entry")
        {
            if (Text(data, "ticketId") is { } target && target != _identity.TicketId)
                throw new InvalidOperationException("Use addressed communication for another work item.");
            return;
        }
        if (_identity.Role is not (GraphExecutionRole.ProjectLead or GraphExecutionRole.ScopeLead))
            throw new InvalidOperationException("Executors submit results and suggestions; only a responsible lead can organize work or architecture.");
        if (_identity.Role == GraphExecutionRole.ScopeLead)
        {
            if (name is "graph_delegate" or "graph_dependency" or "graph_release_responsibility" or
                "graph_configure_gates" or "graph_tune_communication" or "graph_rebind_model" or "graph_reorganize" or "graph_assign_request") return; // Domain service checks all affected scopes.
            var scope = _identity.ModuleIds.ToHashSet(StringComparer.Ordinal);
            var targets = name switch
            {
                "graph_create_ticket" or "graph_delegate_work" => Strings(data, "moduleIds"),
                "graph_upsert_relation" => new[] { Required(data, "sourceId"), Required(data, "targetId") },
                "graph_remove_module" => new[] { Required(data, "moduleId") },
                "graph_upsert_module" => new[] { Text(data, "id"), Text(data, "parentId") }.Where(x => x is not null).Cast<string>().ToArray(),
                "graph_remove_relation" => _service.ReadSnapshot().Relations.Where(r => r.Id == Required(data, "relationId"))
                    .SelectMany(r => new[] { r.SourceId, r.TargetId }).ToArray(),
                _ => Array.Empty<string>()
            };
            if (targets.Length == 0 || targets.Any(id => _service is GraphProjectService scopedService
                ? !scopedService.IsModuleInScope(scope, id) : !scope.Contains(id)))
                throw new InvalidOperationException("This change crosses the delegated architecture scope.");
        }
    }

    internal static bool IsAnswerTool(string name) =>
        name is "graph_read" or "graph_context" or "graph_inbox" or "graph_resolve_request" or "graph_ack_handoff" or "graph_reference";

    internal bool AllowsHandoffEffects() => _identity is not null && (_service is not GraphProjectService service ||
        (_projectPath is null ? service.IsHandoffAcknowledged(_identity) :
            service.InProjectScope(_projectPath, () => service.IsHandoffAcknowledged(_identity))));

    private static void Validate(JsonElement data, JsonElement schema)
    {
        if (data.ValueKind != JsonValueKind.Object) throw new ArgumentException("Tool arguments must be an object.");
        var properties = schema.GetProperty("properties");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new ArgumentException("Duplicate tool argument: " + property.Name);
            if (!properties.TryGetProperty(property.Name, out var rule)) throw new ArgumentException("Unsupported tool argument: " + property.Name);
            var expected = rule.GetProperty("type").GetString();
            if (expected == "string" && property.Value.ValueKind != JsonValueKind.String
                || expected == "array" && property.Value.ValueKind != JsonValueKind.Array
                || expected == "integer" && !property.Value.TryGetInt64(out _)
                || expected == "object" && property.Value.ValueKind != JsonValueKind.Object
                || expected == "boolean" && property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ArgumentException("Invalid tool argument type: " + property.Name);
            if (rule.TryGetProperty("enum", out var choices) && !choices.EnumerateArray().Any(v => v.GetString() == property.Value.GetString()))
                throw new ArgumentException("Invalid tool argument value: " + property.Name);
            if (expected == "array")
            {
                var items = rule.GetProperty("items");
                var itemType = items.GetProperty("type").GetString();
                foreach (var item in property.Value.EnumerateArray())
                    if (itemType == "object") Validate(item, items);
                    else if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("Invalid tool array item: " + property.Name);
            }
        }
        foreach (var name in schema.GetProperty("required").EnumerateArray())
            if (!data.TryGetProperty(name.GetString()!, out _)) throw new ArgumentException("Missing tool argument: " + name.GetString());
    }

    private static Task<PureToolResult> Success(PureToolCall call, string json) => Task.FromResult(new PureToolResult(call.Id, true, json));
    private static string? Text(JsonElement data, string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Required(JsonElement data, string name) => Text(data, name) ?? throw new ArgumentException("Missing argument: " + name);
    private static long? Integer(JsonElement data, string name) => data.TryGetProperty(name, out var value) ? value.GetInt64() : null;
    private static int? OptionalInt(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var value)) return null;
        return value.TryGetInt32(out var number) ? number : throw new ArgumentOutOfRangeException(name);
    }
    private static string[] Strings(JsonElement data, string name) => data.GetProperty(name).EnumerateArray().Select(v => v.GetString()!).ToArray();
    private static GraphReference[]? ReadReferences(JsonElement data) => data.TryGetProperty("references", out var references)
        ? GraphStorage.Deserialize<GraphReference[]>(references.GetRawText()) : null;
    private static int PageNumber(JsonElement data, string name, int fallback, int minimum, int maximum)
    {
        var value = Integer(data, name) ?? fallback;
        if (value < minimum || value > maximum) throw new ArgumentOutOfRangeException(name, $"Use {minimum}..{maximum}.");
        return (int)value;
    }
}
