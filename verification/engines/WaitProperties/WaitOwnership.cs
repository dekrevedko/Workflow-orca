using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Internal;

namespace OrcaCore.Verification.WaitProperties;

internal static class WaitOwnership
{
    private static readonly WorkflowEventContract Contract = WorkflowEventContract.Create(
        EventName.Create("wait-property"), EventContractVersion.Initial);
    private static readonly CorrelationId Key = CorrelationId.Create("shared");
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    internal static async Task<string?> CheckAsync(WaitTrace trace, bool negativeControl)
    {
        var definition = DefinitionId.New();
        var index = new EphemeralRoutingIndex();
        var instances = Enumerable.Range(0, 2).Select(_ =>
        {
            var instance = new WorkflowInstance<string>(InstanceId.Parse(Guid.NewGuid().ToString()), definition,
                DefinitionVersion.Initial, "input", Now);
            instance.SetCorrelationIndex(index);
            return instance;
        }).ToArray();

        int? expectedOwner = null;
        WaitId? expectedWait = null;
        var acceptedWaitIds = new HashSet<WaitId>[] { [], [] };
        var expectedDeliveries = new List<EventId>[] { [], [] };
        var observedDeliveries = new List<EventId>[] { [], [] };
        for (var step = 0; step < trace.Commands.Length; step++)
        {
            var command = trace.Commands[step];
            string Failure(string detail) => $"Step {step + 1}, {command}: {detail}";

            if (command.IsRegistration)
            {
                var target = command.Number;
                var shouldAccept = expectedOwner is null;
                RuntimeWaitRecord? registration = null;
                try
                {
                    registration = instances[target].EnterWait(Contract, Key, null, Now, "workflow:$/n:00000001",
                        null, (envelope, _) =>
                        {
                            observedDeliveries[target].Add(envelope.EventId);
                            return Task.CompletedTask;
                        });
                }
                catch (AmbiguousWaitRegistrationException)
                {
                    // A rejected attempt leaves both the active occurrence and the reservation intact.
                }

                if ((registration is not null) != shouldAccept)
                    return Failure(shouldAccept ? "registration was rejected for a free key" :
                        "registration was accepted for an occupied key");

                if (registration is not null)
                {
                    if (!acceptedWaitIds[target].Add(registration.WaitId))
                        return Failure($"instance {target} reused a wait ID for a new occurrence");

                    expectedWait = registration.WaitId;
                    expectedOwner = target;
                }
            }
            else if (expectedOwner is { } target)
            {
                var eventId = EventId.Create($"event-{command.Number}");
                if (!expectedDeliveries[target].Contains(eventId))
                {
                    expectedDeliveries[target].Add(eventId);
                    expectedOwner = null;
                    expectedWait = null;
                }

                var submittedId = negativeControl && observedDeliveries[target].Contains(eventId)
                    ? EventId.Create($"rewritten-{step}")
                    : eventId;
                var envelope = EphemeralContractAdapter.EventEnvelope(submittedId, Contract, Key, Now,
                    ReadOnlyMemory<byte>.Empty);
                await instances[target].RaiseEventAsync(envelope, Now, CancellationToken.None).ConfigureAwait(false);
            }

            for (var instance = 0; instance < instances.Length; instance++)
            {
                if (!expectedDeliveries[instance].SequenceEqual(observedDeliveries[instance]))
                    return Failure($"instance {instance} continuation deliveries differ from the model");

                var waits = instances[instance].ToSnapshot().ActiveWaits;
                if (instance == expectedOwner)
                {
                    if (waits.Count != 1 || !waits[0].WaitId.Equals(expectedWait))
                        return Failure($"instance {instance} did not retain the expected active wait occurrence");
                }
                else if (waits.Count != 0)
                {
                    return Failure($"instance {instance} still has an active wait");
                }
            }

            var expectedId = expectedOwner is { } owner ? instances[owner].InstanceId : (InstanceId?)null;
            if (index.FindUniqueOwner(definition, Contract, Key) != expectedId)
                return Failure("the routing index reservation differs from the model");
        }

        return null;
    }
}
