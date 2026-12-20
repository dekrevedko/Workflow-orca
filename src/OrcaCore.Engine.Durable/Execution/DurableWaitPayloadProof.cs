using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Core.Compilation;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Internal;

namespace OrcaCore.Engine.Durable.Execution;

internal static class DurableWaitPayloadProof
{
    // Length-prefix all opaque components. This detects inconsistent persisted
    // coordinates without loading an assembly or invoking workflow code on ingress.
    internal static string Digest(InstanceId instance, string plan, string manifest, int format,
        string profile, DurableOwnedObligationState owner, string next, string name, int version)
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
        writer.Write(owner.PayloadTypeBinding ?? "");
        writer.Write(owner.PayloadSchemaDigest ?? "");
        writer.Write(owner.SelectedEventName ?? "");
        writer.Write(owner.SelectedEventVersion ?? 0);
        writer.Write(owner.SelectedSignalOnly switch { null => -1, true => 1, false => 0 });
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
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
            owner.Kind != DurableOwnedObligationKind.Wait || owner.FiberId != matched.FiberId?.Value ||
            owner.ScopeId != matched.ScopeId?.Value || owner.RegistrationSequence != matched.WaitSequence ||
            envelope.Fibers.Where(f => f.FiberId == owner.FiberId).Take(2).ToArray() is not [var fiber] ||
            fiber.OwningScopeId != owner.ScopeId || fiber.Phase != DurableFiberPhase.Blocked ||
            fiber.Blocked is not { Reason: DurableFiberBlockedReason.Wait } blocked || blocked.ObligationId != waitId)
            return false;

        var plan = definitions.ResolvePlan(id, version);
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
