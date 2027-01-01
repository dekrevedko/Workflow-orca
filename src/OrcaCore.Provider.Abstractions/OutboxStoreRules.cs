namespace OrcaCore.Abstractions.Providers;

// Eligibility is evaluated at the provider's claim time, under its own fence.
internal static class OutboxStoreRules
{
    internal static void ThrowIfInvalidLease(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "Lease duration must be positive.");
        }
    }

    internal static bool IsOutboxClaimable(OutboxRecordState state, DateTimeOffset? claimedUntil, DateTimeOffset claimedAt)
    {
        return state is OutboxRecordState.Pending or OutboxRecordState.Retryable ||
            (state == OutboxRecordState.Claimed &&
                (claimedUntil is null || claimedUntil <= claimedAt));
    }

    // Pending and Claimed are stored states, not outcomes. A new state stays refused until its settlement is defined.
    internal static bool IsDispatchOutcome(OutboxRecordState state) =>
        state is OutboxRecordState.Dispatched or OutboxRecordState.Retryable or OutboxRecordState.Poisoned;

    // Poison and unrecognized states are evidence. One such notice keeps its whole group and subscription.
    internal static bool CanPruneNotice(OutboxRecordState state, DateTimeOffset? claimedUntil, DateTimeOffset now) =>
        state is OutboxRecordState.Pending or OutboxRecordState.Retryable or OutboxRecordState.Dispatched ||
        (state == OutboxRecordState.Claimed && !(claimedUntil > now));
}
