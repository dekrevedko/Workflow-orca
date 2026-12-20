using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    // An ambiguous registration rejects the entire route. Failing just the
    // selected child could leave a sibling live on the rejected route.
    private async Task<DurableSegmentResult> RejectRegistrationAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord selected, TState state,
        List<DurableOwnedObligationState> leases, StreamVersion version, WaitId? consumed,
        string summary, CancellationToken token)
    {
        var now = await DecisionTimeAsync(context, token).ConfigureAwait(false);
        var grant = DurableInstanceOwner.For(context.InstanceId)?.Grant;
        foreach (var lease in leases.Where(o => o.Kind == DurableOwnedObligationKind.Resource &&
                     o.Settlement is null && o.LeasePhase is "Held" or "ReviewMarked" or "AmbiguousHeld").ToArray())
        {
            if (!execution.Fibers.TryGetValue(new FiberId(lease.FiberId), out var owner) ||
                NeedsQuarantine(lease) || owner.Id != selected.Id && owner.AttemptInFlight)
            {
                Detach(leases, lease, now);
                continue;
            }
            if (grant is null || !context.Processor.UsesSerializedLeaseOwnership) continue;
            leases[leases.IndexOf(lease)] = lease with
            {
                Settlement = new DurableLeaseSettlement
                {
                    IntentId = Guid.CreateVersion7(), Store = grant.Store, ControlRevision = grant.ControlRevision,
                    Generation = execution.ContinueAsNewGeneration, Position = version.Value,
                    Instruction = owner.InstructionId.Value, Purpose = "Close", ElectedAt = now
                }
            };
        }
        RemoveConsumedObligation(leases, consumed);
        var envelope = DurableExecutionEnvelopeV2.Deserialize(BuildEnvelope(context, execution, state, leases).Payload);
        if (leases.All(o => o.Settlement is null))
            return await CompleteRegistrationFailureAsync(context, envelope, version, summary, token, now).ConfigureAwait(false);

        var pending = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableYieldCommand(CommandId.New(), context.InstanceId, now, "registration:settlement",
                envelope with { PendingRegistrationFailure = summary })
            {
                ExpectedStreamVersion = version,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumed)
            }, token)).ConfigureAwait(false);
        return pending.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Yielded : Conflict(pending);
    }

    private static async Task<DurableSegmentResult> CompleteRegistrationFailureAsync(
        DurableDriverContext context, DurableExecutionEnvelopeV2 envelope, StreamVersion version,
        string summary, CancellationToken token, DateTimeOffset? detachedAt = null)
    {
        var obligations = envelope.OwnedObligations.ToArray();
        for (var i = 0; i < obligations.Length; i++)
        {
            var lease = obligations[i];
            if (lease.Settlement is not { } intent) continue;
            var tickets = CommittedLeaseTickets(context.Aggregate, lease.HolderKey!);
            var evidence = await context.Processor.CheckDispositionAsync(context.InstanceId, lease, tickets, version,
                intent.Generation == envelope.ContinueAsNewGeneration, token).ConfigureAwait(false);
            if (evidence is null) return DurableSegmentResult.Suspended;
            obligations[i] = lease with
            {
                LeasePhase = nameof(DurableLeaseObligationPhase.Released),
                LeaseTickets = DurableLeaseGrantAuthority.Retain(evidence.ReleasedTickets), Settlement = null
            };
        }
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableFailCommand(CommandId.New(), context.InstanceId, detachedAt ?? context.TimeProvider.GetUtcNow(), summary,
                envelope with { PendingRegistrationFailure = null, OwnedObligations = obligations })
                { ExpectedStreamVersion = version }, token)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Terminal : Conflict(result);
    }
}
