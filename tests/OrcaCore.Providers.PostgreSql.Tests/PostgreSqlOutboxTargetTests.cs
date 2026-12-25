using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed class PostgreSqlOutboxTargetStore : OutboxTargetStore
{
    private readonly PostgreSqlContainer database = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => database.GetConnectionString();

    protected override Task StartAsync(CancellationToken token) => database.StartAsync(token);

    protected override ValueTask StopAsync() => database.DisposeAsync();

    protected override IServiceCollection Services() =>
        new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(ConnectionString, "public"));

    // The row version exposes a write even when it stores the original values again.
    public override async Task<string> EvidenceAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            """
            select string_agg(line, E'\n' order by line) from (
                select 'outbox ' || o.xmin || ' ' || to_jsonb(o)::text as line from orcacore_outbox o
                union all select 'episode ' || e.xmin || ' ' || to_jsonb(e)::text from orcacore_failure_episodes e
                union all select 'receipt ' || r.xmin || ' ' || to_jsonb(r)::text from orcacore_recovery_receipts r
                union all select 'audit ' || a.xmin || ' ' || to_jsonb(a)::text from orcacore_recovery_audit a) rows
            """, connection);
        return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
    }

    public override async Task<string> OtherRowsAsync(Guid outboxRecordId, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand(
            """
            select string_agg(o.xmin || ' ' || to_jsonb(o)::text, E'\n' order by o.outbox_record_id)
            from orcacore_outbox o where o.outbox_record_id <> $1
            """, connection);
        command.Parameters.Add(new() { Value = outboxRecordId });
        return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
    }
}

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlOutboxTargetTests(PostgreSqlOutboxTargetStore store)
    : OutboxTargetCertification(store), IClassFixture<PostgreSqlOutboxTargetStore>;
