using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DurableStepOutcomeTests
{
    private static readonly DateTimeOffset AdmissionTime = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(1);
    private const int InitialState = 10;
    private const int FirstSuccess = 11;
    private const int RetrySuccess = 22;

    private sealed record SeedState(int WorkerPid, string StartKey, Guid InstanceId, string OperationId,
        long Version, string CheckpointHash, string[] Journal, string[] WinnerEvents, string[] RejectedEvents);

    private static async Task RunOutcomeScenarioAsync(string phase, string provider, string connection, string directory,
        bool loseAcknowledgement, int maxAttempts, CancellationToken token)
    {
        var definition = Workflow.Durable<int>(DefinitionId.Parse("60861a92-46c2-4107-b881-fac79afbbcac"), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<OutcomeStep>().WithRetry(maxAttempts).WithStepTimeout(StepTimeout)
            .End(state => state.Value).Build();

        if (phase == "seed")
        {
            // Provider observations straddle the same persisted absolute deadline. No wall-clock sleep
            // determines which outcome is selected locally or which SQL transaction commits first.
            var firstStep = new OutcomeStep(hold: true);
            var retryStep = new OutcomeStep(hold: true);
            var success = new OutcomeAppendGate(batch => batch.Events.Any(e => e is WorkflowStepCompletedEvent));
            var timeout = new OutcomeAppendGate(batch => batch.Events.Any(e => e is WorkflowStepFailedEvent)
                || batch.Checkpoint?.LastStepPath?.EndsWith(":retry:2", StringComparison.Ordinal) == true);
            var owner = $"outcome-owner-{Guid.NewGuid():N}";
            var firstConnection = provider == "PostgreSql"
                ? new NpgsqlConnectionStringBuilder(connection) { ApplicationName = owner }.ConnectionString
                : connection;
            await using var first = await CreateOutcomeHostAsync(provider, firstConnection, definition, firstStep, AdmissionTime, success, token);
            await using var expired = await CreateOutcomeHostAsync(provider, connection, definition, retryStep, AdmissionTime + StepTimeout, timeout, token);
            var key = StartIdempotencyKey.Create($"outcome-{Guid.NewGuid():N}");
            var successDrive = first.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
                .StartOrGetAsync(InitialState, key, token).AsTask();
            var dispatch = await BeforeDriverExitAsync(firstStep.Entered.Task, successDrive, token);
            dispatch.AttemptNumber.Should().Be(1);
            var stream = new WorkflowStreamId(dispatch.WorkflowInstanceId);
            var sql = first.GetRequiredService<OutcomeStore>().Inner;
            var admitted = (await sql.LoadCheckpointAsync(stream.InstanceId, token)).Value;
            var firstFiber = Envelope(admitted).Fibers.Should().ContainSingle().Which;
            firstFiber.AttemptInFlight.Should().BeTrue();
            firstFiber.RetryAttempt.Should().Be(1);
            firstFiber.LogicalOperationKey.Should().Be(dispatch.OperationId.ToString());
            firstFiber.TimeoutDeadline.Should().Be(AdmissionTime + StepTimeout);

            firstStep.Release.SetResult();
            var successBatch = await BeforeDriverExitAsync(success.Prepared.Task, successDrive, token);
            successBatch.StreamId.Should().Be(stream);
            successBatch.ExpectedVersion.Should().Be(admitted.StreamVersion);
            successBatch.Events.Should().ContainSingle().Which.Should().BeOfType<WorkflowStepCompletedEvent>();
            State(successBatch.Checkpoint!).Should().Be(FirstSuccess);

            // The provider now serializes takeover before version comparison. A healthy
            // owner can commit before expiry or lose to the successor, never both.
            ProviderCommitBatch winnerBatch;
            string[] rejectedIds;
            Result<AppendEventsResult> committed;
            if (loseAcknowledgement)
            {
                success.Submit.SetResult();
                committed = await success.Stored.Task.WaitAsync(token);
                committed.IsSuccess.Should().BeTrue();
                winnerBatch = successBatch;
                // Simulate a duplicate copy of the original packet after expiration.
                // The stored result is authoritative even though its reply never arrived.
                var duplicate = await expired.GetRequiredService<OutcomeStore>().Inner.AppendAsync(successBatch, token);
                AssertFenced(duplicate);
                timeout.Prepared.Task.IsCompleted.Should().BeFalse();
                rejectedIds = []; // The duplicate carries the winner's own IDs.
            }
            else
            {
                var timeoutDrive = expired.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
                    .StartOrGetAsync(InitialState, key, token).AsTask();
                var timeoutBatch = await BeforeDriverExitAsync(timeout.Prepared.Task, timeoutDrive, token);
                timeoutBatch.StreamId.Should().Be(stream);
                timeoutBatch.ExpectedVersion.Should().Be(admitted.StreamVersion);
                State(timeoutBatch.Checkpoint!).Should().Be(InitialState);
                if (maxAttempts == 1)
                {
                    timeoutBatch.Events.OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
                    timeoutBatch.Events.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(WorkflowInstanceStatus.Failed);
                }
                else
                {
                    timeoutBatch.Events.Should().ContainSingle().Which.Should().BeOfType<WorkflowExecutionPositionChangedEvent>();
                    var pending = Envelope(timeoutBatch.Checkpoint!).Fibers.Should().ContainSingle().Which;
                    pending.RetryAttempt.Should().Be(2);
                    pending.LogicalOperationKey.Should().Be(firstFiber.LogicalOperationKey);
                    pending.AttemptInFlight.Should().BeFalse();
                    pending.TimeoutDeadline.Should().BeNull();
                }
                // Reject the old result even at the SAME stream version.
                success.Submit.SetResult();
                AssertFenced(await success.Stored.Task.WaitAsync(token));
                (await sql.LoadCheckpointAsync(stream.InstanceId, token)).Value.StreamVersion.Should().Be(admitted.StreamVersion);
                timeout.Submit.SetResult();
                committed = await timeout.Stored.Task.WaitAsync(token);
                committed.IsSuccess.Should().BeTrue();
                timeout.Acknowledge.SetResult();
                winnerBatch = timeoutBatch;
                rejectedIds = EventIds(successBatch.Events);
                if (maxAttempts == 2)
                {
                    var retry = await BeforeDriverExitAsync(retryStep.Entered.Task, timeoutDrive, token);
                    retry.AttemptNumber.Should().Be(2);
                    retry.OperationId.Should().Be(dispatch.OperationId);
                }
                else
                {
                    (await timeoutDrive).GetHandleOrThrow().InstanceId.Should().Be(stream.InstanceId);
                }
            }
            // Hold the old response through process death. A scheduled retry now has
            // its own separate dispatch checkpoint and only then a fresh deadline.
            var checkpoint = (await sql.LoadCheckpointAsync(stream.InstanceId, token)).Value;
            var dispatchedRetry = !loseAcknowledgement && maxAttempts == 2;
            checkpoint.StreamVersion.Value.Should().Be(committed.Value.NewVersion.Value + (dispatchedRetry ? 1 : 0));
            if (dispatchedRetry)
            {
                var retry = Envelope(checkpoint).Fibers.Should().ContainSingle().Which;
                retry.AttemptInFlight.Should().BeTrue();
                retry.RetryAttempt.Should().Be(2);
                retry.LogicalOperationKey.Should().Be(firstFiber.LogicalOperationKey);
                retry.TimeoutDeadline.Should().Be(AdmissionTime + StepTimeout + StepTimeout);
                State(checkpoint).Should().Be(InitialState);
            }
            else checkpoint.Payload.Should().Equal(winnerBatch.Checkpoint!.Payload);
            var history = await sql.LoadTailAsync(stream, StreamVersion.Empty, token);
            var ids = EventIds(history);
            var tailIds = ids.Skip(checked((int)admitted.StreamVersion.Value)).ToArray();
            tailIds.Take(winnerBatch.Events.Count).Should().Equal(EventIds(winnerBatch.Events));
            tailIds.Length.Should().Be(winnerBatch.Events.Count + (dispatchedRetry ? 1 : 0));
            if (dispatchedRetry) history.Last().Should().BeOfType<WorkflowExecutionPositionChangedEvent>();
            ids.Intersect(rejectedIds).Should().BeEmpty();
            firstStep.Invocations.Select(call => call.AttemptNumber).Should().Equal(1);
            retryStep.Invocations.Select(call => call.AttemptNumber).Should()
                .Equal(!loseAcknowledgement && maxAttempts == 2 ? new[] { 2 } : Array.Empty<int>());
            var seed = new SeedState(Environment.ProcessId, key.Value, stream.InstanceId.Value, dispatch.OperationId.ToString(),
                checkpoint.StreamVersion.Value, Convert.ToHexString(SHA256.HashData(checkpoint.Payload)), ids,
                tailIds, rejectedIds);
            await WriteOutcomeMarkerAsync(directory, "seed.json", seed, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return;
        }

        if (phase != "recover") throw new ArgumentOutOfRangeException(nameof(phase));
        var original = JsonSerializer.Deserialize<SeedState>(await File.ReadAllTextAsync(Path.Combine(directory, "seed.json"), token))!;
        original.WorkerPid.Should().NotBe(Environment.ProcessId);
        var replacementStep = new OutcomeStep(hold: false);
        await using var recovered = await CreateOutcomeHostAsync(provider, connection, definition, replacementStep,
            AdmissionTime + StepTimeout + TimeSpan.FromSeconds(31), null, token);
        var store = recovered.GetRequiredService<IWorkflowEventStore>();
        var instanceId = InstanceId.Parse(original.InstanceId.ToString());
        var startStream = new WorkflowStreamId(instanceId);
        var before = (await store.LoadCheckpointAsync(instanceId, token)).Value;
        before.StreamVersion.Value.Should().Be(original.Version);
        Convert.ToHexString(SHA256.HashData(before.Payload)).Should().Be(original.CheckpointHash);
        EventIds(await store.LoadTailAsync(startStream, StreamVersion.Empty, token)).Should().Equal(original.Journal);

        var replay = await recovered.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
            .StartOrGetAsync(InitialState, StartIdempotencyKey.Create(original.StartKey), token);
        replay.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>().Which.WasExisting.Should().BeTrue();
        var handle = replay.GetHandleOrThrow();
        handle.InstanceId.Should().Be(instanceId);
        var failed = !loseAcknowledgement && maxAttempts == 1;
        var expectedStatus = failed ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed;
        (await handle.GetSnapshotAsync(token)).Status.Should().Be(expectedStatus);
        var expectedState = loseAcknowledgement ? FirstSuccess : failed ? InitialState : RetrySuccess;
        (await handle.GetStateAsync<int>(token)).Should().Be(expectedState);
        if (!failed) (await handle.WaitForOutputAsync(token)).Should().Be(expectedState);

        var events = await store.LoadTailAsync(startStream, StreamVersion.Empty, token);
        EventIds(events.Take(original.Journal.Length)).Should().Equal(original.Journal);
        EventIds(events).Intersect(original.RejectedEvents).Should().BeEmpty();
        EventIds(events).Intersect(original.WinnerEvents).Should().Equal(original.WinnerEvents);
        var tail = events.Skip(original.Journal.Length).Select(e => e.GetType()).ToArray();
        tail.Should().Equal(failed ? Array.Empty<Type>() : loseAcknowledgement
            ? [typeof(WorkflowCompletedEvent), typeof(WorkflowTerminalEvent)]
            : [typeof(WorkflowStepCompletedEvent), typeof(WorkflowCompletedEvent), typeof(WorkflowTerminalEvent)]);
        events.OfType<WorkflowStepCompletedEvent>().Should().HaveCount(failed ? 0 : 1);
        events.OfType<WorkflowStepFailedEvent>().Should().HaveCount(failed ? 1 : 0);
        events.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(expectedStatus);
        if (failed) events.OfType<WorkflowStepFailedEvent>().Single().ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
        var attempts = replacementStep.Invocations.ToArray();
        attempts.Select(call => call.AttemptNumber).Should().Equal(!loseAcknowledgement && maxAttempts == 2 ? new[] { 2 } : Array.Empty<int>());
        attempts.Should().OnlyContain(call => call.OperationId.ToString() == original.OperationId && call.WorkflowInstanceId.Equals(instanceId));
        await WriteOutcomeMarkerAsync(directory, "recovered.json", new { WorkerPid = Environment.ProcessId, original.InstanceId,
            Status = expectedStatus.ToString(), State = expectedState, RecoveryAttempts = attempts.Select(call => call.AttemptNumber) }, token);
    }

    private static DurableExecutionEnvelopeV2 Envelope(CheckpointWrite checkpoint) => DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
    private static int State(CheckpointWrite checkpoint) => JsonSerializer.Deserialize<int>(Envelope(checkpoint).StatePayload);
    private static string[] EventIds(IEnumerable<WorkflowEvent> events) => events.Select(e => e.EventId.Value).ToArray();

    private static async Task<T> BeforeDriverExitAsync<T>(Task<T> barrier, Task drive, CancellationToken token)
    {
        if (await Task.WhenAny(barrier, drive).WaitAsync(token) == drive && !barrier.IsCompleted)
        {
            await drive;
            throw new InvalidOperationException("The driver exited before reaching the scheduled test boundary.");
        }
        return await barrier.WaitAsync(token);
    }

    private static void AssertFenced(Result<AppendEventsResult> result)
    {
        result.IsFailure.Should().BeTrue();
        result.Error.Should().BeOfType<WorkflowConcurrencyException>();
        result.Error.Message.Should().Be("Workflow execution authority was superseded.");
    }

    private static async Task WriteOutcomeMarkerAsync<T>(string directory, string name, T value, CancellationToken token)
    {
        var path = Path.Combine(directory, name);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(value), token);
        File.Move(path + ".tmp", path);
    }

    private static async Task<ServiceProvider> CreateOutcomeHostAsync(string provider, string connection,
        DurableWorkflowDefinition<int, int> definition, OutcomeStep step, DateTimeOffset now, OutcomeAppendGate? append, CancellationToken token)
    {
        var services = new ServiceCollection();
        Type options;
        switch (provider)
        {
            case "PostgreSql":
                services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
                options = typeof(PostgreSqlDurableProviderOptions);
                break;
            case "SqlServer":
                services.AddOrcaCoreSqlServerDurableProvider(new(connection, "step_outcome"));
                options = typeof(SqlServerDurableProviderOptions);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(provider));
        }
        if (append is not null)
        {
            var descriptor = services.Single(item => item.ServiceType == typeof(IWorkflowEventStore));
            services.AddSingleton(sp => new OutcomeStore((IWorkflowEventStore)descriptor.ImplementationFactory!(sp),
                sp.GetRequiredService<IWorkflowStartIdempotencyStore>(), append));
            services.AddSingleton<IWorkflowEventStore>(sp => sp.GetRequiredService<OutcomeStore>());
        }
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        services.AddSingleton(step);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("step-outcome"), Pools = [] }
        }).AddWorkflow(definition);
        var host = services.BuildServiceProvider();
        var events = host.GetRequiredService<IWorkflowEventStore>();
        ProviderCertification.OutcomeProviderClock.Set(events is OutcomeStore wrapper ? wrapper.Inner : events, now);
        // Background pumps remain stopped so only the named competing drivers run.
        await host.GetServices<IHostedService>().Single(service => service.GetType().Assembly == options.Assembly).StartAsync(token);
        return host;
    }

    private sealed class OutcomeStep(bool hold) : IStep<int>
    {
        internal ConcurrentQueue<StepExecutionContext> Invocations { get; } = new();
        internal TaskCompletionSource<StepExecutionContext> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Invocations.Enqueue(context.Execution);
            Entered.TrySetResult(context.Execution);
            if (hold) await Release.Task; // The business body deliberately ignores its cancellation token.
            context.ReplaceState(context.Execution.AttemptNumber == 1 ? FirstSuccess : RetrySuccess);
            return new StepResult.Completed();
        }
    }

    private sealed class OutcomeAppendGate(Func<ProviderCommitBatch, bool> match)
    {
        internal TaskCompletionSource<ProviderCommitBatch> Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Submit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Result<AppendEventsResult>> Stored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Acknowledge { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<Result<AppendEventsResult>> AppendAsync(IWorkflowEventStore sql, ProviderCommitBatch batch, CancellationToken token)
        {
            if (!match(batch) || !Prepared.TrySetResult(batch)) return await sql.AppendAsync(batch, token);
            await Submit.Task.WaitAsync(token);
            try
            {
                var result = await sql.AppendAsync(batch, token);
                Stored.SetResult(result);
                await Acknowledge.Task.WaitAsync(token);
                return result;
            }
            catch (Exception exception)
            {
                Stored.TrySetException(exception);
                throw;
            }
        }
    }

    private sealed class OutcomeStore(IWorkflowEventStore inner, IWorkflowStartIdempotencyStore starts, OutcomeAppendGate append)
        : IWorkflowEventStore, IWorkflowStartIdempotencyStore
    {
        internal IWorkflowEventStore Inner => inner;
        public Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token) => append.AppendAsync(inner, batch, token);
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) => starts.GetStartedAsync(key, token);
        public Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId id, CancellationToken token) => inner.LoadCheckpointAsync(id, token);
        public Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId id, StreamVersion version, CancellationToken token) => inner.LoadTailAsync(id, version, token);
        public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token) => inner.LoadDagRunCheckpointAsync(id, token);
        public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(DagRunStartKeyV1 key, CancellationToken token) => inner.GetDagRunByStartKeyAsync(key, token);
        public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(WorkflowStreamId id, StreamVersion version, CancellationToken token) => inner.LoadDagRunTailAsync(id, version, token);
        public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.AcquireDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.RenewDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(DagRunFenceV1 fence, CancellationToken token) => inner.ReleaseDagRunLeaseAsync(fence, token);
        public Task CancelDagRunLeaseRequestAsync(Guid run, Guid owner, Guid request, CancellationToken token) => inner.CancelDagRunLeaseRequestAsync(run, owner, request, token);
        public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(DagRunDiscoveryRequestV1 request, CancellationToken token) => inner.ListRecoverableDagRunsAsync(request, token);
        public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(DagRunSubscriptionV1 subscription, CancellationToken token) => inner.SubscribeDagRunAsync(subscription, token);
        public Task UnsubscribeDagRunAsync(Guid subscription, Guid host, CancellationToken token) => inner.UnsubscribeDagRunAsync(subscription, host, token);
        public Task<int> PruneExpiredDagRunObserversAsync(int maxCount, CancellationToken token) => inner.PruneExpiredDagRunObserversAsync(maxCount, token);
    }
}
