using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Engine.Ephemeral.Diagnostics;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Diagnostics;

public sealed class WorkflowDeadlineObservationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkflowDeadlineReportsOnceBeforeOutputEvenWhilePhysicalStepIsBlocked(bool pendingCancellation)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        using var engine = new EphemeralWorkflowEngine(clock);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var id = DefinitionId.New();
        var guard = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new ConcurrentQueue<object?>();
        using var meter = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OrcaCoreEphemeralDiagnostics.SourceName && instrument.Name == OrcaCoreMetrics.StepsFailed)
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary();
            if (Equals(values[OrcaCoreDiagnostics.DefinitionIdKey], id.ToString()))
                failures.Enqueue(values[OrcaCoreDiagnostics.ErrorKindKey]);
        });
        meter.Start();
        var definition = registry.Register(global::OrcaCore.Workflow.Ephemeral<int>(id, DefinitionVersion.Initial)
            .Init<int>(value => value).CompleteWithin(TimeSpan.FromSeconds(6)).Delay(TimeSpan.FromSeconds(1))
            .Then(async _ =>
            {
                entered.TrySetResult();
                await release.Task;
            }).End(s => s.Value).Build()).GetHandleOrThrow();
        var handle = (await definition.StartOrGetAsync(1, StartIdempotencyKey.Create("deadline"), token)).GetHandleOrThrow();
        var output = handle.WaitForOutputAsync(token).AsTask();
        var settlement = handle.WaitForSettlementAsync(token).AsTask();
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await entered.Task.WaitAsync(guard, token);
            if (pendingCancellation)
                Assert.Equal(WorkflowCancellationRequestStatus.Requested, await handle.RequestCancellationAsync(token));
            clock.Advance(TimeSpan.FromSeconds(5));
            var failure = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output.WaitAsync(guard, token));
            Assert.Equal(WorkflowInstanceStatus.TimedOut, failure.Status);
            Assert.Equal(nameof(WorkflowDeadlineExceededException), Assert.Single(failures));
            Assert.False(settlement.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await settlement.WaitAsync(guard, token);
        }
        Assert.Single(failures);
    }
}
