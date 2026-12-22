using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableResumeMetadataTests
{
    private static readonly DateTimeOffset Original = new(2026, 11, 1, 10, 11, 12, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset Matched = new(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);
    private static readonly EventId InputId = EventId.Create("metadata-E");
    private static readonly EventId CauseId = EventId.Create("metadata-C");
    private static readonly CorrelationId Correlation = CorrelationId.Create("metadata-R");
    private static readonly WorkflowEventContract<Payload> Typed = WorkflowEventContract<Payload>.Create(EventName.Create("metadata-v7"), new EventContractVersion(7));
    private static readonly WorkflowEventContract Untyped = WorkflowEventContract.Create(Typed.EventName, Typed.Version);
    public static TheoryData<bool, bool, bool, bool> Matrix
    {
        get
        {
            var rows = new TheoryData<bool, bool, bool, bool>();
            foreach (var dynamic in new[] { false, true })
            foreach (var typed in new[] { false, true })
            foreach (var buffered in new[] { false, true })
            foreach (var cause in new[] { false, true }) rows.Add(dynamic, typed, buffered, cause);
            return rows;
        }
    }

    [Fact]
    public async Task Issue84_OwnerCommittedAfterEmptyProjectionReadFencesStaleRegistration()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        using var services = Services(new Recorder());
        var clock = new Clock(Matched);
        var first = Runtime(store, services, clock);
        var second = Runtime(store, services, clock);
        var flow = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Wait(Untyped, _ => Correlation).End().Build();
        first.RegisterDefinition(flow);
        second.RegisterDefinition(flow);
        InstanceId? winner = null;
        store.AfterWaitRead = async () =>
        {
            store.AfterWaitRead = null;
            var started = await second.StartOrGetAsync<string, State>("winner", flow.DefinitionId, flow.DefinitionVersion, "input", token);
            await Until(() => Active(store, started.InstanceId), second, started.InstanceId);
            winner = started.InstanceId;
        };
        try
        {
            var stale = await first.StartOrGetAsync<string, State>("stale", flow.DefinitionId, flow.DefinitionVersion, "input", token);
            await first.DriveAsync(stale.InstanceId, token);
        }
        catch (AmbiguousWaitRegistrationException) { }
        winner.Should().NotBeNull();
        var owners = await store.FindActiveWaitsAsync(flow.DefinitionId, Untyped.EventName, Correlation, token);
        owners.Should().ContainSingle().Which.InstanceId.Should().Be(winner);
    }

    [Fact]
    [Trait("AC", "DR-AC-033")]
    public async Task RolloverConsumesOnlyMatchedApprovalAndRetainsOriginalTimer()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(Matched);
        using var store = new DurableTestStore(clock);
        using var services = Services(new Recorder());
        var runtime = Runtime(store, services, clock);
        var flow = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).CompleteWithin(TimeSpan.FromMinutes(5))
            .Wait(Untyped, _ => Correlation).ContinueAsNew(s => s.Value).Build();
        runtime.RegisterDefinition(flow);
        var begun = await runtime.StartOrGetAsync<string, State>("rollover", flow.DefinitionId, flow.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var before = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState;
        var timer = before.ActiveTimers.Single();
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, driveAfterAcceptance: false);
        await ingress.AcceptAsync(WorkflowInboundEvent.Create(Untyped, InputId, Correlation, null, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId)), token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var journal = await Events(store, begun.InstanceId);
        var consume = journal.OfType<WorkflowResumeConsumedEvent>().Single();
        consume.WaitId.Should().Be(before.ActiveWaits.Single().WaitId);
        consume.CommandId.Should().Be(journal.OfType<WorkflowContinuedAsNewEvent>().Single().CommandId);
        var after = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState;
        after.PendingResumes.Should().BeEmpty();
        after.ActiveTimers.Single().Should().BeEquivalentTo(timer);
        clock.Now = Matched.AddMinutes(5);
        var due = await DurableTimerDelivery.ClaimAsync(store.TimerScheduler, 10, TimeSpan.FromMinutes(1), token);
        due.Single().Command.TimerId.Should().Be(timer.TimerId);
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    [Trait("AC", "AC-643")]
    public async Task OriginalMetadataAndExactPayloadBinding_SurviveMatchedTailAndZeroTailCheckpoint(bool dynamic, bool typed, bool buffered, bool cause)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = typed };
        using var services = Services(recorder);
        var clock = new Clock(Matched);
        var runtime = Runtime(store, services, clock);
        var start = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State()).Then<Gate>();
        var definition = (dynamic ? start.Then<DynamicWait>() : start.Wait(typed ? Typed : Untyped, _ => Correlation))
            .Then<Capture>().Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("metadata", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        if (!buffered) await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        else (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Should().BeEmpty("delivery must precede registration");
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, driveAfterAcceptance: false);
        var accepted = typed
            ? await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, cause ? CauseId : null, Original,
                new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token)
            : await ingress.AcceptAsync(WorkflowInboundEvent.Create(Untyped, InputId, Correlation, cause ? CauseId : null, Original,
                new WorkflowEventRoute.Direct(begun.InstanceId)), token);
        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(buffered ? InboxRecordState.Received : InboxRecordState.Applied);
        if (!buffered)
        {
            var before = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
            (await store.LoadTailAsync(new WorkflowStreamId(begun.InstanceId), before.StreamVersion, token))
                .OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle("active delivery is a matched tail, not a checkpoint");
        }
        await Until(async () => (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState.PendingResumes.Count == 1, runtime, begun.InstanceId);
        recorder.Seen.Should().BeEmpty("registration/match precedes business entry");
        var beforeAdmission = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        var beforeEnvelope = DurableExecutionEnvelopeV2.Deserialize(beforeAdmission.Payload);
        if (!beforeEnvelope.Fibers.Any(f => f.ResumeFromWaitId != null && f.AttemptInFlight))
            await runtime.DriveAsync(begun.InstanceId, token);
        recorder.Seen.Should().BeEmpty("one-command attempt admission must checkpoint before business entry");
        recorder.Attempts.Should().BeEmpty("[D01.admission.no-body] no consuming business invocation precedes the admitted checkpoint");
        var pending = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        (await store.LoadTailAsync(new WorkflowStreamId(begun.InstanceId), pending.StreamVersion, token)).Should().BeEmpty("explicit materialized zero-tail cut");
        var pendingRow = pending.RuntimeState.PendingResumes.Single();
        pendingRow.OriginalOccurredAt.Should().Be(Original.ToUniversalTime(), "[D01.occurrence.pending]");
        pendingRow.OriginalOccurredAt!.Value.Offset.Should().Be(TimeSpan.Zero);
        pendingRow.OriginalCausationEventId.Should().Be(cause ? CauseId : null, "[D01.cause.pending]");
        var pendingEnvelope = DurableExecutionEnvelopeV2.Deserialize(pending.Payload);
        var owner = pendingEnvelope.OwnedObligations.Single(o => o.ObligationId == pendingRow.WaitId.ToString());
        owner.Kind.Should().Be(DurableOwnedObligationKind.PendingResume);
        var expectedBinding = typed ? "orcacore-resume-payload-v1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(typeof(Payload).AssemblyQualifiedName!))) : "orcacore-resume-payload-v1:none";
        owner.PayloadTypeBinding.Should().Be(expectedBinding);
        var admitted = pendingEnvelope.Fibers.Single(f => f.FiberId == owner.FiberId);
        admitted.ResumeFromWaitId.Should().Be(pendingRow.WaitId.ToString(), "[D01.admission.resume-reference]");
        admitted.AttemptInFlight.Should().BeTrue();
        admitted.RetryAttempt.Should().Be(1);
        var matched = (await Events(store, begun.InstanceId)).OfType<WorkflowWaitMatchedEvent>().Single();
        matched.OccurredAt.Should().Be(Matched);
        matched.EventId.Should().NotBe(InputId).And.NotBe(CauseId);
        matched.MatchedEventId.Should().Be(InputId);
        matched.CausationId.Value.Should().Be(matched.CommandId.Value);
        // New registry/runtime instances recover the exact materialized pending checkpoint.
        using var replacementServices = Services(recorder);
        var replacement = Runtime(store, replacementServices, new Clock(Matched.AddDays(3)));
        replacement.RegisterDefinition(definition);
        await Until(async () => (await store.GetAsync(begun.InstanceId, token)).Value.Status == WorkflowInstanceStatus.Completed, replacement, begun.InstanceId);
        var envelope = recorder.Seen.Should().ContainSingle().Subject;
        envelope.EventId.Should().Be(InputId);
        envelope.CorrelationId.Should().Be(Correlation);
        envelope.EventContract.EventName.Should().Be(Typed.EventName);
        envelope.EventContract.Version.Should().Be(new EventContractVersion(7));
        envelope.OccurredAt.Should().Be(Original.ToUniversalTime());
        envelope.OccurredAt.Offset.Should().Be(TimeSpan.Zero);
        envelope.CausationEventId.Should().Be(cause ? CauseId : null, "[D01.cause.consumer]");
        recorder.Following.Should().Equal(false);
        if (typed)
        {
            recorder.Value.Should().Be("independent");
            recorder.SecondValue.Should().Be("independent", "repeated fixed-codec materializations are detached");
            recorder.WrongType.Should().BeOfType<ArgumentException>("[D01.type.wrong] a JSON-compatible nominally distinct type must reject");
        }
        else
        {
            recorder.Value.Should().BeNull();
            recorder.ActualPayloadError.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("does not contain a payload");
            recorder.WrongType.Should().BeOfType<InvalidOperationException>();
        }
        recorder.WrongName.Should().BeOfType<ArgumentException>();
        recorder.WrongVersion.Should().BeOfType<ArgumentException>();
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(InboxRecordState.Applied);
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle(e => e.WaitId.Equals(matched.WaitId));
        (await Aggregate(store, begun.InstanceId)).WaitState.PendingResumes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 60)]
    [InlineData(true, 60)]
    [Trait("AC", "AC-645")]
    public async Task EnteredRetry_ConsumesBeforeParkingAndKeepsOperationIdentity(bool dynamic, int seconds)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(Matched);
        using var store = new DurableTestStore(clock);
        var recorder = new Recorder { Typed = true, FailFirst = true };
        using var services = Services(recorder);
        var runtime = Runtime(store, services, clock);
        var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var definition = (dynamic ? builder.Then<DynamicWait>() : builder.Wait(Typed, _ => Correlation))
            .Then<Capture>().WithRetry(maxAttempts: 2, fixedDelay: TimeSpan.FromSeconds(seconds)).Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("retry", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        (await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        for (var n = 0; n < 40 && recorder.Attempts.Count == 0; n++) await runtime.DriveAsync(begun.InstanceId, token);
        recorder.Attempts.Should().NotBeEmpty("the entered consumer must run");
        if (seconds > 0) recorder.Attempts.Should().ContainSingle("the timer is still in the future");
        var checkpoint = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        checkpoint.RuntimeState.PendingResumes.Should().BeEmpty("[D01.retry.pending-empty] retry must consume before timer advancement");
        var committedMatches = (await Events(store, begun.InstanceId)).OfType<WorkflowWaitMatchedEvent>().ToArray();
        var consumed = (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Subject;
        consumed.WaitId.Should().Be(committedMatches.Single().WaitId);
        if (seconds > 0)
        {
            var scheduled = (await Events(store, begun.InstanceId)).OfType<WorkflowTimerScheduledEvent>().Should().ContainSingle().Subject;
            scheduled.CommandId.Should().Be(consumed.CommandId, "timer parking and exact consumption must share one commit command");
        }
        (await Aggregate(store, begun.InstanceId)).WaitState.PendingResumes.Should().BeEmpty();
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        envelope.Fibers.Should().OnlyContain(f => f.ResumeFromWaitId == null);
        envelope.OwnedObligations.Should().NotContain(o => o.Kind == DurableOwnedObligationKind.PendingResume);
        if (seconds > 0)
        {
            checkpoint.RuntimeState.ActiveTimers.Should().ContainSingle();
            recorder.Attempts.Should().HaveCount(1);
            clock.Now = clock.Now.AddSeconds(seconds);
            var due = await DurableTimerDelivery.ClaimAsync(store.TimerScheduler, 10, TimeSpan.FromMinutes(1), token);
            due.Should().ContainSingle();
            foreach (var fire in due)
            {
                (await new DurableCommandProcessor(store).ProcessAsync(fire.Command, token)).Outcome.Should().Be(DurableCommandOutcome.Committed);
                (await fire.CompleteAsync(token)).Should().BeTrue();
            }
        }
        using var replacementServices = Services(recorder);
        var replacement = Runtime(store, replacementServices, clock);
        replacement.RegisterDefinition(definition);
        await Until(() => Task.FromResult(recorder.Following.Count == 1), replacement, begun.InstanceId);
        recorder.Attempts.Select(x => x.AttemptNumber).Should().Equal(1, 2);
        recorder.Attempts.Select(x => x.OperationId).Distinct().Should().ContainSingle();
        recorder.AttemptHasResume.Should().Equal(true, false);
        recorder.Following.Should().Equal(false);
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, "legacy")]
    [InlineData(true, "legacy")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    [InlineData(false, "malformed")]
    [InlineData(true, "malformed")]
    [InlineData(false, "conflict")]
    [InlineData(true, "conflict")]
    [InlineData(false, "duplicate")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "fiber")]
    [InlineData(true, "fiber")]
    [Trait("AC", "AC-644")]
    public async Task PersistedBinding_IsValidatedAgainstTheExactOwnedWait(bool dynamic, string marker)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var runtime = Runtime(store, services, new Clock(Matched));
        var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var definition = (dynamic ? builder.Then<DynamicWait>() : builder.Wait(Typed, _ => Correlation)).Then<Capture>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("binding", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token);
        await Until(async () => (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState.PendingResumes.Count == 1, runtime, begun.InstanceId);
        var checkpoint = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        envelope.OwnedObligations.Should().ContainSingle(o => o.PayloadTypeBinding != null && o.Kind == DurableOwnedObligationKind.PendingResume);
        var replacement = envelope with
        {
            OwnedObligations = envelope.OwnedObligations.Select(o => o.Kind == DurableOwnedObligationKind.PendingResume ? o with
            {
                FiberId = marker == "fiber" ? "wrong-fiber" : o.FiberId,
                PayloadTypeBinding = marker switch
                {
                    "legacy" => null,
                    "unknown" => "orcacore-resume-payload-v2:none",
                    "malformed" => "orcacore-resume-payload-v1:NOT-HEX",
                    "conflict" => "orcacore-resume-payload-v1:none",
                    _ => o.PayloadTypeBinding
                }
            } : o).ToArray()
        };
        if (marker == "duplicate") replacement = replacement with { OwnedObligations = [.. replacement.OwnedObligations, replacement.OwnedObligations.Single(o => o.Kind == DurableOwnedObligationKind.PendingResume)] };
        var rewrite = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(begun.InstanceId), ExpectedVersion = checkpoint.StreamVersion,
            Checkpoint = checkpoint with
            {
                Payload = replacement.Serialize(),
                RuntimeState = marker == "legacy" ? checkpoint.RuntimeState with
                {
                    PendingResumes = checkpoint.RuntimeState.PendingResumes.Select(p => p with { OriginalOccurredAt = null, OriginalCausationEventId = null }).ToArray()
                } : checkpoint.RuntimeState
            }
        }, token);
        rewrite.IsSuccess.Should().BeTrue();
        using var replacementServices = Services(recorder);
        var cold = Runtime(store, replacementServices, new Clock(Matched.AddDays(4)));
        cold.RegisterDefinition(definition);
        var failure = await Record.ExceptionAsync(async () =>
        {
            for (var n = 0; n < 4; n++) await cold.DriveAsync(begun.InstanceId, token);
        });
        if (marker is "unknown" or "malformed" or "duplicate" or "fiber" || (!dynamic && marker == "conflict"))
        {
            failure.Should().BeOfType<InvalidOperationException>();
            recorder.Seen.Should().BeEmpty("invalid persisted proof is rejected before business dispatch");
        }
        else failure.Should().BeNull();
        if (!dynamic && marker == "legacy")
        {
            recorder.Value.Should().Be("independent", "legacy structural recovery has a trusted exact authored descriptor");
            var legacy = recorder.Seen.Should().ContainSingle().Subject;
            legacy.OccurredAt.Should().Be(Matched);
            legacy.CausationEventId.Should().BeNull();
        }
        else
        {
            recorder.Value.Should().BeNull("missing dynamic or conflicting proof cannot authorize materialization");
            var journal = await Events(store, begun.InstanceId);
            journal.OfType<WorkflowStepCompletedEvent>().Should().NotContain(e => e.StepPath == "root/2");
            if (failure is null)
            {
                journal.OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.StepPath.Should().Be("root/2");
                recorder.ActualPayloadError.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("durable awaited binding");
            }
        }
    }

    [Theory]
    [InlineData("structural", false)]
    [InlineData("dynamic", false)]
    [InlineData("structural", true)]
    [InlineData("dynamic", true)]
    [InlineData("dynamic", false, false)]
    [Trait("AC", "AC-646")]
    public async Task ActualOldWriterBytes_ReplayMatchedTailOrMaterializedPendingWithoutInventingOriginalFields(
        string label, bool materialized, bool migrateManifest = true)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = LegacyFolder();
        var runtimeState = System.Text.Json.JsonSerializer.Deserialize<WorkflowRuntimeCheckpointState>(File.ReadAllBytes(Path.Combine(folder, label + (materialized ? "-pending-runtime.json" : "-active-runtime.json"))),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var bytes = File.ReadAllBytes(Path.Combine(folder, label + (materialized ? "-pending-envelope.json" : "-active-envelope.json")));
        var envelope = DurableExecutionEnvelopeV2.Deserialize(bytes);
        var matched = (WorkflowWaitMatchedEvent)global::OrcaCore.Abstractions.Serialization.WorkflowEventCodec.Deserialize("WorkflowWaitMatchedEvent", File.ReadAllText(Path.Combine(folder, label + "-matched.json")));
        var registered = (WorkflowWaitRegisteredEvent)global::OrcaCore.Abstractions.Serialization.WorkflowEventCodec.Deserialize("WorkflowWaitRegisteredEvent", File.ReadAllText(Path.Combine(folder, label + "-registered.json")));
        using var store = new DurableTestStore();
        var observation = new LegacyObservation();
        using var services = new ServiceCollection().AddSingleton(observation).AddTransient<LegacyWaitStep>().AddTransient<LegacyConsumer>().BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(services);
        var legacy = Workflow.Durable<LegacyState>(envelope.PlanBinding.DefinitionId, envelope.PlanBinding.DefinitionVersion).Init<string>(_ => new LegacyState());
        var definition = (label == "dynamic" ? legacy.Then<LegacyWaitStep>() : legacy.Wait(LegacyContracts.Typed, _ => LegacyContracts.Correlation)).Then<LegacyConsumer>().End().Build();
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store), registry, new Clock(Matched.AddDays(8)), new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
        runtime.RegisterDefinition(definition);
        registry.ResolveExecutor(definition.DefinitionId, definition.DefinitionVersion, envelope.PlanBinding.PlanFingerprint).Should().NotBeNull("the original global type and plan identities must match before importing untouched bytes");
        envelope.PlanBinding.ContractDigest.Should().BeNull();
        if (migrateManifest)
        {
            // This fixture owns the exact old definition. Add only its independently
            // verified manifest digest. Leave the legacy resume fields byte-for-byte intact.
            var digest = registry.ResolveBinding(definition.DefinitionId, definition.DefinitionVersion)!.ContractDigest;
            digest.Should().NotBeNullOrEmpty();
            const string binding = "\"planBinding\":{";
            var migrated = Encoding.UTF8.GetString(bytes).Replace(binding,
                binding + $"\"contractDigest\":\"{digest}\",", StringComparison.Ordinal);
            bytes = Encoding.UTF8.GetBytes(migrated);
            DurableExecutionEnvelopeV2.Deserialize(bytes).PlanBinding.ContractDigest.Should().Be(digest);
        }
        // This fragment import also authors its missing genesis fact explicitly. Its
        // time/ID and rebased W2/W3 are synthetic. Production retains genesis.
        var origin = registered.OccurredAt.AddHours(-1);
        var started = new WorkflowStartedEvent
        {
            EventId = EventId.Create("g09-import-start-" + Guid.NewGuid().ToString()),
            CommandId = CommandId.New(), CausationId = CausationId.New(),
            InstanceId = envelope.InstanceId, OccurredAt = origin,
            DefinitionId = definition.DefinitionId, DefinitionVersion = definition.DefinitionVersion
        };
        var version = new StreamVersion(materialized ? 3 : 2);
        var write = new CheckpointWrite(envelope.InstanceId, version, DurableExecutionEnvelopeV2.ContentType, bytes)
        {
            RuntimeState = runtimeState, DefinitionId = definition.DefinitionId, DefinitionVersion = definition.DefinitionVersion,
            Status = materialized ? WorkflowInstanceStatus.Running : WorkflowInstanceStatus.Waiting
        };
        (await store.AppendAsync(new ProviderCommitBatch { StreamId = new WorkflowStreamId(envelope.InstanceId), ExpectedVersion = StreamVersion.Empty,
            Events = materialized ? [started, registered, matched] : [started, registered], Checkpoint = write }, token)).IsSuccess.Should().BeTrue();
        if (!materialized)
            (await store.AppendAsync(new ProviderCommitBatch { StreamId = new WorkflowStreamId(envelope.InstanceId), ExpectedVersion = version, Events = [matched] }, token)).IsSuccess.Should().BeTrue();
        (await store.LoadTailAsync(new WorkflowStreamId(envelope.InstanceId), version, token)).Should().HaveCount(materialized ? 0 : 1);
        (await Aggregate(store, envelope.InstanceId)).CreatedAt.Should().Be(origin);
        if (!migrateManifest)
        {
            (await runtime.DriveAsync(envelope.InstanceId, DurableDriveMode.Required, token))
                .Outcome.Should().Be(DurableSegmentOutcome.Parked);
            (await Aggregate(store, envelope.InstanceId)).ParkReason.Should().Be(DurableParkReason.VersionBinding);
            observation.Calls.Should().Be(0);
            (await Events(store, envelope.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
            return;
        }
        await Until(() => Task.FromResult(observation.Calls == 1), runtime, envelope.InstanceId);
        observation.Envelope.Should().NotBeNull("[D01.legacy.resume-envelope] legacy first consumer must own its matched envelope");
        var seen = observation.Envelope!;
        seen.EventId.Should().Be(EventId.Create("legacy-" + label + "-E"));
        seen.OccurredAt.Should().Be(Matched, "[D01.legacy.occurrence]");
        seen.OccurredAt.Offset.Should().Be(TimeSpan.Zero);
        seen.CausationEventId.Should().BeNull();
        if (label == "structural") { observation.Value.Should().Be("legacy-value"); observation.Error.Should().BeNull(); }
        else { observation.Value.Should().BeNull("[D01.legacy.dynamic-payload]"); observation.Error.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("durable awaited binding"); }
        (await Events(store, envelope.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which.WaitId.Should().Be(matched.WaitId);
        (await Aggregate(store, envelope.InstanceId)).WaitState.PendingResumes.Should().BeEmpty();
        (await store.GetAsync(envelope.InstanceId, token)).Value.CreatedAt.Should().Be(origin);
    }

    private static string LegacyFolder()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "verification", "tla", "durable-coverage", "fixtures", "D01-legacy");
            if (Directory.Exists(path)) return path;
        }
        throw new DirectoryNotFoundException("D01 genuine legacy bytes must be available.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-645")]
    public async Task OrdinaryDelay_PreservesPendingMetadataUntilItsEligibleConsumer(bool dynamic)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(Matched);
        using var store = new DurableTestStore(clock);
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var runtime = Runtime(store, services, clock);
        var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var definition = (dynamic ? builder.Then<DynamicWait>() : builder.Wait(Typed, _ => Correlation))
            .Delay(TimeSpan.FromMinutes(1)).Then<Capture>().Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("delay", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token);
        await Until(async () => (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState.ActiveTimers.Count == 1, runtime, begun.InstanceId);
        var checkpoint = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        checkpoint.RuntimeState.PendingResumes.Should().ContainSingle().Which.OriginalCausationEventId.Should().Be(CauseId);
        DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations.Should().ContainSingle(o => o.Kind == DurableOwnedObligationKind.PendingResume && o.PayloadTypeBinding != null);
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
        recorder.Seen.Should().BeEmpty();
        clock.Now = clock.Now.AddMinutes(1);
        var due = await DurableTimerDelivery.ClaimAsync(store.TimerScheduler, 10, TimeSpan.FromMinutes(1), token);
        due.Should().ContainSingle();
        foreach (var fire in due)
        {
            await new DurableCommandProcessor(store).ProcessAsync(fire.Command, token);
            (await fire.CompleteAsync(token)).Should().BeTrue();
        }
        using var replacementServices = Services(recorder);
        var cold = Runtime(store, replacementServices, clock);
        cold.RegisterDefinition(definition);
        await Until(() => Task.FromResult(recorder.Following.Count == 1), cold, begun.InstanceId);
        var seen = recorder.Seen.Should().ContainSingle().Subject;
        seen.OccurredAt.Should().Be(Original.ToUniversalTime());
        seen.CausationEventId.Should().Be(CauseId);
        recorder.Value.Should().Be("independent");
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Fact]
    [Trait("AC", "AC-643")]
    public async Task DuplicateAndChangedCause_CannotConsumeAnEquivalentSuccessorWait()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var runtime = Runtime(store, services, new Clock(Matched));
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State())
            .Wait(Typed, _ => Correlation).Then<Capture>().Then<DynamicWait>().Then<Capture>().Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("successor", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var first = (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Single().WaitId;
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        WorkflowInboundEvent<Payload> Input(EventId id, EventId cause, string value) => WorkflowInboundEvent<Payload>.Create(Typed, id, Correlation, cause, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = value });
        (await ingress.AcceptAsync(Input(InputId, CauseId, "independent"), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        await Until(async () => recorder.Seen.Count == 1 && await Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var next = (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Single().WaitId;
        next.Should().NotBe(first);
        (await ingress.AcceptAsync(Input(InputId, CauseId, "independent"), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
        (await ingress.AcceptAsync(Input(InputId, EventId.Create("different-C"), "independent"), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Rejected>().Which.Reason.Should().BeOfType<WorkflowEventAcceptanceRejection.EventConflict>();
        (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Should().ContainSingle().Which.WaitId.Should().Be(next);
        var second = EventId.Create("metadata-E2");
        (await ingress.AcceptAsync(Input(second, EventId.Create("C2"), "second"), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        await Until(() => Task.FromResult(recorder.Following.Count == 1), runtime, begun.InstanceId);
        recorder.Seen.Select(e => e.EventId).Should().Equal(InputId, second);
        recorder.Seen.Last().CausationEventId.Should().Be(EventId.Create("C2"));
        recorder.Seen[0].GetPayload(Typed).Value.Should().Be("independent");
        recorder.Seen[1].GetPayload(Typed).Value.Should().Be("second");
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(InboxRecordState.Applied);
        (await store.GetByEventIdAsync(second, token)).Value.State.Should().Be(InboxRecordState.Applied);
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Select(e => e.WaitId).Should().Equal(first, next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-643")]
    public async Task Publication_UsesConsumedEventIdentityRatherThanItsOriginalCause(bool hasCause)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var clock = new Clock(Matched);
        var runtime = Runtime(store, services, clock);
        var outgoing = WorkflowEventContract.Create(EventName.Create("published-after-resume"), new EventContractVersion(3));
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State())
            .Wait(Typed, _ => Correlation).Then<Capture>().Publish(outgoing, _ => Correlation).End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("publication", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, hasCause ? CauseId : null, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token);
        await Until(() => Task.FromResult(recorder.Seen.Count == 1), runtime, begun.InstanceId);
        clock.Now = Matched.AddDays(5);
        await Until(async () => (await store.GetAsync(begun.InstanceId, token)).Value.Status == WorkflowInstanceStatus.Completed, runtime, begun.InstanceId);
        var claimed = await store.ClaimAsync(new OutboxClaimRequest(10, clock.Now, TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) }, token);
        var sent = global::OrcaCore.Engine.Durable.Outbox.DurableWorkflowOutboundEventCodec.Decode(claimed.Should().ContainSingle().Subject.Payload);
        sent.CausationEventId.Should().Be(InputId.Value);
        sent.OccurredAt.Should().Be(clock.Now);
        recorder.Seen.Single().CausationEventId.Should().Be(hasCause ? CauseId : null);
    }

    [Fact]
    [Trait("AC", "AC-644")]
    public async Task KernelMatchWithoutInboundEnvelope_UsesRegisteredWaitAndStoredMatchTime()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = false };
        using var services = Services(recorder);
        var runtime = Runtime(store, services, new Clock(Matched));
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State())
            .Wait(Untyped, _ => Correlation).Then<Capture>().Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("kernel", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        var wait = (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Single();
        (await new DurableCommandProcessor(store).ProcessAsync(new DurableWaitMatchedCommand(CommandId.New(), begun.InstanceId, Matched, wait.WaitId, InputId), token))
            .Outcome.Should().Be(DurableCommandOutcome.Committed);
        await Until(() => Task.FromResult(recorder.Following.Count == 1), runtime, begun.InstanceId);
        var seen = recorder.Seen.Should().ContainSingle().Subject;
        seen.EventContract.EventName.Should().Be(Untyped.EventName);
        seen.EventContract.Version.Should().Be(Untyped.Version);
        seen.CorrelationId.Should().Be(Correlation);
        seen.OccurredAt.Should().Be(Matched);
        seen.CausationEventId.Should().BeNull();
        recorder.WrongType.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("does not contain a payload");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByteOnlyHandoff_PreservesTheOriginalDynamicReaderAcrossWorkerReplacement(bool expire)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(Matched);
        using var store = new DurableTestStore(clock);
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).CompleteWithin(TimeSpan.FromMinutes(1)).Then<DynamicWait>().Then<Capture>().End().Build();

        (DurableWorkflowRuntime Runtime, DurableCommandProcessor Processor) Host<T>(WorkflowEventContract<T> reader)
        {
            var contracts = new DurableContractBindings(store.ContractCatalog,
                [new EventAdapterMapping(reader, false, typeof(T))]);
            contracts.InstallReaders();
            var registry = new DurableDefinitionRegistry(services) { Contracts = contracts, Partition = "default" };
            var processor = new DurableCommandProcessor(store.Events) { Definitions = registry };
            return (new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store), processor);
        }

        var original = Host(Typed);
        original.Runtime.RegisterDefinition(definition);
        var start = await original.Runtime.StartOrGetAsync<string, State>("handoff", definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = start.InstanceId;
        await Until(() => Active(store, id), original.Runtime, id);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        var activation = WorkerActivation.From(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload))!;
        activation.Readers.Should().ContainSingle();

        // This callback understands the wire schema, without the original DTO or workflow code.
        var renamed = WorkflowEventContract<OtherPayload>.Create(Typed.EventName, Typed.Version);
        var old = Host(renamed);
        var ingress = new DurableWorkflowEventIngressCore(old.Runtime, store, store.Inbox);
        var inbound = WorkflowInboundEvent<OtherPayload>.Create(renamed, InputId, Correlation, CauseId,
            Original, new WorkflowEventRoute.Direct(id), new OtherPayload { Value = "detached" });
        (await ingress.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(InboxRecordState.Applied);

        old.Runtime.RegisterDefinition(definition);
        old.Runtime.Capabilities!.CanExecute(activation).Should().BeFalse();
        var request = new OutboxClaimRequest(1, clock.Now, TimeSpan.FromSeconds(30));
        var oldPump = new DurableContinuationPump(store, old.Runtime, old.Processor);
        for (var i = 0; i < 8; i++)
        {
            (await oldPump.PumpOnceAsync(request, token)).Should().Be(0);
            (await old.Runtime.DriveAsync(id, DurableDriveMode.Required, token))
                .Outcome.Should().Be(DurableSegmentOutcome.BudgetExhausted);
        }
        recorder.Seen.Should().BeEmpty();
        var before = await Events(store, id);
        before.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        before.OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
        before.OfType<WorkflowParkedEvent>().Should().BeEmpty();
        before.OfType<WorkflowContinuationAttemptFailedEvent>().Should().BeEmpty();
        if (expire)
        {
            clock.Now = Matched.AddMinutes(2);
            await old.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
            (await store.GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.TimedOut);
            (await ingress.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
            (await Events(store, id)).OfType<WorkflowTerminalEvent>().Should().ContainSingle()
                .Which.Status.Should().Be(WorkflowInstanceStatus.TimedOut);
            recorder.Seen.Should().BeEmpty();
            return;
        }
        var current = Host(Typed);
        current.Runtime.RegisterDefinition(definition);
        current.Runtime.Capabilities!.CanExecute(activation).Should().BeTrue();
        var pump = new DurableContinuationPump(store, current.Runtime, current.Processor);
        for (var i = 0; i < 8 && recorder.Seen.Count == 0; i++)
            await pump.PumpOnceAsync(request, token);
        recorder.Seen.Should().ContainSingle().Which.EventId.Should().Be(InputId);
        recorder.Value.Should().Be("detached");
        (await Events(store, id)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("other-reader")]
    [InlineData("malformed")]
    [InlineData("missing")]
    [InlineData("selection-name")]
    [InlineData("selection-version")]
    [InlineData("downgrade")]
    [InlineData("downgrade", false)]
    [InlineData("instruction", false)]
    [InlineData("fiber", false)]
    [InlineData("blocked", false)]
    [InlineData("wait-id", false)]
    [InlineData("plan", false)]
    [InlineData("manifest", false)]
    [InlineData("instance", false)]
    public async Task WaitMatch_RequiresExactOwnerAndProofBeforeTakingAnEvent(string fault, bool dynamic = true)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var runtime = CatalogRuntime(store, services);
        var start = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var definition = (dynamic ? start.Then<DynamicWait>() : start.Wait(Typed, _ => Correlation))
            .Then<Capture>().End().Build();
        runtime.RegisterDefinition(definition);
        runtime.Contracts!.CanRead(Typed).Should().Be(!dynamic);
        var begun = await runtime.StartOrGetAsync<string, State>("dynamic", definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = begun.InstanceId;
        await Until(() => Active(store, id), runtime, id);
        runtime.Contracts.CanRead(Typed).Should().BeTrue();
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var owner = envelope.OwnedObligations.Single(o => o.Kind == DurableOwnedObligationKind.Wait);
        owner.PayloadSchemaDigest.Should().NotBeNullOrEmpty();
        owner.PayloadTypeBinding.Should().NotBeNull();
        async Task WriteCheckpoint(DurableExecutionEnvelopeV2 replacement)
        {
            var result = await store.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(id),
                ExpectedVersion = checkpoint.StreamVersion,
                Checkpoint = checkpoint with { Payload = replacement.Serialize() }
            }, token);
            result.IsSuccess.Should().BeTrue();
        }

        if (fault != "other-reader")
            await WriteCheckpoint(envelope with
            {
                InstanceId = fault == "instance" ? InstanceId.Parse(Guid.NewGuid().ToString()) : envelope.InstanceId,
                PlanBinding = envelope.PlanBinding with
                {
                    PlanFingerprint = fault == "plan" ? "other-plan" : envelope.PlanBinding.PlanFingerprint,
                    ContractDigest = fault == "manifest" ? "other-manifest" : envelope.PlanBinding.ContractDigest
                },
                Fibers = envelope.Fibers.Select(f => f.FiberId == owner.FiberId && fault == "blocked"
                    ? f with { Blocked = f.Blocked! with { ObligationId = "another-wait" } } : f).ToArray(),
                OwnedObligations = envelope.OwnedObligations.Select(o => o != owner ? o : fault switch
                {
                    "selection-name" => o with { SelectedEventName = "different" },
                    "selection-version" => o with { SelectedEventVersion = 100 },
                    "malformed" => o with { PayloadSchemaDigest = "not-a-digest" },
                    "missing" => o with { PayloadTypeBinding = null },
                    "downgrade" => o with { PayloadTypeBinding = "orcacore-resume-payload-v1:none", PayloadSchemaDigest = null },
                    "instruction" => o with { InstructionId = "another-instruction" },
                    "fiber" => o with { FiberId = "another-fiber" },
                    "wait-id" => o with { ObligationId = "another-wait" },
                    _ => o
                }).ToArray()
            });

        var alias = WorkflowEventContract<OtherPayload>.Create(Typed.EventName, Typed.Version);
        var cold = fault == "other-reader" ? CatalogRuntime(store, services, alias) : CatalogRuntime(store, services, Typed);
        cold.RegisterDefinition(definition);
        var ingress = new DurableWorkflowEventIngressCore(cold, store, store, false);
        var route = new WorkflowEventRoute.Direct(id);
        var valid = WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId,
            Original, route, new Payload { Value = "detached" });
        var accepted = fault == "other-reader"
            ? await ingress.AcceptAsync(WorkflowInboundEvent<OtherPayload>.Create(alias, InputId, Correlation,
                CauseId, Original, route, new OtherPayload { Value = "detached" }), token)
            : await ingress.AcceptAsync(valid, token);
        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(InboxRecordState.Received);
        (await Active(store, id)).Should().BeTrue();
        recorder.Seen.Should().BeEmpty();
        (await Events(store, id)).OfType<WorkflowWaitMatchedEvent>().Should().BeEmpty();

        if (fault != "other-reader") await WriteCheckpoint(envelope);
        var replacement = CatalogRuntime(store, services, Typed);
        replacement.RegisterDefinition(definition);
        var retry = new DurableWorkflowEventIngressCore(replacement, store, store, false);
        (await retry.AcceptAsync(valid, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
        await Until(() => Task.FromResult(recorder.Seen.Count == 1), replacement, id);
        recorder.Value.Should().Be("detached");
        (await Events(store, id)).OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("selection-name")]
    [InlineData("selection-version")]
    public async Task DynamicWait_RejectsChangedSelectionAfterMatchBeforeBusinessDispatch(string fault)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var runtime = CatalogRuntime(store, services, Typed);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Then<DynamicWait>().Then<Capture>().End().Build();
        runtime.RegisterDefinition(definition);
        var started = await runtime.StartOrGetAsync<string, State>("dynamic", definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = started.InstanceId;
        await Until(() => Active(store, id), runtime, id);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId,
            Original, new WorkflowEventRoute.Direct(id), new Payload { Value = "original" }), token);
        await Until(async () => (await store.LoadCheckpointAsync(id, token)).Value.RuntimeState.PendingResumes.Count == 1,
            runtime, id);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var changed = envelope with
        {
            OwnedObligations = envelope.OwnedObligations.Select(o => o.Kind != DurableOwnedObligationKind.PendingResume ? o :
                fault == "selection-name" ? o with { SelectedEventName = "different" } : o with { SelectedEventVersion = 100 })
                .ToArray()
        };
        (await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(id), ExpectedVersion = checkpoint.StreamVersion,
            Checkpoint = checkpoint with { Payload = changed.Serialize() }
        }, token)).IsSuccess.Should().BeTrue();
        var cold = CatalogRuntime(store, services, Typed);
        cold.RegisterDefinition(definition);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            for (var i = 0; i < 4; i++) await cold.DriveAsync(id, token);
        });
        recorder.Seen.Should().BeEmpty();
        (await Events(store, id)).OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task DynamicWait_RejectsIncompatibleEarlierPublicationWithoutTakingIt()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var other = WorkflowEventContract<int>.Create(Typed.EventName, Typed.Version);
        var runtime = CatalogRuntime(store, services, other);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Then<Gate>().Then<DynamicWait>().Then<Capture>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("incompatible", definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = begun.InstanceId;
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        (await ingress.AcceptAsync(WorkflowInboundEvent<int>.Create(other, InputId, Correlation,
            CauseId, Original, new WorkflowEventRoute.Direct(id), 42), token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        var failure = await Assert.ThrowsAsync<WorkflowDefinitionException>(async () =>
        {
            for (var i = 0; i < 8; i++) await runtime.DriveAsync(id, token);
        });
        failure.Message.Should().Contain("wire schema");
        var journal = await Events(store, id);
        journal.OfType<WorkflowWaitRegisteredEvent>().Should().BeEmpty();
        journal.OfType<WorkflowWaitMatchedEvent>().Should().BeEmpty();
        recorder.Seen.Should().BeEmpty();
        (await store.GetByEventIdAsync(InputId, token)).Value.State.Should().Be(InboxRecordState.Received);
        runtime.Contracts!.CanRead(other).Should().BeTrue();
        runtime.Contracts.CanRead(Typed).Should().BeFalse();
    }

    private static DurableWorkflowRuntime CatalogRuntime<T>(
        DurableTestStore store, IServiceProvider services, WorkflowEventContract<T> reader) =>
        CatalogRuntime(store, services, new EventAdapterMapping(reader, false, typeof(T)));

    private static DurableWorkflowRuntime CatalogRuntime(
        DurableTestStore store, IServiceProvider services, EventAdapterMapping? reader = null)
    {
        var contracts = new DurableContractBindings(store.ContractCatalog,
            reader is null ? [] : [reader]);
        contracts.InstallReaders();
        var registry = new DurableDefinitionRegistry(services) { Contracts = contracts };
        return new DurableWorkflowRuntime(new DurableCommandProcessor(store) { Definitions = registry },
            registry, new Clock(Matched), new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedBytesOnPayloadlessWait_DoNotAuthorizeEvenTheirActualInboundType(bool dynamic)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = false };
        using var services = Services(recorder);
        var runtime = CatalogRuntime(store, services, Typed);
        var start = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
        var definition = (dynamic ? start.Then<DynamicWait>() : start.Wait(Untyped, _ => Correlation)).Then<Capture>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("payloadless-with-bytes", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
        await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "must-not-materialize" }), token);
        await Until(async () => (await store.GetAsync(begun.InstanceId, token)).Value.Status == WorkflowInstanceStatus.Completed, runtime, begun.InstanceId);
        recorder.Seen.Should().ContainSingle();
        recorder.ActualPayloadError.Should().BeOfType<ArgumentException>().Which.Message.Should().Contain("durable awaited binding");
        recorder.WrongType.Should().BeOfType<ArgumentException>();
        recorder.Value.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedThrottle_PreservesExactPendingMetadataUntilActualDispatch(bool dynamic)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = true };
        var gate = new ThrottleGate();
        using var services = new ServiceCollection().AddSingleton(recorder).AddSingleton(gate).AddTransient<ThrottledConsumer>().AddTransient<DynamicWait>().AddTransient<Following>().BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(int.MaxValue, services, new Dictionary<Type, int> { [typeof(ThrottledConsumer)] = 1 });
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store), registry, new Clock(Matched), new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
        var occupancy = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State()).Then<ThrottledConsumer>().End().Build();
        runtime.RegisterDefinition(occupancy);
        var occupying = await runtime.StartOrGetAsync<string, State>("occupier", occupancy.DefinitionId, occupancy.DefinitionVersion, "input", token);
        var held = runtime.DriveAsync(occupying.InstanceId, token);
        Task? queued = null;
        try
        {
            await gate.Entered.Task.WaitAsync(token);
            var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
            var definition = (dynamic ? builder.Then<DynamicWait>() : builder.Wait(Typed, _ => Correlation)).Then<ThrottledConsumer>().Then<Following>().End().Build();
            runtime.RegisterDefinition(definition);
            var begun = await runtime.StartOrGetAsync<string, State>("queued", definition.DefinitionId, definition.DefinitionVersion, "input", token);
            await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
            var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, false);
            await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
                new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token);
            for (var n = 0; n < 6; n++)
            {
                var before = DurableExecutionEnvelopeV2.Deserialize((await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.Payload);
                if (before.Fibers.Any(f => f.Blocked?.ObligationId.StartsWith("step-throttle:", StringComparison.Ordinal) == true)) break;
                await runtime.DriveAsync(begun.InstanceId, token);
            }
            var blockedCut = DurableExecutionEnvelopeV2.Deserialize((await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.Payload);
            blockedCut.Fibers.Should().ContainSingle(f => f.Blocked != null && f.Blocked.ObligationId.StartsWith("step-throttle:", StringComparison.Ordinal));
            // Enter only after observing the completed blocking commit. Checking whether
            // an earlier asynchronous turn happens to have completed would be a race.
            queued = runtime.DriveAsync(begun.InstanceId, token);
            while (registry.StepThrottleSnapshots.Single().WaitDepth != 1)
            {
                if (queued.IsCompleted)
                {
                    var result = await (Task<DurableSegmentResult>)queued;
                    Assert.Fail($"Post-block drive ended before queue entry: {result.Outcome}, {result.Message}, committed={result.CommittedProgress}");
                }
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            registry.StepThrottleSnapshots.Should().ContainSingle().Which.WaitDepth.Should().Be(1);
            queued.IsCompleted.Should().BeFalse();
            var checkpoint = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
            var pending = checkpoint.RuntimeState.PendingResumes.Should().ContainSingle().Subject;
            pending.OriginalCausationEventId.Should().Be(CauseId);
            pending.OriginalOccurredAt.Should().Be(Original.ToUniversalTime());
            var owner = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations.Single(o => o.ObligationId == pending.WaitId.ToString());
            owner.PayloadTypeBinding.Should().StartWith("orcacore-resume-payload-v1:");
            recorder.Seen.Should().BeEmpty();
            (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
            gate.Release.TrySetResult();
            await Task.WhenAll(held, queued).WaitAsync(token);
            await Until(async () => (await store.GetAsync(begun.InstanceId, token)).Value.Status == WorkflowInstanceStatus.Completed, runtime, begun.InstanceId);
            var seen = recorder.Seen.Should().ContainSingle().Subject;
            seen.OccurredAt.Should().Be(Original.ToUniversalTime());
            seen.CausationEventId.Should().Be(CauseId);
            recorder.Value.Should().Be("independent");
            recorder.Following.Should().Equal(false);
            (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which.WaitId.Should().Be(pending.WaitId);
        }
        finally
        {
            gate.Release.TrySetResult();
            if (queued != null) await Task.WhenAll(held, queued).WaitAsync(token);
            else await held.WaitAsync(token);
        }
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("grant")]
    [InlineData("queue")]
    public async Task StructuralBoundary_PreservesPaymentUntilFirstBusinessStepAfterReplacement(string boundary)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var pools = provider.GetRequiredService<IResourcePoolStore>();
        await pools.UpsertPoolAsync(new ResourcePoolDefinition("posting", 1, null), token);
        var blocker = InstanceId.Parse(Guid.CreateVersion7().ToString());
        if (boundary == "queue")
            (await pools.AcquireAsync(new ResourcePoolAcquireRequest(blocker, "hold",
                [new ResourcePoolRequirement("posting", 1)], Matched, null), token))
                .Status.Should().Be(ResourcePoolAcquireStatus.Granted);

        var recorder = new Recorder { Typed = true };
        using var services = Services(recorder);
        var wait = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Wait(Typed, _ => Correlation);
        var outgoing = WorkflowEventContract.Create(EventName.Create("ack"), EventContractVersion.Initial);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("posting")));
        var definition = boundary == "publish"
            ? wait.Publish(outgoing, _ => Correlation).Then<Capture>().Then<Following>().End().Build()
            : wait.AcquireResources(request, scope => scope.Then<Capture>()).Then<Following>().End().Build();

        DurableWorkflowRuntime Host()
        {
            var host = new DurableWorkflowRuntime(new DurableCommandProcessor(store, pools),
                new DurableDefinitionRegistry(services), new Clock(Matched),
                new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
            host.RegisterDefinition(definition);
            return host;
        }

        var first = Host();
        var started = await first.StartOrGetAsync<string, State>("payment", definition.DefinitionId,
            definition.DefinitionVersion, "input", token);
        var id = started.InstanceId;
        await Until(() => Active(store, id), first, id);
        var payment = WorkflowInboundEvent<Payload>.Create(Typed, InputId, Correlation, CauseId, Original,
            new WorkflowEventRoute.Direct(id), new Payload { Value = "2500" });
        var ingress = new DurableWorkflowEventIngressCore(first, store, store, false);
        (await ingress.AcceptAsync(payment, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();

        if (boundary == "publish")
        {
            await Until(async () => (await Events(store, id)).OfType<WorkflowStepCompletedEvent>().Any(), first, id);
        }
        else
        {
            await Until(async () => boundary == "queue"
                ? (await pools.GetPoolAsync("posting", token)).Value.QueuedWaiters.Count == 1
                : (await pools.GetPoolAsync("posting", token)).Value.AvailableCapacity == 0, first, id);
            if (boundary == "queue")
                (await pools.ReleaseAsync(new ResourcePoolReleaseRequest(blocker, "hold", Matched), token))
                    .GrantedWaiters.Should().ContainSingle();
        }
        recorder.Attempts.Should().BeEmpty();
        (await Events(store, id)).OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
        var cut = (await store.LoadCheckpointAsync(id, token)).Value;
        var pending = cut.RuntimeState.PendingResumes.Should().ContainSingle().Subject;
        var next = Host();
        await Until(async () => (await store.GetAsync(id, token)).Value.Status == WorkflowInstanceStatus.Completed, next, id);
        var seen = recorder.Seen.Should().ContainSingle().Subject;
        seen.EventId.Should().Be(InputId);
        seen.CausationEventId.Should().Be(CauseId);
        seen.OccurredAt.Should().Be(Original.ToUniversalTime());
        recorder.Value.Should().Be("2500");
        recorder.Following.Should().Equal(false);
        (await Events(store, id)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which.WaitId.Should().Be(pending.WaitId);
        (await new DurableWorkflowEventIngressCore(next, store, store, false).AcceptAsync(payment, token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
        var pool = (await pools.GetPoolAsync("posting", token)).Value;
        pool.AvailableCapacity.Should().Be(1);
        pool.QueuedWaiters.Should().BeEmpty();
        var sent = await store.ClaimAsync(new OutboxClaimRequest(10, Matched, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) }, token);
        if (boundary == "publish")
            global::OrcaCore.Engine.Durable.Outbox.DurableWorkflowOutboundEventCodec.Decode(
                sent.Should().ContainSingle().Subject.Payload).CausationEventId.Should().Be(InputId.Value);
        else
            sent.Should().BeEmpty();
    }

    private sealed class ThrottleGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class ThrottledConsumer(ThrottleGate gate, Recorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            if (context.ResumedEvent is { } envelope)
            {
                recorder.Seen.Add(envelope);
                recorder.Value = envelope.GetPayload(Typed).Value;
            }
            else
            {
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(token);
            }
            return new StepResult.Completed();
        }
    }

    private static ServiceProvider Services(Recorder recorder) => new ServiceCollection().AddSingleton(recorder)
        .AddTransient<Gate>().AddTransient<DynamicWait>().AddTransient<Capture>().AddTransient<Following>().BuildServiceProvider();
    private static DurableWorkflowRuntime Runtime(DurableTestStore store, IServiceProvider services, TimeProvider clock) =>
        new(new DurableCommandProcessor(store), new DurableDefinitionRegistry(services), clock,
            new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
    private static Task<DurableWorkflowAggregate> Aggregate(DurableTestStore store, InstanceId id) => new DurableAggregateLoader(store).LoadAsync(id, TestContext.Current.CancellationToken);
    private static async Task<bool> Active(DurableTestStore store, InstanceId id) => (await Aggregate(store, id)).WaitState.ActiveWaits.Count == 1;
    private static Task<IReadOnlyList<WorkflowEvent>> Events(DurableTestStore store, InstanceId id) => store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, TestContext.Current.CancellationToken);
    private static async Task Until(Func<Task<bool>> condition, DurableWorkflowRuntime runtime, InstanceId id)
    {
        for (var n = 0; n < 40 && !await condition(); n++)
        {
            await runtime.DriveAsync(id, TestContext.Current.CancellationToken);

        }
        (await condition()).Should().BeTrue("bounded committed transitions must reach the explicit boundary");
    }
    public sealed class State;
    public sealed class Payload { public string Value { get; set; } = ""; }
    public sealed class OtherPayload { public string Value { get; set; } = ""; }
    private sealed class Recorder
    {
        public bool Typed;
        public bool FailFirst;
        public List<StepExecutionContext> Attempts { get; } = [];
        public List<bool> AttemptHasResume { get; } = [];
        public List<EventEnvelope> Seen { get; } = [];
        public List<bool> Following { get; } = [];
        public string? Value;
        public string? SecondValue;
        public Exception? ActualPayloadError;
        public Exception? WrongName;
        public Exception? WrongVersion;
        public Exception? WrongType;
    }
    private sealed class Gate : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) => ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
    private sealed class DynamicWait(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) =>
            ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(recorder.Typed ? Typed : Untyped, Correlation));
    }
    private sealed class Capture(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Attempts.Add(context.Execution);
            recorder.AttemptHasResume.Add(context.ResumedEvent is not null);
            if (context.ResumedEvent is { } envelope)
            {
                recorder.Seen.Add(envelope);
                try
                {
                    var first = envelope.GetPayload(Typed);
                    recorder.Value = first.Value;
                    first.Value = "mutated-first-materialization";
                    recorder.SecondValue = envelope.GetPayload(Typed).Value;
                }
                catch (Exception e) { recorder.ActualPayloadError = e; if (recorder.Typed) throw; }
                try { _ = envelope.GetPayload(WorkflowEventContract<Payload>.Create(EventName.Create("wrong-name"), Typed.Version)); }
                catch (Exception e) { recorder.WrongName = e; }
                try { _ = envelope.GetPayload(WorkflowEventContract<Payload>.Create(Typed.EventName, new EventContractVersion(8))); }
                catch (Exception e) { recorder.WrongVersion = e; }
                try { _ = envelope.GetPayload(WorkflowEventContract<OtherPayload>.Create(Typed.EventName, Typed.Version)); }
                catch (Exception e) { recorder.WrongType = e; }
            }
            return ValueTask.FromResult<StepResult>(recorder.FailFirst && context.Execution.AttemptNumber == 1
                ? new StepResult.Failed(new OrcaCore.Abstractions.Errors.WorkflowLifecycleException("retry entered consumer")) : new StepResult.Completed());
        }
    }
    private sealed class Following(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Following.Add(context.ResumedEvent is not null);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public DateTimeOffset Now { get; set; } = now; public override DateTimeOffset GetUtcNow() => Now; }
}
