using AwesomeAssertions;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Durable.Hosting.Dag;
using OrcaCore.Hosting.Services;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.TestSupport;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagChildRecoveryTests
{
    [Fact]
    public Task Reconciliation_RejectsContradictoryJoinedOutput_ThenReplaysRestoredOperation() =>
        ReconcileJoinedOutputAsync(null);

    [Theory(Explicit = true)]
    [Trait(Traits.Container, "Relational")]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    public async Task Reconciliation_RelationalJoinedOutput(string provider)
    {
        await using IDatabaseContainer database = provider switch
        {
            "PostgreSql" => new PostgreSqlBuilder("postgres:17-alpine").Build(),
            "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        await database.StartAsync(TestContext.Current.CancellationToken);
        await ReconcileJoinedOutputAsync(services =>
        {
            if (provider == "PostgreSql")
                services.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public"));
            else services.AddOrcaCoreSqlServerDurableProvider(new(database.GetConnectionString(), "dag_reconcile"));
        });
    }

    private static async Task ReconcileJoinedOutputAsync(Action<IServiceCollection>? configureProvider)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input).End(state => state.Value + 1).Build();
        await using var services = ReconciliationServices(workflow, configureProvider);
        if (configureProvider is not null)
            await services.GetServices<IHostedService>().Single(service =>
                service.GetType().Assembly == typeof(PostgreSqlDurableProviderOptions).Assembly ||
                service.GetType().Assembly == typeof(SqlServerDurableProviderOptions).Assembly).StartAsync(token);
        var events = services.GetRequiredService<IWorkflowEventStore>();
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        var (run, _) = await DagPumpRunFixture.CreateAsync(events, workflow, false, token, branches: true);
        var pump = services.GetRequiredService<DurableDagChildPump>();
        (await pump.PumpOnceAsync(Request(), token)).Should().Be(1);
        var child = run.Nodes[0].ChildInstanceId!;
        var driver = services.GetServices<IHostedService>().OfType<OrcaCoreContinuationPumpHostedService>().Single();
        await driver.StartAsync(token);
        try
        {
            var handle = await services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(workflow.Reference)
                .GetInstanceAsync(child, token);
            (await handle.WaitForOutputAsync(token)).Should().Be(42);
        }
        finally { await driver.StopAsync(CancellationToken.None); }

        var poll = Request() with { KindSelector = OutboxKindSelector.Including("dag-child-join-v1") };
        var original = (await outbox.ClaimAsync(poll, token)).Should().ContainSingle().Which;
        (await services.GetRequiredService<IDurableDagChildHandler>().HandleAsync(original, token)).Should().BeTrue();
        var joined = await DagPumpRunFixture.ReadAsync(events, run.RunId, token);
        var joinOperation = (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), StreamVersion.Empty, token))
            .Single(record => record.Kind == DagRunRecordKindV1.ChildJoined).OperationId;
        joined.Nodes[0].Output!.Bytes.Should().Equal("42"u8.ToArray());
        joined.Nodes.Skip(1).Should().OnlyContain(node => node.ChildInstanceId == null);
        var checkpoint = (await events.LoadCheckpointAsync(child, token)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var changed = envelope with { Output = envelope.Output! with { Payload = "43"u8.ToArray() } };
        (await ProviderCertification.InstanceOwnerTests.AppendFixtureAsync(events, new ProviderCommitBatch
        {
            StreamId = new(child), ExpectedVersion = checkpoint.StreamVersion,
            Checkpoint = checkpoint with { Payload = changed.Serialize() }
        }, token)).IsSuccess.Should().BeTrue();
        var recorder = new RecordingChildHandler(services.GetRequiredService<IDurableDagChildHandler>());
        var redelivery = new DurableDagChildPump(outbox, recorder);
        ProviderCertification.InstanceOwnerTests.AdvanceClaimClock(events, poll.LeaseDuration);
        (await redelivery.PumpOnceAsync(poll with { ClaimedAt = poll.ClaimedAt + poll.LeaseDuration }, token)).Should().Be(0);
        var reclaimed = recorder.Handled.Should().ContainSingle().Which;
        reclaimed.OutboxRecordId.Should().Be(original.OutboxRecordId);
        reclaimed.DagRunOwner.Should().Be(run.RunId);
        reclaimed.Payload.Should().Equal(original.Payload);
        reclaimed.DispatchAttempt.Should().Be(original.DispatchAttempt + 1);
        var poison = (await outbox.GetDispatchSnapshotAsync(original.OutboxRecordId, token)).Value;
        poison.State.Should().Be(OutboxRecordState.Poisoned);
        poison.PoisonCode.Should().Be("DAG_PROTOCOL_INVALID");
        poison.PoisonDetail.Should().Contain("joined outcome conflicts");
        var faulted = await DagPumpRunFixture.ReadAsync(events, run.RunId, token);
        faulted.State.Should().Be(DagRunStateV1.IntegrityFault);
        faulted.Nodes.Should().BeEquivalentTo(joined.Nodes);
        faulted.Nodes.Select(node => node.Ordinal).Should().Equal(0, 1, 2);
        faulted.Nodes.Skip(1).Should().OnlyContain(node => node.ChildInstanceId == null && node.Input == null);
        (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), joined.StreamVersion, token))
            .Select(record => record.Kind).Should().Equal(DagRunRecordKindV1.IntegrityFaulted);
        var frozenParent = (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value;
        var frozenChild = (await events.LoadCheckpointAsync(child, token)).Value;
        DurableExecutionEnvelopeV2.Deserialize(frozenChild.Payload).Output!.Payload.Should().Equal("43"u8.ToArray());
        var childPoll = Request() with
        {
            KindSelector = OutboxKindSelector.Including("dag-child-start-v1", "dag-child-cancel-v1", "dag-child-join-v1")
        };
        var operation = Guid.NewGuid();
        var bridge = services.GetRequiredService<IDurableDagRunBridgeV1>();

        async Task<DurableDagTurnV1> BeginAsync(IDurableDagRunBridgeV1 owner) =>
            (await owner.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.IntegrityReconciliation), token)).Turn!;

        async Task AssertUnchangedAsync()
        {
            (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value
                .Should().BeEquivalentTo(frozenParent);
            (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value.Payload
                .Should().Equal(frozenParent.Payload);
            (await events.LoadCheckpointAsync(child, token)).Value.Should().BeEquivalentTo(frozenChild);
            (await events.LoadCheckpointAsync(child, token)).Value.Payload.Should().Equal(frozenChild.Payload);
            (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), faulted.StreamVersion, token)).Should().BeEmpty();
            (await outbox.GetDispatchSnapshotAsync(original.OutboxRecordId, token)).Value.Should().Be(poison);
            (await outbox.ClaimAsync(childPoll, token)).Should().BeEmpty("rejection creates no additional child work");
        }

        var rejectedTurn = await BeginAsync(bridge);
        try
        {
            (await bridge.ReconcilePoisonAsync(run.RunId, operation, rejectedTurn.Fence, rejectedTurn.Version, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.IntegrityConflict);
            await AssertUnchangedAsync();
            (await bridge.ReconcilePoisonAsync(run.RunId, operation, rejectedTurn.Fence, joined.StreamVersion, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.VersionConflict);
            await AssertUnchangedAsync();
        }
        finally { await bridge.EndTurnAsync(rejectedTurn, CancellationToken.None); }

        // Controlled evidence restoration, not a supported application repair API.
        var currentChild = (await events.LoadCheckpointAsync(child, token)).Value;
        (await ProviderCertification.InstanceOwnerTests.AppendFixtureAsync(events, new ProviderCommitBatch
        {
            StreamId = new(child), ExpectedVersion = currentChild.StreamVersion,
            Checkpoint = checkpoint with { StreamVersion = currentChild.StreamVersion }
        }, token)).IsSuccess.Should().BeTrue();
        frozenChild = (await events.LoadCheckpointAsync(child, token)).Value;
        frozenChild.Payload.Should().Equal(checkpoint.Payload);
        DurableExecutionEnvelopeV2.Deserialize(frozenChild.Payload).Output!.Payload.Should().Equal("42"u8.ToArray());
        // A host without the installed output definition cannot establish agreement.
        await using var uninstalled = ReconciliationServices(workflow, collection =>
        {
            collection.AddSingleton(events);
            collection.AddSingleton(outbox);
        }, install: false);
        var unavailable = uninstalled.GetRequiredService<IDurableDagRunBridgeV1>();
        var unavailableTurn = await BeginAsync(unavailable);
        try
        {
            (await unavailable.ReconcilePoisonAsync(run.RunId, operation, unavailableTurn.Fence, unavailableTurn.Version, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.IntegrityConflict);
            await AssertUnchangedAsync();
        }
        finally { await unavailable.EndTurnAsync(unavailableTurn, CancellationToken.None); }

        var wrongPurpose = (await bridge.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
        try
        {
            Func<Task> invalid = () => bridge.ReconcilePoisonAsync(run.RunId, operation, wrongPurpose.Fence, wrongPurpose.Version, token).AsTask();
            await invalid.Should().ThrowAsync<WorkflowConcurrencyException>().Where(error =>
                error.Code == "WF-LEGACY-CONCURRENCY" && error.Message.StartsWith("DAG_PROTOCOL_INVALID:", StringComparison.Ordinal));
            await AssertUnchangedAsync();
        }
        finally { await bridge.EndTurnAsync(wrongPurpose, CancellationToken.None); }

        var restoredTurn = await BeginAsync(bridge);
        StreamVersion? acceptedVersion = null;
        try
        {
            // Matching evidence makes provider fence rejection independently observable.
            (await bridge.ReconcilePoisonAsync(run.RunId, operation, rejectedTurn.Fence, restoredTurn.Version, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.StaleFence);
            await AssertUnchangedAsync();
            var restored = await bridge.ReconcilePoisonAsync(run.RunId, operation, restoredTurn.Fence, restoredTurn.Version, token);
            restored.Outcome.Should().Be(DurableDagMutationOutcomeV1.Committed);
            acceptedVersion = restored.Version;
            restored.Snapshot!.State.Should().Be(DagRunStateV1.Running);
            restored.Snapshot.Nodes.Should().BeEquivalentTo(joined.Nodes);
            restored.Version.Should().Be(faulted.StreamVersion.Next());
            var records = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), faulted.StreamVersion, token);
            var reconciled = records.Should().ContainSingle().Which;
            reconciled.Kind.Should().Be(DagRunRecordKindV1.PoisonReconciled);
            reconciled.OperationId.Should().Be(operation);
            reconciled.ChangedNodes.Should().BeEmpty();
            var acceptedParent = (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value;
            // Replay wins before version/turn checks, returning the winning append version.
            var replay = await bridge.ReconcilePoisonAsync(run.RunId, operation, rejectedTurn.Fence, joined.StreamVersion, token);
            replay.Outcome.Should().Be(DurableDagMutationOutcomeV1.Existing);
            replay.Version.Should().Be(restored.Version);
            (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value
                .Should().BeEquivalentTo(acceptedParent);
            (await bridge.ReconcilePoisonAsync(run.RunId, joinOperation, restoredTurn.Fence, restored.Version!.Value, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.IntegrityConflict);
            (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value.Payload
                .Should().Equal(acceptedParent.Payload);
            (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), faulted.StreamVersion, token))
                .Should().BeEquivalentTo(records, options => options.WithStrictOrdering());
            (await outbox.GetDispatchSnapshotAsync(original.OutboxRecordId, token)).Value.Should().Be(poison);
            (await outbox.ClaimAsync(childPoll, token)).Should().BeEmpty();
            (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), StreamVersion.Empty, token))
                .Count(record => record.Kind == DagRunRecordKindV1.ChildJoined).Should().Be(1);
            (await events.LoadCheckpointAsync(child, token)).Value.Should().BeEquivalentTo(frozenChild);
        }
        finally { await bridge.EndTurnAsync(restoredTurn, CancellationToken.None); }

        var laterTurn = await BeginAsync(bridge);
        try
        {
            (await bridge.RecordIntegrityFaultAsync(run.RunId, "later-control", laterTurn.Fence, laterTurn.Version, token))
                .Outcome.Should().Be(DurableDagMutationOutcomeV1.Committed);
        }
        finally { await bridge.EndTurnAsync(laterTurn, CancellationToken.None); }
        var laterParent = (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value;
        laterParent.StreamVersion.Should().Be(acceptedVersion!.Value.Next());
        var laterReplay = await bridge.ReconcilePoisonAsync(run.RunId, operation, rejectedTurn.Fence, joined.StreamVersion, token);
        laterReplay.Outcome.Should().Be(DurableDagMutationOutcomeV1.Existing);
        laterReplay.Version.Should().Be(acceptedVersion);
        (await events.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId), token)).Value.Payload
            .Should().Equal(laterParent.Payload);
        (await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId), acceptedVersion.Value, token))
            .Select(record => record.Kind).Should().Equal(DagRunRecordKindV1.IntegrityFaulted);
        (await outbox.GetDispatchSnapshotAsync(original.OutboxRecordId, token)).Value.Should().Be(poison);
        (await outbox.ClaimAsync(childPoll, token)).Should().BeEmpty();
    }

    private static ServiceProvider ReconciliationServices(DurableWorkflowDefinition<int, int> workflow,
        Action<IServiceCollection>? configure, bool install = true)
    {
        var collection = new ServiceCollection();
        if (configure is null || !install) collection.AddOrcaCoreInMemoryDurableProvider();
        configure?.Invoke(collection);
        var engine = collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("dag-reconcile"), Pools = [] }
        });
        if (install) engine.AddWorkflow(workflow);
        return collection.BuildServiceProvider();
    }
}
