using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-648")]
public sealed class InMemoryWriterAuditTests
{
    [Fact]
    public async Task InMemoryWriterAudit()
    {
        using var ports = InMemoryProviderPorts.Create();
        await ProviderWriterAuditTests.VerifyAsync(ports.EventStore, TestContext.Current.CancellationToken);
    }

}

public static class ProviderWriterAuditTests
{
    public static async Task VerifyAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var inbox = Assert.IsAssignableFrom<IWorkflowInboxStore>(store);
        var projection = Assert.IsAssignableFrom<IWorkflowProjectionStore>(store);
        var maintenance = Assert.IsAssignableFrom<IWorkflowProviderMaintenanceStore>(store);
        var id = NewInstance();
        var other = NewInstance();
        var owner = await Take(id);
        var outsider = await Take(other);
        var pending = EventId.Create(Guid.NewGuid().ToString());
        var now = DateTimeOffset.UtcNow;
        var summary = new WorkflowProjectionSnapshot
        {
            InstanceId = id, DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial,
            Status = WorkflowInstanceStatus.Waiting, CreatedAt = now, UpdatedAt = now
        };
        var snapshot = new ProjectionWrite(id, ProjectionOperationKind.UpsertSummary) { InstanceSnapshot = summary };
        var checkpoint = new CheckpointWrite(id, StreamVersion.Empty, "audit", [1]);
        var target = Batch(id) with { Owner = owner };
        var accepted = await store.AppendAsync(target with
        {
            Checkpoint = checkpoint,
            ProjectionOperations = [snapshot],
            InboxOperations = [new InboxWrite(pending, InboxRecordState.Received)
                { EnvelopeFingerprint = "writer-audit" }]
        }, token);
        Assert.True(accepted.IsSuccess);
        var terminal = new WorkflowCompletedEvent
        {
            InstanceId = id, EventId = EventId.Create(Guid.NewGuid().ToString()), CommandId = CommandId.New(),
            CausationId = CausationId.New(), OccurredAt = now
        };

        var misses = new List<string>();
        foreach (var source in new[] { Batch(NewInstance()), Batch(other) with { Owner = outsider } })
        {
            var stream = source.StreamId.InstanceId;
            var key = Guid.NewGuid().ToString();
            var transition = new InboxWrite(pending, InboxRecordState.Applied) { ExpectedState = InboxRecordState.Received };
            await Reject("checkpoint", source with { Checkpoint = checkpoint with { Payload = [2] } });
            await Reject("summary", source with { ProjectionOperations = [snapshot] });
            await Reject("nested summary", source with { ProjectionOperations = [snapshot with { InstanceId = stream }] });
            await Reject("start binding", source with { StartIdempotencyOperations =
                [new StartIdempotencyWrite(key, id, summary.DefinitionId, summary.DefinitionVersion, "def", "in")] });
            await Reject("poison target", source with { InboxTargetPoisonOperations =
                [new InboxTargetPoisonWrite(id, "audit")] });
            await Reject("direct revision", source with { InboxRouteMutations =
                [new InboxRouteMutation(InboxRouteKey.Direct(id, EventName.Create("audit"), new EventContractVersion(1),
                    CorrelationId.Create(key)), 0)] });
            await Reject("inbox target", source with { InboxOperations = [transition with { TargetInstanceId = id }] });
            await Reject("inbox identity", source with { InboxOperations = [transition] });
            await Reject("workflow event", source with { Events = [terminal] });
        }
        var archived = NewInstance();
        var archiver = await Take(archived);
        var archival = Batch(archived) with
        {
            Owner = archiver,
            Events = [terminal with { InstanceId = archived, EventId = EventId.Create(Guid.NewGuid().ToString()) }],
            ProjectionOperations = [snapshot with
            {
                InstanceId = archived,
                InstanceSnapshot = summary with { InstanceId = archived, Status = WorkflowInstanceStatus.Completed }
            }]
        };
        Assert.True((await store.AppendAsync(archival, token)).IsSuccess);
        var time = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var original = time.TestUtcNow;
        var expiry = await authority.UpdateAuthorityAsync(archived.Value, (row, _) => row.Until, token);
        try
        {
            time.TestUtcNow = () => expiry;
            var result = await maintenance.ArchiveForMaintenanceAsync(new(archived, now), token);
            if (result.Disposition != WorkflowProviderMaintenanceDisposition.Archived) misses.Add("archive at expiry");
            time.TestUtcNow = () => expiry.AddSeconds(-1);
            if (await authority.UpdateAuthorityAsync(archived.Value, (row, at) => row.Renew(archiver, at), token) is not null)
                misses.Add("archive resurrected old owner");
        }
        finally { time.TestUtcNow = original; }

