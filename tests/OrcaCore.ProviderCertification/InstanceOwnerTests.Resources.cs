using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using System.Data.Common;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class InstanceOwnerTests
{
    // The observer pauses after key reservation, with the append transaction
    // still open. No provider command timeout is spent waiting for the test.
    public sealed class BudgetBarrier
    {
        private Func<Task>? onWrite;

        internal void Arm(Func<Task> callback) => Volatile.Write(ref onWrite, callback);
        public Task ReachAsync() => Interlocked.Exchange(ref onWrite, null)?.Invoke() ?? Task.CompletedTask;
    }

    public static async Task VerifyOrdinaryIsolationAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        BudgetBarrier barrier, CancellationToken token, DbConnection database, string prefix = "")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        token = timeout.Token;
        await database.OpenAsync(token);
        const string partition = "isolation";
        var blocked = ExecutionResourceName.Create("orders-db");
        var other = ExecutionResourceName.Create("orders-DB");
        await using var sql = database.CreateCommand();
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        using var hub = new DurableFacadeNotificationHub();
        (DurableWorkflowRuntime Runtime, DurableCommandProcessor Processor, Func<Task<InstanceId>> Start) Worker(
            IWorkflowEventStore port, ExecutionResourceName name, bool rate)
        {
            var definitions = new DurableDefinitionRegistry(2, services)
            {
                Contracts = new DurableContractBindings((IWorkflowContractCatalog)port, []),
                Partition = partition,
                ExecutionResources = ExecutionResourceCatalog.Create(c =>
                {
                    var limit = c.For(name).Distributed().MaxConcurrent(1);
                    if (rate) limit.MaxStarts(1, TimeSpan.FromMinutes(1));
                })
            };
            var processor = new DurableCommandProcessor(new DurableCommandRuntime(port, null) { Partition = partition })
                { Definitions = definitions, DeadlineClock = TimeProvider.System };
            var runtime = new DurableWorkflowRuntime(processor, definitions, TimeProvider.System,
                projectionStore: (IWorkflowProjectionStore)port);
            var registry = new DurableWorkflowDefinitionRegistry(runtime, (IWorkflowProjectionStore)port, port,
                processor, hub, TimeProvider.System);
            var job = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(x => x).Then<OrdinarySave>().UsingResource(name).End().Build();
            registry.Register(job).GetHandleOrThrow();
            async Task<InstanceId> Start()
            {
                var start = await runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), job.DefinitionId,
                    job.DefinitionVersion, "book", token);
                await runtime.DriveAsync(start.InstanceId, DurableDriveMode.Required, token);
                return start.InstanceId;
            }
            return (runtime, processor, Start);
        }

        var writer = Worker(store, blocked, false);
        var authority = (IInstanceAuthorityStore)peer;
        var clock = ((IFencedTimerScheduler)peer).InstanceAuthorityClock;
        var saved = clock.TestUtcNow;
        var now = await authority.UtcNowAsync(token);
        async Task Complete(InstanceId id)
        {
            var row = await authority.UpdateAuthorityAsync(id.Value, (current, _) => current, token);
            Assert.True(row.Terminal);
            Assert.Null(row.OrdinaryWaits);
            Assert.True(Assert.Single(row.Activity.Values).EntryConfirmed);
        }

        try
        {
            clock.TestUtcNow = () => now;
            for (var phase = 0; phase < 2; phase++)
            {
                var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                barrier.Arm(() =>
                {
                    staged.TrySetResult();
                    return release.Task.WaitAsync(token);
                });
                var paused = Task.Run(writer.Start, token);
                InstanceId committed;
                try
                {
                    var winner = await Task.WhenAny(staged.Task, paused).WaitAsync(token);
                    if (winner == paused) Assert.Fail($"Append {await paused} bypassed the budget barrier.");
                    Assert.Equal(phase * 3, step.Calls);
                    var independent = Worker(peer, other, true);
                    await Complete(await independent.Start());
                    var cancelled = await independent.Start();
                    var recovering = await independent.Start();
                    foreach (var id in new[] { cancelled, recovering })
                        Assert.Single(await authority.UpdateAuthorityAsync(id.Value,
                            (row, _) => row.OrdinaryWaits!.Values.ToArray(), token));
                    Assert.Equal(DurableCommandOutcome.Committed,
                        (await independent.Processor.ProcessAsync(new CancelWorkflowCommand
                        {
                            CommandId = CommandId.New(), InstanceId = cancelled, RequestedAt = now
                        }, token)).Outcome);
                    Assert.Null(await authority.UpdateAuthorityAsync(cancelled.Value, (row, _) => row.OrdinaryWaits, token));
                    now = now.AddMinutes(1);
                    Assert.Contains(recovering.Value, await ((IWorkerRecoverySelection)peer).DiscoverEligibleAsync(
                        independent.Runtime.Capabilities!, 10, token));
                    await independent.Runtime.DriveAsync(recovering, DurableDriveMode.Required, token);
                    await Complete(recovering);
                    Assert.Equal(phase * 3 + 2, step.Calls);
                    Assert.False(paused.IsCompleted);
                }
                finally
                {
                    release.TrySetResult();
                    committed = await paused;
                }
                await Complete(committed);
                Assert.Equal((phase + 1) * 3, step.Calls);
                now = now.AddMinutes(1);
            }
            sql.CommandText = $"select count(*) from {prefix}orcacore_ordinary_waits";
            Assert.Equal(0, Convert.ToInt32(await sql.ExecuteScalarAsync(token)));
            sql.CommandText = $"select count(*) from {prefix}orcacore_ordinary_budgets";
            Assert.Equal(2, Convert.ToInt32(await sql.ExecuteScalarAsync(token)));
        }
        finally { clock.TestUtcNow = saved; }
    }

    // Fork the actual two-branch provider state to check each retirement cut
    // independently without writing an impossible workflow history to the store.
    private static void VerifyWaitRetirement(InstanceId id, OrdinaryWait[] waits)
    {
        var now = waits[0].CheckedAt;
        InstanceAuthority Fork() => new()
        {
            Store = waits[0].Request.Dispatch.Grant.Store, Instance = id.Value,
            Partition = waits[0].Request.Partition, OrdinaryWaits = waits.ToDictionary(x => x.Id)
        };
        var branch = Fork();
        var remaining = new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = new(10), WaitIds = [waits[1].Id]
        };
        branch.Committed(remaining);
        Assert.Equal(waits[1], Assert.Single(branch.OrdinaryWaits!.Values));
        Assert.Equal(waits[0].Id, Assert.Single(branch.RemovedWaits!));
        branch.Committed(remaining with
        {
            Events = [new WorkflowContinuedAsNewEvent
            {
                EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = id, CommandId = CommandId.New(),
                CausationId = CausationId.New(), OccurredAt = now, PreviousStreamVersion = new(10), Generation = 1
            }]
        });
        Assert.Null(branch.OrdinaryWaits);
        var expired = Fork();
        expired.WorkflowDeadline = now;
        Assert.Equal(InstanceControl.Deadline,
            expired.Take(Guid.NewGuid(), expired.Partition!, now, InstanceControl.None, driving: true)!.Control);
        Assert.Null(expired.OrdinaryWaits);
        Assert.Equal(2, expired.RemovedWaits!.Count);
        Assert.Empty(expired.Activity);
    }

    public static async Task VerifyHostedResourcesAsync(Func<IServiceCollection> configure, CancellationToken token, bool local = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        token = budget.Token;
        var db = ExecutionResourceName.Create("invoices");
        var step = new OrdinarySave();
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input).Then<OrdinarySave>().UsingResource(db).End().Build();
        DurableEngineHostOptions Options(int ceiling) => new()
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("invoices"), Pools = [] },
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
            {
                if (local)
                    c.For(db).OnThisHost().MaxConcurrent(ceiling).MaxStarts(1, TimeSpan.FromMinutes(2))
                        .WithPolicy("allocation", ceiling == 3 ? 2 : 1, "standard", new LocalPolicy(TimeSpan.FromMinutes(1)));
                else c.For(db).Distributed().MaxConcurrent(ceiling).MaxStarts(1, TimeSpan.FromMinutes(2));
            })
        };
        IHost Build(int ceiling) => new HostBuilder().ConfigureServices((_, services) =>
        {
            foreach (var descriptor in configure()) services.Add(descriptor);
            services.AddSingleton(step);
            services.AddOrcaCoreDurableEngine(Options(ceiling)).AddWorkflow(definition);
            services.AddOrcaCoreDurableEngine(Options(ceiling));
            Assert.Throws<InvalidOperationException>(() => services.AddOrcaCoreDurableEngine(Options(ceiling + 1)));
        }).Build();

        InstanceId waiting;
        DateTimeOffset due;
        using (var writer = Build(2))
        {
            await writer.StartAsync(token);
            var registry = writer.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var handle = registry.GetRequiredHandle(definition.Reference);
            var authority = (IInstanceAuthorityStore)writer.Services.GetRequiredService<IWorkflowEventStore>();
            var first = (await handle.StartOrGetAsync("a", StartIdempotencyKey.Create("first"), token)).GetHandleOrThrow();
            while ((await first.GetSnapshotAsync(token)).Status != WorkflowInstanceStatus.Completed)
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            waiting = (await handle.StartOrGetAsync("b", StartIdempotencyKey.Create("second"), token))
                .GetHandleOrThrow().InstanceId;
            while (true)
            {
                var parked = await authority.UpdateAuthorityAsync(waiting.Value,
                    (row, _) => row.OrdinaryWaits?.Values.SingleOrDefault(), token);
                if (parked is not null) { due = parked.Due; break; }
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            }
            Assert.Equal(1, step.Calls);
            await writer.StopAsync(token);
        }

        using (var incompatible = Build(3))
        {
            var failure = await Assert.ThrowsAsync<WorkflowDefinitionHostCompatibilityException>(
                () => incompatible.StartAsync(token));
            Assert.Equal(ExecutionResourceIssueReason.IncompatibleProfile,
                Assert.Single(Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(failure.Failure).Issues).Reason);
            Assert.Equal(1, step.Calls);
        }
        using var replacement = Build(local ? 4 : 2);
        var port = replacement.Services.GetRequiredService<IWorkflowEventStore>();
        var clock = ((IFencedTimerScheduler)port).InstanceAuthorityClock;
        var prior = clock.TestUtcNow;
        try
        {
            // A compatible replacement starts with fresh local counters.
            // Distributed history always remains in force through its own due time.
            if (!local) clock.TestUtcNow = () => due.AddSeconds(1);
            await replacement.StartAsync(token);
            await step.Second.Task.WaitAsync(token);
            var store = (IInstanceAuthorityStore)port;
            while (!await store.UpdateAuthorityAsync(waiting.Value, (row, _) => row.Terminal, token))
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            Assert.Null(await store.UpdateAuthorityAsync(waiting.Value, (row, _) => row.OrdinaryWaits, token));
            Assert.Equal(2, step.Calls);
            await replacement.StopAsync(token);
        }
        finally { clock.TestUtcNow = prior; }
    }

    private static async Task VerifyResourceWorkersAsync(IWorkflowEventStore store, IWorkflowEventStore peer,
        DbConnection? database, string prefix, CancellationToken token)
    {
        var db = ExecutionResourceName.Create("shared-db");
        var step = new OrdinarySave();
        using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        using var hub = new DurableFacadeNotificationHub();
        (DurableWorkflowDefinitionRegistry Registry, DurableWorkflowRuntime Runtime) Worker(
            IWorkflowEventStore port, int starts, string partition = "bookings", bool legacy = false,
            IWorkflowEventStore? dispatchPort = null)
        {
            var definitions = new DurableDefinitionRegistry(2, services,
                legacy ? new Dictionary<Type, int> { [typeof(OrdinarySave)] = 1 } : null)
            {
                Contracts = new DurableContractBindings((IWorkflowContractCatalog)port, []),
                Partition = partition,
                ExecutionResources = ExecutionResourceCatalog.Create(c =>
                    c.For(db).Distributed().MaxConcurrent(2).MaxStarts(starts, TimeSpan.FromMinutes(1))
                        .ForClass("low").MaxConcurrent(1))
            };
            var processor = new DurableCommandProcessor(new DurableCommandRuntime(dispatchPort ?? port, null) { Partition = partition })
                { Definitions = definitions, DeadlineClock = TimeProvider.System };
            var runtime = new DurableWorkflowRuntime(processor, definitions, TimeProvider.System,
                projectionStore: (IWorkflowProjectionStore)port);
            return (new DurableWorkflowDefinitionRegistry(runtime, (IWorkflowProjectionStore)port, port,
                processor, hub, TimeProvider.System), runtime);
        }
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<OrdinarySave>().UsingResource(db, "low").End().Build();
        var invalid = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<OrdinarySave>().UsingResource(ExecutionResourceName.Create("z"))
            .Then<OrdinarySave>().UsingResource(db, "unknown").Then<OrdinarySave>()
            .UsingResource(ExecutionResourceName.Create("a")).End().Build();
        var writer = Worker(store, 1);
        var staged = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() =>
            writer.Registry.InstallStagedBatch([new DurableStagedWorkflowDefinition<string>(definition),
                new DurableStagedWorkflowDefinition<string>(invalid)]));
        var issues = Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(staged.Failure).Issues;
        Assert.Equal(["a", db.Value, "z"], issues.Select(x => x.Resource.Value));
        Assert.Equal(ExecutionResourceIssueReason.UnknownClass, issues[1].Reason);
        Assert.Empty(writer.Runtime.Capabilities!.Executions);
        var handle = writer.Registry.Register(definition).GetHandleOrThrow();
        var rejected = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() =>
            writer.Registry.Register(invalid).GetHandleOrThrow());
        Assert.Equal(issues, Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(rejected.Failure).Issues);
        Assert.Same(handle, writer.Registry.GetRequiredHandle(definition.Reference));

        var competing = Worker(peer, 2);
        var other = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(x => x).Then<OrdinarySave>().UsingResource(db).End().Build();
        var conflict = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() =>
            competing.Registry.Register(other).GetHandleOrThrow());
        Assert.Equal(ExecutionResourceIssueReason.IncompatibleProfile,
            Assert.Single(Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(conflict.Failure).Issues).Reason);
        Assert.Empty(competing.Runtime.Capabilities!.Executions);
        Worker(peer, 2, "independent").Registry.Register(other).GetHandleOrThrow();
        var throttle = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() =>
            Worker(store, 1, legacy: true).Registry.Register(definition).GetHandleOrThrow());
        Assert.Equal(ExecutionResourceIssueReason.LegacyThrottleConflict,
            Assert.Single(Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(throttle.Failure).Issues).Reason);

        // Force two consecutive turn expirations at the provider election.
        // Keep the real instance, queue, append and recovery capabilities.
        var visits = new OrdinaryFaultStore { Inner = peer, ExpireVisits = 2 };
        var replacement = Worker(peer, 1, dispatchPort: visits);
        replacement.Registry.Register(definition).GetHandleOrThrow();
        writer.Registry.Register(other).GetHandleOrThrow();
        replacement.Registry.Register(other).GetHandleOrThrow();
        var selection = (IWorkerRecoverySelection)peer;
        var authority = (IInstanceAuthorityStore)peer;
        var clocks = new[] { store, peer }.Distinct().Select(x => ((IFencedTimerScheduler)x).InstanceAuthorityClock).ToArray();
        var saved = clocks.Select(c => c.TestUtcNow).ToArray();
        var now = await authority.UtcNowAsync(token);
        try
        {
            foreach (var clock in clocks) clock.TestUtcNow = () => now;
            async Task<InstanceId> Start(int key)
            {
                // Fresh unclassified jobs compete with older low-class jobs at each boundary.
                var target = key >= 10 ? other : definition;
                var started = await writer.Runtime.StartOrGetAsync<string, string>($"booking-{key}",
                    target.DefinitionId, target.DefinitionVersion, "book", token);
                await writer.Runtime.DriveAsync(started.InstanceId, DurableDriveMode.RequiredShared, token);
                return started.InstanceId;
            }
            await Start(0);
            var pending = new List<InstanceId>();
            for (var n = 1; n <= 4; n++) pending.Add(await Start(n));
            Assert.Equal(1, step.Calls);
            if (database is not null)
            {
                await using var damage = database.CreateCommand();
                damage.CommandText = $"""
                    insert into {prefix}orcacore_ordinary_waits(wait_id,instance_id,resource_key,class_key,class_limit,queue_seq,due_at)
                    select '{Guid.NewGuid():D}',instance_id,resource_key,class_key,class_limit,-1,due_at
                    from {prefix}orcacore_ordinary_waits where instance_id='{pending[0].Value:D}'
                    """;
                Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
            }
            async Task AdvanceHeadAsync(InstanceId id)
            {
                var before = step.Calls;
                var head = await authority.UpdateAuthorityAsync(id.Value,
                    (row, _) => Assert.Single(row.OrdinaryWaits!.Values), token);
                for (var visit = 0; visit < 5; visit++)
                {
                    // Isolate ordering from the shared-turn post-commit veto,
                    // exercised separately by CommittedStartOutlivesSharedTurn.
                    var mode = visits.ExpireVisits > 0 ? DurableDriveMode.RequiredShared : DurableDriveMode.Required;
                    var result = await replacement.Runtime.DriveAsync(id, mode, token);
                    if (result.Outcome != DurableSegmentOutcome.Suspended && step.Calls != before) break;

                    // Retry only a proven, uncharged, immediately discoverable yield.
                    // Retain the original occurrence and priority at the same store time.
                    var row = await authority.UpdateAuthorityAsync(id.Value, (current, _) => current, token);
                    Assert.True(result.Outcome == DurableSegmentOutcome.Suspended,
                        $"Turn {visit} ended {result.Outcome} with {row.Activity.Count} dispatches, " +
                        $"{row.OrdinaryWaits?.Count ?? 0} waits and no body entry.");
                    var wait = Assert.Single(row.OrdinaryWaits!.Values);
                    Assert.Equal((head.Id, head.Sequence), (wait.Id, wait.Sequence));
                    Assert.Equal(OrdinaryBlock.Visit, wait.Reason);
                    Assert.Equal(now, wait.Due);
                    Assert.Empty(row.Activity);
                    Assert.Equal(before, step.Calls);
                    Assert.Contains(id.Value, await selection.DiscoverEligibleAsync(
                        replacement.Runtime.Capabilities!, 20, token));
                }
                Assert.Equal(before + 1, step.Calls);
            }

            for (var page = 0; page < 4; page++)
            {
                now = now.AddMinutes(1);
                var next = pending[page];
                Assert.DoesNotContain(next.Value, await selection.DiscoverEligibleAsync(
                    competing.Runtime.Capabilities!, 20, token));
                var seen = new HashSet<Guid>();
                Guid? cursor = null;
                while (true)
                {
                    var ids = await selection.DiscoverEligibleAsync(replacement.Runtime.Capabilities!, 2, token, cursor);
                    if (ids.Count == 0) break;
                    foreach (var id in ids) Assert.True(seen.Add(id));
                    cursor = ids[^1];
                }
                Assert.Contains(next.Value, seen);
                var late = await Start(10 + page);
                Assert.Equal(page + 1, step.Calls);
                await AdvanceHeadAsync(next);
                Assert.Equal(page + 2, step.Calls);
                Assert.Null(await authority.UpdateAuthorityAsync(next.Value, (row, _) => row.OrdinaryWaits, token));
                pending.Add(late);
            }
            for (var n = 4; n < pending.Count; n++)
            {
                now = now.AddMinutes(1);
                await AdvanceHeadAsync(pending[n]);
            }
            Assert.Equal(0, visits.ExpireVisits);
            Assert.Equal(9, step.Calls);
            foreach (var id in pending)
                Assert.Null(await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.OrdinaryWaits, token));
            if (database is not null)
            {
                await using var check = database.CreateCommand();
                check.CommandText = $"""
                    select count(*) from {prefix}orcacore_ordinary_waits where instance_id='{pending[0].Value:D}'
                    """;
                Assert.Equal(0, Convert.ToInt32(await check.ExecuteScalarAsync(token)));
            }
        }
        finally
        {
            for (var n = 0; n < clocks.Length; n++) clocks[n].TestUtcNow = saved[n];
        }
    }

    // Cancellation, return and rechecks change waits of several instances at once.
    // No interleaving may deadlock or leave the next wait asleep.
    private static async Task VerifyWaitWritersAsync(IWorkflowEventStore left, IWorkflowEventStore right,
        DbConnection database, string prefix, CancellationToken token)
    {
        const int rounds = 4;
        const string partition = "ledger";
        IWorkflowEventStore[] stores = [left, right];
        var turn = 0;
        var started = new System.Collections.Concurrent.ConcurrentBag<Member>();
        IWorkflowEventStore Next() => stores[Interlocked.Increment(ref turn) % stores.Length];

        OrdinaryPolicy Policy(string name, string[] classes, string? @class) =>
            new(name, 1, null, TimeSpan.Zero, false, @class, null, "v1")
            {
                QueueClasses = string.Join(',', classes.Select(x => Convert.ToHexString(OrdinaryWait.ClassKey(x))))
            };

        async Task<Member> StartAsync()
        {
            var id = InstanceId.Parse(Guid.NewGuid().ToString());
            var member = new Member(id, Assert.IsType<ExecutionGrant>(await ((IInstanceAuthorityStore)Next()).UpdateAuthorityAsync(id.Value,
                (row, time) => row.Take(Guid.NewGuid(), partition, time, InstanceControl.None), token)));
            started.Add(member);
            return member;
        }

        // The occurrence and the wait stay the same on a recheck, as they do in the driver.
        async Task<Guid?> RequestAsync(Member member, OrdinaryPolicy policy, Guid? resumed = null)
        {
            var version = member.Version;
            var dispatch = new PhysicalDispatch(Guid.NewGuid(), member.Grant, 0, policy.Name, 1, false);
            var checkpoint = new CheckpointWrite(member.Id, new StreamVersion(version + 1),
                "application/orcacore-certification", [1]);
            var wait = resumed ?? dispatch.Id;
            var appended = await Next().AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(member.Id), ExpectedVersion = new StreamVersion(version), Owner = member.Grant,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = member.Id,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = DateTimeOffset.UnixEpoch,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }],
                OwnerCurrentAttempts = new Dictionary<string, AttemptPosition> { [policy.Name] = new(0, 1, null) },
                Ordinary = new OrdinaryAdmission(policy, partition, "branch/" + policy.Name, "save", dispatch),
                Parking = new OrdinaryParking(wait, checkpoint, new Dictionary<string, AttemptPosition>(), false),
                WaitIds = member.Waits.Where(x => x != wait).ToArray(),
                Checkpoint = checkpoint
            }, token);
            Assert.True(appended.IsSuccess, appended.IsSuccess ? null : appended.Error.ToString());
            member.Version++;
            if (appended.Value.Parked is not { } parked)
            {
                member.Dispatch = dispatch;
                return null;
            }
            if (resumed is null) member.Waits.Add(parked.Id);
            return parked.Id;
        }

        async Task<Guid> ParkAsync(Member member, OrdinaryPolicy policy) =>
            Assert.IsType<Guid>(await RequestAsync(member, policy));

        async Task<Member> HoldAsync(OrdinaryPolicy policy)
        {
            var holder = await StartAsync();
            Assert.Null(await RequestAsync(holder, policy));
            return holder;
        }

        async Task CancelAsync(Member member) =>
            Assert.NotNull(await ((IInstanceAuthorityStore)Next()).UpdateAuthorityAsync(member.Id.Value,
                (row, time) => row.Take(Guid.NewGuid(), partition, time, InstanceControl.Cancellation), token));

        async Task ReturnAsync(Member member) =>
            Assert.True(await ((IInstanceAuthorityStore)Next()).UpdateAuthorityAsync(member.Id.Value,
                (row, time) => row.RecordReturn(member.Dispatch!, time), token));

        async Task ScanAsync()
        {
            for (var n = 0; n < 4; n++)
                await ((IInstanceAuthorityStore)Next()).DiscoverExpiredAsync(50, token);
        }

        async Task RunAsync(string scenario, IEnumerable<Func<Task>> writers)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = writers.Append(ScanAsync).Append(ScanAsync).Select(async write =>
            {
                await gate.Task;
                try { await write(); return null; }
                catch (DbException error) { return error.Message; }
            }).ToArray();
            gate.SetResult();
            var errors = (await Task.WhenAll(running)).OfType<string>().ToArray();
            Assert.True(errors.Length == 0, $"{scenario}: {string.Join(" | ", errors)}");
        }

        async Task<bool> DueAsync(Guid wait)
        {
            await using var query = database.CreateCommand();
            query.CommandText = $"select due_at from {prefix}orcacore_ordinary_waits where wait_id='{wait:D}'";
            var due = await query.ExecuteScalarAsync(token);
            Assert.NotNull(due);
            var at = due is DateTime utc ? new DateTimeOffset(utc, TimeSpan.Zero) : (DateTimeOffset)due;
            return at <= await ((IInstanceAuthorityStore)left).UtcNowAsync(token);
        }

        async Task<string> PayloadAsync(Member member)
        {
            await using var query = database.CreateCommand();
            query.CommandText = $"select payload from {prefix}orcacore_instance_authority where instance_id='{member.Id.Value:D}'";
            return Assert.IsType<string>(await query.ExecuteScalarAsync(token));
        }
        async Task<(long Sequence, object Due)> IndexAsync(Guid wait)
        {
            await using var query = database.CreateCommand();
            query.CommandText = $"select queue_seq,due_at from {prefix}orcacore_ordinary_waits where wait_id='{wait:D}'";
            await using var reader = await query.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetInt64(0), reader.GetValue(1));
        }

        // Exercise two independent registrations on the same owner. Losing
        // one branch must not wake the successor on the surviving branch.
        async Task VerifyRetirementAsync(DateTimeOffset instant)
        {
            var first = Policy($"branch-{Guid.NewGuid():N}", [""], "");
            var second = Policy($"rollover-{Guid.NewGuid():N}", [""], "");
            var holders = new[] { await HoldAsync(first), await HoldAsync(second) };
            var member = await StartAsync();
            var waits = new[] { await ParkAsync(member, first), await ParkAsync(member, second) };
            var followers = new[]
            {
                await ParkAsync(await StartAsync(), first), await ParkAsync(await StartAsync(), second)
            };
            var retained = await IndexAsync(waits[1]);
            for (var n = 0; n < 2; n++)
            {
                var version = new StreamVersion(member.Version);
                var payload = await PayloadAsync(member);
                var wait = await IndexAsync(waits[n]);
                var follower = await IndexAsync(followers[n]);
                Assert.False(await DueAsync(followers[n]));
                WorkflowEvent transition = n == 0
                    ? new WorkflowStepCompletedEvent
                    {
                        InstanceId = member.Id, EventId = EventId.Create(Guid.NewGuid().ToString("N")),
                        CausationId = CausationId.New(), CommandId = CommandId.New(), OccurredAt = instant,
                        StepPath = "winning-branch"
                    }
                    : new WorkflowContinuedAsNewEvent
                    {
                        InstanceId = member.Id, EventId = EventId.Create(Guid.NewGuid().ToString("N")),
                        CausationId = CausationId.New(), CommandId = CommandId.New(), OccurredAt = instant,
                        PreviousStreamVersion = version, Generation = 1
                    };
                // Even a stale retained list must not carry a wait to a new generation.
                var batch = new ProviderCommitBatch
                {
                    StreamId = new(member.Id), ExpectedVersion = version, Owner = member.Grant,
                    Events = [transition], WaitIds = [waits[1]],
                    Checkpoint = new CheckpointWrite(member.Id, new StreamVersion(member.Version + 1),
                        "application/orcacore-certification", [1]) { ContinueAsNewGeneration = n }
                };
                foreach (var (op, target) in new[] { ("delete", waits[n]), ("update", followers[n]) })
                {
                    await FailOrdinaryWriteAsync(database, prefix, "ordinary_waits", op, $"wait_id='{target:D}'",
                        $"abort_retire_{n}_{op}", () => left.AppendAsync(batch, token), token);
                    Assert.Equal(payload, await PayloadAsync(member));
                    Assert.Equal(wait, await IndexAsync(waits[n]));
                    Assert.Equal(follower, await IndexAsync(followers[n]));
                    Assert.Equal(retained, await IndexAsync(waits[1]));
                    Assert.Equal(version, (await right.LoadCheckpointAsync(member.Id, token)).Value.StreamVersion);
                    Assert.Empty(await right.LoadTailAsync(batch.StreamId, version, token));
                }
                var result = await right.AppendAsync(batch, token);
                Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.ToString());
                member.Version++;
                Assert.True((await left.AppendAsync(batch, token)).IsFailure);
                Assert.True(await DueAsync(followers[n]));
                var remaining = await ((IInstanceAuthorityStore)left).UpdateAuthorityAsync(member.Id.Value,
                    (row, _) => row.OrdinaryWaits, token);
                if (n == 0)
                {
                    Assert.Equal(waits[1], Assert.Single(remaining!).Key);
                    Assert.Equal(retained, await IndexAsync(waits[1]));
                    Assert.False(await DueAsync(followers[1]));
                }
                else Assert.Null(remaining);
                await using var removed = database.CreateCommand();
                removed.CommandText = $"select count(*) from {prefix}orcacore_ordinary_waits where wait_id='{waits[n]:D}'";
                Assert.Equal(0, Convert.ToInt32(await removed.ExecuteScalarAsync(token), CultureInfo.InvariantCulture));
            }
            foreach (var holder in holders) await ReturnAsync(holder);
        }

        // Every abort must leave both the authoritative queue and the due
        // index exactly as they were, including the original FIFO positions.
        async Task VerifyWakeRollbackAsync()
        {
            var clocks = stores.Select(s => ((IFencedTimerScheduler)s).InstanceAuthorityClock).Distinct().ToArray();
            var prior = clocks.Select(clock => clock.TestUtcNow).ToArray();
            var instant = await ((IInstanceAuthorityStore)left).UtcNowAsync(token);
            foreach (var clock in clocks) clock.TestUtcNow = () => instant;
            try
            {
                var policy = Policy($"abort-{Guid.NewGuid():N}", [""], "");
                var owner = await HoldAsync(policy);
                var first = await StartAsync();
                var second = await StartAsync();
                var head = await ParkAsync(first, policy);
                var next = await ParkAsync(second, policy);
                var before = (await PayloadAsync(owner), await PayloadAsync(first), await PayloadAsync(second));
                var a = await IndexAsync(head);
                var b = await IndexAsync(next);
                Assert.True(a.Sequence < b.Sequence);
                Assert.False(await DueAsync(head));
                Assert.False(await DueAsync(next));
                async Task AbortAsync(string table, string op, string filter, string marker, Func<Task> write)
                {
                    await FailOrdinaryWriteAsync(database, prefix, table, op, filter, marker, write, token);
                    Assert.Equal(before, (await PayloadAsync(owner), await PayloadAsync(first), await PayloadAsync(second)));
                    Assert.Equal(a, await IndexAsync(head));
                    Assert.Equal(b, await IndexAsync(next));
                }
                await AbortAsync("instance_authority", "update", $"instance_id='{owner.Id.Value:D}'",
                    "abort_return_receipt", () => ReturnAsync(owner));
                await AbortAsync("ordinary_waits", "update", $"wait_id='{head:D}'",
                    "abort_return_wake", () => ReturnAsync(owner));
                await AbortAsync("instance_authority", "update", $"instance_id='{first.Id.Value:D}'",
                    "abort_cancellation", () => CancelAsync(first));
                await AbortAsync("ordinary_waits", "delete", $"wait_id='{head:D}'",
                    "abort_removal", () => CancelAsync(first));
                await AbortAsync("ordinary_waits", "update", $"wait_id='{next:D}'",
                    "abort_successor", () => CancelAsync(first));

                // Repeat both mutations successfully. An old control replay
                // cannot remove the other occurrence or refund the held slot.
                await CancelAsync(first);
                Assert.Null(await ((IInstanceAuthorityStore)Next()).UpdateAuthorityAsync(first.Id.Value,
                    (row, time) => row.Take(Guid.NewGuid(), partition, time, InstanceControl.Cancellation), token));
                Assert.True(await DueAsync(next));

                // A delayed stale index row may outlive either its wait or
                // the entire authority. It cannot be allowed to block a
                // current waiter, even if the repair transaction aborts.
                var liveIndex = await IndexAsync(next);
                var liveAuthority = await PayloadAsync(second);
                foreach (var stale in new[] { first.Id.Value, Guid.NewGuid() })
                {
                    await using var inject = database.CreateCommand();
                    inject.CommandText = $"""
                        insert into {prefix}orcacore_ordinary_waits
                            (wait_id,instance_id,resource_key,class_key,class_limit,queue_seq,due_at)
                        select '{head:D}','{stale:D}',resource_key,class_key,class_limit,{a.Sequence},due_at
                        from {prefix}orcacore_ordinary_waits where wait_id='{next:D}'
                        """;
                    Assert.Equal(1, await inject.ExecuteNonQueryAsync(token));
                    var ghost = await IndexAsync(head);
                    await FailOrdinaryWriteAsync(database, prefix, "ordinary_waits", "delete",
                        $"wait_id='{head:D}'", "abort_repair",
                        () => ((IInstanceAuthorityStore)left).DiscoverExpiredAsync(100, token).AsTask(), token);
                    Assert.Equal(ghost, await IndexAsync(head));
                    Assert.Equal(liveIndex, await IndexAsync(next));
                    var due = await ((IInstanceAuthorityStore)right).DiscoverExpiredAsync(100, token);
                    Assert.Contains(second.Id.Value, due);
                    Assert.DoesNotContain(stale, due);
                    await using var check = database.CreateCommand();
                    check.CommandText = $"select count(*) from {prefix}orcacore_ordinary_waits where wait_id='{head:D}'";
                    Assert.Equal(0, Convert.ToInt32(await check.ExecuteScalarAsync(token), CultureInfo.InvariantCulture));
                    Assert.Equal(liveIndex, await IndexAsync(next));
                    Assert.Equal(liveAuthority, await PayloadAsync(second));
                }
                Assert.Equal(next, await RequestAsync(second, policy, next));
                Assert.Equal(b.Sequence, (await IndexAsync(next)).Sequence);
                Assert.False(await DueAsync(next));
                await ReturnAsync(owner);
                Assert.True(await DueAsync(next));
                Assert.Null(await RequestAsync(second, policy, next));
                await ReturnAsync(second);
                await VerifyRetirementAsync(instant);
            }
            finally
            {
                for (var n = 0; n < clocks.Length; n++) clocks[n].TestUtcNow = prior[n];
            }
        }
        await VerifyWakeRollbackAsync();
        for (var round = 0; round < rounds; round++)
        {
            string Name(string scenario) => string.Create(CultureInfo.InvariantCulture, $"{scenario}-{round}-{Guid.NewGuid():N}");

            // One class: every removed wait is the head another writer wants to wake.
            var one = Policy(Name("one"), [""], "");
            var holder = await HoldAsync(one);
            var members = new List<Member>();
            for (var n = 0; n < 6; n++) members.Add(await StartAsync());
            foreach (var member in members) await ParkAsync(member, one);
            var survivor = await ParkAsync(await StartAsync(), one);
            Assert.False(await DueAsync(survivor), "The survivor was due before any writer ran.");
            await RunAsync("one class with a return",
                members.Select(member => (Func<Task>)(() => CancelAsync(member))).Append(() => ReturnAsync(holder)));
            Assert.True(await DueAsync(survivor), "one class with a return: lost wake");

            // Several classes: writers wake a set of heads, not only their own.
            string[] classes = ["a", "b", "c"];
            var name = Name("many");
            var many = classes.ToDictionary(x => x, x => Policy(name, classes, x));
            await HoldAsync(many["a"]);
            members.Clear();
            var survivors = new List<Guid>();
            foreach (var key in classes)
            {
                for (var n = 0; n < 2; n++)
                {
                    var member = await StartAsync();
                    await ParkAsync(member, many[key]);
                    members.Add(member);
                }
                survivors.Add(await ParkAsync(await StartAsync(), many[key]));
            }
            await RunAsync("several classes", members.Select(member => (Func<Task>)(() => CancelAsync(member))));
            foreach (var wait in survivors) Assert.True(await DueAsync(wait), "several classes: lost wake");

            // Two resources taken in opposite order by instances waiting on both.
            OrdinaryPolicy first = Policy(Name("first"), [""], ""), second = Policy(Name("second"), [""], "");
            await HoldAsync(first);
            await HoldAsync(second);
            members.Clear();
            for (var n = 0; n < 6; n++)
            {
                var member = await StartAsync();
                await ParkAsync(member, n % 2 == 0 ? first : second);
                await ParkAsync(member, n % 2 == 0 ? second : first);
                members.Add(member);
            }
            survivors = [await ParkAsync(await StartAsync(), first), await ParkAsync(await StartAsync(), second)];
            await RunAsync("two resources", members.Select(member => (Func<Task>)(() => CancelAsync(member))));
            foreach (var wait in survivors) Assert.True(await DueAsync(wait), "two resources: lost wake");

            // Unrelated resources share a table, never a decision.
            members.Clear();
            survivors.Clear();
            for (var n = 0; n < 6; n++)
            {
                var own = Policy(Name("own"), [""], "");
                await HoldAsync(own);
                var member = await StartAsync();
                await ParkAsync(member, own);
                members.Add(member);
                survivors.Add(await ParkAsync(await StartAsync(), own));
            }
            await RunAsync("unrelated resources", members.Select(member => (Func<Task>)(() => CancelAsync(member))));
            foreach (var wait in survivors) Assert.True(await DueAsync(wait), "unrelated resources: lost wake");

            // A recheck can commit its own later due time after reading a removed
            // predecessor. Its bounded recovery time covers that, so only progress is
            // required here.
            var again = Policy(Name("again"), [""], "");
            await HoldAsync(again);
            members.Clear();
            for (var n = 0; n < 6; n++)
            {
                var member = await StartAsync();
                await ParkAsync(member, again);
                members.Add(member);
            }
            await RunAsync("cancel with recheck", members.Select((member, n) => (Func<Task>)(() =>
                n % 2 == 0 ? CancelAsync(member) : RequestAsync(member, again, member.Waits[0]))));
        }

        // Leave no due wait behind. It would take a place in the pages later cases read.
        foreach (var member in started)
            await ((IInstanceAuthorityStore)left).UpdateAuthorityAsync(member.Id.Value,
                (row, time) => row.Take(Guid.NewGuid(), partition, time, InstanceControl.Cancellation), token);
        await using var remaining = database.CreateCommand();
        remaining.CommandText = $"select count(*) from {prefix}orcacore_ordinary_waits w where w.instance_id in " +
            $"({string.Join(',', started.Select(x => $"'{x.Id.Value:D}'"))})";
        Assert.Equal(0, Convert.ToInt32(await remaining.ExecuteScalarAsync(token), CultureInfo.InvariantCulture));
    }

    private sealed class Member(InstanceId id, ExecutionGrant grant)
    {
        internal InstanceId Id { get; } = id;
        internal ExecutionGrant Grant { get; } = grant;
        internal long Version { get; set; }
        internal List<Guid> Waits { get; } = [];
        internal PhysicalDispatch? Dispatch { get; set; }
    }
}


// The two recovery scans a worker runs, over one executable instance.
public static class RecoveryScanProbe
{
    public static Func<CancellationToken, Task<IReadOnlyList<Guid>>> Create(IServiceProvider services, bool eligible)
    {
        var store = services.GetRequiredService<IWorkflowEventStore>();
        if (!eligible)
        {
            var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
            return token => authority.DiscoverExpiredAsync(10, token).AsTask();
        }
        var worker = GroupedContinuationProbe.Request(services, "plan", 1, 0, 1, 1).Capabilities!;
        var selection = Assert.IsAssignableFrom<IWorkerRecoverySelection>(store);
        return token => selection.DiscoverEligibleAsync(worker, 10, token).AsTask();
    }

    public static async Task<IReadOnlyList<Func<Task<IReadOnlyList<Guid>>>>> PrepareAsync(IServiceProvider services,
        Guid instance, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(services.GetRequiredService<IWorkflowEventStore>());
        Assert.NotNull(await authority.UpdateAuthorityAsync(instance,
            (row, _) => row.Activation = new WorkerActivation("plan", "plan", []), token));
        var expired = Create(services, eligible: false);
        var eligible = Create(services, eligible: true);
        return [() => expired(token), () => eligible(token)];
    }
}
