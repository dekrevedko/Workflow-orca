using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// Tests on provider ports. The relational test assemblies supply independent roots.
public static class WorkerSelectionCertification
{
    public static Task<IReadOnlyList<Guid>> SelectRecoveryAsync(IWorkflowEventStore store, Guid incarnation,
        bool compatible, CancellationToken token)
    {
        var empty = new HashSet<string>();
        var executions = compatible ? new HashSet<string> { "save" } : empty;
        var worker = new WorkerCapabilities(incarnation, empty, executions, empty, empty);
        return ((IWorkerRecoverySelection)store).DiscoverEligibleAsync(worker, 1, token).AsTask();
    }

    public static async Task VerifySelectionAsync(IServiceProvider first, IServiceProvider second, CancellationToken token)
    {
        var catalog = first.GetRequiredService<IWorkflowContractCatalog>();
        var events = first.GetRequiredService<IWorkflowEventStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var recovery = Assert.IsAssignableFrom<IWorkerRecoverySelection>(events);
        var outbox = first.GetRequiredService<IWorkflowOutboxStore>();
        var other = second.GetRequiredService<IWorkflowOutboxStore>();
        var batch = ProviderNativeFaultCertification.WorkflowBatch();
        var instance = batch.StreamId.InstanceId.Value;
        var definition = batch.Checkpoint!.DefinitionId!.Value;
        var activation = new WorkerActivation(WorkerCapabilities.DefinitionKey(definition, 1),
            WorkerCapabilities.ExecutionKey(definition, 1, "plan", "manifest"), ["reader/nominal-a", "reader/other"]);
        var continuation = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [0xff]) { WorkerInstanceId = instance };
        var publication = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, [0xfe]) { WorkerWriterKey = "writer/2" };
        var worker = new WorkerCapabilities(catalog.Incarnation, Set(activation.Definition), Set(activation.Execution),
            Set(activation.Readers), Set("writer/2")) { Partition = "invoices" };
        var old = worker with { Readers = Set("reader/nominal-b", "reader/other"), Writers = Set("writer/1") };
        Assert.True((await events.AppendAsync(batch with
        {
            Activation = activation,
            OutboxRecords = [continuation, publication]
        }, token)).IsSuccess);
        await authority.UpdateAuthorityAsync(instance, (row, now) =>
        {
            row.Partition = "invoices";
            row.RecoverAt = now.AddMinutes(-1);
            return true;
        }, token);

        OutboxClaimRequest Request(string kind, WorkerCapabilities? capabilities, bool shortClaim = false) =>
            new(1, default, shortClaim ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromMinutes(1))
            {
                Capabilities = capabilities, KindSelector = OutboxKindSelector.Including(kind)
            };

        Assert.Empty(await outbox.ClaimAsync(5, token));
        Assert.Empty(await outbox.ClaimAsync(Request(OutboxKinds.WorkflowEvent, old), token));
        foreach (var missing in new[] { old, worker with { Partition = "other" }, worker with { Executions = Set() } })
        {
            Assert.Empty(await outbox.ClaimAsync(Request(OutboxKinds.Continue, missing), token));
            Assert.Empty(await recovery.DiscoverEligibleAsync(missing, 1, token));
        }
        Assert.Equal(instance, Assert.Single(await recovery.DiscoverEligibleAsync(worker, 1, token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => outbox.ClaimAsync(
            Request(OutboxKinds.Continue, worker with { Incarnation = Guid.NewGuid() }), token));

        // A lost claim must be recoverable by an eligible host. An old receipt cannot release its replacement.
        foreach (var item in new[] { continuation, publication })
        {
            var claimed = Assert.Single(await outbox.ClaimAsync(Request(item.Kind, worker, true), token));
            Assert.Equal(item.OutboxRecordId, claimed.OutboxRecordId);
            Assert.Equal(1, claimed.DispatchAttempt);
            Assert.Equal(item.WorkerInstanceId, claimed.WorkerInstanceId);
            Assert.Equal(item.WorkerWriterKey, claimed.WorkerWriterKey);
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            Assert.Empty(await other.ClaimAsync(Request(item.Kind, old), token));
            var reclaimed = Assert.Single(await other.ClaimAsync(Request(item.Kind, worker), token));
            Assert.Equal(item.OutboxRecordId, reclaimed.OutboxRecordId);
            Assert.Equal(2, reclaimed.DispatchAttempt);
            Assert.False(await outbox.ReleaseAsync(claimed.OutboxRecordId, claimed.DispatchAttempt, token));
            Assert.True(await other.MarkAsync(reclaimed.OutboxRecordId, reclaimed.DispatchAttempt, OutboxRecordState.Dispatched, token));
        }

        // Control and cleanup must remain discoverable even without the nominal reader.
        foreach (var mode in new[] { "cancel", "cleanup", "deadline" })
        {
            await authority.UpdateAuthorityAsync(instance, (row, now) =>
            {
                row.Control = mode == "cancel" ? InstanceControl.Cancellation : InstanceControl.None;
                row.CleanupPending = mode == "cleanup";
                row.WorkflowDeadline = mode == "deadline" ? now.AddMinutes(-1) : null;
                return true;
            }, token);
            Assert.Equal(instance, Assert.Single(await recovery.DiscoverEligibleAsync(old, 1, token)));
        }
    }

    public static async Task VerifySkewAsync(IServiceProvider first, IServiceProvider second, Guid definition,
        int prefix, Func<Task> seed, Func<Task> assertUnclaimed, Action<string> log, CancellationToken token)
    {
        var firstStore = first.GetRequiredService<IWorkflowEventStore>();
        var outbox = first.GetRequiredService<IWorkflowOutboxStore>();
        var other = second.GetRequiredService<IWorkflowOutboxStore>();
        var recovery = Assert.IsAssignableFrom<IWorkerRecoverySelection>(firstStore);
        var inbox = Assert.IsAssignableFrom<IWorkerInboxSelection>(firstStore);
        var backlog = Assert.IsAssignableFrom<IWorkerBacklog>(firstStore);
        var store = first.GetRequiredService<IWorkflowContractCatalog>().Incarnation;
        var v1 = new WorkerCapabilities(store, Set(WorkerCapabilities.DefinitionKey(definition, 1)),
            Set(WorkerCapabilities.ExecutionKey(definition, 1, "plan", "manifest")), Set("nominal/1"), Set("writer/1"));
        var v2 = new WorkerCapabilities(store, Set(WorkerCapabilities.DefinitionKey(definition, 2)),
            Set(WorkerCapabilities.ExecutionKey(definition, 2, "plan", "manifest")), Set("nominal/2"), Set("writer/2"));
        await seed();

        Assert.Single(await backlog.ReadBacklogAsync(v1, 1, token));
        var groups = await backlog.ReadBacklogAsync(v1, 10, token);
        Assert.Equal(6, groups.Count);
        foreach (var lane in new[] { "start", "continue", "publish" })
        {
            var deferred = Assert.Single(groups, x => x.Lane == lane && !x.Eligible);
            var eligible = Assert.Single(groups, x => x.Lane == lane && x.Eligible);
            Assert.Equal(prefix, deferred.Pending);
            Assert.Equal(2, eligible.Pending);
            Assert.NotNull(deferred.Oldest);
            Assert.NotNull(eligible.Oldest);
        }

        // Both the retry lane and the ordinary page must look past unsupported starts.
        var timer = Stopwatch.StartNew();
        var forward = Assert.Single(await inbox.ListEligibleAsync(v1, 0, 1, null, token));
        var retry = Assert.Single(await inbox.ListEligibleAsync(v1, 0, 1, DateTimeOffset.UtcNow, token));
        var recovered = Assert.Single(await recovery.DiscoverEligibleAsync(v1, 1, token));
        Assert.Equal(prefix + 1, forward.AcceptanceSequence);
        Assert.Equal(forward.EventId, retry.EventId);
        Assert.EndsWith((prefix + 1).ToString(), recovered.ToString(), StringComparison.Ordinal);
        log($"WORKER_SELECT prefix={prefix} forward+retry+recovery-ms={timer.Elapsed.TotalMilliseconds:F2}");
        Assert.Equal(prefix + 2, Assert.Single(await inbox.ListEligibleAsync(v1, forward.AcceptanceSequence, 1, null, token))
            .AcceptanceSequence);
        Assert.NotEqual(recovered, Assert.Single(await recovery.DiscoverEligibleAsync(v1, 1, token, recovered)));

        var wide = v1 with
        {
            Definitions = Wide(v1.Definitions), Executions = Wide(v1.Executions),
            Readers = Wide(v1.Readers), Writers = Wide(v1.Writers)
        };
        var mismatched = wide with { Readers = Set("renamed") };
        Assert.Empty(await recovery.DiscoverEligibleAsync(mismatched, 1, token));
        Assert.Empty(await outbox.ClaimAsync(Request(mismatched, OutboxKinds.Continue), token));
        foreach (var kind in new[] { OutboxKinds.Continue, OutboxKinds.WorkflowEvent })
        {
            timer.Restart();
            var jobs = await Task.WhenAll(outbox.ClaimAsync(Request(v1, kind), token),
                other.ClaimAsync(Request(wide, kind), token));
            log($"WORKER_RACE kind={kind} prefix={prefix} cap-sizes=1,257 ms={timer.Elapsed.TotalMilliseconds:F2}");
            var rows = jobs.Select(job => Assert.Single(job)).ToArray();
            Assert.NotEqual(rows[0].OutboxRecordId, rows[1].OutboxRecordId);
            Assert.All(rows, row => Assert.Equal(1, row.DispatchAttempt));
            Assert.Empty(await other.ClaimAsync(Request(v1, kind), token));
        }
        await assertUnclaimed();

        // The first unsupported item remains immediately available to a compatible worker.
        Assert.Equal(1, Assert.Single(await inbox.ListEligibleAsync(v2, 0, 1, null, token)).AcceptanceSequence);
        Assert.Single(await recovery.DiscoverEligibleAsync(v2, 1, token));
        foreach (var kind in new[] { OutboxKinds.Continue, OutboxKinds.WorkflowEvent })
            Assert.Equal(1, Assert.Single(await other.ClaimAsync(Request(v2, kind), token)).DispatchAttempt);

        var stale = v1 with { Incarnation = Guid.NewGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.ListEligibleAsync(stale, 0, 1, null, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.DiscoverEligibleAsync(stale, 1, token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => backlog.ReadBacklogAsync(stale, 1, token));

        static HashSet<string> Wide(IEnumerable<string> keys) =>
            new(keys.Concat(Enumerable.Range(0, 256).Select(n => "additional/" + n)), StringComparer.Ordinal);
        static OutboxClaimRequest Request(WorkerCapabilities worker, string kind) =>
            new(1, default, TimeSpan.FromMinutes(1))
            {
                Capabilities = worker, KindSelector = OutboxKindSelector.Including(kind)
            };
    }

    public static async Task VerifyAggregateBacklogAsync(IServiceProvider services, int prefix, CancellationToken token)
    {
        var store = services.GetRequiredService<IWorkflowContractCatalog>().Incarnation;
        var allDeferred = new WorkerCapabilities(store, Set(), Set(), Set(), Set());
        var backlog = Assert.IsAssignableFrom<IWorkerBacklog>(services.GetRequiredService<IWorkflowEventStore>());
        var totals = await backlog.ReadBacklogAsync(allDeferred, 0, token);
        Assert.Equal(3, totals.Count);
        Assert.All(totals, group =>
        {
            Assert.Empty(group.Key);
            Assert.False(group.Eligible);
            Assert.Equal(group.Lane == "start" ? prefix + 2 : prefix - 1, group.Pending);
        });
    }

    public static async Task VerifyRepairAsync(IServiceProvider services, CancellationToken token, bool blockedPrefix = false)
    {
        var store = services.GetRequiredService<IWorkflowContractCatalog>().Incarnation;
        var events = services.GetRequiredService<IWorkflowEventStore>();
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var fixture = ProviderNativeFaultCertification.WorkflowBatch();
        var started = Assert.IsType<WorkflowStartedEvent>(fixture.Events[0]) with
        {
            DefinitionFingerprint = "plan", ContractDigest = "digest"
        };
        var binding = WorkerActivation.From(started)!;
        var item = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [0])
            { WorkerInstanceId = fixture.StreamId.InstanceId.Value };
        if (blockedPrefix)
        {
            var earlier = InstanceId.Parse("00000000-0000-0000-0000-000000000001");
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(earlier), ExpectedVersion = StreamVersion.Empty,
                OutboxRecords = [new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [0]) { WorkerInstanceId = earlier.Value }]
            }, token)).IsSuccess);
        }
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = fixture.StreamId, ExpectedVersion = StreamVersion.Empty, Events = [started], OutboxRecords = [item]
        }, token)).IsSuccess);
        var id = fixture.StreamId.InstanceId.Value;
        var worker = new WorkerCapabilities(store, Set(binding.Definition), Set(binding.Execution), Set(), Set());
        var query = new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
        Assert.Empty(await outbox.ClaimAsync(query with { Capabilities = worker with { Executions = Set() } }, token));
        if (blockedPrefix)
            Assert.Empty(await outbox.ClaimAsync(query with { Capabilities = worker with { Executions = Set() } }, token));
        Assert.Equal(binding.Execution, await authority.UpdateAuthorityAsync(id, (row, _) => row.Activation?.Execution, token));
        Assert.Equal(1, Assert.Single(await outbox.ClaimAsync(query with { Capabilities = worker }, token)).DispatchAttempt);
    }

    private static HashSet<string> Set(params string[] keys) => new(keys, StringComparer.Ordinal);
}
