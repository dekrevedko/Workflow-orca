using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;
using DurableFact = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.ProviderCertification;

public static class ProviderResponseFaultCertification
{
    public enum Protocol { Start, Inbox }
    public enum Schedule { NoCommit, Committed, Competitor }
    private const string LostReply = "P02 selected provider response unavailable";
    internal const string SeedPartition = "p02";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 14, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class Fixture(IWorkflowEventStore store) : IProviderCertificationFixture
    {
        public IWorkflowEventStore EventStore => store;
        public IWorkflowInboxStore InboxStore => (IWorkflowInboxStore)store;
        public IWorkflowStartIdempotencyStore StartIdempotencyStore => (IWorkflowStartIdempotencyStore)store;
        public IWorkflowOutboxStore OutboxStore => (IWorkflowOutboxStore)store;
        public IWorkflowProjectionStore ProjectionStore => (IWorkflowProjectionStore)store;
    }

    public static async Task RunAsync(Func<IServiceCollection> create, Protocol protocol, Schedule schedule, CancellationToken caller)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        if (protocol == Protocol.Start) await StartAsync(create, schedule, deadline.Token);
        else await InboxAsync(create, schedule, deadline.Token);
    }

    private static async Task StartAsync(Func<IServiceCollection> create, Schedule schedule, CancellationToken token)
    {
        var initialized = 0; var completed = 0;
        var contract = WorkflowEventContract.Create(EventName.Create("p02-start-resume"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("p02-" + Guid.NewGuid().ToString("N"));
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => { Interlocked.Increment(ref initialized); return v; })
            .Wait(contract, _ => correlation).End(v => { Interlocked.Increment(ref completed); return v.Value; }).Build();
        var key = StartIdempotencyKey.Create("P02 key " + Guid.NewGuid().ToString("N"));
        StartCut original;
        await using (var first = await Root.CreateAsync(create(), token))
        {
            original = ArmStart(first, key, schedule == Schedule.Committed);
            var handle = first.Registry.Register(definition).GetHandleOrThrow();
            var error = await Assert.ThrowsAsync<IOException>(() => handle.StartOrGetAsync(7, key, token).AsTask());
            Assert.Equal(LostReply, error.Message);
            Assert.Equal(1, original.Hits);
        }
        Assert.Equal(0, initialized);
        StartCut? competitor = null;
        if (schedule == Schedule.Competitor)
        {
            await using var competing = await Root.CreateAsync(create(), token);
            competitor = ArmStart(competing, key, true);
            var competingHandle = competing.Registry.Register(definition).GetHandleOrThrow();
            Assert.Equal(LostReply, (await Assert.ThrowsAsync<IOException>(() => competingHandle.StartOrGetAsync(9, key, token).AsTask())).Message);
            Assert.True(competitor.Committed);
            Assert.NotEqual(original.Batch!.StreamId, competitor.Batch!.StreamId);
        }
        await using var cold = await Root.CreateAsync(create().AddOrcaCoreEventReader(contract), token);
        var registered = cold.Registry.Register(definition).GetHandleOrThrow();
        var binding = await cold.Fixture.StartIdempotencyStore.GetStartedAsync(key.Value, token);
        var originalId = original.Batch!.StreamId.InstanceId;
        var originalFacts = await History(cold, originalId, token);
        Assert.Equal(schedule == Schedule.Committed ? 1 : 0, originalFacts.Count);
        Assert.Equal(schedule != Schedule.NoCommit, binding.HasValue);
        var expectedInput = schedule == Schedule.Competitor ? 9 : 7;
        var expectedFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedInput.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        long observedVersion = 0;
        WorkflowStartedEvent? stagedStart = null;
        if (binding.HasValue)
        {
            var winning = competitor?.Batch ?? original.Batch!;
            Assert.Equal(winning.StreamId.InstanceId, binding.Value.InstanceId);
            Assert.Equal(key.Value, binding.Value.IdempotencyKey);
            Assert.Equal(definition.DefinitionId, binding.Value.DefinitionId);
            Assert.Equal(definition.DefinitionVersion, binding.Value.DefinitionVersion);
            Assert.Equal(definition.DefinitionFingerprint.Value, binding.Value.DefinitionFingerprint);
            Assert.Equal(expectedFingerprint, binding.Value.InputFingerprint);
            var staged = await History(cold, binding.Value.InstanceId, token);
            var savedStart = Assert.IsType<WorkflowStartedEvent>(Assert.Single(staged));
            stagedStart = savedStart;
            Assert.Equal(Encoding.UTF8.GetBytes(expectedInput.ToString(System.Globalization.CultureInfo.InvariantCulture)), savedStart.InputPayload);
            Assert.Equal(expectedFingerprint, savedStart.InputFingerprint);
            Assert.Equal(key.Value, savedStart.IdempotencyKey);
            staged.Single().Should().BeEquivalentTo(winning.Events.Single());
            observedVersion = staged.Count;
            var savedCheckpoint = await cold.Fixture.EventStore.LoadCheckpointAsync(binding.Value.InstanceId, token);
            Assert.Equal((competitor?.Batch ?? original.Batch)!.Checkpoint is not null, savedCheckpoint.HasValue);
            if (savedCheckpoint.HasValue) Assert.Equal(observedVersion, savedCheckpoint.Value.StreamVersion.Value);
            Assert.Equal(1, observedVersion); // An actual cold W, before either public retry can drive.
        }
        Assert.Equal(0, initialized);
        var result = await registered.StartOrGetAsync(7, key, token);
        WorkflowInstanceHandle<int> winner;
        if (schedule == Schedule.Competitor)
        {
            Assert.True(result is WorkflowStartResult<WorkflowInstanceHandle<int>>.Conflict, "[P02.StartIntentOwner] Equal W does not identify the caller's input.");
            var conflict = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Conflict>(result).Error;
            Assert.Equal(expectedFingerprint, conflict.ExistingInputFingerprint.Value);
            Assert.Equal(Convert.ToHexString(SHA256.HashData("7"u8)), conflict.AttemptedInputFingerprint.Value);
            Assert.Equal(key, conflict.Key);
            Assert.Equal(0, initialized);
            Assert.Single(await History(cold, binding.Value.InstanceId, token));
            Assert.Empty(await History(cold, originalId, token));
            var winningRetry = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(await registered.StartOrGetAsync(9, key, token));
            Assert.True(winningRetry.WasExisting);
            Assert.Equal(competitor!.Batch!.StreamId.InstanceId, winningRetry.Handle.InstanceId);
            winner = winningRetry.Handle;
        }
        else
        {
            var accepted = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(result);
            Assert.Equal(schedule == Schedule.Committed, accepted.WasExisting);
            winner = accepted.Handle;
            if (schedule == Schedule.Committed) Assert.Equal(originalId, winner.InstanceId);
            else { Assert.NotEqual(originalId, winner.InstanceId); Assert.Empty(await History(cold, originalId, token)); }
        }
        if (schedule != Schedule.Committed)
            Assert.False((await cold.Fixture.EventStore.LoadCheckpointAsync(originalId, token)).HasValue);
        var parked = (await cold.Fixture.EventStore.LoadCheckpointAsync(winner.InstanceId, token)).Value;
        Assert.Equal(WorkflowInstanceStatus.Waiting, parked.Status);
        Assert.Single(parked.RuntimeState.ActiveWaits);
        Assert.Equal(1, initialized);
        var facts = await History(cold, winner.InstanceId, token);
        var origin = Assert.Single(facts.OfType<WorkflowStartedEvent>());
        var persistedBinding = (await cold.Fixture.StartIdempotencyStore.GetStartedAsync(key.Value, token)).Value;
        Assert.Equal(key.Value, persistedBinding.IdempotencyKey); Assert.Equal(winner.InstanceId, persistedBinding.InstanceId);
        Assert.Equal(definition.DefinitionId, persistedBinding.DefinitionId); Assert.Equal(definition.DefinitionVersion, persistedBinding.DefinitionVersion);
        Assert.Equal(definition.DefinitionFingerprint.Value, persistedBinding.DefinitionFingerprint); Assert.Equal(expectedFingerprint, persistedBinding.InputFingerprint);
        Assert.Equal(expectedFingerprint, origin.InputFingerprint);
        Assert.Equal(Encoding.UTF8.GetBytes(expectedInput.ToString(System.Globalization.CultureInfo.InvariantCulture)), origin.InputPayload);
        var winningBatch = competitor?.Batch ?? (schedule == Schedule.Committed ? original.Batch : null);
        if (winningBatch is not null) Assert.Equal(winningBatch.Events.Single().EventId, origin.EventId);
        var unchangedCount = facts.Count;
        var repeat = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(await registered.StartOrGetAsync(expectedInput, key, token));
        Assert.True(repeat.WasExisting); Assert.Equal(winner.InstanceId, repeat.Handle.InstanceId);
        Assert.Equal(unchangedCount, (await History(cold, winner.InstanceId, token)).Count);
        var resumeId = EventId.Create(Guid.NewGuid().ToString());
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await cold.Ingress.AcceptAsync(WorkflowInboundEvent.Create(contract, resumeId,
            correlation, null, Now, new WorkflowEventRoute.Direct(winner.InstanceId)), token));
        var terminal = await History(cold, winner.InstanceId, token);
        Assert.Equal(1, completed);
        Assert.Single(terminal.OfType<WorkflowStartedEvent>());
        Assert.Single(terminal.OfType<WorkflowCompletedEvent>());
        Assert.Equal(resumeId, Assert.Single(terminal.OfType<WorkflowWaitMatchedEvent>()).MatchedEventId);
        Record(new { protocol = nameof(Protocol.Start), schedule = schedule.ToString(), visibleException = typeof(IOException).FullName, visibleMessage = LostReply,
            originalCandidate = originalId.Value, originalNativeCommitted = original.Committed, competitorCandidate = competitor?.Batch?.StreamId.InstanceId.Value,
            competitorNativeCommitted = competitor?.Committed, originalFaultHits = original.Hits, competitorFaultHits = competitor?.Hits,
            winner = winner.InstanceId.Value, observedVersion, expectedInput, expectedFingerprint, binding = binding.HasValue ? binding.Value : null,
            originalStart = original.Batch.Events.OfType<WorkflowStartedEvent>().Single(), stagedStart,
            publicIngress = cold.Ingress.GetType().FullName, publicRegistry = cold.Registry.GetType().FullName,
            nativeProvider = cold.Fixture.EventStore.GetType().FullName, retryOutcome = result.GetType().Name,
            retryWasExisting = (result as WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted)?.WasExisting,
            finalOrigin = origin,
            postRetryBinding = persistedBinding,
            originalStartEvent = origin.EventId.Value, initialized, completed, finalFacts = terminal.Select(e => e.GetType().Name) });
    }

    private static async Task InboxAsync(Func<IServiceCollection> create, Schedule schedule, CancellationToken token)
    {
        var completed = 0;
        var contract = WorkflowEventContract.Create(EventName.Create("p02-two-waits"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("p02-" + Guid.NewGuid().ToString("N"));
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => v)
            .Wait(contract, _ => correlation).Wait(contract, _ => correlation)
            .End(v => { Interlocked.Increment(ref completed); return v.Value; }).Build();
        InstanceId id; WaitId firstWait; long parkedVersion;
        await using (var seed = await Root.CreateAsync(create(), token))
        {
            id = (await seed.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(7, StartIdempotencyKey.Create(Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow().InstanceId;
            var checkpoint = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
            firstWait = Assert.Single(checkpoint.RuntimeState.ActiveWaits).WaitId; parkedVersion = checkpoint.StreamVersion.Value;
        }
        var eventId = EventId.Create(Guid.NewGuid().ToString());
        var originalCause = EventId.Create(Guid.NewGuid().ToString());
        var changedCause = EventId.Create(Guid.NewGuid().ToString());
        WorkflowInboundEvent Intent(EventId cause) => WorkflowInboundEvent.Create(contract, eventId, correlation, cause, Now, new WorkflowEventRoute.Direct(id));
        var original = Intent(originalCause); var changed = Intent(changedCause);
        var originalNormalized = DurableInboundEventNormalizer.Normalize(original);
        var changedNormalized = DurableInboundEventNormalizer.Normalize(changed);
        Assert.NotEqual(originalNormalized.Fingerprint, changedNormalized.Fingerprint);
        var originalCommitted = false;
        await using (var first = await Root.CreateAsync(create().AddOrcaCoreEventReader(contract), token))
        {
            first.Registry.Register(definition).GetHandleOrThrow();
            var hits = 0;
            first.Inbox.Accept = async (value, ct) =>
            {
                Assert.Equal(eventId, value.Envelope.EventId); hits++;
                if (schedule == Schedule.Committed)
                {
                    Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, (await first.Fixture.InboxStore.AcceptAsync(value, ct)).Disposition);
                    originalCommitted = true;
                }
                throw new IOException(LostReply);
            };
            Assert.Equal(LostReply, (await Assert.ThrowsAsync<IOException>(() => first.Ingress.AcceptAsync(original, token).AsTask())).Message);
            Assert.Equal(1, hits);
        }
        if (schedule == Schedule.Competitor)
        {
            await using var competitor = await Root.CreateAsync(create().AddOrcaCoreEventReader(contract), token);
            competitor.Registry.Register(definition).GetHandleOrThrow();
            var hits = 0;
            competitor.Inbox.Accept = async (value, ct) =>
            {
                Assert.Equal(eventId, value.Envelope.EventId); hits++;
                Assert.Equal(changedNormalized.Fingerprint, value.EnvelopeFingerprint);
                Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, (await competitor.Fixture.InboxStore.AcceptAsync(value, ct)).Disposition);
                throw new IOException(LostReply);
            };
            Assert.Equal(LostReply, (await Assert.ThrowsAsync<IOException>(() => competitor.Ingress.AcceptAsync(changed, token).AsTask())).Message);
            Assert.Equal(1, hits);
        }
        await using var cold = await Root.CreateAsync(create().AddOrcaCoreEventReader(contract), token);
        cold.Registry.Register(definition).GetHandleOrThrow();
        var beforeFacts = await History(cold, id, token);
        Assert.Equal(parkedVersion, (await cold.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.StreamVersion.Value);
        Assert.Empty(beforeFacts.OfType<WorkflowWaitMatchedEvent>());
        var acceptedRecord = await cold.Fixture.InboxStore.GetByEventIdAsync(eventId, token);
        Assert.Equal(schedule != Schedule.NoCommit, acceptedRecord.HasValue);
        var winnerIntent = schedule == Schedule.Competitor ? changed : original;
        var winningFingerprint = schedule == Schedule.Competitor ? changedNormalized.Fingerprint : originalNormalized.Fingerprint;
        if (acceptedRecord.HasValue)
        {
            Assert.Equal(InboxRecordState.Received, acceptedRecord.Value.State);
            Assert.Equal(winningFingerprint, acceptedRecord.Value.EnvelopeFingerprint);
            acceptedRecord.Value.Envelope.Should().BeEquivalentTo(schedule == Schedule.Competitor ? changedNormalized.Envelope : originalNormalized.Envelope);
            AssertEnvelope(acceptedRecord.Value, id, eventId, contract, correlation, schedule == Schedule.Competitor ? changedCause : originalCause);
        }
        var retry = await cold.Ingress.AcceptAsync(original, token);
        if (schedule == Schedule.Competitor)
        {
            AssertConflict(retry);
            (await History(cold, id, token)).Should().BeEquivalentTo(beforeFacts, o => o.WithStrictOrdering());
            Assert.Equal(0, completed);
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await cold.Ingress.AcceptAsync(changed, token));
        }
        else if (schedule == Schedule.Committed) Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(retry);
        else Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(retry);
        var afterFirst = await History(cold, id, token);
        var match = Assert.Single(afterFirst.OfType<WorkflowWaitMatchedEvent>());
        Assert.Equal(eventId, match.MatchedEventId); Assert.Equal(firstWait, match.WaitId);
        var second = (await cold.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
        Assert.Equal(WorkflowInstanceStatus.Waiting, second.Status);
        var secondWait = Assert.Single(second.RuntimeState.ActiveWaits).WaitId;
        Assert.NotEqual(firstWait, secondWait); Assert.True(second.StreamVersion.Value > parkedVersion);
        var immutable = (await cold.Fixture.InboxStore.GetByEventIdAsync(eventId, token)).Value;
        Assert.Equal(InboxRecordState.Applied, immutable.State); Assert.Equal(winningFingerprint, immutable.EnvelopeFingerprint);
        AssertEnvelope(immutable, id, eventId, contract, correlation, schedule == Schedule.Competitor ? changedCause : originalCause);
        if (acceptedRecord.HasValue) immutable.Should().BeEquivalentTo(acceptedRecord.Value with { State = InboxRecordState.Applied });
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await cold.Ingress.AcceptAsync(winnerIntent, token));
        AssertConflict(await cold.Ingress.AcceptAsync(schedule == Schedule.Competitor ? original : changed, token));
        Assert.Equal(second.StreamVersion, (await cold.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.StreamVersion);
        (await cold.Fixture.InboxStore.GetByEventIdAsync(eventId, token)).Value.Should().BeEquivalentTo(immutable);
        Assert.Equal(0, completed);
        var finalEvent = EventId.Create(Guid.NewGuid().ToString());
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await cold.Ingress.AcceptAsync(WorkflowInboundEvent.Create(contract, finalEvent,
            correlation, null, Now.AddSeconds(1), new WorkflowEventRoute.Direct(id)), token));
        var terminal = await History(cold, id, token);
        Assert.Equal(1, completed);
        Assert.Single(terminal.OfType<WorkflowCompletedEvent>());
        Assert.Equal(WorkflowInstanceStatus.Completed, (await cold.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.Status);
        var matches = terminal.OfType<WorkflowWaitMatchedEvent>().ToArray();
        Assert.Equal(new[] { eventId, finalEvent }, matches.Select(e => e.MatchedEventId));
        Assert.Equal(new[] { firstWait, secondWait }, matches.Select(e => e.WaitId));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await cold.Ingress.AcceptAsync(winnerIntent, token));
        AssertConflict(await cold.Ingress.AcceptAsync(schedule == Schedule.Competitor ? original : changed, token));
        (await History(cold, id, token)).Should().BeEquivalentTo(terminal, o => o.WithStrictOrdering());
        (await cold.Fixture.InboxStore.GetByEventIdAsync(eventId, token)).Value.Should().BeEquivalentTo(immutable);
        Record(new { protocol = nameof(Protocol.Inbox), schedule = schedule.ToString(), visibleException = typeof(IOException).FullName, visibleMessage = LostReply,
            instance = id.Value, eventId = eventId.Value, originalCause = originalCause.Value, changedCause = changedCause.Value,
            originalNativeCommitted = originalCommitted, originalFingerprint = originalNormalized.Fingerprint, changedFingerprint = changedNormalized.Fingerprint,
            winningFingerprint, parkedVersion, receivedBeforeRetry = acceptedRecord.HasValue ? acceptedRecord.Value.State.ToString() : "Absent",
            beforeRecord = acceptedRecord.HasValue ? acceptedRecord.Value : null, appliedRecord = immutable,
            afterTerminalRecord = (await cold.Fixture.InboxStore.GetByEventIdAsync(eventId, token)).Value,
            publicIngress = cold.Ingress.GetType().FullName, publicRegistry = cold.Registry.GetType().FullName,
            nativeProvider = cold.Fixture.EventStore.GetType().FullName, retryOutcome = retry.GetType().Name,
            firstWait = firstWait.Value, secondWait = secondWait.Value, secondVersion = second.StreamVersion.Value, completed,
            matchEvents = matches.Select(e => e.MatchedEventId!.Value), matchWaits = matches.Select(e => e.WaitId.Value),
            terminalStatus = (await cold.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.Status.ToString(),
            finalFacts = terminal.Select(e => e.GetType().Name) });
    }

    private static void AssertConflict(WorkflowEventAcceptanceResult result)
    {
        Assert.True(result is WorkflowEventAcceptanceResult.Rejected { Reason: WorkflowEventAcceptanceRejection.EventConflict }, "[P02.EventIntentOwner] One EventId cannot adopt different normalized intent.");
    }

    private static void AssertEnvelope(InboxRecord record, InstanceId instance, EventId id, WorkflowEventContract contract,
        CorrelationId correlation, EventId cause)
    {
        Assert.Equal(id, record.EventId); Assert.Equal(instance, record.InstanceId);
        Assert.True(record.AcceptanceSequence > 0);
        Assert.Equal(Now, record.AcceptedAt);
        var envelope = Assert.IsType<DurableEventEnvelope>(record.Envelope);
        Assert.Equal(id, envelope.EventId); Assert.Equal(contract.EventName.Value, envelope.EventName);
        Assert.Equal(contract.Version.Value, envelope.EventContractVersion); Assert.Equal(correlation, envelope.CorrelationId);
        Assert.Equal(cause, envelope.CausationEventId); Assert.Equal(Now, envelope.OccurredAt);
        Assert.Null(envelope.Payload); Assert.Null(envelope.PayloadContentType);
        Assert.Equal(InboxRouteKinds.Direct, envelope.Route.Kind); Assert.Equal(instance, envelope.Route.InstanceId);
        Assert.Null(envelope.Route.DefinitionId); Assert.Null(envelope.Route.StartIdempotencyKey);
        record.Route.Should().BeEquivalentTo(InboxRouteKey.Direct(instance, contract.EventName, contract.Version, correlation));
    }

    private sealed class StartCut { internal ProviderCommitBatch? Batch; internal int Hits; internal bool Committed; }

    // Seeds a real START/continue commit at the existing post-commit/pre-reply cut.
    // No Generic Host pumps or author instructions run in this seeding root.
    public static async Task<ProviderCommitBatch> SeedPendingStartAsync<TInput, TOutput>(Func<IServiceCollection> create,
        DurableWorkflowDefinition<TInput, TOutput> definition, TInput input, StartIdempotencyKey key, CancellationToken token)
    {
        await using var root = await Root.CreateAsync(create(), token);
        var cut = ArmStart(root, key, true);
        var handle = root.Registry.Register(definition).GetHandleOrThrow();
        Assert.Equal(LostReply, (await Assert.ThrowsAsync<IOException>(() => handle.StartOrGetAsync(input, key, token).AsTask())).Message);
        Assert.True(cut.Committed); Assert.Equal(1, cut.Hits);
        return cut.Batch!;
    }

    public static async Task VerifyPendingStartAsync(Func<IServiceCollection> create, ProviderCommitBatch batch,
        StartIdempotencyKey key, byte[] input, CancellationToken token)
    {
        await using var cold = await Root.CreateAsync(create(), token);
        var facts = await cold.Fixture.EventStore.LoadTailAsync(batch.StreamId, StreamVersion.Empty, token);
        facts.Should().BeEquivalentTo(batch.Events, o => o.WithStrictOrdering());
        var origin = Assert.IsType<WorkflowStartedEvent>(Assert.Single(facts));
        Assert.Equal(input, origin.InputPayload);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(input)), origin.InputFingerprint);
        Assert.Equal(key.Value, origin.IdempotencyKey);
        Assert.False((await cold.Fixture.EventStore.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).HasValue);
        var binding = (await cold.Fixture.StartIdempotencyStore.GetStartedAsync(key.Value, token)).Value;
        binding.Should().BeEquivalentTo(Assert.Single(batch.StartIdempotencyOperations));
    }

    public static async Task<object> ResumePendingStartAsync<TInput, TOutput>(Func<IServiceCollection> create,
        DurableWorkflowDefinition<TInput, TOutput> definition, TInput input, TOutput expectedOutput,
        StartIdempotencyKey key, InstanceId expectedInstance, CancellationToken token)
    {
        await using var cold = await Root.CreateAsync(create(), token);
        var result = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>.Accepted>(
            await cold.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(input, key, token));
        Assert.True(result.WasExisting); Assert.Equal(expectedInstance, result.Handle.InstanceId);
        var output = await result.WaitForOutputAsync(token);
        Assert.Equal(expectedOutput, output);
        var facts = await History(cold, expectedInstance, token);
        Assert.Single(facts.OfType<WorkflowStartedEvent>()); Assert.Single(facts.OfType<WorkflowCompletedEvent>());
        Assert.Single(facts.OfType<WorkflowTerminalEvent>());
        Assert.Equal(WorkflowInstanceStatus.Completed, (await cold.Fixture.EventStore.LoadCheckpointAsync(expectedInstance, token)).Value.Status);
        return new { result.WasExisting, instance = result.Handle.InstanceId.Value, output, facts = facts.Select(f => f.GetType().Name) };
    }
    private static StartCut ArmStart(Root root, StartIdempotencyKey key, bool commit)
    {
        var cut = new StartCut();
        root.Probe.Append = async (batch, token) =>
        {
            if (!batch.StartIdempotencyOperations.Any(w => string.Equals(w.IdempotencyKey, key.Value, StringComparison.Ordinal)))
                return await root.Fixture.EventStore.AppendAsync(batch, token);
            cut.Batch = batch; cut.Hits++;
            if (commit) { Assert.True((await root.Fixture.EventStore.AppendAsync(batch, token)).IsSuccess); cut.Committed = true; }
            throw new IOException(LostReply);
        };
        return cut;
    }

    private static Task<IReadOnlyList<DurableFact>> History(Root root, InstanceId id, CancellationToken token) =>
        root.Fixture.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, token);
    private static void Record(object value) => TestContext.Current.TestOutputHelper!.WriteLine("P02_RESULT=" + JsonSerializer.Serialize(value, Json));

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Root : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        internal IProviderCertificationFixture Fixture { get; }
        internal DurableHandoffPortProbe Probe { get; }
        internal InboxProbe Inbox { get; }
        internal IWorkflowDefinitionRegistry Registry { get; }
        internal IWorkflowEventIngress Ingress { get; }
        private Root(ServiceProvider services)
        {
            this.services = services;
            Fixture = services.GetRequiredService<Fixture>(); Probe = services.GetRequiredService<DurableHandoffPortProbe>();
            Inbox = services.GetRequiredService<InboxProbe>(); Registry = services.GetRequiredService<IWorkflowDefinitionRegistry>();
            Ingress = services.GetRequiredService<IWorkflowEventIngress>();
        }
        internal static async Task<Root> CreateAsync(IServiceCollection services, CancellationToken token)
        {
            var nativeEvent = services.Single(d => d.ServiceType == typeof(IWorkflowEventStore));
            var nativeInbox = services.Single(d => d.ServiceType == typeof(IWorkflowInboxStore));
            Assert.NotNull(nativeEvent.ImplementationFactory); Assert.NotNull(nativeInbox.ImplementationFactory);
            var initializers = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType!).ToArray();
            services.AddSingleton<TimeProvider>(new Clock());
            services.AddSingleton(provider => new Fixture((IWorkflowEventStore)nativeEvent.ImplementationFactory(provider)));
            services.AddSingleton(provider => new DurableHandoffPortProbe(provider.GetRequiredService<Fixture>()) { Inner = provider.GetRequiredService<Fixture>().EventStore });
            services.AddSingleton(provider => new InboxProbe((IWorkflowInboxStore)nativeInbox.ImplementationFactory(provider)));
            services.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(provider => provider.GetRequiredService<DurableHandoffPortProbe>()));
            services.Replace(ServiceDescriptor.Singleton<IWorkflowInboxStore>(provider => provider.GetRequiredService<InboxProbe>()));
            services.AddOrcaCoreDurableEngine(new()
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create(SeedPartition), Pools = [] }
            });
            var provider = services.BuildServiceProvider();
            try
            {
                // Real native provider initializers only. Background pumps are not started: these rows explicitly drive the public APIs.
                foreach (var type in initializers) await ((IHostedService)ActivatorUtilities.CreateInstance(provider, type)).StartAsync(token);
                return new(provider);
            }
            catch { await provider.DisposeAsync(); throw; }
        }
        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private sealed class InboxProbe(IWorkflowInboxStore inner) : IWorkflowInboxStore, IWorkerInboxSelection
    {
        internal Func<InboxAcceptance, CancellationToken, Task<InboxAcceptanceCommitResult>>? Accept { get; set; }
        public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) => Accept?.Invoke(value, token) ?? inner.AcceptAsync(value, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => inner.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => inner.GetAsync(instance, id, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) => inner.GetMatchSnapshotAsync(request, token);
        public Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
            long after, int limit, DateTimeOffset? retryAt, CancellationToken token) =>
            ((IWorkerInboxSelection)inner).ListEligibleAsync(capabilities, after, limit, retryAt, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) => inner.ListReceivedAsync(after, max, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) => inner.ListHandoffRetriesAsync(at, max, token);
    }
}
