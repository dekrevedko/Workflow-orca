using AwesomeAssertions;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;
using DurableEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.ProviderCertification;

public static class DurableHandoffCertification
{
    public enum Cut { BeforeMatchApply, AfterMatchApplyBeforeReply }
    public sealed class Cuts : TheoryData<Cut> { public Cuts() => AddRange(Enum.GetValues<Cut>()); }

    public static async Task RunAsync(Func<IProviderCertificationFixture> create, Cut cut, bool authorityBeforeRoute = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var fixture = create();
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => input)
            .Wait(WorkflowEventContract.Create(EventName.Create("handoff"), new EventContractVersion(1)),
                _ => CorrelationId.Create("one"))
            .End().Build();
        DurableWorkflowRuntime Runtime(IProviderCertificationFixture actor, IWorkflowEventStore? store = null)
        {
            var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(new DurableCommandRuntime(store ?? actor.EventStore)
            { AuthorityPort = actor.EventStore as IInstanceAuthorityStore }), new DurableDefinitionRegistry(), TimeProvider.System,
                projectionStore: actor.ProjectionStore);
            runtime.RegisterDefinition(definition);
            return runtime;
        }
        var seed = Runtime(fixture);
        var started = await seed.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = started.InstanceId;
        var stream = new WorkflowStreamId(id);
        Task<IReadOnlyList<DurableEvent>> History() => fixture.EventStore.LoadTailAsync(stream, StreamVersion.Empty, token);
        var wait = (await History()).OfType<WorkflowWaitRegisteredEvent>().Single();
        // Settle all start continuations before the match: they cannot hide a missing match handoff.
        var initial = await fixture.OutboxStore.ClaimAsync(100, token);
        initial.Should().NotBeEmpty();
        foreach (var signal in initial)
            (await fixture.OutboxStore.MarkAsync(signal.OutboxRecordId, signal.DispatchAttempt, OutboxRecordState.Dispatched, token)).Should().BeTrue();
        var normalized = DurableInboundEventNormalizer.Normalize(WorkflowInboundEvent.Create(
            WorkflowEventContract.Create(EventName.Create("handoff"), new EventContractVersion(1)),
            EventId.Create(Guid.NewGuid().ToString()), CorrelationId.Create("one"), null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Direct(id)));
        (await fixture.InboxStore.AcceptAsync(new InboxAcceptance(normalized.Envelope, normalized.Fingerprint,
            DateTimeOffset.UtcNow), token)).Disposition.Should().Be(InboxAcceptanceCommitDisposition.Accepted);
        var request = new InboxMatchRequest(id, definition.DefinitionId, EventName.Create("handoff"),
            new EventContractVersion(1), CorrelationId.Create("one"));
        var seededVersion = new StreamVersion((await History()).Count);
        var firstFixture = create();
        var first = new DurableHandoffPortProbe(firstFixture) { Inner = firstFixture.EventStore };
        var secondFixture = create();
        var second = new DurableHandoffPortProbe(secondFixture) { Inner = secondFixture.EventStore };
        var snapshotA = await firstFixture.InboxStore.GetMatchSnapshotAsync(request, token);
        var snapshotB = await secondFixture.InboxStore.GetMatchSnapshotAsync(request, token);
        snapshotA.PendingEvent!.EventId.Should().Be(normalized.Envelope.EventId);
        snapshotB.PendingEvent!.EventId.Should().Be(normalized.Envelope.EventId);
        snapshotB.RouteRevisions.Should().Equal(snapshotA.RouteRevisions);
        var enteredA = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredB = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Append = async (batch, ct) =>
        {
            batch.Events.Should().ContainSingle(e => e is WorkflowWaitMatchedEvent);
            enteredA.TrySetResult(batch);
            await releaseA.Task.WaitAsync(ct);
            if (cut == Cut.AfterMatchApplyBeforeReply)
                (await firstFixture.EventStore.AppendAsync(batch, ct)).IsSuccess.Should().BeTrue();
            throw new IOException("D02 intentional lost match reply");
        };
        second.Append = async (batch, ct) =>
        {
            enteredB.TrySetResult(batch);
            await releaseB.Task.WaitAsync(ct);
            return await secondFixture.EventStore.AppendAsync(batch, ct);
        };
        Task<DurableCommandResult>? a = null, b = null;
        OutboxRecordId winningId;
        OutboxRecordId losingId;
        try
        {
            // Both read the same route and version. Prepare the losing packet first.
            // The second owner can enter only after the first grant actually expires.
            Task<DurableCommandResult> PrepareA() => Runtime(firstFixture, first)
                .RaiseFacadeEventAsync(id, normalized.Envelope, token, false, normalized.Fingerprint, snapshotA);
            Task<DurableCommandResult> PrepareB() => Runtime(secondFixture, second)
                .RaiseFacadeEventAsync(id, normalized.Envelope, token, false, normalized.Fingerprint, snapshotB);
            if (cut == Cut.BeforeMatchApply)
            {
                a = PrepareA();
                await enteredA.Task.WaitAsync(token);
                await InstanceOwnerTests.ExpireOwnerAsync(firstFixture.EventStore, id, token);
                b = PrepareB();
            }
            else
            {
                b = PrepareB();
                await enteredB.Task.WaitAsync(token);
                await InstanceOwnerTests.ExpireOwnerAsync(secondFixture.EventStore, id, token);
                a = PrepareA();
            }
            var batchA = await enteredA.Task.WaitAsync(token);
            var batchB = await enteredB.Task.WaitAsync(token);
            batchA.ExpectedVersion.Should().Be(seededVersion, "D02 known seeded version");
            batchB.ExpectedVersion.Should().Be(seededVersion, "D02 independent common read");
            foreach (var candidate in new[] { batchA, batchB })
            {
                var m = candidate.Events.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle().Which;
                m.WaitId.Should().Be(wait.WaitId); m.MatchedEventId.Should().Be(normalized.Envelope.EventId);
                candidate.OutboxRecords.Should().ContainSingle(o => o.Kind == OutboxKinds.Continue,
                    "[D02.match.continue] actual production match must create one Continue");
            }
            var signalA = batchA.OutboxRecords.Single(o => o.Kind == OutboxKinds.Continue).OutboxRecordId;
            var signalB = batchB.OutboxRecords.Single(o => o.Kind == OutboxKinds.Continue).OutboxRecordId;
            signalA.Should().NotBe(signalB);
            releaseA.TrySetResult();
            await Assert.ThrowsAsync<IOException>(async () => await a);
            var boundary = await History();
            boundary.OfType<WorkflowWaitMatchedEvent>().Should().HaveCount(cut == Cut.BeforeMatchApply ? 0 : 1);
            boundary.OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
            (await fixture.InboxStore.GetByEventIdAsync(normalized.Envelope.EventId, token)).Value.State.Should()
                .Be(cut == Cut.BeforeMatchApply ? InboxRecordState.Received : InboxRecordState.Applied);
            var boundaryAggregate = await new DurableAggregateLoader(fixture.EventStore).LoadAsync(id, token);
            boundaryAggregate.WaitState.ActiveWaits.Should().HaveCount(cut == Cut.BeforeMatchApply ? 1 : 0);
            boundaryAggregate.WaitState.PendingResumes.Should().HaveCount(cut == Cut.BeforeMatchApply ? 0 : 1);
            if (cut == Cut.BeforeMatchApply)
            {
                boundaryAggregate.WaitState.ActiveWaits.Single().WaitId.Should().Be(wait.WaitId);
                (await fixture.OutboxStore.GetStateAsync(signalA, token)).HasValue.Should().BeFalse();
            }
            else
            {
                var p = boundaryAggregate.WaitState.PendingResumes.Single();
                p.WaitId.Should().Be(wait.WaitId); p.MatchedEventId.Should().Be(normalized.Envelope.EventId);
                (await fixture.OutboxStore.GetStateAsync(signalA, token)).Value.Should().Be(OutboxRecordState.Pending);
            }
            (await fixture.OutboxStore.GetStateAsync(signalB, token)).HasValue.Should().BeFalse();
            releaseB.TrySetResult();
            var resultB = await b;
            resultB.Outcome.Should().Be(cut == Cut.BeforeMatchApply ? DurableCommandOutcome.Committed : DurableCommandOutcome.Conflict);
            if (cut == Cut.AfterMatchApplyBeforeReply)
            {
                // SQL Server checks the grant before reading its state document.
                // PostgreSQL and InMemory check the stale route first.
                var routeError = EventStoreConflict.InboxRouteChanged(snapshotB.RouteRevisions[0].Route).Error;
                var ownerError = InstanceAuthority.Conflict().Error;
                resultB.Message.Should().Be(authorityBeforeRoute ? ownerError.Message : routeError.Message);

                // Hold two predicates current in each probe so an omitted third
                // check cannot be hidden by a different concurrency conflict.
                var current = new StreamVersion(boundary.Count);
                current.Should().NotBe(batchB.ExpectedVersion);
                var probe = new ProviderCommitBatch
                {
                    StreamId = stream, ExpectedVersion = current, Owner = Assert.IsType<ExecutionGrant>(batchB.Owner)
                };
                var expired = await secondFixture.EventStore.AppendAsync(probe, token);
                Assert.True(expired.IsFailure);
                Assert.Equal(ownerError.Message, expired.Error.Message);
                var routeOnly = await InstanceOwnerTests.AppendFixtureAsync(secondFixture.EventStore,
                    probe with { InboxRouteMutations = batchB.InboxRouteMutations }, token);
                Assert.True(routeOnly.IsFailure);
                Assert.Equal(routeError.Message, routeOnly.Error.Message);
                var versionOnly = await InstanceOwnerTests.AppendFixtureAsync(secondFixture.EventStore,
                    probe with { ExpectedVersion = batchB.ExpectedVersion }, token);
                Assert.True(versionOnly.IsFailure);
                Assert.Equal(EventStoreConflict.ExpectedVersionMismatch(batchB.ExpectedVersion, current).Error.Message,
                    versionOnly.Error.Message);
                Assert.Equal(boundary.Count, (await History()).Count);
            }
            winningId = cut == Cut.BeforeMatchApply ? signalB : signalA;
            losingId = cut == Cut.BeforeMatchApply ? signalA : signalB;
            (await fixture.OutboxStore.GetStateAsync(losingId, token)).HasValue.Should().BeFalse("D02 losing match continuation must never exist");
            (await fixture.OutboxStore.GetStateAsync(winningId, token)).Value.Should().Be(OutboxRecordState.Pending,
                "D02 match-generated continuation must be pending before recovery");
        }
        finally
        {
            releaseA.TrySetResult(); releaseB.TrySetResult();
            // Both tasks were asserted above on the success path. During assertion failure,
            // observe every released task without replacing the original oracle failure.
            if (a is not null) { try { await a; } catch (Exception) { } }
            if (b is not null) { try { await b; } catch (Exception) { } }
        }
        var matched = (await History()).OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle().Which;
        matched.WaitId.Should().Be(wait.WaitId);
        matched.MatchedEventId.Should().Be(normalized.Envelope.EventId);
        var pending = (await new DurableAggregateLoader(fixture.EventStore).LoadAsync(id, token)).WaitState.PendingResumes;
        pending.Should().ContainSingle().Which.WaitId.Should().Be(wait.WaitId);
        pending.Single().MatchedEventId.Should().Be(normalized.Envelope.EventId);
        var inbox = (await fixture.InboxStore.GetByEventIdAsync(normalized.Envelope.EventId, token)).Value;
        inbox.State.Should().Be(InboxRecordState.Applied);
        inbox.HandoffFailureCount.Should().Be(0); inbox.PoisonCode.Should().BeNull();

        async Task<int> Recover()
        {
            var actor = create();
            var processor = new DurableCommandProcessor(actor.EventStore);
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System,
                projectionStore: actor.ProjectionStore);
            runtime.RegisterDefinition(definition);
            return await new DurableContinuationPump(actor.OutboxStore, runtime, processor, inboxStore: actor.InboxStore)
                .PumpOnceAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        }
        int recovered;
        if (cut == Cut.AfterMatchApplyBeforeReply)
        {
            var heldFixture = create();
            var held = new DurableHandoffPortProbe(heldFixture) { Inner = heldFixture.EventStore };
            var entered = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OrcaCore.Abstractions.Primitives.Result<AppendEventsResult>? staleResult = null;
            held.Append = async (batch, ct) =>
            {
                batch.Events.Should().Contain(e => e is WorkflowResumeConsumedEvent);
                entered.TrySetResult(batch);
                await release.Task.WaitAsync(ct);
                staleResult = await heldFixture.EventStore.AppendAsync(batch, ct);
                return staleResult.Value;
            };
            var stale = Runtime(heldFixture, held).DriveAsync(id, token);
            try
            {
                var batch = await entered.Task.WaitAsync(token);
                await InstanceOwnerTests.ExpireOwnerAsync(heldFixture.EventStore, id, token);
                recovered = await Recover();
                recovered.Should().Be(1, "D02 exact pending match continuation drives fresh recovery");
                (await fixture.OutboxStore.GetStateAsync(winningId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
                var committed = await History();
                release.TrySetResult();
                await stale;
                // Observe the actual held append, rather than inferring rejection from final state.
                batch.InboxRouteMutations.Should().BeEmpty();
                var conflict = staleResult!.Value;
                conflict.IsFailure.Should().BeTrue("D02 stale resume must lose provider CAS");
                conflict.Error.Message.Should().BeOneOf(InstanceAuthority.Conflict().Error.Message,
                    EventStoreConflict.ExpectedVersionMismatch(batch.ExpectedVersion, new StreamVersion(committed.Count)).Error.Message);
                (await History()).Select(e => e.EventId).Should().Equal(committed.Select(e => e.EventId));
            }
            finally { release.TrySetResult(); await stale; }
        }
        if (cut == Cut.BeforeMatchApply)
        {
            recovered = await Recover(); recovered.Should().Be(1);
        }
        (await fixture.OutboxStore.GetStateAsync(winningId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
        (await fixture.OutboxStore.GetStateAsync(losingId, token)).HasValue.Should().BeFalse();
        var final = await History();
        final.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        final.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which.WaitId.Should().Be(wait.WaitId);
        final.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
        (await fixture.ProjectionStore.GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Completed);
        var retired = await new DurableAggregateLoader(fixture.EventStore).LoadAsync(id, token);
        retired.WaitState.ActiveWaits.Should().BeEmpty(); retired.WaitState.PendingResumes.Should().BeEmpty();
    }
    // Called by the standalone qualification worker. No test context or live host survives a stage.
    public static async Task<object> RunColdStageAsync(IProviderCertificationFixture fixture, string stage, Cut cut,
        string folder, CancellationToken token)
    {
        OutboxRecordId? winning = null;
        var path = Path.Combine(folder, "case.json");
        var info = stage == "seed" ? new ColdInfo(DefinitionId.New().ToString(), null, null, null, null) :
            System.Text.Json.JsonSerializer.Deserialize<ColdInfo>(File.ReadAllText(path))!;
        var contract = WorkflowEventContract.Create(EventName.Create("cold-handoff"), new EventContractVersion(1));
        var correlation = CorrelationId.Create("cold");
        var definition = Workflow.Durable<string>(DefinitionId.Parse(info.Definition), DefinitionVersion.Initial)
            .Init<string>(input => input).Wait(contract, _ => correlation).End().Build();
        DurableWorkflowRuntime Runtime(IWorkflowEventStore store)
        {
            var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(new DurableCommandRuntime(store)
            { AuthorityPort = fixture.EventStore as IInstanceAuthorityStore }), new DurableDefinitionRegistry(),
                TimeProvider.System, projectionStore: fixture.ProjectionStore);
            runtime.RegisterDefinition(definition);
            return runtime;
        }
        InstanceId id;
        if (stage == "seed")
        {
            var start = await Runtime(fixture.EventStore).StartOrGetAsync<string, string>("cold-" + Guid.NewGuid(),
                definition.DefinitionId, definition.DefinitionVersion, "input", token);
            id = start.InstanceId;
            var initial = await fixture.OutboxStore.ClaimAsync(100, token);
            initial.Should().NotBeEmpty();
            foreach (var signal in initial)
                (await fixture.OutboxStore.MarkAsync(signal.OutboxRecordId, signal.DispatchAttempt, OutboxRecordState.Dispatched, token)).Should().BeTrue();
            var normalized = DurableInboundEventNormalizer.Normalize(WorkflowInboundEvent.Create(contract,
                EventId.Create(Guid.NewGuid().ToString()), correlation, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(id)));
            (await fixture.InboxStore.AcceptAsync(new InboxAcceptance(normalized.Envelope, normalized.Fingerprint, DateTimeOffset.UtcNow), token))
                .Disposition.Should().Be(InboxAcceptanceCommitDisposition.Accepted);
            var journal = await fixture.EventStore.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
            info = info with { Instance = id.ToString(), Event = normalized.Envelope.EventId.ToString(),
                Wait = journal.OfType<WorkflowWaitRegisteredEvent>().Single().WaitId.ToString() };
        }
        else
        {
            id = InstanceId.Parse(info.Instance!);
            var record = (await fixture.InboxStore.GetByEventIdAsync(EventId.Create(info.Event!), token)).Value;
            var snapshot = await fixture.InboxStore.GetMatchSnapshotAsync(new InboxMatchRequest(id, definition.DefinitionId,
                contract.EventName, contract.Version, correlation), token);
            if (stage == "fault")
            {
                record.State.Should().Be(InboxRecordState.Received);
                var probe = new DurableHandoffPortProbe(fixture) { Inner = fixture.EventStore };
                ProviderCommitBatch? candidate = null;
                probe.Append = async (batch, ct) =>
                {
                    candidate = batch;
                    if (cut == Cut.AfterMatchApplyBeforeReply)
                        (await fixture.EventStore.AppendAsync(batch, ct)).IsSuccess.Should().BeTrue();
                    throw new IOException("D02 intentional cold lost reply");
                };
                try
                {
                    await Runtime(probe).RaiseFacadeEventAsync(id, record.Envelope!, token, false, record.EnvelopeFingerprint, snapshot);
                    throw new InvalidOperationException("D02 fault injection was not reached");
                }
                catch (IOException failure) when (failure.Message == "D02 intentional cold lost reply") { }
                var signal = candidate!.OutboxRecords.Single(o => o.Kind == OutboxKinds.Continue).OutboxRecordId;
                info = info with { Candidate = signal.ToString() };
                var current = await fixture.OutboxStore.GetStateAsync(signal, token);
                current.HasValue.Should().Be(cut == Cut.AfterMatchApplyBeforeReply);
                if (current.HasValue) current.Value.Should().Be(OutboxRecordState.Pending);
            }
            else if (stage == "recover")
            {
                OutboxRecordId winner;
                if (cut == Cut.BeforeMatchApply)
                {
                    record.State.Should().Be(InboxRecordState.Received);
                    var probe = new DurableHandoffPortProbe(fixture) { Inner = fixture.EventStore };
                    ProviderCommitBatch? candidate = null;
                    probe.Append = async (batch, ct) => { candidate = batch; return await fixture.EventStore.AppendAsync(batch, ct); };
                    var inboxPump = new DurableInboxContinuationPump(fixture.InboxStore, fixture.ProjectionStore, Runtime(probe));
                    (await inboxPump.PumpOnceAsync(100, token)).Should().Be(1, "D02 cold replacement discovers Received without broker input");
                    winner = candidate!.OutboxRecords.Single(o => o.Kind == OutboxKinds.Continue).OutboxRecordId;
                    (await fixture.OutboxStore.GetStateAsync(new OutboxRecordId(Guid.Parse(info.Candidate!)), token)).HasValue.Should().BeFalse();
                }
                else
                {
                    record.State.Should().Be(InboxRecordState.Applied);
                    winner = new OutboxRecordId(Guid.Parse(info.Candidate!));
                }
                winning = winner;
                (await fixture.OutboxStore.GetStateAsync(winner, token)).Value.Should().Be(OutboxRecordState.Pending,
                    "D02 cold exact match continuation must own recovery");
                var processor = new DurableCommandProcessor(fixture.EventStore);
                var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System,
                    projectionStore: fixture.ProjectionStore);
                runtime.RegisterDefinition(definition);
                var pump = new DurableContinuationPump(fixture.OutboxStore, runtime, processor, inboxStore: fixture.InboxStore);
                (await pump.PumpOnceAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token))
                    .Should().BePositive();
                (await fixture.OutboxStore.GetStateAsync(winner, token)).Value.Should().Be(OutboxRecordState.Dispatched);
                if (cut == Cut.BeforeMatchApply)
                    (await fixture.OutboxStore.GetStateAsync(new OutboxRecordId(Guid.Parse(info.Candidate!)), token)).HasValue.Should().BeFalse();
            }
            else throw new ArgumentException("Unknown cold stage");
        }
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(info));
        var all = await fixture.EventStore.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        var inbox = (await fixture.InboxStore.GetByEventIdAsync(EventId.Create(info.Event!), token)).Value;
        var matches = all.OfType<WorkflowWaitMatchedEvent>().ToArray();
        var consumed = all.OfType<WorkflowResumeConsumedEvent>().ToArray();
        var completed = all.OfType<WorkflowCompletedEvent>().ToArray();
        var applied = stage == "recover" || (stage == "fault" && cut == Cut.AfterMatchApplyBeforeReply);
        matches.Should().HaveCount(applied ? 1 : 0);
        if (applied) { matches[0].WaitId.ToString().Should().Be(info.Wait); matches[0].MatchedEventId.ToString().Should().Be(info.Event); }
        consumed.Should().HaveCount(stage == "recover" ? 1 : 0);
        if (consumed.Length != 0) consumed[0].WaitId.ToString().Should().Be(info.Wait);
        var aggregate = await new DurableAggregateLoader(fixture.EventStore).LoadAsync(id, token);
        aggregate.WaitState.ActiveWaits.Should().HaveCount(applied ? 0 : 1);
        aggregate.WaitState.PendingResumes.Should().HaveCount(stage == "fault" && applied ? 1 : 0);
        if (aggregate.WaitState.ActiveWaits.Count != 0) aggregate.WaitState.ActiveWaits.Single().WaitId.ToString().Should().Be(info.Wait);
        if (aggregate.WaitState.PendingResumes.Count != 0)
        {
            var pending = aggregate.WaitState.PendingResumes.Single();
            pending.WaitId.ToString().Should().Be(info.Wait); pending.MatchedEventId.ToString().Should().Be(info.Event);
        }
        if (stage == "recover") (await fixture.ProjectionStore.GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.Should().HaveCount(stage == "recover" ? 1 : 0);
        inbox.State.Should().Be(applied ? InboxRecordState.Applied : InboxRecordState.Received);
        inbox.HandoffFailureCount.Should().Be(0); inbox.PoisonCode.Should().BeNull();
        return new { stage, cut = cut.ToString(), processId = Environment.ProcessId, instanceId = info.Instance,
            eventId = info.Event, waitId = info.Wait, candidateId = info.Candidate,
            winningId = winning?.ToString(), winningState = winning is { } w ? (await fixture.OutboxStore.GetStateAsync(w, token)).Value.ToString() : null,
            active = aggregate.WaitState.ActiveWaits.Count, pending = aggregate.WaitState.PendingResumes.Count, matches = matches.Length,
            consumed = consumed.Length, completed = completed.Length, inboxState = inbox.State.ToString(), success = true };
    }

    private sealed record ColdInfo(string Definition, string? Instance, string? Event, string? Wait, string? Candidate);

}
