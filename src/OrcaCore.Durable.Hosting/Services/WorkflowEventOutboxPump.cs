using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Internal;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Durable.Hosting;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace OrcaCore.Hosting.Services;

internal sealed class WorkflowEventOutboxPump
{
    private readonly DurableOutboxPump pump;
    private readonly Func<WorkerCapabilities>? capabilities;

    internal static WorkflowEventOutboxPump ForHost(IServiceProvider services,
        IWorkflowEventDispatcher dispatcher, TimeProvider timeProvider)
    {
        var bindings = services.GetRequiredService<Engine.Durable.Definitions.DurableContractBindings>();
        var registry = services.GetRequiredService<Engine.Durable.Definitions.DurableDefinitionRegistry>();
        return new WorkflowEventOutboxPump(
            services.GetRequiredService<IWorkflowOutboxStore>(), dispatcher,
            services.GetService<IOutboxPumpObserver>(), timeProvider, bindings.ResolveWriter,
            () => registry.Capabilities ?? throw new InvalidOperationException("The worker catalog is not installed."),
            services.GetRequiredService<IWorkflowContractCatalog>() as IExternalDispatchGuard ??
                throw new NotSupportedException("The durable provider does not support fenced external sends."));
    }

    internal WorkflowEventOutboxPump(
        IWorkflowOutboxStore outboxStore,
        IWorkflowEventDispatcher dispatcher,
        IOutboxPumpObserver? observer,
        TimeProvider timeProvider,
        Func<string, int, WorkflowEventContract> resolveWriter,
        Func<WorkerCapabilities>? capabilities = null,
        IExternalDispatchGuard? guard = null)
    {
        this.capabilities = capabilities;
        pump = new DurableOutboxPump(
            outboxStore,
            new WorkflowEventMessageDispatcher(dispatcher, resolveWriter,
                guard ?? outboxStore as IExternalDispatchGuard ??
                    throw new NotSupportedException("The durable provider does not support fenced external sends.")),
            observer,
            timeProvider,
            workflowEventLane: true);
    }

    internal Task<int> PumpOnceAsync(OutboxClaimRequest request, CancellationToken cancellationToken) =>
        pump.PumpOnceAsync(
            request with
            {
                KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent),
                Capabilities = capabilities?.Invoke() ?? request.Capabilities
            },
            cancellationToken);
}

internal sealed class WorkflowEventMessageDispatcher(IWorkflowEventDispatcher dispatcher,
    Func<string, int, WorkflowEventContract> resolveWriter,
    IExternalDispatchGuard? guard = null)
    : IMessageDispatcher, IDetailedOutboxMessageDispatcher
{
    internal static string? DestinationOf(IWorkflowEventDispatcher? dispatcher) =>
        dispatcher is IDestinationBoundWorkflowEventDispatcher bound && bound.Destination is { } destination &&
        !string.IsNullOrWhiteSpace(destination) ? destination : null;

    internal static string WireDigest(Type? type) =>
        Engine.Durable.Definitions.DurableContractBindings.WireDigest(type);

    public async Task<DispatchResult> DispatchAsync(
        OutboxWrite record,
        CancellationToken cancellationToken) =>
        (await DispatchDetailedAsync(record, cancellationToken).ConfigureAwait(false)).Result;

    public async Task<OutboxDispatchOutcome> DispatchDetailedAsync(
        OutboxWrite record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!string.Equals(record.Kind, OutboxKinds.WorkflowEvent, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Only workflow-event outbox records may reach the application dispatcher.");
        }

        DurableWorkflowOutboundEventData data;
        try
        {
            data = DurableWorkflowOutboundEventCodec.Decode(record.Payload);
            if ((record.Generation != 0 || record.ContentDigest is not null || record.WorkerWriterKey is not null) &&
                (record.ContentDigest != Convert.ToHexStringLower(SHA256.HashData(record.Payload)) ||
                 record.EventIdentity != data.EventId || record.EventVersion != data.EventContractVersion))
                throw new InvalidOperationException("Publication no longer matches its committed event proof.");
            if (record.WorkerWriterKey is { } key && (data.WireSchemaDigest is null ||
                key != WorkerCapabilities.WriterKey(data.EventName, data.EventContractVersion, data.WireSchemaDigest)))
                throw new InvalidOperationException("Publication no longer matches its indexed writer.");
        }
        catch (Exception exception) when (IsPermanentMaterializationFailure(exception))
        {
            return new OutboxDispatchOutcome(DispatchResult.PermanentFailure,
                WorkflowEventDispatchFailureCodes.MaterializationFailed, exception.Message);
        }

        // A catalog read may fail or encounter a replacement store. Neither
        // condition says anything about the integrity of the persisted bytes.
        var writer = resolveWriter(data.EventName, data.EventContractVersion);
        WorkflowOutboundEvent outboundEvent;
        try
        {
            outboundEvent = DurableContractAdapter.WorkflowOutboundEvent(data, writer);
        }
        catch (Exception exception) when (IsPermanentMaterializationFailure(exception))
        {
            return new OutboxDispatchOutcome(
                DispatchResult.PermanentFailure,
                WorkflowEventDispatchFailureCodes.MaterializationFailed,
                exception.Message);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (guard is not null)
        {
            // Verify the live adapter, not just the worker snapshot used at claim.
            // The store persists possible send under the current lease before entry.
            if (!await guard.BeginSendAsync(record, DestinationOf(dispatcher), cancellationToken).ConfigureAwait(false))
                return new OutboxDispatchOutcome(DispatchResult.RetryableFailure, ReleaseOnly: true);
        }
        else if (record.DispatchAttempt != 0 || record.Generation != 0 || record.ContentDigest is not null)
        {
            throw new InvalidOperationException("A claimed publication requires a durable send gate.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = await dispatcher.DispatchAsync(outboundEvent, cancellationToken).ConfigureAwait(false) ??
                throw new InvalidOperationException("The workflow-event dispatcher returned no result.");
            return ToOutcome(result);
        }
        catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new OutboxDispatchOutcome(DispatchResult.RetryableFailure, AdapterException: error);
        }
    }

    private static OutboxDispatchOutcome ToOutcome(WorkflowEventDispatchResult result) =>
        result switch
        {
            WorkflowEventDispatchResult.Succeeded => new OutboxDispatchOutcome(DispatchResult.Success),
            WorkflowEventDispatchResult.RetryableFailure retryable => new OutboxDispatchOutcome(
                DispatchResult.RetryableFailure,
                retryable.Failure.Code,
                retryable.Failure.Detail),
            WorkflowEventDispatchResult.PermanentFailure permanent => new OutboxDispatchOutcome(
                DispatchResult.PermanentFailure,
                permanent.Failure.Code,
                permanent.Failure.Detail),
            _ => throw new InvalidOperationException("The workflow-event dispatcher returned an unknown result.")
        };

    private static bool IsPermanentMaterializationFailure(Exception exception) =>
        exception is ArgumentException or
            InvalidOperationException or
            JsonException or
            MissingMemberException or
            TargetInvocationException or
            TypeLoadException;
}

internal static class WorkflowEventDispatchFailureCodes
{
    internal const string MaterializationFailed = RecoveryRules.MaterializationFailed;
}
