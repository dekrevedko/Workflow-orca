using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class ClearingCrashTests
{
    private const string ConnectionVariable = "ORCA_TEST_CLEARING_DATABASE";
    private const string WorkerVariable = "ORCA_TEST_CLEARING_WORKER";
    public enum Interruption { InFlight, ExpiredInFlight, RetryDelay, ExpiredRetry, ExhaustedRetry, WorkflowDeadline }
    public sealed record Settlement(int Bank, int Acknowledged = 0, string Failures = "");

    private static DurableWorkflowDefinition<int, Settlement> BuildDefinition(Interruption scenario)
    {
        var exhausted = scenario == Interruption.ExhaustedRetry;
        var root = Workflow.Durable<Settlement>(DefinitionId.Parse("1d7a33d5-cdb1-45db-84eb-e2ff36291fc7"), DefinitionVersion.Initial)
            .Init<int>(bank => new Settlement(bank));
        if (scenario == Interruption.WorkflowDeadline) root.CompleteWithin(TimeSpan.FromMinutes(9));
        var batch = root
            .ForEach<ClearingLedger.Slice, ClearingLedger.Slice, int>(
                state => Enumerable.Range(1, ClearingLedger.Slices)
                    .Select(n => new ClearingLedger.Slice(state.Value.Bank, n)).ToArray(),
                ForEachOptions.Create(ClearingLedger.Slices, 1), item => item.Item,
                body =>
                {
                    var backoff = ClearingLedger.StopsDuringBackoff(scenario)
                        ? TimeSpan.FromSeconds(4) : TimeSpan.FromMilliseconds(300);
                    body.Then<ClearingLedger.Post>().WithRetry(exhausted ? 2 : 4, backoff);
                    if (scenario != Interruption.InFlight)
                        body.WithStepTimeout(TimeSpan.FromMinutes(
                            scenario is Interruption.RetryDelay or Interruption.WorkflowDeadline ? 15 : 1));
                    body.Return(state => state.Value.Total);
                });
        var joined = exhausted
            ? batch.WhenAllOutcomes((state, outcomes) => state.Value with
            {
                Acknowledged = outcomes.OfType<ForEachItemOutcome<int>.Succeeded>().Sum(p => p.Result),
                Failures = string.Join(",", outcomes.OfType<ForEachItemOutcome<int>.Failed>()
                    .Select(f => $"{f.Index + 1}={f.Failure.Code}@{(f.Failure.Occurrence as FailureOccurrence.Item)?.Index}"))
            })
            : batch.WhenAll((state, payments) => state.Value with { Acknowledged = payments.Sum(p => p.Result) });
        return joined.End(state => state.Value).Build();
    }

    private static Settlement Expected(int bank, Interruption scenario) =>
        scenario == Interruption.ExhaustedRetry
            ? new Settlement(bank, bank * ClearingLedger.Merchants * (ClearingLedger.Slices - 2),
                "5=WF-STEP-TIMEOUT@4,10=WF-STEP-TIMEOUT@9")
            : new Settlement(bank, bank * ClearingLedger.Merchants * ClearingLedger.Slices);

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public Task RecoverInterbankClearingAfterRepeatedCrashes(bool firstStopAfterCommit, int replacementsPerBank) =>
        RunAsync(firstStopAfterCommit, replacementsPerBank, Interruption.InFlight);

    [Theory]
    [InlineData(Interruption.ExpiredInFlight, false)]
    [InlineData(Interruption.RetryDelay, true)]
    [InlineData(Interruption.ExpiredRetry, false)]
    [InlineData(Interruption.ExhaustedRetry, true)]
    [InlineData(Interruption.WorkflowDeadline, false)]
    public Task RecoverClearingAcrossAttemptDeadlines(Interruption scenario, bool firstStopAfterCommit) =>
        RunAsync(firstStopAfterCommit, 2, scenario);

    private static async Task RunAsync(bool firstStopAfterCommit, int replacementsPerBank, Interruption scenario)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        var token = budget.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var connection = database.GetConnectionString();
        await using var data = NpgsqlDataSource.Create(connection);
        var ledger = new ClearingLedger(data, 0, false, scenario);
        var definition = BuildDefinition(scenario);
        await ledger.InitializeAsync(token);

        // Each bank operates its own workflow store. Both settle against the same clearing tables.
        await using var setup = data.CreateCommand("CREATE SCHEMA bank1; CREATE SCHEMA bank2;");
        await setup.ExecuteNonQueryAsync(token);

        await RunWaveAsync(connection, 5, firstStopAfterCommit, 1, scenario, token);
        await ledger.CheckAsync(firstStopAfterCommit ? 5 : 4, 1, 1, token);
        var original = await ReadInstancesAsync(data, token);

        await RunWaveAsync(connection, 10, !firstStopAfterCommit, replacementsPerBank, scenario, token);
        await ledger.CheckAsync(firstStopAfterCommit ? 9 : 10, 2, replacementsPerBank, token);
        await RunWaveAsync(connection, 0, false, replacementsPerBank, scenario, token);

        Assert.Equal(original, await ReadInstancesAsync(data, token));
        foreach (var (bank, id) in original)
        {
            using var verifier = HostFor(connection, ledger, bank, 0, definition);
            await verifier.StartAsync(token);
            try
            {
                var workflow = verifier.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                    .GetRequiredHandle(definition.Reference);
                var instance = await workflow.GetInstanceAsync(id, token);
                await CheckTerminalAsync(instance, scenario, bank, token);
            }
            finally { await verifier.StopAsync(CancellationToken.None); }
        }
        if (scenario == Interruption.WorkflowDeadline)
        {
            await ledger.CheckAsync(10, 2, replacementsPerBank, token);
            await using var calls = data.CreateCommand("SELECT count(*) FROM clearing_call WHERE wave_stop=0");
            Assert.Equal(0L, (long)(await calls.ExecuteScalarAsync(token))!);
        }
        else await ledger.CheckAsync(ClearingLedger.Slices, 3, replacementsPerBank, token);
    }

    private static async Task CheckTerminalAsync(WorkflowInstanceHandle<Settlement> instance,
        Interruption scenario, int bank, CancellationToken token)
    {
        if (scenario == Interruption.WorkflowDeadline)
        {
            var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(
                () => instance.WaitForOutputAsync(token).AsTask());
            Assert.Equal(WorkflowInstanceStatus.TimedOut, unavailable.Status);
            Assert.Equal("WF-DEADLINE-EXCEEDED", unavailable.Failure?.Code);
            var snapshot = await instance.GetSnapshotAsync(token);
            Assert.Equal(WorkflowInstanceStatus.TimedOut, snapshot.Status);
            Assert.Equal("WF-DEADLINE-EXCEEDED", snapshot.Failure?.Code);
            return;
        }

        var expected = Expected(bank, scenario);
        Assert.Equal(expected, await instance.WaitForOutputAsync(token));
        Assert.Equal(expected, await instance.GetStateAsync<Settlement>(token));
        var completed = await instance.GetSnapshotAsync(token);
        Assert.Equal(WorkflowInstanceStatus.Completed, completed.Status);
        Assert.Null(completed.Failure);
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

    private static IHost HostFor(string connection, ClearingLedger ledger, int bank, int stopAt,
        DurableWorkflowDefinition<int, Settlement> definition)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(ledger);
        builder.Services.AddTransient<ClearingLedger.Post>();
        var clock = new RecoveryClock(stopAt switch { 5 => 0, 10 => 1, _ => 2 });
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, $"bank{bank}"));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("clearing"), Pools = [] }
        }).AddWorkflow(definition);
        var host = builder.Build();
        // Simulate the same offline interval for the provider's ownership leases as for workflow deadlines.
        ProviderCertification.OutcomeProviderClock.Set(host.Services.GetRequiredService<IWorkflowEventStore>(), clock.GetUtcNow);
        return host;
    }

    private static Task RunWaveAsync(string connection, int stopAt, bool afterCommit, int perBank,
        Interruption scenario, CancellationToken token) =>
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
                    typeof(ClearingCrashTests).Assembly.Location, "-noAutoReporters",
                    "-explicit", "only", "-method", $"{typeof(ClearingCrashTests).FullName}.{nameof(ClearingWorker)}"
                }
            };
            start.Environment[ConnectionVariable] = connection;
            start.Environment[WorkerVariable] = $"{bank},{stopAt},{afterCommit},{scenario}";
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
        var scenario = Enum.Parse<Interruption>(settings[3]);
        var definition = BuildDefinition(scenario);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var token = budget.Token;
        await using var data = NpgsqlDataSource.Create(connection);
        var ledger = new ClearingLedger(data, stopAt, bool.Parse(settings[2]), scenario);
        using var worker = HostFor(connection, ledger, bank, stopAt, definition);
        await worker.StartAsync(token);
        try
        {
            var workflow = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                .GetRequiredHandle(definition.Reference);
            async Task SettleAsync()
            {
                var instance = stopAt == 5
                    ? (await workflow.StartOrGetAsync(bank, StartIdempotencyKey.Create($"clearing-{bank}"), token))
                        .GetHandleOrThrow()
                    : await workflow.GetInstanceAsync((await ReadInstancesAsync(data, token))[bank - 1].Id, token);
                await CheckTerminalAsync(instance, scenario, bank, token);
            }
            var settlement = SettleAsync();
            if (stopAt != 0)
            {
                var paused = ledger.WaitForCrashPointAsync(worker.Services.GetRequiredService<TimeProvider>(), token);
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
