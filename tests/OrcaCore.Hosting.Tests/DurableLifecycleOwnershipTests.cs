using Testcontainers.PostgreSql;
using Testcontainers.MsSql;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using System.Diagnostics.Metrics;
using System.Text.Json;
using OrcaCore.Engine.Durable.Driver;
using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using ILogger = Microsoft.Extensions.Logging.ILogger<OrcaCore.Hosting.Services.OrcaCoreTimerHostedService>;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Services;
using OrcaCore.Providers.InMemory;
using OrcaCore.Durable.Hosting;
using Scenario = OrcaCore.Hosting.Tests.DurableLifecycleOwnershipCertification.Scenario;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed class DurableLifecycleOwnershipTests
{
    [Theory]
    [InlineData(Scenario.StopBetweenInboxAndContinuation)]
    [InlineData(Scenario.StopDuringClaimPreparation)]
    [InlineData(Scenario.TerminalCleanup)]
    [InlineData(Scenario.TerminalBeforePhysicalReturn)]
    [InlineData(Scenario.ClaimedDrainExpiry)]
    public async Task InMemory(Scenario scenario)
    {
        var initial = new ServiceCollection(); initial.AddOrcaCoreInMemoryDurableProvider();
        using var shared = initial.BuildServiceProvider(); var store = shared.GetRequiredService<IWorkflowEventStore>();
        await DurableLifecycleOwnershipCertification.RunAsync(() =>
        {
            var services = new ServiceCollection(); services.AddOrcaCoreInMemoryDurableProvider();
            services.Replace(ServiceDescriptor.Singleton(store.GetType(), store)); return services;
        }, scenario);
    }

    [Theory]
    [InlineData(Scenario.StopBetweenInboxAndContinuation)]
    [InlineData(Scenario.StopDuringClaimPreparation)]
    [InlineData(Scenario.TerminalCleanup)]
    [InlineData(Scenario.TerminalBeforePhysicalReturn)]
    [InlineData(Scenario.ClaimedDrainExpiry)]
    [Trait("RequiresDocker", "true")]
    [Trait("Container", "PostgreSql")]
    public async Task PostgreSQL(Scenario scenario)
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await DurableLifecycleOwnershipCertification.RunAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")), scenario);
    }

    [Theory]
    [InlineData(Scenario.StopBetweenInboxAndContinuation)]
    [InlineData(Scenario.StopDuringClaimPreparation)]
    [InlineData(Scenario.TerminalCleanup)]
    [InlineData(Scenario.TerminalBeforePhysicalReturn)]
    [InlineData(Scenario.ClaimedDrainExpiry)]
    [Trait("RequiresDocker", "true")]
    [Trait("Container", "SqlServer")]
    public async Task SQLServer(Scenario scenario)
    {
        await using var database = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await DurableLifecycleOwnershipCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.GetConnectionString(), "d06")), scenario);
    }

}

public static class DurableLifecycleOwnershipCertification
{
    public enum Scenario { StopBetweenInboxAndContinuation, StopDuringClaimPreparation, TerminalCleanup, TerminalBeforePhysicalReturn, ClaimedDrainExpiry }

