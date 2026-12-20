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
            WorkflowEventRoute.Subscriptions subscriptions => engine.Subscriptions.RouteAsync(
                inboundEvent, subscriptions, EventFingerprint(inboundEvent, payloadBytes), cancellationToken),
            _ => throw new InvalidOperationException(
                "Ephemeral routing supports only direct, correlation and subscription routes.")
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
            instance.Lifetime.RegisterCleanup(engine.Subscriptions, () => engine.Subscriptions.ForgetExact(instanceId));

        var fingerprint = EventFingerprint(inboundEvent, payloadBytes);
        WaitId? reserved = null;

        EphemeralEventRouteStatus? Classify(EphemeralWorkflowInstanceSnapshot snapshot)
        {
            if (engine.Subscriptions.ClassifyExact(instanceId, inboundEvent.EventId, fingerprint) is { } prior)
                return prior;

            if (snapshot.Status is LegacyStatus.Completed or LegacyStatus.Failed or LegacyStatus.TimedOut or
                LegacyStatus.Cancelled or LegacyStatus.Terminated)
                return EphemeralEventRouteStatus.InstanceTerminal;

            var wait = snapshot.ActiveWaits.FirstOrDefault(candidate => candidate.SubscriptionName is null &&
                candidate.EventContract.Equals(inboundEvent.EventContract) &&
                inboundEvent.CorrelationId.Equals(candidate.CorrelationId));
            if (wait is null)
                return EphemeralEventRouteStatus.NoActiveWait;

            engine.HostLifetime.RequireRunning();
            engine.Contracts.Verify(binding!.DefinitionId.Value, binding.DefinitionVersion.Value);
            var contract = inboundEvent.EventContract;
            var known = engine.Contracts.TryGetReader(contract.EventName.Value, contract.Version.Value, out var reader);
            if (known ? contract.BoundPayloadType != reader : contract.BoundPayloadType is not null)
                throw new NotSupportedException("The incoming event does not match the registered reader.");
            if (routingOwnership is null || binding.Runtime is null) return EphemeralEventRouteStatus.InstanceTerminal;
            if (engine.Subscriptions.BeginExact(instanceId, inboundEvent.EventId, fingerprint, wait.WaitId) is { } result)
                return result;
            reserved = wait.WaitId;
            return null;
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
            new EphemeralDeliveryAdmission(Classify, committed =>
                engine.Subscriptions.EndExact(instanceId, inboundEvent.EventId, reserved!, committed)),
            cancellationToken).ConfigureAwait(false);
        return new EphemeralEventRouteResult(status, instanceId);
    }

    internal int AcceptedEntryCount(InstanceId instanceId) => engine.Subscriptions.Count(instanceId);

    private static string EventFingerprint(
        WorkflowInboundEvent inboundEvent,
        byte[]? payload)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        if (inboundEvent.Route is WorkflowEventRoute.Subscriptions subscriptions)
        {
            WriteText(subscriptions.ReplyDefinitionId?.Value.ToString("N"));
            WriteText(WorkflowWireSchema.Nominal(inboundEvent.EventContract.BoundPayloadType));
        }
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
