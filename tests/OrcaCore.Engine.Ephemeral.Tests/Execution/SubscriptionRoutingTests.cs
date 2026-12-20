using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Execution;

public sealed class SubscriptionRoutingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);
    private static readonly CorrelationId Key = CorrelationId.Create("invoice-1");
    private static readonly WorkflowEventContract<Paid> Payment = WorkflowEventContract<Paid>.Create(
        EventName.Create("paid"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract<Reversed> Reversal = WorkflowEventContract<Reversed>.Create(
        EventName.Create("reversed"), new EventContractVersion(2));
    private static readonly WorkflowSubscription<IInvoice> Interest = WorkflowSubscription<IInvoice>.For(
        EventName.Create("invoice"), Payment).Or(Reversal);
    private static readonly WorkflowEventContract Go = WorkflowEventContract.Create(
        EventName.Create("go"), EventContractVersion.Initial);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static WorkflowInboundEvent PaidEvent(string id, string key = "invoice-1", DefinitionId? reply = null,
        string? cause = "created", int amount = 5) => WorkflowInboundEvent<Paid>.Create(Payment, EventId.Create(id),
        CorrelationId.Create(key), cause is null ? null : EventId.Create(cause), Now,
        new WorkflowEventRoute.Subscriptions(reply), new Paid(amount));

    private static WorkflowInboundEvent GoEvent(InstanceId id) => WorkflowInboundEvent.Create(Go,
        EventId.Create($"go-{id}"), Key, null, Now, new WorkflowEventRoute.Direct(id));

    [Fact]
    public async Task FourParkedJobsShareOneEvent_ExcludeLaterStartsAndFreezeFilter()
    {
        await using var host = new Host();
        var selectors = 0;
        var jobs = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => new State { Key = input })
            .Subscribe(Interest, state =>
            {
                selectors++;
                var key = CorrelationId.Create(state.Value.Key);
                state.Value.Key = "detached";
                return key;
            })
            .Wait(Interest, TimeSpan.FromMinutes(1))
            .Then(context =>
            {
                context.State.Amount = context.ResumedEvent!.GetPayload(Interest).Amount;
                return ValueTask.CompletedTask;
            }).End().Build();
        var started = new List<WorkflowInstanceHandle>();
        for (var i = 0; i < 4; i++) started.Add(await host.Start(jobs));
        var excluded = await host.Start(jobs, "other");
        var snapshot = await started[0].GetSnapshotAsync(Token);
        var wait = Assert.Single(snapshot.ActiveWaits);
        Assert.Equal(Interest.Name, wait.SubscriptionName);
        Assert.Null(wait.EventContract);
        Assert.Equal(Key, wait.CorrelationId);
        Assert.Equal(new WorkflowEventContract[] { Payment, Reversal }, wait.SubscriptionContracts);
        Assert.Equal(wait.RegisteredAt.AddMinutes(1), wait.Deadline);
        Assert.Equal(EphemeralEventRouteStatus.NoActiveWait, await host.Send(WorkflowInboundEvent<Paid>.Create(
            Payment, EventId.Create("direct"), Key, null, Now, new WorkflowEventRoute.Direct(started[0].InstanceId), new Paid(5))));
        var source = PaidEvent("same");
        var elapsed = Stopwatch.StartNew();
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(source));
        TestContext.Current.TestOutputHelper?.WriteLine($"4 parked targets {elapsed.Elapsed.TotalMilliseconds:F2} ms");
        var later = await host.Start(jobs);
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(source));
        Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(PaidEvent("same", amount: 6)));
        foreach (var handle in started)
        {
            Assert.Equal(WorkflowInstanceStatus.Completed, (await handle.GetSnapshotAsync(Token)).Status);
            var state = await handle.GetStateAsync<State>(Token);
            Assert.Equal(5, state.Amount);
            Assert.Equal(Key.Value, state.Key);
        }
        Assert.Equal(6, selectors);
        Assert.Single((await later.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.Single((await excluded.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task BufferedFamilyOrdersAcrossMembersAndCorrelationsWithOneStepProof()
    {
        await using var host = new Host();
        var seen = new List<EventEnvelope>();
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Wait(Go, _ => Key)
            .Wait(Interest).Then(context => { seen.Add(context.ResumedEvent!); return ValueTask.CompletedTask; })
            .Then(context => { Assert.Null(context.ResumedEvent); return ValueTask.CompletedTask; })
            .Wait(Interest).Then(context => { seen.Add(context.ResumedEvent!); return ValueTask.CompletedTask; })
            .End().Build();
        var job = await host.Start(definition);
        Assert.Null(Assert.Single((await job.GetSnapshotAsync(Token)).ActiveWaits).SubscriptionName);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(WorkflowInboundEvent<Reversed>.Create(
            Reversal, EventId.Create("first"), CorrelationId.Create("invoice-2"), EventId.Create("reason"), Now,
            new WorkflowEventRoute.Subscriptions(), new Reversed(19))));
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("second")));
        Assert.Equal(2, host.Engine.Subscriptions.Statistics.Unresolved);
        Assert.Empty(seen);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(GoEvent(job.InstanceId)));
        Assert.Equal(WorkflowInstanceStatus.Completed, (await job.GetSnapshotAsync(Token)).Status);
        Assert.Equal(2, seen.Count);
        Assert.Equal(new Reversed(19), seen[0].GetPayload(Interest));
        Assert.Equal(new Reversed(19), seen[0].GetPayload(Reversal));
        Assert.Equal("reason", seen[0].CausationEventId?.Value);
        Assert.Equal("invoice-2", seen[0].CorrelationId.Value);
        Assert.Equal(new Paid(5), seen[1].GetPayload(Interest));
        Assert.Throws<ArgumentException>(() => seen[0].GetPayload(
            WorkflowSubscription<IInvoice>.For(Interest.Name, Reversal)));
        Assert.Throws<ArgumentException>(() => seen[1].GetPayload(
            WorkflowSubscription<IInvoice>.For(EventName.Create("other"), Payment).Or(Reversal)));
        Assert.Equal((0, 2, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task CombinedReplyRequiresLiveWaitAndExcludesItsEntireDefinition()
    {
        await using var host = new Host();
        var id = DefinitionId.New();
        var audit = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest).End().Build();
        var observer = await host.Start(audit);
        var combined = PaidEvent("all", reply: id);
        Assert.Equal(EphemeralEventRouteStatus.NoActiveWait, await host.Send(combined));
        Assert.Equal(0, host.Router.AcceptedEntryCount(observer.InstanceId));
        var excluded = await host.Start(Workflow.Ephemeral<State>(id, new DefinitionVersion(2))
            .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest).End().Build());
        var invoice = await host.Start(Workflow.Ephemeral<State>(id, DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Wait(Payment, _ => Key)
            .Then(ctx => { ctx.State.Amount = ctx.ResumedEvent!.GetPayload(Payment).Amount; return ValueTask.CompletedTask; })
            .End().Build());
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(combined));
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(combined));
        Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(PaidEvent("all")));
        Assert.Equal(5, (await invoice.GetStateAsync<State>(Token)).Amount);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await observer.GetSnapshotAsync(Token)).Status);
        Assert.Single((await excluded.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task ReceiptWindowSlidesWhileLiveAndProtectsAnOlderUnsettledCopy()
    {
        await using var host = new Host();
        var slow = await host.Start(Passive(), "slow");
        var unresolved = PaidEvent("unresolved", "slow");
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(unresolved));
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest, _ => Key)
            .While(current => current.Value.Amount < 5000,
                body => body.Wait(Interest).Then(ctx => { ctx.State.Amount++; return ValueTask.CompletedTask; }))
            .End().Build();
        var live = await host.Start(definition);
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 4097; i++)
            Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent($"sequence-{i}")));
        TestContext.Current.TestOutputHelper?.WriteLine($"4097 sequential settlements {timer.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal(4097, (await live.GetStateAsync<State>(Token)).Amount);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("other", "nobody")));
        Assert.Equal((1, 4096, 0L), host.Engine.Subscriptions.Statistics);
        Assert.Equal(4095, host.Router.AcceptedEntryCount(live.InstanceId));
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(PaidEvent("sequence-4096")));
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(unresolved));
        Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(PaidEvent("unresolved", "slow", cause: null)));
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("sequence-0")));
        Assert.Equal(4098, (await live.GetStateAsync<State>(Token)).Amount);
        await slow.TerminateAsync(Token);
        await slow.WaitForSettlementAsync(Token);
        Assert.Equal((0, 4096, 1L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task FullObserverAndHostRejectAtomicallyBeforeAcceptingMoreWork()
    {
        await using var host = new Host();
        var passive = Passive();
        var jobs = new List<WorkflowInstanceHandle>();
        for (var n = 0; n < 4; n++)
        {
            jobs.Add(await host.Start(passive, $"slow-{n}"));
            for (var i = 0; i < 1024; i++)
                Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent($"evt-{n}-{i}", $"slow-{n}")));
            if (n == 0)
            {
                var fresh = await host.Start(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
                    .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest).End().Build());
                await Assert.ThrowsAsync<InvalidOperationException>(() => host.Send(PaidEvent("retry", "slow-0")));
                Assert.Equal(0, host.Router.AcceptedEntryCount(fresh.InstanceId));
                await fresh.TerminateAsync(Token);
            }
        }
        Assert.Equal((4096, 0, 0L), host.Engine.Subscriptions.Statistics);
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(PaidEvent("evt-1-33", "slow-1")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Send(PaidEvent("empty", "unknown")));
        await jobs[0].TerminateAsync(Token);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("retry", "slow-0")));
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("empty", "unknown")));
        Assert.IsType<EphemeralHostShutdownResult.Completed>(await host.Engine.HostLifetime.StopAsync(Guard, Token));
        Assert.Equal((0, 4096, 4096L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task SenderCancellationAndConcurrentConflictCannotUndoThePublishedAudience()
    {
        await using var host = new Host();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = await host.Start(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest)
            .Then(async _ => { entered.TrySetResult(); await resume.Task.WaitAsync(Guard, Token); })
            .End().Build());
        var wait = Assert.Single((await job.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.Null(wait.CorrelationId);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = PaidEvent("race");
        var send = host.Router.RouteAsync(source, cancel.Token).AsTask();
        await entered.Task.WaitAsync(Guard, Token);
        try
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
            Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(source));
            Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(PaidEvent("race", cause: null)));
            Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
            var current = await job.GetSnapshotAsync(Token);
            if (current.Status == WorkflowInstanceStatus.Waiting)
                Assert.Equal(wait.WaitId, Assert.Single(current.ActiveWaits).WaitId);
            else
            {
                Assert.Equal(WorkflowInstanceStatus.Running, current.Status);
                Assert.Empty(current.ActiveWaits);
            }
        }
        finally { resume.TrySetResult(); }
        await job.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await job.GetSnapshotAsync(Token)).Status);
    }

    [Fact]
    public async Task TimeoutRetiresMembershipAndCancellationBeforePublicationOwnsNothing()
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var job = await host.Start(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest, TimeSpan.FromMinutes(1)).End().Build());
        var source = PaidEvent("cancelled");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Router.RouteAsync(source, new CancellationToken(true)).AsTask());
        Assert.Equal((0, 0, 0L), host.Engine.Subscriptions.Statistics);
        clock.Advance(TimeSpan.FromMinutes(1));
        await job.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal("WF-WAIT-TIMEOUT", (await job.GetSnapshotAsync(Token)).Failure?.Code);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(source));
        Assert.Equal(0, host.Router.AcceptedEntryCount(job.InstanceId));
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task ExcessAudienceFreezesNothingAndRetryCaptures1024Targets()
    {
        await using var host = new Host();
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Wait(Interest).End().Build();
        var jobs = new List<WorkflowInstanceHandle>();
        for (var n = 0; n < 1025; n++) jobs.Add(await host.Start(definition));
        var source = PaidEvent("limit");
        Assert.Equal(EphemeralEventRouteStatus.FanoutLimitExceeded, await host.Send(source));
        Assert.Equal((0, 0, 0L), host.Engine.Subscriptions.Statistics);
        await jobs[0].TerminateAsync(Token);
        var elapsed = Stopwatch.StartNew();
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(source));
        TestContext.Current.TestOutputHelper?.WriteLine($"1024 parked targets {elapsed.Elapsed.TotalMilliseconds:F2} ms");
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
        Assert.Equal(0, host.Router.AcceptedEntryCount(jobs[0].InstanceId));
        foreach (var job in jobs.Skip(1))
            Assert.Equal(WorkflowInstanceStatus.Completed, (await job.GetSnapshotAsync(Token)).Status);
    }

    [Fact]
    public async Task InvalidReaderAndFailedSelectorLeaveNoMembershipOrReceipt()
    {
        await using var host = new Host();
        await Assert.ThrowsAsync<NotSupportedException>(() => host.Send(PaidEvent("missing")));
        var failing = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State())
            .Subscribe(Interest, _ => throw new InvalidOperationException("bad filter"))
            .Wait(Interest).End().Build();
        await Assert.ThrowsAsync<WorkflowDefinitionException>(() => host.Start(failing));
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("missing")));
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
        var lookalike = WorkflowEventContract<Reversed>.Create(Payment.EventName, Payment.Version);
        WorkflowInboundEvent Spoof(string id) => WorkflowInboundEvent<Reversed>.Create(lookalike,
            EventId.Create(id), Key, EventId.Create("created"), Now, new WorkflowEventRoute.Subscriptions(), new Reversed(5));
        Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(Spoof("missing")));
        await Assert.ThrowsAsync<NotSupportedException>(() => host.Send(Spoof("fresh")));
    }

    [Fact]
    public async Task CompletedInitActivatesBeforeFirstStepAndSlowConsumerHasOwnDisposition()
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Then(async _ => { entered.TrySetResult(); await release.Task.WaitAsync(Guard, Token); })
            .Wait(Interest).End().Build();
        var failed = await host.Start(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Wait(Interest).Then(_ => ValueTask.FromException(new InvalidOperationException("reader failed"))).End().Build());
        var start = host.Start(slow);
        await entered.Task.WaitAsync(Guard, Token);
        try
        {
            Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("init")).WaitAsync(Guard, Token));
            Assert.Equal(WorkflowInstanceStatus.Failed, (await failed.GetSnapshotAsync(Token)).Status);
            Assert.Equal((1, 0, 0L), host.Engine.Subscriptions.Statistics);
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal((1L, TimeSpan.FromSeconds(30)), host.Engine.Subscriptions.Backlog);
        }
        finally { release.TrySetResult(); }
        var done = await start.WaitAsync(Guard, Token);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await done.GetSnapshotAsync(Token)).Status);
        Assert.Equal((0L, TimeSpan.Zero), host.Engine.Subscriptions.Backlog);
        Assert.Equal((0, 1, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task TerminalElectionWhileQueuedDrainsOnlyItsOwnCopy()
    {
        await using var host = new Host();
        var jobs = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest).Wait(Interest).End().Build();
        var victim = await host.Start(jobs);
        var sibling = await host.Start(jobs);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = host.Lane.RunAsync(victim.InstanceId, _ =>
        {
            entered.TrySetResult();
            return release.Task;
        }, Token);
        await entered.Task.WaitAsync(Guard, Token);
        var source = PaidEvent("queued");
        var sending = host.Send(source);
        var stop = victim.TerminateAsync(Token).AsTask();
        try
        {
            await sibling.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            Assert.Equal((1, 0, 0L), host.Engine.Subscriptions.Statistics);
            Assert.Equal(1L, host.Engine.Subscriptions.Backlog.Pending);
            Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(source));
            Assert.Equal(EphemeralEventRouteStatus.EventConflict, await host.Send(PaidEvent("queued", cause: null)));
            var snapshot = await victim.GetSnapshotAsync(Token);
            Assert.Equal(Interest.Name, Assert.Single(snapshot.ActiveWaits).SubscriptionName);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(stop, prior, sending).WaitAsync(Guard, Token);
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(WorkflowInstanceStatus.Terminated, (await victim.GetSnapshotAsync(Token)).Status);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await sibling.GetSnapshotAsync(Token)).Status);
        Assert.Equal((0, 1, 1L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task FullQueueDrainsOnOneOwnerWithoutNestedInterpreterRecursion()
    {
        await using var host = new Host();
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Wait(Go, _ => Key)
            .While(snapshot => snapshot.Value.Amount < 1024, body => body.Wait(Interest).Then(context =>
            {
                Assert.Equal(context.State.Amount, context.ResumedEvent!.GetPayload(Interest).Amount);
                context.State.Amount++;
                return ValueTask.CompletedTask;
            }))
            .End().Build();
        var job = await host.Start(definition);
        for (var n = 0; n < 1024; n++)
            Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent($"fifo-{n}", amount: n)));
        Assert.Equal(1024L, host.Engine.Subscriptions.Backlog.Pending);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(GoEvent(job.InstanceId)));
        Assert.Equal(WorkflowInstanceStatus.Completed, (await job.GetSnapshotAsync(Token)).Status);
        Assert.Equal(1024, (await job.GetStateAsync<State>(Token)).Amount);
        Assert.Equal((0, 1024, 0L), host.Engine.Subscriptions.Statistics);
    }

    [Fact]
    public async Task BacklogMetricsTrackDeliveryAgeAndTerminalDispositionsWithoutIdentityLabels()
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var metrics = new Dictionary<string, double>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter == host.Engine.Subscriptions.Meter)
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            Assert.True(tags.IsEmpty);
            metrics[instrument.Name] = value;
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            Assert.True(tags.IsEmpty);
            metrics[instrument.Name] = value;
        });
        listener.Start();
        var job = await host.Start(Passive());
        await host.Send(PaidEvent("metric"));
        clock.Advance(TimeSpan.FromSeconds(19));
        listener.RecordObservableInstruments();
        Assert.Equal(1, metrics["orca.subscription.pending"]);
        Assert.Equal(19, metrics["orca.subscription.oldest_age"]);
        await job.TerminateAsync(Token);
        listener.RecordObservableInstruments();
        Assert.Equal(0, metrics["orca.subscription.pending"]);
        Assert.Equal(0, metrics["orca.subscription.oldest_age"]);
        Assert.Equal(1, metrics["orca.subscription.undeliverable"]);
    }

    [Fact]
    public async Task EarlierSubscriptionTimerCannotDismissItsSuccessor()
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var job = await host.Start(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State()).Subscribe(Interest)
            .Wait(Interest, TimeSpan.FromMinutes(1)).Wait(Interest, TimeSpan.FromMinutes(3)).End().Build());
        var first = Assert.Single((await job.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("first")));
        var next = Assert.Single((await job.GetSnapshotAsync(Token)).ActiveWaits);
        Assert.NotEqual(first.WaitId, next.WaitId);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(EphemeralEventRouteStatus.Duplicate, await host.Send(PaidEvent("first")));
        Assert.Equal(next.WaitId, Assert.Single((await job.GetSnapshotAsync(Token)).ActiveWaits).WaitId);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, await host.Send(PaidEvent("second")));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(WorkflowInstanceStatus.Completed, (await job.GetSnapshotAsync(Token)).Status);
    }

    private static EphemeralWorkflowDefinition<string> Passive() =>
        Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(key => new State { Key = key })
            .Subscribe(Interest, snapshot => CorrelationId.Create(snapshot.Value.Key))
            .Wait(Go, state => CorrelationId.Create(state.Value.Key)).Wait(Interest).End().Build();

    private sealed class Host : IAsyncDisposable
    {
        private readonly EphemeralWorkflowDefinitionRegistry registry;
        internal readonly InstanceExecutionLane Lane = new();
        internal readonly EphemeralWorkflowEngine Engine;
        internal readonly EphemeralWorkflowEventRouter Router;
        internal Host(TimeProvider? clock = null)
        {
            Engine = new(clock ?? TimeProvider.System, new InMemoryInstanceRegistry(), Lane);
            registry = new(Engine);
            Router = new(Engine, registry);
        }

        internal async Task<WorkflowInstanceHandle> Start(EphemeralWorkflowDefinition<string> definition, string input = "invoice-1") =>
            (await registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(input,
                StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token)).GetHandleOrThrow();

        internal async Task<EphemeralEventRouteStatus> Send(WorkflowInboundEvent source) =>
            (await Router.RouteAsync(source, Token)).Status;

        public async ValueTask DisposeAsync()
        {
            try { Assert.IsType<EphemeralHostShutdownResult.Completed>(await Engine.HostLifetime.StopAsync(Guard, Token)); }
            finally { registry.Dispose(); Engine.Dispose(); }
        }
    }

    public sealed class State
    {
        public int Amount { get; set; }
        public string Key { get; set; } = "";
    }

    public interface IInvoice { int Amount { get; } }
    public sealed record Paid(int Amount) : IInvoice;
    public sealed record Reversed(int Amount) : IInvoice;
}
