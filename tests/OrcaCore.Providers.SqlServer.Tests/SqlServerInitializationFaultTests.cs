using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;
using static OrcaCore.ProviderCertification.ProviderInitializationFaultCertification;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerInitializationFaultTests(SqlServerContainerFixture database)
{
    private const string ReviewedDigest = "950cb0e8e1975e4342e784ba9d8261070bcba5b9a3443740a2496ae5b7b53f28";
    [Fact]
    public async Task AlteredMigrationDigest_PreventsReadinessAndPreservesAdmittedWork()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2)); var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var expected = Assert.Single(EmbeddedSqlServerMigrations.Load()); Assert.Equal("001_initial", expected.Id);
        Assert.Equal(ReviewedDigest, expected.ContentDigest);
        async Task<SortedDictionary<string, string[]>> Frame()
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            return await ProviderNativeFaultCertification.FrameAsync(connection, schema, true, token);
        }
        async Task Digest(string value, CancellationToken cancellation)
        {
            await using var connection = new SqlConnection(database.ConnectionString); await connection.OpenAsync(cancellation);
            await using var command = new SqlCommand($"update [{schema}].orcacore_migrations set content_digest=@value where migration_id='001_initial'", connection);
            command.Parameters.AddWithValue("@value", value); Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellation));
        }
        async Task SeedControl(OrcaCore.Abstractions.Providers.OutboxWrite write)
        {
            await using var connection = new SqlConnection(database.ConnectionString); await connection.OpenAsync(token);
            await using var command = new SqlCommand("begin transaction", connection);
            await command.ExecuteNonQueryAsync(token);
            try
            {
                command.CommandText = $"delete [{schema}].orcacore_workflow_records where family='outbox' and record_id=@id";
                command.Parameters.AddWithValue("@id", write.OutboxRecordId.Value);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                var missing = await ProviderNativeFaultCertification.FrameAsync(connection, schema, true, token);
                var error = Record.Exception(() => AssertPendingSeed(missing, write, true));
                Assert.NotNull(error); Assert.Contains("[P03.EligibleSeed]", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                command.Parameters.Clear();
                command.CommandText = "rollback transaction"; await command.ExecuteNonQueryAsync(cleanup.Token);
            }
            AssertPendingSeed(await Frame(), write, true);
        }
        await BadDigestAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)),
            Frame, Digest, SeedControl, expected.ContentDigest, "Applied SQL Server migration '001_initial' has a different content digest.", true, token);
    }

    [Fact]
    public async Task CompetingFreshHosts_WaitForNativeMigrationLock_ThenSupportColdRetry()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2)); var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName(); var reference = SqlServerContainerFixture.CreateSchemaName();
        var tags = new[] { "p03-a-" + Guid.NewGuid().ToString("N"), "p03-b-" + Guid.NewGuid().ToString("N") };
        await using var controller = new SqlConnection(database.ConnectionString); await controller.OpenAsync(token);
        await using var transaction = (SqlTransaction)await controller.BeginTransactionAsync(token);
        var holder = 0;
        await using (var command = new SqlCommand("select @@spid", controller, transaction)) holder = Convert.ToInt32(await command.ExecuteScalarAsync(token));
        await SqlServerSchema.AcquireTransactionLockAsync(controller, transaction, SqlServerSchema.BootstrapLock, token);
        string Connection(string tag) => new SqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = tag, Pooling = false }.ConnectionString;
        await using var first = new HostRoot(s => s.AddOrcaCoreSqlServerDurableProvider(new(Connection(tags[0]), schema)));
        // The two callers spell the same case-insensitive SQL namespace differently.
        await using var second = new HostRoot(s => s.AddOrcaCoreSqlServerDurableProvider(new(Connection(tags[1]), schema.ToUpperInvariant())));
        Task<Exception?>? a = null; Task<Exception?>? b = null; var held = true;
        string[] samples = [];
        try
        {
            a = Record.ExceptionAsync(() => first.StartAsync(token)).AsTask(); b = Record.ExceptionAsync(() => second.StartAsync(token)).AsTask();
            await using var observer = new SqlConnection(database.ConnectionString); await observer.OpenAsync(token);
            while (true)
            {
                samples = await RowsAsync(observer, $"""
                    select r.session_id,s.program_name,r.blocking_session_id,r.wait_type,t.transaction_id,
                      l.resource_type,l.resource_description,l.resource_database_id,l.request_mode,l.request_status,l.request_owner_type,st.text statement,ib.event_info caller_statement
                    from sys.dm_exec_requests r join sys.dm_exec_sessions s on s.session_id=r.session_id
                    join sys.dm_tran_session_transactions t on t.session_id=r.session_id
                    join sys.dm_tran_locks l on l.request_session_id=r.session_id and l.resource_type='APPLICATION' and l.request_status='WAIT'
                    join sys.dm_tran_locks h on h.request_session_id={holder} and h.resource_type=l.resource_type
                      and h.resource_database_id=l.resource_database_id and h.resource_description=l.resource_description
                      and h.resource_associated_entity_id=l.resource_associated_entity_id and h.request_status='GRANT'
                      and h.request_owner_type='TRANSACTION' and h.request_mode='X'
                    cross apply sys.dm_exec_sql_text(r.sql_handle) st
                    cross apply sys.dm_exec_input_buffer(r.session_id,r.request_id) ib
                    where s.program_name in ('{tags[0]}','{tags[1]}') and r.wait_type like 'LCK_M_%'
                      and l.resource_database_id=db_id() and l.request_mode='X' and l.request_owner_type='TRANSACTION'
                    """, schema, token);
                if (samples.Length == 2) break;
                if (a.IsCompleted || b.IsCompleted)
                {
                    var locks = await RowsAsync(observer, $"select s.session_id,s.program_name,r.blocking_session_id,r.wait_type,l.* from sys.dm_exec_sessions s left join sys.dm_exec_requests r on r.session_id=s.session_id left join sys.dm_tran_locks l on l.request_session_id=s.session_id where s.program_name in ('{tags[0]}','{tags[1]}') or s.session_id={holder}", schema, token);
                    throw new InvalidOperationException("P03 initializer completed before its native migration-lock barrier. " + JsonSerializer.Serialize(locks) + "; A=" + (a.IsCompleted ? await a : null) + "; B=" + (b.IsCompleted ? await b : null));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            var parsed = samples.Select(r => JsonSerializer.Deserialize<JsonElement>(r)).ToArray();
            Assert.Equal(tags.Order(), parsed.Select(r => r.GetProperty("program_name").GetString()).Order());
            Assert.Equal(2, parsed.Select(r => r.GetProperty("session_id").GetInt32()).Distinct().Count());
            Assert.Equal(2, parsed.Select(r => r.GetProperty("transaction_id").GetInt64()).Distinct().Count());
            var blockers = parsed.ToDictionary(r => r.GetProperty("session_id").GetInt32(), r => r.GetProperty("blocking_session_id").GetInt32());
            Assert.All(parsed, r =>
            {
                Assert.NotEqual(holder, r.GetProperty("session_id").GetInt32());
                Assert.True(r.GetProperty("transaction_id").GetInt64() > 0);
                Assert.Equal("xp_userlock", r.GetProperty("statement").GetString());
                Assert.Contains("sys.sp_getapplock", r.GetProperty("caller_statement").GetString()!, StringComparison.Ordinal);
                Assert.Contains(SqlServerSchema.BootstrapLock, r.GetProperty("resource_description").GetString()!, StringComparison.Ordinal);
                var blocker = r.GetProperty("blocking_session_id").GetInt32();
                Assert.True(blocker == holder || blockers.TryGetValue(blocker, out var parent) && parent == holder,
                    "Both tagged requests must wait on the controller's exact lock, directly or through the other queued waiter.");
            });
            Assert.Empty(await RowsAsync(observer, "select name from sys.schemas where name=@schema", schema, token));
            await transaction.CommitAsync(token); held = false;
            var outcomes = await Task.WhenAll(a, b);
            Assert.All(outcomes, Assert.Null); Assert.True(first.Ready); Assert.True(second.Ready);
            await first.DisposeAsync(); await second.DisposeAsync();
            await using (var healthy = new HostRoot(s => s.AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, reference))))
                await healthy.StartAsync(token);
            // Normalize the stored spelling in namespace-qualified function and FK definitions.
            await using (var name = new SqlCommand("select schema_name(schema_id(@name))", observer))
            {
                name.Parameters.AddWithValue("name", schema);
                schema = Assert.IsType<string>(await name.ExecuteScalarAsync(token));
            }
            var actual = await Catalog(observer, schema, token); var expected = await Catalog(observer, reference, token);
            AssertDeclarations(actual); SchemaEqual(expected, actual);
            await SchemaControl(observer, schema, expected, token);
            var journal = await RowsAsync(observer, $"select migration_id,content_digest from [{schema}].orcacore_migrations", schema, token);
            var migration = JsonSerializer.Deserialize<JsonElement>(Assert.Single(journal));
            Assert.Equal("001_initial", migration.GetProperty("migration_id").GetString());
            Assert.Equal(ReviewedDigest, migration.GetProperty("content_digest").GetString());
            var cold = await ColdUsableAsync(s => s.AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)), token);
            Emit(new { provider = "SqlServer", schedule = "MigrationLock", holder, samples, firstReady = first.Ready, secondReady = second.Ready,
                journal, schema = actual, reference = expected, cold, startsJoined = true,
                schemaControl = "required index absent rejected, restored accepted" });
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { if (held) await transaction.RollbackAsync(cleanup.Token); }
            finally { try { if (a is not null) await a; } finally { if (b is not null) await b; } }
        }
    }

    private static void AssertDeclarations(SortedDictionary<string, string[]> catalog)
    {
        var sql = Assert.Single(EmbeddedSqlServerMigrations.Load()).Sql;
        Assert.Equal(ReviewedDigest, Assert.Single(EmbeddedSqlServerMigrations.Load()).ContentDigest);
        var tables = Regex.Matches(sql, @"create table \{\{schema\}\}\.\[(\w+)\]", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value)
            .Append("orcacore_migrations").Order().ToArray();
        var indexes = Regex.Matches(sql, @"create (?:unique )?index (\w+)", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value).Order().ToArray();
        Assert.Equal(tables, catalog["tables"].Select(Name).Order());
        Assert.Equal(indexes, catalog["indexes"].Where(r => r.Contains("\"constraint\":false", StringComparison.Ordinal)).Select(Name).Order());
        Assert.Equal(["orcacore_work_coordinates"], catalog["functions"].Select(Name));
        Assert.Equal(["orcacore_worker_turn"], catalog["sequences"].Select(Name));
        Assert.Equal(new[] { "dag_run_lease_requests.queue_sequence:1:1", "dag_runs.creation_sequence:1:1",
            "orcacore_workflow_records.ordinal:1:1" },
            catalog["identity"].Select(r => JsonSerializer.Deserialize<JsonElement>(r)).Select(r =>
                r.GetProperty("relation").GetString() + "." + r.GetProperty("name").GetString() + ":" + r.GetProperty("seed").GetInt64() + ":" + r.GetProperty("increment").GetInt64()).Order());
        static string Name(string value) { using var json = JsonDocument.Parse(value); return json.RootElement.GetProperty("name").GetString()!; }
    }

    private static async Task SchemaControl(SqlConnection connection, string schema, SortedDictionary<string, string[]> expected, CancellationToken token)
    {
        await using var command = new SqlCommand($"begin transaction; drop index ix_dag_runs_recovery on [{schema}].dag_runs", connection);
        await command.ExecuteNonQueryAsync(token);
        try
        {
            var actual = await Catalog(connection, schema, token);
            var error = Record.Exception(() => SchemaEqual(expected, actual));
            Assert.NotNull(error); Assert.Contains("[P03.SchemaComplete]", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            command.CommandText = "rollback transaction"; await command.ExecuteNonQueryAsync(cleanup.Token);
        }
        SchemaEqual(expected, await Catalog(connection, schema, token));
    }

    private static async Task<SortedDictionary<string, string[]>> Catalog(SqlConnection connection, string schema, CancellationToken token)
    {
        var queries = new Dictionary<string, string>
        {
            ["tables"] = "select t.name from sys.tables t join sys.schemas s on s.schema_id=t.schema_id where s.name=@schema",
            ["columns"] = "select t.name relation,c.column_id ordinal,c.name,ty.name type,c.max_length length,c.precision,c.scale,c.is_nullable nullable,c.collation_name collation,d.definition default_expr,cc.definition computed_expr,cc.is_persisted from sys.tables t join sys.schemas s on s.schema_id=t.schema_id join sys.columns c on c.object_id=t.object_id join sys.types ty on ty.user_type_id=c.user_type_id left join sys.default_constraints d on d.object_id=c.default_object_id left join sys.computed_columns cc on cc.object_id=c.object_id and cc.column_id=c.column_id where s.name=@schema",
            ["sequences"] = "select q.name,ty.name type,convert(bigint,q.start_value) initial,convert(bigint,q.increment) increment,convert(bigint,q.minimum_value) minimum,convert(bigint,q.maximum_value) maximum,q.is_cycling,q.is_cached,q.cache_size from sys.sequences q join sys.types ty on ty.user_type_id=q.user_type_id where q.schema_id=schema_id(@schema)",
            ["identity"] = "select t.name relation,c.name,cast(c.seed_value as bigint) seed,cast(c.increment_value as bigint) increment from sys.identity_columns c join sys.tables t on t.object_id=c.object_id join sys.schemas s on s.schema_id=t.schema_id where s.name=@schema",
            ["indexes"] = "select t.name relation,case when k.is_system_named=1 then concat(k.type collate database_default,':',(select string_agg(cast(concat(ic2.key_ordinal,':',c2.name collate database_default,':',ic2.is_descending_key) as nvarchar(max)),',') within group(order by ic2.key_ordinal) from sys.index_columns ic2 join sys.columns c2 on c2.object_id=ic2.object_id and c2.column_id=ic2.column_id where ic2.object_id=i.object_id and ic2.index_id=i.index_id and ic2.key_ordinal>0)) else i.name collate database_default end name,i.type_desc type,i.is_unique [unique],i.is_primary_key [primary],i.is_disabled disabled,cast(case when k.object_id is null then 0 else 1 end as bit) [constraint],i.has_filter,i.filter_definition from sys.tables t join sys.schemas s on s.schema_id=t.schema_id join sys.indexes i on i.object_id=t.object_id and i.index_id>0 left join sys.key_constraints k on k.parent_object_id=t.object_id and k.unique_index_id=i.index_id where s.name=@schema",
            ["index_columns"] = "select t.name relation,case when k.is_system_named=1 then concat(k.type collate database_default,':',(select string_agg(cast(concat(ic2.key_ordinal,':',c2.name collate database_default,':',ic2.is_descending_key) as nvarchar(max)),',') within group(order by ic2.key_ordinal) from sys.index_columns ic2 join sys.columns c2 on c2.object_id=ic2.object_id and c2.column_id=ic2.column_id where ic2.object_id=i.object_id and ic2.index_id=i.index_id and ic2.key_ordinal>0)) else i.name collate database_default end name,c.name column_name,ic.key_ordinal,ic.index_column_id,ic.is_descending_key,ic.is_included_column from sys.tables t join sys.schemas s on s.schema_id=t.schema_id join sys.indexes i on i.object_id=t.object_id and i.index_id>0 join sys.index_columns ic on ic.object_id=t.object_id and ic.index_id=i.index_id join sys.columns c on c.object_id=t.object_id and c.column_id=ic.column_id left join sys.key_constraints k on k.parent_object_id=t.object_id and k.unique_index_id=i.index_id where s.name=@schema",
            ["functions"] = "select o.name,m.is_schema_bound,m.uses_ansi_nulls,m.uses_quoted_identifier,m.definition from sys.objects o join sys.sql_modules m on m.object_id=o.object_id where o.schema_id=schema_id(@schema) and o.type='FN'",
            ["checks"] = "select t.name relation,case when c.is_system_named=1 then 'generated' else c.name end name,c.definition,c.parent_column_id,c.is_disabled,c.is_not_trusted,c.is_not_for_replication from sys.check_constraints c join sys.tables t on t.object_id=c.parent_object_id join sys.schemas s on s.schema_id=t.schema_id where s.name=@schema",
            ["foreign_keys"] = "select t.name relation,case when f.is_system_named=1 then 'generated' else f.name end name,fc.constraint_column_id,c.name column_name,schema_name(rt.schema_id) referenced_schema,rt.name referenced_table,rc.name referenced_column,f.delete_referential_action_desc,f.update_referential_action_desc,f.is_disabled,f.is_not_trusted,f.is_not_for_replication from sys.foreign_keys f join sys.tables t on t.object_id=f.parent_object_id join sys.schemas s on s.schema_id=t.schema_id join sys.foreign_key_columns fc on fc.constraint_object_id=f.object_id join sys.columns c on c.object_id=t.object_id and c.column_id=fc.parent_column_id join sys.tables rt on rt.object_id=fc.referenced_object_id join sys.columns rc on rc.object_id=rt.object_id and rc.column_id=fc.referenced_column_id where s.name=@schema"
        };
        var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var query in queries) result[query.Key] = await RowsAsync(connection, query.Value, schema, token);
        return result;
    }
}
