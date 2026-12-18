using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlContinuationClaimTests
{
    [Fact]
    public async Task ContinuationClaims_KeepOneLiveWorkerPerInstanceUntilReleaseOrExpiry()
    {
        var token = TestContext.Current.CancellationToken;
        await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await server.StartAsync(token);
        await using var store = new PostgreSqlWorkflowStore(server.GetConnectionString());
        await store.InitializeAsync(token);
        var now = DateTimeOffset.UtcNow;
        var request = new OutboxClaimRequest(1, now, TimeSpan.FromSeconds(30))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };
        var firstId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        await store.AppendAsync(Batch(firstId,
        [
            new OutboxWrite(OutboxRecordIdValue(10), OutboxKinds.Continue, [1]),
            new OutboxWrite(OutboxRecordIdValue(11), OutboxKinds.Continue, [2]),
            new OutboxWrite(OutboxRecordIdValue(12), "status", [3])
        ]), token);

        // Separate claims for different records must not split one active instance.
        var claims = await Task.WhenAll(store.ClaimAsync(request, token), store.ClaimAsync(request, token));
        var first = Assert.Single(claims.SelectMany(c => c));
        Assert.Empty(await store.ClaimAsync(request, token));
        var external = Assert.Single(await store.ClaimAsync(request with
        {
            KindSelector = OutboxKindSelector.Including("status")
        }, token));
        Assert.Equal(OutboxRecordIdValue(12), external.OutboxRecordId);

        await store.AppendAsync(Batch(InstanceId.Parse(Guid.CreateVersion7().ToString()),
            outbox: [new OutboxWrite(OutboxRecordIdValue(20), OutboxKinds.Continue, [4])]), token);
        var other = Assert.Single(await store.ClaimAsync(request, token));
        Assert.Equal(OutboxRecordIdValue(20), other.OutboxRecordId);
        Assert.True(await store.MarkAsync(first.OutboxRecordId, first.DispatchAttempt, OutboxRecordState.Dispatched, token));
        var next = Assert.Single(await store.ClaimAsync(request, token));
        Assert.NotEqual(first.OutboxRecordId, next.OutboxRecordId);
        Assert.Empty(await store.ClaimAsync(request with { ClaimedAt = now.AddSeconds(29) }, token));

        var recovered = await store.ClaimAsync(request with { ClaimedAt = now.AddSeconds(30), MaxCount = 10 }, token);
        Assert.Equal(2, recovered.Count);
        Assert.All(recovered, r => Assert.Equal(2, r.DispatchAttempt));
        Assert.False(await store.MarkAsync(next.OutboxRecordId, next.DispatchAttempt, OutboxRecordState.Dispatched, token));
        foreach (var row in recovered)
            Assert.True(await store.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));
        var released = await store.ClaimAsync(request with { ClaimedAt = now.AddSeconds(31), MaxCount = 10 }, token);
        Assert.Equal(2, released.Count);
    }

    private static OutboxRecordId OutboxRecordIdValue(int number) =>
        new(Guid.Parse($"00000000-0000-0000-0000-{number:D12}"));

    private static ProviderCommitBatch Batch(InstanceId instanceId, IReadOnlyList<OutboxWrite> outbox) => new()
    {
        StreamId = new WorkflowStreamId(instanceId),
        ExpectedVersion = StreamVersion.Empty,
        Events = [new WorkflowStartedEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()),
            InstanceId = instanceId,
            CommandId = CommandId.New(),
            CausationId = new CausationId(Guid.CreateVersion7()),
            OccurredAt = DateTimeOffset.UtcNow,
            DefinitionId = DefinitionId.New(),
            DefinitionVersion = DefinitionVersion.Initial
        }],
        OutboxRecords = outbox
    };
}
