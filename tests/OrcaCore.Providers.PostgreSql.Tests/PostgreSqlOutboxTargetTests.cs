using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed class PostgreSqlOutboxTargetStore : DatabaseOutboxTargetStore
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
                select 'outbox ' || to_jsonb(o)::text || ' version=' || o.xmin as line from orcacore_outbox o
                union all select 'episode ' || to_jsonb(e)::text || ' version=' || e.xmin from orcacore_failure_episodes e
                union all select 'receipt ' || to_jsonb(r)::text || ' version=' || r.xmin from orcacore_recovery_receipts r
                union all select 'audit ' || to_jsonb(a)::text || ' version=' || a.xmin from orcacore_recovery_audit a) rows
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

    public override async Task<string> RawAsync(Guid outboxRecordId, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("select to_jsonb(o)::text from orcacore_outbox o where outbox_record_id = $1", connection);
        command.Parameters.Add(new() { Value = outboxRecordId });
        return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
    }

    public override async Task<IReadOnlyList<OutboxFinding>> InventoryAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        // The database itself refuses any write from the documented query.
        await using (var begin = new NpgsqlCommand("begin transaction read only", connection)) await begin.ExecuteNonQueryAsync(token);
        await using var command = new NpgsqlCommand(DocumentedQuery("PostgreSQL"), connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.DoesNotContain("payload", (await reader.GetColumnSchemaAsync(token)).Select(c => c.ColumnName));
        var found = new List<OutboxFinding>();
        while (await reader.ReadAsync(token))
            found.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5)));
        return found;
    }

    // Enum.ToString is what the earlier provider stored, so an undefined value became its number.
    public override Task PlantAsync(Guid outboxRecordId, int state, CancellationToken token) =>
        PlantAsync(outboxRecordId, ((OutboxRecordState)state).ToString(), token);

    public async Task PlantAsync(Guid outboxRecordId, string state, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("update orcacore_outbox set state = $1 where outbox_record_id = $2", connection);
        command.Parameters.Add(new() { Value = state });
        command.Parameters.Add(new() { Value = outboxRecordId });
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
    }

    public override async Task<string> ValuesAsync(CancellationToken token) =>
        Regex.Replace(await EvidenceAsync(token), @" version=\d+$", "", RegexOptions.Multiline);

    public override async Task<DateTimeOffset> NowAsync(CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("select clock_timestamp()", connection);
        return new DateTimeOffset((DateTime)(await command.ExecuteScalarAsync(token))!);
    }

    public override async Task<OutboxRowLock> LockAsync(Guid outboxRecordId, CancellationToken token)
    {
        var holder = new RowLock(new NpgsqlConnection(ConnectionString));
        await holder.TakeAsync(outboxRecordId, token);
        return holder;
    }

    private sealed class RowLock(NpgsqlConnection session) : OutboxRowLock
    {
        internal async Task TakeAsync(Guid id, CancellationToken token)
        {
            await session.OpenAsync(token);
            await using var command = new NpgsqlCommand("begin", session);
            await command.ExecuteNonQueryAsync(token);
            command.CommandText = "select 1 from orcacore_outbox where outbox_record_id = $1 for update";
            command.Parameters.Add(new() { Value = id });
            Assert.NotNull(await command.ExecuteScalarAsync(token));
        }

        public override async Task<bool> HasWaiterAsync(CancellationToken token)
        {
            await using var command = new NpgsqlCommand(
                "select exists (select 1 from pg_locks where not granted and pg_backend_pid() = any(pg_blocking_pids(pid)))", session);
            return await command.ExecuteScalarAsync(token) is true;
        }

        public override ValueTask DisposeAsync() => session.DisposeAsync();
    }
}

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlOutboxTargetTests(PostgreSqlOutboxTargetStore store)
    : DatabaseOutboxTargetCertification(store), IClassFixture<PostgreSqlOutboxTargetStore>
{
    [Fact]
    [Trait("AC", "AC-712")]
    public async Task OrdinarySettlementUsesTheSameTwoCommandsForEveryTarget()
    {
        var token = TestContext.Current.CancellationToken;
        var outbox = store.Host.GetRequiredService<IWorkflowOutboxStore>();
        var row = new OutboxWrite(OutboxRecordId.New(), "round-trip", [7]);
        Assert.True((await store.Host.GetRequiredService<IWorkflowEventStore>().AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = [row]
        }, token)).IsSuccess);
        var claim = Assert.Single(await outbox.ClaimAsync(new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(row.Kind) }, token));

        async Task<string[]> CommandsAsync(OutboxRecordState target, bool applied)
        {
            var commands = new List<string>();
            using var root = new Activity("settlement").Start();
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.TraceId == root.TraceId && activity.GetTagItem("db.query.text") is string text) commands.Add(text);
                }
            };
            ActivitySource.AddActivityListener(listener);
            Assert.Equal(applied, await outbox.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, target, token));
            return [.. commands];
        }

        var refused = await CommandsAsync((OutboxRecordState)999, false);
        Assert.Equal(2, refused.Length);
        Assert.Equal(refused, await CommandsAsync(OutboxRecordState.Dispatched, true));
    }

    // Enum parsing accepts all but the last of these as Claimed.
    public static TheoryData<string, string, string> ClaimedAliases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var shape in new[] { "custom", "untyped", "waiting", "entered" })
            foreach (var raw in new[] { "2", "+2", " Claimed", "Claimed ", "claimed" })
                foreach (var claim in new[] { "live", "expired" }) cases.Add(shape, claim, raw);
        return cases;
    }

    [Theory]
    [Trait("AC", "AC-712")]
    [MemberData(nameof(ClaimedAliases))]
    public Task OnlyTheExactNameIsAClaim(string shape, string claim, string raw) =>
        AssertInertAsync(shape, claim, id => store.PlantAsync(id, raw, TestContext.Current.CancellationToken), -1);

    [Theory]
    [Trait("AC", "AC-712")]
    [InlineData("4")]
    [InlineData("+4")]
    [InlineData(" Poisoned")]
    [InlineData("Unreadable")]
    public Task OnlyTheExactNameIsPoison(string raw) =>
        AssertNotRedrivenAsync(id => store.PlantAsync(id, raw, TestContext.Current.CancellationToken));
}

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlOutboxLegacyTests(PostgreSqlOutboxTargetStore store)
    : OutboxLegacyCertification(store), IClassFixture<PostgreSqlOutboxTargetStore>
{
    // Enum parsing accepts the first four as valid states. None is an exact stored name.
    [Theory]
    [InlineData("1")]
    [InlineData(" Dispatched")]
    [InlineData("Dispatched ")]
    [InlineData("+1")]
    [InlineData("dispatched")]
    [InlineData("Unreadable")]
    [InlineData("")]
    public async Task RawTokenIsNeverProofOfDelivery(string raw)
    {
        var token = TestContext.Current.CancellationToken;
        var row = new OutboxWrite(OutboxRecordId.New(), "invoice-notice", [7]);
        var id = await SeedAsync(WorkflowInstanceStatus.Completed, row);
        await store.PlantAsync(row.OutboxRecordId.Value, raw, token);
        Assert.Equal(raw, Assert.Single(await store.InventoryAsync(token), f => f.RecordKey == row.OutboxRecordId.Value.ToString("D")).RawState);
        await AssertBlockedAsync(id, WorkflowProviderMaintenanceBlocker.PendingOutboxDispatch);
        await DagRunCertification.UnknownNoticeKeepsGroupAsync(store, (id, t) => store.PlantAsync(id, raw, t), true, token);
    }
}
