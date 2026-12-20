using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class OutboxRecoveryExamples(JobDatabase database) : IClassFixture<JobDatabase>
{
    private readonly ConcurrentBag<Guid> instances = new();
    private static readonly WorkflowEventContract<string> Notice =
        WorkflowEventContract<string>.Create(EventName.Create("statement-ready"), EventContractVersion.Initial);

    private sealed class Mailer : IWorkflowEventDispatcher
    {
        private readonly ConcurrentDictionary<EventId, string> deliveries = new();
        public ConcurrentQueue<(EventId Id, string Statement)> Calls { get; } = new();
        public int DistinctDeliveries => deliveries.Count;
        public bool LoseFirstAcknowledgement { get; init; }
        public bool PauseBatch { get; init; }
        public TaskCompletionSource SentinelEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSentinel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BatchEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            var statement = message.GetPayload(Notice);
            Calls.Enqueue((message.EventId, statement));
            if (PauseBatch)
            {
                if (statement == "sentinel")
                {
                    SentinelEntered.TrySetResult();
                    await ReleaseSentinel.Task.WaitAsync(token);
                }
                else
                {
                    BatchEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
            }

            if (statement == "invalid-mailbox")
                return new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("mailbox-invalid"));
            if (deliveries.TryAdd(message.EventId, statement) && LoseFirstAcknowledgement)
                return new WorkflowEventDispatchResult.RetryableFailure(WorkflowEventDispatchFailure.Create("ack-lost"));
            Assert.Equal(statement, deliveries[message.EventId]);
            return new WorkflowEventDispatchResult.Succeeded();
        }
    }

    private static DurableWorkflowDefinition<string, string> Definition() =>
        Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(statement => statement)
            .Publish(Notice, s => CorrelationId.Create(s.Value), s => s.Value)
            .End(s => s.Value).Build();

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(40));
        return budget;
    }

    private async Task<int> Count(string state, CancellationToken token)
    {
        await using var query = database.Data.CreateCommand(
            "SELECT count(*) FROM orcacore_outbox WHERE kind='workflow-event' AND instance_id=ANY($2) AND state=$1");
        query.Parameters.AddWithValue(state);
        query.Parameters.AddWithValue(instances.ToArray());
        return checked((int)(long)(await query.ExecuteScalarAsync(token))!);
    }

    private async Task WaitForCount(string state, int expected, CancellationToken token)
    {
        while (await Count(state, token) != expected)
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
    }

    [Fact(Skip = KnownContractGaps.Issue + "113", SkipUnless = nameof(KnownContractGaps.Enabled), SkipType = typeof(KnownContractGaps))]
    public async Task GracefulMailerShutdownReleasesEveryClaimedStatementForPeer()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var paused = new Mailer { PauseBatch = true };
        var peer = new Mailer();
        var definition = Definition();
        await using var cluster = new RecoveryWorkers<string, string>(database, definition,
            services => services.AddOrcaCoreEventWriter(Notice).AddSingleton<IWorkflowEventDispatcher>(paused));
        var first = await cluster.AddAsync(ct);
        var sentinel = await cluster.StartAsync(first, "sentinel", "sentinel", ct);
        instances.Add(sentinel.InstanceId.Value);
        await paused.SentinelEntered.Task.WaitAsync(ct);

        const int size = 12;
        for (var i = 0; i < size; i++)
        {
            var instance = await cluster.StartAsync(first, $"statement-{i}", $"statement-{i}", ct);
            instances.Add(instance.InstanceId.Value);
            Assert.Equal($"statement-{i}", await instance.WaitForOutputAsync(ct));
        }
        Assert.Equal(size, await Count("Pending", ct));
        paused.ReleaseSentinel.TrySetResult();
        await paused.BatchEntered.Task.WaitAsync(ct);
        Assert.Equal(size, await Count("Claimed", ct));

        await cluster.RemoveAsync(first);
        var stranded = await Count("Claimed", ct);
        await using var replacement = new RecoveryWorkers<string, string>(database, definition,
            services => services.AddOrcaCoreEventWriter(Notice).AddSingleton<IWorkflowEventDispatcher>(peer));
        await replacement.AddAsync(ct);
        // The interrupted dispatch and its unentered siblings must be promptly available.
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, ct);
        Assert.True(stranded == 0 && peer.DistinctDeliveries == size,
            $"Claims remaining after graceful stop: {stranded}; replacement deliveries after 3 seconds: {peer.DistinctDeliveries}/{size}.");
        Assert.Equal(size + 1, await Count("Dispatched", ct));
    }

    [Fact]
    public async Task MultiWorkerStatementAcknowledgementLossKeepsCommittedPublicEventIds()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var mailer = new Mailer { LoseFirstAcknowledgement = true };
        await using var cluster = new RecoveryWorkers<string, string>(database, Definition(),
            services => services.AddOrcaCoreEventWriter(Notice).AddSingleton<IWorkflowEventDispatcher>(mailer));
        var workers = new[] { await cluster.AddAsync(ct), await cluster.AddAsync(ct), await cluster.AddAsync(ct) };
        const int size = 18;
        var results = await Task.WhenAll(Enumerable.Range(0, size).Select(async i =>
        {
            var instance = await cluster.StartAsync(workers[i % 3], $"ack-{i}", $"ack-{i}", ct);
            instances.Add(instance.InstanceId.Value);
            return await instance.WaitForOutputAsync(ct);
        }));
        Assert.Equal(size, results.Distinct().Count());
        await WaitForCount("Dispatched", size, ct);
        Assert.Equal(size, mailer.DistinctDeliveries);
        Assert.All(mailer.Calls.GroupBy(call => call.Statement), group =>
        {
            Assert.Single(group.Select(call => call.Id).Distinct());
            Assert.True(group.Count() >= 2);
        });
    }

    [Fact]
    public async Task PermanentMailboxFailureDoesNotBlockTheOtherStatements()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var mailer = new Mailer();
        await using var cluster = new RecoveryWorkers<string, string>(database, Definition(),
            services => services.AddOrcaCoreEventWriter(Notice).AddSingleton<IWorkflowEventDispatcher>(mailer));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var invalid = await cluster.StartAsync(first, "invalid-mailbox", "invalid", ct);
        instances.Add(invalid.InstanceId.Value);
        Assert.Equal("invalid-mailbox", await invalid.WaitForOutputAsync(ct));
        for (var i = 0; i < 8; i++)
        {
            var instance = await cluster.StartAsync(second, $"valid-{i}", $"valid-{i}", ct);
            instances.Add(instance.InstanceId.Value);
            Assert.Equal($"valid-{i}", await instance.WaitForOutputAsync(ct));
        }
        await WaitForCount("Dispatched", 8, ct);
        await WaitForCount("Poisoned", 1, ct);
        await using var query = database.Data.CreateCommand(
            "SELECT poison_code FROM orcacore_outbox WHERE kind='workflow-event' AND instance_id=ANY($1) AND state='Poisoned'");
        query.Parameters.AddWithValue(instances.ToArray());
        Assert.Equal("mailbox-invalid", await query.ExecuteScalarAsync(ct));
        Assert.Equal(8, mailer.DistinctDeliveries);
        Assert.Single(mailer.Calls, call => call.Statement == "invalid-mailbox");
    }
}
