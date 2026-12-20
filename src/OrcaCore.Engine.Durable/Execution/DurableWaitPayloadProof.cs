using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Compilation;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Internal;

namespace OrcaCore.Engine.Durable.Execution;

internal static class DurableWaitPayloadProof
{
    // Length-prefix all opaque components. This detects inconsistent persisted
    // coordinates without loading an assembly or invoking workflow code on ingress.
    internal static string Digest(InstanceId instance, string plan, string manifest, int format,
        string profile, DurableOwnedObligationState owner, string next, string name, int version, DurableSubscription? subscription = null)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.Unicode, leaveOpen: true);
        writer.Write(instance.Value.ToByteArray());
        writer.Write(plan);
        writer.Write(manifest);
        writer.Write(format);
        writer.Write(profile);
        writer.Write(owner.ObligationId);
        writer.Write(owner.FiberId);
        writer.Write(owner.ScopeId ?? "");
        writer.Write(owner.InstructionId ?? "");
        writer.Write(owner.AuthoredPath ?? "");
        writer.Write(owner.RegistrationSequence);
        writer.Write(next);
        writer.Write(name);
        writer.Write(version);
        if (subscription is not null)
        {
            writer.Write(subscription.Correlation ?? "");
            writer.Write(subscription.Members.Length);
            foreach (var member in subscription.Members)
            {
                writer.Write(member.EventName);
                writer.Write(member.Version);
                writer.Write(member.Nominal);
                writer.Write(member.WireDigest);
            }
        }
        writer.Write(owner.PayloadTypeBinding ?? "");
        writer.Write(owner.PayloadSchemaDigest ?? "");
        writer.Write(owner.SelectedEventName ?? "");
        writer.Write(owner.SelectedEventVersion ?? 0);
        writer.Write(owner.SelectedSignalOnly switch { null => -1, true => 1, false => 0 });
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    internal static string LeaseDigest(DurableOwnedObligationState lease, string waitProof)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.Unicode, leaveOpen: true);
        writer.Write(waitProof);
        writer.Write(lease.ObligationId);
        writer.Write(lease.AuthoredPath ?? "");
        writer.Write(lease.HolderKey ?? "");
        writer.Write(lease.ProtectionToken ?? "");
        writer.Write(lease.RegistrationSequence);
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    internal static bool CanReleaseWaitOnlyLease(WorkflowContractSet contracts, CheckpointWrite checkpoint,
        DurableExecutionEnvelopeV2 envelope, DurableOwnedObligationState lease)
    {
        if (lease.ProtectionToken is null || lease.LeasePhase is not (
                nameof(DurableLeaseObligationPhase.Held) or nameof(DurableLeaseObligationPhase.ReviewMarked)) ||
            envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion ||
            !checkpoint.InstanceId.Equals(envelope.InstanceId) ||
            envelope.PlanBinding is not { ContractDigest: { } digest } binding ||
            !binding.DefinitionId.Equals(checkpoint.DefinitionId) ||
            !binding.DefinitionVersion.Equals(checkpoint.DefinitionVersion))
            return false;
        var fiber = envelope.Fibers.SingleOrDefault(f => f.FiberId == lease.FiberId);
        if (fiber is not { AttemptInFlight: false, Phase: DurableFiberPhase.Blocked,
                Blocked.Reason: DurableFiberBlockedReason.Wait } || fiber.OwningScopeId != lease.ScopeId)
            return false;
        var wait = envelope.OwnedObligations.SingleOrDefault(o => o.ObligationId == fiber.Blocked.ObligationId);
        var active = checkpoint.RuntimeState.ActiveWaits.SingleOrDefault(w => w.WaitId.ToString() == fiber.Blocked.ObligationId);
        if (wait is not { Kind: DurableOwnedObligationKind.Wait, WaitOnlyLeaseDigest: { } evidence,
                WaitProofDigest: { } proof } || wait.FiberId != fiber.FiberId || wait.ScopeId != lease.ScopeId ||
            active is null || active.FiberId?.Value != fiber.FiberId || active.ScopeId?.Value != lease.ScopeId ||
            active.WaitSequence != wait.RegistrationSequence || evidence != LeaseDigest(lease, proof))
            return false;
        return proof == Digest(envelope.InstanceId, binding.PlanFingerprint, digest, binding.CompilerFormatVersion,
            binding.CompilerProfileId, wait, fiber.InstructionId, active.EventName, active.EventContractVersion) &&
            contracts.VerifyStored(binding.DefinitionId.Value, binding.DefinitionVersion.Value,
                binding.PlanFingerprint, digest);
    }

    // Distinguish contradictory durable evidence from an absent local reader.
    // Only the latter should defer the activation without recording a fault.
    internal static void ValidateSelectedEvents(DurableExecutionEnvelopeV2 envelope, DurableWorkflowAggregate aggregate)
    {
        foreach (var owner in envelope.OwnedObligations)
        {
            if (owner.Kind is not (DurableOwnedObligationKind.Wait or DurableOwnedObligationKind.PendingResume))
                continue;
            var pending = aggregate.WaitState.PendingResumes.FirstOrDefault(p => p.WaitId.ToString() == owner.ObligationId);
            var active = aggregate.WaitState.ActiveWaits.FirstOrDefault(w => w.WaitId.ToString() == owner.ObligationId);
            if (owner.SubscriptionBindingDigest is { } digest)
            {
                var captured = envelope.Subscriptions?.SingleOrDefault(s => s.BindingDigest == digest)
                    ?? throw new InvalidOperationException("The original subscription binding is missing.");
                if (pending is not null && (pending.SelectedMember is not { } selection ||
                    !captured.Members.Contains(selection) || pending.EventName != selection.EventName ||
                    pending.EventContractVersion != selection.Version ||
                    captured.Correlation is not null && pending.CorrelationId?.Value != captured.Correlation ||
                    pending.Payload is not { Length: > 0 } ||
                    pending.PayloadContentType != JsonWorkflowPayloadSerializer.JsonContentType))
                    throw new InvalidOperationException("The subscription resume contradicts its original member.");
                if (active is not null && (active.Subscription is not { } interest ||
                    interest.BindingDigest != digest || interest.Name != captured.Name ||
                    interest.Correlation != captured.Correlation || !interest.Members.SequenceEqual(captured.Members)))
                    throw new InvalidOperationException("The subscription wait contradicts its original binding.");
                continue;
            }
            if (owner.SelectedSignalOnly is null) continue;
            if ((pending is not null || active is not null) &&
                (owner.SelectedEventName != (pending?.EventName ?? active?.EventName) ||
                 owner.SelectedEventVersion != (pending?.EventContractVersion ?? active?.EventContractVersion)))
                throw new InvalidOperationException("The pinned dynamic event selection does not match its durable wait.");
        }
    }

    // Validate the original selection independently of the incoming envelope. A
    // replacement host must never infer its reader from an untrusted persisted type.
    internal static bool CanResume(
        WorkflowContractSet contracts,
        DurableOwnedObligationState owner,
        CompiledInstruction? instruction,
        string name,
        int version,
        DurableEventEnvelope? incoming = null)
    {
        if (instruction is null || instruction.Id.Value != owner.InstructionId ||
            instruction.Path != owner.AuthoredPath || owner.PayloadTypeBinding is not { } nominal)
            return false;

        if (instruction.Subscription is { } subscription)
        {
            var member = subscription.Contracts.SingleOrDefault(m => m.EventName.Value == name && m.Version.Value == version);
            return member?.BoundPayloadType is { } type && subscription.BindingDigest == owner.SubscriptionBindingDigest &&
                nominal == subscription.BindingDigest && contracts.TryGetReader(name, version, out var mapped) && mapped == type &&
                (incoming is null || (incoming.PayloadSchemaDigest == WorkflowWireSchema.Digest(type) &&
                    incoming.Payload is { Length: > 0 } && incoming.PayloadContentType == JsonWorkflowPayloadSerializer.JsonContentType));
        }
        var signal = nominal == ResumedPayloadBinding.ForType(null);
        switch (instruction.Kind)
        {
            case CompiledInstructionKind.Wait when instruction.EventContract is { } descriptor:
                if (descriptor.EventName.Value != name || descriptor.Version.Value != version ||
                    nominal != ResumedPayloadBinding.For(descriptor))
                    return false;
                break;
            case CompiledInstructionKind.Step:
                if (owner.SelectedEventName != name || owner.SelectedEventVersion != version ||
                    owner.SelectedSignalOnly != signal)
                    return false;
                break;
            default:
                return false;
        }

        if (signal) return owner.PayloadSchemaDigest is null;
        return contracts.TryGetReader(name, version, out var reader) && reader is not null &&
            nominal == ResumedPayloadBinding.ForType(reader) &&
            owner.PayloadSchemaDigest == WorkflowWireSchema.Digest(reader) &&
            (incoming is null || (incoming.PayloadSchemaDigest == owner.PayloadSchemaDigest &&
                incoming.Payload is { Length: > 0 } &&
                incoming.PayloadContentType == JsonWorkflowPayloadSerializer.JsonContentType));
    }

    internal static bool CanMatch(
        DurableDefinitionRegistry definitions,
        DurableLoadedExecutionState state,
        WorkflowWaitMatchedEvent matched,
        DurableEventEnvelope incoming)
    {
        var aggregate = state.Aggregate;
        if (!state.Checkpoint.HasValue || state.Checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType ||
            definitions.Contracts?.Set is not { } contracts ||
            aggregate.DefinitionId is not { } id || aggregate.DefinitionVersion is not { } version)
            return false;

        var checkpoint = state.Checkpoint.Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        if (!checkpoint.InstanceId.Equals(aggregate.InstanceId) || !matched.InstanceId.Equals(aggregate.InstanceId) ||
            !id.Equals(checkpoint.DefinitionId) || !version.Equals(checkpoint.DefinitionVersion) ||
            !envelope.InstanceId.Equals(aggregate.InstanceId) ||
            envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion ||
            envelope.ContinueAsNewGeneration != aggregate.ContinueAsNewGeneration ||
            envelope.PlanBinding is not { ContractDigest: { } digest } binding ||
            !binding.DefinitionId.Equals(id) || !binding.DefinitionVersion.Equals(version) ||
            (aggregate.StartContractDigest is { } original && original != digest))
            return false;

        var waitId = matched.WaitId.ToString();
        if (envelope.OwnedObligations.Where(o => o.ObligationId == waitId).Take(2).ToArray() is not [var owner] ||
            owner.FiberId != matched.FiberId?.Value ||
            owner.ScopeId != matched.ScopeId?.Value || owner.RegistrationSequence != matched.WaitSequence ||
            envelope.Fibers.Where(f => f.FiberId == owner.FiberId).Take(2).ToArray() is not [var fiber] ||
            fiber.OwningScopeId != owner.ScopeId || fiber.Phase != DurableFiberPhase.Blocked ||
            fiber.Blocked is not { } blocked || blocked.ObligationId != waitId)
            return false;

        // A pool wake merely requests another acquisition attempt. The
        // governance store alone can confirm a grant. The signal is never
        // surfaced as an authored payload or allowed to substitute for a wait.
        if (owner.Kind == DurableOwnedObligationKind.Resource)
        {
            var active = checkpoint.RuntimeState.ActiveWaits.SingleOrDefault(w => w.WaitId.ToString() == waitId);
            return blocked.Reason == DurableFiberBlockedReason.Resource &&
                owner.LeasePhase == nameof(DurableLeaseObligationPhase.Queued) && owner.ProtectionToken is not null &&
                owner.HolderKey == incoming.CorrelationId.Value && active is not null &&
                active.EventName == DurableResourcePoolState.GrantedEventName &&
                active.EventContractVersion == 1 && active.CorrelationId.Equals(incoming.CorrelationId) &&
                active.FiberId == matched.FiberId && active.ScopeId == matched.ScopeId &&
                active.WaitSequence == matched.WaitSequence &&
                incoming.EventName == active.EventName && incoming.EventContractVersion == 1 &&
                incoming.Payload is null or { Length: 0 } && incoming.PayloadContentType is null &&
                incoming.PayloadSchemaDigest == WorkflowWireSchema.Digest(null) &&
                contracts.VerifyStored(id.Value, version.Value, binding.PlanFingerprint, digest);
        }
        if (owner.Kind != DurableOwnedObligationKind.Wait || blocked.Reason != DurableFiberBlockedReason.Wait)
            return false;

        var plan = definitions.ResolvePlan(id, version);
        if (owner.SubscriptionBindingDigest is { } subscriptionDigest)
        {
            var subscription = envelope.Subscriptions?.SingleOrDefault(s => s.BindingDigest == subscriptionDigest);
            if (subscription is null || !subscription.Matches(incoming) ||
                owner.PayloadTypeBinding != subscriptionDigest ||
                owner.WaitProofDigest != Digest(aggregate.InstanceId, binding.PlanFingerprint, digest,
                    binding.CompilerFormatVersion, binding.CompilerProfileId, owner, fiber.InstructionId,
                    subscription.Name, 1, subscription) ||
                matched.SelectedMember is not { } selected ||
                selected.EventName != incoming.EventName || selected.Version != incoming.EventContractVersion ||
                selected.WireDigest != incoming.PayloadSchemaDigest || !subscription.Members.Contains(selected)) return false;
            if (plan is null)
                return incoming.Payload is { Length: > 0 } &&
                    incoming.PayloadContentType == JsonWorkflowPayloadSerializer.JsonContentType &&
                    contracts.VerifyStored(id.Value, version.Value, binding.PlanFingerprint, digest);
        }
        if (plan is null)
        {
            if (!contracts.VerifyStored(id.Value, version.Value, binding.PlanFingerprint, digest) ||
                owner.WaitProofDigest != Digest(aggregate.InstanceId, binding.PlanFingerprint, digest,
                    binding.CompilerFormatVersion, binding.CompilerProfileId, owner, fiber.InstructionId,
                    incoming.EventName, incoming.EventContractVersion)) return false;

            // The callback only transfers bytes. A later worker must still prove
            // the selected nominal reader before consuming this pending resume.
            return owner.PayloadTypeBinding == ResumedPayloadBinding.ForType(null)
                ? owner.PayloadSchemaDigest is null
                : owner.PayloadSchemaDigest is not null && owner.PayloadSchemaDigest == incoming.PayloadSchemaDigest &&
                    incoming.Payload is { Length: > 0 } &&
                    incoming.PayloadContentType == JsonWorkflowPayloadSerializer.JsonContentType;
        }
        if (!DurableFiberEnvelopeValidator.Validate(envelope, plan, aggregate.InstanceId).IsValid) return false;
        var instruction = plan.Instructions.FirstOrDefault(i => i.Id.Value == owner.InstructionId);
        return instruction?.NextInstructionId is { } next && next.Value == fiber.InstructionId &&
            CanResume(contracts, owner, instruction, incoming.EventName, incoming.EventContractVersion, incoming);
    }
}
