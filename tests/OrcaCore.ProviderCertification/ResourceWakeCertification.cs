using OrcaCore.Engine.Durable.Aggregates;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceWakeCertification
{
    public enum Case { RearmDuplicateTransfersNextEvent, MatchedWakeTransfersToFreshPump, DeadlineWinsPreparedMatch, MatchBeforeDeadlineRecoveredAfter }
    public sealed class Schedules : TheoryData<Case> { public Schedules() { foreach (var value in Enum.GetValues<Case>()) Add(value); } }

    public static async Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token);
        await f.InitializeAsync(providerType);
        switch (schedule)
        {
            case Case.RearmDuplicateTransfersNextEvent: await RearmAsync(f, providerType); break;
            case Case.MatchedWakeTransfersToFreshPump: await ColdMatchAsync(f); break;
            case Case.DeadlineWinsPreparedMatch: await DeadlineFirstAsync(f, providerType); break;
            case Case.MatchBeforeDeadlineRecoveredAfter: await MatchBeforeDeadlineAsync(f); break;
            default: throw new ArgumentOutOfRangeException(nameof(schedule));
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddYears(60);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Body : IStep<int>
    {
        internal int Calls;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Return = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<StepContext<int>, CancellationToken, Task> AtEntry = null!;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Assert.True(Interlocked.Increment(ref Calls) == 1, "R04.OneControlledEntry: the selected occurrence enters once");
            await AtEntry(context, cancellationToken);
            Entered.TrySetResult();
            await Return.Task.WaitAsync(cancellationToken);
            return new StepResult.Completed();
        }
    }

    private sealed class Facts : IDurableResourceLeaseCertificationGate
    {
        internal readonly ConcurrentQueue<DurableResourceLeaseCommitBarrierFact> Rows = new();
        public ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken = default)
        { Rows.Enqueue(fact); return ValueTask.CompletedTask; }
    }

    private sealed class Fixture : IAsyncDisposable, IProviderCertificationFixture
    {
        private readonly Func<IServiceCollection> services;
        private readonly List<ServiceProvider> actors = [];
        internal readonly List<Task> Tasks = [];
        internal readonly List<Action> Finally = [];
        private readonly List<CancellationTokenSource> cancellations = [];
        internal readonly CancellationToken Ct;
        internal readonly Clock Clock = new();
        internal readonly Body Body = new();
        internal readonly Facts Facts = new();
        internal readonly ResourceGovernancePartitionId Partition = ResourceGovernancePartitionId.Create($"wake-{Guid.CreateVersion7():N}");
        internal readonly ServiceProvider Host;
        internal readonly DurableWorkflowDefinition<string> Definition;
        internal readonly ResourcePoolAcquireRequest Blocker = new(InstanceId.Parse(Guid.CreateVersion7().ToString()), "A", [new("X", 1), new("Y", 2)], DateTimeOffset.UnixEpoch.AddYears(60), null);
        internal InstanceId Instance = null!;
        internal DurableOwnedObligationState Lease = null!;
        internal DurableExecutionEnvelopeV2 InitialEnvelope = null!;
        internal CheckpointActiveWait Wait = null!;
        internal DateTimeOffset Deadline;
        internal ResourcePoolTicket[] Original = [];
        internal string? Operation;
        internal int Attempt;
        internal IResourcePoolStore Pools => Host.GetRequiredService<IResourcePoolStore>();
        internal IDurableResourceGovernanceStore Governance => Host.GetRequiredService<IDurableResourceGovernanceStore>();
        public IWorkflowEventStore EventStore => Host.GetRequiredService<IWorkflowEventStore>();
        public IWorkflowInboxStore InboxStore => Host.GetRequiredService<IWorkflowInboxStore>();
        public IWorkflowStartIdempotencyStore StartIdempotencyStore => Host.GetRequiredService<IWorkflowStartIdempotencyStore>();
        public IWorkflowOutboxStore OutboxStore => Host.GetRequiredService<IWorkflowOutboxStore>();
        public IWorkflowProjectionStore ProjectionStore => Host.GetRequiredService<IWorkflowProjectionStore>();

        internal Fixture(Func<IServiceCollection> services, CancellationToken ct)
        {
            this.services = services; Ct = ct;
            var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => 0);
            builder.CompleteWithin(TimeSpan.FromMinutes(10));
            Definition = builder.AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")),
                ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2)), body => body.Then<Body>()).End().Build();
            Host = Actor();
            Body.AtEntry = async (context, token) =>
            {
                var checkpoint = await CheckpointAsync();
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                Assert.Equal(Deadline, envelope.WorkflowDeadline);
                var fiber = Assert.Single(envelope.Fibers, fiber => fiber.AttemptInFlight);
                Operation = context.Execution.OperationId.ToString(); Attempt = context.Execution.AttemptNumber;
                Assert.Equal(Operation, fiber.LogicalOperationKey); Assert.Equal(1, Attempt); Assert.Equal(Attempt, fiber.RetryAttempt);
                Assert.Equal(Lease.ProtectionToken, context.ResourceLease!.ProtectionToken.Value);
                var head = await Governance.LoadLatestAsync(Partition, token);
                using var raw = JsonDocument.Parse(head.Record!.Payload);
                var receipt = Assert.Single(raw.RootElement.GetProperty("State").GetProperty("OwnershipConfirmations").EnumerateArray(),
                    row => row.GetProperty("ProtectionToken").GetString() == Lease.ProtectionToken);
                Assert.True(Facts.Rows.Any(row => row.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed && row.InstanceId.Equals(Instance)),
                    "R04.ConfirmationBeforeBody: actual B4 precedes controlled entry");
                var b4 = Facts.Rows.First(row => row.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed);
                Assert.Equal(Partition, b4.PartitionId); Assert.Equal(Instance, b4.InstanceId);
                Assert.Equal(InitialEnvelope.ContinueAsNewGeneration, b4.Generation);
                Assert.Equal(Lease.ObligationId, b4.ObligationId); Assert.Equal(Lease.HolderKey, receipt.GetProperty("HolderKey").GetString());
                Assert.Equal(Lease.FiberId, b4.FiberOccurrence); Assert.Equal(Lease.ScopeId ?? "root", b4.ScopeOccurrence);
                Assert.Equal(Lease.ProtectionToken, b4.LeaseProtectionToken.Value);
                Assert.Equal(Instance, InstanceId.Parse(receipt.GetProperty("InstanceId").GetString()!));
                Assert.Equal(b4.Generation, receipt.GetProperty("Generation").GetInt32());
                Assert.Equal(b4.ObligationId, receipt.GetProperty("ObligationId").GetString());
                Assert.Equal(b4.FiberOccurrence, receipt.GetProperty("FiberOccurrence").GetString());
                Assert.Equal(b4.ScopeOccurrence, receipt.GetProperty("ScopeOccurrence").GetString());
                Assert.Equal(b4.WorkflowVersion, receipt.GetProperty("WorkflowVersion").GetInt64());
                Assert.Equal(b4.GovernanceVersion, receipt.GetProperty("GovernanceVersion").GetInt64());
                Assert.Equal(head.Version, b4.GovernanceVersion); Assert.True(b4.WorkflowVersion <= checkpoint.StreamVersion.Value);
                Assert.Equal(Original.Select(ticket => (ticket.TicketId.ToString("N"), ticket.PoolName, ticket.Count, ticket.ProviderGeneration, ticket.ReviewDeadline, ticket.ReviewMarked)),
                    receipt.GetProperty("Tickets").EnumerateArray().OrderBy(row => row.GetProperty("PoolName").GetString()).Select(row =>
                        (row.GetProperty("TicketId").GetString()!, row.GetProperty("PoolName").GetString()!, row.GetProperty("Units").GetInt32(), row.GetProperty("ProviderGeneration").GetInt64(), (DateTimeOffset?)row.GetProperty("ReviewDeadline").GetDateTimeOffset(), row.GetProperty("ReviewMarked").GetBoolean())));
                Assert.Equal(Original.Select(ticket => (ticket.TicketId.ToString("N"), ticket.PoolName, ticket.Count, ticket.ProviderGeneration, ticket.ReviewDeadline, ticket.ReviewMarked)),
                    b4.Tickets.Select(ticket => (ticket.TicketId, ticket.Pool.Value, ticket.Units, ticket.ProviderGeneration, (DateTimeOffset?)ticket.ReviewDeadline, ticket.ReviewMarked)));
                Assert.Equal(Original, await TicketsAsync());
                Assert.Equal(Original, checkpoint.RuntimeState.ActiveResourceTickets.OrderBy(ticket => ticket.PoolName));
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "first-physical-entry",
                    operation = Operation, attempt = Attempt, b4, receipt = receipt.Clone(), activeTickets = checkpoint.RuntimeState.ActiveResourceTickets }));
            };
        }

        internal ServiceProvider Actor(Port? port = null, bool ingressOnly = false)
        {
            var collection = services().AddSingleton<TimeProvider>(Clock).AddSingleton(Body)
                .AddSingleton<IDurableResourceLeaseCertificationGate>(Facts);
            if (port is not null) collection.AddSingleton<IWorkflowEventStore>(port).AddSingleton<IWorkflowInboxStore>(port);
            collection.AddOrcaCoreEventReader(
                WorkflowEventContract.Create(EventName.Create("ResourcePoolGranted"), EventContractVersion.Initial));
            if (ingressOnly) collection.AddOrcaCoreDurableEventIngress();
            else collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new DurableResourcePoolOptions { PartitionId = Partition, Pools =
                    [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1)),
                     DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(1))] }
            }).AddWorkflow(Definition);
            var actor = collection.BuildServiceProvider();
            actors.Add(actor);
            EventStoreCertificationTests.SetClaimClock(actor.GetRequiredService<IWorkflowOutboxStore>(), () => Clock.Now);
            return actor;
        }
        internal DurableWorkflowRuntime Runtime(ServiceProvider host, Port? port = null)
        {
            if (port is not null) Assert.Same(port, host.GetRequiredService<IWorkflowEventStore>());
            var runtime = host.GetRequiredService<DurableWorkflowRuntime>();
            runtime.EnsureCatalogInstalled();
            return runtime;
        }
        internal async Task InitializeAsync(Type? providerType)
        {
            if (providerType is not null) await Host.GetServices<IHostedService>().Single(service => service.GetType().Assembly == providerType.Assembly).StartAsync(Ct);
            await Pools.GetPoolAsync("X", Ct);
            var prior = Blocker with { HolderKey = "prior", Requirements = [new("X", 1)] };
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await Pools.AcquireAsync(prior, Ct)).Status);
            await Pools.ReleaseAsync(new(prior.HolderInstanceId, prior.HolderKey, Clock.Now), Ct);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await Pools.AcquireAsync(Blocker, Ct)).Status);
            var started = await Runtime(Host).StartOrGetAsync<string, int>(Partition.Value, Definition.DefinitionId, Definition.DefinitionVersion, "input", Ct);
            Instance = started.InstanceId;
            var checkpoint = await CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload); InitialEnvelope = envelope;
            Lease = Assert.Single(envelope.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
            Assert.Equal("Queued", Lease.LeasePhase); Wait = Assert.Single(checkpoint.RuntimeState.ActiveWaits);
            Assert.Equal(Lease.ObligationId, Wait.WaitId.ToString()); Assert.Equal("ResourcePoolGranted", Wait.EventName);
            Assert.Null(Wait.TimeoutTimerId); Assert.Equal(0, Body.Calls);
            Deadline = envelope.WorkflowDeadline!.Value; Assert.Equal(Clock.Now.AddMinutes(10), Deadline);
            await DrainEarlierSignalsAsync();
        }
        internal Task<CheckpointWrite> CheckpointAsync() => ReadCheckpointAsync();
        private async Task<CheckpointWrite> ReadCheckpointAsync() => (await EventStore.LoadCheckpointAsync(Instance, Ct)).Value;
        internal async Task<StreamVersion> VersionAsync() => (await new DurableAggregateLoader(EventStore).LoadAsync(Instance, Ct)).StreamVersion;
        internal Task<IReadOnlyList<WorkflowEvent>> HistoryAsync() => EventStore.LoadTailAsync(new(Instance), StreamVersion.Empty, Ct);
        internal Task<InboxMatchSnapshot> MatchSnapshotAsync() => InboxStore.GetMatchSnapshotAsync(new(Instance, Definition.DefinitionId,
            EventName.Create("ResourcePoolGranted"), EventContractVersion.Initial, CorrelationId.Create(Lease.HolderKey!)), Ct);
        internal async Task<ResourcePoolTicket[]> TicketsAsync() => (await Pools.ListPoolsAsync(Ct)).SelectMany(pool => pool.HeldTickets).Where(ticket => ticket.HolderInstanceId.Equals(Instance)).OrderBy(ticket => ticket.PoolName).ToArray();
        internal async Task PromoteAsync()
        {
            await Pools.ReleaseAsync(new(Blocker.HolderInstanceId, Blocker.HolderKey, Clock.Now), Ct);
            Original = await TicketsAsync(); Assert.Equal(2, Original.Length); Assert.Equal(new[] {1, 2}, Original.Select(ticket => ticket.Count));
            Assert.NotEqual(Original[0].ProviderGeneration, Original[1].ProviderGeneration);
            Assert.Equal(Lease.HolderKey, Original[0].HolderKey); Assert.Equal(Lease.HolderKey, Original[1].HolderKey);
        }
        internal WorkflowInboundEvent Event(string name, bool correlation = false, string? key = null) => WorkflowInboundEvent.Create(
            WorkflowEventContract.Create(EventName.Create("ResourcePoolGranted"), EventContractVersion.Initial), EventId.Create(Partition.Value + "-" + name),
            CorrelationId.Create(key ?? Lease.HolderKey!), null, Clock.Now,
            correlation ? new WorkflowEventRoute.Correlation(Definition.DefinitionId) : new WorkflowEventRoute.Direct(Instance));
        internal async Task DrainEarlierSignalsAsync()
        {
            // Explicit fixture preparation, after independently observing the blocked
            // checkpoint. It grants no continuation-execution credit.
            var request = new OutboxClaimRequest(1, Clock.Now, TimeSpan.FromMinutes(1))
            {
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
                Capabilities = Runtime(Host).Capabilities
            };
            while (await OutboxStore.ClaimAsync(request, Ct) is { Count: > 0 } claims)
            {
                var row = Assert.Single(claims);
                Assert.Equal(Instance, DurableContinuationSignal.Deserialize(row.Payload).InstanceId);
                Assert.True(await OutboxStore.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Dispatched, Ct));
                Assert.Equal(OutboxRecordState.Dispatched, (await OutboxStore.GetStateAsync(row.OutboxRecordId, Ct)).Value);
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "fixture-preparation-only",
                    instance = Instance.ToString(), id = row.OutboxRecordId.ToString(), attempt = row.DispatchAttempt, state = "Dispatched" }));
            }
        }
        internal async Task AssertPendingAsync(WorkflowInboundEvent inbound, ProviderCommitBatch batch)
        {
            var matched = Assert.Single(batch.Events.OfType<WorkflowWaitMatchedEvent>());
            Assert.Equal(inbound.EventId, matched.MatchedEventId); Assert.Equal(Wait.WaitId, matched.WaitId);
            Assert.Equal(Instance, batch.StreamId.InstanceId);
            var transition = Assert.Single(batch.InboxOperations);
            Assert.Equal(inbound.EventId, transition.EventId); Assert.Equal(InboxRecordState.Received, transition.ExpectedState);
            Assert.Equal(InboxRecordState.Applied, transition.State); Assert.Equal(Instance, transition.TargetInstanceId);
            Assert.NotEmpty(batch.InboxRouteMutations);
            var checkpoint = await CheckpointAsync();
            var aggregate = await new DurableAggregateLoader(EventStore).LoadAsync(Instance, Ct);
            var pending = Assert.Single(aggregate.WaitState.PendingResumes);
            Assert.Equal(inbound.EventId, pending.MatchedEventId); Assert.Equal(Wait.WaitId, pending.WaitId);
            Assert.Equal(Wait.FiberId, pending.FiberId); Assert.Equal(Wait.ScopeId, pending.ScopeId);
            Assert.Empty(checkpoint.RuntimeState.ActiveResourceTickets); Assert.Equal(0, Body.Calls);
            var record = (await InboxStore.GetByEventIdAsync(inbound.EventId, Ct)).Value;
            Assert.Equal(InboxRecordState.Applied, record.State); Assert.Equal(Instance, record.InstanceId); Assert.Equal(inbound.EventId, record.EventId);
            Assert.Equal(DurableInboundEventNormalizer.Normalize(inbound).Fingerprint, record.EnvelopeFingerprint);
            Assert.Empty((await HistoryAsync()).OfType<WorkflowResourcePoolAcquiredEvent>());
            Assert.DoesNotContain(Facts.Rows, row => row.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed);
            Assert.DoesNotContain(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers, fiber => fiber.AttemptInFlight);
            Assert.True(batch.OutboxRecords.Count(row => row.Kind == OutboxKinds.Continue) == 1,
                "R04.MatchPublishesContinue: the actual match decision must publish one Continue");
            var signal = Assert.Single(batch.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
            Assert.True((await OutboxStore.GetStateAsync(signal.OutboxRecordId, Ct)).HasValue,
                "R04.MatchPublishesContinue: the actual committed match owns a durable signal");
            Assert.Equal(OutboxRecordState.Pending, (await OutboxStore.GetStateAsync(signal.OutboxRecordId, Ct)).Value);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "matched-inbox-and-pending-signal",
                inbox = record, transition, routes = batch.InboxRouteMutations, signal = signal.OutboxRecordId.ToString() }));
        }
        internal Task<int> PumpAsync(OutboxProbe outbox, Port port)
        {
            var actor = Actor(port); var runtime = Runtime(actor, port);
            return new DurableContinuationPump(outbox, runtime, actor.GetRequiredService<DurableCommandProcessor>(), Clock, inboxStore: InboxStore)
                .PumpOnceAsync(new(1000, Clock.Now, TimeSpan.FromMinutes(1)), Ct);
        }
        internal CancellationTokenSource Cancellation()
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(Ct); cancellations.Add(source); return source;
        }
        internal async Task ObserveAsync(string phase)
        {
            var checkpoint = await CheckpointAsync(); var governance = await Governance.LoadLatestAsync(Partition, Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase, pid = Environment.ProcessId,
                instance = Instance.ToString(), W = (await VersionAsync()).Value, checkpointW = checkpoint.StreamVersion.Value, G = governance.Version,
                workflow = Encoding.UTF8.GetString(checkpoint.Payload), governance = Encoding.UTF8.GetString(governance.Record!.Payload.Span),
                history = (await HistoryAsync()).Select(row => new { type = row.GetType().Name, id = row.EventId.ToString(), command = row.CommandId.ToString() }) }));
        }
        public async ValueTask DisposeAsync()
        {
            Body.Return.TrySetResult(); foreach (var source in cancellations) source.Cancel(); foreach (var action in Finally) action();
            foreach (var task in Tasks) { try { await task; } catch (Exception) { } }
            foreach (var source in cancellations) source.Dispose();
            foreach (var actor in actors.AsEnumerable().Reverse()) await actor.DisposeAsync();
        }
    }
}
