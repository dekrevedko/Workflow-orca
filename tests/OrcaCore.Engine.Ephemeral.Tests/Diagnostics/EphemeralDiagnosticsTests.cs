using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Hosting;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Building;
using OrcaCore.Engine.Ephemeral.Diagnostics;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Diagnostics;

public sealed class EphemeralDiagnosticsTests
{
    [Fact]
    public async Task Start_EmitsActivityAndCounter()
    {
        var activities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OrcaCoreEphemeralDiagnostics.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(activityListener);
        var measurements = new ConcurrentQueue<(string Name, long Value)>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == OrcaCoreEphemeralDiagnostics.SourceName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            measurements.Enqueue((instrument.Name, value)));
        meterListener.Start();
        var engine = new EphemeralWorkflowEngine();
        var definition = global::OrcaCore.Workflow.Ephemeral<TestState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new TestState())
            .Then(() => new CompleteStep())
            .End()
            .Build();
        engine.RegisterDefinition(definition);

        await engine.StartAsync<string, TestState>(
            definition.DefinitionId,
            "start",
            TestContext.Current.CancellationToken);

        activities.Where(activity =>
                activity.OperationName == "orcacore.ephemeral.start" &&
                string.Equals(
                    activity.GetTagItem("workflow.status")?.ToString(),
                    "Completed",
                    StringComparison.Ordinal))
            .Should().NotBeEmpty();
        measurements.Should().Contain(measurement =>
            measurement.Name == "orcacore.ephemeral.workflows.started" && measurement.Value == 1);
    }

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

    private sealed class TestState;

    private sealed class CompleteStep : IStep<TestState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<TestState> context,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
