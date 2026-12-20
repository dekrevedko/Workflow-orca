using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using DurableWorkflowEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Engine.Durable.Execution;

internal sealed class DurableAggregateLoader
{
    private readonly IWorkflowEventStore eventStore;

    public DurableAggregateLoader(IWorkflowEventStore eventStore)
    {
        ArgumentNullException.ThrowIfNull(eventStore);
        this.eventStore = eventStore;
    }

    public async Task<DurableWorkflowAggregate> LoadAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken) =>
        (await LoadAsync(instanceId, requireExecutionPosition: false, cancellationToken).ConfigureAwait(false)).Aggregate;

    internal Task<DurableLoadedExecutionState> LoadCommandStateAsync(
        InstanceId instanceId, CancellationToken cancellationToken) =>
        LoadAsync(instanceId, requireExecutionPosition: false, cancellationToken);

    internal Task<DurableLoadedExecutionState> LoadExecutionStateAsync(
        InstanceId instanceId, CancellationToken cancellationToken) =>
        LoadAsync(instanceId, requireExecutionPosition: true, cancellationToken);

    private async Task<DurableLoadedExecutionState> LoadAsync(
        InstanceId instanceId, bool requireExecutionPosition, CancellationToken cancellationToken)
    {
        var checkpointOption = await eventStore
            .LoadCheckpointAsync(instanceId, cancellationToken)
            .ConfigureAwait(false);
        var checkpointVersion = checkpointOption.HasValue
            ? checkpointOption.Value.StreamVersion
            : StreamVersion.Empty;
        var tail = await eventStore
            .LoadTailAsync(new WorkflowStreamId(instanceId), checkpointVersion, cancellationToken)
            .ConfigureAwait(false);

        var checkpoint = checkpointOption.HasValue ? DurableCheckpointMapper.ToAggregateCheckpoint(checkpointOption.Value) : null;
        if (checkpoint is not null)
            checkpoint = await RestoreDatesAsync(instanceId, checkpoint, cancellationToken).ConfigureAwait(false);
        var aggregate = DurableWorkflowAggregate.Rehydrate(
            instanceId,
            checkpoint,
            tail);
        if (!requireExecutionPosition || tail.Count == 0 || aggregate.IsTerminal)
            return new(checkpointOption, aggregate);
        // Only facts reconstructable against this checkpoint's blocked obligations may
        // advance the aggregate while keeping its execution envelope. Check the whole tail:
        // a safe wake does not make a later position-changing commit safe to resume.
        var baseline = DurableWorkflowAggregate.Rehydrate(instanceId, checkpoint, []);
        var needsReload = tail.FirstOrDefault(workflowEvent => !(workflowEvent switch
        {
            WorkflowStartedEvent => !checkpointOption.HasValue && ReferenceEquals(workflowEvent, tail[0]),
            WorkflowCancellationRequestedEvent or WorkflowParkedEvent or WorkflowUnparkedEvent or
                WorkflowContinuationAttemptFailedEvent or WorkflowContinuationAttemptResetEvent => true,
            WorkflowWaitMatchedEvent matched => baseline.WaitState.ActiveWaits.Any(wait => wait.WaitId.Equals(matched.WaitId)),
            WorkflowTimerFiredEvent fired => baseline.TimerState.ActiveTimers.Any(timer => timer.TimerId.Equals(fired.TimerId)),
            WorkflowTimerCancelledEvent cancelled => baseline.WaitState.ActiveWaits.Any(wait =>
                wait.TimeoutTimerId == cancelled.TimerId && tail.OfType<WorkflowWaitMatchedEvent>().Any(matched =>
                    matched.WaitId.Equals(wait.WaitId) && matched.CommandId.Equals(cancelled.CommandId))),
            WorkflowWaitCancelledEvent cancelled => baseline.WaitState.ActiveWaits.Any(wait =>
                wait.WaitId.Equals(cancelled.WaitId) && tail.OfType<WorkflowTimerFiredEvent>().Any(fired =>
                    wait.TimeoutTimerId == fired.TimerId && fired.CommandId.Equals(cancelled.CommandId))),
            _ => false
        }));
        return new(checkpointOption, aggregate, needsReload, needsReload is null ? null : tail);
    }

    private async Task<DurableAggregateCheckpoint> RestoreDatesAsync(
        InstanceId instanceId, DurableAggregateCheckpoint checkpoint, CancellationToken token)
    {
        if (!instanceId.Equals(checkpoint.InstanceId))
            throw new InvalidDataException("Checkpoint creation metadata belongs to another instance.");
        var version = checkpoint.StreamVersion.Value;
        if (version == 0)
        {
            if (checkpoint.CreatedAt is not null || checkpoint.UpdatedAt is not null)
                throw new InvalidDataException("A zero-version checkpoint cannot contain established creation metadata.");
            return checkpoint;
        }
        if (checkpoint.CreatedAt is not null && checkpoint.UpdatedAt is not null)
            return checkpoint;

        // Legacy metadata is reconstructed at the captured W only. This independent
        // lookup must not adopt a later head or replace the already selected suffix.
        var history = await eventStore.LoadTailAsync(new(instanceId), StreamVersion.Empty, token).ConfigureAwait(false);
        if (version > history.Count)
            throw new InvalidDataException("The committed history does not cover the checkpoint creation metadata.");
        var limit = checked((int)version);
        for (var index = 0; index < limit; index++)
        {
            var fact = history[index];
            if (fact is null || !instanceId.Equals(fact.InstanceId) || index > 0 && fact is WorkflowStartedEvent)
                throw new InvalidDataException("The checkpoint prefix has an ambiguous or foreign creation origin.");
        }
        if (history[0] is WorkflowStartedEvent start)
        {
            if (checkpoint.DefinitionId is { } definition && !definition.Equals(start.DefinitionId) ||
                checkpoint.DefinitionVersion is { } definitionVersion && !definitionVersion.Equals(start.DefinitionVersion))
                throw new InvalidDataException("The committed creation origin does not match the checkpoint definition.");
        }
        else if (checkpoint.DefinitionId is not null || checkpoint.DefinitionVersion is not null)
            throw new InvalidDataException("A bound checkpoint has no first committed workflow start.");

        // A pair is recovered together, including contradictory partial hints. Unbound
        // bookkeeping retains its existing first-fact semantics without gaining identity.
        return checkpoint with { CreatedAt = history[0].OccurredAt, UpdatedAt = history[limit - 1].OccurredAt };
    }
}

