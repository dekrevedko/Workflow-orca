using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;
using System.Data.Common;
using OrcaCore.Abstractions.Primitives;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-648")]
public sealed class InMemoryInstanceOwnerTests
{
    [Fact]
    [Trait("AC", "AC-702")]
    public async Task AtomicOrdinaryDispatch()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyOrdinaryAsync(provider.EventStore, provider.EventStore, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnboundInlineDriveCannotConsumeRecoveryBehindAnOlderClaim()
    {
        using var provider = InMemoryProviderPorts.Create();
        var token = TestContext.Current.CancellationToken;
        var clock = ((IFencedTimerScheduler)provider.EventStore).InstanceAuthorityClock;
        var now = DateTimeOffset.UtcNow;
        clock.TestUtcNow = () => now;
        DurableWorkflowRuntime Runtime() => new(new DurableCommandProcessor(provider.EventStore),
            new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: provider.ProjectionStore);
        var registered = Runtime();
        var contract = WorkflowEventContract.Create(EventName.Create("handoff"), new EventContractVersion(1));
        var key = CorrelationId.Create("one");
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).CompleteWithin(TimeSpan.FromMinutes(3))
            .Wait(contract, _ => key).End().Build();
        registered.RegisterDefinition(definition);
        var id = (await registered.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
            definition.DefinitionId, definition.DefinitionVersion, "input", token)).InstanceId;
        var request = new OutboxClaimRequest(100, now, TimeSpan.FromMinutes(5))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
        var held = await provider.OutboxStore.ClaimAsync(request, token);
        Assert.NotEmpty(held);
        var message = DurableInboundEventNormalizer.Normalize(WorkflowInboundEvent.Create(contract,
            EventId.Create(Guid.NewGuid().ToString()), key, null, now, new WorkflowEventRoute.Direct(id)));
        await provider.InboxStore.AcceptAsync(new InboxAcceptance(message.Envelope, message.Fingerprint, now), token);
        var snapshot = await provider.InboxStore.GetMatchSnapshotAsync(new InboxMatchRequest(id,
            definition.DefinitionId, EventName.Create("handoff"), new EventContractVersion(1), key), token);
        var match = await Runtime().RaiseFacadeEventAsync(id, message.Envelope, token, true,
            message.Fingerprint, snapshot);
        Assert.Equal(DurableCommandOutcome.Committed, match.Outcome);
        now = now.AddSeconds(5);
        var authority = (IInstanceAuthorityStore)provider.EventStore;
        Assert.Contains(id.Value, await authority.DiscoverExpiredAsync(100, token));
        await registered.DriveAsync(id, DurableDriveMode.RequiredShared, token);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await provider.ProjectionStore.GetAsync(id, token)).Value.Status);
        foreach (var record in held)
            Assert.True(await provider.OutboxStore.MarkAsync(record.OutboxRecordId, record.DispatchAttempt,
                OutboxRecordState.Dispatched, token));
    }

    [Fact]
    public void RestoredIncarnationRejectsOldSupervisorEvenWithSameActivityHistory()
    {
        var now = DateTimeOffset.UnixEpoch;
        var row = new InstanceAuthority { Store = Guid.NewGuid(), Instance = Guid.NewGuid() };
        var grant = Assert.IsType<ExecutionGrant>(row.Take(Guid.NewGuid(), "ledger", now, InstanceControl.None));
        var dispatch = new PhysicalDispatch(Guid.NewGuid(), grant, 0, "charge", 1, true);
        Assert.True(row.Admit(dispatch, now));
        var restored = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(row, InstanceAuthorityJson.Default.InstanceAuthority),
            InstanceAuthorityJson.Default.InstanceAuthority)!;
        restored.Store = Guid.NewGuid();
        Assert.False(restored.Owns(grant, now));
        Assert.False(restored.ObserveActivity(dispatch, now));
        Assert.False(restored.RecordReturn(dispatch, now));
        restored.Current = null;
        var replacement = Assert.IsType<ExecutionGrant>(restored.Take(grant.Boot, "ledger", now, InstanceControl.None));
        Assert.False(restored.Admit(dispatch with { Id = Guid.NewGuid(), Grant = replacement }, now));
    }

    [Fact]
    [Trait("AC", "AC-650")]
    [Trait("AC", "AC-506")]
    public async Task SharedDevelopmentStoreRejectsOldOwner()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyStoreAsync(provider.EventStore, TestContext.Current.CancellationToken,
            governance: provider.ResourceGovernanceStore);
    }

}

