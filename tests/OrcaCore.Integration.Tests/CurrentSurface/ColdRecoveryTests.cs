using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class ColdRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue104_OldWorkerLeavesNewVersionRunnableForOwner(bool holdStart)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var id = DefinitionId.New();
        var old = Workflow.Durable<int>(id, DefinitionVersion.Initial).Init<int>(i => i).End(_ => -1).Build();
        var current = Workflow.Durable<int>(id, new DefinitionVersion(2)).Init<int>(i => i)
            .Delay(TimeSpan.FromSeconds(2)).End(s => s.Value).Build();
        var handoff = holdStart ? new StorageReservationProbe.StartHandoff() : null;
        using var first = Worker(db, current, handoff);
        await first.StartAsync(ct);
        var instance = (await Handle(first, current).StartOrGetAsync(42, StartIdempotencyKey.Create("upgrade"), ct)).GetHandleOrThrow();
        // A returned start handle can precede the first drive. Only the v2 worker
        // can register this delay, so hand over the timer after that commit.
        var stream = new WorkflowStreamId(instance.InstanceId);
        var source = first.Services.GetRequiredService<IWorkflowEventStore>();
        async Task<WorkflowTimerScheduledEvent?> ScheduledAsync() =>
            (await source.LoadTailAsync(stream, StreamVersion.Empty, ct)).OfType<WorkflowTimerScheduledEvent>().SingleOrDefault();

        if (handoff is not null)
        {
            try { Assert.Null(await ScheduledAsync()); }
            finally { await handoff.ReleaseAsync(instance.InstanceId, first.Services, ct); }
        }
        WorkflowTimerScheduledEvent? scheduled;
        while ((scheduled = await ScheduledAsync()) is null)
            await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, ct);
        await first.StopAsync(ct);
        using var previous = Worker(db, old);
        await previous.StartAsync(ct);
        var events = previous.Services.GetRequiredService<IWorkflowEventStore>();
        // Leave the old worker alone for the original interval, including on a slow
        // sweep. The owner cannot mask a missing fire or an incompatible-worker park.
        await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, ct);
        while (!(await events.LoadTailAsync(stream, StreamVersion.Empty, ct)).OfType<WorkflowTimerFiredEvent>().Any())
            await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, ct);
        async Task CheckAsync()
        {
            var journal = await events.LoadTailAsync(stream, StreamVersion.Empty, ct);
            Assert.Equal(scheduled.TimerId, Assert.Single(journal.OfType<WorkflowTimerFiredEvent>()).TimerId);
            Assert.Empty(journal.OfType<WorkflowParkedEvent>());
            Assert.Empty(journal.OfType<WorkflowContinuationAttemptFailedEvent>());
        }
        await CheckAsync();
        using var owner = Worker(db, current);
        await owner.StartAsync(ct);
        var restored = await Handle(owner, current).GetInstanceAsync(instance.InstanceId, ct);
        Assert.Equal(42, await restored.WaitForOutputAsync(ct));
        await CheckAsync();
        await owner.StopAsync(ct);
        await previous.StopAsync(ct);
    }

    [Fact]
    public async Task Issue108_ExpiredWaitKeepsItsOriginalLocationAcrossReplacement()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var approval = WorkflowEventContract<int>.Create(EventName.Create("approve"), EventContractVersion.Initial);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .Delay(TimeSpan.FromMilliseconds(200))
            .Wait(approval, _ => CorrelationId.Create("payment"), TimeSpan.FromSeconds(3)).End(s => s.Value).Build();
        using var first = Worker(db, flow);
        await first.StartAsync(ct);
        var instance = (await Handle(first, flow).StartOrGetAsync(42, StartIdempotencyKey.Create("approval"), ct)).GetHandleOrThrow();
        while ((await instance.GetSnapshotAsync(ct)).ActiveWaits.Count == 0) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        var location = Assert.Single((await instance.GetSnapshotAsync(ct)).ActiveWaits).AuthoredLocation.Value;
        Assert.NotEqual("workflow:$", location);
        await first.StopAsync(ct);
        using var next = Worker(db, flow);
        await next.StartAsync(ct);
        var recovered = await Handle(next, flow).GetInstanceAsync(instance.InstanceId, ct);
        var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await recovered.WaitForOutputAsync(ct));
        Assert.Equal("WF-WAIT-TIMEOUT", error.Failure?.Code);
        Assert.Equal(location, error.Failure?.AuthoredLocation.Value);
        Assert.Equal(location, (await recovered.GetSnapshotAsync(ct)).Failure?.AuthoredLocation.Value);
        await next.StopAsync(ct);
    }

    [Fact]
    public async Task Issue107_HistoricalParkDiagnosticStaysOnOperationalProjection()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .Delay(TimeSpan.FromHours(1)).End(s => s.Value).Build();
        using var first = Worker(db, flow);
        await first.StartAsync(ct);
        var instance = (await Handle(first, flow).StartOrGetAsync(42, StartIdempotencyKey.Create("parked"), ct)).GetHandleOrThrow();
        var projections = first.Services.GetRequiredService<IWorkflowProjectionStore>();
        const string diagnostic = "Continuation advancement failed 5 times; last: NotSupportedException: value refused";
        // Start acceptance can precede the worker's commit of the delay.
        var parked = await DurableObservation.ReadUntilAsync(instance,
            snapshot => snapshot.Status == WorkflowInstanceStatus.Waiting, ct);
        Assert.Equal(WorkflowInstanceStatus.Waiting, parked.Status);
        // Reproduce an old stored diagnostic. A live managed stream rejects
        // standalone projection imports, so seed the historical row in the fixture database.
        await using (var connection = new Npgsql.NpgsqlConnection(db.GetConnectionString()))
        {
            await connection.OpenAsync(ct);
            await using var seed = new Npgsql.NpgsqlCommand(
                "update orcacore_instance_projections set error_summary=@diagnostic where instance_id=@id and status='Waiting'",
                connection);
            seed.Parameters.AddWithValue("id", instance.InstanceId.Value);
            seed.Parameters.AddWithValue("diagnostic", diagnostic);
            Assert.Equal(1, await seed.ExecuteNonQueryAsync(ct));
        }
        Assert.Equal(diagnostic, (await projections.GetAsync(instance.InstanceId, ct)).Value.ErrorSummary);
        Assert.Null((await instance.GetSnapshotAsync(ct)).Failure);
        await first.StopAsync(ct);
        using var next = Worker(db, flow);
        await next.StartAsync(ct);
        var restored = await Handle(next, flow).GetInstanceAsync(instance.InstanceId, ct);
        Assert.Null((await restored.GetSnapshotAsync(ct)).Failure);
        var operational = next.Services.GetRequiredService<IWorkflowProjectionStore>();
        Assert.Equal(diagnostic, (await operational.GetAsync(instance.InstanceId, ct)).Value.ErrorSummary);
        await next.StopAsync(ct);
    }

    [Fact]
    [Trait("Scenario", "INT-MN-001")]
    [Trait("AC", "AC-315")]
    [Trait("AC", "AC-304")]
    [Trait("AC", "DR-AC-001")]
    public Task TwoHosts_RacingDeliveriesMatchTheWaitOnce() => DeliverAcrossHostsAsync(replace: false);

    [Fact]
    [Trait("Scenario", "INT-MN-015")]
    [Trait("AC", "AC-504")]
    [Trait("AC", "AC-304")]
    [Trait("AC", "AC-306")]
    [Trait("AC", "AC-308")]
    [Trait("AC", "DR-AC-002")]
    public Task ColdWait_ReplacementHostCompletesTheOriginalWait() => DeliverAcrossHostsAsync(replace: true);

    private static async Task DeliverAcrossHostsAsync(bool replace)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var signal = WorkflowEventContract.Create(EventName.Create("resume"), EventContractVersion.Initial);
        var key = CorrelationId.Create("one-wait");
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Increment>().Wait(signal, _ => key).Then<Increment>().End(s => s.Value).Build();
        using var first = Worker(db, flow);
        await first.StartAsync(ct);
        var started = (await Handle(first, flow).StartOrGetAsync(40, StartIdempotencyKey.Create("shared"), ct)).GetHandleOrThrow();
        var id = started.InstanceId;
        // A worker can own the first visit. Observe the intended wait before stopping or racing hosts.
        var snapshot = await DurableObservation.ReadUntilAsync(started,
            s => s.Status == WorkflowInstanceStatus.Waiting &&
                 s.ActiveWaits.Any(w => signal.Equals(w.EventContract) && key.Equals(w.CorrelationId)), ct);
        Assert.Equal(WorkflowInstanceStatus.Waiting, snapshot.Status);
        var active = Assert.Single(snapshot.ActiveWaits);
        var original = first.Services.GetRequiredService<IWorkflowEventStore>();
        var history = await original.LoadTailAsync(new(id), StreamVersion.Empty, ct);
        var registration = Assert.Single(history.OfType<WorkflowWaitRegisteredEvent>());
        Assert.Equal(WaitMode.Cold, registration.Mode);
        Assert.Equal(registration.WaitId, active.WaitId);
        if (replace) await first.StopAsync(ct);
        using var second = Worker(db, flow);
        await second.StartAsync(ct);
        // The replacement may admit a new version while the first is parked.
        var updated = Workflow.Durable<int>(flow.DefinitionId, new DefinitionVersion(2))
            .Init<int>(n => n).End(s => -s.Value).Build();
        second.Services.GetRequiredService<IWorkflowDefinitionRegistry>().Register(updated).GetHandleOrThrow();
        var projections = second.Services.GetRequiredService<IWorkflowProjectionStore>();
        var waiting = Assert.Single(await projections.FindActiveWaitsAsync(
            flow.DefinitionId, signal.EventName, signal.Version, key, ct));
        Assert.Equal(id, waiting.InstanceId);
        Assert.Equal(flow.DefinitionId, waiting.DefinitionId);
        Assert.Equal(flow.DefinitionVersion, waiting.DefinitionVersion);
        Assert.Equal(WorkflowInstanceStatus.Waiting, waiting.Status);
        Assert.Equal(registration.WaitId, Assert.Single(waiting.ActiveWaits).WaitId);
        var restored = await Handle(second, flow).GetInstanceAsync(id, ct);
        Assert.Single((await restored.GetSnapshotAsync(ct)).ActiveWaits);
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<WorkflowEventAcceptanceResult> SubmitAsync(IHost host, string name)
        {
            var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
            var message = WorkflowInboundEvent.Create(signal, EventId.Create(name), key, null,
                DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(id));
            await send.Task.WaitAsync(ct);
            return await ingress.AcceptAsync(message, ct);
        }
        var deliveries = new List<Task<WorkflowEventAcceptanceResult>> { SubmitAsync(second, "second") };
        if (!replace) deliveries.Add(SubmitAsync(first, "first"));
        send.SetResult();
        Assert.Contains(await Task.WhenAll(deliveries), item => item is WorkflowEventAcceptanceResult.Accepted);
        Assert.Equal(42, await restored.WaitForOutputAsync(ct));
        var events = second.Services.GetRequiredService<IWorkflowEventStore>();
        var facts = await events.LoadTailAsync(new(id), StreamVersion.Empty, ct);
        var binding = Assert.Single(facts.OfType<WorkflowStartedEvent>());
        Assert.Equal(flow.DefinitionVersion, binding.DefinitionVersion);
        Assert.Equal(flow.DefinitionFingerprint.Value, binding.DefinitionFingerprint);
        Assert.Equal("orcacore-json-v1", binding.InputContentType);
        var checkpoint = DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(id, ct)).Value.Payload);
        Assert.Equal(binding.DefinitionVersion, checkpoint.PlanBinding.DefinitionVersion);
        Assert.Equal(binding.DefinitionFingerprint, checkpoint.PlanBinding.PlanFingerprint);
        Assert.Equal(2, facts.OfType<WorkflowStepCompletedEvent>().Select(e => e.StepPath).Distinct().Count());
        Assert.Equal(2, facts.OfType<WorkflowStepCompletedEvent>().Count());
        Assert.Empty(await projections.FindActiveWaitsAsync(flow.DefinitionId, signal.EventName, signal.Version, key, ct));
        Assert.Equal(registration.EventId, Assert.Single(facts.OfType<WorkflowWaitRegisteredEvent>()).EventId);
        var match = Assert.Single(facts.OfType<WorkflowWaitMatchedEvent>());
        Assert.Equal(registration.WaitId, match.WaitId);
        Assert.Contains(match.MatchedEventId.Value, replace ? new[] { "second" } : new[] { "first", "second" });
        Assert.Single(facts.OfType<WorkflowCompletedEvent>());
        Assert.Empty((await restored.GetSnapshotAsync(ct)).ActiveWaits);
        await second.StopAsync(ct);
        if (!replace) await first.StopAsync(ct);
    }

    private static DurableDefinitionHandle<T, T> Handle<T>(IHost host, DurableWorkflowDefinition<T, T> flow) =>
        host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);

    private static IHost Worker<T>(PostgreSqlContainer db, DurableWorkflowDefinition<T, T> flow,
        StorageReservationProbe.StartHandoff? handoff = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddTransient<Increment>().AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreEventReader(WorkflowEventContract.Create(EventName.Create("resume"), EventContractVersion.Initial));
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        handoff?.Register(builder.Services);
        return builder.Build();
    }

    private sealed class Increment : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            context.ReplaceState(context.State + 1);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
