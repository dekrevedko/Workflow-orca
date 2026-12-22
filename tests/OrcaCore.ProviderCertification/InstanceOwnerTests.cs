using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-648")]
public sealed class InMemoryInstanceOwnerTests
{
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
