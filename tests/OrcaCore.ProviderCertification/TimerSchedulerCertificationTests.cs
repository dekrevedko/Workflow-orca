using AwesomeAssertions;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public abstract class TimerSchedulerCertificationTests
{
    protected abstract ITimerScheduler CreateTimerScheduler();

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(5);

    public static async Task<IReadOnlyList<(FireTimerCommand Command, Func<CancellationToken, Task<bool>> CompleteAsync)>>
        ClaimForCertificationAsync(ITimerScheduler scheduler, CancellationToken token)
    {
        var deliveries = await Engine.Durable.Execution.DurableTimerDelivery.ClaimAsync(scheduler, 10, Lease, token);
        return deliveries.Select(d => (d.Command, (Func<CancellationToken, Task<bool>>)d.CompleteAsync)).ToArray();
    }

    private async Task<IFencedTimerScheduler> ScheduleAsync(TimerScheduleRequest timer)
    {
        var scheduler = Assert.IsAssignableFrom<IFencedTimerScheduler>(CreateTimerScheduler());
        var store = Assert.IsAssignableFrom<IWorkflowEventStore>(scheduler);
        var result = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(timer.InstanceId), ExpectedVersion = StreamVersion.Empty,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create(Guid.CreateVersion7().ToString("N")), InstanceId = timer.InstanceId,
                CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = Timestamp(1),
                DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
            }],
            TimerSchedules = [timer]
        }, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess);
        return scheduler;
    }

    protected static async Task VerifyCompetingStoresAsync(
        ITimerScheduler owner, ITimerScheduler replacement, CancellationToken token)
    {
        var a = Assert.IsAssignableFrom<IFencedTimerScheduler>(owner);
        var b = Assert.IsAssignableFrom<IFencedTimerScheduler>(replacement);
        var now = Timestamp(10);
        a.InstanceAuthorityClock.TestUtcNow = b.InstanceAuthorityClock.TestUtcNow = () => now;
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var timer = Request(now) with { InstanceId = instance };
        var outboxId = OutboxRecordId.New();
        var append = await ((IWorkflowEventStore)a).AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(instance), ExpectedVersion = StreamVersion.Empty,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create(Guid.CreateVersion7().ToString("N")), InstanceId = instance,
                CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = now,
                DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
            }],
            TimerSchedules = [timer], OutboxRecords = [new OutboxWrite(outboxId, OutboxKinds.Continue, [7])]
        }, token);
        Assert.True(append.IsSuccess);
        var old = Assert.Single(await a.ClaimTimersAsync(1, Lease, token));
        var request = new OutboxClaimRequest(1, now, Lease)
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
        var first = Assert.Single(await ((IWorkflowOutboxStore)a).ClaimAsync(request, token));
        now += Lease;
        var current = Assert.Single(await b.ClaimTimersAsync(1, Lease, token));
        var second = Assert.Single(await ((IWorkflowOutboxStore)b).ClaimAsync(request, token));
        Assert.NotEqual(old.Attempt, current.Attempt);
        Assert.NotEqual(first.DispatchAttempt, second.DispatchAttempt);
        Assert.False(await a.SettleTimerAsync(old, true, token));
        Assert.False(await a.SettleTimerAsync(old, false, token));
        Assert.False(await ((IWorkflowOutboxStore)a).MarkPoisonedAsync(outboxId, first.DispatchAttempt, "invalid", null, token));
        Assert.False(await ((IWorkflowOutboxStore)a).ReleaseAsync(outboxId, first.DispatchAttempt, token));
        Assert.True(await b.SettleTimerAsync(current, true, token));
        Assert.True(await ((IWorkflowOutboxStore)b).MarkAsync(outboxId, second.DispatchAttempt, OutboxRecordState.Dispatched, token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-651")]
    public async Task ForeignStreamCannotReplaceOrRetargetAClaimedTimer(bool sameTarget)
    {
        var token = TestContext.Current.CancellationToken;
        var timer = Request(DateTimeOffset.UnixEpoch);
        var scheduler = await ScheduleAsync(timer);
        var current = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        var other = InstanceIdValue(2);
        var signal = OutboxRecordId.New();
        var store = (IWorkflowEventStore)scheduler;
        var result = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(other), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = [new OutboxWrite(signal, OutboxKinds.Continue, [1])],
            TimerSchedules = [timer with
            {
                InstanceId = sameTarget ? timer.InstanceId : other, CommandId = CommandId.New()
            }]
        }, token);

        Assert.True(result.IsFailure);
        Assert.False((await ((IWorkflowOutboxStore)scheduler).GetStateAsync(signal, token)).HasValue);
        Assert.Empty(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.True(await scheduler.SettleTimerAsync(current, true, token));
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task NewOwnerRescheduleRetiresLiveClaimAndRejectsOldOwnerAtSameVersion()
    {
        var token = TestContext.Current.CancellationToken;
        var timer = Request(DateTimeOffset.UnixEpoch);
        var scheduler = await ScheduleAsync(timer);
        var store = (IWorkflowEventStore)scheduler;
        var authority = (IInstanceAuthorityStore)scheduler;
        var boot = Guid.CreateVersion7();
        async Task<ExecutionGrant> AcquireAsync() => Assert.IsType<ExecutionGrant>(
            await authority.UpdateAuthorityAsync(timer.InstanceId.Value,
                (row, now) => row.Take(boot, "timers", now, InstanceControl.None), token));
        var old = await AcquireAsync();
        var original = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        await InstanceOwnerTests.ExpireOwnerAsync(store, timer.InstanceId, token);
        var current = await AcquireAsync();
        var updated = timer with { CommandId = CommandId.New() };
        var reschedule = new ProviderCommitBatch
        {
            StreamId = new(timer.InstanceId), ExpectedVersion = new StreamVersion(1),
            TimerSchedules = [updated], Owner = current
        };
        Assert.True((await store.AppendAsync(reschedule, token)).IsSuccess);
        var replacement = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.Equal(updated.CommandId, replacement.Command.CommandId);
        Assert.NotEqual(original.Attempt, replacement.Attempt);
        Assert.True((await store.AppendAsync(reschedule with { Owner = old, TimerSchedules = [timer] }, token)).IsFailure);
        Assert.False(await scheduler.SettleTimerAsync(original, true, token));
        Assert.False(await scheduler.SettleTimerAsync(original, false, token));
        Assert.True(await scheduler.SettleTimerAsync(replacement, true, token));
        Assert.True(await authority.UpdateAuthorityAsync(timer.InstanceId.Value,
            (row, now) => row.Release(current, now, false), token));
    }

    [Fact]
    [Trait("AC", "EV-050")]
    public async Task ScheduleAsync_DueTimer_IsClaimableOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var request = Request(Timestamp(10));
        var scheduler = await ScheduleAsync(request);
        scheduler.InstanceAuthorityClock.TestUtcNow = () => Timestamp(10);
        var first = Assert.Single(await scheduler.ClaimTimersAsync(10, Lease, token));
        first.Command.Should().BeEquivalentTo(new FireTimerCommand
        {
            CommandId = request.CommandId, InstanceId = request.InstanceId,
            RequestedAt = Timestamp(10), TimerId = request.TimerId
        });
        Assert.Empty(await scheduler.ClaimTimersAsync(10, Lease, token));
    }

    [Fact]
    [Trait("AC", "EV-050")]
    public async Task ScheduleAsync_NotDueTimer_IsNotClaimed()
    {
        var scheduler = await ScheduleAsync(Request(Timestamp(20)));
        scheduler.InstanceAuthorityClock.TestUtcNow = () => Timestamp(19);
        Assert.Empty(await scheduler.ClaimTimersAsync(10, Lease, TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("AC", "EV-050")]
    [Trait("AC", "NF-020")]
    public async Task ClaimDueAsync_ConcurrentWorkers_ClaimTimerOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var request = Request(DateTimeOffset.UnixEpoch);
        var scheduler = await ScheduleAsync(request);
        var first = scheduler.ClaimTimersAsync(1, Lease, token);
        var second = scheduler.ClaimTimersAsync(1, Lease, token);
        var claim = Assert.Single((await Task.WhenAll(first, second).WaitAsync(token)).SelectMany(batch => batch));
        Assert.Equal(request.TimerId, claim.Command.TimerId);
        Assert.True(await scheduler.SettleTimerAsync(claim, true, token));
    }

    [Fact]
    [Trait("AC", "EV-050")]
    [Trait("AC", "AC-651")]
    public async Task ClaimDueAsync_LeaseExpires_TimerCanBeClaimedAgainUntilCompleted()
    {
        var token = TestContext.Current.CancellationToken;
        var request = Request(Timestamp(10));
        var scheduler = await ScheduleAsync(request);
        var now = Timestamp(10);
        scheduler.InstanceAuthorityClock.TestUtcNow = () => now;
        var first = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        now = Timestamp(14);
        Assert.Empty(await scheduler.ClaimTimersAsync(1, Lease, token));
        now = Timestamp(15);
        Assert.False(await scheduler.SettleTimerAsync(first, true, token));
        now = Timestamp(14);
        Assert.False(await scheduler.SettleTimerAsync(first, true, token));
        now = Timestamp(16);
        var second = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.Equal(first.Command.TimerId, second.Command.TimerId);
        Assert.NotEqual(first.Attempt, second.Attempt);
        Assert.False(await scheduler.SettleTimerAsync(first, true, token));
        Assert.False(await scheduler.SettleTimerAsync(first, false, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => scheduler.ScheduleAsync(request, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => scheduler.ClaimDueAsync(
            new TimerClaimRequest(now, 1, now, Lease), token));
        await Assert.ThrowsAsync<NotSupportedException>(() => scheduler.CompleteAsync(request.TimerId, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => scheduler.ReleaseAsync(request.TimerId, token));
        Assert.Empty(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.True(await scheduler.SettleTimerAsync(second, true, token));
        now = Timestamp(30);
        Assert.Empty(await scheduler.ClaimTimersAsync(1, Lease, token));
    }

    [Fact]
    [Trait("AC", "EV-050")]
    public async Task ReleaseAsync_ClaimedTimer_CanBeClaimedAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var request = Request(DateTimeOffset.UnixEpoch);
        var scheduler = await ScheduleAsync(request);
        var first = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.True(await scheduler.SettleTimerAsync(first, false, token));
        var second = Assert.Single(await scheduler.ClaimTimersAsync(1, Lease, token));
        Assert.NotEqual(first.Attempt, second.Attempt);
        Assert.False(await scheduler.SettleTimerAsync(first, true, token));
        Assert.True(await scheduler.SettleTimerAsync(second, true, token));
    }

    protected static TimerScheduleRequest Request(DateTimeOffset fireAt)
    {
        return new TimerScheduleRequest
        {
            TimerId = TimerIdValue(1),
            InstanceId = InstanceIdValue(1),
            CommandId = CommandIdValue(1),
            FireAt = fireAt,
            WakeupName = "approval-timeout"
        };
    }

    protected static DateTimeOffset Timestamp(int seconds)
    {
        return new DateTimeOffset(2026, 7, 2, 12, 0, seconds, TimeSpan.Zero);
    }

    protected static InstanceId InstanceIdValue(int value)
    {
        return InstanceId.Parse(GuidValue(value).ToString());
    }

    protected static CommandId CommandIdValue(int value)
    {
        return new CommandId(GuidValue(value));
    }

    protected static TimerId TimerIdValue(int value)
    {
        return new TimerId(GuidValue(value));
    }

    private static Guid GuidValue(int value)
    {
        return Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}");
    }
}

public sealed class InMemoryTimerSchedulerCertificationTests : TimerSchedulerCertificationTests
{
    protected override ITimerScheduler CreateTimerScheduler()
    {
        return InMemoryProviderPorts.Create().TimerScheduler;
    }
}
