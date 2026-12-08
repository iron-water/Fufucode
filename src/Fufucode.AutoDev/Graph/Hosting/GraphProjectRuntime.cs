using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Fufucode.App.Abstractions;
using Fufucode.App.Abstractions.Graph;
using Fufucode.Core;
using Fufucode.Core.Automation;
using Fufucode.Core.Backend;
using Fufucode.AutoDev.Graph;

namespace Fufucode.App.Integration;

/// <summary>Single composition root shared by App and CLI for a Graph project's executor, service, host, and delivery coordinator.</summary>
public sealed class GraphProjectRuntime : IGraphDeliveryRuntime, IDisposable
{
    private readonly AppDataLayout _layout;
    private readonly object _resultsGate = new();
    // Intentionally process-local; deserialized receipt JSON conveys no authority.
    private readonly Dictionary<string, GraphCandidateValidation> _liveResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphIntegratedValidation> _integratedResults = new(StringComparer.Ordinal);
    private GraphDeliveryCoordinator? _coordinator;
    private bool _disposed;

    public GraphNativeExecutor Executor { get; }
    public GraphProjectService Service { get; }
    public GraphDevelopmentHost? Host { get; private set; }

    public GraphProjectRuntime(
        AppDataLayout layout,
        string projectId,
        string projectPath,
        Func<IChatSession, Task<IDisposable?>>? attachApproval = null,
        Func<string, bool>? sessionInUse = null,
        Func<string, bool>? toolAllowed = null,
        string? thinkingLevel = null,
        int? maxIterations = null,
        IReadOnlyList<string>? allowedToolNames = null,
        string? defaultBackend = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        GraphProjectService? service = null;
        Executor = new GraphNativeExecutor(
            _layout,
            request => service is null ? null : new GraphToolHandler(service, request.ProjectPath, request.Identity),
            attachApproval: attachApproval,
            sessionInUse: sessionInUse,
            authorize: request => service?.IsRunAuthorized(request.ProjectPath, request.TicketId, request.RunId) == true,
            resolveRepair: request => Host?.GetIntegrationRepairBindingAsync(request.TicketId)
                ?? Task.FromResult<GraphIntegrationRepairBinding?>(null),
            toolAllowed: toolAllowed,
            thinkingLevel: thinkingLevel,
            maxIterations: maxIterations,
            allowedToolNames: allowedToolNames,
            defaultBackend: defaultBackend);
        service = new GraphProjectService(_layout.Root, Executor);
        try
        {
            service.SetProject(projectId, projectPath);
        }
        catch
        {
            service.Dispose();
            throw;
        }
        Service = service;
    }

    public GraphDevelopmentHost AttachHost(
        Func<ManagedValidationPermission, Task<bool>>? permissionGate,
        Func<GraphIntegrationPermission, Task<bool>>? integrationGate = null,
        ManagedValidationPolicy? validationPolicy = null,
        Func<GraphPublicationPermission, Task<bool>>? publicationGate = null,
        bool enableCoordinator = false,
        bool allowPublication = true,
        bool attachRecoveryProbe = false,
        CancellationToken coordinatorToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopCoordinator();
        var host = new GraphDevelopmentHost(
            _layout,
            Service,
            permissionGate,
            integrationGate ?? (permission =>
            {
                Service.RequireDeliveryAuthorization(permission.TicketId);
                return Task.FromResult(true); // Internal integration is within the current mandate, not publication.
            }),
            validationPolicy,
            publicationGate);
        Host = host;
        if (attachRecoveryProbe)
        {
            Service.RecoveryProbe = ticket =>
            {
                var inspection = Task.Run(() => GraphRecoveryInspector.InspectAsync(_layout, Service, host, ticket)).GetAwaiter().GetResult();
                Service.RecordHostInspection(ticket, inspection);
            };
        }
        if (enableCoordinator)
            _coordinator = new GraphDeliveryCoordinator(Service, host, coordinatorToken, allowPublication);
        return host;
    }

    public static async Task<ManagedValidationPolicy> LoadRepositoryValidationPolicyOrStrictAsync(
        string projectPath, CancellationToken cancellationToken = default)
    {
        try
        {
            return await GraphDevelopmentHost.CreateRepositoryValidationPolicyAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            System.Diagnostics.Trace.TraceWarning("Graph validation remains strict: " + error.Message);
            return ManagedValidationPolicy.Strict;
        }
    }

