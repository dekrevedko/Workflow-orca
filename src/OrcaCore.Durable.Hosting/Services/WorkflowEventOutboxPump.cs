using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Internal;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Durable.Hosting;
using System.Reflection;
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
            () => registry.Capabilities ?? throw new InvalidOperationException("The worker catalog is not installed."));
    }

    internal WorkflowEventOutboxPump(
        IWorkflowOutboxStore outboxStore,
        IWorkflowEventDispatcher dispatcher,
        IOutboxPumpObserver? observer,
        TimeProvider timeProvider,
        Func<string, int, WorkflowEventContract> resolveWriter,
        Func<WorkerCapabilities>? capabilities = null)
    {
        this.capabilities = capabilities;
        pump = new DurableOutboxPump(
            outboxStore,
            new WorkflowEventMessageDispatcher(dispatcher, resolveWriter),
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
    Func<string, int, WorkflowEventContract> resolveWriter)
    : IMessageDispatcher, IDetailedOutboxMessageDispatcher
{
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

        var result = await dispatcher.DispatchAsync(outboundEvent, cancellationToken).ConfigureAwait(false) ??
            throw new InvalidOperationException("The workflow-event dispatcher returned no result.");
        return result switch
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
    }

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
    internal const string MaterializationFailed = "workflow-event-materialization-failed";
}
