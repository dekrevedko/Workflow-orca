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

    public static async Task VerifyHostedResourcesAsync(Func<IServiceCollection> configure, CancellationToken token)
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
                c.For(db).Distributed().MaxConcurrent(ceiling).MaxStarts(1, TimeSpan.FromMinutes(2)))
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
        using var replacement = Build(2);
        var port = replacement.Services.GetRequiredService<IWorkflowEventStore>();
        var clock = ((IFencedTimerScheduler)port).InstanceAuthorityClock;
        var prior = clock.TestUtcNow;
        try
        {
            clock.TestUtcNow = () => due.AddSeconds(1);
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
            IWorkflowEventStore port, int starts, string partition = "bookings", bool legacy = false)
        {
            var definitions = new DurableDefinitionRegistry(2, services,
                legacy ? new Dictionary<Type, int> { [typeof(OrdinarySave)] = 1 } : null)
            {
                Contracts = new DurableContractBindings((IWorkflowContractCatalog)port, []),
                Partition = partition,
                DistributedResources = ExecutionResourceCatalog.Create(c =>
                    c.For(db).Distributed().MaxConcurrent(2).MaxStarts(starts, TimeSpan.FromMinutes(1))
                        .ForClass("low").MaxConcurrent(1))
            };
            var processor = new DurableCommandProcessor(new DurableCommandRuntime(port, null) { Partition = partition })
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

        var replacement = Worker(peer, 1);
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
                var result = await replacement.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
                if (result.Outcome == DurableSegmentOutcome.Suspended)
                {
                    // A busy store can exhaust the shared turn before the grant.
                    // Only an immediately due Visit can take another turn here.
                    var row = await authority.UpdateAuthorityAsync(id.Value, (current, _) => current, token);
                    var wait = Assert.Single(row.OrdinaryWaits!.Values);
                    Assert.Equal(OrdinaryBlock.Visit, wait.Reason);
                    Assert.Equal(now, wait.Due);
                    Assert.Empty(row.Activity);
                    Assert.Equal(before, step.Calls);
                    Assert.Contains(id.Value, await selection.DiscoverEligibleAsync(
                        replacement.Runtime.Capabilities!, 20, token));
                    await replacement.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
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
}
