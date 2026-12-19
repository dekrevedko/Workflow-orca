using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-651")]
public sealed class ClaimDispositionTests
{
    [Fact]
    public async Task LegacyTimerOperationsFailBeforeMutation()
    {
        using var store = InMemoryProviderPorts.Create();
        var token = TestContext.Current.CancellationToken;
        var timer = new TimerScheduleRequest
        {
            TimerId = new TimerId(Guid.CreateVersion7()), InstanceId = InstanceId.Parse(Guid.CreateVersion7().ToString()),
            CommandId = CommandId.New(), FireAt = DateTimeOffset.UtcNow, WakeupName = "test"
        };
        await Assert.ThrowsAsync<NotSupportedException>(() => store.TimerScheduler.ScheduleAsync(timer, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.TimerScheduler.ClaimDueAsync(timer.FireAt, 1, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.TimerScheduler.CompleteAsync(timer.TimerId, token));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.TimerScheduler.ReleaseAsync(timer.TimerId, token));
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("workflow-event")]
    public async Task ExpiredOutboxClaimCannotBeSettledBeforeOrAfterReassignment(string kind)
    {
        var clock = new Clock();
        using var store = InMemoryProviderPorts.Create(clock);
        var token = TestContext.Current.CancellationToken;
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var id = OutboxRecordId.New();
        Assert.True((await store.EventStore.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(instance), ExpectedVersion = StreamVersion.Empty,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create(Guid.CreateVersion7().ToString("N")), InstanceId = instance,
                CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = clock.Now,
                DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
            }],
            OutboxRecords = [new OutboxWrite(id, kind, [7])]
        }, token)).IsSuccess);
        var outbox = store.OutboxStore;
        var request = new OutboxClaimRequest(1, clock.Now, TimeSpan.FromSeconds(5))
            { KindSelector = OutboxKindSelector.Including(kind) };
        var old = Assert.Single(await outbox.ClaimAsync(request, token));
        clock.Now += request.LeaseDuration;
        Assert.False(await outbox.MarkAsync(id, old.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.False(await outbox.MarkPoisonedAsync(id, old.DispatchAttempt, "invalid", null, token));
        Assert.False(await outbox.ReleaseAsync(id, old.DispatchAttempt, token));
        var current = Assert.Single(await outbox.ClaimAsync(request, token));
        Assert.NotEqual(old.DispatchAttempt, current.DispatchAttempt);
        Assert.Empty(await outbox.ClaimAsync(request with { ClaimedAt = clock.Now.AddDays(1) }, token));
        Assert.False(await outbox.MarkAsync(id, old.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.False(await outbox.ReleaseAsync(id, old.DispatchAttempt, token));
        Assert.True(await outbox.MarkAsync(id, current.DispatchAttempt, OutboxRecordState.Dispatched, token));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

// The verification executables exercise the same test seam and exact claim
// capability as the provider tests, without adding production assembly friends.
public static class CertificationClaimAdapter
{
    public static void SetProviderTime(IWorkflowOutboxStore store, DateTimeOffset now) =>
        EventStoreCertificationTests.SetClaimClock(store, () => now);

    public static async Task<IReadOnlyList<(FireTimerCommand Command, Func<CancellationToken, Task<bool>> CompleteAsync)>>
        ClaimTimersAsync(ITimerScheduler scheduler, int count, TimeSpan lease, CancellationToken token)
    {
        var deliveries = await Engine.Durable.Execution.DurableTimerDelivery.ClaimAsync(scheduler, count, lease, token);
        return deliveries.Select(delivery =>
            (delivery.Command, (Func<CancellationToken, Task<bool>>)delivery.CompleteAsync)).ToArray();
    }
}
