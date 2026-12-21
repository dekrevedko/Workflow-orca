using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Tests;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    public enum Case
    {
        PendingCut, ReservationCut, ActivationCut, ConfirmationCut,
        DirectAdoptionAfterDrift, PromotionAdoptionAfterDrift, ActualAdmissionCheckpoint,
        ConcurrentConfirmation, OwnerChangesBeforeConfirmation, JournalMovesBeforeConfirmation, GovernanceChangesBeforeConfirmation,
        MissingSecondTicket, ReplacedSecondTicket, PartialLexicalCache,
        LegacyJournalledActivation, LegacyHeld, LegacyAttemptInFlight,
        NullReservationProof, NullConfirmationProof, FutureOrigin, FutureConfirmation,
        ReviewMarkReplay, PreActivationClosure, StopReceiptGap,
        WrongRequestUnits, WrongRequestFiber, WrongReplaySubset, LegacyJournalWithReview,
        StableTokenMismatch, PreJournalMissingSecond, PreJournalReplacedSecond, PreJournalMissingAll,
        CorruptOriginAtReplay, FutureOriginAtReplay, PartialCacheMissingSecond, PromotionCutIsolation, TwoSiblingActivations, ActivationCasLoser, LegacyHeldObserved, PromotedPartialDamage
    }
    public sealed class Schedules : TheoryData<Case>
    {
        public Schedules() { foreach (var value in Enum.GetValues<Case>()) Add(value); }
    }

    public static async Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        await using var f = new Fixture(services, deadline.Token);
        await f.InitializeAsync(providerType);
        if (schedule == Case.TwoSiblingActivations) { await TwoSiblingActivationsAsync(f); return; }
        var stop = schedule switch
        {
            Case.PendingCut or Case.ActualAdmissionCheckpoint or Case.PromotionAdoptionAfterDrift or
                Case.WrongRequestUnits or Case.WrongRequestFiber or Case.PromotionCutIsolation or Case.PromotedPartialDamage => DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted,
            Case.ReservationCut or Case.DirectAdoptionAfterDrift or Case.PreActivationClosure or
                Case.PreJournalMissingSecond or Case.PreJournalReplacedSecond or Case.PreJournalMissingAll or
                Case.CorruptOriginAtReplay or Case.FutureOriginAtReplay => DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted,
            Case.ConfirmationCut or Case.ReviewMarkReplay or Case.StopReceiptGap or Case.PartialLexicalCache or
                Case.FutureConfirmation or Case.WrongReplaySubset or Case.PartialCacheMissingSecond => DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed,
            _ => DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted
        };
        var gate = new Capture(stop, f);
        var journalGap = schedule is Case.LegacyJournalledActivation or Case.LegacyJournalWithReview or Case.StableTokenMismatch or Case.ActivationCasLoser;
        IWorkflowEventStore? observed = journalGap ? new DagEventStoreProbe { Inner = f.Events, AfterAppend = batch =>
        { if (batch.Events.OfType<WorkflowResourcePoolAcquiredEvent>().Any()) throw new Cut(); } } : null;
        if (journalGap) gate.Stop = null;
        await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, gate, observed).StartOrGetAsync<string, int>(f.Partition.Value + "-owner",
            f.Definition.DefinitionId, f.Definition.DefinitionVersion, "start", f.Ct));
        await f.BindAsync(gate.Facts[0]);
        Assert.Equal(0, f.Body.Calls);
        if (schedule is Case.PendingCut or Case.ReservationCut or Case.ActivationCut or Case.ConfirmationCut)
            AssertCuts(f, gate, stop);
        if (await RunSpecialAsync(f, gate, schedule)) return;
        await f.CompleteAsync(schedule == Case.LegacyAttemptInFlight);
    }

    private static void AssertCuts(Fixture f, Capture gate, DurableResourceLeaseCommitBarrier stop)
    {
        Assert.Equal(Enum.GetValues<DurableResourceLeaseCommitBarrier>().Take((int)stop + 1), gate.Facts.Select(x => x.Barrier));
        foreach (var observation in gate.Observations)
        {
            var fact = observation.Fact;
            Assert.Equal(f.Partition, fact.PartitionId);
            Assert.Equal(observation.Head.Version, fact.GovernanceVersion);
            Assert.Equal(observation.Checkpoint.StreamVersion.Value, fact.WorkflowVersion);
            var ownerEnvelope = DurableExecutionEnvelopeV2.Deserialize(observation.Checkpoint.Payload);
            var obligation = Assert.Single(ownerEnvelope.OwnedObligations);
            Assert.Equal(ownerEnvelope.InstanceId, fact.InstanceId);
            Assert.Equal(ownerEnvelope.ContinueAsNewGeneration, fact.Generation);
            Assert.Equal(obligation.ObligationId, fact.ObligationId); Assert.Equal(obligation.FiberId, fact.FiberOccurrence);
            Assert.Equal(obligation.ScopeId ?? "root", fact.ScopeOccurrence); Assert.Equal(obligation.ProtectionToken, fact.LeaseProtectionToken.Value);
            Assert.Equal(fact.Barrier is DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted or DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed
                ? "Held" : "Queued", obligation.LeasePhase);
            Assert.Equal(fact.Barrier is DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted or DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed
                ? 2 : 0, observation.Checkpoint.RuntimeState.ActiveResourceTickets.Count);
            Assert.Equal(0, observation.BodyEntries);
            using var raw = JsonDocument.Parse(observation.Head.Record!.Payload);
            var state = raw.RootElement.GetProperty("State");
            Assert.Equal(fact.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed ? 1 : 0,
                state.GetProperty("OwnershipConfirmations").GetArrayLength());
            if (fact.Barrier == DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted)
            {
                Assert.Empty(fact.Tickets);
                Assert.Equal(observation.Head.Version, fact.GovernanceVersion);
                Assert.Equal(observation.Checkpoint.StreamVersion.Value, fact.WorkflowVersion);
                continue;
            }
            var actualTickets = state.GetProperty("Tickets").EnumerateArray().OrderBy(t => t.GetProperty("PoolName").GetString(), StringComparer.Ordinal).ToArray();
            Assert.Equal(2, actualTickets.Length);
            Assert.NotEqual(fact.Tickets[0].ProviderGeneration, fact.Tickets[1].ProviderGeneration);
            foreach (var ticket in actualTickets)
            {
                Assert.Equal(fact.InstanceId.ToString(), ticket.GetProperty("InstanceId").GetString());
                Assert.Equal(obligation.HolderKey, ticket.GetProperty("HolderKey").GetString());
                Assert.Equal(fact.LeaseProtectionToken.Value, ticket.GetProperty("ProtectionToken").GetString());
                Assert.Equal(fact.FiberOccurrence, ticket.GetProperty("FiberOccurrence").GetString());
            }
            Assert.Equal(actualTickets.Select(t => (t.GetProperty("TicketId").GetString(), t.GetProperty("PoolName").GetString(),
                t.GetProperty("Units").GetInt32(), t.GetProperty("ProviderGeneration").GetInt64(),
                t.GetProperty("ReviewDeadline").GetDateTimeOffset(), t.GetProperty("ReviewMarked").GetBoolean())),
                fact.Tickets.Select(t => ((string?)t.TicketId, (string?)t.Pool.Value, t.Units, t.ProviderGeneration, t.ReviewDeadline, t.ReviewMarked)));
            var proof = state.GetProperty(fact.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed
                ? "OwnershipConfirmations" : "ReservationProvenance")[0];
            Assert.Equal(proof.GetProperty("GovernanceVersion").GetInt64(), fact.GovernanceVersion);
            if (fact.Barrier == DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted)
                Assert.Equal(observation.Checkpoint.StreamVersion.Value, fact.WorkflowVersion);
            else Assert.Equal(proof.GetProperty("WorkflowVersion").GetInt64(), fact.WorkflowVersion);
            Assert.Equal(new[] { ("X", 1), ("Y", 2) }, fact.Tickets.Select(t => (t.Pool.Value, t.Units)));
            Assert.Equal(proof.GetProperty("Tickets").EnumerateArray().Select(t =>
                (t.GetProperty("TicketId").GetString(), t.GetProperty("PoolName").GetString(), t.GetProperty("Units").GetInt32(),
                    t.GetProperty("ProviderGeneration").GetInt64())),
                fact.Tickets.Select(t => ((string?)t.TicketId, (string?)t.Pool.Value, t.Units, t.ProviderGeneration)));
            Assert.True(fact.GovernanceVersion > fact.Tickets.Max(t => t.ProviderGeneration),
                "R03.CausalPositions: actual governance position must not come from ticket generation");
        }
        Assert.Equal(stop == DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted ? 0 : 2, f.Original.Length);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Func<IServiceCollection> services;
        internal readonly CancellationToken Ct;
        internal readonly ResourceGovernancePartitionId Partition = ResourceGovernancePartitionId.Create($"ownership-{Guid.CreateVersion7():N}");
        internal readonly Body Body = new();
        internal readonly ServiceProvider Host;
        internal readonly DurableWorkflowDefinition<string> Definition;
        internal IWorkflowEventStore Events => Host.GetRequiredService<IWorkflowEventStore>();
        internal IResourcePoolStore Pools => Host.GetRequiredService<IResourcePoolStore>();
        internal IDurableResourceGovernanceStore Governance => Host.GetRequiredService<IDurableResourceGovernanceStore>();
        internal IDurableResourcePoolManagement Management => Host.GetRequiredService<IDurableResourcePoolManagement>();
        internal IDurableResourceLeaseOwnershipStore Ownership => (IDurableResourceLeaseOwnershipStore)Pools;
        internal InstanceId Instance = null!;
        internal CheckpointWrite Checkpoint = null!;
        internal DurableExecutionEnvelopeV2 Envelope = null!;
        internal DurableOwnedObligationState Lease = null!;
        internal DurableResourceLeaseOwner Owner = null!;
        internal ResourcePoolAcquireRequest Request = null!;
        internal ResourcePoolTicket[] Original = [];
        internal Fixture(Func<IServiceCollection> services, CancellationToken ct)
        {
            this.services = services; Ct = ct; Host = Actor();
            Body.AtEntry = async (context, token) =>
            {
                using var raw = JsonDocument.Parse((await Governance.LoadLatestAsync(Partition, token)).Record!.Payload);
                var receipt = raw.RootElement.GetProperty("State").GetProperty("OwnershipConfirmations").EnumerateArray()
                    .SingleOrDefault(p => p.GetProperty("ProtectionToken").GetString() == context.ResourceLease!.ProtectionToken.Value);
                Assert.True(receipt.ValueKind == JsonValueKind.Object,
                    "R03.ReceiptAtPhysicalEntry: Null-gate execution and persisted redispatch require a real durable receipt");
                var checkpoint = (await Events.LoadCheckpointAsync(context.Execution.WorkflowInstanceId, token)).Value;
                Assert.True(receipt.GetProperty("WorkflowVersion").GetInt64() <= checkpoint.StreamVersion.Value);
                var held = checkpoint.RuntimeState.ActiveResourceTickets.Where(t => t.HolderKey == receipt.GetProperty("HolderKey").GetString()).OrderBy(t => t.PoolName).ToArray();
                Assert.Equal(receipt.GetProperty("Tickets").EnumerateArray().Select(t => (t.GetProperty("TicketId").GetString(),
                    t.GetProperty("PoolName").GetString(), t.GetProperty("Units").GetInt32(), t.GetProperty("ProviderGeneration").GetInt64())),
                    held.Select(t => ((string?)t.TicketId.ToString("N"), (string?)t.PoolName, t.Count, t.ProviderGeneration)));
                if (Body.ExpectedDeadline is { } expected)
                    Assert.Equal(expected, DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers.Single(f => f.AttemptInFlight).TimeoutDeadline);
            };
            Definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => 0)
                .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")),
                    ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2)), lease => lease.Then<Body>().WithStepTimeout(TimeSpan.FromMinutes(20))).End().Build();
        }
        internal ServiceProvider Actor(IDurableResourceGovernanceStore? governance = null,
            IDurableResourceLeaseCertificationGate? promotionGate = null)
        {
            var collection = services().AddSingleton(Body);
            if (governance is not null) collection.AddSingleton(governance);
            if (promotionGate is not null) collection.AddSingleton(promotionGate);
            collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new DurableResourcePoolOptions { PartitionId = Partition,
                    Pools = [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 2, TimeSpan.FromHours(1)),
                        DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(2))] }
            });
            return collection.BuildServiceProvider();
        }
        internal async Task InitializeAsync(Type? providerType)
        {
            if (providerType is not null)
                await Host.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(Ct);
            await Pools.GetPoolAsync("X", Ct);
            await Management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("prior-up"), Ct);
            await Management.ResizeAsync(ResourcePoolName.Create("X"), 2, ResourcePoolOperationId.Create("prior-down"), Ct);
            var prior = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "prior-X", [new("X", 1)], DateTimeOffset.UtcNow, null);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await Pools.AcquireAsync(prior, Ct)).Status);
            await Pools.ReleaseAsync(new(prior.HolderInstanceId, prior.HolderKey, DateTimeOffset.UtcNow), Ct);
        }
        internal DurableWorkflowRuntime Runtime(ServiceProvider actor, Capture? gate = null, IWorkflowEventStore? events = null, IDurableDriverObserver? observer = null)
        {
            var processor = new DurableCommandProcessor(events ?? Events, actor.GetRequiredService<IResourcePoolStore>())
                { LeaseCertificationGate = gate ?? (IDurableResourceLeaseCertificationGate)NullDurableResourceLeaseCertificationGate.Instance };
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(actor), TimeProvider.System, driverObserver: observer);
            runtime.RegisterDefinition(Definition); return runtime;
        }
        internal async Task BindAsync(DurableResourceLeaseCommitBarrierFact fact)
        {
            Instance = fact.InstanceId; Checkpoint = (await Events.LoadCheckpointAsync(Instance, Ct)).Value;
            Envelope = DurableExecutionEnvelopeV2.Deserialize(Checkpoint.Payload); Lease = Assert.Single(Envelope.OwnedObligations);
            Owner = new(Instance, fact.Generation, Lease.ObligationId, Lease.FiberId, Lease.ScopeId ?? "root", Lease.HolderKey!, Lease.ProtectionToken!);
            Request = new(Instance, Owner.HolderKey, [new("X", 1), new("Y", 2)], DateTimeOffset.UtcNow, null)
            { FiberId = new FiberId(Lease.FiberId), ScopeId = Lease.ScopeId is null ? null : new ScopeId(Lease.ScopeId), ProtectionToken = fact.LeaseProtectionToken };
            Original = await TicketsAsync();
        }
        internal async Task<ResourcePoolTicket[]> TicketsAsync() => (await Pools.ListPoolsAsync(Ct)).SelectMany(p => p.HeldTickets)
            .Where(t => t.HolderInstanceId.Equals(Instance)).OrderBy(t => t.PoolName, StringComparer.Ordinal).ToArray();
        internal async Task<int> ConfirmationCountAsync()
        {
            using var raw = JsonDocument.Parse((await Governance.LoadLatestAsync(Partition, Ct)).Record!.Payload);
            return raw.RootElement.GetProperty("State").TryGetProperty("OwnershipConfirmations", out var rows) ? rows.GetArrayLength() : 0;
        }
        internal async Task AdvanceOwnerAsync()
        {
            var current = (await Events.LoadCheckpointAsync(Instance, Ct)).Value;
            Assert.Equal(DurableCommandOutcome.Committed, (await new DurableCommandProcessor(Events, Pools).ProcessAsync(
                new DurableYieldCommand(CommandId.New(), Instance, DateTimeOffset.UtcNow, "independent-owner-progress",
                    DurableExecutionEnvelopeV2.Deserialize(current.Payload)) { ExpectedStreamVersion = current.StreamVersion }, Ct)).Outcome);
        }
        internal async Task RewriteOwnerAsync(DurableExecutionEnvelopeV2 updated)
        {
            var current = (await Events.LoadCheckpointAsync(Instance, Ct)).Value;
            Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(Events, new ProviderCommitBatch { StreamId = new(Instance), ExpectedVersion = current.StreamVersion,
                Checkpoint = current with { Payload = updated.Serialize() } }, Ct)).IsSuccess);
        }
        internal async Task CompleteAsync(bool conservativeInFlight = false)
        {
            await using var restarted = Actor();
            for (var turn = 0; turn < 12 && (await Events.LoadCheckpointAsync(Instance, Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
                await Runtime(restarted).DriveAsync(Instance, Ct);
            var final = (await Events.LoadCheckpointAsync(Instance, Ct)).Value;
            Assert.True(final.Status == WorkflowInstanceStatus.Completed, $"R03.RecoveryCompletes: {final.Status} {final.ErrorSummary}");
            Assert.True(Body.Calls == 1, "R03.ExactlyOneBody: recovery must enter the original body once");
            var history = await Events.LoadTailAsync(new(Instance), StreamVersion.Empty, Ct);
            var acquired = Assert.Single(history.OfType<WorkflowResourcePoolAcquiredEvent>());
            if (conservativeInFlight)
            {
                // R03's historical f0 evidence remains unchanged. The current successor
                // cannot infer pre-body freshness from a deliberately lost admission ack.
                var quarantined = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(final.Payload).OwnedObligations);
                Assert.True(quarantined.LeasePhase == "Quarantined",
                    "R03.LegacyInFlightKeepsAmbiguity: an old in-flight coordinate has no host-local acknowledged admission proof");
                Assert.Equal(Lease.ProtectionToken, quarantined.ProtectionToken); Assert.Equal(Original, await TicketsAsync());
                Assert.DoesNotContain(history, row => row is WorkflowResourcePoolReleasedEvent);
                // This controlled fixture cuts before the old body; its new synchronous
                // counter-only body has now returned through the awaited driver once.
                var token = LeaseProtectionToken.Parse(quarantined.ProtectionToken!);
                var confirmation = StopConfirmationId.Create("R05-legacy-body-joined");
                var beforeConfirmation = (await new DurableAggregateLoader(Events).LoadAsync(Instance, Ct)).StreamVersion;
                var recovery = Host.GetRequiredService<IDurableResourceLeaseRecovery>();
                Assert.Equal(OrcaCore.Runtime.Protocol.ResourceGovernance.ProtectedWorkStopConfirmationStatus.Released,
                    await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, Ct));
                Assert.Equal(Original, (await Pools.GetReleaseEvidenceAsync(token, Ct)).Value.ReleasedTickets.OrderBy(row => row.PoolName));
                var closedCheckpoint = (await Events.LoadCheckpointAsync(Instance, Ct)).Value;
                var closedLease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(closedCheckpoint.Payload).OwnedObligations);
                Assert.Equal("Released", closedLease.LeasePhase); Assert.Equal(confirmation.Value, closedLease.AcceptedConfirmationId);
                var closedW = (await new DurableAggregateLoader(Events).LoadAsync(Instance, Ct)).StreamVersion;
                Assert.True(closedW.Value > beforeConfirmation.Value);
                Assert.IsType<WorkflowExecutionPositionChangedEvent>(Assert.Single(await Events.LoadTailAsync(new(Instance), beforeConfirmation, Ct)));
                var closedG = await Governance.LoadLatestAsync(Partition, Ct);
                Assert.Equal(OrcaCore.Runtime.Protocol.ResourceGovernance.ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                    await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, Ct));
                Assert.Equal(closedW, (await new DurableAggregateLoader(Events).LoadAsync(Instance, Ct)).StreamVersion);
                AssertHead(closedG, await Governance.LoadLatestAsync(Partition, Ct), "R03.LegacyStopReplayReadOnly");
                Assert.Single(await Events.LoadTailAsync(new(Instance), beforeConfirmation, Ct));
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R05-legacy-full-stop-before-terminal-replay",
                    workflow = System.Text.Encoding.UTF8.GetString((await Events.LoadCheckpointAsync(Instance, Ct)).Value.Payload),
                    active = (await Events.LoadCheckpointAsync(Instance, Ct)).Value.RuntimeState.ActiveResourceTickets,
                    receipt = (await Pools.GetReleaseEvidenceAsync(token, Ct)).Value }));
                Assert.Equal(DurableSegmentOutcome.Terminal, (await Runtime(restarted).DriveAsync(Instance, Ct)).Outcome);
                Assert.Equal("Released", Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await Events.LoadCheckpointAsync(Instance, Ct)).Value.Payload).OwnedObligations).LeasePhase);
                history = await Events.LoadTailAsync(new(Instance), StreamVersion.Empty, Ct);
            }
            if (conservativeInFlight) Assert.Empty(history.OfType<WorkflowResourcePoolReleasedEvent>());
            else
            {
                var released = Assert.Single(history.OfType<WorkflowResourcePoolReleasedEvent>());
                Assert.Equal(acquired.Tickets.OrderBy(t => t.PoolName), released.Tickets.OrderBy(t => t.PoolName));
            }
            if (Original.Length != 0) Assert.Equal(Original.Select(t => t.TicketId), acquired.Tickets.OrderBy(t => t.PoolName).Select(t => t.TicketId));
            Assert.Empty((await Pools.ListPoolsAsync(Ct)).SelectMany(p => p.HeldTickets));
            Assert.Equal(0, await ConfirmationCountAsync());
            using (var raw = JsonDocument.Parse((await Governance.LoadLatestAsync(Partition, Ct)).Record!.Payload))
                Assert.Empty(raw.RootElement.GetProperty("State").GetProperty("ReservationProvenance").EnumerateArray());
            var after = await Governance.LoadLatestAsync(Partition, Ct);
            Assert.Equal(DurableSegmentOutcome.Terminal, (await Runtime(restarted).DriveAsync(Instance, Ct)).Outcome);
            AssertHead(after, await Governance.LoadLatestAsync(Partition, Ct), "R03.TerminalReplayReadOnly");
            var nextRequest = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "next", Request.Requirements, DateTimeOffset.UtcNow, null);
            var next = await Pools.AcquireAsync(nextRequest, Ct); Assert.Equal(ResourcePoolAcquireStatus.Granted, next.Status);
            foreach (var ticket in next.Tickets)
            {
                var prior = acquired.Tickets.Single(t => t.PoolName == ticket.PoolName);
                Assert.NotEqual(prior.TicketId, ticket.TicketId); Assert.Equal(prior.ProviderGeneration + 1, ticket.ProviderGeneration);
            }
        }
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }
    internal static async Task EditAsync(IDurableResourceGovernanceStore governance, ResourceGovernancePartitionId partition,
        Action<JsonObject> edit, CancellationToken ct)
    {
        var head = await governance.LoadLatestAsync(partition, ct);
        var raw = JsonNode.Parse(head.Record!.Payload.Span)!.AsObject(); edit(raw["State"]!.AsObject());
        var payload = JsonSerializer.SerializeToUtf8Bytes(raw);
        var record = ResourceGovernanceRecord.FromPersisted(head.Version + 1, ResourceGovernanceRecord.V1Format, payload,
            Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant());
        Assert.IsType<ResourceGovernanceAppendResult.Committed>(await governance.AppendAsync(partition, head.Version, [record], ct));
    }
    private static void AssertHead(ResourceGovernanceHead expected, ResourceGovernanceHead actual, string name) =>
        Assert.True(expected.Version == actual.Version && expected.Record!.Checksum == actual.Record!.Checksum &&
            expected.Record.Payload.Span.SequenceEqual(actual.Record.Payload.Span), name + ": raw committed state must be unchanged");
    private sealed class Cut : Exception;
    private sealed class Capture(DurableResourceLeaseCommitBarrier? stop, Fixture fixture) : IDurableResourceLeaseCertificationGate
    {
        internal DurableResourceLeaseCommitBarrier? Stop = stop;
        internal List<DurableResourceLeaseCommitBarrierFact> Facts { get; } = [];
        internal List<(DurableResourceLeaseCommitBarrierFact Fact, ResourceGovernanceHead Head, CheckpointWrite Checkpoint, int BodyEntries)> Observations { get; } = [];
        public async ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken = default)
        {
            Facts.Add(fact); Observations.Add((fact, await fixture.Governance.LoadLatestAsync(fixture.Partition, cancellationToken),
                (await fixture.Events.LoadCheckpointAsync(fact.InstanceId, cancellationToken)).Value, fixture.Body.Calls));
            if (fact.Barrier == Stop) throw new Cut();
        }
    }
    private sealed class Body : IStep<int>
    {
        internal int Calls;
        internal string? ExpectedOperation;
        internal int ExpectedAttempt;
        internal DateTimeOffset? ExpectedDeadline;
        internal Func<StepContext<int>, CancellationToken, Task>? AtEntry;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Calls++;
            if (AtEntry is { } observe) await observe(context, cancellationToken);
            if (ExpectedOperation is not null)
            { Assert.Equal(ExpectedOperation, context.Execution.OperationId.Value); Assert.Equal(ExpectedAttempt, context.Execution.AttemptNumber); }
            return new StepResult.Completed();
        }
    }
    private sealed class Probe(IDurableResourceGovernanceStore inner) : ICheckpointGuardedResourceGovernanceStore
    {
        internal Func<long, IReadOnlyDictionary<InstanceId, long>, Task>? Before;
        internal Func<ResourceGovernanceAppendResult, Task>? After;
        public ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId id, CancellationToken ct) => inner.LoadLatestAsync(id, ct);
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId id, CancellationToken ct) => inner.LoadAsync(id, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId id, long v, IReadOnlyList<ResourceGovernanceRecord> rows, CancellationToken ct) => Attempt(id, v, rows, null, ct);
        public ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(ResourceGovernancePartitionId id, long v, IReadOnlyList<ResourceGovernanceRecord> rows,
            IReadOnlyDictionary<InstanceId, long> owners, CancellationToken ct) => Attempt(id, v, rows, owners, ct);
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
            ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
            InstanceId instance, long workflowVersion, CancellationToken ct)
        {
            if (Before is { } before) await before(expected, new Dictionary<InstanceId, long> { [instance] = workflowVersion });
            var result = await ((ICheckpointGuardedResourceGovernanceStore)inner)
                .AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);
            if (After is { } after) await after(result);
            return result;
        }

        private async ValueTask<ResourceGovernanceAppendResult> Attempt(ResourceGovernancePartitionId id, long v, IReadOnlyList<ResourceGovernanceRecord> rows,
            IReadOnlyDictionary<InstanceId, long>? owners, CancellationToken ct)
        {
            if (Before is { } before) await before(v, owners ?? new Dictionary<InstanceId, long>());
            var result = owners is null ? await inner.AppendAsync(id, v, rows, ct) :
                await ((ICheckpointGuardedResourceGovernanceStore)inner).AppendIfCurrentAsync(id, v, rows, owners, ct);
            if (After is { } after) await after(result); return result;
        }
    }
}
