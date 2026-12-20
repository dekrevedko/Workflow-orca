using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDeadLetterTests
{
    [Fact]
    [Trait("AC", "AC-665")]
    [Trait("AC", "AC-666")]
    [Trait("AC", "AC-667")]
    [Trait("AC", "AC-669")]
    public async Task IndependentDeliveries()
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        IServiceCollection Services() => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public"));
        await DeadLetterCertification.VerifyAsync(Services(), typeof(PostgreSqlDurableProviderOptions), Services);
    }

    [Fact]
    [Trait("AC", "AC-668")]
    [Trait("AC", "AC-670")]
    public async Task Publication()
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await DeadLetterCertification.PublicationAsync(new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions));
    }

    [Fact]
    [Trait("AC", "AC-670")]
    public async Task PurgeRace()
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await DeadLetterRetentionCertification.VerifyAsync(() => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")), true);
    }

    private sealed class Operator : IDeadLetterAuthorization
    {
        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission,
            Guid? episodeId, CancellationToken token) =>
            ValueTask.FromResult<DeadLetterAccess?>(new(store, "recovery-operator", permission));
    }

    [Fact]
    [Trait("AC", "AC-665")]
    [Trait("AC", "AC-668")]
    [Trait("AC", "AC-670")]
    public async Task FailedAuditRollsBackPoisonAndResolutionAcrossIndependentConnections()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        ServiceProvider Host() => new ServiceCollection()
            .AddSingleton<IDeadLetterAuthorization>(new Operator())
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public"))
            .BuildServiceProvider();
        await using var first = Host();
        await using var second = Host();
        var records = first.GetRequiredService<IWorkflowDeadLetterStore>();
        var other = second.GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Empty((await records.QueryAsync(new(), token)).Items);
        Assert.Empty((await other.QueryAsync(new(), token)).Items);
        var inbox = first.GetRequiredService<IWorkflowInboxStore>();
        var projections = first.GetRequiredService<IWorkflowProjectionStore>();
        var maintenance = first.GetRequiredService<IWorkflowProviderMaintenanceStore>();
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var definition = DefinitionId.New();
        var snapshot = new WorkflowProjectionSnapshot
        {
            InstanceId = instance, RootInstanceId = instance, DefinitionId = definition,
            DefinitionVersion = DefinitionVersion.Initial, Status = WorkflowInstanceStatus.Waiting,
            CreatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch
        };
        Task ProjectAsync(WorkflowInstanceStatus status) =>
            projections.ApplyAsync([new(instance, ProjectionOperationKind.UpsertSummary)
                { InstanceSnapshot = snapshot with { Status = status } }], token);
        await ProjectAsync(WorkflowInstanceStatus.Waiting);
        var envelope = new DurableEventEnvelope
        {
            EventId = EventId.Create("pending"), EventName = "paid", EventContractVersion = 1,
            OccurredAt = DateTimeOffset.UnixEpoch.AddTicks(7), CorrelationId = CorrelationId.Create("invoice"),
            Route = new() { Kind = InboxRouteKinds.Direct, InstanceId = instance },
            Payload = [42], PayloadContentType = "application/octet-stream"
        };
        var accepted = await inbox.AcceptAsync(new(envelope, "immutable", DateTimeOffset.UnixEpoch), token);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, accepted.Disposition);

        Assert.Equal(envelope.OccurredAt,
            (await inbox.GetByEventIdAsync(envelope.EventId, token)).Value.Envelope!.OccurredAt);
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        async Task ExecuteAsync(string text, NpgsqlTransaction? transaction = null)
        {
            await using var command = new NpgsqlCommand(text, db, transaction);
            await command.ExecuteNonQueryAsync(token);
        }
        Task PoisonAsync() => inbox.MarkPoisonedAsync(envelope.EventId, InboxRecordState.Received,
            "invalid-payload", "sensitive", token);
        const string fault = "alter table orcacore_recovery_audit add constraint stop_write check(false) not valid";
        const string restore = "alter table orcacore_recovery_audit drop constraint stop_write";
        await ExecuteAsync(fault);
        var failure = await Assert.ThrowsAsync<PostgresException>(PoisonAsync);
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        await ExecuteAsync(restore);
        Assert.Equal(InboxRecordState.Received, (await inbox.GetByEventIdAsync(envelope.EventId, token)).Value.State);
        Assert.Empty((await other.QueryAsync(new(), token)).Items);

        // Hold the episode insert after the provider has staged the poison.
        // Other readers see neither change until the transaction commits.
        await using (var barrier = await db.BeginTransactionAsync(token))
        {
            await ExecuteAsync("lock table orcacore_failure_episodes in share mode", barrier);
            var poison = PoisonAsync();
            await using var blocked = new NpgsqlCommand(
                """
                select exists (select 1 from pg_locks where relation='orcacore_failure_episodes'::regclass
                    and mode='RowExclusiveLock' and not granted)
                """, db, barrier);
            while (await blocked.ExecuteScalarAsync(token) is false)
            {
                if (poison.IsCompleted) await poison;
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
            }
            Assert.Empty((await other.QueryAsync(new(), token)).Items);
            Assert.Equal(InboxRecordState.Received, (await inbox.GetByEventIdAsync(envelope.EventId, token)).Value.State);
            await barrier.CommitAsync(token);
            await poison;
        }
        var episode = Assert.Single((await other.QueryAsync(new(Target: instance.Value), token)).Items);
        Assert.True(episode.ClosureOnly);
        Assert.Null(episode.Detail);
        Assert.Equal("sensitive", (await other.GetAsync(episode.Id, true, token))!.Detail);
        await ProjectAsync(WorkflowInstanceStatus.Completed);
        var retention = new WorkflowProviderMaintenanceRequest(instance, DateTimeOffset.UnixEpoch);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected,
            (await maintenance.ArchiveForMaintenanceAsync(retention, token)).Disposition);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected,
            (await maintenance.PurgeForMaintenanceAsync(retention, token)).Disposition);
        var resolve = new DeadLetterCommand(Guid.CreateVersion7(), episode.Store, episode.Id, episode.DeliveryId,
            episode.Generation, episode.Revision, "external correction");
        await ExecuteAsync(fault);
        await Assert.ThrowsAsync<PostgresException>(() => records.ResolveAsync(resolve, token));
        await ExecuteAsync(restore);
        Assert.Equal(DeadLetterStatus.Open, (await other.GetAsync(episode.Id, false, token))!.Status);
        var results = await Task.WhenAll(records.ResolveAsync(resolve, token), other.ResolveAsync(resolve, token));
        Assert.All(results, result => Assert.Equal(DeadLetterOutcome.Resolved, result.Outcome));
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Purged,
            (await maintenance.PurgeForMaintenanceAsync(retention, token)).Disposition);
        await using var cold = Host();
        var reopened = cold.GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Equal(results[0], await reopened.ResolveAsync(resolve, token));
        Assert.Equal(DeadLetterStatus.Resolved, (await reopened.GetAsync(episode.Id, false, token))!.Status);
        Assert.Equal(InboxRecordState.Poisoned, (await inbox.GetByEventIdAsync(envelope.EventId, token)).Value.State);
        await using var counts = new NpgsqlCommand(
            """
            select (select count(*) from orcacore_recovery_receipts),
                   (select count(*) from orcacore_failure_episodes),
                   (select count(*) from orcacore_recovery_audit where episode_id=@id),
                   (select sum(pg_column_size(e)) from orcacore_failure_episodes e),
                   (select sum(pg_column_size(r)) from orcacore_recovery_receipts r),
                   (select sum(pg_column_size(a)) from orcacore_recovery_audit a where episode_id=@id)
            """, db);
        counts.Parameters.AddWithValue("id", episode.Id);
        await using var rows = await counts.ExecuteReaderAsync(token);
        Assert.True(await rows.ReadAsync(token));
        Assert.Equal(1, rows.GetInt64(0));
        Assert.Equal(1, rows.GetInt64(1));
        Assert.True(rows.GetInt64(2) >= 5);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"One receipt {rows.GetInt64(4)} B, one episode {rows.GetInt64(3)} B, " +
            $"{rows.GetInt64(2)} audited actions {rows.GetInt64(5)} B");
    }
}
