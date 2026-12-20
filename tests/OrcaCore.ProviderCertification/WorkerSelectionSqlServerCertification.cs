using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class WorkerSelectionSqlServerCertification
{
    private static WorkerCapabilities Empty(IServiceProvider services) => new(
        services.GetRequiredService<IWorkflowContractCatalog>().Incarnation,
        new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

    private static OutboxClaimRequest Claim(WorkerCapabilities capabilities) =>
        new(1, default, TimeSpan.FromMinutes(2)) { Capabilities = capabilities };

    public static async Task AssertPartitionedRecoveryAsync(IServiceProvider services, CancellationToken token)
    {
        var worker = Empty(services) with { Partition = "invoices" };
        var events = services.GetRequiredService<IWorkflowEventStore>();
        var authority = (IInstanceAuthorityStore)events;
        var recovery = (IWorkerRecoverySelection)events;
        var foreign = Guid.Parse("10000000-0000-7000-8000-000000000001");
        var local = Guid.Parse("10000000-0000-7000-8000-000000000002");
        foreach (var id in new[] { foreign, local })
        {
            await authority.UpdateAuthorityAsync(id, (row, now) =>
            {
                row.Partition = id == local ? "invoices" : "invoices ";
                row.Activation = new WorkerActivation("def", "unavailable", []);
                row.WorkflowDeadline = row.RecoverAt = now.AddMinutes(-1);
                return true;
            }, token);
        }
        Assert.Equal(foreign, Assert.Single(await recovery.DiscoverEligibleAsync(worker with { Partition = null }, 1, token)));
        Assert.Equal(local, Assert.Single(await recovery.DiscoverEligibleAsync(worker, 1, token)));
        await authority.UpdateAuthorityAsync(foreign, (row, _) =>
        {
            row.Partition = "INVOICES";
            row.Activation = null;
            row.Control = InstanceControl.Cancellation;
            row.CleanupPending = true;
            return true;
        }, token);
        Assert.Equal(local, Assert.Single(await recovery.DiscoverEligibleAsync(worker, 1, token)));
        await authority.UpdateAuthorityAsync(foreign, (row, now) =>
        {
            row.Partition = worker.Partition;
            row.Activation = new WorkerActivation("def", "unavailable", []);
            row.Control = InstanceControl.None;
            row.CleanupPending = false;
            row.WorkflowDeadline = null;
            var grant = new ExecutionGrant(row.Store, foreign, Guid.NewGuid(), 1, 1, 0, InstanceControl.None);
            foreach (var residual in new[] { true, false })
            {
                var receipt = new PhysicalDispatch(Guid.NewGuid(), grant, 1, "test", 1, false);
                row.Activity.Add(receipt.Id, new ActivityEvidence(receipt, now, residual ? null : now, residual));
            }
            return true;
        }, token);
        Assert.Equal(local, Assert.Single(await recovery.DiscoverEligibleAsync(worker, 1, token)));
        await authority.UpdateAuthorityAsync(foreign, (row, _) =>
        {
            var receipt = row.Activity.First();
            row.Activity[receipt.Key] = receipt.Value with { Residual = false, Returned = null };
            return true;
        }, token);
        Assert.Equal(foreign, Assert.Single(await recovery.DiscoverEligibleAsync(worker, 1, token)));
    }

    public static async Task AssertSkewAsync(IServiceProvider first, IServiceProvider second,
        Func<Func<Task>, Task> withLock, Action<string> report, CancellationToken token)
    {
        const int count = 2048;
        var old = WorkerCapabilities.WriterKey("invoice", 1, "old");
        var current = WorkerCapabilities.WriterKey("invoice", 2, "new");
        var now = DateTimeOffset.UtcNow;
        OutboxWrite Publish(string key) => new(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, [0xff])
            { WorkerWriterKey = key, WorkerEnqueuedAt = now };
        var healthy = Publish(current);
        var writes = Enumerable.Range(0, count).Select(_ => Publish(old)).Append(healthy).ToArray();
        var batch = new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = writes
        };
        var workers = Empty(first) with { Writers = new HashSet<string> { current } };
        var large = workers with
        {
            Writers = Enumerable.Range(0, 4096).Select(i => $"other/{i}").Append(current).ToHashSet()
        };
        var a = first.GetRequiredService<IWorkflowOutboxStore>();
        var b = second.GetRequiredService<IWorkflowOutboxStore>();
        Assert.True((await first.GetRequiredService<IWorkflowEventStore>().AppendAsync(batch, token)).IsSuccess);
        Assert.Empty(await b.ClaimAsync(1, token));
        Assert.Empty(await b.ClaimAsync(Claim(Empty(first)), token));
        var backlog = (IWorkerBacklog)a;
        Assert.Single(await backlog.ReadBacklogAsync(workers, 1, token));
        var aggregates = await backlog.ReadBacklogAsync(workers, 0, token);
        Assert.Equal(2, aggregates.Count);
        Assert.Contains(new WorkerBacklog("publish", string.Empty, false, count, now), aggregates);
        Assert.Contains(new WorkerBacklog("publish", string.Empty, true, 1, now), aggregates);
        var rows = await backlog.ReadBacklogAsync(workers, 10, token);
        Assert.Contains(new WorkerBacklog("publish", old, false, count, now), rows);
        Assert.Contains(new WorkerBacklog("publish", current, true, 1, now), rows);

        await withLock(async () =>
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => b.ClaimAsync(Claim(workers), token));
            Assert.Contains("could not be acquired", error.Message);
        });

        var timer = Stopwatch.StartNew();
        var winner = Assert.Single(await b.ClaimAsync(Claim(workers), token));
        report($"writers=1, prefix={count}, limit=1, claim={timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(healthy.OutboxRecordId, winner.OutboxRecordId);
        Assert.Equal(1, winner.DispatchAttempt);
        Assert.True(await b.ReleaseAsync(winner.OutboxRecordId, 1, token));

        timer.Restart();
        var raced = await Task.WhenAll(a.ClaimAsync(Claim(large), token), b.ClaimAsync(Claim(large), token));
        report($"writers={large.Writers.Count}, prefix={count}, limit=1, two contenders={timer.Elapsed.TotalMilliseconds:F2} ms");
        var next = Assert.Single(raced.SelectMany(claim => claim));
        Assert.Equal(winner.OutboxRecordId, next.OutboxRecordId);
        Assert.Equal(2, next.DispatchAttempt);
        using (new WorkerSettlement(workers with { Incarnation = Guid.NewGuid() }))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.ReleaseAsync(next.OutboxRecordId, 2, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.MarkAsync(next.OutboxRecordId, 2, OutboxRecordState.Dispatched, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.MarkPoisonedAsync(next.OutboxRecordId, 2, "invalid", null, token));
        }
        Assert.False(await b.ReleaseAsync(winner.OutboxRecordId, 1, token));
        Assert.True(await a.MarkAsync(next.OutboxRecordId, 2, OutboxRecordState.Dispatched, token));
        var restored = Assert.Single(await a.ClaimAsync(Claim(workers with { Writers = new HashSet<string> { old } }), token));
        Assert.Equal(1, restored.DispatchAttempt);
        Assert.Equal(writes[0].OutboxRecordId, restored.OutboxRecordId);
    }

    public static IEnumerable<(ProviderCommitBatch Batch, InboxStartOrDeliverAcceptance Start, string Payload)>
        Population(IServiceProvider services, Guid definition, int prefix, DateTimeOffset due)
    {
        var store = Empty(services).Incarnation;
        var id = DefinitionId.Parse(definition.ToString());
        for (var n = 1; n <= prefix + 2; n++)
        {
            var version = n <= prefix ? 2 : 1;
            var instance = InstanceId.Parse(FormattableString.Invariant($"10000000-0000-7000-8000-{n:D12}"));
            var activation = new WorkerActivation(WorkerCapabilities.DefinitionKey(definition, version),
                WorkerCapabilities.ExecutionKey(definition, version, "plan", "manifest"), ["nominal/" + version]);
            var authority = new InstanceAuthority
                { Instance = instance.Value, Store = store, RecoverAt = due, Activation = activation };
            var batch = new ProviderCommitBatch
            {
                StreamId = new(instance), ExpectedVersion = StreamVersion.Empty,
                OutboxRecords =
                [
                    new(OutboxRecordId.New(), OutboxKinds.Continue, [0xff])
                        { WorkerInstanceId = instance.Value, WorkerEnqueuedAt = due },
                    new(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, [0xfe])
                        { WorkerWriterKey = "writer/" + version, WorkerEnqueuedAt = due }
                ]
            };
            var key = "invoice-start-" + n;
            var route = new DurableEventRouteEnvelope
            {
                DefinitionId = id, DefinitionVersion = new(version), StartIdempotencyKey = key,
                Kind = InboxRouteKinds.StartOrDeliver, WorkflowInputContentType = "application/json",
                WorkflowInputSchemaDigest = new string('1', 64), WorkflowInputPayload = [1]
            };
            var envelope = new DurableEventEnvelope
            {
                EventId = EventId.Create(key), EventName = "invoice", EventContractVersion = 1,
                CorrelationId = CorrelationId.Create(key), PayloadContentType = "application/json",
                Payload = [2], PayloadSchemaDigest = new string('2', 64), OccurredAt = due, Route = route
            };
            var start = new InboxStartOrDeliverAcceptance(new(envelope, key, due), id,
                route.DefinitionVersion, key, route.WorkflowInputContentType, route.WorkflowInputPayload, key);
            yield return (batch, start, System.Text.Json.JsonSerializer.Serialize(authority, InstanceAuthorityJson.Default.InstanceAuthority));
        }
    }
}
