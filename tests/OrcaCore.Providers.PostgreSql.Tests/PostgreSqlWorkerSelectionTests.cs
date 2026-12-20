using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlWorkerSelectionTests
{
    [Fact]
    public async Task WorkerSelection_FiltersBeforeClaimAndPreservesControlRecovery()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        ServiceProvider Build() => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        await using var first = Build();
        await using var second = Build();
        await WorkerSelectionCertification.VerifySelectionAsync(first, second, token);
    }

    [Fact]
    public async Task WorkerSelection_RepairsMissingActivationBeforeACompatibleClaim()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var host = new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        await WorkerSelectionCertification.VerifyRepairAsync(host, token);
    }

    [Fact]
    public async Task WorkerSelection_OneRecordPageSkipsUnsupportedPrefixAcrossIndependentRoots()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        ServiceProvider Build() => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        await using var first = Build();
        await using var second = Build();
        const int prefix = 4096;
        var definition = Guid.CreateVersion7();
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        await WorkerSelectionCertification.VerifySkewAsync(first, second, definition, prefix,
            Seed, CheckUnsupported, message => TestContext.Current.TestOutputHelper!.WriteLine(message), token);

        await WorkerSelectionCertification.VerifyAggregateBacklogAsync(first, prefix, token);

        async Task Seed()
        {
            // Native synthetic rows keep the skew independent of runner throughput.
            // All four queues order the unsupported v2 before the two v1 candidates.
            await using var sql = new NpgsqlCommand(
                """
                create temp table population as
                select n, case when n <= @prefix then 2 else 1 end v,
                       ('10000000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid as id,
                       replace(@definition::text, '-', '') || '/' || case when n <= @prefix then '2' else '1' end def
                from generate_series(1, @prefix + 2) n;
                insert into orcacore_instance_authority (instance_id, recover_at, payload)
                select p.id, now() - interval '1 hour',
                       jsonb_build_object('Store', s.incarnation, 'Instance', p.id, 'Control', 0,
                        'CleanupPending', false, 'Activity', jsonb_build_object(), 'Activation',
                        jsonb_build_object('Definition', def, 'Execution', def || '/plan/manifest',
                        'Readers', jsonb_build_array('nominal/' || v)))::text
                from population p cross join orcacore_execution_store s;
                insert into orcacore_outbox(outbox_record_id, instance_id, kind, payload, state, worker_instance_id, enqueued_at)
                select id, id, 'continue', 'opaque', 'Pending', id, now() from population;
                insert into orcacore_outbox(outbox_record_id, instance_id, kind, payload, state, worker_writer_key, enqueued_at)
                select ('20000000-0000-7000-8000-' || lpad(n::text, 12, '0'))::uuid, id,
                       'workflow-event', 'opaque', 'Retryable', 'writer/' || v, now()
                from population;
                insert into orcacore_pending_start_intents(start_idempotency_key, definition_id, definition_version,
                    workflow_input_content_type, workflow_input_payload, workflow_input_fingerprint, state)
                select 'start-' || n, @definition, v, 'application/json', '42', 'input', 'Pending' from population;
                insert into orcacore_inbox(event_id, envelope_fingerprint, state, event_name, event_contract_version,
                    correlation_id, occurred_at, route_kind, route_definition_id, route_definition_version,
                    start_idempotency_key, workflow_input_payload, workflow_input_content_type,
                    accepted_at, handoff_failure_count, handoff_retry_not_before)
                select 'event-' || n, 'hash', 'Received', 'payment', 1, 'invoice-' || n, now(), 'start-or-deliver',
                       @definition, v, 'start-' || n, '42', 'application/json', now(), 1, now() - interval '1 hour'
                from population order by n;
                analyze orcacore_instance_authority;
                analyze orcacore_outbox;
                analyze orcacore_inbox;
                """, db);
            sql.Parameters.AddWithValue("prefix", prefix);
            sql.Parameters.AddWithValue("definition", definition);
            await sql.ExecuteNonQueryAsync(token);
        }

        async Task CheckUnsupported()
        {
            await using var sql = new NpgsqlCommand(
                """
                select
                  (select count(*) from orcacore_outbox o join population p on o.instance_id=p.id
                   where p.v=2 and o.dispatch_attempt=0 and o.claimed_until is null and o.state in ('Pending','Retryable')),
                  (select count(*) from orcacore_inbox where route_definition_version=2
                   and state='Received' and handoff_failure_count=1 and poison_code is null),
                  (select count(*) from orcacore_pending_start_intents where definition_version=2 and state='Pending')
                """, db);
            await using var reader = await sql.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(2L * prefix, reader.GetInt64(0));
            Assert.Equal(prefix, reader.GetInt64(1));
            Assert.Equal(prefix, reader.GetInt64(2));
        }
    }
}