    public async Task<GraphSnapshot> WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        GraphSnapshot snapshot;
        long observedRevision;
        do
        {
            observedRevision = Service.ReadSnapshot().Revision;
            await Service.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            if (_coordinator is { } coordinator)
                await coordinator.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
            snapshot = Service.ReadSnapshot();
        } while (snapshot.Revision != observedRevision);
        return snapshot;
    }

    public async Task<string> ValidateCandidateAsync(string ticketId, string manifestPath, string executable,
        string[] arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var host = Host ?? throw new InvalidOperationException("验证宿主未连接");
        lock (_resultsGate) _liveResults.Remove(ticketId);
        var result = await host.ValidateCandidateAsync(ticketId, manifestPath,
            new GraphValidationSpec(executable, arguments, timeout), cancellationToken).ConfigureAwait(false);
        lock (_resultsGate) _liveResults[ticketId] = result;
        return $"候选验证：{result.Receipt.Status}\n退出码：{result.Receipt.ExitCode}\n{result.Receipt.Error}\n" +
            $"合约：{result.Receipt.ContractHash}\n策略：{result.Receipt.ValidationPolicyDigest}\n" +
            "此结果不代表产品验收；集成后仍需重新验证。";
    }

    public async Task<string> IntegrateCandidateAsync(string ticketId, CancellationToken cancellationToken = default)
    {
        var host = Host ?? throw new InvalidOperationException("集成宿主未连接");
        GraphCandidateValidation? result;
        lock (_resultsGate) _liveResults.TryGetValue(ticketId, out result);
        if (result is null || !host.VerifyCurrent(result))
            throw new InvalidOperationException("需要本进程持有且仍有效的通过验证；请重新验证候选。");
        var integrated = await host.IntegrateCandidateAsync(result, cancellationToken).ConfigureAwait(false);
        lock (_resultsGate) _liveResults.Remove(ticketId);
        if (!integrated.RequiresPostIntegrationValidation)
            throw new InvalidOperationException("Integration did not provide a post-integration verification requirement.");
        var verified = await host.ValidateIntegratedAsync(result,
            new GraphValidationSpec(result.Contract.Executable, result.Contract.Arguments, result.Contract.Timeout),
            cancellationToken).ConfigureAwait(false);
        lock (_resultsGate) _integratedResults[ticketId] = verified;
        return $"候选已集成；目标验证：{verified.Receipt.Status}，退出码：{verified.Receipt.ExitCode}。\n" +
            (host.VerifyIntegratedCurrent(verified)
                ? "宿主回执仍有效；尚需明确验收覆盖范围，未自动进行产品验收。"
                : "目标验证未形成有效通过依据，工作未标记完成。") + "\n" + verified.Receipt.Error;
    }

    public async Task<string> CompleteInternalAsync(string ticketId, string[] coveredCriteria,
        string continuation, string continuationReason, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var host = Host ?? throw new InvalidOperationException("可信完成宿主未连接");
        GraphIntegratedValidation? verified;
        lock (_resultsGate) _integratedResults.TryGetValue(ticketId, out verified);
        if (verified is null)
            throw new InvalidOperationException("需要本进程完成集成后的真实验证，历史 JSON 不能作为完成凭据。");
        await host.CompleteInternalWorkAsync(verified, coveredCriteria, continuation, continuationReason, cancellationToken).ConfigureAwait(false);
        lock (_resultsGate) _integratedResults.Remove(ticketId);
        if (Service.ReadOptions().AutoPublish)
        {
            try
            {
                await host.PublishIntegratedAsync(host.GetIntegrationJournalPath(verified), cancellationToken).ConfigureAwait(false);
                return "内部工作已完成并安全发布；不代表产品或项目验收通过。";
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return "内部工作已完成，集成成果已保留；发布待处理：" + error.Message;
            }
        }
        return "内部工作已依据宿主验证与集成版本完成；不代表产品或项目验收通过。";
    }

    public void StopCoordinator()
    {
        var coordinator = Interlocked.Exchange(ref _coordinator, null);
        coordinator?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCoordinator();
        Service.Dispose();
    }
}
