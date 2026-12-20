using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;

namespace OrcaCore.Engine.Durable.Execution;

internal sealed partial class DurableCommandProcessor
{
    private DurableCheckpointPayload AttachCancellationDuties(CheckpointWrite checkpoint,
        StreamVersion version, DateTimeOffset requestedAt)
    {
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        if (!UsesSerializedLeaseOwnership || DurableInstanceOwner.For(checkpoint.InstanceId)?.Grant is not { } grant)
            return envelope;
        var binding = envelope.PlanBinding;
        var executor = Definitions?.ResolveExecutor(binding.DefinitionId, binding.DefinitionVersion,
            binding.PlanFingerprint, binding.ContractDigest);
        var leases = envelope.OwnedObligations.ToArray();
        for (var i = 0; i < leases.Length; i++)
        {
            var lease = leases[i];
            if (lease.Kind != DurableOwnedObligationKind.Resource || lease.Settlement is not null ||
                lease.LeasePhase is not ("Held" or "ReviewMarked") ||
                lease.ProtectedEffects is { PendingExternalWork.Length: > 0 }) continue;
            // A committed rollback or synchronous return with no active
            // attempt is also a clean boundary, including during retry backoff.
            // Never infer a return from cancellation or elapsed provider time.
            var owner = envelope.Fibers.SingleOrDefault(f => f.FiberId == lease.FiberId &&
                f.OwningScopeId == lease.ScopeId);
            var clean = owner is { AttemptInFlight: false } &&
                (lease.ProtectedEffects is { Observations.Length: > 0 } history &&
                 history.Observations.All(o => o.Verdict is "Completed" or "RolledBack" or "Rejected" or "Accepted" or "Terminal") ||
                 executor is not null && lease.ProtectedEffects is null &&
                 owner.Blocked?.Reason == DurableFiberBlockedReason.Wait &&
                 envelope.OwnedObligations.Any(wait => wait.Kind == DurableOwnedObligationKind.Wait &&
                     wait.ObligationId == owner.Blocked.ObligationId && wait.FiberId == lease.FiberId &&
                     wait.ScopeId == lease.ScopeId && wait.AuthoredPath?.StartsWith(lease.AuthoredPath + "/lease/",
                         StringComparison.Ordinal) == true));
            if (!clean && executor?.IsWaitOnlyLease(envelope, lease) != true &&
                !(executor is null && Definitions?.Contracts?.Set is { } contracts &&
                  DurableWaitPayloadProof.CanReleaseWaitOnlyLease(contracts, checkpoint, envelope, lease))) continue;

            leases[i] = lease with
            {
                Settlement = new DurableLeaseSettlement
                {
                    IntentId = Guid.CreateVersion7(), Store = grant.Store, Purpose = "Close",
                    Position = version.Value, ControlRevision = grant.ControlRevision,
                    Generation = envelope.ContinueAsNewGeneration, ElectedAt = requestedAt,
                    Instruction = lease.InstructionId!
                }
            };
        }
        return envelope with { OwnedObligations = leases };
    }

    private async ValueTask<bool> SettleControlAsync(DurableLoadedExecutionState loaded,
        WorkflowInstanceStatus status, CancellationToken token)
    {
        if (!loaded.Checkpoint.HasValue ||
            loaded.Checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType) return true;
        var checkpoint = loaded.Checkpoint.Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var pending = envelope.OwnedObligations.Where(o => o.Settlement is not null).ToArray();
        if (pending.Length == 0) return true;
        var instance = checkpoint.InstanceId;
        if (DurableInstanceOwner.For(instance)?.Grant is not { } grant || runtime.Authority is not { } authority)
            return false;
        var control = status switch
        {
            WorkflowInstanceStatus.TimedOut => InstanceControl.Deadline,
            WorkflowInstanceStatus.Terminated => InstanceControl.Termination,
            _ => InstanceControl.Cancellation
        };
        var ids = pending.Select(o => o.Settlement!.IntentId).ToArray();
        if (!await authority.UpdateAuthorityAsync(instance.Value,
                (row, now) => row.ElectStop(grant, control, ids, now), token).ConfigureAwait(false)) return false;
        foreach (var lease in pending)
        {
            var tickets = checkpoint.RuntimeState.ActiveResourceTickets.Where(t => t.HolderKey == lease.HolderKey)
                .ToArray();
            if (await CheckDispositionAsync(instance, lease, tickets, loaded.Aggregate.StreamVersion,
                    lease.Settlement!.Generation == envelope.ContinueAsNewGeneration, token)
                .ConfigureAwait(false) is null) return false;
        }
        return true;
    }
}
