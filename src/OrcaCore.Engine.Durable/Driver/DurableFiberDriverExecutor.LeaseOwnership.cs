using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private static DurableResourceLeaseOwner LeaseOwner(InstanceId instanceId, StructuredExecutionState execution,
        DurableOwnedObligationState lease) => new(instanceId, checked((int)execution.ContinueAsNewGeneration),
            lease.ObligationId, lease.FiberId, lease.ScopeId ?? "root", lease.HolderKey!, lease.ProtectionToken!);

    private static ValueTask ReportActivationAsync(DurableDriverContext context, StructuredExecutionState execution,
        DurableOwnedObligationState lease, StreamVersion workflowVersion, DurableResourceLeaseProof? proof,
        IReadOnlyList<ResourcePoolTicket> fallbackTickets, CancellationToken cancellationToken) =>
        context.Processor.ReportLeaseBarrierAsync(DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted,
            context.InstanceId, checked((int)execution.ContinueAsNewGeneration), lease.ObligationId, lease.FiberId,
            lease.ScopeId ?? "root", lease.ProtectionToken!, workflowVersion.Value, proof?.Tickets ?? fallbackTickets,
            cancellationToken, proof?.Position);

    private async Task<DurableSegmentResult?> EnsureLeaseConfirmedAsync(DurableDriverContext context,
        StructuredExecutionState execution, TState state, List<DurableOwnedObligationState> ownedObligations,
        DurableOwnedObligationState lease, StreamVersion currentVersion, CancellationToken cancellationToken)
    {
        if (!context.Processor.UsesSerializedLeaseOwnership) return null;
        var current = await ReloadAggregateAsync(context, cancellationToken).ConfigureAwait(false);
        if (current.StreamVersion != currentVersion)
            return new(DurableSegmentOutcome.Conflict, "Workflow moved before active ownership confirmation.");
        var tickets = CommittedLeaseTickets(current, lease.HolderKey!);
        if (await context.Processor.ConfirmLeaseOwnershipAsync(LeaseOwner(context.InstanceId, execution, lease),
                currentVersion.Value, tickets, cancellationToken).ConfigureAwait(false)) return null;
        current = await ReloadAggregateAsync(context, cancellationToken).ConfigureAwait(false);
        if (current.StreamVersion != currentVersion)
            return new(DurableSegmentOutcome.Conflict, "Workflow moved during active ownership confirmation.");
        var reconciled = await ReconcileLeaseTicketsAsync(context with { Aggregate = current }, execution, state,
            ownedObligations, currentVersion, cancellationToken).ConfigureAwait(false);
        return reconciled ?? await ParkAsync(context, DurableParkReason.Poison,
            "Active lease ownership could not be confirmed for the exact current occurrence.",
            cancellationToken, currentVersion).ConfigureAwait(false);
    }
}
