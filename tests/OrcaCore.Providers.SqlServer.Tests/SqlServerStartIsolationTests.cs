using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;
using Start = OrcaCore.WorkflowStartResult<OrcaCore.WorkflowInstanceHandle<int>>;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerStartIsolationTests(SqlServerContainerFixture database)
{
    public enum Schedule { EmptyRange, Append, SameKeyMatching, SameKeyConflict }

    [Theory]
    [InlineData(Schedule.EmptyRange)]
    [InlineData(Schedule.Append)]
    [InlineData(Schedule.SameKeyMatching)]
    [InlineData(Schedule.SameKeyConflict)]
    public async Task TwoHosts_OnlySharedStartKeysWait(Schedule schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();

        // Resolve independent foreground hosts without starting any polling workers.
        IHost CreateHost(string connection)
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            builder.Services.AddSingleton<IMessageDispatcher, Dispatcher>();
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("test"), Pools = [] }
            }).AddWorkflow(flow);
            return builder.Build();
        }

        using var writer = CreateHost(barrier.Writer);
        using var peer = CreateHost(barrier.Peer);
        await writer.Services.GetRequiredService<SqlServerStateDocumentStore>().InitializeAsync(token);
        await peer.Services.GetRequiredService<SqlServerStateDocumentStore>().InitializeAsync(token);
        var a = writer.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var b = peer.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var sameKey = schedule is Schedule.SameKeyMatching or Schedule.SameKeyConflict;
        var keyA = StartIdempotencyKey.Create("a");
        var keyB = sameKey ? keyA : StartIdempotencyKey.Create("b");
        var inputB = schedule == Schedule.SameKeyMatching ? 11 : 22;
        var phase = schedule == Schedule.EmptyRange ? SqlServerTransactionBarrier.Phase.AuthorityInsert
            : SqlServerTransactionBarrier.Phase.WorkflowAppend;
        var (first, second, wait) = await barrier.RunAsync(phase,
            () => a.StartOrGetAsync(11, keyA, token).AsTask(),
            () => b.StartOrGetAsync(inputB, keyB, token).AsTask(), token);

        var owner = Assert.IsType<Start.Accepted>(first);
        Assert.False(owner.WasExisting);
        await VerifyAsync(owner.Handle, keyA, 11);
        var retry = await b.StartOrGetAsync(inputB, keyB, token);
        if (schedule == Schedule.SameKeyConflict)
        {
            var bindings = peer.Services.GetRequiredService<IWorkflowStartIdempotencyStore>();
            var accepted = (await bindings.GetStartedAsync(keyA.Value, token)).Value;
            var original = Assert.IsType<Start.Conflict>(second).Error;
            foreach (var attempt in new[] { second, retry })
            {
                var conflict = Assert.IsType<Start.Conflict>(attempt);
                Assert.Equal(keyA, conflict.Error.Key);
                Assert.Equal(accepted.InputFingerprint, conflict.Error.ExistingInputFingerprint.Value);
                Assert.Equal(original.AttemptedInputFingerprint, conflict.Error.AttemptedInputFingerprint);
                Assert.NotEqual(conflict.Error.ExistingInputFingerprint, conflict.Error.AttemptedInputFingerprint);
            }
        }
        else
        {
            var other = Assert.IsType<Start.Accepted>(second);
            Assert.Equal(sameKey, other.WasExisting);
            Assert.Equal(sameKey, owner.Handle.InstanceId.Equals(other.Handle.InstanceId));
            var replay = Assert.IsType<Start.Accepted>(retry);
            Assert.True(replay.WasExisting);
            Assert.Equal(other.Handle.InstanceId, replay.Handle.InstanceId);
            if (!sameKey) await VerifyAsync(other.Handle, keyB, inputB);
        }

        if (sameKey) Assert.NotNull(wait);
        else Assert.True(wait is null, $"Distinct key B waited on A during {phase} ({wait}).");

        async Task VerifyAsync(WorkflowInstanceHandle<int> handle, StartIdempotencyKey key, int input)
        {
            var bindings = peer.Services.GetRequiredService<IWorkflowStartIdempotencyStore>();
            var facts = peer.Services.GetRequiredService<IWorkflowEventStore>();
            var binding = (await bindings.GetStartedAsync(key.Value, token)).Value;
            Assert.Equal(handle.InstanceId, binding.InstanceId);
            var tail = await facts.LoadTailAsync(new WorkflowStreamId(handle.InstanceId), StreamVersion.Empty, token);
            var started = Assert.Single(tail.OfType<WorkflowStartedEvent>());
            Assert.Equal(key.Value, started.IdempotencyKey);
            Assert.Equal(binding.InputFingerprint, started.InputFingerprint);
            Assert.Single(tail.OfType<WorkflowTerminalEvent>());
            var output = Assert.IsType<WorkflowOutputResult<int>.Available>(await handle.GetOutputAsync(token));
            Assert.Equal(input, output.Output);
        }
    }

    private sealed class Dispatcher : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
