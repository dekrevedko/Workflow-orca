using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class FailureBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Issue91_ColdTerminalReadRetainsExactOrderedCauses(bool multiple) =>
        BatchAsync(false, "return", multiple);

    [Theory]
    [InlineData("return")]
    [InlineData("throw")]
    [InlineData("io")]
    public Task Issue92_OrderedMergeClassifiesBusinessAndUnexpectedFailures(string mode) =>
        BatchAsync(true, mode, true);

    private static async Task BatchAsync(bool outcomes, string mode, bool multiple)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var step = new Post(mode);
        var items = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(s => s)
            .ForEach<int, int, int>(_ => multiple ? new[] { 1, 2, 3, 4, 5, 6 } : new[] { 1, 2, 3 },
                ForEachOptions.Create(10, 1), i => i.Item, b => b.Then<Post>().WithRetry(1).Return(s => s.Value));
        var flow = (outcomes
            ? items.WhenAllOutcomes((_, results) => string.Join(",", results.OfType<ForEachItemOutcome<int>.Failed>()
                .Select(r => $"{r.Index}={r.Failure.Code}")))
            : items.WhenAll((s, _) => s.Value)).End(s => s.Value).Build();
        var key = StartIdempotencyKey.Create("settle");
        InstanceId? owner = null;
        for (var pass = 0; pass < 2; pass++)
        {
            using var host = Worker(db, flow, step);
            await host.StartAsync(ct);
            var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var instance = (await registry.GetRequiredHandle(flow.Reference).StartOrGetAsync("batch", key, ct)).GetHandleOrThrow();
            owner ??= instance.InstanceId;
            Assert.Equal(owner, instance.InstanceId);
            if (outcomes)
            {
                Assert.Equal(mode == "io" ? "1=WF-STEP-UNHANDLED,4=WF-STEP-UNHANDLED" : "1=REMIT:2,4=REMIT:5",
                    await instance.WaitForOutputAsync(ct));
            }
            else
            {
                var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
                Verify(error.Failure);
                Verify((await instance.GetSnapshotAsync(ct)).Failure);
                Verify(Assert.IsType<WorkflowOutputResult<string>.Unavailable>(await instance.GetOutputAsync(ct)).Failure);
            }
            await host.StopAsync(ct);
        }

        void Verify(WorkflowFailure? failure)
        {
            Assert.NotNull(failure);
            if (multiple)
            {
                Assert.Equal("SFE-JOIN-FAILED", failure.Code);
                Assert.Collection(failure.Causes, f => Item(f, 1), f => Item(f, 4));
            }
            else Item(failure, 1);
        }

        static void Item(WorkflowFailure failure, int index)
        {
            Assert.Equal($"REMIT:{index + 1}", failure.Code);
            Assert.Equal($"Unbalanced slice {index + 1}", failure.Message);
            Assert.Equal(index, Assert.IsType<FailureOccurrence.Item>(failure.Occurrence).Index);
            Assert.NotEqual("workflow:$", failure.AuthoredLocation.Value);
        }
    }

    [Fact]
    public Task Issue95_ApplicationCancellationConsumesOneRetry() => RootAsync("local");

    [Theory]
    [InlineData("nul")]
    [InlineData("surrogate")]
    [InlineData("blank")]
    public Task Issue111_DiagnosticTextCannotBreakTerminalPersistence(string mode) => RootAsync(mode);

    private static async Task RootAsync(string mode)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var step = new Post(mode);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(s => s).Then<Post>().WithRetry(2, TimeSpan.FromMilliseconds(200)).End(s => s.Value).Build();
        using var host = Worker(db, flow, step);
        await host.StartAsync(ct);
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var instance = (await registry.GetRequiredHandle(flow.Reference)
            .StartOrGetAsync(2, StartIdempotencyKey.Create("parse"), ct)).GetHandleOrThrow();
        if (mode == "local")
            Assert.Equal(2, await instance.WaitForOutputAsync(ct));
        else
        {
            var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
            Assert.Equal("WF-STEP-UNHANDLED", error.Failure?.Code);
            Assert.Equal(mode == "blank" ? "The step failed without an exception message." : "bad \uFFFD row",
                error.Failure?.Message);
            Assert.Equal(WorkflowInstanceStatus.Failed, (await instance.GetSnapshotAsync(ct)).Status);
        }
        await host.StopAsync(ct);
        Assert.Equal(new[] { 1, 2 }, step.Attempts);
    }

    private static IHost Worker<T>(PostgreSqlContainer db, DurableWorkflowDefinition<T, T> flow, Post step)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(step);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Rejection(int slice) : OrcaCoreException($"REMIT:{slice}", $"Unbalanced slice {slice}");

    private sealed class Post(string mode) : IStep<int>
    {
        public ConcurrentQueue<int> Attempts { get; } = new();
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var attempt = context.Execution.AttemptNumber;
            Attempts.Enqueue(attempt);
            if (context.State is 2 or 5)
            {
                switch (mode)
                {
                    case "return": return ValueTask.FromResult<StepResult>(new StepResult.Failed(new Rejection(context.State)));
                    case "throw": throw new Rejection(context.State);
                    case "io": throw new IOException("lost connection");
                    case "blank": throw new IOException("  ");
                    case "nul": throw new IOException("bad \0 row");
                    case "surrogate": throw new IOException("bad \uD800 row");
                    case "local" when attempt == 1:
                        Assert.False(token.IsCancellationRequested);
                        throw new OperationCanceledException(new CancellationToken(true));
                }
            }
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
