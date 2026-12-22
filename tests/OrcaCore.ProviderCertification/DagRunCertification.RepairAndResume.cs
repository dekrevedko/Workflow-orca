#if ORCACORE_DAG_MAINTENANCE
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Dag;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task RepairAndResumeAsync(Func<IServiceCollection> services, bool cancel,
        Func<string, Task> repair, CancellationToken token,
        Func<bool, CancellationToken, Task>? waitForSettledClaims = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        token = deadline.Token;
        var release = WorkflowEventContract.Create(EventName.Create("repair-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => v)
            .Wait(release, s => CorrelationId.Create($"repair-{s.Value}")).End(s => s.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var maps = 0;
        var node = graph.Node(DagNodeId.Create("root"), child.Reference).MapInput(value =>
        {
            Interlocked.Increment(ref maps);
            return value.RunInput;
        });
        var definition = graph.Build();
        var admission = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schedulerProbe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records[0].Kind == DagRunRecordKindV1.InputAdmitted) admission.TrySetResult(batch);
            },
            AfterLeaseRelease = fence =>
            {
                if (admission.Task.IsCompletedSuccessfully && fence == admission.Task.Result.DagRun!.Fence)
                    released.TrySetResult();
            }
        };

        // Stop the scheduler with a real committed child-start intent, before delivery has begun.
        DagRunId id;
        using (var scheduler = FacadeHost(services().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore()),
            schedulerProbe, child))
        {
            var handle = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>().Register(definition).GetHandleOrThrow();
            await scheduler.StartAsync(token);
            try
            {
                var run = (await handle.StartOrGetAsync(42,
                    StartIdempotencyKey.Create(Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
                id = run.RunId;
                await released.Task.WaitAsync(token);
                if (cancel)
                    Assert.Equal(DagCancellationRequestStatus.Requested, await run.RequestCancellationAsync(token));
            }
            finally { await StopFacadeHost(scheduler); }
        }

        var original = await admission.Task;
        var childId = Snapshot(original).Nodes[0].ChildInstanceId!;
        await repair(cancel ? "cancelling" : "pending-start");
        if (!cancel)
        {
            var parked = new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new DagEventStoreProbe
            {
                AfterAppend = batch =>
                {
                    foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>()) parked.TrySetResult(wait);
                }
            };
            using (var worker = FacadeHost(services().AddOrcaCoreEventReader(release), probe, child, dagLimit: null))
            {
                await worker.StartAsync(token);
                try
                {
                    await parked.Task.WaitAsync(token);
                    var outbox = worker.Services.GetRequiredService<IWorkflowOutboxStore>();
                    var start = Assert.Single(original.OutboxRecords, o => o.Kind == "dag-child-start-v1");
                    while ((await outbox.GetStateAsync(start.OutboxRecordId, token)).Value != OutboxRecordState.Dispatched)
                        await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
                    if (waitForSettledClaims is not null) await waitForSettledClaims(false, token);
                }
                finally { await StopFacadeHost(worker); }
            }

            await repair("waiting");
            var wait = await parked.Task;
            // Run the real inbox and continuation workers while the DAG delivery pump is stopped.
            var isolated = services().AddOrcaCoreEventReader(release);
            using (var worker = FacadeHost(isolated, child: child, dagLimit: null, configureEngine: _ =>
                isolated.Remove(isolated.Single(d => d.ImplementationType?.Name == "DurableDagPumpHostedService"))))
            {
                await worker.StartAsync(token);
                try
                {
                    var inbound = WorkflowInboundEvent.Create(release, EventId.Create("repair-" + id.Value.ToString("D")),
                        wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
                    Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
                        await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token));
                    var events = worker.Services.GetRequiredService<IWorkflowEventStore>();
                    while (!(await events.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token))
                           .OfType<WorkflowCompletedEvent>().Any())
                        await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
                    if (waitForSettledClaims is not null) await waitForSettledClaims(false, token);
                }
                finally { await StopFacadeHost(worker); }
            }

            await repair("pending-join");
        }

        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 1) await repair("terminal");
            using var reopened = FacadeHost(services().AddOrcaCoreEventReader(release), child: child);
            var handle = reopened.Services.GetRequiredService<IDagDefinitionRegistry>().Register(definition).GetHandleOrThrow();
            await reopened.StartAsync(token);
            try
            {
                var run = await handle.GetRunAsync(id, token);
                var final = await run.WaitForTerminalAsync(token);
                Assert.Equal(cancel ? DagRunStatus.Cancelled : DagRunStatus.Succeeded, final.Status);
                if (!cancel)
                    Assert.Equal(new DagNodeOutputResult<int>.Available(42), await run.GetOutputAsync(node, token));
                if (pass == 1)
                {
                    // Concurrent redelivery must reattach to the one authorized stream after a terminal rebuild.
                    var engine = reopened.Services.GetRequiredService<DurableDagChildEngine>();
                    var duplicateStarts = await Task.WhenAll(
                        Task.Run(() => engine.StartOrReattachAsync(Snapshot(original), 0, token), token),
                        Task.Run(() => engine.StartOrReattachAsync(Snapshot(original), 0, token), token));
                    Assert.All(duplicateStarts, accepted => Assert.True(accepted));
                }
                var events = reopened.Services.GetRequiredService<IWorkflowEventStore>();
                var tail = await events.LoadDagRunTailAsync(original.StreamId, StreamVersion.Empty, token);
                Assert.Single(tail, e => e.Kind == DagRunRecordKindV1.InputAdmitted);
                Assert.Single(tail, e => e.Kind == DagRunRecordKindV1.ChildJoined);
                Assert.Single(tail, e => e.Kind == DagRunRecordKindV1.Terminal);
                var childHistory = await events.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token);
                Assert.Single(childHistory.OfType<WorkflowStartedEvent>());
                var terminal = Assert.Single(childHistory.OfType<WorkflowTerminalEvent>());
                Assert.Equal(cancel ? WorkflowInstanceStatus.Cancelled : WorkflowInstanceStatus.Completed, terminal.Status);
                if (!cancel)
                {
                    Assert.Single(childHistory.OfType<WorkflowCompletedEvent>());
                    Assert.Single(childHistory.OfType<WorkflowWaitRegisteredEvent>());
                    Assert.Single(childHistory.OfType<WorkflowWaitMatchedEvent>());
                    Assert.Single(childHistory.OfType<WorkflowResumeConsumedEvent>());
                }
                Assert.Equal(1, Volatile.Read(ref maps));

                var receipt = await events.AppendAsync(original, token);
                Assert.Equal(original.DagRun!.Checkpoint.StreamVersion, receipt.Value.NewVersion);
                var current = await FacadeReadAsync(events, id.Value, token);
                var stale = Batch(Snapshot(original),
                    [original.DagRun.Records[0] with { OperationId = Guid.NewGuid() }],
                    original.DagRun.Fence, original.OutboxRecords) with { ExpectedVersion = current.StreamVersion };
                var result = await events.AppendAsync(stale, token);
                Assert.True(result.IsFailure);
                Assert.StartsWith("DAG_STALE_FENCE:", result.Error.Message);
                if (pass == 0 && waitForSettledClaims is not null) await waitForSettledClaims(true, token);
            }
            finally { await StopFacadeHost(reopened); }
        }
    }
}
#endif
