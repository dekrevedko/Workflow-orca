using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Execution;

// Keep the provider and the captured attempt together even across asynchronous
// processing. Releasing a failed batch must never look up the latest claim.
internal sealed class DurableTimerDelivery
{
    private readonly IFencedTimerScheduler scheduler;
    private readonly TimerClaim claim;

    private DurableTimerDelivery(IFencedTimerScheduler scheduler, TimerClaim claim)
    {
        this.scheduler = scheduler;
        this.claim = claim;
    }

    internal FireTimerCommand Command => claim.Command;

    internal Task<bool> CompleteAsync(CancellationToken token) => scheduler.SettleTimerAsync(claim, true, token);
    internal Task<bool> ReleaseAsync(CancellationToken token) => scheduler.SettleTimerAsync(claim, false, token);

    internal static async Task<IReadOnlyList<DurableTimerDelivery>> ClaimAsync(
        ITimerScheduler scheduler, int maxCount, TimeSpan duration, CancellationToken token)
    {
        if (scheduler is not IFencedTimerScheduler fenced)
            throw new NotSupportedException("The provider must support fenced timer claims.");
        var claims = await fenced.ClaimTimersAsync(maxCount, duration, token).ConfigureAwait(false);
        return claims.Select(claim => new DurableTimerDelivery(fenced, claim)).ToArray();
    }
}
