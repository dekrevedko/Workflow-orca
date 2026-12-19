using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class DurableCreationTimeCertification
{
    public static async Task ColdLifecycleAsync(Func<IServiceCollection> provider, bool legacy, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        token = deadline.Token;
        var clock = new Clock(new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero));
        var contract = WorkflowEventContract.Create(EventName.Create("creation-resume"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("creation-" + Guid.NewGuid().ToString("N"));
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(contract, _ => correlation).End(value => value.Value).Build();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        foreach (var schedule in new[] { "resume", "cancel", "terminate" })
        {
            clock.Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
            InstanceId id;
            WorkflowStartedEvent origin;
            long parkedVersion;
            using (var first = await Root.CreateAsync(provider(), clock, token))
            {
                var handle = first.Registry.Register(definition).GetHandleOrThrow();
                var instance = (await handle.StartOrGetAsync(7,
                    StartIdempotencyKey.Create(Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
                id = instance.InstanceId;
                var facts = await first.Events.LoadTailAsync(new(id), StreamVersion.Empty, token);
                origin = facts.OfType<WorkflowStartedEvent>().Should().ContainSingle().Which;
                origin.OccurredAt.Should().Be(clock.Now);
                var checkpoint = (await first.Events.LoadCheckpointAsync(id, token)).Value;
                checkpoint.Status.Should().Be(WorkflowInstanceStatus.Waiting);
                checkpoint.RuntimeState.ActiveWaits.Should().ContainSingle();
                checkpoint.RuntimeState.CreatedAt.Should().Be(origin.OccurredAt, "the actual parked driver writes creation metadata");
                checkpoint.RuntimeState.UpdatedAt.Should().Be(facts[^1].OccurredAt);
                parkedVersion = checkpoint.StreamVersion.Value;
                var raw = (await first.Projections.GetAsync(id, token)).Value;
                raw.CreatedAt.Should().Be(origin.OccurredAt);
                if (legacy)
                {
                    var old = JsonSerializer.SerializeToNode(checkpoint.RuntimeState, json)!.AsObject();
                    old.Remove("createdAt"); old.Remove("updatedAt");
                    var replaced = checkpoint with { RuntimeState = old.Deserialize<WorkflowRuntimeCheckpointState>(json)! };
                    (await InstanceOwnerTests.AppendFixtureAsync(first.Events, new ProviderCommitBatch
                    {
                        StreamId = new(id), ExpectedVersion = checkpoint.StreamVersion, Checkpoint = replaced
                    }, token)).IsSuccess.Should().BeTrue();
                    // This deliberately wrong stored row must heal on a winning engine write.
                    await first.Projections.ApplyAsync([new(id, ProjectionOperationKind.UpsertSummary)
                        { InstanceSnapshot = raw with { CreatedAt = clock.Now.AddDays(3) } }], token);
                }
            }

            clock.Now = clock.Now.AddHours(2);
            using var cold = await Root.CreateAsync(provider(), clock, token);
            var selected = (await cold.Events.LoadCheckpointAsync(id, token)).Value;
            var before = (await cold.Projections.GetAsync(id, token)).Value;
            selected.InstanceId.Should().Be(id); selected.StreamVersion.Value.Should().Be(parkedVersion);
            selected.RuntimeState.ActiveWaits.Should().ContainSingle();
            selected.RuntimeState.CreatedAt.Should().Be(legacy ? null : origin.OccurredAt);
            selected.RuntimeState.UpdatedAt.Should().Be(legacy ? null : origin.OccurredAt);
            before.CreatedAt.Should().Be(legacy ? origin.OccurredAt.AddDays(3) : origin.OccurredAt,
                "the cold provider must independently confirm the seeded repair precondition");
            var selectedBytes = JsonSerializer.Serialize(selected, json);
            var beforeBytes = JsonSerializer.Serialize(before, json);
            var reopened = await cold.Registry.Register(definition).GetHandleOrThrow().GetInstanceAsync(id, token);
            JsonSerializer.Serialize((await cold.Events.LoadCheckpointAsync(id, token)).Value, json).Should().Be(selectedBytes);
            JsonSerializer.Serialize((await cold.Projections.GetAsync(id, token)).Value, json).Should().Be(beforeBytes,
                "binding a cold handle must not repair either provider record");
            var incomingId = EventId.Create(Guid.NewGuid().ToString());
            if (schedule == "resume")
                (await cold.Ingress.AcceptAsync(WorkflowInboundEvent.Create(contract,
                    incomingId, correlation, null, clock.Now,
                    new WorkflowEventRoute.Direct(id)), token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
            else if (schedule == "cancel")
                (await reopened.RequestCancellationAsync(token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
            else (await reopened.TerminateAsync(token)).Should().Be(WorkflowTerminationStatus.Terminated);

            // Independent raw provider oracle precedes every public GetSnapshot call.
            var actual = (await cold.Projections.GetAsync(id, token)).Value;
            var journal = await cold.Events.LoadTailAsync(new(id), StreamVersion.Empty, token);
            actual.CreatedAt.Should().Be(origin.OccurredAt, $"[RawOrigin] {schedule} after a cold {(legacy ? "legacy" : "modern")} checkpoint");
            actual.UpdatedAt.Should().Be(clock.Now); actual.LastActiveAt.Should().Be(clock.Now);
            actual.StreamVersion.Should().Be(journal.Count).And.BeGreaterThan(parkedVersion);
            actual.DefinitionId.Should().Be(origin.DefinitionId); actual.DefinitionVersion.Should().Be(origin.DefinitionVersion);
            journal.OfType<WorkflowStartedEvent>().Should().ContainSingle().Which.Should().BeEquivalentTo(origin);
            actual.Status.Should().Be(schedule switch
            {
                "resume" => WorkflowInstanceStatus.Completed,
                "cancel" => WorkflowInstanceStatus.Cancelled,
                _ => WorkflowInstanceStatus.Terminated
            });
            if (schedule == "resume")
            {
                journal.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
                journal.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle(fact =>
                    fact.MatchedEventId.Equals(incomingId) && fact.WaitId.Equals(selected.RuntimeState.ActiveWaits[0].WaitId));
            }
            if (schedule == "cancel") journal.OfType<WorkflowCancellationRequestedEvent>().Should().ContainSingle();
            if (schedule == "terminate") journal.OfType<WorkflowTerminalEvent>().Should().ContainSingle(fact => fact.Status == WorkflowInstanceStatus.Terminated);
            (await reopened.GetSnapshotAsync(token)).StartedAt.Should().Be(origin.OccurredAt);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                legacy, schedule, instanceId = id.Value, provider = cold.Events.GetType().FullName,
                origin = origin.OccurredAt, actual.CreatedAt, actual.UpdatedAt, actual.Status,
                beforeCreatedAt = before.CreatedAt, checkpointCreatedAt = selected.RuntimeState.CreatedAt,
                checkpointUpdatedAt = selected.RuntimeState.UpdatedAt, readOnlyBindingUnchanged = true,
                parkedVersion, actual.StreamVersion, facts = journal.Select(fact => fact.GetType().Name)
            }, json));
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Root : IDisposable
    {
        private readonly IHost host;
        private readonly DurableFacadeNotificationHub notifications = new();
        internal IWorkflowEventStore Events { get; }
        internal IWorkflowProjectionStore Projections { get; }
        internal DurableWorkflowDefinitionRegistry Registry { get; }
        internal DurableWorkflowEventIngressCore Ingress { get; }
        private Root(IHost host, TimeProvider clock)
        {
            this.host = host;
            Events = host.Services.GetRequiredService<IWorkflowEventStore>();
            Projections = host.Services.GetRequiredService<IWorkflowProjectionStore>();
            var processor = new DurableCommandProcessor(Events, runtimeObserver: notifications);
            var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), clock, projectionStore: Projections);
            Registry = new(runtime, Projections, Events, processor, notifications, clock);
            Ingress = new(runtime, Projections, host.Services.GetRequiredService<IWorkflowInboxStore>());
        }
        internal static async Task<Root> CreateAsync(IServiceCollection services, TimeProvider clock, CancellationToken token)
        {
            var host = Host.CreateDefaultBuilder().ConfigureServices(registered =>
                { foreach (var service in services) registered.Add(service); }).Build();
            try
            {
                // Only provider schema initialization: the test explicitly drives the engine.
                foreach (var service in host.Services.GetServices<IHostedService>()) await service.StartAsync(token);
                return new(host, clock);
            }
            catch { host.Dispose(); throw; }
        }
        public void Dispose() { notifications.Dispose(); host.Dispose(); }
    }
}
