using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.PostgreSql.Benchmarks;

[MemoryDiagnoser]
public class InboxContentionBenchmarks
{
    private PostgreSqlContainer? database;
    private ServiceProvider? services;
    private IWorkflowEventStore events = null!;
    private IWorkflowInboxStore inbox = null!;
    private ProviderCommitBatch transition = null!;

    [Params(1, 2, 8)]
    public int Writers { get; set; }

    [GlobalSetup]
    public async Task StartAsync()
    {
        database = new PostgreSqlBuilder("postgres:17.10").Build();
        await database.StartAsync();
        var collection = new ServiceCollection();
        collection.AddOrcaCorePostgreSqlDurableProvider(
            new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public"));
        services = collection.BuildServiceProvider();
        foreach (var initializer in services.GetServices<IHostedService>())
            await initializer.StartAsync(CancellationToken.None);
        events = services.GetRequiredService<IWorkflowEventStore>();
        inbox = services.GetRequiredService<IWorkflowInboxStore>();
    }

    [IterationSetup]
    public void Accept() => AcceptAsync().GetAwaiter().GetResult();

    private async Task AcceptAsync()
    {
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var id = EventId.Create(Guid.CreateVersion7().ToString());
        var envelope = new DurableEventEnvelope
        {
            EventId = id,
            EventName = "bench",
            EventContractVersion = 1,
            CorrelationId = CorrelationId.Create("bench"),
            OccurredAt = DateTimeOffset.UtcNow,
            Route = new DurableEventRouteEnvelope { Kind = "direct", InstanceId = instance }
        };
        var received = new InboxWrite(id, InboxRecordState.Received)
        {
            EnvelopeFingerprint = "bench",
            Envelope = envelope
        };
        var accept = new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(instance),
            ExpectedVersion = StreamVersion.Empty,
            InboxOperations = [received]
        };
        var result = await events.AppendAsync(accept, CancellationToken.None);
        if (result.IsFailure) throw result.Error;
        // No events advance the stream. Only the conditional inbox transition can elect a winner.
        transition = accept with
        {
            InboxOperations = [received with { State = InboxRecordState.Applied, ExpectedState = InboxRecordState.Received }]
        };
    }

    [Benchmark]
    public async Task ApplyConcurrently()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var attempts = Enumerable.Range(0, Writers).Select(async _ =>
            await events.AppendAsync(transition, timeout.Token)).ToArray();
        var results = await Task.WhenAll(attempts);
        if (results.Count(x => x.IsSuccess) != 1 ||
            results.Any(x => x.IsFailure && x.Error is not WorkflowConcurrencyException))
            throw new InvalidOperationException("Expected one successful transition and only concurrency conflicts.");
    }

    [IterationCleanup]
    public void Verify() => VerifyAsync().GetAwaiter().GetResult();

    private async Task VerifyAsync()
    {
        var stored = await inbox.GetByEventIdAsync(transition.InboxOperations.Single().EventId, CancellationToken.None);
        if (!stored.HasValue || stored.Value.State != InboxRecordState.Applied)
            throw new InvalidOperationException("The winning transition was not stored.");
    }

    [GlobalCleanup]
    public async Task StopAsync()
    {
        try { if (services is not null) await services.DisposeAsync(); }
        finally { if (database is not null) await database.DisposeAsync(); }
    }
}
