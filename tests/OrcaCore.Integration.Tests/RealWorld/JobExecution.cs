using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Examples.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

internal sealed class JobExecution(JobDatabase database, SqlJob job, string verificationSql)
{
    private sealed class InterruptedStore(NpgsqlDataSource data, SqlJob spec) : JobStore(data, spec)
    {
        public int BeforeCommit;
        public int AfterCommit;

        protected override async Task CommitAsync(NpgsqlTransaction transaction, Slice slice, CancellationToken token)
        {
            if (slice.Number == 0 && Interlocked.Exchange(ref BeforeCommit, 1) == 0)
                throw new IOException("Simulated disconnect before commit.");

            await base.CommitAsync(transaction, slice, token);
            if (slice.Number == 0 && Interlocked.Exchange(ref AfterCommit, 1) == 0)
                throw new IOException("Simulated lost commit acknowledgement.");
        }
    }

    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var seed = database.Data.CreateCommand(job.Seed);
        await seed.ExecuteNonQueryAsync(token);
        var store = new InterruptedStore(database.Data, job);
        using var host = database.Worker(store);
        await host.StartAsync(token);
        try
        {
            var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(store.Definition.Reference);
            var slices = job.Slices();
            async Task<int> Submit(string key)
            {
                var start = await handle.StartOrGetAsync(slices, StartIdempotencyKey.Create($"{job.Batch}-{key}"), token);
                var accepted = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(start);
                Assert.False(accepted.WasExisting);
                return await accepted.Handle.WaitForOutputAsync(token);
            }

            // Two schedulers submit the same import under distinct start keys.
            var winners = await Task.WhenAll(Submit("scheduler"), Submit("operator"));
            Assert.Equal(slices.Length, winners.Sum());
            await Verify("competing starts");
            Assert.Equal(0, await Submit("rerun"));
            await Verify("rerun");

            async Task Verify(string pass)
            {
                Assert.Equal(1, store.BeforeCommit);
                Assert.Equal(1, store.AfterCommit);
                await using var receipts = database.Data.CreateCommand("SELECT count(*) FROM job_receipt WHERE batch = $1");
                receipts.Parameters.AddWithValue(job.Batch);
                Assert.Equal((long)slices.Length, await receipts.ExecuteScalarAsync(token));
                await using var verify = database.Data.CreateCommand(verificationSql);
                Assert.True((bool)(await verify.ExecuteScalarAsync(token))!, $"{job.Batch} failed after {pass}.");
            }
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
