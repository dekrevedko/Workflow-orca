using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class ClearingCrashExamples
{
    private const string ConnectionVariable = "ORCA_TEST_CLEARING_DATABASE";
    private const string WorkerVariable = "ORCA_TEST_CLEARING_WORKER";
    private static readonly DurableWorkflowDefinition<int, int> Definition =
        Workflow.Durable<int>(DefinitionId.Parse("1d7a33d5-cdb1-45db-84eb-e2ff36291fc7"), DefinitionVersion.Initial)
            .Init<int>(bank => bank)
            .ForEach<ClearingLedger.Slice, ClearingLedger.Slice, int>(
                state => Enumerable.Range(1, ClearingLedger.Slices)
                    .Select(n => new ClearingLedger.Slice(state.Value, n)).ToArray(),
                ForEachOptions.Create(ClearingLedger.Slices, 1), item => item.Item,
                body => body.Then<ClearingLedger.Post>().WithRetry(4, TimeSpan.FromMilliseconds(300))
                    .Return(state => state.Value.Total))
            .WhenAll((_, payments) => payments.Sum(p => p.Result))
            .End(state => state.Value).Build();

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task RecoverInterbankClearingAfterRepeatedCrashes(bool firstStopAfterCommit, int replacementsPerBank)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var connection = database.GetConnectionString();
        await using var data = NpgsqlDataSource.Create(connection);
        var ledger = new ClearingLedger(data, 0, false);
        await ledger.InitializeAsync(token);

        // Each bank operates its own workflow store. Both settle against the same clearing tables.
        await using var setup = data.CreateCommand("CREATE SCHEMA bank1; CREATE SCHEMA bank2;");
        await setup.ExecuteNonQueryAsync(token);

        await RunWaveAsync(connection, 5, firstStopAfterCommit, 1, token);
        await ledger.CheckAsync(firstStopAfterCommit ? 5 : 4, 1, 1, token);
        var original = await ReadInstancesAsync(data, token);

        await RunWaveAsync(connection, 10, !firstStopAfterCommit, replacementsPerBank, token);
        await ledger.CheckAsync(firstStopAfterCommit ? 9 : 10, 2, replacementsPerBank, token);
        await RunWaveAsync(connection, 0, false, replacementsPerBank, token);

        Assert.Equal(original, await ReadInstancesAsync(data, token));
        foreach (var (bank, id) in original)
        {
            using var verifier = HostFor(connection, ledger, bank, 0);
            await verifier.StartAsync(token);
            try
            {
                var workflow = verifier.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                    .GetRequiredHandle(Definition.Reference);
                var instance = await workflow.GetInstanceAsync(id, token);
                Assert.Equal(bank * ClearingLedger.Merchants * ClearingLedger.Slices,
                    await instance.WaitForOutputAsync(token));
                Assert.Equal(WorkflowInstanceStatus.Completed, (await instance.GetSnapshotAsync(token)).Status);
            }
            finally { await verifier.StopAsync(CancellationToken.None); }
        }
        await ledger.CheckAsync(ClearingLedger.Slices, 3, replacementsPerBank, token);
    }

    private static async Task<(int Bank, InstanceId Id)[]> ReadInstancesAsync(
        NpgsqlDataSource data, CancellationToken token)
    {
        await using var query = data.CreateCommand("""
            SELECT idempotency_key, instance_id FROM bank1.orcacore_start_idempotency
            UNION ALL SELECT idempotency_key, instance_id FROM bank2.orcacore_start_idempotency
            ORDER BY idempotency_key
            """);
        await using var reader = await query.ExecuteReaderAsync(token);
        List<(int, InstanceId)> result = [];
        while (await reader.ReadAsync(token))
        {
            var bank = result.Count + 1;
            Assert.Equal($"clearing-{bank}", reader.GetString(0));
            result.Add((bank, InstanceId.Parse(reader.GetGuid(1).ToString())));
        }
        Assert.Equal(2, result.Count);
        return result.ToArray();
    }

    // Model six minutes offline between waves so the previous five-minute claims have expired.
    private sealed class RecoveryClock(int wave) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(6 * wave);
    }

    private static IHost HostFor(string connection, ClearingLedger ledger, int bank, int stopAt)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(ledger);
        builder.Services.AddTransient<ClearingLedger.Post>();
        builder.Services.AddSingleton<TimeProvider>(new RecoveryClock(stopAt switch { 5 => 0, 10 => 1, _ => 2 }));
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, $"bank{bank}"));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("clearing"), Pools = [] }
        }).AddWorkflow(Definition);
        return builder.Build();
    }

    private static Task RunWaveAsync(string connection, int stopAt, bool afterCommit, int perBank, CancellationToken token) =>
        Task.WhenAll(Enumerable.Range(0, 2 * perBank).Select(async index =>
        {
            var bank = index % 2 + 1;
            // Run just the explicit worker entry point in a new process. Never exit the parent test host.
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList =
                {
                    typeof(ClearingCrashExamples).Assembly.Location, "-noAutoReporters",
                    "-explicit", "only", "-method", $"{typeof(ClearingCrashExamples).FullName}.{nameof(ClearingWorker)}"
                }
            };
            start.Environment[ConnectionVariable] = connection;
            start.Environment[WorkerVariable] = $"{bank},{stopAt},{afterCommit}";
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start clearing worker.");
            var stdout = child.StandardOutput.ReadToEndAsync(token);
            var stderr = child.StandardError.ReadToEndAsync(token);
            try
            {
                await child.WaitForExitAsync(token);
                var expected = stopAt == 0 ? 0 : 70 + stopAt;
                Assert.True(child.ExitCode == expected,
                    $"Worker {index} for bank {bank} at slice {stopAt} exited {child.ExitCode}, expected {expected}. {await stdout} {await stderr}");
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync(CancellationToken.None);
                }
            }
        }));

    [Fact(Explicit = true)]
    public async Task ClearingWorker()
    {
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable)
            ?? throw new InvalidOperationException("Run the clearing parent test.");
        var settings = Environment.GetEnvironmentVariable(WorkerVariable)!.Split(',');
        int bank = int.Parse(settings[0]), stopAt = int.Parse(settings[1]);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = budget.Token;
        await using var data = NpgsqlDataSource.Create(connection);
        var ledger = new ClearingLedger(data, stopAt, bool.Parse(settings[2]));
        using var worker = HostFor(connection, ledger, bank, stopAt);
        await worker.StartAsync(token);
        try
        {
            var workflow = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                .GetRequiredHandle(Definition.Reference);
            async Task SettleAsync()
            {
                var instance = stopAt == 5
                    ? (await workflow.StartOrGetAsync(bank, StartIdempotencyKey.Create($"clearing-{bank}"), token))
                        .GetHandleOrThrow()
                    : await workflow.GetInstanceAsync((await ReadInstancesAsync(data, token))[bank - 1].Id, token);
                var output = await instance.WaitForOutputAsync(token);
                Assert.Equal(bank * ClearingLedger.Merchants * ClearingLedger.Slices, output);
            }
            var settlement = SettleAsync();
            if (stopAt != 0)
            {
                var paused = ledger.WaitForBothAsync("paused", stopAt, token);
                if (await Task.WhenAny(paused, settlement) == settlement)
                {
                    await settlement;
                    throw new InvalidOperationException($"Batch finished before the stop at slice {stopAt}.");
                }
                await paused;
                Environment.Exit(70 + stopAt);
            }
            await settlement;
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}
