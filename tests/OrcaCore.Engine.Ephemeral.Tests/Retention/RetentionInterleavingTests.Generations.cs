using AwesomeAssertions;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;
using GenerationStart = OrcaCore.WorkflowStartResult<OrcaCore.WorkflowInstanceHandle>;

namespace OrcaCore.Engine.Ephemeral.Tests.Retention;

public sealed partial class RetentionInterleavingTests
{
    [Fact]
    public async Task StartKeyRetirement_TwoReusesPreserveReplacementTimerLedgerAndOriginalReceipts()
    {
        using var host = new Host(1);
        using var firstCleanup = new ManualResetEventSlim();
        using var secondCleanup = new ManualResetEventSlim();
        var releases = new[] { firstCleanup, secondCleanup };
        var entered = new[] { NewSignal(), NewSignal() };
        var workers = new List<Task>();
        var starts = 0;
        var ready = WorkflowEventContract.Create(EventName.Create("generation-ready"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("generation-key");
        var eventId = EventId.Create("same-event-in-every-generation");
        var occurredAt = host.Clock.GetUtcNow();
        var key = StartIdempotencyKey.Create("generation-key");
        var definition = host.Registry.Register(Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => value).Then(context =>
            {
                var generation = Interlocked.Increment(ref starts) - 1;
                if (generation < releases.Length)
                {
                    host.Engine.TryGetFacadeInstance(context.Execution.WorkflowInstanceId, out var runtime).Should().BeTrue();
                    runtime!.Lifetime.RegisterCleanup(releases[generation], () =>
                    {
                        entered[generation].TrySetResult();
                        releases[generation].Wait(Guard, Token).Should().BeTrue();
                    });
                }
                return ValueTask.CompletedTask;
            }).Wait(ready, _ => correlation).Delay(TimeSpan.FromSeconds(1)).End().Build()).GetHandleOrThrow();
        var generations = new List<WorkflowInstanceHandle>();
        try
        {
            await Advance(TimeSpan.FromMilliseconds(500));
            var first = (await definition.StartOrGetAsync("same-input", key, Token)).GetHandleOrThrow();
            generations.Add(first);
            host.Engine.TryGetFacadeInstance(first.InstanceId, out var currentRuntime).Should().BeTrue();
            var current = first;
            var currentProbe = await Deliver(current, 0);
            await Advance(TimeSpan.FromMilliseconds(500));
            currentProbe.Observe().Fires.Should().Be(0);
            await Advance(TimeSpan.FromMilliseconds(500));
            await Settled(current, currentRuntime!);
            AssertFired(currentProbe);

            for (var cycle = 0; cycle < 2; cycle++)
            {
                await Advance(TimeSpan.FromMilliseconds(9500));
                await Advance(TimeSpan.FromMilliseconds(500));
                currentRuntime!.Lifetime.IsRetired.Should().BeFalse("age expires between sweep ticks");
                host.Router.AcceptedEntryCount(current.InstanceId).Should().Be(1);
                var old = current;
                var replay = Task.Run(async () => await definition.StartOrGetAsync("same-input", key, Token), Token);
                workers.Add(replay);
                await entered[cycle].Task.WaitAsync(Guard, Token);
                replay.IsCompleted.Should().BeFalse();
                currentRuntime.Lifetime.IsRetired.Should().BeTrue();
                host.Registry.TryGetInstance(old.InstanceId, out _).Should().BeTrue("old facade removal is still held");
                host.Router.AcceptedEntryCount(old.InstanceId).Should().Be(1);
                var retiredRoute = await Record.ExceptionAsync(async () => await Route(old));
                retiredRoute.Should().BeOfType<WorkflowInstanceNotFoundException>().Which.InstanceId.Should().Be(old.InstanceId);
                var accepted = (await definition.StartOrGetAsync("same-input", key, Token))
                    .Should().BeOfType<GenerationStart.Accepted>().Which;
                accepted.WasExisting.Should().BeFalse();
                current = accepted.Handle;
                generations.Add(current);
                current.InstanceId.Should().NotBe(old.InstanceId);
                host.Engine.TryGetFacadeInstance(current.InstanceId, out currentRuntime).Should().BeTrue();
                currentProbe = await Deliver(current, cycle + 1);
                var before = currentProbe.Observe();
                before.IsArmed.Should().BeTrue();
                before.Fires.Should().Be(0);
                before.Disposals.Should().Be(0);
                host.Router.AcceptedEntryCount(old.InstanceId).Should().Be(1);
                host.Router.AcceptedEntryCount(current.InstanceId).Should().Be(1);
                var duplicateBefore = await Route(current);
                duplicateBefore.Status.Should().Be(EphemeralEventRouteStatus.Duplicate);
                duplicateBefore.InstanceId.Should().Be(current.InstanceId);
                old.WaitForSettlementAsync(Token).IsCompletedSuccessfully.Should().BeTrue();
                current.WaitForSettlementAsync(Token).IsCompleted.Should().BeFalse();
                releases[cycle].Set();
                var captured = (await replay.WaitAsync(Guard, Token)).Should().BeOfType<GenerationStart.Accepted>().Which;
                captured.WasExisting.Should().BeTrue();
                captured.Handle.InstanceId.Should().Be(old.InstanceId);
                host.Registry.TryGetInstance(old.InstanceId, out _).Should().BeFalse();
                host.Engine.TryGetFacadeInstance(old.InstanceId, out _).Should().BeFalse();
                host.Router.AcceptedEntryCount(old.InstanceId).Should().Be(0);
                host.Router.AcceptedEntryCount(current.InstanceId).Should().Be(1,
                    "old generation cleanup cannot erase the replacement's accepted ledger");
                currentProbe.Observe().Should().Be(before,
                    "old cleanup cannot cancel, rearm, fire or replace a newer service timer");
                var missing = await Record.ExceptionAsync(async () => await old.GetSnapshotAsync(Token));
                missing.Should().BeOfType<WorkflowInstanceNotFoundException>().Which.InstanceId.Should().Be(old.InstanceId);
                var duplicate = await Route(current);
                duplicate.Status.Should().Be(EphemeralEventRouteStatus.Duplicate);
                duplicate.InstanceId.Should().Be(current.InstanceId);
                var binding = (await definition.StartOrGetAsync("same-input", key, Token))
                    .Should().BeOfType<GenerationStart.Accepted>().Which;
                binding.WasExisting.Should().BeTrue();
                binding.Handle.InstanceId.Should().Be(current.InstanceId);
                await Advance(TimeSpan.FromMilliseconds(500));
                currentProbe.Observe().Fires.Should().Be(0);
                await Advance(TimeSpan.FromMilliseconds(500));
                await Settled(current, currentRuntime!);
                AssertFired(currentProbe);
                foreach (var prior in generations) prior.WaitForSettlementAsync(Token).IsCompletedSuccessfully.Should().BeTrue();
            }
            var final = (await definition.StartOrGetAsync("same-input", key, Token))
                .Should().BeOfType<GenerationStart.Accepted>().Which;
            final.WasExisting.Should().BeTrue();
            final.Handle.InstanceId.Should().Be(generations[2].InstanceId);
            generations.Select(instance => instance.InstanceId).Distinct().Should().HaveCount(3);
            starts.Should().Be(3);
            host.Clock.ServiceTimers.Select(probe => probe.Observe().Identity).Distinct().Should().HaveCount(3);
        }
        finally
        {
            foreach (var release in releases) release.Set();
#pragma warning disable xUnit1051 // Drain admitted workers and the real host even if the test observer cancels.
            try { await Task.WhenAll(workers).WaitAsync(Guard); }
            finally
            {
                (await host.Engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, CancellationToken.None)
                    .AsTask().WaitAsync(Guard)).Should().BeOfType<EphemeralHostShutdownResult.Completed>();
            }
#pragma warning restore xUnit1051
        }

        async Task Advance(TimeSpan delta)
        {
            var work = Task.Run(() => host.Clock.Advance(delta), Token);
            workers.Add(work);
            await work.WaitAsync(Guard, Token);
        }
        ValueTask<EphemeralEventRouteResult> Route(WorkflowInstanceHandle instance) => host.Router.RouteAsync(
            WorkflowInboundEvent.Create(ready, eventId, correlation, null, occurredAt,
                new WorkflowEventRoute.Direct(instance.InstanceId)), Token);
        async Task<TestClock.ServiceTimerProbe> Deliver(WorkflowInstanceHandle instance, int generation)
        {
            var route = await Route(instance);
            route.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
            route.InstanceId.Should().Be(instance.InstanceId);
            host.Clock.ServiceTimers.Should().HaveCount(generation + 1);
            var probe = host.Clock.ServiceTimers[generation];
            probe.Observe().Deadline.Should().Be(host.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            probe.Observe().Arms.Should().Be(1);
            return probe;
        }
        async Task Settled(WorkflowInstanceHandle instance, IWorkflowInstance runtime)
        {
            await instance.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            await runtime.Lifetime.WhenSettled.WaitAsync(Guard, Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(Guard);
            while (host.Engine.IsTimerDispatching) { timeout.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
        }
        static void AssertFired(TestClock.ServiceTimerProbe probe)
        {
            var observed = probe.Observe();
            observed.Fires.Should().Be(1);
            observed.Disposals.Should().Be(1);
            observed.IsArmed.Should().BeFalse();
        }
        static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
