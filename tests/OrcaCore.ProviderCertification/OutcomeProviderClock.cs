using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// Used by the two independent process phases. Each host samples its scheduled
// provider time under the database lock instead of reading the driver's clock.
public static class OutcomeProviderClock
{
    public static void Set(IWorkflowEventStore store, DateTimeOffset now) =>
        Set(store, () => now);

    // Crash rehearsals advance time between processes, but retries still need a ticking clock.
    public static void Set(IWorkflowEventStore store, Func<DateTimeOffset> utcNow) =>
        Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock.TestUtcNow = utcNow;
}
