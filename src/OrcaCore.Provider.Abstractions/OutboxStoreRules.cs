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
}
