using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class BusyDeadlineAdmissionTests
{
    [Fact]
    public async Task Issue136_BusySegmentRechecksWorkflowDeadlineBeforeNextBody()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        var duration = TimeSpan.FromSeconds(3);
        var monitor = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(id => id).CompleteWithin(duration)
            .While(_ => true, loop => loop.Then<ReadSensor>()).End(s => s.Value).Build();
        var probe = new ReadSensor();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var resolutions = 0;
        var services = new ServiceCollection();
        services.AddTransient(_ =>
        {
            // Cross the deadline after the second step is selected but before
            // permission to enter the body. No timer sweep can rescue this test.
            if (Interlocked.Increment(ref resolutions) == 2)
            {
                prepared.SetResult();
                resume.Wait(token);
            }
            return probe;
        });
        services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(monitor);
        await using var host = services.BuildServiceProvider();
        var provider = host.GetServices<IHostedService>().Single(s =>
            s.GetType().Assembly == typeof(PostgreSqlDurableProviderOptions).Assembly);
        await provider.StartAsync(token);
        try
        {
            var flow = host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(monitor.Reference);
            var start = Task.Run(async () => (await flow.StartOrGetAsync(7, StartIdempotencyKey.Create("monitor"), token))
                .GetHandleOrThrow(), token);
            try
            {
                var first = await probe.First.Task.WaitAsync(token);
                await prepared.Task.WaitAsync(token);
                var handle = await flow.GetInstanceAsync(first, token);
                var snapshot = await handle.GetSnapshotAsync(token);
                Assert.Equal(1, probe.Entries);
                await using var observer = new NpgsqlConnection(db.GetConnectionString());
                await observer.OpenAsync(token);
                await using var due = new NpgsqlCommand("select clock_timestamp() >= @deadline", observer);
                due.Parameters.AddWithValue("deadline", snapshot.StartedAt + duration);
                while (await due.ExecuteScalarAsync(token) is not true)
                    await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            finally { resume.Set(); }

            var result = await start.WaitAsync(token);
            Assert.Equal(1, probe.Entries);
            Assert.Equal(WorkflowInstanceStatus.TimedOut, (await result.GetSnapshotAsync(token)).Status);
        }
        finally { await provider.StopAsync(token); }
    }

    private sealed class ReadSensor : IStep<int>
    {
        public TaskCompletionSource<InstanceId> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Entries;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            First.TrySetResult(context.Execution.WorkflowInstanceId);
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, token);
            return new StepResult.Completed();
        }
    }
}