    public static async Task RunAsync(Func<IServiceCollection> createProvider, Scenario scenario)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); var token = deadline.Token;
        // Keep this retired-timer fixture due under the real provider clock.
        // The host's simulated wall time is no longer an authority for timer claims.
        var clock = new Clock(scenario == Scenario.TerminalCleanup ? 2020 : 2032);
        var contract = WorkflowEventContract.Create(EventName.Create("D06-resume"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("D06-one");
        var initial = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State { Value = 7 });
        var waiting = scenario == Scenario.TerminalCleanup ? initial.Wait(contract, _ => correlation, TimeSpan.FromSeconds(10)) : initial.Wait(contract, _ => correlation);
        var definition = waiting.Then<Body>().WithStepTimeout(TimeSpan.FromHours(1)).WithRetry(1).End(state => state.Value.Value).Build();
        // The exact-attempt drain fixture needs one slot on both owners. A wider successor
        // may legitimately claim the original alongside a newer same-instance signal and
        // release the duplicate before dispatch, consuming an additional attempt.
        var singleWorker = scenario == Scenario.ClaimedDrainExpiry;
        await using var a = new Actor(createProvider, clock, definition, singleWorker);
        await using var b = new Actor(createProvider, clock, definition, singleWorker);
        await a.InitializeAsync(token); await b.InitializeAsync(token);
        var first = a.Port.Inner; var other = b.Port.Inner;
        var registered = a.Facade.Register(definition).GetHandleOrThrow();
        var startKey = StartIdempotencyKey.Create(Guid.NewGuid().ToString());
        var handle = (await registered.StartOrGetAsync("input", startKey, token)).GetHandleOrThrow();
        var id = handle.InstanceId;
        for (var n = 0; n < 8 && (await ((IWorkflowProjectionStore)first).GetAsync(id, token)).Value.ActiveWaits.Count == 0; n++)
            _ = await registered.StartOrGetAsync("input", startKey, token);
        (await ((IWorkflowProjectionStore)first).GetAsync(id, token)).Value.ActiveWaits.Should().ContainSingle();
        (await first.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveWaits.Should().ContainSingle();
        // Only the later handoff may be adopted: settle the start's old signals first.
        foreach (var old in await ((IWorkflowOutboxStore)first).ClaimAsync(
            a.ForWorker(new OutboxClaimRequest(100, clock.GetUtcNow(), TimeSpan.FromMinutes(1))), token))
            (await ((IWorkflowOutboxStore)first).MarkAsync(old.OutboxRecordId, old.DispatchAttempt, OutboxRecordState.Dispatched, token)).Should().BeTrue();
        var eventId = EventId.Create(Guid.NewGuid().ToString());
        if (scenario == Scenario.TerminalCleanup)
        {
            await TerminalCleanup(a, b, handle, id, eventId, contract, correlation, clock, token); return;
        }
        var failedInline = scenario is Scenario.StopBetweenInboxAndContinuation or Scenario.StopDuringClaimPreparation;
        var callbackServices = createProvider();
        var callbackEventDescriptor = callbackServices.Single(v => v.ServiceType == typeof(IWorkflowEventStore));
        callbackServices.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(sp =>
        {
            var actual = (IWorkflowEventStore)(callbackEventDescriptor.ImplementationInstance ?? callbackEventDescriptor.ImplementationFactory!(sp));
            return new Port(actual) { Inner = actual };
        }));
        callbackServices.AddOrcaCoreEventReader(contract);
        callbackServices.AddSingleton<TimeProvider>(clock); callbackServices.AddOrcaCoreDurableEventIngress();
        await using var callbackContainer = callbackServices.BuildServiceProvider();
        var callbackPort = (Port)callbackContainer.GetRequiredService<IWorkflowEventStore>(); var rejectedInlineMatches = 0;
        callbackPort.Before = (batch, _) =>
        {
            if (!failedInline || !batch.Events.Any(e => e is WorkflowWaitMatchedEvent)) return Task.CompletedTask;
            Interlocked.Increment(ref rejectedInlineMatches);
            return Task.FromException(new IOException("D06 callback inline optimization failed before match apply"));
        };
        var callback = callbackContainer.GetRequiredService<IWorkflowEventIngress>();
        (await callback.AcceptAsync(WorkflowInboundEvent.Create(contract, eventId, correlation, null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(id)), token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        rejectedInlineMatches.Should().Be(failedInline ? 1 : 0);
        (await ((IWorkflowInboxStore)first).GetAsync(id, eventId, token)).Value.State.Should().Be(failedInline ? InboxRecordState.Received : InboxRecordState.Applied);
        if (scenario == Scenario.TerminalBeforePhysicalReturn)
        {
            await TerminalBeforePhysicalReturn(a, b, handle, id, clock, token); return;
        }
        if (scenario == Scenario.ClaimedDrainExpiry)
        {
            await ClaimedDrainExpiry(a, b, definition, id, clock, token); return;
        }
        (await first.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token)).OfType<WorkflowWaitMatchedEvent>().Should().BeEmpty();
        var matchEntered = NewSignal(); var releaseMatch = NewSignal();
        a.Port.Before = async (batch, ct) =>
        {
            if (!batch.Events.Any(e => e is WorkflowWaitMatchedEvent) || scenario == Scenario.StopDuringClaimPreparation) return;
            matchEntered.TrySetResult(); await releaseMatch.Task.WaitAsync(ct);
        };
        if (scenario == Scenario.StopDuringClaimPreparation)
            a.Port.After = batch => { if (batch.Events.Any(e => e is WorkflowWaitMatchedEvent)) clock.HoldNextUtcRead(); };
        var service = a.Service(); Task? stop = null; Task? start = null;
        try
        {
            start = Task.Run(() => service.StartAsync(token), token);
            if (scenario == Scenario.StopDuringClaimPreparation) await clock.UtcReadEntered.Task.WaitAsync(token);
            else await matchEntered.Task.WaitAsync(token);
            stop = service.StopAsync(token); await clock.Draining.Task.WaitAsync(token);
            a.Outbox.Stopping = true; releaseMatch.TrySetResult(); clock.ReleaseUtcRead.Set(); await start.WaitAsync(token); await stop.WaitAsync(token);
            var match = a.Port.Committed.Where(v => v.Events.Any(e => e is WorkflowWaitMatchedEvent)).Should().ContainSingle().Which;
            var signal = match.OutboxRecords.Where(v => v.Kind == OutboxKinds.Continue).Should().ContainSingle().Which;
            a.Outbox.Claims.Where(v => v.OutboxRecordId == signal.OutboxRecordId).Should().BeEmpty(
                "[D06.no-post-stop-claim] the newly committed handoff cannot be adopted by the already stopping host");
            a.Outbox.PostStopClaims.Should().Be(0, "[D06.no-post-stop-claim] no new claim call starts after stop");
            a.Recorder.Entries.Should().BeEmpty("[D06.no-post-stop-body] no new physical body starts after stop");
            (await ((IWorkflowInboxStore)other).GetAsync(id, eventId, token)).Value.State.Should().Be(InboxRecordState.Applied);
            (await ((IWorkflowOutboxStore)other).GetStateAsync(signal.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Pending);
            // The independent recovery scan can drive before the delivery pump.
            // A busy owner requires a retry, with a new claim and the same bytes.
            var dispositions = new ConcurrentQueue<(int Attempt, OutboxRecordState State, bool Applied)>();
            var settled = NewSignal();
            b.Outbox.AfterMark = (record, attempt, state, applied) =>
            {
                if (record != signal.OutboxRecordId) return;
                dispositions.Enqueue((attempt, state, applied));
                if (applied && state == OutboxRecordState.Dispatched) settled.TrySetResult();
            };
            var survivor = b.Service(); await survivor.StartAsync(token);
            try
            {
                var reopened = await b.Facade.Register(definition).GetHandleOrThrow().GetInstanceAsync(id, token);
                (await CompleteOutput(reopened, clock, token)).Should().Be(99);
                await AdvanceUntilAsync(settled.Task, clock, token);
                var attempts = b.Outbox.Claims.Where(v => v.OutboxRecordId == signal.OutboxRecordId).ToArray();
                attempts.Should().NotBeEmpty();
                attempts.Select(v => v.DispatchAttempt).Should().Equal(Enumerable.Range(1, attempts.Length));
                foreach (var attempt in attempts) attempt.Payload.Should().Equal(signal.Payload);
                dispositions.Select(v => v.Applied).Should().OnlyContain(applied => applied);
                dispositions.Select(v => v.Attempt).Should().Equal(attempts.Select(v => v.DispatchAttempt));
                dispositions.Select(v => v.State).Should().Equal(
                    Enumerable.Repeat(OutboxRecordState.Retryable, attempts.Length - 1).Append(OutboxRecordState.Dispatched));
                (await b.Outbox.GetStateAsync(signal.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
                (await ((IWorkflowProjectionStore)other).GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Completed);
                b.Recorder.Entries.Should().ContainSingle();
            }
            finally { await survivor.StopAsync(token); }
        }
        finally
        {
            releaseMatch.TrySetResult(); clock.ReleaseUtcRead.Set(); a.Recorder.Release.TrySetResult(); b.Recorder.Release.TrySetResult();
            if (stop is null) stop = service.StopAsync(token);
            await stop.WaitAsync(token);
            if (start is not null) await start.WaitAsync(token);
        }
    }

    private static async Task<int> CompleteOutput(WorkflowInstanceHandle<int> handle, Clock clock, CancellationToken token)
    {
        var output = handle.WaitForOutputAsync(token).AsTask();
        await AdvanceUntilAsync(output, clock, token);
        return await output;
    }
    private static Task Entered(Actor actor, Clock clock, CancellationToken token) =>
        AdvanceUntilAsync(actor.Recorder.Entered.Task, clock, token);

    private static async Task AdvanceUntilAsync(Task signal, Clock clock, CancellationToken token)
    {
        while (!signal.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            clock.Inner.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAny(signal, Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token));
        }
        await signal;
    }
    private static async Task TerminalCleanup(Actor a, Actor b, WorkflowInstanceHandle<int> handle, InstanceId id, EventId eventId,
        WorkflowEventContract contract, CorrelationId correlation, Clock clock, CancellationToken token)
    {
        var first = a.Port.Inner; var other = b.Port.Inner; var stream = new WorkflowStreamId(id);
        var before = (await other.LoadCheckpointAsync(id, token)).Value;
        var wait = before.RuntimeState.ActiveWaits.Should().ContainSingle().Which;
        var timer = before.RuntimeState.ActiveTimers.Should().ContainSingle().Which;
        var unmatched = WorkflowInboundEvent.Create(WorkflowEventContract.Create(EventName.Create("D06-unmatched"), EventContractVersion.Initial),
            eventId, correlation, null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(id));
        (await a.Ingress.AcceptAsync(unmatched, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await ((IWorkflowInboxStore)other).GetAsync(id, eventId, token)).Value.State.Should().Be(InboxRecordState.Received);
        (await handle.TerminateAsync(token)).Should().Be(WorkflowTerminationStatus.Terminated);
        // Read the real terminal transaction immediately, before any repair/recovery sweep.
        var terminal = a.Port.Committed.Where(v => v.Events.Any(e => e is WorkflowTerminalEvent)).Should().ContainSingle().Which;
        terminal.Events.OfType<WorkflowWaitCancelledEvent>().Should().ContainSingle().Which.WaitId.Should().Be(wait.WaitId);
        terminal.Events.OfType<WorkflowTimerCancelledEvent>().Should().ContainSingle().Which.TimerId.Should().Be(timer.TimerId);
        terminal.InboxTargetPoisonOperations.Should().ContainSingle("[D06.terminal.inbox] the terminal provider batch owns target inbox poison");
        var inbox = (await ((IWorkflowInboxStore)other).GetAsync(id, eventId, token)).Value;
        inbox.State.Should().Be(InboxRecordState.Poisoned, "[D06.terminal.inbox] terminal commit owns accepted direct-event cleanup before any sweep");
        inbox.PoisonCode.Should().Be("target-terminal");
        var checkpoint = (await other.LoadCheckpointAsync(id, token)).Value;
        checkpoint.RuntimeState.ActiveWaits.Should().BeEmpty(); checkpoint.RuntimeState.ActiveTimers.Should().BeEmpty(); checkpoint.RuntimeState.PendingResumes.Should().BeEmpty();
        var terminalProjection = (await ((IWorkflowProjectionStore)other).GetAsync(id, token)).Value;
        terminalProjection.Status.Should().Be(WorkflowInstanceStatus.Terminated);
        var lifecycle = terminal.OutboxRecords.Where(v => v.Kind == "workflow-lifecycle-v1").Should().ContainSingle(
            "[D06.lifecycle.atomic] terminal state and exact durable internal lifecycle record commit together").Which;
        var terminalFact = terminal.Events.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which;
        using var message = JsonDocument.Parse(lifecycle.Payload); var value = message.RootElement;
        value.GetProperty("version").GetInt32().Should().Be(1); value.GetProperty("lifecycleName").GetString().Should().Be("InstanceTerminated");
        value.GetProperty("publicationId").GetString().Should().Be(lifecycle.OutboxRecordId.ToString());
        value.GetProperty("sourceEventId").GetString().Should().Be(terminalFact.EventId.Value);
        value.GetProperty("sourceEventType").GetString().Should().Be("WorkflowTerminalEvent");
        value.GetProperty("instanceId").GetString().Should().Be(id.ToString()); value.GetProperty("committedStatus").GetString().Should().Be("Terminated");
        value.GetProperty("commandId").GetString().Should().Be(terminalFact.CommandId.ToString()); value.GetProperty("causationId").GetString().Should().Be(terminalFact.CausationId.ToString());
        value.GetProperty("occurredAt").GetDateTimeOffset().Should().Be(terminalFact.OccurredAt);
        var terminalIndex = terminal.Events.Select(v => v.EventId).ToList().IndexOf(terminalFact.EventId);
        value.GetProperty("sourceStreamVersion").GetInt64().Should().Be(terminal.ExpectedVersion.Value + terminalIndex + 1);
        value.GetProperty("commitStreamVersion").GetInt64().Should().Be(checkpoint.StreamVersion.Value);
        value.GetProperty("definitionId").GetString().Should().Be(before.DefinitionId!.ToString()); value.GetProperty("definitionVersion").GetInt32().Should().Be(before.DefinitionVersion!.Value);
        (await ((IWorkflowOutboxStore)other).GetStateAsync(lifecycle.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Pending,
            "[D06.lifecycle.pending] no configured internal consumer may silently discard lifecycle work");
        if (!b.HasInternalDispatcher) b.HasInternalPump.Should().BeFalse();
        var persisted = (await ((IWorkflowOutboxStore)other).ClaimAsync(new OutboxClaimRequest(100, clock.GetUtcNow(), TimeSpan.FromMinutes(1))
        { KindSelector = OutboxKindSelector.Including("workflow-lifecycle-v1") }, token)).Should().ContainSingle().Which;
        persisted.OutboxRecordId.Should().Be(lifecycle.OutboxRecordId); persisted.Payload.Should().Equal(lifecycle.Payload);
        (await ((IWorkflowOutboxStore)other).ReleaseAsync(persisted.OutboxRecordId, persisted.DispatchAttempt, token)).Should().BeTrue();
        var facts = await other.LoadTailAsync(stream, StreamVersion.Empty, token);
        facts.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(WorkflowInstanceStatus.Terminated);
        (await handle.TerminateAsync(token)).Should().Be(WorkflowTerminationStatus.AlreadyTerminal);
        clock.Inner.Advance(TimeSpan.FromSeconds(20));
        // The durable scheduler may retain a cancelled notification. Its actual delivery
        // must no-op against terminal authority, then complete that original wakeup.
        var timerService = b.TimerService(); await timerService.StartAsync(token);
        try { (await b.Timers.Completed.Task.WaitAsync(token)).Should().Be(timer.TimerId); }
        finally { await timerService.StopAsync(token); }
        var delivered = b.Timers.Claims.Should().ContainSingle().Which;
        delivered.InstanceId.Should().Be(id); delivered.TimerId.Should().Be(timer.TimerId);
        (await a.TimerService().RunOnceAsync(new DurableHostedServiceOptions(), token)).Should().Be(0);
        _ = await a.Ingress.AcceptAsync(unmatched, token); // Original inbox identity is deduplicated.
        var freshMatch = WorkflowInboundEvent.Create(contract, EventId.Create(Guid.NewGuid().ToString()), correlation, null,
            clock.GetUtcNow(), new WorkflowEventRoute.Direct(id));
        var rejected = (await a.Ingress.AcceptAsync(freshMatch, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Rejected>().Which;
        rejected.Reason.Should().BeOfType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>("[D06.terminal.match] a fresh matching delivery cannot resurrect the former wait");
        (await ((IWorkflowInboxStore)other).GetAsync(id, eventId, token)).Value.Should().BeEquivalentTo(inbox);
        (await ((IWorkflowProjectionStore)other).GetAsync(id, token)).Value.Should().BeEquivalentTo(terminalProjection);
        (await other.LoadTailAsync(stream, StreamVersion.Empty, token)).Select(v => v.EventId).Should().Equal(facts.Select(v => v.EventId));
        (await other.LoadCheckpointAsync(id, token)).Value.Payload.Should().Equal(checkpoint.Payload);
        var replayed = (await ((IWorkflowOutboxStore)other).ClaimAsync(new OutboxClaimRequest(100, clock.GetUtcNow(), TimeSpan.FromMinutes(1))
        { KindSelector = OutboxKindSelector.Including("workflow-lifecycle-v1") }, token)).Should().ContainSingle(
            "[D06.lifecycle.replay] repeated termination and stale deliveries cannot duplicate internal publication").Which;
        replayed.OutboxRecordId.Should().Be(lifecycle.OutboxRecordId); replayed.Payload.Should().Equal(lifecycle.Payload);
        (await ((IWorkflowOutboxStore)other).ReleaseAsync(replayed.OutboxRecordId, replayed.DispatchAttempt, token)).Should().BeTrue();
        a.Recorder.Entries.Should().BeEmpty();
    }
    private static async Task TerminalBeforePhysicalReturn(Actor a, Actor b, WorkflowInstanceHandle<int> handle, InstanceId id, Clock clock, CancellationToken token)
    {
        using var slots = new SlotProbe(); a.Recorder.Held = true;
        var service = a.Service(); Task? stop = null;
        try
        {
            await service.StartAsync(token); await Entered(a, clock, token);
            var admitted = DurableExecutionEnvelopeV2.Deserialize((await b.Port.Inner.LoadCheckpointAsync(id, token)).Value.Payload).Fibers.Single();
            var physical = a.Recorder.Entries.Should().ContainSingle().Which;
            physical.Operation.Should().Be(admitted.LogicalOperationKey); physical.Attempt.Should().Be(admitted.RetryAttempt);
            slots.Maximum().Should().Be(1); a.Recorder.Returned.Task.IsCompleted.Should().BeFalse();
            (await handle.TerminateAsync(token)).Should().Be(WorkflowTerminationStatus.Terminated);
            var checkpoint = (await b.Port.Inner.LoadCheckpointAsync(id, token)).Value;
            var facts = await b.Port.Inner.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
            (await ((IWorkflowProjectionStore)b.Port.Inner).GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Terminated);
            facts.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(WorkflowInstanceStatus.Terminated);
            slots.Maximum().Should().Be(1, "[D06.physical-slot] public terminal state does not prove physical body return");
            a.Recorder.Returned.Task.IsCompleted.Should().BeFalse();
            stop = service.StopAsync(token); await clock.Draining.Task.WaitAsync(token);
            a.Recorder.Release.TrySetResult(); await stop.WaitAsync(token); await a.Recorder.Returned.Task.WaitAsync(token);
            slots.Maximum().Should().Be(0, "[D06.physical-settled] slot is released only after actual wrapper settlement");
            var final = (await b.Port.Inner.LoadCheckpointAsync(id, token)).Value;
            final.StreamVersion.Should().Be(checkpoint.StreamVersion); final.Payload.Should().Equal(checkpoint.Payload, "[D06.terminal.bytes] late physical result has no terminal publication authority");
            (await b.Port.Inner.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token)).Select(v => v.EventId).Should().Equal(facts.Select(v => v.EventId));
            facts.OfType<WorkflowCompletedEvent>().Should().BeEmpty();
        }
        finally { a.Recorder.Release.TrySetResult(); if (stop is null) stop = service.StopAsync(token); await stop.WaitAsync(token); }
    }
    private static async Task ClaimedDrainExpiry(Actor a, Actor b, DurableWorkflowDefinition<string, int> definition, InstanceId id, Clock clock, CancellationToken token)
    {
        a.Recorder.Held = true; a.Recorder.Cooperative = true; var service = a.Service(); Task? stop = null;
        try
        {
            // Stage the delivery-owned drain before the first recovery tick.
            // Other schedules deliberately let recovery and delivery race.
            await service.StartAsync(token);
            await a.Recorder.Entered.Task.WaitAsync(token);
            var held = new List<OutboxWrite>();
            foreach (var row in a.Outbox.Claims)
                if ((await a.Outbox.GetStateAsync(row.OutboxRecordId, token)).Value == OutboxRecordState.Claimed) held.Add(row);
            a.Outbox.BatchLimits.Should().NotBeEmpty().And.OnlyContain(limit => limit == 1,
                "the production pump must honor the configured single worker before claiming");
            var original = held.Should().ContainSingle().Which;
            var physical = a.Recorder.Entries.Should().ContainSingle().Which;
            stop = service.StopAsync(token); await clock.Draining.Task.WaitAsync(token); clock.Inner.Advance(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(token); await a.Recorder.Returned.Task.WaitAsync(token);
            (await b.Outbox.GetStateAsync(original.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Retryable,
                "[D06.drain.retryable] host cancellation releases the exact original claim without inventing policy failure");
            var cut = await b.Port.Inner.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
            cut.OfType<WorkflowStepFailedEvent>().Should().BeEmpty(); cut.OfType<WorkflowTerminalEvent>().Should().BeEmpty(); cut.OfType<WorkflowCancellationRequestedEvent>().Should().BeEmpty();
            var dispatched = NewSignal();
            b.Outbox.AfterMark = (recordId, attempt, state, applied) =>
            {
                if (recordId == original.OutboxRecordId && attempt == original.DispatchAttempt + 1 && state == OutboxRecordState.Dispatched && applied) dispatched.TrySetResult();
            };
            var survivor = b.Service(); await survivor.StartAsync(token);
            try
            {
                var reopened = await b.Facade.Register(definition).GetHandleOrThrow().GetInstanceAsync(id, token);
                await b.Recorder.Entered.Task.WaitAsync(token);
                await dispatched.Task.WaitAsync(token);
                b.Outbox.BatchLimits.Should().NotBeEmpty().And.OnlyContain(limit => limit == 1);
                (await CompleteOutput(reopened, clock, token)).Should().Be(99);
                b.Recorder.Entries.Should().ContainSingle().Which.Should().Be(physical, "[D06.drain.identity] recovery reuses the admitted logical operation and ordinal");
                var reclaimed = b.Outbox.Claims.Where(v => v.OutboxRecordId == original.OutboxRecordId).Should().ContainSingle().Which;
                reclaimed.Payload.Should().Equal(original.Payload); reclaimed.DispatchAttempt.Should().Be(original.DispatchAttempt + 1);
                (await b.Outbox.GetStateAsync(original.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
                var facts = await b.Port.Inner.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
                facts.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle(); facts.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(WorkflowInstanceStatus.Completed);
            }
            finally { await survivor.StopAsync(token); }
        }
        finally { a.Recorder.Release.TrySetResult(); if (stop is null) stop = service.StopAsync(token); await stop.WaitAsync(token); }
    }
    private sealed class SlotProbe : IDisposable
    {
        private readonly MeterListener listener = new(); private readonly ConcurrentQueue<long> values = new();
        internal SlotProbe()
        {
            listener.InstrumentPublished = (instrument, observer) => { if (instrument.Name == "orca.governance.active_slots") observer.EnableMeasurementEvents(instrument); };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                foreach (var tag in tags) if (tag.Key == "governance.name" && Equals(tag.Value, typeof(Body).AssemblyQualifiedName)) values.Enqueue(value);
            });
            listener.Start();
        }
        internal long Maximum() { values.Clear(); listener.RecordObservableInstruments(); values.Should().NotBeEmpty(); return values.Max(); }
        public void Dispose() => listener.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public sealed class State { public int Value { get; set; } }
    private sealed record Entry(string Operation, int Attempt);
    private sealed class Recorder
    {
        internal ConcurrentQueue<Entry> Entries { get; } = new();
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal TaskCompletionSource Release { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        internal bool Held { get; set; }
        internal bool Cooperative { get; set; }
    }
    private sealed class Body(Recorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Entries.Enqueue(new(context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            recorder.Entered.TrySetResult();
            try
            {
                if (recorder.Held)
                {
                    if (recorder.Cooperative) await recorder.Release.Task.WaitAsync(token);
                    else await recorder.Release.Task;
                }
                context.State.Value = 99;
                return new StepResult.Completed();
            }
            finally { recorder.Returned.TrySetResult(); }
        }
    }
    private sealed class Clock(int year) : TimeProvider
    {
        internal readonly FakeTimeProvider Inner = new(new DateTimeOffset(year, 1, 2, 3, 4, 5, TimeSpan.Zero));
        internal TaskCompletionSource Draining { get; } = NewSignal();
        private int holdUtcRead;
        internal TaskCompletionSource UtcReadEntered { get; } = NewSignal();
        internal ManualResetEventSlim ReleaseUtcRead { get; } = new();
        internal void HoldNextUtcRead() => Interlocked.Exchange(ref holdUtcRead, 1);
        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref holdUtcRead, 0) != 0) { UtcReadEntered.TrySetResult(); if (!ReleaseUtcRead.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("D06 clock barrier was not released"); }
            return Inner.GetUtcNow();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(5) && period == Timeout.InfiniteTimeSpan) Draining.TrySetResult();
            return timer;
        }
    }
    private sealed class Actor : IAsyncDisposable
    {
        internal readonly Recorder Recorder = new();
        internal readonly Port Port;
        internal readonly OutboxPort Outbox;
        internal readonly TimerLog Timers = new();
        internal readonly IWorkflowDefinitionRegistry Facade;
        internal IWorkflowEventIngress Ingress => services.GetRequiredService<IWorkflowEventIngress>();
        internal OutboxClaimRequest ForWorker(OutboxClaimRequest request) =>
            services.GetRequiredService<WorkerBacklogDiagnostics>().ForWorker(request);
        internal bool HasInternalDispatcher => services.GetService<IMessageDispatcher>() is not null;
        internal bool HasInternalPump => services.GetServices<IHostedService>().OfType<OrcaCoreOutboxPumpHostedService>().Any();
        private readonly ServiceProvider services;
        internal Actor(Func<IServiceCollection> createProvider, Clock clock, DurableWorkflowDefinition<string, int> definition, bool singleWorker = false)
        {
            var registrations = createProvider();
            var eventDescriptor = registrations.Single(v => v.ServiceType == typeof(IWorkflowEventStore));
            var outboxDescriptor = registrations.Single(v => v.ServiceType == typeof(IWorkflowOutboxStore));
            object Original(ServiceDescriptor descriptor, IServiceProvider provider) => descriptor.ImplementationInstance ?? descriptor.ImplementationFactory!(provider);
            registrations.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(sp =>
            {
                var actual = (IWorkflowEventStore)Original(eventDescriptor, sp); return new Port(actual) { Inner = actual };
            }));
            registrations.Replace(ServiceDescriptor.Singleton<IWorkflowOutboxStore>(sp => new OutboxPort((IWorkflowOutboxStore)Original(outboxDescriptor, sp))));
            registrations.AddSingleton<ILogger>(Timers);
            registrations.AddSingleton<TimeProvider>(clock); registrations.AddSingleton(Recorder); registrations.AddTransient<Body>();
            registrations.AddOrcaCoreEventReader(WorkflowEventContract.Create(
                EventName.Create("D06-resume"), EventContractVersion.Initial));
            registrations.AddOrcaCoreEventReader(WorkflowEventContract.Create(
                EventName.Create("D06-unmatched"), EventContractVersion.Initial));
            registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [StepExecutionThrottle.For<Body>(1)] },
                ContinuationWorkerConcurrency = singleWorker ? 1 : 8,
                OperatingPolicy = new() { ContinuationDrainTimeout = TimeSpan.FromSeconds(5) },
                ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("d06"), Pools = [] }
            }).AddWorkflow(definition);
            services = registrations.BuildServiceProvider();
            Port = (Port)services.GetRequiredService<IWorkflowEventStore>(); Outbox = (OutboxPort)services.GetRequiredService<IWorkflowOutboxStore>();
            Facade = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        }
        internal async Task InitializeAsync(CancellationToken token)
        {
            foreach (var initializer in services.GetServices<IHostedService>().Where(v => v.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
                await initializer.StartAsync(token);
        }
        internal OrcaCoreContinuationPumpHostedService Service() => services.GetServices<IHostedService>().OfType<OrcaCoreContinuationPumpHostedService>().Single();
        internal OrcaCoreTimerHostedService TimerService() => services.GetServices<IHostedService>().OfType<OrcaCoreTimerHostedService>().Single();
        public async ValueTask DisposeAsync() { Recorder.Release.TrySetResult(); await services.DisposeAsync(); }
    }
    private sealed class Port(IWorkflowEventStore store) : DagEventStoreProbe, IWorkflowStartIdempotencyStore, IWorkflowInboxStore
    {
        internal Func<ProviderCommitBatch, CancellationToken, Task>? Before;
        internal Action<ProviderCommitBatch>? After;
        internal ConcurrentQueue<ProviderCommitBatch> Committed { get; } = new();
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var copy = batch with { Events = batch.Events.ToArray(), OutboxRecords = batch.OutboxRecords.Select(v => v with { Payload = v.Payload.ToArray() }).ToArray(),
                Checkpoint = batch.Checkpoint is { } c ? c with { Payload = c.Payload.ToArray() } : null };
            if (Before is { } before) await before(batch, token);
            var result = await store.AppendAsync(batch, token);
            if (result.IsSuccess) { Committed.Enqueue(copy); After?.Invoke(copy); }
            return result;
        }
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) => ((IWorkflowStartIdempotencyStore)store).GetStartedAsync(key, token);
    public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptDefinitionFanoutAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptStartOrDeliverAsync(value, token);
    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetStartIntentAsync(key, token);
    public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetByEventIdAsync(id, token);
    public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetAsync(instance, id, token);
    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListDefinitionFanoutTargetsAsync(id, token);
    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetMatchSnapshotAsync(request, token);
    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListReceivedAsync(after, max, token);
    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListHandoffRetriesAsync(at, max, token);
    public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(EventId id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    public Task MarkPoisonedAsync(InboxRecordIdentity id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    }
    // Observe successful fenced settlement without replacing the real provider port.
    private sealed class TimerLog : ILogger
    {
        internal TaskCompletionSource<TimerId> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<(TimerId TimerId, InstanceId InstanceId)> Claims { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (level != LogLevel.Debug || state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
            var values = fields.ToDictionary();
            if (values.GetValueOrDefault("TimerId") is not TimerId timer ||
                values.GetValueOrDefault("InstanceId") is not InstanceId instance) return;
            Claims.Enqueue((timer, instance));
            Completed.TrySetResult(timer);
        }
    }
    private sealed class OutboxPort(IWorkflowOutboxStore store) : IWorkflowOutboxStore
    {
        internal ConcurrentQueue<int> BatchLimits { get; } = new();
        internal bool Stopping;
        internal int PostStopClaims;
        internal Action<OutboxRecordId, int, OutboxRecordState, bool>? AfterMark;
        internal ConcurrentQueue<OutboxWrite> Claims { get; } = new();
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int count, CancellationToken token) => ClaimAsync(new OutboxClaimRequest(count, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (Stopping) Interlocked.Increment(ref PostStopClaims);
            BatchLimits.Enqueue(request.MaxCount);
            var rows = await store.ClaimAsync(request, token);
            foreach (var row in rows) Claims.Enqueue(row with { Payload = row.Payload.ToArray() });
            return rows;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => store.GetStateAsync(id, token);
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            var applied = await store.MarkAsync(id, attempt, state, token); AfterMark?.Invoke(id, attempt, state, applied); return applied;
        }
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => store.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => store.ReleaseAsync(id, attempt, token);
    }
}
