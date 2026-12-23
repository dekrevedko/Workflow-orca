using Npgsql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlConditionalStartTests
{
    [Fact]
    [Trait("AC", "AC-697")]
    public async Task PreparedStartReservation_RequiresFreshBindingReadAfterNoReturnedRow()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var store = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await store.InitializeAsync(token);

        const string key = "invoice/Å/42 ";
        var id = Guid.CreateVersion7();
        var definition = Guid.CreateVersion7();
        const string input = "input-A";
        const string contract = "contract-A";
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        await using (var arbiter = new NpgsqlCommand(
            """
            select pg_get_constraintdef(oid) from pg_constraint
            where conrelid = 'orcacore_start_idempotency'::regclass
              and conname = 'orcacore_start_identity' and contype = 'x' and not condeferrable
            """, db))
        {
            Assert.Equal("EXCLUDE USING hash (idempotency_key WITH =)", await arbiter.ExecuteScalarAsync(token));
        }

        // Isolate one reservation in an empty store. Follow the append lock order
        // for this key. Never commit an isolated reservation. Authority, catalog,
        // membership, inbox and stream decisions still belong to the real append.
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using (var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, token))
        {
            await using var aggregateLock = new NpgsqlCommand(
                "set local lock_timeout = '5s'; select pg_advisory_xact_lock(hashtextextended(@identity, 0));", db, tx);
            aggregateLock.Parameters.AddWithValue("identity", $"orcacore:aggregate:{id:D}");
            await aggregateLock.ExecuteNonQueryAsync(token);
            await AssertAbsentAsync("select 1 from dag_runs where run_id = @id");
            await using var keyLock = new NpgsqlCommand(
                "select pg_advisory_xact_lock(hashtextextended(@key, 0))", db, tx);
            keyLock.Parameters.AddWithValue("key", key);
            await keyLock.ExecuteNonQueryAsync(token);
            await AssertAbsentAsync("select 1 from orcacore_pending_start_intents where start_idempotency_key = @key for update");
            await AssertAbsentAsync("select 1 from orcacore_instance_authority where instance_id = @id for update");
            await AssertAbsentAsync("select 1 from orcacore_events where stream_id = @id");

            async Task AssertAbsentAsync(string sql)
            {
                await using var check = new NpgsqlCommand(sql, db, tx);
                check.Parameters.AddWithValue("id", id);
                check.Parameters.AddWithValue("key", key);
                Assert.Null(await check.ExecuteScalarAsync(token));
            }

            await using var insert = new NpgsqlCommand(
                """
                insert into orcacore_start_idempotency
                    (idempotency_key, instance_id, definition_id, definition_version,
                     definition_fingerprint, input_fingerprint, input_schema_digest, contract_digest)
                values (@key, @id, @definition, 1, 'plan', @input, @schema, @contract)
                on conflict on constraint orcacore_start_identity do nothing returning instance_id
                """, db, tx);
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("definition", definition);
            var fingerprint = insert.Parameters.AddWithValue("input", input);
            var schema = insert.Parameters.AddWithValue("schema", "schema");
            var manifest = insert.Parameters.AddWithValue("contract", contract);
            await insert.PrepareAsync(token);
            Assert.Equal(id, await insert.ExecuteScalarAsync(token));

            // A matching retry and incompatible bindings all return no row.
            // Never infer equivalence from the key or input fingerprint alone.
            foreach (var (candidateInput, candidateSchema, candidateContract, matches) in new[]
                     {
                         (input, "schema", contract, true),
                         ("input-a", "schema", contract, false),
                         (input, "schema-B", contract, false),
                         (input, "schema", "contract-B", false)
                     })
            {
                fingerprint.Value = candidateInput;
                schema.Value = candidateSchema;
                manifest.Value = candidateContract;
                Assert.Null(await insert.ExecuteScalarAsync(token));
                await using var read = new NpgsqlCommand(
                    """
                    select idempotency_key, instance_id, definition_id, definition_version,
                           definition_fingerprint, input_fingerprint, input_schema_digest, contract_digest
                    from orcacore_start_idempotency where idempotency_key = @key
                    """, db, tx);
                read.Parameters.AddWithValue("key", key);
                await using var row = await read.ExecuteReaderAsync(token);
                Assert.True(await row.ReadAsync(token));
                var retained = (row.GetString(0), row.GetGuid(1), row.GetGuid(2), row.GetInt32(3),
                    row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7));
                Assert.Equal((key, id, definition, 1, "plan", input, "schema", contract), retained);
                var candidate = (key, id, definition, 1, "plan", candidateInput, candidateSchema, candidateContract);
                Assert.Equal(matches, retained == candidate);
                Assert.False(await row.ReadAsync(token));
            }
            await tx.RollbackAsync(token);
        }
        Assert.False((await store.GetStartedAsync(key, token)).HasValue);
    }
}
