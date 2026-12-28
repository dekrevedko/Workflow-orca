using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;

namespace OrcaCore.Examples.PostgreSql;

// This integration owns every effect of one posting. Never certify an unrelated send
// or an uncertain commit from an exception, elapsed time or a missing receipt.
public static class ProtectedBank
{
    private static readonly ResourcePoolName Ledger = ResourcePoolName.Create("settlement-lane");
    private static readonly ResourcePoolName Signer = ResourcePoolName.Create("signing-lane");

    public sealed record Posting(int Id, int Account, int Cents, int Applied = 0);
    public sealed record Report(string Schema, int Receipts, int Rollbacks, int Reserved, int Queued);

    private sealed class RollbackReader(NpgsqlDataSource data) : IProtectedEffectReader
    {
        public ProtectedEffectIssuer Issuer { get; } = new("sample.bank", 1, "sql-only-v1");

        public async ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken token)
        {
            if (!query.Failed || query.Submission is not null) return null;
            await using var lookup = data.CreateCommand("SELECT proof FROM bank_rollback WHERE correlation=$1");
            lookup.Parameters.AddWithValue(query.Correlation);
            if (await lookup.ExecuteScalarAsync(token) is not Guid proof) return null;
            return new(Issuer, query.Correlation, query.OccurrenceDigest, ProtectedEffectVerdict.RolledBack,
                proof.ToString("N"), $"bank_rollback/{proof:N}");
        }
    }

    private sealed class Post(NpgsqlDataSource data) : IStep<Posting>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Posting> context, CancellationToken token)
        {
            var posting = context.State;
            var lease = context.ResourceLease ?? throw new InvalidOperationException("Both tickets are required.");
            var correlation = ProtectedEffectQuery.CurrentCorrelation;
            await using var connection = await data.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using var receipt = new NpgsqlCommand("""
                INSERT INTO bank_receipt (operation, posting, protection, account, cents)
                VALUES ($1,$2,$3,$4,$5) ON CONFLICT (operation) DO NOTHING
                """, connection, transaction);
            receipt.Parameters.AddWithValue(context.Execution.OperationId.Value);
            receipt.Parameters.AddWithValue(posting.Id);
            receipt.Parameters.AddWithValue(lease.ProtectionToken.Value);
            receipt.Parameters.AddWithValue(posting.Account);
            receipt.Parameters.AddWithValue(posting.Cents);
            if (await receipt.ExecuteNonQueryAsync(token) == 1)
            {
                await using var update = new NpgsqlCommand(
                    "UPDATE bank_account SET balance=balance+$2 WHERE account=$1", connection, transaction);
                update.Parameters.AddWithValue(posting.Account);
                update.Parameters.AddWithValue(posting.Cents);
                if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Account missing.");

                if (posting.Id % 9 == 0 && context.Execution.AttemptNumber == 1)
                {
                    // A real statement failure after both writes, before COMMIT.
                    await using var fault = new NpgsqlCommand("SELECT 1/0", connection, transaction);
                    try { await fault.ExecuteNonQueryAsync(token); }
                    catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DivisionByZero)
                    {
                        await transaction.RollbackAsync(token);
                        // Reuse the connection after rollback. This independent insert must
                        // be durable before a reader can report a verified disposition.
                        await using var proof = new NpgsqlCommand(
                            "INSERT INTO bank_rollback (correlation, posting) VALUES ($1,$2)", connection);
                        proof.Parameters.AddWithValue(correlation);
                        proof.Parameters.AddWithValue(posting.Id);
                        await proof.ExecuteNonQueryAsync(token);
                        throw;
                    }
                }
                else if (posting.Id % 9 != 0)
                {
                    await using var hold = new NpgsqlCommand("SELECT pg_sleep($1)", connection, transaction);
                    hold.Parameters.AddWithValue(posting.Id % 5 == 0 ? 2.1 : 0.2);
                    await hold.ExecuteNonQueryAsync(token);
                }
            }
            await transaction.CommitAsync(token);
            context.ReplaceState(posting with { Applied = 1 });
            return new StepResult.Completed();
        }
    }

    public static async Task<Report> RunAsync(string connectionString, CancellationToken token)
    {
        var schema = $"sample_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
        await using var data = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var setup = data.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE bank_account (account int PRIMARY KEY, balance int NOT NULL);
            INSERT INTO bank_account SELECT n,0 FROM generate_series(1,8) n;
            CREATE TABLE bank_receipt (operation text PRIMARY KEY, posting int UNIQUE NOT NULL,
                protection text UNIQUE NOT NULL, account int NOT NULL REFERENCES bank_account, cents int NOT NULL);
            CREATE TABLE bank_rollback (correlation uuid PRIMARY KEY, posting int UNIQUE NOT NULL,
                proof uuid UNIQUE NOT NULL DEFAULT gen_random_uuid());
            """);
        await setup.ExecuteNonQueryAsync(token);

        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Ledger), ResourceLeaseRequirement.Require(Signer));
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(p => p)
            .AcquireResources(request, scope => scope.Then<Post>().WithRetry(3))
            .End(s => s.Value.Applied).Build();
        IHost Worker()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            var reader = new RollbackReader(data);
            builder.Services.AddSingleton(data).AddTransient<Post>()
                .AddSingleton(new ProtectedEffectPolicy(typeof(Post), reader.Issuer))
                .AddSingleton<IProtectedEffectReader>(reader);
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(settings.ConnectionString, schema));
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("bank"),
                    Pools = [DurableResourcePoolDefinition.Create(Ledger, 4, TimeSpan.FromMinutes(10)),
                             DurableResourcePoolDefinition.Create(Signer, 4, TimeSpan.FromMinutes(10))]
                }
            }).AddWorkflow(definition);
            return builder.Build();
        }

        using var first = Worker();
        using var second = Worker();
        using var third = Worker();
        IHost[] workers = [first, second, third];
        var postings = Enumerable.Range(0, 64).Select(i => new Posting(i, i % 8 + 1, i * 5 + 25)).ToArray();
        try
        {
            foreach (var host in workers) await host.StartAsync(token);
            foreach (var wave in postings.Chunk(16))
            {
                await Task.WhenAll(wave.Select(async p =>
                {
                    var workflow = workers[p.Id % workers.Length].Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                        .GetRequiredHandle(definition.Reference);
                    var start = await workflow.StartOrGetAsync(p, StartIdempotencyKey.Create($"posting-{p.Id}"), token);
                    if (await start.GetHandleOrThrow().WaitForOutputAsync(token) != 1)
                        throw new InvalidOperationException($"Posting {p.Id} failed.");
                }));
            }
            var pools = await third.Services.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(token);
            await using var totals = data.CreateCommand("""
                SELECT (SELECT count(*)::int FROM bank_receipt),
                       (SELECT count(*)::int FROM bank_rollback),
                       ARRAY(SELECT balance FROM bank_account ORDER BY account)
                """);
            await using var row = await totals.ExecuteReaderAsync(token);
            await row.ReadAsync(token);
            var result = new Report(schema, row.GetInt32(0), row.GetInt32(1),
                pools.Sum(p => p.ReservedUnits), pools.Sum(p => p.QueuedRequestCount));
            var expected = postings.GroupBy(p => p.Account).OrderBy(g => g.Key).Select(g => g.Sum(p => p.Cents));
            if (result is not { Receipts: 64, Rollbacks: 8, Reserved: 0, Queued: 0 } || pools.Count != 2 ||
                !expected.SequenceEqual(row.GetFieldValue<int[]>(2)))
                throw new InvalidOperationException($"Bank reconciliation failed. {result}");
            return result;
        }
        finally
        {
            foreach (var host in workers) await host.StopAsync(CancellationToken.None);
        }
    }
}
