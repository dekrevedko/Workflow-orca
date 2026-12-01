using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Providers.InMemory;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ResourceAdmissionWitnessTests
{
    public enum Case { CompetingPending, AckAfterTerminal, AckAfterNewerConsumption, StaleObserver, StaleClaimDisposal, RecoveredDispatchGap, AbortedAdmission, CompetingStepWaiters, LongThrottleDeadline, FractionalThrottleDeadline }
    public sealed class Schedules : TheoryData<Case> { public Schedules() { foreach (var row in Enum.GetValues<Case>()) Add(row); } }
    [Theory]
    [ClassData<Schedules>]
    public async Task AdmissionAuthority_Lifecycle(Case schedule)
    {
        var registry = new DurableAdmissionWitnesses();
        var original = new DurableAdmissionWitnesses.Coordinate(InstanceId.Parse(Guid.CreateVersion7().ToString()), "fiber", "op/ordinal1/D30/tokenA/fullXY");
        var next = original with { Identity = "op/ordinal2/D60/tokenA/fullXY" };
        switch (schedule)
        {
            case Case.CompetingPending:
            {
                var contenders = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => registry.Begin(original, new(4)), TestContext.Current.CancellationToken)));
                using var winner = Assert.IsType<DurableAdmissionWitnesses.Admission>(Assert.Single(contenders, row => row is not null));
                Assert.Single(contenders, row => row is null);
                Assert.True(registry.Inspect(original, new(5)) == DurableAdmissionWitnesses.Observation.Busy,
                    "R05.AdmissionSingleOwner: a native-committed/pre-ack reader must defer to the one pending owner");
                winner.Acknowledge(new(5));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, registry.Inspect(original, new(5)));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, registry.TryClaim(original, new(5), false, out var claim));
                using (claim)
                {
                    Assert.Equal(DurableAdmissionWitnesses.Observation.Busy, registry.TryClaim(original, new(5), false, out var duplicate)); Assert.Null(duplicate);
                }
                winner.Acknowledge(new(5)); Assert.Equal(0, registry.Count);
                break;
            }
            case Case.AckAfterTerminal:
            {
                using var pending = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(original, new(4)));
                registry.ObserveTerminal(original.Instance); pending.Acknowledge(new(5));
                Assert.True(registry.Inspect(original, new(9)) == DurableAdmissionWitnesses.Observation.Missing && registry.Count == 0,
                    "R05.AckCannotResurrect: a delayed successful ack cannot restore authority retired at terminal observation");
                break;
            }
            case Case.AckAfterNewerConsumption:
            {
                using var older = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(original, new(4)));
                using var newer = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(next, new(6)));
                newer.Acknowledge(new(7)); older.Acknowledge(new(5));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, registry.TryClaim(next, new(7), false, out var claim));
                Assert.NotNull(claim); claim.Dispose(); older.Acknowledge(new(5));
                Assert.True(registry.Count == 0 && registry.Inspect(original, new(9)) == DurableAdmissionWitnesses.Observation.Missing,
                    "R05.AckCannotResurrectAfterConsumption: an empty map after newer consumption cannot accept the old pending handle");
                break;
            }
            case Case.StaleObserver:
            {
                using var newer = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(next, new(6))); newer.Acknowledge(new(7));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Missing, registry.Inspect(original, new(5)));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Busy, registry.TryClaim(original, new(5), true, out var staleClaim)); Assert.Null(staleClaim);
                Assert.True(registry.Inspect(next, new(7)) == DurableAdmissionWitnesses.Observation.Ready,
                    "R05.StaleObservationPreservesNewer: old W and coordinate cannot erase or claim a newer acknowledged admission");
                registry.ObserveTerminal(original.Instance); break;
            }
            case Case.StaleClaimDisposal:
            {
                using var older = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(original, new(4))); older.Acknowledge(new(5));
                Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, registry.TryClaim(original, new(5), false, out var oldClaim)); Assert.NotNull(oldClaim);
                using var newer = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(next, new(6))); newer.Acknowledge(new(7)); oldClaim.Dispose();
                Assert.True(registry.Inspect(next, new(7)) == DurableAdmissionWitnesses.Observation.Ready,
                    "R05.ClaimDisposalPreservesSuccessor: an old physical owner's disposal cannot remove a different installed handle");
                registry.ObserveTerminal(original.Instance); break;
            }
            case Case.RecoveredDispatchGap:
            {
                Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, registry.TryClaim(original, new(8), true, out var recovered));
                Assert.NotNull(recovered);
                Assert.True(registry.Inspect(original, new(8)) == DurableAdmissionWitnesses.Observation.Busy,
                    "R05.RecoveryClaimOwnsDispatchGap: local claim exists before EnterStep and while an ambiguous body is active");
                Assert.Equal(DurableAdmissionWitnesses.Observation.Busy, registry.TryClaim(original, new(8), true, out var duplicate)); Assert.Null(duplicate);
                recovered.Dispose(); Assert.Equal(DurableAdmissionWitnesses.Observation.Missing, registry.Inspect(original, new(8))); break;
            }
            case Case.AbortedAdmission:
            {
                var pending = Assert.IsType<DurableAdmissionWitnesses.Admission>(registry.Begin(original, new(4))); pending.Dispose();
                Assert.True(registry.Inspect(original, new(5)) == DurableAdmissionWitnesses.Observation.Missing,
                    "R05.AbortRetiresOnlyOwner: a lost acknowledgement supplies no clean dispatch proof");
                pending.Acknowledge(new(5)); Assert.Equal(0, registry.Count); break;
            }
            case Case.CompetingStepWaiters:
            {
                await using var host = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
                var runtime = new DurableCommandRuntime(host.GetRequiredService<IWorkflowEventStore>());
                var contenders = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => runtime.TryEnterStep(original.Instance, TestContext.Current.CancellationToken))));
                using var winner = Assert.IsType<DurableCommandRuntime.StepCancellationScope>(Assert.Single(contenders, row => row is not null));
                Assert.Single(contenders, row => row is null);
                Assert.True(runtime.HasRunningStep(original.Instance), "R05.OneLocalThrottleWaitOwner: a failed competing EnterStep must leave the actual wait owner installed");
                winner.Dispose(); Assert.False(runtime.HasRunningStep(original.Instance)); break;
            }
            case Case.LongThrottleDeadline or Case.FractionalThrottleDeadline:
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var clock = new Clock(DateTimeOffset.UnixEpoch); var observedClock = new TimerObservation(clock.TimeProvider);
                var coordinator = new DurableStepThrottleCoordinator(new Dictionary<Type, int> { [typeof(TimingStep)] = 1 });
                Assert.True(coordinator.TryEnter(typeof(TimingStep), out var permit)); await using var physicalOwner = permit;
                var remaining = schedule == Case.LongThrottleDeadline ? TimeSpan.FromDays(60) : TimeSpan.FromTicks(1);
                var waiting = Task.Run(async () => await coordinator.EnterBeforeDeadlineAsync(typeof(TimingStep), clock.Now + remaining, observedClock, deadline.Token), deadline.Token);
                var first = await Task.WhenAny(waiting, observedClock.Created.Task).WaitAsync(deadline.Token);
                if (first == waiting) { await waiting; Assert.Fail("R05.PositiveThrottleTimer: unavailable capacity must use a real positive timer"); }
                var due = await observedClock.Created.Task.WaitAsync(deadline.Token);
                Assert.True(due > TimeSpan.Zero && due <= TimeSpan.FromMilliseconds(uint.MaxValue - 1),
                    "R05.RepresentableThrottleTimer: valid long and fractional original deadlines must use a representable nonzero wait");
                Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots); Assert.Equal(1, Assert.Single(coordinator.Snapshot()).WaitDepth);
                clock.Advance(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining);
                Assert.Null(await waiting.WaitAsync(deadline.Token)); Assert.Equal(0, Assert.Single(coordinator.Snapshot()).WaitDepth);
                await physicalOwner.DisposeAsync(); Assert.True(coordinator.TryEnter(typeof(TimingStep), out var successor)); await successor.DisposeAsync();
                Assert.Equal(0, Assert.Single(coordinator.Snapshot()).ActiveSlots); break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(schedule));
        }
        registry.ObserveTerminal(original.Instance); Assert.Equal(0, registry.Count);
    }
    private sealed class TimingStep : IStep<int>
    { public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) => throw new InvalidOperationException("Timing-only coordinator test has no author invocation."); }
    private sealed class TimerObservation(TimeProvider inner) : TimeProvider
    {
        internal TaskCompletionSource<TimeSpan> Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { var timer = inner.CreateTimer(callback, state, dueTime, period); Created.TrySetResult(dueTime); return timer; }
    }
}
