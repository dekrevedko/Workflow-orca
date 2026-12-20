using OrcaCore.Engine.Ephemeral.Execution;
using LegacyStatus = OrcaCore.WorkflowInstanceStatus;
using System.Security.Cryptography;
using System.Text;
using OrcaCore.Core.Execution;
using OrcaCore.Internal;

namespace OrcaCore.Engine.Ephemeral;

internal sealed class EphemeralWorkflowEventRouter(
    EphemeralWorkflowEngine engine,
    EphemeralWorkflowDefinitionRegistry registry)
{
    private readonly object gate = new();
    private readonly Dictionary<(InstanceId InstanceId, string EventId), string> accepted = [];

    internal async ValueTask<EphemeralEventRouteResult> RouteAsync(
        WorkflowInboundEvent inboundEvent,
        CancellationToken cancellationToken = default)
    {
        using var admission = Admit(inboundEvent, cancellationToken);
        var bytes = inboundEvent.PayloadBytes;
        return await RouteCoreAsync(inboundEvent, bytes.IsEmpty ? null : bytes.ToArray(), cancellationToken)
            .ConfigureAwait(false);
    }

    private global::OrcaCore.Hosting.EphemeralHostLifetime.Lease Admit(WorkflowInboundEvent inboundEvent, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(inboundEvent);
        token.ThrowIfCancellationRequested();
        lock (engine.VisibilityGate)
        {
            if (inboundEvent.Route is WorkflowEventRoute.Direct direct &&
                (!registry.TryGetInstance(direct.InstanceId, out _) || !engine.TryGetFacadeInstance(direct.InstanceId, out var instance) || instance!.Lifetime.IsRetired))
                throw FacadeValueFactory.InstanceNotFound(direct.InstanceId);
            engine.HostLifetime.RequireRunning();
            return engine.HostLifetime.Own();
        }
    }

    private ValueTask<EphemeralEventRouteResult> RouteCoreAsync(
        WorkflowInboundEvent inboundEvent,
        byte[]? payloadBytes,
        CancellationToken cancellationToken) =>
        inboundEvent.Route switch
        {
            WorkflowEventRoute.Direct direct => RouteToInstanceCoreAsync(
                direct.InstanceId,
                inboundEvent,
                payloadBytes,
                cancellationToken),
            WorkflowEventRoute.Correlation correlation => RouteByCorrelationCoreAsync(
                correlation.DefinitionId,
                inboundEvent,
                payloadBytes,
                cancellationToken),
            _ => throw new InvalidOperationException(
                "Ephemeral routing supports only direct and correlation routes without durable ownership.")
        };

    private async ValueTask<EphemeralEventRouteResult> RouteByCorrelationCoreAsync(
        DefinitionId definitionId,
        WorkflowInboundEvent inboundEvent,
        byte[]? payloadBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definitionId);
        var target = engine.FindCorrelationTarget(definitionId, inboundEvent.EventContract, inboundEvent.CorrelationId);
        if (target is null || !registry.TryGetInstance(target, out _))
        {
            return new EphemeralEventRouteResult(EphemeralEventRouteStatus.NoActiveWait, null);
        }

        return await RouteToInstanceCoreAsync(target, inboundEvent, payloadBytes, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<EphemeralEventRouteResult> RouteToInstanceCoreAsync(
        InstanceId instanceId,
        WorkflowInboundEvent inboundEvent,
        byte[]? payloadBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!registry.TryGetInstance(instanceId, out var binding) ||
            !engine.TryGetFacadeInstance(instanceId, out var instance))
        {
            throw FacadeValueFactory.InstanceNotFound(instanceId);
        }

        EphemeralInstanceLifetime.WorkLease? terminalPin = null;
        if (!instance!.Lifetime.TryOwn(out var routingOwnership) && !instance.Lifetime.TryPin(out terminalPin))
            throw FacadeValueFactory.InstanceNotFound(instanceId);
        using var retainedTerminal = terminalPin;
        using var ownedRoute = routingOwnership;
        if (routingOwnership is not null)
            instance.Lifetime.RegisterCleanup(this, () => ForgetAcceptedInstance(instanceId));

        var fingerprint = EventFingerprint(inboundEvent, payloadBytes);
        var key = (instanceId, inboundEvent.EventId.Value);
        EphemeralEventRouteStatus? Classify(EphemeralWorkflowInstanceSnapshot snapshot)
        {
            lock (gate)
            {
                if (accepted.TryGetValue(key, out var existing))
                    return string.Equals(existing, fingerprint, StringComparison.Ordinal)
                        ? EphemeralEventRouteStatus.Duplicate
                        : EphemeralEventRouteStatus.EventConflict;
            }

            if (snapshot.Status is LegacyStatus.Completed or LegacyStatus.Failed or LegacyStatus.TimedOut or
                LegacyStatus.Cancelled or LegacyStatus.Terminated)
                return EphemeralEventRouteStatus.InstanceTerminal;

            if (!snapshot.ActiveWaits.Any(wait => wait.EventContract.Equals(inboundEvent.EventContract) &&
                wait.CorrelationId.Equals(inboundEvent.CorrelationId)))
                return EphemeralEventRouteStatus.NoActiveWait;

            engine.HostLifetime.RequireRunning();
            engine.Contracts.Verify(binding!.DefinitionId.Value, binding.DefinitionVersion.Value);
            var contract = inboundEvent.EventContract;
            var known = engine.Contracts.TryGetReader(contract.EventName.Value, contract.Version.Value, out var reader);
            if (known ? contract.BoundPayloadType != reader : contract.BoundPayloadType is not null)
                throw new NotSupportedException("The incoming event does not match the registered reader.");
            return null;
        }

        void Commit()
        {
            lock (gate) accepted[key] = fingerprint;
        }

        // A settled instance has no runnable owner, but a retained duplicate still
        // takes precedence over its terminal status. Live routes classify on the lane.
        if (routingOwnership is null || binding!.Runtime is null)
            return new EphemeralEventRouteResult(
                Classify(instance.GetPublishedSnapshot()) ?? EphemeralEventRouteStatus.InstanceTerminal, instanceId);

        var envelope = global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.EventEnvelope(
            inboundEvent.EventId,
            inboundEvent.EventContract,
            inboundEvent.CorrelationId,
            inboundEvent.OccurredAt,
            payloadBytes ?? [],
            inboundEvent.CausationEventId);
        var status = await binding.Runtime.RaiseEventAsync(instanceId, envelope,
            new EphemeralDeliveryAdmission(Classify, Commit), cancellationToken).ConfigureAwait(false);
        return new EphemeralEventRouteResult(status, instanceId);
    }

    internal int AcceptedEntryCount(InstanceId instanceId)
    {
        lock (gate) return accepted.Keys.Count(key => key.InstanceId.Equals(instanceId));
    }

    private void ForgetAcceptedInstance(InstanceId instanceId)
    {
        lock (gate)
        {
            foreach (var key in accepted.Keys.Where(key => key.InstanceId.Equals(instanceId)).ToArray())
                accepted.Remove(key);
        }
    }

    private static string EventFingerprint(
        WorkflowInboundEvent inboundEvent,
        byte[]? payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        WriteText(inboundEvent.EventContract.EventName.Value);
        writer.Write(inboundEvent.EventContract.Version.Value);
        WriteText(WorkflowWireSchema.Digest(inboundEvent.EventContract.BoundPayloadType));
        WriteText(inboundEvent.CorrelationId.Value);
        WriteText(inboundEvent.CausationEventId?.Value);
        writer.Write(inboundEvent.OccurredAt.UtcTicks);
        writer.Write(payload?.Length ?? 0);
        if (payload is not null) writer.Write(payload);
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));

        void WriteText(string? value)
        {
            writer.Write(value is not null);
            if (value is null) return;
            writer.Write(value.Length);
            // Preserve accepted UTF-16 code units, including unmatched surrogates.
            // Length framing keeps delimiters and null distinct from other fields.
            foreach (var codeUnit in value) writer.Write((ushort)codeUnit);
        }
    }
}
