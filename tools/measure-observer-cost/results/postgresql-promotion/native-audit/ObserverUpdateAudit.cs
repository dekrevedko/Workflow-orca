using System.Data.Common;
using System.Text.Json;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ObserverUpdateAudit
{
    public sealed record Counts(long Statements, long Affected, long Changed);
    private sealed record Observation(string Operation, Counts Counts);
    private readonly DbConnection connection;
    private readonly string table;
    private readonly bool postgres;
    private readonly List<Observation> observations = [];

    private ObserverUpdateAudit(DbConnection connection, string table, bool postgres)
    {
        this.connection = connection;
        this.table = table;
        this.postgres = postgres;
    }

    public static async Task<ObserverUpdateAudit> InstallAsync(DbConnection connection, string qualifiedPrefix,
        bool postgres, CancellationToken token)
    {
        await connection.OpenAsync(token);
        var audit = new ObserverUpdateAudit(connection, qualifiedPrefix + "observer_bench_counts", postgres);
        var subscriptions = qualifiedPrefix + "dag_run_subscriptions";
        async Task Execute(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(token);
        }
        await Execute($"CREATE TABLE {audit.table} (commands bigint NOT NULL, affected bigint NOT NULL, changed bigint NOT NULL)");
        await Execute($"INSERT INTO {audit.table} VALUES (0,0,0)");
        var prior = postgres ? "old_rows" : "deleted";
        var current = postgres ? "new_rows" : "inserted";
        var count = postgres ? "count(*)" : "count_big(*)";
        var tally = $"""
            UPDATE {audit.table} SET commands = commands + 1,
                affected = affected + (SELECT {count} FROM {current}),
                changed = changed + (SELECT {count} FROM {current} n FULL OUTER JOIN {prior} o
                    ON n.subscription_id = o.subscription_id
                    WHERE n.subscription_id IS NULL OR o.subscription_id IS NULL
                       OR n.run_id <> o.run_id OR n.recipient_host_id <> o.recipient_host_id
                       OR n.after_version <> o.after_version OR n.lease_expires_at <> o.lease_expires_at)
            """;
        if (postgres)
        {
            await Execute($"CREATE FUNCTION {qualifiedPrefix}observer_count_update() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN {tally}; RETURN NULL; END; $$");
            await Execute($"CREATE TRIGGER observer_count_update AFTER UPDATE ON {subscriptions} REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION {qualifiedPrefix}observer_count_update()");
        }
        else
        {
            await Execute($"CREATE TRIGGER {qualifiedPrefix}observer_count_update ON {subscriptions} AFTER UPDATE AS BEGIN SET NOCOUNT ON; {tally}; END");
        }
        Assert.Equal(new Counts(0, 0, 0), await audit.ReadAsync(token));
        return audit;
    }

    public async Task<Counts> ReadAsync(CancellationToken token)
    {
        await using var query = connection.CreateCommand();
        query.CommandText = $"SELECT commands, affected, changed FROM {table}";
        await using var reader = await query.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        var result = new Counts(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        Assert.False(await reader.ReadAsync(token));
        return result;
    }

    public async Task CheckAsync(string operation, int population, Counts before, CancellationToken token)
    {
        var after = await ReadAsync(token);
        var difference = new Counts(after.Statements - before.Statements,
            after.Affected - before.Affected, after.Changed - before.Changed);
        var changed = operation == "expiryRenewal" ? 1 : 0;
        var expected = operation == "recipientClaimAndRead" ? 0 : postgres ? changed : population;
        Assert.Equal(new Counts(expected, expected, changed), difference);
        observations.Add(new Observation(operation, difference));
    }

    public Task EmitAsync(int observers, bool drainPeers, bool terminal, CancellationToken token)
    {
        var row = new { provider = postgres ? "PostgreSql" : "SqlServer", observers, drainPeers, terminal, observations };
        var path = Environment.GetEnvironmentVariable("OBS_NATIVE_COUNTS") ?? throw new InvalidOperationException("Missing audit file");
        return File.AppendAllTextAsync(path, JsonSerializer.Serialize(row) + Environment.NewLine, token);
    }
}
