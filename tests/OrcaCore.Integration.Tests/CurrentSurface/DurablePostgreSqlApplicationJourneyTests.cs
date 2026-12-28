using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class DurablePostgreSqlApplicationJourneyTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync()
    {
        await container.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await container.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentStartWithRehydratedInstanceIdKeepsTheCommittedWait()
    {
        var token = TestContext.Current.CancellationToken;
        // Only the two foreground drivers may enter the correlation callback.
        // Start provider initialization without starting the continuation pumps.
        IHost BuildHost()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(
                new PostgreSqlDurableProviderOptions(container.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions());
            return builder.Build();
        }

        using var first = BuildHost();
        using var second = BuildHost();
        foreach (var host in new[] { first, second })
        {
            await host.Services.GetServices<IHostedService>().Single(service =>
                service.GetType().Assembly == typeof(PostgreSqlDurableProviderOptions).Assembly).StartAsync(token);
        }
        await DurableInMemoryApplicationJourneyTests.CheckConcurrentStartAsync(first.Services, second.Services);
    }

    [Fact]
    [Trait("AC", "AC-104")]
    public async Task CorrelationEventAcceptedBeforeStart_IsAppliedWhenPostgreSqlWaitRegisters()
    {
        var definitionId = DefinitionId.New();
        var eventContract = WorkflowEventContract.Create(
            EventName.Create("postgres-before-wait"),
            new EventContractVersion(2));
        var correlation = CorrelationId.Create("postgres-before-wait");
        var definition = Workflow.Durable<JourneyState>(definitionId, DefinitionVersion.Initial)
            .Init<JourneyInput>(input => new JourneyState(input.Value))
            .Wait(eventContract, _ => correlation)
            .End(WorkflowOutcomeName.Create("finished"))
            .Build();
        var eventId = EventId.Create("postgres-before-wait");

        await using (var ingressOnly = await DurableTestHosts.StartPostgreSqlAsync(
            container.GetConnectionString(), TestContext.Current.CancellationToken, eventContract))
        {
            var accepted = await ingressOnly.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(
                WorkflowInboundEvent.Create(
                    eventContract,
                    eventId,
                    correlation,
                    causationEventId: null,
                    DateTimeOffset.Parse("2026-08-06T12:00:00Z"),
                    new WorkflowEventRoute.Correlation(definitionId)),
                TestContext.Current.CancellationToken);
            accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        }

        await using var host = await DurableTestHosts.StartPostgreSqlAsync(
            container.GetConnectionString(),
            TestContext.Current.CancellationToken,
            eventContract);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition)
            .GetHandleOrThrow();
        var started = await handle.StartOrGetAsync(
            new JourneyInput(1),
            StartIdempotencyKey.Create("postgres-before-wait"),
            TestContext.Current.CancellationToken);

        var instance = started.GetHandleOrThrow();
        var token = TestContext.Current.CancellationToken;
        var terminal = await DurableObservation.ReadTerminalAsync(instance, token);
        terminal.Status.Should().Be(WorkflowInstanceStatus.Completed);
        terminal.Outcome.Should().Be(WorkflowOutcomeName.Create("finished"));
        var inbox = await host.Services.GetRequiredService<IWorkflowInboxStore>()
            .GetByEventIdAsync(eventId, token);
        inbox.Value.State.Should().Be(InboxRecordState.Applied);
        inbox.Value.InstanceId.Should().Be(instance.InstanceId);
        inbox.Value.AcceptanceSequence.Should().BePositive();

        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        var batch = host.Services.GetRequiredService<Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>>();
        batch.Target.Should().BeSameAs(store);
        var id = instance.InstanceId;
        var expected = (await store.LoadCheckpointAsync(id, token)).Value;
        var read = await batch([InstanceId.Parse(Guid.NewGuid().ToString()), id], token);
        read.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
    }

    [Fact]
    [Trait("AC", "DR-AC-030")]
    public async Task ReplacementHost_ReopensAndCompletesPersistedWorkflow()
    {
        var continueEvent = EventName.Create("continue");
        var resume = WorkflowEventContract.Create(continueEvent, EventContractVersion.Initial);
        var pendingSignal = WorkflowEventContract.Create(
            EventName.Create("not-currently-awaited"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("durable-postgresql-replacement");
        var definition = Workflow.Durable<JourneyState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<JourneyInput>(input => new JourneyState(input.Value))
            .Wait(resume, _ => correlation)
            .End(
                state => new JourneyOutput(state.Value.Value + 1),
                WorkflowOutcomeName.Create("finished"))
            .Build();
        var startKey = StartIdempotencyKey.Create("durable-postgresql-replacement");
        InstanceId firstInstanceId;

        await using (var firstHost = await DurableTestHosts.StartPostgreSqlAsync(
                         container.GetConnectionString(),
                         TestContext.Current.CancellationToken))
        {
            var definitions = firstHost.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var handle = definitions.Register(definition).GetHandleOrThrow();
            var start = await handle.StartOrGetAsync(
                new JourneyInput(41),
                startKey,
                TestContext.Current.CancellationToken);
            start.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<JourneyOutput>>.Accepted>()
                .Which.WasExisting.Should().BeFalse();
            var instance = start.GetHandleOrThrow();
            firstInstanceId = instance.InstanceId;
            // The worker can still be registering the wait when the start is accepted.
            var parked = await DurableObservation.ReadUntilAsync(instance,
                snapshot => snapshot.Status == WorkflowInstanceStatus.Waiting, TestContext.Current.CancellationToken);
            parked.Status.Should().Be(WorkflowInstanceStatus.Waiting);
            var wait = parked.ActiveWaits.Should().ContainSingle().Which;
            wait.EventContract.Should().Be(resume);
            wait.CorrelationId.Should().Be(correlation);
        }

        await using var replacementHost =
            await DurableTestHosts.StartPostgreSqlAsync(
                container.GetConnectionString(),
                TestContext.Current.CancellationToken,
                resume,
                pendingSignal);
        var replacementDefinitions =
            replacementHost.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var replacementHandle = replacementDefinitions.Register(definition).GetHandleOrThrow();
        var ingress = replacementHost.Services.GetRequiredService<IWorkflowEventIngress>();

        var replay = await replacementHandle.StartOrGetAsync(
            new JourneyInput(41),
            startKey,
            TestContext.Current.CancellationToken);
        replay.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<JourneyOutput>>.Accepted>()
            .Which.WasExisting.Should().BeTrue();
        replay.GetHandleOrThrow().InstanceId.Should().Be(firstInstanceId);

        var pendingEventId = EventId.Create("durable-postgresql-pending-before-terminal");
        var pending = await ingress.AcceptAsync(
            WorkflowInboundEvent.Create(
                pendingSignal,
                pendingEventId,
                CorrelationId.Create("durable-postgresql-pending-before-terminal"),
                causationEventId: null,
                DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(firstInstanceId)),
            TestContext.Current.CancellationToken);

        var delivery = await ingress.AcceptAsync(
                WorkflowInboundEvent.Create(
                    resume,
                    EventId.Create("durable-postgresql-continue"),
                    correlation,
                    causationEventId: null,
                    DateTimeOffset.UtcNow,
                    new WorkflowEventRoute.Direct(firstInstanceId)),
                TestContext.Current.CancellationToken);

        delivery.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await replay.WaitForOutputAsync(TestContext.Current.CancellationToken))
            .Should().Be(new JourneyOutput(42));
        var completed = await replay.GetHandleOrThrow().GetSnapshotAsync(
            TestContext.Current.CancellationToken);
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.Outcome.Should().Be(WorkflowOutcomeName.Create("finished"));
        pending.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        var inboxStore = replacementHost.Services.GetRequiredService<IWorkflowInboxStore>();
        var poisoned = await inboxStore.GetByEventIdAsync(
            pendingEventId,
            TestContext.Current.CancellationToken);
        poisoned.Value.State.Should().Be(InboxRecordState.Poisoned);
        poisoned.Value.PoisonCode.Should().Be("target-terminal");

        var providerRejectedEventId = EventId.Create("durable-postgresql-provider-after-terminal");
        var providerRejected = await inboxStore.AcceptAsync(
            new InboxAcceptance(
                new DurableEventEnvelope
                {
                    EventId = providerRejectedEventId,
                    EventName = continueEvent.Value,
                    EventContractVersion = EventContractVersion.Initial.Value,
                    CorrelationId = correlation,
                    OccurredAt = DateTimeOffset.UtcNow,
                    Route = new DurableEventRouteEnvelope
                    {
                        Kind = "direct",
                        InstanceId = firstInstanceId
                    }
                },
                "durable-postgresql-provider-after-terminal",
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        providerRejected.Disposition.Should().Be(InboxAcceptanceCommitDisposition.DirectInstanceTerminal);
        (await inboxStore.GetByEventIdAsync(
                providerRejectedEventId,
                TestContext.Current.CancellationToken))
            .HasValue.Should().BeFalse();

        var afterTerminal = await ingress.AcceptAsync(
            WorkflowInboundEvent.Create(
                resume,
                EventId.Create("durable-postgresql-after-terminal"),
                correlation,
                causationEventId: null,
                DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(firstInstanceId)),
            TestContext.Current.CancellationToken);
        afterTerminal.Should().BeOfType<WorkflowEventAcceptanceResult.Rejected>()
            .Which.Reason.Should().BeOfType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>();
    }

    private sealed record JourneyInput(int Value);

    private sealed record JourneyState(int Value);

    private sealed record JourneyOutput(int Value);
}
