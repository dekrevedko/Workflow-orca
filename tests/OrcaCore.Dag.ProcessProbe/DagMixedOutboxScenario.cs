using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagMixedOutboxScenario
{
    private const string ChildStart = "dag-child-start-v1";
    private const string Ready = "dag-run-ready-v1";
    private const string Lifecycle = "workflow-lifecycle-v1";
    private const string PrivateMarker = "private-child-state-613-614";
    private static readonly WorkflowEventContract<int> Published = WorkflowEventContract<int>.Create(
        EventName.Create("mixed-outbox-published"), EventContractVersion.Initial);
    private static readonly CorrelationId Correlation = CorrelationId.Create("mixed-outbox");

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var restart = phase != "mixed-seed"
            ? JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token))!
            : null;
        var publisher = Workflow.Durable<int>(DefinitionId.Parse("56ec414e-cd13-4f69-ae3e-5c04a8b43a2c"), DefinitionVersion.Initial)
            .Init<int>(value => value).Publish(Published, _ => Correlation, state => state.Value)
            .End(state => state.Value).Build();
        var producer = Workflow.Durable<ChildState>(DefinitionId.Parse("9741a451-1f2e-4660-87bc-eae2532e3412"), DefinitionVersion.Initial)
            .Init<int>(value => new(value, PrivateMarker)).End(state => state.Value.Value).Build();
        var consumer = Workflow.Durable<int>(DefinitionId.Parse("482e78be-ab9e-47d0-bce1-d0759d545816"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value + 1).Build();

        var dag = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("2cc230c9-99b2-4fa2-b631-cb5c8411e147"), DefinitionVersion.Initial);
        var first = dag.Node(DagNodeId.Create("produce"), producer.Reference).MapInput(context => context.RunInput);
        var second = dag.Node(DagNodeId.Create("consume"), consumer.Reference)
            .DependsOn(first).MapInput(context => context.RunInput + context.OutputOf(first));
        var plan = dag.Build();

        var dispatch = new DispatchRecorder();
        using var host = Host.CreateDefaultBuilder().ConfigureLogging(log => log.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            DecorateOutbox(services, restart);
            services.AddOrcaCoreEventWriter(Published);
            services.AddSingleton<IWorkflowEventDispatcher>(dispatch);
            services.AddSingleton<IMessageDispatcher>(dispatch);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("mixed-dag-outbox"), Pools = [] }
            }).AddWorkflow(publisher).AddWorkflow(producer).AddWorkflow(consumer);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
        }).Build();
        var facade = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var workflows = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var outbox = host.Services.GetRequiredService<ObservedOutbox>();
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();

        if (restart is null)
        {
            await host.StartAsync(token);
            var published = (await workflows.GetRequiredHandle(publisher.Reference)
                .StartOrGetAsync(17, StartIdempotencyKey.Create("publisher"), token)).GetHandleOrThrow();
            (await published.WaitForOutputAsync(token)).Should().Be(17);

            var run = (await facade.StartOrGetAsync(20, StartIdempotencyKey.Create("mixed-dag"), token)).GetHandleOrThrow();
            var missed = await outbox.UnacknowledgedStart.Task.WaitAsync(token);
            missed.DagRunOwner.Should().Be(run.RunId.Value);
            missed.DispatchAttempt.Should().Be(1);
            var snapshot = await run.GetSnapshotAsync(token);
            var child = snapshot.Nodes[0].ChildInstanceId
                ?? throw new InvalidOperationException("The public snapshot did not identify the admitted child.");
            (await store.LoadTailAsync(new(child), StreamVersion.Empty, token)).OfType<WorkflowStartedEvent>()
                .Should().ContainSingle("the shipped child pump committed the start before acknowledgement");

            // The child start is still claimed in this outbox while the publisher's event,
            // the child's ordinary continuation and lifecycle records are all eligible.
            var worker = await outbox.WorkerRequest.Task.WaitAsync(token);
            var eligible = await outbox.Inner.ClaimAsync(worker with
            {
                MaxCount = 100, ClaimedAt = DateTimeOffset.UtcNow, LeaseDuration = TimeSpan.FromMinutes(1),
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, OutboxKinds.WorkflowEvent, Lifecycle)
            }, token);
            var continuation = eligible.Should().ContainSingle(row => row.Kind == OutboxKinds.Continue &&
                DurableContinuationSignal.Deserialize(row.Payload).InstanceId.Equals(child)).Subject;
            var applicationEvent = eligible.Should().ContainSingle(row => row.Kind == OutboxKinds.WorkflowEvent).Subject;
            var lifecycle = eligible.First(row => row.Kind == Lifecycle);
            (await outbox.Inner.GetStateAsync(missed.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Claimed);
            foreach (var row in eligible)
                (await outbox.Inner.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token)).Should().BeTrue();
            dispatch.Application.Should().BeEmpty();
            dispatch.Internal.Should().BeEmpty();

            var seed = new Seed(Environment.ProcessId, run.RunId.Value, child.Value, published.InstanceId.Value,
                missed.OutboxRecordId, continuation.OutboxRecordId, applicationEvent.OutboxRecordId, lifecycle.OutboxRecordId);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(seed), token);
            await host.StopAsync(token);
            return;
        }

        Environment.ProcessId.Should().NotBe(restart.ProcessId);
        var reopened = await facade.GetRunAsync(DagRunId.Parse(restart.RunId.ToString("D")), token);
        var originalChild = InstanceId.Parse(restart.ChildId.ToString("D"));
        (await reopened.GetSnapshotAsync(token)).Nodes[0].ChildInstanceId.Should().Be(originalChild);

        DagRunSnapshot settled;
        if (phase == "mixed-resume")
        {
            await host.StartAsync(token);
            settled = await reopened.WaitForTerminalAsync(token);
            await AssertDispatchAsync(outbox, restart, dispatch, token);
        }
        else
        {
            restart.DispatchProcessId.Should().NotBeNull();
            Environment.ProcessId.Should().NotBe(restart.DispatchProcessId!.Value);
            settled = await reopened.GetSnapshotAsync(token);
        }

        settled.Status.Should().Be(DagRunStatus.Succeeded);
        settled.Nodes[0].ChildInstanceId.Should().Be(originalChild);
        (await reopened.GetOutputAsync(first, token)).Should().Be(new DagNodeOutputResult<int>.Available(20));
        (await reopened.GetOutputAsync(second, token)).Should().Be(new DagNodeOutputResult<int>.Available(41));

        var anchor = InstanceId.Parse(restart.RunId.ToString("D"));
        var started = (await store.LoadTailAsync(new(originalChild), StreamVersion.Empty, token)).OfType<WorkflowStartedEvent>()
            .Should().ContainSingle("reclaiming the lost acknowledgement must not start a second child").Subject;
        started.InstanceId.Should().Be(originalChild);
        started.ParentInstanceId.Should().Be(anchor);
        started.RootInstanceId.Should().Be(anchor);
        var projection = (await host.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(originalChild, token)).Value;
        projection.InstanceId.Should().Be(originalChild);
        projection.ParentInstanceId.Should().Be(anchor);
        projection.RootInstanceId.Should().Be(anchor);
        var checkpoint = (await store.LoadCheckpointAsync(originalChild, token)).Value;
        checkpoint.ParentInstanceId.Should().Be(anchor);
        checkpoint.RootInstanceId.Should().Be(anchor);

        // The definition owner can read the committed business state. The DAG exposes
        // only node metadata and the declared scalar output consumed by the dependent.
        var childHandle = await workflows.GetRequiredHandle(producer.Reference).GetInstanceAsync(originalChild, token);
        (await childHandle.GetStateAsync<ChildState>(token)).Should().Be(new ChildState(20, PrivateMarker));
        JsonSerializer.Serialize(settled).Should().NotContain(PrivateMarker).And.NotContain(nameof(ChildState.PrivateValue));
        typeof(DagNodeInputContext<int>).GetProperties().Select(property => property.Name)
            .Should().Equal(nameof(DagNodeInputContext<int>.RunInput));

        var history = await store.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(restart.RunId), StreamVersion.Empty, token);
        history.SelectMany(row => row.ChangedNodes)
            .Where(row => row.InputWrite is not null).Select(row => JsonSerializer.Deserialize<int>(row.InputWrite!.Bytes))
            .Should().Equal(20, 40);
        history.SelectMany(row => row.ChangedNodes)
            .Where(row => row.OutputWrite is not null).Select(row => JsonSerializer.Deserialize<int>(row.OutputWrite!.Bytes))
            .Should().Equal(20, 41);
        if (phase == "mixed-resume")
        {
            await host.StopAsync(token);
            await File.WriteAllTextAsync(statePath,
                JsonSerializer.Serialize(restart with { DispatchProcessId = Environment.ProcessId }), token);
        }
    }

    private static void DecorateOutbox(IServiceCollection services, Seed? restart)
    {
        var descriptor = services.Single(service => service.ServiceType == typeof(IWorkflowOutboxStore));
        services.AddSingleton(provider => new ObservedOutbox(
            (IWorkflowOutboxStore)descriptor.ImplementationFactory!(provider), restart));
        services.AddSingleton<IWorkflowOutboxStore>(provider => provider.GetRequiredService<ObservedOutbox>());
    }

    private static async Task AssertDispatchAsync(ObservedOutbox outbox, Seed restart, DispatchRecorder dispatch, CancellationToken token)
    {
        var claims = await outbox.WaitForDispatchAsync(token);
        AssertClaim(claims[restart.Start], ChildStart, 2);
        AssertClaim(claims[restart.Continuation], OutboxKinds.Continue, 2);
        AssertClaim(claims[restart.Publication], OutboxKinds.WorkflowEvent, 2);
        AssertClaim(claims[restart.Lifecycle], Lifecycle, 2);
        foreach (var id in restart.Records())
            (await outbox.Inner.GetStateAsync(id, token)).Value.Should().Be(OutboxRecordState.Dispatched);
        var sent = dispatch.Application.Should().ContainSingle().Subject;
        sent.OriginInstanceId.Value.Should().Be(restart.PublisherId);
        sent.CorrelationId.Should().Be(Correlation);
        sent.GetPayload(Published).Should().Be(17);
        dispatch.Internal.Should().ContainSingle(record => record.OutboxRecordId == restart.Lifecycle);
        dispatch.Internal.Should().OnlyContain(record => record.Kind == Lifecycle);
    }

    private static void AssertClaim(Claim claim, string kind, int attempt)
    {
        claim.Write.Kind.Should().Be(kind);
        claim.Write.DispatchAttempt.Should().Be(attempt);
        var selector = claim.Selector ?? throw new InvalidOperationException($"The {kind} claim had no lane selector.");
        selector.Matches(kind).Should().BeTrue();
        foreach (var foreign in new[] { ChildStart, Ready, OutboxKinds.Continue, OutboxKinds.WorkflowEvent, Lifecycle }.Where(other => other != kind))
            selector.Matches(foreign).Should().BeFalse();
    }

    public sealed record ChildState(int Value, string PrivateValue);
    private sealed record Seed(int ProcessId, Guid RunId, Guid ChildId, Guid PublisherId,
        OutboxRecordId Start, OutboxRecordId Continuation, OutboxRecordId Publication, OutboxRecordId Lifecycle,
        int? DispatchProcessId = null)
    {
        internal OutboxRecordId[] Records() => [Start, Continuation, Publication, Lifecycle];
    }
    private sealed record Claim(OutboxWrite Write, OutboxKindSelector? Selector);

    private sealed class DispatchRecorder : IWorkflowEventDispatcher, IMessageDispatcher
    {
        internal ConcurrentQueue<WorkflowOutboundEvent> Application { get; } = new();
        internal ConcurrentQueue<OutboxWrite> Internal { get; } = new();

        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent outboundEvent, CancellationToken cancellationToken)
        {
            Application.Enqueue(outboundEvent);
            return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
        }

        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken cancellationToken)
        {
            Internal.Enqueue(record);
            return Task.FromResult(DispatchResult.Success);
        }
    }

    private sealed class ObservedOutbox(IWorkflowOutboxStore inner, Seed? restart) : IWorkflowOutboxStore
    {
        private readonly Dictionary<OutboxRecordId, TaskCompletionSource<Claim>> completed =
            restart?.Records().ToDictionary(id => id, _ => new TaskCompletionSource<Claim>(TaskCreationOptions.RunContinuationsAsynchronously)) ?? [];
        private readonly ConcurrentDictionary<OutboxRecordId, Claim> claims = new();
        internal TaskCompletionSource<OutboxClaimRequest> WorkerRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private OutboxWrite? seedStart;
        internal IWorkflowOutboxStore Inner => inner;
        internal TaskCompletionSource<OutboxWrite> UnacknowledgedStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<Dictionary<OutboxRecordId, Claim>> WaitForDispatchAsync(CancellationToken token)
        {
            var dispatched = await Task.WhenAll(completed.Values.Select(signal => signal.Task)).WaitAsync(token);
            return dispatched.ToDictionary(claim => claim.Write.OutboxRecordId);
        }

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim a specific lane.");

        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            var childLane = request.KindSelector?.Include?.Contains(ChildStart) == true;
            if (restart is null)
            {
                if (request.KindSelector?.Include?.Contains(OutboxKinds.Continue) == true)
                    WorkerRequest.TrySetResult(request);
                // Seed only DAG work. The cold process will run the other shipped pumps.
                if (childLane && seedStart is not null) return [];
                if (!childLane && request.KindSelector?.Include?.Contains(Ready) != true) return [];
                if (childLane) request = request with { LeaseDuration = TimeSpan.FromSeconds(2) };
            }

            var writes = await inner.ClaimAsync(request, token);
            if (restart is null && childLane)
                seedStart = writes.SingleOrDefault(row => row.Kind == ChildStart);
            foreach (var write in writes)
            {
                if (completed.ContainsKey(write.OutboxRecordId))
                    claims[write.OutboxRecordId] = new Claim(write, request.KindSelector);
            }
            return writes;
        }

        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            if (seedStart is { } start && id == start.OutboxRecordId && state == OutboxRecordState.Dispatched)
            {
                UnacknowledgedStart.TrySetResult(start);
                return false;
            }
            var applied = await inner.MarkAsync(id, attempt, state, token);
            if (applied && state == OutboxRecordState.Dispatched && completed.TryGetValue(id, out var signal))
                signal.TrySetResult(claims[id]);
            return applied;
        }

        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) =>
            inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
