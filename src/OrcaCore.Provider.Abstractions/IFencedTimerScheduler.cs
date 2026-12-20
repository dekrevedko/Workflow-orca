using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

internal readonly record struct TimerClaim(FireTimerCommand Command, Guid Attempt);

// A timer is scheduled by the workflow commit. Its delivery may be retried by the
// same worker, so neither a TimerId nor the worker's identity identifies a claim.
internal interface IFencedTimerScheduler : ITimerScheduler
{
    InstanceAuthorityClock InstanceAuthorityClock { get; }
    Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(int maxCount, TimeSpan leaseDuration, CancellationToken token);
    Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token);

    private static NotSupportedException Unfenced() =>
        new("This store requires workflow timer commits and fenced timer delivery through durable hosting.");

    Task ITimerScheduler.ScheduleAsync(TimerScheduleRequest request, CancellationToken cancellationToken) =>
        throw Unfenced();

    Task<IReadOnlyList<FireTimerCommand>> ITimerScheduler.ClaimDueAsync(
        DateTimeOffset dueAtOrBefore, int maxCount, CancellationToken cancellationToken) =>
        throw Unfenced();

    Task<IReadOnlyList<FireTimerCommand>> ITimerScheduler.ClaimDueAsync(
        TimerClaimRequest request, CancellationToken cancellationToken) =>
        throw Unfenced();

    Task ITimerScheduler.CompleteAsync(TimerId timerId, CancellationToken cancellationToken) =>
        throw Unfenced();

    Task ITimerScheduler.ReleaseAsync(TimerId timerId, CancellationToken cancellationToken) =>
        throw Unfenced();
}

// Shared by the in-memory store and the SQL Server document. Call only while
// holding the store's mutation lock, with time sampled after obtaining the lock.
internal sealed record StoredTimerSchedule(
    TimerScheduleRequest Request, DateTimeOffset? ClaimedUntil = null, Guid? Attempt = null)
{
    // A grant covers exactly its workflow. A different stream must not
    // redirect a schedule or reset an existing claim by reusing its timer ID.
    internal static bool CanSchedule(Dictionary<TimerId, StoredTimerSchedule> timers, ProviderCommitBatch batch)
    {
        var instance = batch.StreamId.InstanceId;
        return batch.TimerSchedules.All(timer => instance.Equals(timer.InstanceId) &&
            (!timers.TryGetValue(timer.TimerId, out var current) || instance.Equals(current.Request.InstanceId)));
    }

    internal static IReadOnlyList<TimerClaim> Claim(
        Dictionary<TimerId, StoredTimerSchedule> timers, DateTimeOffset now, int maxCount, TimeSpan leaseDuration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCount);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        var until = now.Add(leaseDuration);
        var claims = timers.Values
            .Where(timer => timer.Request.FireAt <= now &&
                (timer.ClaimedUntil is null || timer.ClaimedUntil <= now))
            .OrderBy(timer => timer.Request.FireAt)
            .ThenBy(timer => timer.Request.TimerId.Value)
            .Take(maxCount)
            .Select(timer => new TimerClaim(new FireTimerCommand
            {
                CommandId = timer.Request.CommandId,
                InstanceId = timer.Request.InstanceId,
                RequestedAt = now,
                TimerId = timer.Request.TimerId
            }, Guid.CreateVersion7()))
            .ToArray();
        foreach (var claim in claims)
        {
            var id = claim.Command.TimerId;
            timers[id] = timers[id] with { ClaimedUntil = until, Attempt = claim.Attempt };
        }

        return claims;
    }

    internal static bool Settle(Dictionary<TimerId, StoredTimerSchedule> timers, DateTimeOffset now,
        TimerClaim claim, bool complete)
    {
        var id = claim.Command.TimerId;
        if (!timers.TryGetValue(id, out var timer) || timer.Attempt != claim.Attempt ||
            !timer.Request.InstanceId.Equals(claim.Command.InstanceId) || timer.Request.CommandId != claim.Command.CommandId)
            return false;

        var valid = timer.ClaimedUntil > now;
        if (valid && complete) timers.Remove(id);
        else timers[id] = new StoredTimerSchedule(timer.Request); // Retire observed expiry even across clock rollback.
        return valid;
    }
}
