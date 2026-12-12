using Microsoft.Coyote.Specifications;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Internal;

namespace OrcaCore.Verification.CoyoteProbe;

internal static class WaitArbitration
{
    internal static async Task<bool> RunAsync()
    {
        var lane = new InstanceExecutionLane();
        var definition = DefinitionId.Parse("0190f57c-6e62-7a10-8234-220ad176aaae");
        var instanceId = InstanceId.Parse("0190f57c-6e62-7a10-8234-220ad176aaaf");
        var registeredAt = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
        var deadline = registeredAt.AddSeconds(1);
        var contract = WorkflowEventContract.Create(EventName.Create("arbitration"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("request");
        var envelope = EphemeralContractAdapter.EventEnvelope(
            EventId.Create("delivery"), contract, correlation, deadline, ReadOnlyMemory<byte>.Empty);
        var index = new EphemeralRoutingIndex();
        var instance = new WorkflowInstance<string>(instanceId, definition, DefinitionVersion.Initial, "input", registeredAt);
        instance.SetCorrelationIndex(index);

        int eventResumes = 0, timeoutResumes = 0, timeoutCancellations = 0;
        var wait = instance.EnterWait(contract, correlation, null, registeredAt, "workflow:$/n:00000001", deadline,
            async (delivered, _) =>
            {
                Specification.Assert(delivered.EventId == envelope.EventId, "Wrong event delivered.");
                eventResumes++;
                await YieldWhileReservedAsync();
            });
        wait.SetCancelLoser(() => timeoutCancellations++);
        Specification.Assert(instance.ToSnapshot().ActiveWaits.Single().WaitId == wait.WaitId,
            "Expected the registered wait to be active.");
        RequireReservation();

        // Schedule both contenders independently before observing either result.
        var eventDelivery = Task.Run(SubmitEventAsync);
        var timeoutDispatch = Task.Run(SubmitTimeoutAsync);
        await eventDelivery;
        await timeoutDispatch;

        var eventWon = eventResumes == 1;
        Specification.Assert(eventResumes + timeoutResumes == 1, "Expected exactly one wait continuation.");
        Specification.Assert(wait.EventCommitted == eventWon && wait.TimeoutCommitted == !eventWon,
            "Expected only the winning path to commit.");
        Specification.Assert(timeoutCancellations == (eventWon ? 1 : 0), "Unexpected timeout cancellation count.");
        Specification.Assert(instance.ToSnapshot().ActiveWaits.Count == 0 && !instance.HasUnresolvedRuntimeWork,
            "Resolved wait left active or pending runtime work.");
        Specification.Assert(index.FindUniqueOwner(definition, contract, correlation) is null,
            "Resolved wait left a routing reservation.");
        return eventWon;

        async Task YieldWhileReservedAsync()
        {
            RequireReservation();
            await Task.Yield();
            RequireReservation();
        }

        void RequireReservation() =>
            Specification.Assert(index.FindUniqueOwner(definition, contract, correlation) == instanceId,
                "Routing reservation released before the winner committed.");

        Task SubmitEventAsync() => lane.RunAsync(
            instanceId, token => instance.RaiseEventAsync(envelope, deadline, token), CancellationToken.None);

        // An already-dispatched timeout can reach the lane even if the event cancels it.
        Task SubmitTimeoutAsync() => lane.RunAsync(
            instanceId, token => instance.FireWaitTimeoutAsync(wait, deadline, async _ =>
            {
                timeoutResumes++;
                await YieldWhileReservedAsync();
                wait.MarkTimeoutCommitted();
            }, token), CancellationToken.None);
    }
}
