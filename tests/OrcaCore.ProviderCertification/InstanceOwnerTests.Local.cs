using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class InstanceOwnerTests
{
    private sealed class LocalPolicy(TimeSpan? validity = null) : IAdmissionPolicy
    {
        public int Evaluations;
        public AdmissionDecision Evaluate(AdmissionSnapshot snapshot)
        {
            Interlocked.Increment(ref Evaluations);
            return new AdmissionDecision.Eligible(validity ?? TimeSpan.FromMilliseconds(100));
        }
    }

    // Nonnegative values delay the admission reply in milliseconds. Negative
    // cases reject the write (-1), cancel its caller (-2), lose its reply (-3)
    // or reach expiry during the final entry check (-4).
    public static async Task VerifyLocalReplyAsync(IWorkflowEventStore store, int replyMs, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        token = timeout.Token;
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var db = ExecutionResourceName.Create("orders");
        var policy = new LocalPolicy();
        var clock = new FakeTimeProvider(await ((IInstanceAuthorityStore)store).UtcNowAsync(token));
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(db).OnThisHost()
                .MaxConcurrent(1).MaxStarts(1, TimeSpan.FromMinutes(1)).WithPolicy("orders", 1, "abc", policy))
        };
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probe = new OrdinaryFaultStore
        {
            Inner = store,
            // End the visit at the known rejection. Its automatic conflict
            // follow-up would otherwise introduce a second, shared time budget.
            OnRejection = replyMs == -1 ? caller.Cancel : null,
            AfterEntry = replyMs == -4 ? () => clock.Advance(TimeSpan.FromMilliseconds(100)) : null,
            AfterFirst = () =>
            {
                if (replyMs >= 0) clock.Advance(TimeSpan.FromMilliseconds(replyMs));
                if (replyMs == -2)
                {
                    caller.Cancel();
                    throw new OperationCanceledException(caller.Token);
                }
                if (replyMs == -3) throw new IOException("lost local reply");
            }
        };
        var processor = new DurableCommandProcessor(probe) { Definitions = registry };
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: (IWorkflowProjectionStore)store);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(db)
            .WithStepTimeout(TimeSpan.FromMinutes(5)).End().Build();
        runtime.RegisterDefinition(definition);
        var authority = (IInstanceAuthorityStore)store;
        try
        {
            if (replyMs is -2 or -3) probe.BlockResolution = true;
            try
            {
                await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), definition.DefinitionId,
                    definition.DefinitionVersion, "order", caller.Token);
            }
            catch (OperationCanceledException) when (replyMs is -1 or -2 && caller.IsCancellationRequested) { }
            var batch = Assert.IsType<ProviderCommitBatch>(probe.Lost);
            var id = batch.StreamId.InstanceId;
            var first = batch.Ordinary!.Dispatch;
            if (replyMs == 99)
            {
                Assert.Equal(1, step.Calls);
                Assert.Equal(1, policy.Evaluations);
                return;
            }
            Assert.Equal(0, step.Calls);
            Assert.Equal(1, policy.Evaluations);
            if (replyMs == -1)
                Assert.False(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Activity.ContainsKey(first.Id), token));
            if (replyMs is -2 or -3)
            {
                await probe.Resolving.Task.WaitAsync(token);
                clock.Advance(TimeSpan.FromMinutes(2));
                await runtime.DriveAsync(id, DurableDriveMode.Required, token);
                Assert.Equal(0, step.Calls);
                Assert.Equal(1, policy.Evaluations);
                probe.Unblock.TrySetResult();
                await processor.Runtime.DrainPhysicalAsync(token);
            }
            if (replyMs != -1)
            {
                Assert.True(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.ResolveOrdinary(batch), token));
                if (replyMs >= 100 || replyMs == -4)
                    Assert.True(await authority.UpdateAuthorityAsync(id.Value,
                        (row, _) => row.Activity[first.Id] is { Returned: null, OrdinaryExpired: true } evidence &&
                            evidence.EntryConfirmed == (replyMs == -4), token));
                // The window starts at admission confirmation. A subsequent
                // 100 ms entry check must not extend that original charge.
                var spent = replyMs == -4 ? TimeSpan.FromMilliseconds(100) : TimeSpan.Zero;
                clock.Advance(TimeSpan.FromMinutes(1) - spent - TimeSpan.FromTicks(1));
                await runtime.DriveAsync(id, DurableDriveMode.Required, token);
                Assert.Equal(0, step.Calls);
                Assert.Equal(1, policy.Evaluations);
                Assert.True(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.ResolveOrdinary(batch), token));
                clock.Advance(TimeSpan.FromTicks(1));
            }
            await runtime.DriveAsync(id, DurableDriveMode.Required, token);
            Assert.Equal(1, step.Calls);
            Assert.Equal(2, policy.Evaluations);
            var activity = await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Activity.Values.ToArray(), token);
            Assert.Equal(replyMs == -1 ? 1 : 2, activity.Length);
            var second = Assert.Single(activity, a => a.EntryConfirmed && a.Returned is not null).Dispatch;
            Assert.NotEqual(first.Id, second.Id);
            if (replyMs != -1)
                Assert.Equal((first.Operation, first.Attempt, first.Deadline), (second.Operation, second.Attempt, second.Deadline));
        }
        finally { probe.Unblock.TrySetResult(); }
    }

    private static async Task AwaitResourceSignalAsync(DurableContinuationWake wake, CancellationToken token)
    {
        while (!wake.ConsumeResource())
        {
            await wake.WaitAsync(token);
            wake.TryConsume();
        }
    }

    private sealed class SlowLocalStep : IStep<string>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Entered.TrySetResult();
                await Release.Task; // Deliberately ignores the timeout.
            }
            return new StepResult.Completed();
        }
    }

    public static async Task VerifyLocalReturnAsync(IWorkflowEventStore store, bool beforePublication, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        token = timeout.Token;
        var authority = (IInstanceAuthorityStore)store;
        var time = new FakeTimeProvider(await authority.UtcNowAsync(token));
        var providerClock = ((IFencedTimerScheduler)store).InstanceAuthorityClock;
        var prior = providerClock.TestUtcNow;
        var save = new SlowLocalStep();
        using var services = new ServiceCollection().AddSingleton(save).BuildServiceProvider();
        var name = ExecutionResourceName.Create("db");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(name).OnThisHost().MaxConcurrent(1))
        };
        var wake = new DurableContinuationWake();
        var probe = new OrdinaryFaultStore { Inner = store, AfterFirst = () => { } };
        var host = new DurableCommandRuntime(probe) { ContinuationWake = wake };
        var processor = new DurableCommandProcessor(host) { Definitions = registry };
        var runtime = new DurableWorkflowRuntime(processor, registry, time, projectionStore: (IWorkflowProjectionStore)store);
        var slow = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<SlowLocalStep>().UsingResource(name)
            .WithStepTimeout(TimeSpan.FromSeconds(2)).End().Build();
        var next = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<SlowLocalStep>().UsingResource(name).End().Build();
        runtime.RegisterDefinition(slow);
        runtime.RegisterDefinition(next);
        try
        {
            providerClock.TestUtcNow = time.GetUtcNow;
            var holder = runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                slow.DefinitionId, slow.DefinitionVersion, "first", token);
            await save.Entered.Task.WaitAsync(token);
            time.Advance(TimeSpan.FromSeconds(2));
            await holder;
            var drain = host.DrainPhysicalAsync(token);
            Assert.False(drain.IsCompleted);
            if (beforePublication)
                probe.AfterPark = async () =>
                {
                    Assert.Equal(1, save.Calls);
                    save.Release.TrySetResult();
                    await drain.WaitAsync(token);
                };
            var parked = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
                next.DefinitionId, next.DefinitionVersion, "second", token);
            var id = parked.InstanceId;
            var row = await authority.UpdateAuthorityAsync(id.Value, (current, _) => current, token);
            Assert.Null(row.Current);
            Assert.Empty(row.Activity);
            Assert.Empty(row.Attempts!);
            var intent = Assert.Single(row.OrdinaryWaits!.Values);
            Assert.Equal(OrdinaryBlock.Capacity, intent.Reason);
            Assert.Equal(1, save.Calls);
            if (!beforePublication)
            {
                Assert.False(drain.IsCompleted);
                save.Release.TrySetResult();
            }
            await drain.WaitAsync(token);
            await AwaitResourceSignalAsync(wake, token);
            Assert.True(await authority.UpdateAuthorityAsync(id.Value, (current, now) =>
                current.NextRecoveryAt <= now && current.OrdinaryWaits!.ContainsKey(intent.Id), token));
            await runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            Assert.Equal(2, save.Calls);
            Assert.Null(await authority.UpdateAuthorityAsync(id.Value, (current, _) => current.OrdinaryWaits, token));
        }
        finally
        {
            save.Release.TrySetResult();
            providerClock.TestUtcNow = prior;
        }
    }

    private sealed class RecoveryPages(IInstanceAuthorityStore inner) : IOrdinaryAdmissionStore
    {
        internal readonly List<Guid> Seen = [];
        internal readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => inner.UtcNowAsync(token);
        public ValueTask<T> UpdateAuthorityAsync<T>(Guid id, Func<InstanceAuthority, DateTimeOffset, T> apply,
            CancellationToken token) => inner.UpdateAuthorityAsync(id, apply, token);

        public async ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token,
            Guid? after = null)
        {
            Assert.Equal(1, limit);
            Assert.Equal(Seen.Count == 0 ? (Guid?)null : Seen[^1], after);
            var page = await inner.DiscoverExpiredAsync(limit, token, after);
            if (page.Count == 0) End.TrySetResult();
            else Seen.Add(Assert.Single(page));
            return page;
        }
    }

    public static async Task VerifyCoalescedPagesAsync(IWorkflowEventStore store, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        token = timeout.Token;
        var authority = (IInstanceAuthorityStore)store;
        var time = new FakeTimeProvider(await authority.UtcNowAsync(token));
        var clock = ((IFencedTimerScheduler)store).InstanceAuthorityClock;
        var prior = clock.TestUtcNow;
        var save = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(save).BuildServiceProvider();
        var keys = new[] { "one", "two", "three" }.Select(ExecutionResourceName.Create).ToArray();
        var definitions = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
            {
                foreach (var key in keys) c.For(key).OnThisHost().MaxStarts(1, TimeSpan.FromMinutes(1));
            })
        };
        // Coalesce the original hints before starting the real scheduler. No new
        // release, timer or periodic scan can rescue an unvisited page.
        var wake = new DurableContinuationWake();
        var pages = new RecoveryPages(authority);
        var processor = new DurableCommandProcessor(new DurableCommandRuntime(store) { AuthorityPort = pages })
        {
            Definitions = definitions
        };
        var runtime = new DurableWorkflowRuntime(processor, definitions, time);
        var pump = new DurableContinuationPump((IWorkflowOutboxStore)store, runtime, processor, time,
            maxDegreeOfParallelism: 1);
        var pending = new Dictionary<InstanceId, long>();
        try
        {
            clock.TestUtcNow = time.GetUtcNow;
            foreach (var key in keys)
            {
                var job = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
                    .Init<string>(s => s).Then<OrdinarySave>().UsingResource(key).End().Build();
                runtime.RegisterDefinition(job);
                async Task<InstanceId> Start() => (await runtime.StartOrGetAsync<string, string>(
                    Guid.NewGuid().ToString(), job.DefinitionId, job.DefinitionVersion, "save", token)).InstanceId;
                await Start();
                var id = await Start();
                pending.Add(id, await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
                {
                    Assert.Single(row.OrdinaryWaits!.Values);
                    return row.Epoch;
                }, token));
            }
            Assert.Equal(3, save.Calls);
            time.Advance(TimeSpan.FromMinutes(1));
            foreach (var id in pending.Keys)
            {
                Assert.Contains(id.Value, await authority.DiscoverExpiredAsync(8, token));
                wake.SignalResource();
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var loop = pump.RunSchedulerAsync(1, TimeSpan.FromHours(1), null, default, wake, null,
                action => action(), error => throw error, stop.Token, token);
            try
            {
                // No polling reads compete with skip-locked discovery. With one
                // worker the next page cannot be read until the previous visit ends.
                await await Task.WhenAny(pages.End.Task.WaitAsync(token), loop);
            }
            finally
            {
                await stop.CancelAsync();
                await loop;
            }
            Assert.True(pages.End.Task.IsCompletedSuccessfully);
            Assert.Equal(pending.Keys.Select(id => id.Value).Order(), pages.Seen.Order());
            Assert.Equal(1, pump.AvailableWorkers);
            foreach (var (id, epoch) in pending)
                Assert.True(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Epoch > epoch, token));

            // Scoring ends above. A shared turn may legally expire even after
            // authorization. Allow a new window and finish only those visits.
            time.Advance(TimeSpan.FromMinutes(1));
            foreach (var id in pending.Keys)
            {
                if (!await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Terminal, token))
                    await runtime.DriveAsync(id, DurableDriveMode.Required, token);
                Assert.True(await authority.UpdateAuthorityAsync(id.Value,
                    (row, _) => row.Terminal && row.OrdinaryWaits is null, token));
            }
            Assert.Equal(6, save.Calls);
        }
        finally { clock.TestUtcNow = prior; }
    }

    public static async Task VerifyLocalQueueAsync(IWorkflowEventStore store, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        token = timeout.Token;
        var authority = (IInstanceAuthorityStore)store;
        var now = await authority.UtcNowAsync(token);
        var time = new FakeTimeProvider(now);
        var providerClock = ((IFencedTimerScheduler)store).InstanceAuthorityClock;
        var prior = providerClock.TestUtcNow;
        var save = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(save).BuildServiceProvider();
        var name = ExecutionResourceName.Create("billing");
        var job = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<OrdinarySave>().UsingResource(name).End().Build();
        var wake = new DurableContinuationWake();
        (DurableWorkflowRuntime Driver, DurableCommandProcessor Processor) Host(int slots)
        {
            var registry = new DurableDefinitionRegistry(services)
            {
                ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(name).OnThisHost()
                    .MaxConcurrent(slots).MaxStartsPerLane(1, TimeSpan.FromMinutes(1)))
            };
            var host = new DurableCommandRuntime(store) { ContinuationWake = wake };
            var processor = new DurableCommandProcessor(host) { Definitions = registry };
            var runtime = new DurableWorkflowRuntime(processor, registry, time);
            runtime.RegisterDefinition(job);
            return (runtime, processor);
        }
        var writer = Host(2);
        var peer = Host(1);
        async Task<InstanceId> Start() =>
            (await writer.Driver.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), job.DefinitionId,
                job.DefinitionVersion, "invoice", token)).InstanceId;
        async Task<OrdinaryWait> Wait(InstanceId id) =>
            await authority.UpdateAuthorityAsync(id.Value, (row, _) => Assert.Single(row.OrdinaryWaits!.Values), token);
        try
        {
            providerClock.TestUtcNow = time.GetUtcNow;
            await Start();
            await Start();
            var cancelled = await Start();
            var transferred = await Start();
            var oldest = await Start();
            var younger = await Start();
            Assert.Equal(2, save.Calls);
            Assert.Equal(OrdinaryBlock.Window, (await Wait(cancelled)).Reason);
            var before = await Wait(oldest);
            Assert.True(before.Sequence < (await Wait(younger)).Sequence);
            Assert.Equal(DurableCommandOutcome.Committed, (await writer.Processor.ProcessAsync(new CancelWorkflowCommand
            {
                CommandId = CommandId.New(), InstanceId = cancelled, RequestedAt = now
            }, token)).Outcome);
            Assert.Null(await authority.UpdateAuthorityAsync(cancelled.Value, (row, _) => row.OrdinaryWaits, token));
            await peer.Driver.DriveAsync(transferred, DurableDriveMode.RequiredShared, token);
            Assert.Equal(3, save.Calls);
            Assert.Null(await authority.UpdateAuthorityAsync(transferred.Value, (row, _) => row.OrdinaryWaits, token));
            time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
            await writer.Driver.DriveAsync(oldest, DurableDriveMode.RequiredShared, token);
            Assert.Equal(before.Id, (await Wait(oldest)).Id);
            Assert.Equal(3, save.Calls);
            time.Advance(TimeSpan.FromTicks(1));
            await writer.Driver.DriveAsync(younger, DurableDriveMode.RequiredShared, token);
            Assert.Equal(3, save.Calls);
            Assert.Equal(OrdinaryBlock.Predecessor, (await Wait(younger)).Reason);
            await AwaitResourceSignalAsync(wake, token);
            Assert.True(await authority.UpdateAuthorityAsync(oldest.Value, (row, _) => row.DrivePending, token));
            await writer.Driver.DriveAsync(oldest, DurableDriveMode.RequiredShared, token);
            await writer.Driver.DriveAsync(younger, DurableDriveMode.RequiredShared, token);
            Assert.Equal(5, save.Calls);
            Assert.Null(await authority.UpdateAuthorityAsync(oldest.Value, (row, _) => row.OrdinaryWaits, token));
            Assert.Null(await authority.UpdateAuthorityAsync(younger.Value, (row, _) => row.OrdinaryWaits, token));
        }
        finally { providerClock.TestUtcNow = prior; }
    }

    // A shared turn can run out after a successful append. Unlike a Visit
    // veto this consumes the start even though no application code was called.
    public static async Task VerifyLateSharedGrantAsync(IWorkflowEventStore store, bool local, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        token = timeout.Token;
        var authority = (IInstanceAuthorityStore)store;
        var clock = new FakeTimeProvider(await authority.UtcNowAsync(token));
        var providerClock = ((IFencedTimerScheduler)store).InstanceAuthorityClock;
        var prior = providerClock.TestUtcNow;
        var save = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(save).BuildServiceProvider();
        var key = ExecutionResourceName.Create("late-turn");
        var registry = new DurableDefinitionRegistry(services)
        {
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
                (local ? c.For(key).OnThisHost() : c.For(key).Distributed())
                    .MaxConcurrent(1).MaxStarts(1, TimeSpan.FromMinutes(1)))
        };
        var probe = new OrdinaryFaultStore { Inner = store, ExpireVisits = 0 };
        var processor = new DurableCommandProcessor(probe) { Definitions = registry };
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: (IWorkflowProjectionStore)store);
        var job = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(s => s).Then<OrdinarySave>().UsingResource(key)
            .WithStepTimeout(TimeSpan.FromMinutes(4)).End().Build();
        runtime.RegisterDefinition(job);
        async Task<InstanceId> Start() => (await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(),
            job.DefinitionId, job.DefinitionVersion, "order", token)).InstanceId;
        try
        {
            providerClock.TestUtcNow = clock.GetUtcNow;
            await Start();
            var id = await Start();
            Assert.Equal(1, save.Calls);
            clock.Advance(TimeSpan.FromMinutes(1));
            probe.ExpireAfterGrant = true;
            var visit = await runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            Assert.False(probe.ExpireAfterGrant);
            Assert.Equal(DurableSegmentOutcome.BudgetExhausted, visit.Outcome);
            Assert.Equal(1, save.Calls);
            var skipped = await authority.UpdateAuthorityAsync(id.Value, (row, _) => Assert.Single(row.Activity.Values), token);
            Assert.True(skipped.OrdinaryExpired);
            Assert.False(skipped.EntryConfirmed);
            Assert.Null(skipped.Returned);
            await runtime.DriveAsync(id, DurableDriveMode.Required, token);
            var wait = await authority.UpdateAuthorityAsync(id.Value, (row, _) => Assert.Single(row.OrdinaryWaits!.Values), token);
            Assert.Equal(OrdinaryBlock.Window, wait.Reason);
            Assert.Equal(1, save.Calls);
            clock.Advance(TimeSpan.FromMinutes(1));
            await runtime.DriveAsync(id, DurableDriveMode.Required, token);
            Assert.Equal(2, save.Calls);
            var entered = await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
                Assert.Single(row.Activity.Values, a => a.EntryConfirmed).Dispatch, token);
            Assert.NotEqual(skipped.Dispatch.Id, entered.Id);
            Assert.Equal((skipped.Dispatch.Operation, skipped.Dispatch.Attempt, skipped.Dispatch.Deadline),
                (entered.Operation, entered.Attempt, entered.Deadline));
        }
        finally { providerClock.TestUtcNow = prior; }
    }
}