internal sealed record DurableLoadedExecutionState(
    Option<CheckpointWrite> Checkpoint,
    DurableWorkflowAggregate Aggregate,
    DurableWorkflowEvent? EventRequiringReload = null,
    IReadOnlyList<DurableWorkflowEvent>? UnreconciledTail = null)
{
    internal bool NeedsPositionReload => EventRequiringReload is not null;

    internal bool HasSameUnreconciledPositionAs(DurableLoadedExecutionState other)
    {
        if (Checkpoint.HasValue != other.Checkpoint.HasValue || Aggregate.StreamVersion != other.Aggregate.StreamVersion)
            return false;
        if (Checkpoint.HasValue && (Checkpoint.Value.StreamVersion != other.Checkpoint.Value.StreamVersion ||
            Checkpoint.Value.ContentType != other.Checkpoint.Value.ContentType ||
            !Checkpoint.Value.Payload.AsSpan().SequenceEqual(other.Checkpoint.Value.Payload)))
            return false;
        // The provider contract makes facts immutable at a committed version. Compare
        // their full ordered identities as well, rather than relying on a tail count.
        return UnreconciledTail is { } left && other.UnreconciledTail is { } right &&
            left.Count == right.Count && left.Zip(right).All(pair =>
                pair.First.EventId.Equals(pair.Second.EventId) && pair.First.GetType() == pair.Second.GetType());
    }
}
