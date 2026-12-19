using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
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
    public static async Task VerifyAsync(IWorkflowEventStore store, CancellationToken token, bool globalWaitIds = false)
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
        await VerifyProjectionWritesAsync(id);
        if (globalWaitIds) await VerifyWaitOwnershipAsync();
        if (misses.Count != 0) Assert.Fail(string.Join(", ", misses));

        async Task VerifyProjectionWritesAsync(InstanceId purged)
        {
            var raw = NewInstance();
            var managed = NewInstance();
            var grant = await Take(managed);
            var waiting = Write(managed, WorkflowInstanceStatus.Waiting);
            Assert.True((await store.AppendAsync(Batch(managed) with
            {
                Owner = grant, ProjectionOperations = [waiting]
            }, token)).IsSuccess);
            await Release(grant);

            // A repair of a legacy unowned projection remains legal. One protected
            // target anywhere in a standalone batch must roll back the entire batch.
            await projection.ApplyAsync([Write(raw, WorkflowInstanceStatus.Running)], token);
            var overwrite = Write(raw, WorkflowInstanceStatus.Completed);
            await RejectApply("standalone mixed batch", [overwrite, Write(managed, WorkflowInstanceStatus.Completed)]);
            await RejectApply("standalone nested owner", [Write(managed, WorkflowInstanceStatus.Completed) with { InstanceId = raw }]);
            await RejectApply("standalone retired owner", [Write(purged, WorkflowInstanceStatus.Completed)]);
            if ((await projection.GetAsync(raw, token)).Value.Status != WorkflowInstanceStatus.Running)
                misses.Add("partial standalone projection write");
            if ((await projection.GetAsync(managed, token)).Value.Status != WorkflowInstanceStatus.Waiting)
                misses.Add("overwritten managed projection");
            if ((await projection.GetAsync(purged, token)).HasValue)
                misses.Add("resurrected retired projection");
            await projection.ApplyAsync([overwrite], token);
            Assert.Equal(WorkflowInstanceStatus.Completed, (await projection.GetAsync(raw, token)).Value.Status);

            async Task RejectApply(string label, ProjectionWrite[] operations)
            {
                var failure = await Record.ExceptionAsync(() => projection.ApplyAsync(operations, token));
                if (failure is null) misses.Add(label);
                else Assert.IsType<InvalidOperationException>(failure);
            }
        }

        async Task VerifyWaitOwnershipAsync()
        {
            var a = NewInstance();
            var b = NewInstance();
            var aGrant = await Take(a);
            var bGrant = await Take(b);
            var own = Batch(a) with { Owner = aGrant };
            var foreign = Batch(b) with { Owner = bGrant };
            var wait = new WorkflowProjectionActiveWaitSnapshot
            {
                WaitId = WaitId.Parse(Guid.NewGuid().ToString()), EventName = "audit",
                CorrelationId = CorrelationId.Create("original"), RegisteredAt = now, Status = "active", Mode = "cold"
            };
            var changed = wait with { CorrelationId = CorrelationId.Create("changed") };
            Assert.True((await store.AppendAsync(foreign with
            {
                ProjectionOperations = [Write(b, WorkflowInstanceStatus.Running)]
            }, token)).IsSuccess);

            // PostgreSQL indexes waits globally. Both the direct operation and
            // a wait nested in a summary must respect the stored wait owner.
            foreach (var (label, operation) in new[]
            {
                ("delete", new ProjectionWrite(b, ProjectionOperationKind.RemoveActiveWait) { WaitId = wait.WaitId }),
                ("upsert", new ProjectionWrite(b, ProjectionOperationKind.UpsertActiveWait) { ActiveWait = changed }),
                ("nested", Write(b, WorkflowInstanceStatus.Waiting, changed))
            })
            {
                Assert.True((await store.AppendAsync(own with
                {
                    ProjectionOperations = [Write(a, WorkflowInstanceStatus.Waiting, wait)]
                }, token)).IsSuccess);
                var result = await store.AppendAsync(foreign with
                {
                    ProjectionOperations = [operation],
                    Checkpoint = label == "delete" ? null : new CheckpointWrite(b, StreamVersion.Empty, "audit", [7])
                }, token);
                if (label == "delete") Assert.True(result.IsSuccess);
                else if (result.IsSuccess) misses.Add("foreign wait accepted " + label);
                else Assert.IsType<WorkflowConcurrencyException>(result.Error);
                if ((await store.LoadCheckpointAsync(b, token)).HasValue ||
                    (await projection.GetAsync(b, token)).Value.Status != WorkflowInstanceStatus.Running)
                    misses.Add("partial foreign commit " + label);
                var retained = (await projection.GetAsync(a, token)).Value.ActiveWaits;
                if (retained.Count != 1 || !retained[0].WaitId.Equals(wait.WaitId) ||
                    !retained[0].CorrelationId.Equals(wait.CorrelationId))
                    misses.Add("foreign wait changed " + label);
            }
            Assert.True((await store.AppendAsync(own with
            {
                ProjectionOperations = [new ProjectionWrite(a, ProjectionOperationKind.UpsertActiveWait) { ActiveWait = changed }]
            }, token)).IsSuccess);
            Assert.Equal(changed.CorrelationId, Assert.Single((await projection.GetAsync(a, token)).Value.ActiveWaits).CorrelationId);
            Assert.True((await store.AppendAsync(own with
            {
                ProjectionOperations = [new ProjectionWrite(a, ProjectionOperationKind.RemoveActiveWait) { WaitId = wait.WaitId }]
            }, token)).IsSuccess);
            Assert.Empty((await projection.GetAsync(a, token)).Value.ActiveWaits);
            await Release(aGrant);
            await Release(bGrant);
        }

        ProjectionWrite Write(InstanceId key, WorkflowInstanceStatus status, WorkflowProjectionActiveWaitSnapshot? wait = null) =>
            new(key, ProjectionOperationKind.UpsertSummary)
            {
                InstanceSnapshot = summary with { InstanceId = key, Status = status, ActiveWaits = wait is null ? [] : [wait] }
            };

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
