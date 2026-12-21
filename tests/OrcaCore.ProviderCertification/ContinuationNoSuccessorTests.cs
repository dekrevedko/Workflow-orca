using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ContinuationNoSuccessorTests
{
    [Fact]
    [Trait("AC", "AC-690")]
    public async Task DriveFailureWithoutSuccessorCheckpoint_KeepsClaimedContinuationRetryable()
    {
        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        await using var storeRoot = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storeRoot.GetRequiredService<IWorkflowEventStore>();
        var outbox = storeRoot.GetRequiredService<IWorkflowOutboxStore>();
        EventStoreCertificationTests.SetClaimClock(outbox, () => now);
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => value)
            .Parallel<string>(branches => branches
                .Branch<string>(AuthoredBranchId.Create("runnable"), _ => "a", branch => branch
                    .Wait(WorkflowEventContract.Create(EventName.Create("A"), EventContractVersion.Initial), _ => CorrelationId.Create("a"))
                    .Return(state => state.Value))
                .Branch<string>(AuthoredBranchId.Create("blocked"), _ => "b", branch => branch
                    .Wait(WorkflowEventContract.Create(EventName.Create("B"), EventContractVersion.Initial), _ => CorrelationId.Create("b"))
                    .Return(state => state.Value)))
            .WhenAll((parent, _) => parent.Value).End().Build();

        var commits = new List<ProviderCommitBatch>();
        var fail = false;
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store);
        services.AddSingleton<IWorkflowEventStore>(new DurableHandoffPortProbe(new ProviderResponseFaultCertification.Fixture(store))
        {
            Inner = store,
            Append = async (batch, ct) =>
            {
                if (fail && batch.Checkpoint is not null)
                    throw new IOException("Failed resumed branch checkpoint.");
                var result = await store.AppendAsync(batch, ct);
                if (result.IsSuccess) commits.Add(batch);
                return result;
            }
        });
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("no-successor"), Pools = [] },
            OperatingPolicy = new() { ContinuationInitialFailureBackoff = TimeSpan.FromSeconds(3) }
        }).AddWorkflow(definition);
        await using var worker = services.BuildServiceProvider();
        var runtime = worker.GetRequiredService<DurableWorkflowRuntime>();
        var pump = worker.GetRequiredService<DurableContinuationPump>();
        var id = (await runtime.StartOrGetAsync<string, string>("no-successor", definition.DefinitionId,
            definition.DefinitionVersion, "parallel", token)).InstanceId;
        var request = new OutboxClaimRequest(8, now, TimeSpan.FromMinutes(1))
        {
            Capabilities = runtime.Capabilities,
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };
        // Consume all stale inline wakes before matching A. B keeps the projection Waiting.
        for (var i = 0; i < 10 && await pump.PumpOnceAsync(request, token) > 0; i++) { }
        Assert.Empty(await outbox.ClaimAsync(request, token));
        commits.Clear();
        var delivered = await worker.GetRequiredService<DurableCommandProcessor>().ProcessAsync(new DeliverEventCommand
        {
            CommandId = CommandId.New(),
            InstanceId = id,
            RequestedAt = now,
            Envelope = new DurableEventEnvelope
            {
                EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                EventName = "A",
                CorrelationId = CorrelationId.Create("a"),
                Route = new() { Kind = InboxRouteKinds.Direct, InstanceId = id },
                OccurredAt = now
            }
        }, token);
        Assert.Equal(DurableCommandOutcome.Committed, delivered.Outcome);
        var wake = Assert.Single(commits.SelectMany(batch => batch.OutboxRecords), row => row.Kind == OutboxKinds.Continue);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        commits.Clear();
        fail = true;
        Assert.Equal(0, await pump.PumpOnceAsync(request, token));
        var failed = Assert.Single(commits);
        var recorded = Assert.Single(failed.Events.OfType<WorkflowContinuationAttemptFailedEvent>());
        Assert.Contains("Failed resumed branch checkpoint.", recorded.ErrorSummary);
        Assert.Equal(now.AddSeconds(3), recorded.NextEligibleAt);
        Assert.Equal(checkpoint.StreamVersion, recorded.PositionStreamVersion);
        Assert.Null(failed.Checkpoint);
        Assert.DoesNotContain(failed.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
        Assert.Equal(OutboxRecordState.Retryable, (await outbox.GetStateAsync(wake.OutboxRecordId, token)).Value);

        fail = false;
        now = recorded.NextEligibleAt.AddMilliseconds(-1);
        // The retained signal predates the failure. A peer may claim it, but must
        // release it without executing the branch or advancing the failure count.
        Assert.Equal(0, await pump.PumpOnceAsync(request, token));
        Assert.Same(failed, Assert.Single(commits));
        Assert.Equal(OutboxRecordState.Retryable, (await outbox.GetStateAsync(wake.OutboxRecordId, token)).Value);
        now = recorded.NextEligibleAt;
        var retry = Assert.Single(await outbox.ClaimAsync(request, token));
        Assert.Equal(wake.OutboxRecordId, retry.OutboxRecordId);
        Assert.Equal(3, retry.DispatchAttempt);
        Assert.True(await outbox.ReleaseAsync(retry.OutboxRecordId, retry.DispatchAttempt, token));
        Assert.True(await pump.PumpOnceAsync(request, token) > 0);
        Assert.Equal(OutboxRecordState.Dispatched, (await outbox.GetStateAsync(wake.OutboxRecordId, token)).Value);
    }
}
