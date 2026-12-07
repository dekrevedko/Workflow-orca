using System.Text.RegularExpressions;
using System.Text.Json;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderInitializationFaultCertification;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlInitializationFaultTests
{
    private const string ReviewedDigest = "09b689c3886cfebc4be682c404f27104721eda4a893e0bb65e64146e61f8f000";
    [Fact]
    public async Task AlteredMigrationDigest_PreventsReadinessAndPreservesAdmittedWork()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2)); var token = deadline.Token;
        await using var database = Database(); await database.StartAsync(token);
        var connectionString = database.GetConnectionString();
        var expected = Assert.Single(PostgreSqlWorkflowStoreMigrations.All);
        Assert.Equal("001_initial", expected.MigrationId);
        Assert.Equal(ReviewedDigest, expected.ContentHash);
        async Task<SortedDictionary<string, string[]>> Frame()
        {
            await using var connection = new NpgsqlConnection(connectionString);
            return await ProviderNativeFaultCertification.FrameAsync(connection, "public", false, token);
        }
        async Task Digest(string value, CancellationToken cancellation)
        {
            await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(cancellation);
            await using var command = new NpgsqlCommand("update orcacore_schema_migrations set content_hash=@value where migration_id='001_initial'", connection);
            command.Parameters.AddWithValue("value", value); Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellation));
        }
        async Task SeedControl(OrcaCore.Abstractions.Providers.OutboxWrite write)
        {
            await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            try
            {
                await using var delete = new NpgsqlCommand("delete from orcacore_outbox where outbox_record_id=@id and kind='continue'", connection, transaction);
                delete.Parameters.AddWithValue("id", write.OutboxRecordId.Value); Assert.Equal(1, await delete.ExecuteNonQueryAsync(token));
                var missing = await ProviderNativeFaultCertification.FrameAsync(connection, "public", false, token);
                var error = Record.Exception(() => AssertPendingSeed(missing, write, false));
                Assert.NotNull(error); Assert.Contains("[P03.EligibleSeed]", error.Message, StringComparison.Ordinal);
            }
            finally { using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await transaction.RollbackAsync(cleanup.Token); }
            AssertPendingSeed(await Frame(), write, false);
        }
        await BadDigestAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(connectionString, "public")),
            Frame, Digest, SeedControl, expected.ContentHash,
            "Applied migration '001_initial' content has changed; reset the unreleased provider database or add a new migration id.", false, token);
    }

    [Theory]
    [InlineData("JournalCreation")]
    [InlineData("UnappliedMigration")]
    public async Task CompetingFreshHosts_LeaveCompleteSchemaAndSupportColdRetry(string schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2)); var token = deadline.Token;
        await using var database = Database(); await database.StartAsync(token);
        await using var controller = new NpgsqlConnection(database.GetConnectionString()); await controller.OpenAsync(token);
        var schema = "p03_target"; var reference = "p03_reference";
        var tags = new[] { "p03-a-" + Guid.NewGuid().ToString("N"), "p03-b-" + Guid.NewGuid().ToString("N") };
        var key = Random.Shared.Next(1, int.MaxValue);
        async Task<object?> Sql(string sql, CancellationToken? cancellation = null)
        { await using var command = new NpgsqlCommand(sql, controller); return await command.ExecuteScalarAsync(cancellation ?? token); }
        await Sql($"create schema {schema}; create schema {reference}; create schema p03_fixture;");
        var namespaceId = Convert.ToInt64(await Sql($"select oid::bigint from pg_namespace where nspname='{schema}'"));
        var holder = Convert.ToInt32(await Sql("select pg_backend_pid()"));
        await Sql($"select pg_advisory_lock({key})");
        var selected = schedule == "JournalCreation" ? "orcacore_schema_migrations" : "orcacore_events";
        await Sql($"""
            create function p03_fixture.gate() returns event_trigger language plpgsql as $$ begin
              if current_setting('application_name') in ('{tags[0]}','{tags[1]}')
                and tg_tag='CREATE TABLE' and position('{selected}' in current_query())>0
                and coalesce(current_setting('p03.seen',true),'')<>'yes' then
                perform set_config('p03.seen','yes',true);
                perform pg_advisory_xact_lock_shared({key});
              end if;
            end $$;
            create event trigger p03_gate on ddl_command_start execute function p03_fixture.gate();
            """);
        string Connection(string tag) => new NpgsqlConnectionStringBuilder(database.GetConnectionString())
            { SearchPath = schema, ApplicationName = tag, Pooling = false, IncludeErrorDetail = true }.ConnectionString;
        await using var first = new HostRoot(s => s.AddOrcaCorePostgreSqlDurableProvider(new(Connection(tags[0]), schema)));
        await using var second = new HostRoot(s => s.AddOrcaCorePostgreSqlDurableProvider(new(Connection(tags[1]), schema)));
        Task<Exception?>? a = null; Task<Exception?>? b = null;
        var held = true;
        string[] samples = [];
        try
        {
            a = Record.ExceptionAsync(() => first.StartAsync(token)).AsTask();
            await WaitFor(1);
            b = Record.ExceptionAsync(() => second.StartAsync(token)).AsTask();
            samples = await WaitFor(2);
            Assert.Equal(2, samples.Length);
            var parsed = samples.Select(r => JsonSerializer.Deserialize<JsonElement>(r)).ToArray();
            Assert.Equal(tags.Order(), parsed.Select(r => r.GetProperty("application_name").GetString()).Order());
            Assert.Equal(2, parsed.Select(r => r.GetProperty("pid").GetInt32()).Distinct().Count());
            Assert.Equal(2, parsed.Select(r => r.GetProperty("virtualtransaction").GetString()).Distinct().Count());
            Assert.All(parsed, r =>
            {
                Assert.NotEqual(holder, r.GetProperty("pid").GetInt32());
                Assert.False(string.IsNullOrEmpty(r.GetProperty("virtualtransaction").GetString()));
                Assert.False(string.IsNullOrEmpty(r.GetProperty("xact_start").GetString()));
                Assert.Contains("create table if not exists " + selected, r.GetProperty("query").GetString()!, StringComparison.OrdinalIgnoreCase);
            });
            var tables = await RowsAsync(controller, "select tablename from pg_tables where schemaname=@schema", schema, token);
            if (schedule == "JournalCreation") Assert.Empty(tables);
            else
            {
                Assert.Single(tables); Assert.Contains("orcacore_schema_migrations", tables[0], StringComparison.Ordinal);
                Assert.Equal(0L, await Sql($"select count(*) from {schema}.orcacore_schema_migrations"));
            }
            await Sql($"select pg_advisory_unlock({key})"); held = false;
            var outcomes = await Task.WhenAll(a, b);
            Assert.True(outcomes.Any(e => e is null), "At least one actual first initialization must succeed.");
            var logs = await database.GetLogsAsync(ct: token);
            var readiness = new[] { first.Ready, second.Ready };
            var nativeErrors = outcomes.Select((e, i) => Describe(e, tags[i], namespaceId, logs.Stderr + logs.Stdout, readiness[i])).ToArray();
            for (var i = 0; i < outcomes.Length; i++)
            {
                Assert.Equal(outcomes[i] is null, readiness[i]);
                if (outcomes[i] is not null) AssertAllowedLoser(outcomes[i]!, tags[i], namespaceId, logs.Stderr + logs.Stdout);
            }
            // Both actual starts are joined and roots stopped before the cold retry/reference hosts.
            await first.DisposeAsync(); await second.DisposeAsync();
            await using (var healthy = new HostRoot(s => s.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), reference))))
                await healthy.StartAsync(token);
            var actual = await Catalog(controller, schema, token);
            var expected = await Catalog(controller, reference, token);
            AssertDeclarations(actual);
            SchemaEqual(expected, actual);
            await SchemaControl(controller, schema, expected, token);
            var journal = await RowsAsync(controller, "select migration_id,content_hash from p03_target.orcacore_schema_migrations", schema, token);
            var migration = JsonSerializer.Deserialize<JsonElement>(Assert.Single(journal));
            Assert.Equal("001_initial", migration.GetProperty("migration_id").GetString());
            Assert.Equal(ReviewedDigest, migration.GetProperty("content_hash").GetString());
            var cold = await ColdUsableAsync(s => s.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), schema)), token);
            Emit(new { provider = "PostgreSql", schedule, holder, namespaceId, samples, nativeErrors, journal, schema = actual,
                reference = expected, cold, startsJoined = true, schemaControl = "required index absent rejected, restored accepted" });
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { if (held) await Sql($"select pg_advisory_unlock({key})", cleanup.Token); }
            finally { try { if (a is not null) await a; } finally { if (b is not null) await b; } }
        }
        async Task<string[]> WaitFor(int count)
        {
            while (true)
            {
                var rows = await RowsAsync(controller, $"""
                    select a.pid,a.application_name,a.query,a.xact_start::text,a.wait_event,
                      l.virtualtransaction,pg_blocking_pids(a.pid)::text blockers
                    from pg_stat_activity a join pg_locks l on l.pid=a.pid and l.locktype='advisory' and not l.granted
                    where a.application_name in ('{tags[0]}','{tags[1]}') and a.wait_event='advisory'
                      and l.mode='ShareLock' and l.objid={key} and {holder}=any(pg_blocking_pids(a.pid))
                    """, schema, token);
                if (rows.Length == count) return rows;
                if (a?.IsCompleted == true || b?.IsCompleted == true) throw new InvalidOperationException("P03 initializer completed before its required native barrier.");
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
        }
    }

    private static PostgreSqlContainer Database() => new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore").WithUsername("orcacore").WithPassword("orcacore")
        .WithCommand("-c", "log_line_prefix=%a %p ", "-c", "log_error_verbosity=verbose", "-c", "log_min_error_statement=error").Build();

    private static object Describe(Exception? error, string tag, long namespaceId, string log, bool ready) => error is PostgresException pg
        ? new { tag, namespaceId, ready, outcome = "NativeFailure", pg.SqlState, pg.MessageText, pg.Detail, pg.ConstraintName, pg.TableName, pg.SchemaName,
            failure = ErrorBlock(tag, pg, log) }
        : (object)new { tag, ready, outcome = error is null ? "Ready" : error.ToString() };

    private sealed record NativeErrorBlock(int Pid, string Statement, string[] Lines);
    private static NativeErrorBlock ErrorBlock(string tag, PostgresException error, string log)
    {
        var lines = log.Split('\n').Select(l => Regex.Replace(l, @"^\S+Z ", "")).ToArray();
        var start = lines.Select((l, i) => (Line: l, Index: i)).Where(p => Regex.IsMatch(p.Line,
            "^" + Regex.Escape(tag) + @" \d+ ERROR:  " + error.SqlState + ": " + Regex.Escape(error.MessageText) + "$" )).ToArray();
        var header = Assert.Single(start);
        var pid = int.Parse(header.Line.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        var prefix = tag + " " + pid + " ";
        var block = lines.Skip(header.Index).TakeWhile((l, index) => index == 0 || l.StartsWith(prefix, StringComparison.Ordinal) || l.StartsWith('\t')).ToArray();
        Assert.Contains(prefix + "DETAIL:  " + error.Detail, block);
        var statement = Assert.Single(block, l => l.StartsWith(prefix + "STATEMENT:  ", StringComparison.Ordinal))[(prefix.Length + 12)..];
        return new(pid, statement, block);
    }
    private static void AssertAllowedLoser(Exception error, string tag, long namespaceId, string log)
    {
        var pg = Assert.IsType<PostgresException>(error);
        var block = ErrorBlock(tag, pg, log);
        var known = pg.SqlState == "23505" && pg.ConstraintName == "orcacore_schema_migrations_pkey" &&
            pg.SchemaName == "p03_target" && pg.TableName == "orcacore_schema_migrations" &&
            pg.Detail == "Key (migration_id)=(001_initial) already exists." &&
            block.Statement.StartsWith("insert into orcacore_schema_migrations ", StringComparison.OrdinalIgnoreCase);
        if (pg.SqlState == "23505" && pg.ConstraintName is "pg_type_typname_nsp_index" or "pg_class_relname_nsp_index")
        {
            // Only genuinely observed creation collisions, bound to this losing backend's
            // statement and exact native target/namespace, earn an allowed-loser outcome.
            var target = Regex.Match(block.Statement, @"^create table if not exists (orcacore_schema_migrations|orcacore_events) \(", RegexOptions.IgnoreCase);
            var columns = pg.ConstraintName == "pg_type_typname_nsp_index" ? "typname, typnamespace" : "relname, relnamespace";
            known = target.Success && pg.SchemaName == "pg_catalog" && pg.TableName == (columns.StartsWith("typ", StringComparison.Ordinal) ? "pg_type" : "pg_class") &&
                pg.Detail == $"Key ({columns})=({target.Groups[1].Value}, {namespaceId}) already exists.";
        }
        Assert.True(known, "[P03.NativeLoser] Unclassified first-start outcome: " + pg);
    }

    private static void AssertDeclarations(SortedDictionary<string, string[]> catalog)
    {
        var sql = Assert.Single(PostgreSqlWorkflowStoreMigrations.All).Sql;
        Assert.Equal(ReviewedDigest, Assert.Single(PostgreSqlWorkflowStoreMigrations.All).ContentHash);
        var tables = Regex.Matches(sql, @"create table if not exists (\w+)", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value)
            .Concat(["orcacore_schema_migrations", "orcacore_resource_pools", "orcacore_resource_tickets", "orcacore_resource_waiters", "orcacore_resource_expired_tickets", "orcacore_resource_audit"]).Order().ToArray();
        var indexes = Regex.Matches(sql, @"create (?:unique )?index if not exists (\w+)", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value)
            .Concat(["ix_orcacore_resource_tickets_pool", "ix_orcacore_resource_tickets_holder", "ix_orcacore_resource_waiters_requested"]).Order().ToArray();
        Assert.Equal(tables, catalog["tables"].Select(ReadName).Order());
        Assert.Equal(indexes, catalog["indexes"].Where(r => r.Contains("\"constraint\":false", StringComparison.Ordinal)).Select(ReadName).Order());
        var owners = catalog["sequences"].Select(r => JsonSerializer.Deserialize<JsonElement>(r)).Select(r =>
            r.GetProperty("name").GetString() + ":" + r.GetProperty("owner_table").GetString() + "." + r.GetProperty("owner_column").GetString() + ":" + r.GetProperty("ownership").GetString()).Order();
        Assert.Equal(new[] { "dag_run_lease_requests_queue_sequence_seq:dag_run_lease_requests.queue_sequence:i", "dag_runs_creation_sequence_seq:dag_runs.creation_sequence:i", "orcacore_inbox_delivery_sequence:orcacore_inbox.acceptance_sequence:a" }, owners);
        static string ReadName(string value) { using var json = System.Text.Json.JsonDocument.Parse(value); return json.RootElement.GetProperty("name").GetString()!; }
    }

    private static async Task SchemaControl(NpgsqlConnection connection, string schema, SortedDictionary<string, string[]> expected, CancellationToken token)
    {
        await using var tx = await connection.BeginTransactionAsync(token);
        try
        {
            await using var command = new NpgsqlCommand($"drop index {schema}.ix_orcacore_events_stream_id_version", connection, tx);
            await command.ExecuteNonQueryAsync(token);
            var actual = await Catalog(connection, schema, token);
            var error = Record.Exception(() => SchemaEqual(expected, actual));
            Assert.NotNull(error); Assert.Contains("[P03.SchemaComplete]", error.Message, StringComparison.Ordinal);
        }
        finally { using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20)); await tx.RollbackAsync(cleanup.Token); }
        SchemaEqual(expected, await Catalog(connection, schema, token));
    }

    private static async Task<SortedDictionary<string, string[]>> Catalog(NpgsqlConnection connection, string schema, CancellationToken token)
    {
        var queries = new Dictionary<string, string>
        {
            ["tables"] = "select c.relname name from pg_class c join pg_namespace n on n.oid=c.relnamespace where n.nspname=@schema and c.relkind='r'",
            ["columns"] = "select c.relname relation,a.attnum ordinal,a.attname name,format_type(a.atttypid,a.atttypmod) type,a.attnotnull notnull,a.attidentity identity,pg_get_expr(d.adbin,d.adrelid) default_expr from pg_class c join pg_namespace n on n.oid=c.relnamespace join pg_attribute a on a.attrelid=c.oid and a.attnum>0 and not a.attisdropped left join pg_attrdef d on d.adrelid=c.oid and d.adnum=a.attnum where n.nspname=@schema and c.relkind='r'",
            ["constraints"] = "select c.relname relation,k.conname name,k.contype::text type,k.convalidated validated,pg_get_constraintdef(k.oid,true) definition from pg_constraint k join pg_class c on c.oid=k.conrelid join pg_namespace n on n.oid=c.relnamespace where n.nspname=@schema",
            ["indexes"] = "select t.relname relation,c.relname name,i.indisunique unique,i.indisprimary primary,i.indisvalid valid,exists(select 1 from pg_constraint k where k.conindid=c.oid) constraint,pg_get_indexdef(c.oid) definition from pg_index i join pg_class c on c.oid=i.indexrelid join pg_class t on t.oid=i.indrelid join pg_namespace n on n.oid=t.relnamespace where n.nspname=@schema",
            ["sequences"] = "select s.relname name,q.seqtypid::regtype::text type,q.seqstart start,q.seqincrement increment,q.seqmin min,q.seqmax max,q.seqcache cache,q.seqcycle cycle,t.relname owner_table,a.attname owner_column,d.deptype::text ownership from pg_class s join pg_namespace n on n.oid=s.relnamespace join pg_sequence q on q.seqrelid=s.oid left join pg_depend d on d.classid='pg_class'::regclass and d.objid=s.oid and d.deptype in ('a','i') left join pg_class t on t.oid=d.refobjid left join pg_attribute a on a.attrelid=t.oid and a.attnum=d.refobjsubid where n.nspname=@schema"
        };
        var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var query in queries) result[query.Key] = await RowsAsync(connection, query.Value, schema, token);
        return result;
    }
}
