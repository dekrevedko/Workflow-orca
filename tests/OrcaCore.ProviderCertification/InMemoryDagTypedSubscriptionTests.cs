using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagTypedSubscriptionTests
{
    [Fact]
    [Trait("AC", "AC-660")]
    public async Task ParkedChildKeepsItsFamilyAcrossHostReplacement()
    {
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.TypedSubscriptionChildAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            TestContext.Current.CancellationToken);
    }
}

public static partial class DagRunCertification
{
    public static async Task TypedSubscriptionChildAsync(Func<IServiceCollection> provider, CancellationToken caller)
        => await ExerciseTypedSubscriptionChildAsync(provider, caller, null);

    private static async Task ExerciseTypedSubscriptionChildAsync(Func<IServiceCollection> provider,
        CancellationToken caller, Action<Guid>? repair)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        var credit = WorkflowEventContract<int>.Create(EventName.Create("credit"), EventContractVersion.Initial);
        var note = WorkflowEventContract<string>.Create(EventName.Create("note"), new EventContractVersion(2));
        var family = WorkflowSubscription<object>.For(EventName.Create("ledger"), credit).Or(note);
        var key = CorrelationId.Create("account-17");
        var selectorCalls = 0;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input)
            .Subscribe(family, state =>
            {
                Interlocked.Increment(ref selectorCalls);
                return CorrelationId.Create($"account-{state.Value}");
            })
            .Wait(family).Then<ReadDagSubscription>().End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var mapperCalls = 0;
        graph.Node(DagNodeId.Create("subscriber"), workflow.Reference).MapInput(value =>
        {
            Interlocked.Increment(ref mapperCalls);
            return value.RunInput;
        });
        var plan = graph.Build();
        var read = new ReadDagSubscription(family, note);
        IHost Worker() => FacadeHost(provider().AddSingleton(read).AddOrcaCoreEventReader(credit)
            .AddOrcaCoreEventReader(note), child: workflow);

        DagRunId runId;
        WorkflowWaitRegisteredEvent registered;
        using (var first = Worker())
        {
            var definition = first.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            await first.StartAsync(token);
            try
            {
                var run = (await definition.StartOrGetAsync(17,
                    StartIdempotencyKey.Create($"subscription-child-{Guid.NewGuid():N}"), token)).GetHandleOrThrow();
                runId = run.RunId;
                var events = first.Services.GetRequiredService<IWorkflowEventStore>();
                while (true)
                {
                    var snapshot = await FacadeReadAsync(events, runId.Value, token);
                    if (Assert.Single(snapshot.Nodes).ChildInstanceId is { } id)
                    {
                        var history = await events.LoadTailAsync(new(id), StreamVersion.Empty, token);
                        if (history.OfType<WorkflowWaitRegisteredEvent>().SingleOrDefault() is { } wait)
                        {
                            registered = wait;
                            break;
                        }
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
                }
                Assert.NotNull(registered.Subscription);
                Assert.Equal(1, selectorCalls);
            }
            finally { await StopFacadeHost(first); }
        }

        repair?.Invoke(runId.Value);
        Assert.Equal(1, mapperCalls);
        Assert.Equal(1, selectorCalls);
        Assert.Equal(0, read.Calls);
        using var next = Worker();
        var replacement = next.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await next.StartAsync(token);
        try
        {
            var run = await replacement.GetRunAsync(runId, token);
            var restored = await next.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                .GetRequiredHandle(workflow.Reference).GetInstanceAsync(registered.InstanceId, token);
            var current = Assert.Single((await restored.GetSnapshotAsync(token)).ActiveWaits);
            Assert.Equal(registered.WaitId, current.WaitId);
            Assert.Equal(family.Name, current.SubscriptionName);
            Assert.Equal(key, current.CorrelationId);
            Assert.Equal(new WorkflowEventContract[] { credit, note }, current.SubscriptionContracts);
            var message = WorkflowInboundEvent<string>.Create(note, EventId.Create($"posted-{runId.Value:N}"),
                key, EventId.Create("cause"), DateTimeOffset.UnixEpoch, new WorkflowEventRoute.Subscriptions(), "posted");
            var ingress = next.Services.GetRequiredService<IWorkflowEventIngress>();
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, token));
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(message, token));
            Assert.Equal(1, mapperCalls);
            Assert.Equal(1, selectorCalls);
            Assert.Equal(1, read.Calls);
            var events = next.Services.GetRequiredService<IWorkflowEventStore>();
            var history = await events.LoadTailAsync(new(registered.InstanceId), StreamVersion.Empty, token);
            Assert.Single(history.OfType<WorkflowStartedEvent>());
            var match = Assert.Single(history.OfType<WorkflowWaitMatchedEvent>());
            Assert.Equal(registered.WaitId, match.WaitId);
            Assert.Equal(message.EventId, match.MatchedEventId);
            Assert.NotNull(match.SelectedMember);
            Assert.Single(history.OfType<WorkflowResumeConsumedEvent>());
            var joined = Assert.Single((await FacadeReadAsync(events, runId.Value, token)).Nodes);
            Assert.Equal(registered.InstanceId, joined.ChildInstanceId);
            Assert.Equal(DagNodeStateV1.Succeeded, joined.State);
            Assert.Equal("17"u8.ToArray(), joined.Output!.Bytes);
        }
        finally { await StopFacadeHost(next); }
    }

    private sealed class ReadDagSubscription(WorkflowSubscription<object> family, WorkflowEventContract<string> note) : IStep<int>
    {
        internal int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            var envelope = Assert.IsType<EventEnvelope>(context.ResumedEvent);
            Assert.Equal("posted", envelope.GetPayload(family));
            Assert.Equal("posted", envelope.GetPayload(note));
            Assert.Equal(EventId.Create("cause"), envelope.CausationEventId);
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