        if (misses.Count != 0) Assert.Fail(string.Join(", ", misses));
        Assert.Equal(new byte[] { 1 }, (await store.LoadCheckpointAsync(id, token)).Value.Payload);
        Assert.Equal(InboxRecordState.Received, (await inbox.GetByEventIdAsync(pending, token)).Value.State);
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await projection.GetAsync(id, token)).Value.Status);

        var closed = target with
        {
            Events = [terminal],
            ProjectionOperations = [snapshot with { InstanceSnapshot = summary with { Status = WorkflowInstanceStatus.Completed } }],
            InboxOperations = [new InboxWrite(pending, InboxRecordState.Applied) { ExpectedState = InboxRecordState.Received }],
            OwnerCleanupPending = true
        };
        Assert.True((await store.AppendAsync(closed, token)).IsSuccess);
        var request = new WorkflowProviderMaintenanceRequest(id, now);
        await RejectMaintenance();
        await Release(owner);
        await RejectMaintenance();
        var successor = await Take(id);
        var cleanup = Batch(id) with { ExpectedVersion = new StreamVersion(1), OwnerCleanupPending = false };
        Assert.True((await store.AppendAsync(cleanup with { Owner = owner }, token)).IsFailure);
        Assert.True((await store.AppendAsync(cleanup with { Owner = successor }, token)).IsSuccess);
        await RejectMaintenance();
        await Release(successor);
        Assert.True((await store.AppendAsync(cleanup, token)).IsFailure);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Archived,
            (await maintenance.ArchiveForMaintenanceAsync(request, token)).Disposition);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Purged,
            (await maintenance.PurgeForMaintenanceAsync(request, token)).Disposition);
        Assert.True((await store.AppendAsync(Batch(id) with { Checkpoint = checkpoint }, token)).IsFailure);
        Assert.Null(await authority.UpdateAuthorityAsync(id.Value,
            (row, at) => row.Take(Guid.NewGuid(), "audit", at, InstanceControl.None), token));
        await Release(outsider);

        async Task Reject(string field, ProviderCommitBatch batch)
        {
            try
            {
                if ((await store.AppendAsync(batch, token)).IsSuccess)
                    misses.Add($"{field} ({(batch.Owner is null ? "unbound" : "other owner")})");
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("Inbox transition", StringComparison.Ordinal))
            {
                // PostgreSQL reports a mismatched stored inbox identity as invalid input.
            }
        }

        async Task RejectMaintenance()
        {
            Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected,
                (await maintenance.ArchiveForMaintenanceAsync(request, token)).Disposition);
            Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected,
                (await maintenance.PurgeForMaintenanceAsync(request, token)).Disposition);
        }

        async Task<ExecutionGrant> Take(InstanceId instance) =>
            Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(instance.Value,
                (row, at) => row.Take(Guid.NewGuid(), "audit", at, InstanceControl.None), token));

        async Task Release(ExecutionGrant grant) =>
            Assert.True(await authority.UpdateAuthorityAsync(grant.Instance, (row, at) => row.Release(grant, at, false), token));

        static InstanceId NewInstance() => InstanceId.Parse(Guid.NewGuid().ToString());
        static ProviderCommitBatch Batch(InstanceId instance) =>
            new() { StreamId = new WorkflowStreamId(instance), ExpectedVersion = StreamVersion.Empty };
    }
}