public static class InstanceOwnerTests
{
    private sealed class OrdinarySave : IStep<string>
    {
        internal int Calls;

        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class LostReplyStore : global::OrcaCore.Hosting.Tests.DagEventStoreProbe,
        IOrdinaryAdmissionStore, IWorkflowStartIdempotencyStore
    {
        private IInstanceAuthorityStore Authority => (IInstanceAuthorityStore)Inner;
        internal ProviderCommitBatch? Lost;
        internal int Resolutions;

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var result = await Inner.AppendAsync(batch, token);
            if (batch.Ordinary is not null && result.IsSuccess && Interlocked.CompareExchange(ref Lost, batch, null) is null)
                throw new IOException("Lost ordinary append acknowledgement.");
            return result;
        }

        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) =>
            ((IWorkflowStartIdempotencyStore)Inner).GetStartedAsync(key, token);

        public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => Authority.UtcNowAsync(token);
        public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
            Authority.DiscoverExpiredAsync(limit, token, after);
        public ValueTask<T> UpdateAuthorityAsync<T>(Guid id, Func<InstanceAuthority, DateTimeOffset, T> apply, CancellationToken token) =>
            Authority.UpdateAuthorityAsync(id, (row, time) =>
            {
                var result = apply(row, time);
                if (Lost is not null && result is true && row.ResolveOrdinary(Lost)) Interlocked.Increment(ref Resolutions);
                return result;
            }, token);
    }

    private static async Task VerifyLostReplyAsync(IWorkflowEventStore store, IWorkflowEventStore peer, CancellationToken token)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("lost-reply-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            DistributedResources = ExecutionResourceCatalog.Create(c =>
                c.For(db).Distributed().MaxConcurrent(1).MaxStarts(2, TimeSpan.FromMinutes(1)))
        };
        var probe = new LostReplyStore { Inner = store };
        DurableWorkflowRuntime Runtime(IWorkflowEventStore events) =>
            new(new DurableCommandProcessor(events) { Definitions = registry }, registry, TimeProvider.System,
                projectionStore: (IWorkflowProjectionStore)store);
        var runtime = Runtime(probe);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(db).WithStepTimeout(TimeSpan.FromMinutes(3)).End().Build();
        runtime.RegisterDefinition(definition);
        var started = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
            definition.DefinitionId, definition.DefinitionVersion, "order", token);
        Assert.NotNull(probe.Lost);
        Assert.True(probe.Resolutions > 0);
        Assert.Equal(0, step.Calls);
        var first = probe.Lost.Ordinary!.Dispatch;
        var clock = ((IFencedTimerScheduler)peer).InstanceAuthorityClock;
        var prior = clock.TestUtcNow;
        try
        {
            var advanced = (await ((IInstanceAuthorityStore)peer).UtcNowAsync(token)).AddSeconds(31);
            clock.TestUtcNow = () => advanced;
            await Runtime(peer).DriveAsync(started.InstanceId, DurableDriveMode.RequiredShared, token);
            Assert.Equal(1, step.Calls);
            var attempts = await ((IInstanceAuthorityStore)peer).UpdateAuthorityAsync(started.InstanceId.Value,
                (row, _) => row.Activity.Values.ToArray(), token);
            Assert.Equal(2, attempts.Length);
            var second = Assert.Single(attempts, a => a.EntryConfirmed).Dispatch;
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal((first.Operation, first.Attempt, first.Deadline), (second.Operation, second.Attempt, second.Deadline));
        }
        finally { clock.TestUtcNow = prior; }
    }

    private static async Task VerifyOrdinaryDriverAsync(IWorkflowEventStore store, IWorkflowEventStore peer, CancellationToken token)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var resource = ExecutionResourceName.Create("orders-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            DistributedResources = ExecutionResourceCatalog.Create(c =>
                c.For(resource).Distributed().MaxConcurrent(1).MaxStarts(1, TimeSpan.FromMinutes(1)))
        };
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store) { Definitions = registry },
            registry, TimeProvider.System);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(resource)
            .WithStepTimeout(TimeSpan.FromMinutes(2)).End().Build();
        runtime.RegisterDefinition(definition);
        var started = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
            definition.DefinitionId, definition.DefinitionVersion, "order", token);
        await runtime.DriveAsync(started.InstanceId, DurableDriveMode.RequiredShared, token);
        Assert.Equal(1, step.Calls);
        var evidence = await ((IInstanceAuthorityStore)peer).UpdateAuthorityAsync(started.InstanceId.Value,
            (row, _) => Assert.Single(row.Activity.Values), token);
        Assert.True(evidence.EntryConfirmed);
        Assert.NotNull(evidence.Returned);
        Assert.NotNull(evidence.Dispatch.Deadline);
        Assert.Equal("orders-db", evidence.Ordinary!.Admission.Policy.Name);
        Assert.True(evidence.Ordinary.Checkpoint.Version > evidence.Ordinary.ExpectedVersion);
        Assert.Equal(WorkflowInstanceStatus.Completed,
            (await ((IWorkflowProjectionStore)peer).GetAsync(started.InstanceId, token)).Value.Status);
    }

    public static async Task VerifyOrdinaryAsync(IWorkflowEventStore left, IWorkflowEventStore right, CancellationToken token,
        DbConnection? database = null, string prefix = "")
    {
        var now = DateTimeOffset.UnixEpoch.AddYears(55);
        var clocks = new[] { left, right }.Distinct().Select(x => ((IFencedTimerScheduler)x).InstanceAuthorityClock).ToArray();
        var saved = clocks.Select(c => c.TestUtcNow).ToArray();
        foreach (var clock in clocks) clock.TestUtcNow = () => now;
        var resource = Guid.NewGuid().ToString("N");
        var policy = new OrdinaryPolicy(resource, 1, 2, TimeSpan.FromMinutes(1), false, null, null, "v1");
        var authority = (IInstanceAuthorityStore)left;
        async Task<ProviderCommitBatch> Prepare(OrdinaryPolicy profile)
        {
            var id = InstanceId.Parse(Guid.NewGuid().ToString());
            var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id.Value,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.None), token));
            var dispatch = new PhysicalDispatch(Guid.NewGuid(), grant, 0, "write", 1, false, now.AddMinutes(3));
            return new ProviderCommitBatch
            {
                StreamId = new(id), ExpectedVersion = StreamVersion.Empty, Owner = grant,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = id,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = now,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }],
                OwnerCurrentAttempts = new Dictionary<string, AttemptPosition> { ["write"] = new(0, 1, dispatch.Deadline) },
                Ordinary = new OrdinaryAdmission(profile, "ledger", "branch/1", "save", dispatch),
                Checkpoint = new CheckpointWrite(id, new StreamVersion(1), "application/orcacore-certification", [1])
            };
        }

        try
        {
            if (database is not null)
            {
                await database.OpenAsync(token);
                await VerifyOrdinaryRollbackAsync(left, right, database, prefix, await Prepare(policy), token);
                var cold = await Prepare(policy with { Name = resource + "-cold" });
                var disjoint = await Prepare(policy with { Name = resource + "-other" });
                await VerifyColdBudgetIsolationAsync(left, right, database, prefix, cold, disjoint, token);
            }

            var a = await Prepare(policy);
            var b = await Prepare(policy);
            var results = await Task.WhenAll(left.AppendAsync(a, token), right.AppendAsync(b, token));
            Assert.Single(results, r => r.IsSuccess);
            var winner = results[0].IsSuccess ? a : b;
            var loser = ReferenceEquals(winner, a) ? b : a;
            var first = winner.Ordinary!.Dispatch;
            var witness = await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, _) =>
            {
                var current = row.Activity[first.Id];
                row.Activity.Remove(first.Id);
                return current;
            }, token);
            await Assert.ThrowsAsync<InvalidDataException>(() => right.AppendAsync(loser, token));
            await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, _) => row.Activity[first.Id] = witness, token);
            Assert.True(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) => row.ConfirmOrdinary(first, time), token));
            Assert.False(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) => row.ConfirmOrdinary(first, time), token));
            Assert.False(await authority.UpdateAuthorityAsync(loser.Owner!.Instance,
                (row, _) => row.Attempts is not null || row.Activity.Count != 0, token));
            Assert.False((await right.AppendAsync(winner, token)).IsSuccess);
            for (var n = 0; n < 2; n++)
                Assert.True(await ((IInstanceAuthorityStore)right).UpdateAuthorityAsync(first.Grant.Instance,
                    (row, _) => row.ResolveOrdinary(winner), token));
            Assert.False(await authority.UpdateAuthorityAsync(first.Grant.Instance,
                (row, _) => row.ResolveOrdinary(winner with { Checkpoint = winner.Checkpoint! with { Payload = [2] } }), token));
            Assert.False((await right.AppendAsync(await Prepare(policy with { Revision = "wrong" }), token)).IsSuccess);
            now = now.AddSeconds(20);
            Assert.True(await authority.UpdateAuthorityAsync(first.Grant.Instance,
                (row, time) => row.ObserveActivity(first, time), token));
            now = now.AddSeconds(12);
            Assert.False((await right.AppendAsync(await Prepare(policy), token)).IsSuccess);
            // A requested stop does not freeze. The irreversible fence does, even as activity continues.
            Assert.True(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) =>
            {
                row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.Cancellation);
                if (!row.ObserveActivity(first, time)) return false;
                row.FreezeOrdinary(first.Id);
                return true;
            }, token));
            now = now.AddSeconds(20);
            Assert.True(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) =>
            {
                row.FreezeOrdinary(first.Id);
                return row.ObserveActivity(first, time);
            }, token));
            Assert.False((await left.AppendAsync(await Prepare(policy), token)).IsSuccess);
            now = now.AddSeconds(10);
            var replacement = await Prepare(policy);
            Assert.True((await right.AppendAsync(replacement, token)).IsSuccess);
            Assert.False(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) => row.ObserveActivity(first, time), token));
            Assert.True(await authority.UpdateAuthorityAsync(first.Grant.Instance, (row, time) => row.RecordReturn(first, time), token));
            Assert.False((await left.AppendAsync(await Prepare(policy), token)).IsSuccess);
            async Task Return(ProviderCommitBatch batch) =>
                Assert.True(await authority.UpdateAuthorityAsync(batch.Owner!.Instance,
                    (row, time) => row.RecordReturn(batch.Ordinary!.Dispatch, time), token));
            await Return(replacement);
            var last = await Prepare(policy);
            Assert.True((await left.AppendAsync(last, token)).IsSuccess);
            await Return(last);
            Assert.False((await right.AppendAsync(await Prepare(policy), token)).IsSuccess);
            now = now.AddMinutes(1);
            Assert.True((await right.AppendAsync(await Prepare(policy), token)).IsSuccess);

            var lanes = policy with { Name = resource + "-lanes", PerLane = true, Ceiling = 2, Starts = 1 };
            var slow = lanes with { Class = "slow", ClassLimit = 1 };
            var firstLane = await Prepare(slow);
            Assert.True((await left.AppendAsync(firstLane, token)).IsSuccess);
            Assert.False((await right.AppendAsync(await Prepare(slow), token)).IsSuccess);
            var secondLane = await Prepare(lanes);
            Assert.True((await right.AppendAsync(secondLane, token)).IsSuccess);
            await Return(firstLane);
            await Return(secondLane);
            Assert.False((await left.AppendAsync(await Prepare(lanes), token)).IsSuccess);
            now = now.AddMinutes(1);
            Assert.True((await right.AppendAsync(await Prepare(slow), token)).IsSuccess);

            // With no observation from three successive workers, each replacement
            // waits a full activity horizon. Late supervisors cannot revive their grant.
            var failures = policy with { Name = resource + "-failures", Starts = null, Window = default };
            var prior = await Prepare(failures);
            Assert.True((await left.AppendAsync(prior, token)).IsSuccess);
            for (var n = 0; n < 3; n++)
            {
                now = now.AddSeconds(29);
                Assert.False((await right.AppendAsync(await Prepare(failures), token)).IsSuccess);
                now = now.AddSeconds(1);
                var fresh = await Prepare(failures);
                Assert.True((await right.AppendAsync(fresh, token)).IsSuccess);
                Assert.False(await authority.UpdateAuthorityAsync(prior.Owner!.Instance,
                    (row, time) => row.ObserveActivity(prior.Ordinary!.Dispatch, time), token));
                await Return(prior);
                prior = fresh;
            }
            Assert.False((await left.AppendAsync(await Prepare(failures), token)).IsSuccess);
            await Return(prior);
        }
        finally
        {
            for (var n = 0; n < clocks.Length; n++) clocks[n].TestUtcNow = saved[n];
        }
        await VerifyLostReplyAsync(left, right, token);
        await VerifyOrdinaryDriverAsync(left, right, token);
    }

    private static async Task VerifyColdBudgetIsolationAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection connection, string prefix, ProviderCommitBatch cold, ProviderCommitBatch other, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        var key = cold.Ordinary!.Key;
        if (prefix.Length == 0)
        {
            await using var claim = connection.CreateCommand();
            claim.Transaction = transaction;
            claim.CommandText = "insert into orcacore_ordinary_budgets(resource_key,payload) values (@key,'pending')";
            var parameter = claim.CreateParameter();
            parameter.ParameterName = "key";
            parameter.Value = key;
            claim.Parameters.Add(parameter);
            await claim.ExecuteNonQueryAsync(token);
        }
        else
        {
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
                "ordinary", Convert.ToHexString(key), token);
        }

        var pending = store.AppendAsync(cold, token);
        Assert.True((await peer.AppendAsync(other, token)).IsSuccess);
        Assert.False(pending.IsCompleted);
        await transaction.RollbackAsync(token);
        Assert.True((await pending).IsSuccess);
    }

    // Both stores have staged a workflow decision when the authority write fails.
    // An actual constraint violation exercises rollback on the provider connection.
    private static async Task VerifyOrdinaryRollbackAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection database, string prefix, ProviderCommitBatch batch, CancellationToken token)
    {
        var instance = batch.Owner!.Instance;
        var table = prefix + "orcacore_instance_authority";
        await using var ddl = database.CreateCommand();
        ddl.CommandText = $"alter table {table} add constraint fail_dispatch check (instance_id <> '{instance:D}' or payload not like '%{batch.Ordinary!.Dispatch.Id:D}%')";
        await ddl.ExecuteNonQueryAsync(token);
        try
        {
            await Assert.ThrowsAnyAsync<DbException>(() => store.AppendAsync(batch, token));
        }
        finally
        {
            ddl.CommandText = $"alter table {table} drop constraint fail_dispatch";
            await ddl.ExecuteNonQueryAsync(token);
        }

        Assert.False(await ((IInstanceAuthorityStore)peer).UpdateAuthorityAsync(instance,
            (row, _) => row.Activity.Count > 0 || row.Attempts is not null, token));
        Assert.Empty(await peer.LoadTailAsync(batch.StreamId, StreamVersion.Empty, token));
        Assert.False((await peer.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).HasValue);
        ddl.CommandText = $"select count(*) from {prefix}orcacore_ordinary_budgets";
        Assert.Equal(0L, Convert.ToInt64(await ddl.ExecuteScalarAsync(token)));
    }

    // These fixtures alter an inner invariant while retaining the outer
    // checkpoint binding. Use AppendFixtureAsync for missing or stale bindings.
    public static ProviderCommitBatch BindProtectedFixture(ProviderCommitBatch batch, CheckpointWrite checkpoint) =>
        batch with { Checkpoint = checkpoint, OwnerProtectedHead = ProtectedPosition.From(checkpoint) };

    public static Task<Abstractions.Primitives.Result<AppendEventsResult>> AppendProtectedFixtureAsync(
        IWorkflowEventStore store, ProviderCommitBatch batch, CancellationToken token)
    {
        Assert.Null(batch.OwnerProtectedHead);
        return AppendFixtureAsync(store, BindProtectedFixture(batch, Assert.IsType<CheckpointWrite>(batch.Checkpoint)), token);
    }

    // For deliberate corruption and historical reconstruction only. Production
    // writers cannot use an unstamped append to simulate an old or damaged history.
    public static async Task<Abstractions.Primitives.Result<AppendEventsResult>> AppendFixtureAsync(
        IWorkflowEventStore store, ProviderCommitBatch batch, CancellationToken token)
    {
        if (GovernanceFence.Owner.Value is { } grantInScope && grantInScope.Instance == batch.StreamId.InstanceId.Value)
            return await store.AppendAsync(batch with { Owner = grantInScope }, token);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var id = batch.StreamId.InstanceId.Value;
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id,
            (row, now) => row.Take(Guid.NewGuid(), Assert.IsType<string>(row.Partition), now, InstanceControl.None), token));
        try { return await store.AppendAsync(batch with { Owner = grant }, token); }
        finally
        {
            Assert.True(await authority.UpdateAuthorityAsync(id,
                (row, now) => row.Release(grant, now, false), token));
        }
    }

    public static async Task<T> UnderGrantAsync<T>(IWorkflowEventStore store, InstanceId instance,
        Func<Task<T>> operation, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(instance.Value,
            (row, now) => row.Take(Guid.NewGuid(), Assert.IsType<string>(row.Partition), now, InstanceControl.None), token));
        var prior = GovernanceFence.Owner.Value;
        GovernanceFence.Owner.Value = grant;
        try { return await operation(); }
        finally
        {
            GovernanceFence.Owner.Value = prior;
            await authority.UpdateAuthorityAsync(instance.Value, (row, now) => row.Release(grant, now, false), token);
        }
    }

    internal static async Task ExpireOwnerAsync(IWorkflowEventStore store, InstanceId instance, CancellationToken token)
    {
        // Advance only the provider's execution clock, preserving the original
        // application clock schedule. The committed floor makes rollback safe.
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var original = clock.TestUtcNow;
        var expiry = await authority.UpdateAuthorityAsync(instance.Value, (row, _) => row.Until, token);
        try
        {
            clock.TestUtcNow = () => expiry;
            Assert.False(await authority.UpdateAuthorityAsync(instance.Value,
                (row, time) => row.Owns(Assert.IsType<ExecutionGrant>(row.Current), time), token));
        }
        finally { clock.TestUtcNow = original; }
    }

    public static void AdvanceClaimClock(IWorkflowEventStore store, TimeSpan delta)
    {
        var time = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var target = (time.TestUtcNow?.Invoke() ?? DateTimeOffset.UtcNow) + delta + TimeSpan.FromSeconds(1);
        time.TestUtcNow = () => target;
    }

    // The governance data is opaque here. Test the cold writer at fixed
    // checkpoint versions with no ambient workflow execution grant.
    private static async Task VerifyColdTransferAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        IDurableResourceGovernanceStore governance, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(peer);
        var guarded = Assert.IsAssignableFrom<ICheckpointGuardedResourceGovernanceStore>(governance);
        var contract = WorkflowEventContract.Create(EventName.Create("reserved"), new EventContractVersion(1));
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Wait(contract, state => CorrelationId.Create(state.Value)).End().Build();
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store),
            new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: (IWorkflowProjectionStore)store);
        runtime.RegisterDefinition(definition);
        var positions = new Dictionary<InstanceId, long>();
        foreach (var key in new[] { "first", "second" })
        {
            var started = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                definition.DefinitionId, definition.DefinitionVersion, key, token);
            positions.Add(started.InstanceId, (await store.LoadCheckpointAsync(started.InstanceId, token)).Value.StreamVersion.Value);
        }
        var candidate = positions.Keys.Last();
        var partition = ResourceGovernancePartitionId.Create("default");
        var bytes = "{}"u8.ToArray();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        ValueTask<ResourceGovernanceAppendResult> Transfer(long version) => guarded.AppendIfCurrentAsync(
            partition, version, [ResourceGovernanceRecord.FromPersisted(version + 1,
                ResourceGovernanceRecord.V1Format, bytes, hash)], positions, token);
        Assert.Null(GovernanceFence.Owner.Value);
        Assert.IsType<ResourceGovernanceAppendResult.Committed>(await Transfer(0));
        var stop = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(candidate.Value,
            (row, time) => row.Take(Guid.NewGuid(), "default", time, InstanceControl.Cancellation), token));
        Assert.Equal(1, stop.ControlRevision);
        Assert.IsType<ResourceGovernanceAppendResult.Conflict>(await Transfer(1));
        Assert.Equal(1, (await governance.LoadLatestAsync(partition, token)).Version);
        // Negative control on this disposable fixture only. Remove both the
        // outstanding intent and its revision without advancing either stream.
        await authority.UpdateAuthorityAsync(candidate.Value, (row, _) =>
        {
            row.ControlRevision = 0;
            row.Control = InstanceControl.None;
            row.Current = stop with { Control = InstanceControl.None, ControlRevision = 0 };
            row.AcknowledgeBy = null;
            return true;
        }, token);
        Assert.IsType<ResourceGovernanceAppendResult.Committed>(await Transfer(1));
        // An equal provider deadline also fences the same reservation vector.
        await authority.UpdateAuthorityAsync(candidate.Value, (row, time) =>
        {
            row.WorkflowDeadline = row.Observe(time);
            return true;
        }, token);
        Assert.IsType<ResourceGovernanceAppendResult.Conflict>(await Transfer(2));
        Assert.Equal(2, (await governance.LoadLatestAsync(partition, token)).Version);
        foreach (var (instance, version) in positions)
            Assert.Equal(version, (await peer.LoadCheckpointAsync(instance, token)).Value.StreamVersion.Value);
    }

    public static async Task VerifyDeadlockRecoveryAsync(IWorkflowEventStore store,
        Func<Guid, Func<Action, Task>, Task> abortUpdate, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var original = clock.TestUtcNow;
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        clock.TestUtcNow = () => now;
        try
        {
            var old = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "holder", time, InstanceControl.None), token));
            now = now.AddSeconds(30);
            var boot = Guid.NewGuid();
            await abortUpdate(id, async collide => await authority.UpdateAuthorityAsync(id, (row, time) =>
            {
                var staged = Assert.IsType<ExecutionGrant>(row.Take(boot, "holder", time, InstanceControl.None));
                Assert.Equal(old.Epoch + 1, staged.Epoch);
                collide();
                return staged;
            }, token));
            var acquired = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id, (row, time) =>
            {
                Assert.Equal(old, row.Current);
                Assert.Equal(old.Epoch, row.Epoch);
                return row.Take(boot, "holder", time, InstanceControl.None);
            }, token));
            Assert.Equal(old.Epoch + 1, acquired.Epoch);
            Assert.False(await authority.UpdateAuthorityAsync(id, (row, time) => row.Release(old, time, false), token));
            Assert.True(await authority.UpdateAuthorityAsync(id, (row, time) => row.Release(acquired, time, false), token));
        }
        finally { clock.TestUtcNow = original; }
    }

    public static async Task VerifyBlockedRenewalAsync(IWorkflowEventStore holder,
        IWorkflowEventStore requester, CancellationToken token)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        guard.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = guard.Token;
        var first = Assert.IsAssignableFrom<IInstanceAuthorityStore>(holder);
        var second = Assert.IsAssignableFrom<IInstanceAuthorityStore>(requester);
        var clockA = Assert.IsAssignableFrom<IFencedTimerScheduler>(holder).InstanceAuthorityClock;
        var clockB = Assert.IsAssignableFrom<IFencedTimerScheduler>(requester).InstanceAuthorityClock;
        var originalA = clockA.TestUtcNow;
        var originalB = clockB.TestUtcNow;
        var now = DateTimeOffset.UtcNow;
        clockA.TestUtcNow = clockB.TestUtcNow = () => now;
        var id = Guid.NewGuid();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unlock = new ManualResetEventSlim();
        try
        {
            var grant = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "holder", time, InstanceControl.None), ct));
            // The callback is entered after acquiring the real database row lock.
            var exclusion = Task.Run(async () => await first.UpdateAuthorityAsync(id, (row, _) =>
            {
                locked.TrySetResult();
                unlock.Wait(ct);
                return row.Current;
            }, ct), ct);
            try
            {
                await locked.Task.WaitAsync(ct);
                var attempted = false;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(async () =>
                    await second.UpdateAuthorityAsync(id, (row, time) =>
                    {
                        attempted = true;
                        return row.Renew(grant, time);
                    }, ct));
                Assert.False(attempted);
                Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(15));
                Assert.False(ct.IsCancellationRequested);
            }
            finally { unlock.Set(); }
            Assert.Equal(grant, await exclusion.WaitAsync(ct));
            now = now.AddSeconds(30);
            var successor = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(id,
                (row, time) => row.Take(grant.Boot, "holder", time, InstanceControl.None), ct));
            Assert.Equal(grant.Epoch + 1, successor.Epoch);
            Assert.Null(await second.UpdateAuthorityAsync(id, (row, time) => row.Renew(grant, time), ct));
            Assert.False(await second.UpdateAuthorityAsync(id, (row, time) => row.Release(grant, time, false), ct));
        }
        finally
        {
            clockA.TestUtcNow = originalA;
            clockB.TestUtcNow = originalB;
        }
    }

    public static async Task VerifyStoreAsync(IWorkflowEventStore store, CancellationToken token,
        IWorkflowEventStore? peer = null, IDurableResourceGovernanceStore? governance = null)
    {
        peer ??= store;
        var first = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var second = Assert.IsAssignableFrom<IInstanceAuthorityStore>(peer);
        var clockA = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var clockB = Assert.IsAssignableFrom<IFencedTimerScheduler>(peer).InstanceAuthorityClock;
        var originalA = clockA.TestUtcNow;
        var originalB = clockB.TestUtcNow;
        var now = DateTimeOffset.UtcNow;
        clockA.TestUtcNow = clockB.TestUtcNow = () => now;
        var id = Guid.NewGuid();
        var instance = InstanceId.Parse(id.ToString());
        var boot = Guid.NewGuid();
        try
        {
            // A promotion can commit after the driver's final empty read but before release.
            // An unrelated command that briefly takes the key must not consume that wake.
            var waiter = Guid.NewGuid();
            var reader = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(waiter,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            await second.UpdateAuthorityAsync(waiter, (row, _) => { row.SignalReservation(); return true; }, token);
            Assert.True(await first.UpdateAuthorityAsync(waiter,
                (row, time) => row.Release(reader, time, false), token));
            var command = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(waiter,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            Assert.True(await second.UpdateAuthorityAsync(waiter,
                (row, time) => row.Release(command, time, false), token));
            now = now.AddSeconds(2);
            Assert.Contains(waiter, await first.DiscoverExpiredAsync(1024, token));
            var driver = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(waiter,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None, driving: true), token));
            Assert.True(await first.UpdateAuthorityAsync(waiter,
                (row, time) => row.Release(driver, time, false), token));
            Assert.DoesNotContain(waiter, await first.DiscoverExpiredAsync(1024, token));

            // The previous process can die while holding its five-minute delivery
            // claim. A later runnable boundary still needs a path to a reader before
            // the three-minute workflow deadline, without revoking that claim.
            var workflow = InstanceId.Parse(waiter.ToString());
            var position = new ProviderCommitBatch
            {
                StreamId = new(workflow), ExpectedVersion = StreamVersion.Empty,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = workflow,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = now,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }],
                OutboxRecords = [new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [7])]
            };
            var writer = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(waiter,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None, driving: true), token));
            Assert.True((await store.AppendAsync(position with { Owner = writer }, token)).IsSuccess);
            var claim = new OutboxClaimRequest(1, now, TimeSpan.FromMinutes(5))
                { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
            Assert.Single(await ((IWorkflowOutboxStore)peer).ClaimAsync(claim, token));
            Assert.True(await first.UpdateAuthorityAsync(waiter, (row, time) => row.Release(writer, time, false), token));
            now = now.AddSeconds(5);
            Assert.Contains(waiter, await second.DiscoverExpiredAsync(1024, token));
            Assert.Empty(await ((IWorkflowOutboxStore)store).ClaimAsync(claim with { ClaimedAt = now }, token));

            var old = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(id,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            Assert.Null(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.None), token));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await second.UpdateAuthorityAsync(id, (row, time) =>
                    row.Take(boot, "other", time, InstanceControl.None), token));
            var dispatch = new PhysicalDispatch(Guid.NewGuid(), old, 0, "submit", 1, true);
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.Admit(dispatch, time), token));
            var batch = new ProviderCommitBatch
            {
                StreamId = new(instance), ExpectedVersion = StreamVersion.Empty, Owner = old,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = instance,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = now,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }]
            };
            now += TimeSpan.FromSeconds(30);
            Assert.Contains(id, await second.DiscoverExpiredAsync(1024, token));
            Assert.Null(await first.UpdateAuthorityAsync(id, (row, time) => row.Renew(old, time), token));
            now -= TimeSpan.FromSeconds(1);
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Owns(old, time), token));
            // Same boot, same stream, same control revision. Only the epoch distinguishes the packet.
            var current = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            Assert.Equal(old with { Epoch = old.Epoch + 1 }, current);
            if (governance is not null)
            {
                var partition = ResourceGovernancePartitionId.Create("ledger");
                var bytes = "{}"u8.ToArray();
                var record = ResourceGovernanceRecord.FromPersisted(1, ResourceGovernanceRecord.V1Format, bytes,
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
                var previous = GovernanceFence.Owner.Value;
                try
                {
                    GovernanceFence.Owner.Value = old;
                    Assert.IsType<ResourceGovernanceAppendResult.Conflict>(
                        await governance.AppendAsync(partition, 0, [record], token));
                    Assert.Equal(0, (await governance.LoadLatestAsync(partition, token)).Version);
                    GovernanceFence.Owner.Value = current;
                    Assert.IsType<ResourceGovernanceAppendResult.Committed>(
                        await governance.AppendAsync(partition, 0, [record], token));
                    Assert.Equal(1, (await governance.LoadLatestAsync(partition, token)).Version);
                }
                finally { GovernanceFence.Owner.Value = previous; }
            }
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Release(old, time, false), token));
            Assert.False((await store.AppendAsync(batch, token)).IsSuccess);
            Assert.False((await store.AppendAsync(batch with { Owner = null }, token)).IsSuccess);
            // A result can sit behind a lock for longer than its attempt budget.
            // Stream, epoch and control revision remain unchanged throughout.
            var timed = new PhysicalDispatch(Guid.NewGuid(), current, 0, "short", 1, false, now.AddSeconds(5));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(timed, time), token));
            var pending = batch with { Owner = current, OwnerDecision = new DispatchDecision(timed, false) };
            Assert.False((await peer.AppendAsync(pending, token)).IsSuccess);
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(timed, time), token));
            Assert.False((await peer.AppendAsync(pending with
            {
                OwnerDecision = new DispatchDecision(timed with { Attempt = 2 }, false)
            }, token)).IsSuccess);
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Allows(pending, time), token));
            now = timed.Deadline!.Value;
            Assert.False((await peer.AppendAsync(pending, token)).IsSuccess);
            Assert.True((await peer.AppendAsync(batch with { Owner = current }, token)).IsSuccess);
            var retry = dispatch with { Id = Guid.NewGuid(), Grant = current };
            Assert.False(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(retry, time), token));
            Assert.False(await first.UpdateAuthorityAsync(id,
                (row, time) => row.RecordReturn(dispatch with { Grant = current }, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(dispatch, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(dispatch, time), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(retry, time), token));
            var stop = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.Cancellation), token));
            Assert.False(await second.UpdateAuthorityAsync(id, (row, time) => row.Owns(current, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.IsActive(time), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(retry, time), token));
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.IsActive(time), token));
            now += TimeSpan.FromSeconds(5);
            Assert.Contains(id, await second.DiscoverExpiredAsync(1024, token));
            var adopted = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.None), token));
            Assert.Equal(InstanceControl.Cancellation, adopted.Control);
            Assert.Equal(stop.ControlRevision, adopted.ControlRevision);
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Release(stop, time, false), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Release(adopted, time, false), token));
            if (governance is not null) await VerifyColdTransferAsync(store, peer, governance, token);
        }
        finally
        {
            clockA.TestUtcNow = originalA;
            clockB.TestUtcNow = originalB;
        }
    }
}
