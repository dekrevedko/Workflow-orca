using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Verification.RecoveryProperties;

internal static class DurableRecovery
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
    private static readonly WorkflowEventContract Contract = WorkflowEventContract.Create(
        EventName.Create("restart-recovery"), EventContractVersion.Initial);
    private static readonly CorrelationId Correlation = CorrelationId.Create("shared");
    private static readonly StartIdempotencyKey StartKey = StartIdempotencyKey.Create("restart-recovery");
    private static readonly WorkflowOutcomeName Outcome = WorkflowOutcomeName.Create("recovered");
    private static readonly EventId FirstEvent = EventId.Create("first");
    private static readonly EventId SecondEvent = EventId.Create("second");

    internal static async Task<string?> CheckAsync(RecoveryTrace trace, bool negativeControl)
    {
        try
        {
            var uninterrupted = await ExecuteAsync(trace, restart: false, omitTimer: false).ConfigureAwait(false);
            var recovered = await ExecuteAsync(trace, restart: true, omitTimer: negativeControl).ConfigureAwait(false);
            return uninterrupted == recovered ? null : "Restart changed the normalized projection or committed fact sequence";
        }
        catch (ContractMismatch mismatch)
        {
            return mismatch.Message;
        }
    }

    internal static async Task CompareLeanAsync(RecoveryTrace trace, LeanReplay lean)
    {
        var normal = await ExecuteAsync(trace, false, false, lean);
        var restarted = await ExecuteAsync(trace, true, false, lean);
        if (normal != restarted) throw new ContractMismatch($"Restart changed {trace}");
    }

    private static async Task<Observation> ExecuteAsync(RecoveryTrace trace, bool restart, bool omitTimer, LeanReplay? lean = null)
    {
        var arm = restart ? "Restarted" : "Uninterrupted";
        void Expect(bool expected, string message)
        {
            if (!expected)
                throw new ContractMismatch($"{arm}: {message}");
        }

        var clock = new Clock();
        using var storage = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        using var first = new Runtime(storage, clock);
        using var replacement = restart ? new Runtime(storage, clock) : null;
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        var inbox = storage.GetRequiredService<IWorkflowInboxStore>();
        var timerStore = storage.GetRequiredService<ITimerScheduler>();

        var definition = Workflow.Durable<RecoveryState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => new RecoveryState(value))
            .Wait(Contract, _ => Correlation)
            .Then<RetryOnce>().WithRetry(maxAttempts: 2, fixedDelay: TimeSpan.FromSeconds(trace.RetrySeconds))
            .Wait(Contract, _ => Correlation)
            .End(Outcome)
            .Build();
        var current = first;
        var handle = current.Registry.Register(definition).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(42, StartKey).ConfigureAwait(false)).GetHandleOrThrow();
        var instanceId = instance.InstanceId;
        var stream = new WorkflowStreamId(instanceId);
        var initial = await instance.GetSnapshotAsync().ConfigureAwait(false);
        Expect(initial.Status == WorkflowInstanceStatus.Waiting && initial.ActiveWaits.Count == 1,
            "start did not park on the first wait");
        var firstWait = initial.ActiveWaits[0].WaitId;
        var openingCheckpoint = await store.LoadCheckpointAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
        Expect(openingCheckpoint.HasValue && openingCheckpoint.Value.StreamVersion.Value > 0,
            "the initial wait has no durable checkpoint");

        async Task RestartAsync(RestartPoint point)
        {
            if (replacement is null || point != trace.Restart)
                return;

            var before = await instance.GetSnapshotAsync().ConfigureAwait(false);
            current = replacement;
            handle = current.Registry.Register(definition).GetHandleOrThrow();
            instance = await handle.GetInstanceAsync(instanceId).ConfigureAwait(false);
            var after = await instance.GetSnapshotAsync().ConfigureAwait(false);
            Expect(after.Status == before.Status &&
                after.ActiveWaits.Select(wait => wait.WaitId).SequenceEqual(before.ActiveWaits.Select(wait => wait.WaitId)),
                $"projection changed when reopened at {point}");
        }

        WorkflowInboundEvent Envelope(EventId id) => WorkflowInboundEvent.Create(Contract, id, Correlation,
            causationEventId: null, Now, new WorkflowEventRoute.Direct(instanceId));

        await RestartAsync(RestartPoint.BeforeIngress).ConfigureAwait(false);
        var input = Envelope(FirstEvent);
        Expect(await current.Events.AcceptAsync(input).ConfigureAwait(false) is WorkflowEventAcceptanceResult.Accepted,
            "first ingress was not accepted");
        var tail = await store.LoadTailAsync(stream, openingCheckpoint.Value.StreamVersion, CancellationToken.None)
            .ConfigureAwait(false);
        Expect(tail.OfType<WorkflowWaitMatchedEvent>().Select(item => item.MatchedEventId).SequenceEqual([FirstEvent]) &&
            !tail.OfType<WorkflowResumeConsumedEvent>().Any(), "the checkpoint tail did not hold one unconsumed match");

        await RestartAsync(RestartPoint.AfterWaitMatch).ConfigureAwait(false);
        for (var duplicate = 0; duplicate < trace.Duplicates; duplicate++)
        {
            Expect(await current.Events.AcceptAsync(input).ConfigureAwait(false) is WorkflowEventAcceptanceResult.Duplicate,
                "first ingress replay was not classified as duplicate");
        }

        var expectedFireAt = clock.Now.AddSeconds(trace.RetrySeconds);
        await current.Engine.DriveAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
        var beforeRetry = await store.LoadTailAsync(stream, StreamVersion.Empty, CancellationToken.None).ConfigureAwait(false);
        var scheduled = beforeRetry.OfType<WorkflowTimerScheduledEvent>().ToArray();
        var consumed = beforeRetry.OfType<WorkflowResumeConsumedEvent>().ToArray();
        Expect(scheduled.Length == 1 && consumed.Length == 1 &&
            scheduled[0].CommandId == consumed[0].CommandId && consumed[0].WaitId.Equals(firstWait),
            "attempt 1 did not schedule one retry and consume its wait in the same commit");
        Expect(scheduled[0].FireAt == expectedFireAt, "retry timer was scheduled at the wrong fixed delay");
        Expect(first.Attempts.Concat(replacement?.Attempts ?? []).Select(item => item.ResumedEvent)
            .SequenceEqual([FirstEvent]), "attempt 1 did not recover the original resume envelope");
        var retryCheckpoint = lean is null ? null : (await store.LoadCheckpointAsync(instanceId, CancellationToken.None)).Value;
        await RestartAsync(RestartPoint.AfterRetryScheduled).ConfigureAwait(false);

        clock.Now = expectedFireAt.AddTicks(-1);
        var early = await DurableTimerDelivery.ClaimAsync(
            timerStore, 2, TimeSpan.FromMinutes(1), CancellationToken.None)
            .ConfigureAwait(false);
        Expect(early.Count == 0, "retry timer was claimable before its due time");

        clock.Now = expectedFireAt;
        if (!omitTimer)
        {
            var due = await DurableTimerDelivery.ClaimAsync(
                timerStore, 2, TimeSpan.FromMinutes(1), CancellationToken.None)
                .ConfigureAwait(false);
            Expect(due.Count == 1, "the persisted retry timer was not claimable at its due time");
            var delivery = due.Single();
            var fired = delivery.Command;
            Expect(fired.TimerId.Equals(scheduled[0].TimerId), "claimed retry timer did not match the scheduled timer ID");
            Expect((await current.Processor.ProcessAsync(fired, CancellationToken.None).ConfigureAwait(false)).Outcome
                == DurableCommandOutcome.Committed, "retry timer firing did not commit");
            Expect(await delivery.CompleteAsync(CancellationToken.None).ConfigureAwait(false),
                "retry timer claim did not settle");
        }
        await current.Engine.DriveAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
        var afterRetry = await instance.GetSnapshotAsync().ConfigureAwait(false);
        Expect(afterRetry.Status == WorkflowInstanceStatus.Waiting && afterRetry.ActiveWaits.Count == 1 &&
            !afterRetry.ActiveWaits[0].WaitId.Equals(firstWait), "retry did not reach the second wait");

        var attempts = first.Attempts.Concat(replacement?.Attempts ?? []).ToArray();
        Expect(attempts.Select(item => item.Number).SequenceEqual([1, 2]) &&
            attempts.Select(item => item.ResumedEvent).SequenceEqual([FirstEvent, null]) &&
            attempts[0].OperationId == attempts[1].OperationId,
            "the retry changed attempt order, resume ownership, or operation identity");
        Expect(await current.Events.AcceptAsync(input).ConfigureAwait(false) is WorkflowEventAcceptanceResult.Duplicate,
            "duplicate first ingress was not retained after retry");
        var afterDuplicate = await instance.GetSnapshotAsync().ConfigureAwait(false);
        Expect(afterDuplicate.ActiveWaits.Count == 1 &&
            afterDuplicate.ActiveWaits[0].WaitId.Equals(afterRetry.ActiveWaits[0].WaitId),
            "duplicate first ingress advanced the second wait");

        if (trace.Cancel)
        {
            Expect(await instance.RequestCancellationAsync().ConfigureAwait(false) == WorkflowCancellationRequestStatus.Requested,
                "cancellation did not win at the second wait");
            await current.Engine.DriveAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
            Expect(await instance.RequestCancellationAsync().ConfigureAwait(false) == WorkflowCancellationRequestStatus.AlreadyTerminal,
                "repeated cancellation did not recognize the terminal instance");
        }
        else
        {
            var second = Envelope(SecondEvent);
            Expect(await current.Events.AcceptAsync(second).ConfigureAwait(false) is WorkflowEventAcceptanceResult.Accepted,
                "second ingress was not accepted");
            await current.Engine.DriveAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
            Expect(await current.Events.AcceptAsync(second).ConfigureAwait(false) is WorkflowEventAcceptanceResult.Duplicate,
                "second ingress replay was not classified as duplicate");
        }

        var repeatedStart = await handle.StartOrGetAsync(42, StartKey).ConfigureAwait(false);
        Expect(repeatedStart is WorkflowStartResult<WorkflowInstanceHandle>.Accepted { WasExisting: true } existing &&
            existing.Handle.InstanceId == instanceId, "start replay did not identify the same instance");
        var final = await instance.GetSnapshotAsync().ConfigureAwait(false);
        var expectedStatus = trace.Cancel ? WorkflowInstanceStatus.Cancelled : WorkflowInstanceStatus.Completed;
        Expect(final.Status == expectedStatus && final.ActiveWaits.Count == 0 &&
            Equals(final.Outcome, trace.Cancel ? null : Outcome),
            $"terminal projection disagrees with the selected outcome (status {final.Status}, outcome {final.Outcome}, waits {final.ActiveWaits.Count})");
        var history = await store.LoadTailAsync(stream, StreamVersion.Empty, CancellationToken.None).ConfigureAwait(false);
        EventId[] expectedMatches = trace.Cancel ? [FirstEvent] : [FirstEvent, SecondEvent];
        var matches = history.OfType<WorkflowWaitMatchedEvent>().ToArray();
        Expect(matches.Select(item => item.MatchedEventId).SequenceEqual(expectedMatches) &&
            history.OfType<WorkflowResumeConsumedEvent>().Select(item => item.WaitId)
                .SequenceEqual(matches.Select(item => item.WaitId)), "committed waits and resume consumptions disagree with the trace");
        Expect(history.OfType<WorkflowCancellationRequestedEvent>().Count() == (trace.Cancel ? 1 : 0) &&
            history.OfType<WorkflowCompletedEvent>().Count() == (trace.Cancel ? 0 : 1),
            "terminal facts were omitted or duplicated");
        Expect(history.OfType<WorkflowTimerFiredEvent>().Select(fact => fact.TimerId).SequenceEqual([scheduled[0].TimerId]),
            "committed retry firing did not match the scheduled timer ID exactly once");
        foreach (var eventId in expectedMatches)
        {
            var applied = await inbox.GetByEventIdAsync(eventId, CancellationToken.None).ConfigureAwait(false);
            Expect(applied.HasValue && applied.Value.State == InboxRecordState.Applied,
                $"matched event {eventId} was not durably applied");
        }

        if (lean is not null)
        {
            // A second delivery of work after the terminal commit must be a no-op.
            await current.Engine.DriveAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
            var redriven = await store.LoadTailAsync(stream, StreamVersion.Empty, CancellationToken.None);
            Expect(redriven.SequenceEqual(history) && first.Attempts.Count + (replacement?.Attempts.Count ?? 0) == 2,
                "terminal redispatch changed committed facts or invoked another attempt");
            await lean.CompareAsync(store, history, openingCheckpoint.Value, retryCheckpoint!);
        }
        return new Observation(final.Status, final.Outcome, string.Join(",", history.Select(fact => fact.GetType().Name)));
    }

    internal sealed record RecoveryState(int Value);
    private sealed record Attempt(int Number, string OperationId, EventId? ResumedEvent);
    private sealed record Observation(WorkflowInstanceStatus Status, WorkflowOutcomeName? Outcome, string Facts);
    private sealed class ContractMismatch(string message) : Exception(message);

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DurableRecovery.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Runtime : IDisposable
    {
        private readonly ServiceProvider services;
        private readonly DurableFacadeNotificationHub notifications = new();

        internal Runtime(IServiceProvider provider, TimeProvider clock)
        {
            services = new ServiceCollection().AddSingleton<IList<Attempt>>(Attempts).AddTransient<RetryOnce>()
                .BuildServiceProvider();
            var events = provider.GetRequiredService<IWorkflowEventStore>();
            var projections = provider.GetRequiredService<IWorkflowProjectionStore>();
            Processor = new DurableCommandProcessor(events, runtimeObserver: notifications);
            Engine = new DurableWorkflowRuntime(Processor, new DurableDefinitionRegistry(services), clock,
                projectionStore: projections);
            Registry = new DurableWorkflowDefinitionRegistry(Engine, projections, events, Processor, notifications, clock);
            Events = new DurableWorkflowEventIngressCore(Engine, projections,
                provider.GetRequiredService<IWorkflowInboxStore>(), driveAfterAcceptance: false);
        }

        internal List<Attempt> Attempts { get; } = [];
        internal DurableCommandProcessor Processor { get; }
        internal DurableWorkflowRuntime Engine { get; }
        internal DurableWorkflowDefinitionRegistry Registry { get; }
        internal DurableWorkflowEventIngressCore Events { get; }

        public void Dispose()
        {
            notifications.Dispose();
            services.Dispose();
        }
    }

    private sealed class RetryOnce(IList<Attempt> attempts) : IStep<RecoveryState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<RecoveryState> context, CancellationToken cancellationToken)
        {
            var execution = context.Execution;
            attempts.Add(new Attempt(execution.AttemptNumber, execution.OperationId.ToString(), context.ResumedEvent?.EventId));
            return ValueTask.FromResult<StepResult>(execution.AttemptNumber == 1
                ? new StepResult.Failed(new WorkflowLifecycleException("Generated retry"))
                : new StepResult.Completed());
        }
    }
}
