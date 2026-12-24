using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Driver;

// These states describe one publication attempt. The durable facts remain the
// provider receipt, the pending token and the owner-fenced checkpoint.
internal enum ConfirmationState { PendingRepair, CorrectingLegacyId, Published, Deferred, Reload, EvidenceOnly }
internal enum ConfirmationSignal { Committed, OwnerBusy, StopPending, Stale }

internal static class LeaseConfirmationTransitions
{
    // MG-064 checks foreign binding and provider evidence before this local view.
    // Only an eligible quarantine can pass through to the provider transaction.
    internal static ProtectedWorkStopConfirmationStatus? CheckLifecycle(string? phase, bool accepted) =>
        (phase, accepted) switch
        {
            (_, true) => ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            (null or nameof(DurableLeaseObligationPhase.Released), false) => ProtectedWorkStopConfirmationStatus.TokenNotFound,
            (nameof(DurableLeaseObligationPhase.Quarantined), false) => null,
            _ => ProtectedWorkStopConfirmationStatus.NotConfirmable
        };

    internal static bool CanTransition(ConfirmationState state, ConfirmationSignal signal, out ConfirmationState next)
    {
        ConfirmationState? target = (state, signal) switch
        {
            (ConfirmationState.PendingRepair, ConfirmationSignal.OwnerBusy or ConfirmationSignal.StopPending)
                => ConfirmationState.Deferred,
            (ConfirmationState.PendingRepair or ConfirmationState.CorrectingLegacyId, ConfirmationSignal.Committed)
                => ConfirmationState.Published,
            (ConfirmationState.PendingRepair or ConfirmationState.CorrectingLegacyId, ConfirmationSignal.Stale)
                => ConfirmationState.Reload,
            _ => null
        };
        next = target.GetValueOrDefault();
        return target.HasValue;
    }

    // A retry can observe the winning ID even when a different call supplied it.
    internal static ProtectedWorkStopConfirmationStatus Accepted(bool wonThisCall) => wonThisCall
        ? ProtectedWorkStopConfirmationStatus.Released
        : ProtectedWorkStopConfirmationStatus.AlreadyConfirmed;
}
