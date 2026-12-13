using FsCheck;
using FsCheck.Fluent;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Internal;

namespace OrcaCore.Verification.WaitProperties;

internal sealed record RollbackTrace(int EventNumber, int Failures, int Redeliveries)
{
    internal static Arbitrary<RollbackTrace> Arbitrary { get; } = Arb.From(
        from eventNumber in Gen.Choose(0, 999)
        from failures in Gen.Choose(1, 6)
        from redeliveries in Gen.Choose(1, 6)
        select new RollbackTrace(eventNumber, failures, redeliveries),
        Shrink);

    private static IEnumerable<RollbackTrace> Shrink(RollbackTrace trace)
    {
        if (trace.EventNumber != 0)
            yield return trace with { EventNumber = 0 };
        if (trace.Failures != 1)
            yield return trace with { Failures = 1 };
        if (trace.Redeliveries != 1)
            yield return trace with { Redeliveries = 1 };
    }

    public override string ToString() =>
        $"buffer({EventNumber}) -> register -> fail x{Failures} -> retry -> register -> redeliver x{Redeliveries}";
}

internal static class WaitRollback
{
    private static readonly WorkflowEventContract Contract = WorkflowEventContract.Create(
        EventName.Create("wait-rollback"), EventContractVersion.Initial);
    private static readonly CorrelationId Key = CorrelationId.Create("shared");
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    internal static async Task<string?> CheckAsync(RollbackTrace trace, bool negativeControl)
    {
        var definition = DefinitionId.New();
        var index = new EphemeralRoutingIndex();
        var owner = Create(definition, index);
        var contender = Create(definition, index);
        var eventId = EventId.Create($"event-{trace.EventNumber}");
        var envelope = EphemeralContractAdapter.EventEnvelope(eventId, Contract, Key, Now, ReadOnlyMemory<byte>.Empty);

        // Direct in-process ingress queues the envelope before a wait exists.
        await owner.RaiseEventAsync(envelope, Now, CancellationToken.None).ConfigureAwait(false);

        var fault = new InvalidOperationException("Injected continuation fault.");
        var deliveries = new List<EventId>();
        RuntimeWaitRecord? originalWait = null;
        originalWait = Register(owner, (received, _) =>
        {
            deliveries.Add(received.EventId);
            if (deliveries.Count > trace.Failures)
                return Task.CompletedTask;

            if (negativeControl)
                owner.CommitWaitEvent(originalWait!, received);

            return Task.FromException(fault);
        });

        for (var attempt = 1; attempt <= trace.Failures; attempt++)
        {
            try
            {
                await owner.MatchPendingEventAsync(originalWait, Now.AddSeconds(attempt), CancellationToken.None)
                    .ConfigureAwait(false);
                return $"Failed attempt {attempt} did not propagate the injected continuation fault";
            }
            catch (InvalidOperationException exception) when (ReferenceEquals(exception, fault))
            {
                // The production continuation escaped before committing the event.
            }

            if (deliveries.Count != attempt || deliveries[^1] != eventId)
                return $"Failed attempt {attempt} did not deliver the original buffered event exactly once";

            var snapshot = owner.ToSnapshot();
            if (snapshot.Status != WorkflowInstanceStatus.Waiting || snapshot.ActiveWaits.Count != 1 ||
                !snapshot.ActiveWaits[0].WaitId.Equals(originalWait.WaitId) || snapshot.ActiveWaits[0].Status != "Active")
                return $"Failed attempt {attempt} did not restore the original active wait";

            if (index.FindUniqueOwner(definition, Contract, Key) != owner.InstanceId)
                return $"Failed attempt {attempt} did not retain correlation ownership";

            try
            {
                Register(contender, (_, _) => Task.CompletedTask);
                return $"Failed attempt {attempt} allowed a peer to claim the reserved correlation";
            }
            catch (AmbiguousWaitRegistrationException)
            {
                // A peer must remain excluded until a successful retry releases ownership.
            }
        }

        // No envelope is resubmitted. Matching must find the event restored to the mailbox.
        await owner.MatchPendingEventAsync(originalWait, Now.AddSeconds(trace.Failures + 1), CancellationToken.None)
            .ConfigureAwait(false);
        if (deliveries.Count != trace.Failures + 1 || deliveries[^1] != eventId)
            return "Successful retry did not consume the original buffered event exactly once";
        if (owner.HasUnresolvedRuntimeWork || owner.ToSnapshot().ActiveWaits.Count != 0 ||
            index.FindUniqueOwner(definition, Contract, Key) is not null)
            return "Successful retry did not clear the active wait and release its correlation";

        var successorDeliveries = 0;
        var successor = Register(owner, (_, _) =>
        {
            successorDeliveries++;
            return Task.CompletedTask;
        });
        if (successor.WaitId.Equals(originalWait.WaitId))
            return "Successor registration reused the original wait ID";

        // A new occurrence makes missing deduplication or a lingering mailbox entry observable.
        await owner.MatchPendingEventAsync(successor, Now.AddSeconds(trace.Failures + 2), CancellationToken.None)
            .ConfigureAwait(false);
        if (successorDeliveries != 0)
            return "Successful retry left a consumed event in the mailbox";

        for (var replay = 0; replay < trace.Redeliveries; replay++)
            await owner.RaiseEventAsync(envelope, Now.AddSeconds(trace.Failures + 3 + replay), CancellationToken.None)
                .ConfigureAwait(false);

        var active = owner.ToSnapshot().ActiveWaits;
        if (successorDeliveries != 0 || active.Count != 1 || !active[0].WaitId.Equals(successor.WaitId) ||
            index.FindUniqueOwner(definition, Contract, Key) != owner.InstanceId)
            return "Redelivery after the successful retry disturbed the successor";

        return null;
    }

    private static WorkflowInstance<string> Create(DefinitionId definition, EphemeralRoutingIndex index)
    {
        var instance = new WorkflowInstance<string>(InstanceId.Parse(Guid.NewGuid().ToString()), definition,
            DefinitionVersion.Initial, "input", Now);
        instance.SetCorrelationIndex(index);
        return instance;
    }

    private static RuntimeWaitRecord Register(
        WorkflowInstance<string> instance,
        Func<EventEnvelope, CancellationToken, Task> resume) =>
        instance.EnterWait(Contract, Key, null, Now, "workflow:$/n:00000001", null, resume);
}
