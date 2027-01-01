using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;
using System.Data.Common;
using System.Diagnostics.Metrics;
using OrcaCore.Abstractions.Diagnostics;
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
    [Trait("AC", "AC-704")]
    public void LocalReplayedConfirmationCannotChargeOrEnterTwice()
    {
        using var provider = InMemoryProviderPorts.Create();
        var runtime = new DurableCommandRuntime(provider.EventStore);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var key = ExecutionResourceName.Create("db");
        var window = TimeSpan.FromMinutes(1);
        var profile = ExecutionResourceCatalog.Create(c =>
            c.For(key).OnThisHost().MaxConcurrent(2).MaxStarts(2, window)
                .ForClass("slow").MaxConcurrent(1));
        DurableLocalBudget.Visit Begin(string? name)
        {
            var visit = runtime.LocalAdmission(profile, key, clock)!;
            var grant = new ExecutionGrant(Guid.NewGuid(), Guid.NewGuid(), runtime.Boot, 1, 1, 1, InstanceControl.None);
            var id = Guid.NewGuid();
            visit.Select(id, new(id, grant, 0, "write", 1, false), name);
            return visit;
        }
        using var first = Begin("slow");
        Assert.Null(first.Decision.Block);
        first.Confirm(false);
        Assert.True(first.TryEnter());
        Assert.False(first.TryEnter());
        clock.Advance(TimeSpan.FromSeconds(10));
        first.Confirm(false);
        using (var slow = Begin("slow")) Assert.Equal(OrdinaryBlock.Class, slow.Decision.Block);
        using (var fast = Begin(null))
        {
            Assert.Null(fast.Decision.Block);
            fast.Confirm(false);
        }
        first.Dispose();
        first.Confirm(false);
        Assert.False(first.TryEnter());
        clock.Advance(TimeSpan.FromSeconds(50) - TimeSpan.FromTicks(1));
        using (var early = Begin(null)) Assert.Equal(OrdinaryBlock.Window, early.Decision.Block);
        clock.Advance(TimeSpan.FromTicks(1));
        using var next = Begin("slow");
        Assert.Null(next.Decision.Block);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task LocalTimeoutRetainsCapacityUntilReturn(bool beforePublication)
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyLocalReturnAsync(provider.EventStore, beforePublication,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task CoalescedResourceWakeDrainsEveryEligiblePage()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyCoalescedPagesAsync(provider.EventStore, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task LocalQueueRetiresCancelledAndTransferredWaits()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyLocalQueueAsync(provider.EventStore, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task CommittedStartOutlivesSharedTurn(bool local)
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyLateSharedGrantAsync(provider.EventStore, local,
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(61000)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-4)]
    [Trait("AC", "AC-704")]
    public async Task LocalDispatchConfirmation(int replyMs)
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyLocalReplyAsync(provider.EventStore, replyMs,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task AtomicOrdinaryDispatch()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyOrdinaryAsync(provider.EventStore, provider.EventStore, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task RateWindowBeyondCalendarParksSiblingsUntilCancellation()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyWaitingSiblingsAsync(provider.EventStore, provider.EventStore,
            TestContext.Current.CancellationToken, TimeSpan.FromDays(3_000_000));
    }

    private sealed class CancelledCommand : DbException;

    // SqlClient may surface an interrupted command as a DbException rather than
    // OperationCanceledException. Force the callback to finish on either side
    // of the monitor stop, without depending on a particular server's latency.
    private sealed class ObservationPort(IInstanceAuthorityStore inner) : IOrdinaryAdmissionStore
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Block;
        internal bool CommitBeforeBlock;

        public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => inner.UtcNowAsync(token);
        public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
            inner.DiscoverExpiredAsync(limit, token, after);

        public async ValueTask<T> UpdateAuthorityAsync<T>(Guid id, Func<InstanceAuthority, DateTimeOffset, T> apply,
            CancellationToken token)
        {
            if (!Block) return await inner.UpdateAuthorityAsync(id, apply, token);
            if (CommitBeforeBlock) await inner.UpdateAuthorityAsync(id, apply, token);
            Started.TrySetResult();
            await Finish.Task;
            throw new CancelledCommand();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActivityCommandInterruptionOnlyIgnoredWhenMonitorStopped(bool completed)
    {
        using var provider = InMemoryProviderPorts.Create();
        var port = new ObservationPort((IInstanceAuthorityStore)provider.EventStore);
        var runtime = new DurableCommandRuntime(provider.EventStore) { AuthorityPort = port };
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var token = TestContext.Current.CancellationToken;
        await using var owner = await DurableInstanceOwner.TryTakeAsync(runtime, instance, InstanceControl.None, token);
        Assert.NotNull(owner);
        using var scope = new DurableCommandRuntime.StepCancellationScope(runtime, instance, token);
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(token);
        var dispatch = new PhysicalDispatch(Guid.NewGuid(), owner.Grant, 0, "activity", 1, false);
        port.Block = true;
        var watch = owner.WatchAsync(dispatch, scope, monitor.Token);
        try
        {
            await port.Started.Task.WaitAsync(token);
            if (completed) await monitor.CancelAsync();
        }
        finally
        {
            port.Block = false;
            port.Finish.TrySetResult();
        }
        await watch;
        Assert.Equal(!completed, scope.OperatorCancellationRequested);
        if (completed) scope.RequireActivity();
        else Assert.IsType<CancelledCommand>(Assert.Throws<InvalidOperationException>(scope.RequireActivity).InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task InterruptedRenewalRequiresConfirmedRelease(bool commitBeforeBlock)
    {
        using var provider = InMemoryProviderPorts.Create();
        var authority = (IInstanceAuthorityStore)provider.EventStore;
        var port = new ObservationPort(authority) { CommitBeforeBlock = commitBeforeBlock };
        var token = TestContext.Current.CancellationToken;
        var (owner, dispatch) = await InstanceOwnerTests.ReturnedOwnerAsync(provider.EventStore, port, token);
        var warnings = 0;
        using var listener = InstanceOwnerTests.ListenForRenewalFailure(() => Interlocked.Increment(ref warnings));
        port.Block = true;
        await port.Started.Task.WaitAsync(token);
        // Delay the failure until the owner has cancelled its renewal. Only
        // the later release can distinguish a lost reply from a cancelled write.
        var dispose = owner.DisposeAsync().AsTask();
        port.Block = false;
        port.Finish.TrySetResult();
        await dispose.WaitAsync(token);
        var actual = await authority.UpdateAuthorityAsync(dispatch.Grant.Instance, (row, _) => row.Current, token);
        if (commitBeforeBlock) Assert.Equal(dispatch.Grant with { Revision = dispatch.Grant.Revision + 1 }, actual);
        else Assert.Null(actual);
        Assert.Equal(commitBeforeBlock ? 1 : 0, warnings);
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

public static partial class InstanceOwnerTests
{
    private sealed class OrdinarySave : IStep<string>
    {
        internal readonly TaskCompletionSource Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Calls) == 2) Second.TrySetResult();
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    internal sealed class OrdinaryFaultStore(bool rejectCompletion = false) : global::OrcaCore.Hosting.Tests.DagEventStoreProbe,
        IOrdinaryAdmissionStore, IWorkflowStartIdempotencyStore
    {
        private IInstanceAuthorityStore Authority => (IInstanceAuthorityStore)Inner;
        internal ProviderCommitBatch? Lost;
        internal PhysicalDispatch? RejectedDispatch;
        internal int Resolutions;
        internal int? ExpireVisits;
        internal bool ExpireAfterGrant;
        internal Action? OnRejection;
        internal Action? AfterFirst;
        internal Func<Task>? AfterPark;
        internal Action? AfterEntry;
        internal bool BlockResolution;
        internal readonly TaskCompletionSource Resolving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Unblock = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (ExpireAfterGrant && batch is { Ordinary: not null, Parking.Visit: { } turn })
            {
                var grant = await Inner.AppendAsync(batch, token);
                if (!grant.IsSuccess || grant.Value.Parked is not null) return grant;
                ExpireAfterGrant = false;
                // Wait for this actual segment budget, independent of SQL latency.
                while (!turn.Exhausted)
                    await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
                return grant;
            }
            if (ExpireVisits.HasValue)
            {
                if (ExpireVisits == 0 || batch is not { Ordinary: not null, Parking.Visit: { } budget })
                    return await Inner.AppendAsync(batch, token);
                ExpireVisits--;
                return await Inner.AppendAsync(batch with
                {
                    Parking = batch.Parking with { Visit = budget with { Duration = TimeSpan.Zero } }
                }, token);
            }
            if (AfterFirst is not null && batch.Ordinary is not null)
            {
                if (Interlocked.CompareExchange(ref Lost, batch, null) is not null)
                {
                    var next = await Inner.AppendAsync(batch, token);
                    if (AfterPark is not null && next.IsSuccess && next.Value.Parked is not null) await AfterPark();
                    return next;
                }
                if (OnRejection is not null)
                {
                    OnRejection();
                    return InstanceAuthority.Conflict();
                }
                var reply = await Inner.AppendAsync(batch, token);
                Assert.True(reply.IsSuccess);
                Assert.Null(reply.Value.Parked);
                AfterFirst();
                return reply;
            }
            if (rejectCompletion)
            {
                if (batch.OwnerDecision is { } resultDecision && batch.Events.Any(e => e is WorkflowStepCompletedEvent) &&
                    Interlocked.CompareExchange(ref RejectedDispatch, resultDecision.Dispatch, null) is null)
                    return InstanceAuthority.Conflict();
                return await Inner.AppendAsync(batch, token);
            }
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
        public async ValueTask<T> UpdateAuthorityAsync<T>(Guid id, Func<InstanceAuthority, DateTimeOffset, T> apply, CancellationToken token)
        {
            if (BlockResolution && Lost is not null && typeof(T) == typeof(bool?) && !token.CanBeCanceled &&
                Resolving.TrySetResult())
                await Unblock.Task;
            var entered = false;
            var response = await Authority.UpdateAuthorityAsync(id, (row, time) =>
            {
                var result = apply(row, time);
                entered = AfterEntry is not null && Lost?.Ordinary is { } first &&
                    row.Activity.GetValueOrDefault(first.Dispatch.Id)?.EntryConfirmed == true;
                if (Lost is not null && result is true && (row.ResolveOrdinary(Lost) ||
                    Lost.Parking is { } option && row.OrdinaryWaits?.GetValueOrDefault(option.Id)?.Request == Lost.Ordinary))
                    Interlocked.Increment(ref Resolutions);
                return result;
            }, token);
            if (entered) Interlocked.Exchange(ref AfterEntry, null)?.Invoke();
            return response;
        }
    }

    private static async Task VerifyLostReplyAsync(IWorkflowEventStore store, IWorkflowEventStore peer, CancellationToken token)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("lost-reply-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
                c.For(db).Distributed().MaxConcurrent(1).MaxStarts(2, TimeSpan.FromMinutes(1)))
        };
        var probe = new OrdinaryFaultStore { Inner = store };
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

    private sealed class HeldSave : IStep<string>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Fourth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref Calls);
            if (count == 4) Fourth.TrySetResult();
            if (count == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new StepResult.Completed();
        }
    }

    private static async Task VerifyParkingAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection? database, string prefix, CancellationToken token)
    {
        var step = new HeldSave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("parking-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
                c.For(db).Distributed().MaxConcurrent(2).ForClass("slow").MaxConcurrent(1))
        };
        var wake = new DurableContinuationWake();
        var processor = new DurableCommandProcessor(new DurableCommandRuntime(store, null) { ContinuationWake = wake })
            { Definitions = registry };
        var first = new DurableWorkflowRuntime(processor, registry, TimeProvider.System);
        var probe = new OrdinaryFaultStore { Inner = peer };
        var other = new DurableWorkflowRuntime(new DurableCommandProcessor(probe) { Definitions = registry },
            registry, TimeProvider.System, projectionStore: (IWorkflowProjectionStore)peer);
        var slow = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<HeldSave>().UsingResource(db, "slow")
            .WithStepTimeout(TimeSpan.FromMinutes(1)).End().Build();
        var regular = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<HeldSave>().UsingResource(db).End().Build();
        first.RegisterDefinition(slow);
        first.RegisterDefinition(regular);
        var authority = (IInstanceAuthorityStore)peer;
        async Task<InstanceId> Start(bool fast = false)
        {
            var definition = fast ? regular : slow;
            return (await other.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                definition.DefinitionId, definition.DefinitionVersion, "order", token)).InstanceId;
        }
        async Task<OrdinaryWait> Park(InstanceId id)
        {
            await other.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            return await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
            {
                Assert.Null(row.Current);
                Assert.Empty(row.Activity);
                Assert.Empty(row.Attempts!);
                return Assert.Single(row.OrdinaryWaits!.Values);
            }, token);
        }
        async Task Hold()
        {
            var holder = await first.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                slow.DefinitionId, slow.DefinitionVersion, "order", token);
            await first.DriveAsync(holder.InstanceId, DurableDriveMode.RequiredShared, token);
        }
        var running = Hold();
        InstanceId cancelled;
        InstanceId successor;
        try
        {
            await Task.WhenAny(step.Entered.Task, running);
            Assert.True(step.Entered.Task.IsCompletedSuccessfully);
            cancelled = await Start();
            successor = await Start();
            var head = await Park(cancelled);
            Assert.Equal(OrdinaryBlock.Class, head.Reason);
            Assert.Equal(head.Id, probe.Lost?.Parking?.Id);
            Assert.True(probe.Resolutions > 0);
            var second = await Park(successor);
            Assert.True(second.Sequence > head.Sequence);
            if (database is not null)
            {
                // The independent authority retains order through a lost index row.
                await using var remove = database.CreateCommand();
                remove.CommandText = $"delete from {prefix}orcacore_ordinary_waits where wait_id='{second.Id:D}'";
                Assert.Equal(1, await remove.ExecuteNonQueryAsync(token));
            }
            Assert.Equal(second.Sequence, (await Park(successor)).Sequence);
            await other.DriveAsync(await Start(true), DurableDriveMode.RequiredShared, token);
            Assert.Equal(2, step.Calls);
            // The unrelated return has already made the head due. Lose that
            // hint and require the original holder's return to signal again,
            // even though advancing the due time would change zero rows.
            Assert.Contains(cancelled.Value, await authority.DiscoverExpiredAsync(100, token));
            wake.ConsumeResource();
        }
        finally
        {
            step.Release.TrySetResult();
            await running;
        }
        Assert.True(wake.ConsumeResource());
        Assert.Contains(cancelled.Value, await authority.DiscoverExpiredAsync(100, token));
        var late = await Start();
        Assert.Equal(OrdinaryBlock.Predecessor, (await Park(late)).Reason);
        Assert.Equal(DurableCommandOutcome.Committed, (await processor.ProcessAsync(new CancelWorkflowCommand
        {
            CommandId = CommandId.New(), InstanceId = cancelled, RequestedAt = await authority.UtcNowAsync(token)
        }, token)).Outcome);
        Assert.Null(await authority.UpdateAuthorityAsync(cancelled.Value, (row, _) => row.OrdinaryWaits, token));
        Assert.Contains(successor.Value, await authority.DiscoverExpiredAsync(100, token));
        Assert.Equal(OrdinaryBlock.Predecessor, (await Park(late)).Reason);
        var resumed = await first.DriveAsync(successor, DurableDriveMode.RequiredShared, token);
        Assert.True(step.Calls == 3, resumed.ToString());
        Assert.Contains(late.Value, await authority.DiscoverExpiredAsync(100, token));
        // No ordinary outbox poll or periodic tick. Only the coalesced post-commit
        // resource hint can prompt the real scheduler to recover this instance.
        var pump = new DurableContinuationPump((IWorkflowOutboxStore)store, first, processor);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var loop = pump.RunSchedulerAsync(8, TimeSpan.FromHours(1), null, default, wake, null,
            action => action(), error => step.Fourth.TrySetException(error), stop.Token, token);
        try
        {
            await step.Fourth.Task.WaitAsync(limit.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await loop;
        }
        Assert.Equal(4, step.Calls);
        Assert.Null(await authority.UpdateAuthorityAsync(late.Value, (row, _) => row.OrdinaryWaits, token));
    }

    internal static async Task VerifyWaitingSiblingsAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        CancellationToken token, TimeSpan? window = null)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("siblings-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
                c.For(db).Distributed().MaxStarts(1, window ?? TimeSpan.FromMinutes(5)))
        };
        var processor = new DurableCommandProcessor(store) { Definitions = registry, DeadlineClock = TimeProvider.System };
        var runtime = new DurableWorkflowRuntime(processor, registry, TimeProvider.System);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(db)
            .Parallel<int>(branches => branches
                .Branch(AuthoredBranchId.Create("one"), s => s.Value,
                    branch => branch.Then<OrdinarySave>().UsingResource(db).Return(_ => 1))
                .Branch(AuthoredBranchId.Create("two"), s => s.Value,
                    branch => branch.Then<OrdinarySave>().UsingResource(db).Return(_ => 2))
                .Branch(AuthoredBranchId.Create("free"), s => s.Value,
                    branch => branch.Then<OrdinarySave>().Return(_ => 3)))
            .WhenAll((snapshot, _) => snapshot.Value).End().Build();
        runtime.RegisterDefinition(definition);
        var id = (await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), definition.DefinitionId,
            definition.DefinitionVersion, "order", token)).InstanceId;
        var authority = (IInstanceAuthorityStore)peer;
        for (var n = 0; n < 12; n++)
        {
            var visit = await runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            if (visit.Outcome == DurableSegmentOutcome.Suspended) break;
        }
        var waits = await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.OrdinaryWaits!.Values.ToArray(), token);
        Assert.Equal(2, step.Calls);
        Assert.Equal(2, waits.Length);
        Assert.NotEqual(waits[0].Sequence, waits[1].Sequence);
        Assert.NotEqual(waits[0].Request.Occurrence, waits[1].Request.Occurrence);
        if (window.HasValue)
            Assert.All(waits, wait => Assert.Equal(DateTimeOffset.MaxValue, wait.Due));
        VerifyWaitRetirement(id, waits);
        Assert.Equal(DurableCommandOutcome.Committed, (await processor.ProcessAsync(new CancelWorkflowCommand
        {
            CommandId = CommandId.New(), InstanceId = id, RequestedAt = await authority.UtcNowAsync(token)
        }, token)).Outcome);
        Assert.Null(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.OrdinaryWaits, token));
        await runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
        Assert.Equal(2, step.Calls);
    }

    private static async Task VerifyRateWaitAsync(IWorkflowEventStore store, IWorkflowEventStore peer, CancellationToken token)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("rate-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
                c.For(db).Distributed().MaxStarts(1, TimeSpan.FromMinutes(1)))
        };
        var wake = new DurableContinuationWake();
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(
            new DurableCommandRuntime(store, null) { ContinuationWake = wake })
            { Definitions = registry, DeadlineClock = TimeProvider.System },
            registry, TimeProvider.System);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(db)
            .WithStepTimeout(TimeSpan.FromSeconds(10)).End().Build();
        runtime.RegisterDefinition(definition);
        var authority = (IInstanceAuthorityStore)peer;
        var now = await authority.UtcNowAsync(token);
        var clocks = new[] { store, peer }.Distinct().Select(x => ((IFencedTimerScheduler)x).InstanceAuthorityClock).ToArray();
        var saved = clocks.Select(clock => clock.TestUtcNow).ToArray();
        try
        {
            foreach (var clock in clocks) clock.TestUtcNow = () => now;
            async Task<InstanceId> Run()
            {
                var start = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                    definition.DefinitionId, definition.DefinitionVersion, "order", token);
                await runtime.DriveAsync(start.InstanceId, DurableDriveMode.RequiredShared, token);
                return start.InstanceId;
            }
            var timer = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now);
            wake.Start(timer);
            await Run();
            // Returning a slot with no registered wait must not turn into
            // an immediate recovery scan of the entire worker partition.
            Assert.False(wake.ConsumeResource());
            var waiting = await Run();
            var wait = await authority.UpdateAuthorityAsync(waiting.Value,
                (row, _) => Assert.Single(row.OrdinaryWaits!.Values), token);
            Assert.Equal(OrdinaryBlock.Window, wait.Reason);
            Assert.Equal(1, step.Calls);
            now = wait.Due.AddMilliseconds(-1);
            timer.SetUtcNow(now);
            Assert.False(wake.ConsumeResource());
            Assert.DoesNotContain(waiting.Value, await authority.DiscoverExpiredAsync(100, token));
            now = wait.Due;
            timer.SetUtcNow(now);
            Assert.True(wake.ConsumeResource());
            Assert.Contains(waiting.Value, await authority.DiscoverExpiredAsync(100, token));
            var eligible = (IWorkerRecoverySelection)peer;
            var empty = new HashSet<string>();
            var savedPosition = (await peer.LoadCheckpointAsync(waiting, token)).Value;
            var activation = WorkerActivation.From(DurableExecutionEnvelopeV2.Deserialize(savedPosition.Payload));
            var worker = new WorkerCapabilities(wait.Request.Dispatch.Grant.Store,
                activation is null ? empty : new HashSet<string> { activation.Definition },
                activation is null ? empty : new HashSet<string> { activation.Execution },
                activation?.Readers.ToHashSet() ?? empty, empty) { Partition = wait.Request.Partition };
            Assert.Empty(await eligible.DiscoverEligibleAsync(worker with { Partition = "inactive" }, 1, token));
            Assert.Equal(waiting.Value, Assert.Single(await eligible.DiscoverEligibleAsync(worker, 1, token)));
            Assert.Empty(await eligible.DiscoverEligibleAsync(worker, 1, token, waiting.Value));
            // Lose every local hint. Only periodic recovery on a replacement
            // worker can find the waiter. No outbox polling or explicit drive.
            wake.Stop();
            var processor = new DurableCommandProcessor(peer)
                { Definitions = registry, DeadlineClock = TimeProvider.System };
            var replacement = new DurableWorkflowRuntime(processor, registry, TimeProvider.System);
            var pump = new DurableContinuationPump((IWorkflowOutboxStore)peer, replacement, processor, timer);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var loop = pump.RecoverExpiredAsync(8, TimeSpan.FromSeconds(5), error => step.Second.TrySetException(error), stop.Token, token);
            try
            {
                timer.Advance(TimeSpan.FromSeconds(5));
                await step.Second.Task.WaitAsync(timeout.Token);
            }
            finally
            {
                await stop.CancelAsync();
                await loop;
            }
            Assert.Equal(2, step.Calls);
            Assert.True(await authority.UpdateAuthorityAsync(waiting.Value, (row, _) =>
                Assert.Single(row.Activity.Values).Dispatch.Deadline > now, token));
        }
        finally
        {
            wake.Stop();
            for (var n = 0; n < clocks.Length; n++) clocks[n].TestUtcNow = saved[n];
        }
    }

    private static async Task VerifyOrdinaryDriverAsync(IWorkflowEventStore store, IWorkflowEventStore peer, CancellationToken token)
    {
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var resource = ExecutionResourceName.Create("orders-db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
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
        var outcomes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var pressure = new System.Collections.Concurrent.ConcurrentQueue<double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == OrcaCoreDiagnostics.DurableSourceName &&
                instrument.Name is "orca.execution_resource.policy_decisions" or "orca.execution_resource.waiting_classes")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            outcomes.Enqueue(tags.Length == 1 && tags[0].Key == "outcome" && tags[0].Value is string outcome
                ? outcome : "invalid dimensions"));
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            pressure.Enqueue(tags.IsEmpty ? value : -1));
        listener.Start();
        if (database is not null) await database.OpenAsync(token);
        await VerifyRateWaitAsync(left, right, token);
        await VerifyParkingAsync(left, right, database, prefix, token);
        if (database is not null) await VerifyWaitWritersAsync(left, right, database, prefix, token);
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
                await VerifyOrdinaryRollbackAsync(left, right, database, prefix, await Prepare(policy), token);
                await VerifyStagedRollbackAsync(left, right, database, prefix,
                    await Prepare(policy with { Name = resource + "-aborts", QueueClasses = "00" }), token);
                // Reclaim crosses two instance authorities. A rollback must preserve
                // the incumbent and its first charge even after its horizon passes.
                var hot = policy with { Name = resource + "-reclaim", QueueClasses = "00" };
                var firstHolder = await Prepare(hot);
                Assert.True((await left.AppendAsync(firstHolder, token)).IsSuccess);
                var incumbent = firstHolder.Ordinary!.Dispatch;
                now = now.AddSeconds(30);
                var successor = await Prepare(hot);
                await VerifyStagedRollbackAsync(left, right, database, prefix, successor, token, incumbent);
                // The election samples time once after locking both owners.
                // An independent sample per witness would cost one extra
                // round trip per holder under the shared budget lock.
                var clockSource = ((IFencedTimerScheduler)right).InstanceAuthorityClock;
                var originalClock = clockSource.TestUtcNow;
                var samples = 0;
                try
                {
                    clockSource.TestUtcNow = () => { Interlocked.Increment(ref samples); return now; };
                    Assert.True((await right.AppendAsync(successor, token)).IsSuccess);
                }
                finally { clockSource.TestUtcNow = originalClock; }
                if (prefix.Length == 0) Assert.Equal(1, samples);
                Assert.True(await authority.UpdateAuthorityAsync(incumbent.Grant.Instance,
                    (row, _) => row.Activity[incumbent.Id] is { OrdinaryExpired: true, Residual: true }, token));
                await Return(successor);
                // First start at 0, second at 30. Neither was lost or refunded.
                Assert.False((await left.AppendAsync(await Prepare(hot), token)).IsSuccess);
                now = now.AddSeconds(30);
                Assert.True((await left.AppendAsync(await Prepare(hot), token)).IsSuccess);
                var cold = await Prepare(policy with { Name = resource + "-cold" });
                var disjoint = await Prepare(policy with { Name = resource + "-other" });
                await VerifyColdBudgetIsolationAsync(left, right, database, prefix, cold, disjoint, token);
            }

            // Even with a completely free slot, a decision made after the local
            // visit expired must park without authorizing an unenterable attempt.
            var late = await Prepare(policy with { Name = resource + "-visit", QueueClasses = "00" });
            var proposal = late.Ordinary!;
            var instance = proposal.Dispatch.Grant.Instance;
            var owner = await authority.UpdateAuthorityAsync(instance, (row, _) => row, token);
            var owners = new Dictionary<Guid, InstanceAuthority> { [instance] = owner };
            var clock = new System.Diagnostics.Stopwatch();
            var alternative = new OrdinaryParking(proposal.Dispatch.Id, late.Checkpoint!,
                new Dictionary<string, AttemptPosition>(), false, new(clock, TimeSpan.Zero));
            var budget = OrdinaryBudget.Empty(proposal);
            var deferred = budget.Prepare(late with { Parking = alternative }, owners, now, [], out var wait);
            Assert.NotNull(deferred);
            Assert.NotNull(wait);
            Assert.Equal(OrdinaryBlock.Visit, wait.Reason);
            Assert.Equal(now, wait.Due);
            Assert.Empty(deferred.Active);
            Assert.Empty(deferred.Charges);
            Assert.Empty(owner.Activity);
            owner.OrdinaryWaits = new() { [wait.Id] = wait };
            var nextVisit = late with
            {
                Parking = alternative with { Visit = new(clock, TimeSpan.FromSeconds(1)) },
                Ordinary = proposal with { Dispatch = proposal.Dispatch with { Id = Guid.NewGuid() } }
            };
            var admitted = deferred.Prepare(nextVisit, owners, now, [wait.Head], out var pending);
            Assert.NotNull(admitted);
            Assert.Null(pending);
            Assert.Single(admitted.Charges);
            Assert.Equal(nextVisit.Ordinary.Dispatch, Assert.Single(admitted.Active).Dispatch);
            admitted.Commit(nextVisit, deferred, owners);
            var unused = nextVisit.Ordinary.Dispatch;
            Assert.False(owner.WithdrawUnentered(unused with { Id = Guid.NewGuid() }, now));
            Assert.True(owner.WithdrawUnentered(unused, now));
            Assert.False(owner.ConfirmOrdinary(unused, now));
            Assert.False(owner.ObserveActivity(unused, now));
            Assert.False(owner.WithdrawUnentered(unused, now));
            Assert.Null(owner.Activity[unused.Id].Returned);
            Assert.Equal(now, owner.Activity[unused.Id].OrdinaryUntil);
            Assert.Single(admitted.Charges);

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
        await VerifyWaitingSiblingsAsync(left, right, token);
        await VerifyResourceWorkersAsync(left, right, database, prefix, token);
        Assert.Contains(1d, pressure);
        Assert.All(pressure, sample => Assert.True(sample >= 0));
        var distinct = outcomes.ToHashSet();
        Assert.Contains("Class", distinct);
        Assert.Contains("Window", distinct);
        Assert.Contains("Predecessor", distinct);
        Assert.Contains("admitted", distinct);
        Assert.All(distinct, value => Assert.Contains(value, new[] { "Class", "Window", "Capacity", "Predecessor", "Visit", "unentered",
            "admitted", "possible_overlap", "stale", "owner_renewal_uncertain", "activity_uncertain" }));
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
        if (prefix.Length != 0)
        {
            // Hold the SQL Server budget through the actual lock timeout.
            // It must leave no grant and allow this exact append to retry.
            var rejected = await pending.WaitAsync(token);
            Assert.True(rejected.IsFailure);
            Assert.IsType<OrcaCore.Abstractions.Errors.WorkflowConcurrencyException>(rejected.Error);
            Assert.Empty(await ((IInstanceAuthorityStore)peer).UpdateAuthorityAsync(cold.Owner!.Instance,
                (row, _) => row.Activity, token));
            pending = store.AppendAsync(cold, token);
        }
        await transaction.RollbackAsync(token);
        Assert.True((await pending).IsSuccess);
    }

    // Both stores have staged a workflow decision when the authority write fails.
    // An actual constraint violation exercises rollback on the provider connection.
    private static async Task VerifyStagedRollbackAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection database, string prefix, ProviderCommitBatch original, CancellationToken token,
        PhysicalDispatch? incumbent = null)
    {
        // Install one AFTER trigger at a time in the isolated certification store.
        // The exact error proves we reached the intended write on the real path.
        var postgres = prefix.Length == 0;
        var instance = original.Owner!.Instance;
        var request = original.Ordinary!;
        var identity = $"instance_id='{instance:D}'";
        var hash = Convert.ToHexString(request.Key);
        var budget = postgres ? $"resource_key=decode('{hash}','hex')" : $"resource_key=0x{hash}";
        async Task<string?> ReadPayloadAsync(string table, string filter)
        {
            await using var read = database.CreateCommand();
            read.CommandText = $"select payload from {prefix}orcacore_{table} where {filter}";
            return (string?)await read.ExecuteScalarAsync(token);
        }
        var witness = $"instance_id='{incumbent?.Grant.Instance:D}'";
        var beforeBudget = await ReadPayloadAsync("ordinary_budgets", budget);
        var beforeHolder = incumbent is null ? null : await ReadPayloadAsync("instance_authority", witness);
        Assert.Equal(incumbent is not null, beforeBudget is not null);
        Assert.Equal(incumbent is not null, beforeHolder is not null);
        var steps = new List<(string Table, string Op, string Filter)>
        {
            ("ordinary_budgets", incumbent is null ? "insert" : "update", budget),
            ("stream_heads", "insert", identity),
            postgres ? ("events", "insert", $"stream_id='{instance:D}'") : ("stream_events", "insert", identity),
            postgres ? ("checkpoints", "insert", identity) : ("workflow_records", "insert", identity + " and family='checkpoint'"),
            ("instance_authority", "update", identity)
        };
        // PostgreSQL inserts an empty cold row and then updates it. SQL Server
        // reserves the exact key and only inserts the final cold document.
        if (incumbent is not null) steps.Add(("instance_authority", "update", witness));
        else if (postgres) steps.Add(("ordinary_budgets", "update", budget));
        foreach (var park in new[] { false, true })
        {
            var batch = original;
            if (park)
            {
                steps.Add(("ordinary_waits", "insert", identity));
                batch = original with
                {
                    Parking = new OrdinaryParking(request.Dispatch.Id, original.Checkpoint!,
                        new Dictionary<string, AttemptPosition>(), false,
                        new(new System.Diagnostics.Stopwatch(), TimeSpan.Zero))
                };
            }
            else if (!postgres)
            {
                // The checkpoint cut must roll back an earlier outbox insert on
                // both a cold grant and reclamation of an expired permit.
                batch = original with { OutboxRecords = [new(OutboxRecordId.New(), "status", [1, 2, 3])] };
            }
            foreach (var (table, op, filter) in steps)
            {
                var cut = filter == witness ? "incumbent" : table;
                var marker = $"injected_{cut}_{op}_{(park ? "park" : "grant")}";
                var condition = !park && table == "workflow_records"
                    ? filter + $" and exists (select 1 from {prefix}orcacore_workflow_records where {identity} and family='outbox')"
                    : filter;
                await FailOrdinaryWriteAsync(database, prefix, table, op, condition, marker,
                    () => store.AppendAsync(batch, token), token);

                // Observe through another provider and independently check the
                // derived tables before retrying the same dispatch identity.
                Assert.True(await ((IInstanceAuthorityStore)peer).UpdateAuthorityAsync(instance,
                    (row, _) => row.Current == original.Owner && row.Activity.Count == 0 &&
                        row.Attempts is null && row.OrdinaryWaits is null, token), marker);
                Assert.Empty(await peer.LoadTailAsync(batch.StreamId, StreamVersion.Empty, token));
                Assert.False((await peer.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).HasValue);
                Assert.Equal(beforeBudget, await ReadPayloadAsync("ordinary_budgets", budget));
                if (incumbent is not null)
                    Assert.Equal(beforeHolder, await ReadPayloadAsync("instance_authority", witness));
                await using var check = database.CreateCommand();
                check.CommandText = $"""
                    select (select count(*) from {prefix}orcacore_stream_heads where {identity})
                         + (select count(*) from {prefix}orcacore_ordinary_waits where {identity})
                    """;
                if (!postgres)
                    check.CommandText += $" + (select count(*) from {prefix}orcacore_workflow_records where {identity})";
                Assert.Equal(0, Convert.ToInt32(await check.ExecuteScalarAsync(token)));
            }
        }
    }

    // One trigger in the isolated certification schema. Only the intended
    // row and mutation may satisfy the negative control.
    private static async Task FailOrdinaryWriteAsync(DbConnection database, string prefix, string table,
        string op, string filter, string marker, Func<Task> write, CancellationToken token)
    {
        var target = $"{prefix}orcacore_{table}";
        var name = $"{prefix}fail_write_{Guid.NewGuid():N}";
        var postgres = prefix.Length == 0;
        async Task ExecuteAsync(string sql, CancellationToken ct)
        {
            await using var command = database.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(ct);
        }

        var image = (postgres, op == "delete") switch
        {
            (true, true) => "old",
            (true, false) => "new",
            (false, true) => "deleted",
            _ => "inserted"
        };
        var create = postgres
            ? $"""
              create function {name}() returns trigger language plpgsql as $$
              begin raise exception '{marker}'; end $$;
              create trigger {name} after {op} on {target}
              for each row when ({image}.{filter}) execute function {name}();
              """
            : $"""
              create trigger {name} on {target} after {op} as
              begin
                set nocount on;
                if exists (select 1 from {image} where {filter}) throw 51000,'{marker}',1;
              end;
              """;
        await ExecuteAsync(create, token);
        try
        {
            var error = await Assert.ThrowsAnyAsync<DbException>(write);
            Assert.Contains(marker, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(postgres
                ? $"drop trigger {name} on {target}; drop function {name}();"
                : $"drop trigger {name};", CancellationToken.None);
        }
    }

    private static async Task VerifyOrdinaryRollbackAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection database, string prefix, ProviderCommitBatch batch, CancellationToken token)
    {
        var instance = batch.Owner!.Instance;
        var table = prefix + "orcacore_instance_authority";
        await using var ddl = database.CreateCommand();
        ddl.CommandText = $"select count(*) from {prefix}orcacore_ordinary_budgets";
        var before = Convert.ToInt64(await ddl.ExecuteScalarAsync(token));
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
        Assert.Equal(before, Convert.ToInt64(await ddl.ExecuteScalarAsync(token)));
        ddl.CommandText += " where resource_key=@key";
        var key = ddl.CreateParameter();
        key.ParameterName = "key";
        key.Value = batch.Ordinary.Key;
        ddl.Parameters.Add(key);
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

    internal static async Task<(DurableInstanceOwner Owner, PhysicalDispatch Dispatch)> ReturnedOwnerAsync(
        IWorkflowEventStore store, IInstanceAuthorityStore authority, CancellationToken token)
    {
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var runtime = new DurableCommandRuntime(store) { Partition = "ledger", AuthorityPort = authority };
        var owner = Assert.IsType<DurableInstanceOwner>(
            await DurableInstanceOwner.TryTakeAsync(runtime, id, InstanceControl.None, token));
        var dispatch = new PhysicalDispatch(Guid.NewGuid(), owner.Grant, 0, "write", 1, false);
        var policy = new OrdinaryPolicy(Guid.NewGuid().ToString("N"), 1, 2, TimeSpan.FromMinutes(1), false, null, null, "v1");
        var batch = new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, Owner = owner.Grant,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = id,
                CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = await authority.UtcNowAsync(token),
                DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
            }],
            OwnerCurrentAttempts = new Dictionary<string, AttemptPosition> { ["write"] = new(0, 1, null) },
            Ordinary = new OrdinaryAdmission(policy, "ledger", "branch/1", "save", dispatch),
            Checkpoint = new CheckpointWrite(id, new StreamVersion(1), "application/orcacore-certification", [1])
        };
        Assert.True((await store.AppendAsync(batch, token)).IsSuccess);
        Assert.Equal(dispatch, await owner.ConfirmOrdinaryAsync(dispatch, token, token));
        await owner.ReturnedAsync(dispatch);
        return (owner, dispatch);
    }

    internal static MeterListener ListenForRenewalFailure(Action onWarning)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == OrcaCoreDiagnostics.DurableSourceName &&
                instrument.Name == "orca.execution_resource.policy_decisions")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (tags[0].Value is "owner_renewal_uncertain") onWarning();
        });
        listener.Start();
        return listener;
    }

    public static async Task VerifyCancelledRenewalAsync(IWorkflowEventStore store, DbConnection blocker,
        string prefix, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        var authority = (IInstanceAuthorityStore)store;
        var (owner, dispatch) = await ReturnedOwnerAsync(store, authority, token);
        var id = dispatch.Grant.Instance;
        var warnings = 0;
        using var listener = ListenForRenewalFailure(() => Interlocked.Increment(ref warnings));
        await blocker.OpenAsync(token);
        await using var transaction = await blocker.BeginTransactionAsync(token);
        await SqlServerTransactionLocks.ReserveAsync(blocker, transaction, prefix + "orcacore_execution_store",
            "aggregate", id.ToString("D"), token);
        await using var check = blocker.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "select count(*) from sys.dm_exec_requests where blocking_session_id=@@spid";
        while ((int)(await check.ExecuteScalarAsync(token))! == 0)
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
        // This session holds only the exact aggregate lock. Its waiter is the
        // owner's real renewal command. Dispose before allowing release to run.
        var dispose = owner.DisposeAsync().AsTask();
        await transaction.RollbackAsync(token);
        await dispose.WaitAsync(token);
        var final = await authority.UpdateAuthorityAsync(id, (row, _) => row, token);
        Assert.Null(final.Current);
        Assert.NotNull(final.Activity[dispatch.Id].Returned);
        Assert.Equal(0, warnings);
    }

    public static async Task VerifyPostgreSqlClockAfterRowLockAsync(IWorkflowEventStore store,
        DbConnection blocker, CancellationToken token)
    {
        var peer = (IInstanceAuthorityStore)store;
        var instance = Guid.NewGuid();
        await peer.UpdateAuthorityAsync(instance, (_, time) => time, token);
        await blocker.OpenAsync(token);
        await using var transaction = await blocker.BeginTransactionAsync(token);
        await using var hold = blocker.CreateCommand();
        hold.Transaction = transaction;
        hold.CommandText = $"select instance_id from orcacore_instance_authority where instance_id='{instance:D}' for update";
        Assert.Equal(instance, await hold.ExecuteScalarAsync(token));

        // Observe the actual block. A clock_timestamp() evaluated as part
        // of the locking SELECT would already have returned the old time.
        var reading = peer.UpdateAuthorityAsync(instance, (_, time) => time, token).AsTask();
        await using var barrier = blocker.CreateCommand();
        barrier.Transaction = transaction;
        barrier.CommandText = """
            select clock_timestamp() where exists (
                select 1 from pg_locks where not granted and pg_backend_pid() = any(pg_blocking_pids(pid)))
            """;
        DateTime observed;
        while (true)
        {
            if (await barrier.ExecuteScalarAsync(token) is DateTime at)
            {
                observed = at;
                break;
            }
            if (reading.IsCompleted)
            {
                await reading;
                Assert.Fail("The authority read bypassed the held row.");
            }
            await Task.Yield();
        }
        await transaction.RollbackAsync(token);
        Assert.True(await reading >= new DateTimeOffset(observed, TimeSpan.Zero),
            "The authority time predates the observed PostgreSQL lock wait.");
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
