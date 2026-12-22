using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ContinuationDrainTests
{
    [Fact]
    [Trait("AC", "AC-651")]
    [Trait("AC", "AC-677")]
    [Trait("AC", "DR-AC-011")]
    public async Task StopDrainsRecoveryWithoutClaimingOrStartingTheWaitingKey()
    {
        await using var host = new ContinuationHost(1);
        var token = host.Token;
        var (first, held) = await host.ExpireAsync(1);
        await host.StartAsync();
        await host.Clock.Started.Task.WaitAsync(token);
        Assert.Empty(host.Step.Entries);
        host.Clock.Inner.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await host.Step.NextAsync(token));
        Assert.Equal(0, host.Pump.AvailableWorkers);
        var reads = host.Claims.Limits.Count;
        var second = await host.AdmitAsync(2);
        var before = (await host.Store.LoadCheckpointAsync(second, token)).Value;

        // A subsequent inbox sweep witnesses that the previous delivery tick was
        // processed. No attempt may be taken while recovery holds the only slot.
        await host.SweepAsync();
        var nextSweep = host.SweepAsync();
        await Task.WhenAny(nextSweep, host.Claims.Acquired.Task).WaitAsync(token);
        Assert.False(host.Claims.Acquired.Task.IsCompleted);
        await nextSweep;
        Assert.Equal(reads, host.Claims.Limits.Count);
        Assert.Empty(host.Claims.Active);

        var stop = host.StopAsync();
        await host.Clock.Draining.Task.WaitAsync(token);
        Assert.False(stop.IsCompleted);
        host.Step.Release(1);
        await stop.WaitAsync(token);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal([1], host.Step.Entries);
        var after = (await host.Store.LoadCheckpointAsync(second, token)).Value;
        Assert.Equal(before.StreamVersion, after.StreamVersion);
        Assert.Equal(before.Payload, after.Payload);
        var stream = new WorkflowStreamId(first);
        var returned = await host.Store.LoadTailAsync(stream, StreamVersion.Empty, token);
        var completed = Assert.Single(returned.OfType<WorkflowStepCompletedEvent>());
        Assert.Empty(returned.OfType<WorkflowCancellationRequestedEvent>());
        Assert.Equal(OutboxRecordState.Claimed, (await host.Outbox.GetStateAsync(held.OutboxRecordId, token)).Value);

        // Stop permits the entered step's outcome commit. End and the untouched
        // second admission remain recoverable through normal fresh visits.
        Assert.True(await host.Outbox.ReleaseAsync(held.OutboxRecordId, held.DispatchAttempt, token));
        host.Step.Release(2);
        while (await host.Pump.PumpOnceAsync(host.Request(), token) != 0) { }
        Assert.Equal([1, 2], host.Step.Entries);
        if (!returned.OfType<WorkflowTerminalEvent>().Any())
        {
            // The completion committed at a different instant from the old delivery.
            // A stale start signal alone must not substitute for the new obligation.
            Assert.Contains(host.Claims.Deliveries.Select(row => DurableContinuationSignal.Deserialize(row.Payload)),
                signal => signal.InstanceId.Value == first.Value && signal.OccurredAt == completed.OccurredAt);
        }
        foreach (var id in new[] { first, second })
        {
            var history = await host.Store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
            Assert.Single(history.OfType<WorkflowStepCompletedEvent>());
            Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
        }
        Assert.Empty(host.Claims.Active);
    }
}
