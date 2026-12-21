using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-685")]
public sealed class ContinuationIdentityTests
{
    [Fact]
    public async Task UntaggedSignalCannotRedirectItsVisitToAnotherStream()
    {
        await using var host = new ContinuationHost(1);
        var id = await host.AdmitAsync(1);
        var other = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var request = host.Request() with { MaxCount = 1 };
        var initial = Assert.Single(await host.Outbox.ClaimAsync(request, host.Token));
        Assert.Equal(id.Value, initial.ClaimedStreamId);
        var stream = new WorkflowStreamId(InstanceId.Parse(Guid.CreateVersion7().ToString()));
        var activation = await ((IInstanceAuthorityStore)host.Store)
            .UpdateAuthorityAsync(id.Value, (row, _) => row.Activation, host.Token);
        Assert.NotNull(activation);
        var fake = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, new DurableContinuationSignal
        {
            InstanceId = other, OccurredAt = host.Clock.GetUtcNow()
        }.Serialize());
        Assert.True((await host.Store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Activation = activation
        }, host.Token)).IsSuccess);
        Assert.True((await host.Store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, OutboxRecords = [fake]
        }, host.Token)).IsSuccess);
        Assert.Equal(0, await host.Pump.PumpOnceAsync(request, host.Token));
        Assert.Equal(OutboxRecordState.Poisoned, (await host.Outbox.GetStateAsync(fake.OutboxRecordId, host.Token)).Value);
        Assert.True(await host.Outbox.ReleaseAsync(initial.OutboxRecordId, initial.DispatchAttempt, host.Token));
        Assert.Empty(host.Step.Entries);
        Assert.Equal(1, host.Pump.AvailableWorkers);
    }
}
