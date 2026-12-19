using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class GenerationBoundaryTests
{
    [Fact]
    public Task Issue101_ReplacementHostExpiresIdleSecondPageWithoutFurtherInput() =>
        RunAsync(post: true, delay: false);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Issue102_RootConsumesApprovalOnRollover(bool delay) =>
        RunAsync(post: false, delay);

    private static async Task RunAsync(bool post, bool delay)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var approval = WorkflowEventContract<int>.Create(EventName.Create("release"), EventContractVersion.Initial);
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(page => page);
        if (post) start.CompleteWithin(TimeSpan.FromSeconds(8));
        var wait = start.Wait(approval, s => CorrelationId.Create($"page-{s.Value}"));
        var flow = (post ? wait.Then<Post>() : delay ? wait.Delay(TimeSpan.FromMilliseconds(250)) : wait)
            .ContinueAsNew(s => s.Value + 1).Build();
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddTransient<Post>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("billing"), Pools = [] }
            }).AddWorkflow(flow);
            return builder.Build();
        }

        using var first = Worker();
        await first.StartAsync(ct);
        var handle = (await first.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).StartOrGetAsync(1, StartIdempotencyKey.Create("billing"), ct)).GetHandleOrThrow();
        var ingress = first.Services.GetRequiredService<IWorkflowEventIngress>();
        var page = 1;
        while (true)
        {
            var snapshot = await handle.GetSnapshotAsync(ct);
            Assert.NotEqual(WorkflowInstanceStatus.Failed, snapshot.Status);
            Assert.NotEqual(WorkflowInstanceStatus.TimedOut, snapshot.Status);
            var expected = CorrelationId.Create($"page-{page}");
            if (!expected.Equals(snapshot.ActiveWaits.SingleOrDefault()?.CorrelationId))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
                continue;
            }
            Assert.Equal(page, await handle.GetStateAsync<int>(ct));
            if (page == (post ? 2 : 4)) break;
            var message = WorkflowInboundEvent<int>.Create(approval, EventId.Create($"approval-{page}"),
                expected, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(handle.InstanceId), page);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(message, ct));
            page++;
        }
        await first.StopAsync(ct);
        using var second = Worker();
        await second.StartAsync(ct);
        var restored = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).GetInstanceAsync(handle.InstanceId, ct);
        var observed = await restored.GetSnapshotAsync(ct);
        if (post)
        {
            var end = observed.StartedAt.AddSeconds(14);
            while (observed.Status == WorkflowInstanceStatus.Waiting && DateTimeOffset.UtcNow < end)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
                observed = await restored.GetSnapshotAsync(ct);
            }
            Assert.Equal(WorkflowInstanceStatus.TimedOut, observed.Status);
            Assert.Empty(observed.ActiveWaits);
            Assert.Equal("WF-DEADLINE-EXCEEDED", observed.Failure?.Code);
        }
        else
        {
            Assert.Equal(CorrelationId.Create("page-4"), Assert.Single(observed.ActiveWaits).CorrelationId);
            Assert.Equal(4, await restored.GetStateAsync<int>(ct));
        }
        await second.StopAsync(ct);
    }

    private sealed class Post : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.NotNull(context.ResumedEvent);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
