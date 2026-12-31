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
public sealed class PostgreSqlWorkerSelectionTests
{
    [Fact]
    [Trait("AC", "AC-704")]
    public async Task GroupedContinuations_OnlyInspectCandidateActivations()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        // Reproduce the hash plan from the loaded store even on a small fixture.
        var connection = new NpgsqlConnectionStringBuilder(database.GetConnectionString())
        {
            Options = "-c enable_nestloop=off -c enable_mergejoin=off -c jit=off"
        };
        await using var host = new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(connection.ConnectionString, "public")).BuildServiceProvider();
        var events = host.GetRequiredService<IWorkflowEventStore>();
        var store = host.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(host, "plan/v1", workers: 1, extras: 0, perInstance: 1, maxCount: 1);
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var rows = Enumerable.Range(0, 128)
            .Select(_ => new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])).ToArray();
        Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(instance, "plan/v1", rows), token)).IsSuccess);

        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        // Instrument only the payload read. Keep the generated activation
        // columns intact. Dormant history has no matching continuation.
        await using var seed = new NpgsqlCommand("""
            insert into orcacore_instance_authority(instance_id, payload)
            select lpad(to_hex(n),32,'0')::uuid, payload
            from orcacore_instance_authority cross join generate_series(1,512) n;
            analyze orcacore_instance_authority;
            analyze orcacore_outbox;
            alter table orcacore_instance_authority rename to original_authority;
            create view orcacore_instance_authority as
            select instance_id, recover_at, worker_execution, worker_readers, worker_definition, worker_partition,
                   case when instance_id = '00000000-0000-0000-0000-000000000001'
                        then 'unexpected history read' else payload end as payload
            from original_authority;
            """, db);
        await seed.ExecuteNonQueryAsync(token);
        var selected = Assert.Single(await store.ClaimAsync(request, token));
        Assert.Equal(rows[0].OutboxRecordId, selected.OutboxRecordId);
        Assert.Empty(await store.ClaimAsync(request, token));
    }

    [Fact]
    [Trait("AC", "AC-684")]
    public async Task GroupedContinuations_HonorWorkerAndRecordLimitsAcrossRoots()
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
        await GroupedContinuationCertification.VerifyAsync(first, second, token);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("AC", "AC-694")]
    [Trait("AC", "AC-697")]
    public async Task GroupedContinuations_RefillLockedHeadBeforeTakingEarlierExtras(int maxCount)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var host = new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var store = host.GetRequiredService<IWorkflowOutboxStore>();
        var events = host.GetRequiredService<IWorkflowEventStore>();
        const string execution = "plan/v1";
        var request = GroupedContinuationProbe.Request(host, execution,
            workers: 2, extras: maxCount - 1, perInstance: maxCount, maxCount: maxCount);

        async Task<OutboxWrite[]> SeedAsync(int count)
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var rows = Enumerable.Range(0, count)
                .Select(_ => new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])).ToArray();
            Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(id, execution, rows), token)).IsSuccess);
            return rows;
        }

        // In worker-turn order A and B form the first two distinct heads.
        // B alone can fill the page, but C must take a slot before any B extra.
        var locked = await SeedAsync(2);
        var earlier = await SeedAsync(maxCount);
        var later = Assert.Single(await SeedAsync(1));
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await using var hold = new NpgsqlCommand(
                "select outbox_record_id from orcacore_outbox where outbox_record_id = @head for update", db, tx);
            hold.Parameters.AddWithValue("head", locked[0].OutboxRecordId.Value);
            Assert.Equal(locked[0].OutboxRecordId.Value, await hold.ExecuteScalarAsync(token));
            var selected = await store.ClaimAsync(request, token);
            Assert.Equal(maxCount, selected.Count);
            Assert.Contains(selected, row => row.OutboxRecordId == later.OutboxRecordId);
            foreach (var expected in earlier.Take(maxCount - 1))
                Assert.Contains(selected, row => row.OutboxRecordId == expected.OutboxRecordId);
            await tx.RollbackAsync(token);
        }

        // Both B and C still have live leases. A retained its original head
        // and sibling, and neither consumed an attempt while the lock was held.
        var afterUnlock = await store.ClaimAsync(request, token);
        Assert.Equal(2, afterUnlock.Count);
        Assert.All(locked, expected => Assert.Contains(afterUnlock,
            row => row.OutboxRecordId == expected.OutboxRecordId && row.DispatchAttempt == 1));
        Assert.Empty(await store.ClaimAsync(request, token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-684")]
    public async Task GroupedContinuations_SkipMismatchedTargetsAndLockedKeysBeforeLimiting(bool groupedFirst)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var host = new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var store = host.GetRequiredService<IWorkflowOutboxStore>();
        var events = host.GetRequiredService<IWorkflowEventStore>();
        const string execution = "plan/v1";
        OutboxClaimRequest Request(bool grouped) =>
            GroupedContinuationProbe.Request(host, execution, 1, 1, 2, 2, grouped, "billing");

        var initial = Request(groupedFirst);
        var other = Request(!groupedFirst);
        async Task<OutboxWrite[]> SeedAsync(int count)
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var rows = Enumerable.Range(0, count)
                .Select(_ => new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])).ToArray();
            Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(id, execution, rows), token)).IsSuccess);
            return rows;
        }

        var mismatch = (await SeedAsync(1))[0];
        var locked = await SeedAsync(2);
        var ready = await SeedAsync(4);
        await using var db = new NpgsqlConnection(database.GetConnectionString());
        await db.OpenAsync(token);
        // Reproduce retained data that a current append rejects. Both targets
        // have supported activations, so a capability check alone cannot help.
        await using (var inject = new NpgsqlCommand(
            """
            update orcacore_outbox set worker_instance_id =
                (select instance_id from orcacore_outbox where outbox_record_id = @ready)
            where outbox_record_id = @mismatch;
            update orcacore_outbox set state = 'Retryable', retry_not_before = now() + interval '1 day'
            where outbox_record_id = @later;
            update orcacore_outbox set bound_destination = 'other' where outbox_record_id = @foreign;
            """, db))
        {
            inject.Parameters.AddWithValue("mismatch", mismatch.OutboxRecordId.Value);
            inject.Parameters.AddWithValue("ready", ready[0].OutboxRecordId.Value);
            inject.Parameters.AddWithValue("later", ready[1].OutboxRecordId.Value);
            inject.Parameters.AddWithValue("foreign", ready[2].OutboxRecordId.Value);
            await inject.ExecuteNonQueryAsync(token);
        }

        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await using var hold = new NpgsqlCommand(
                "select outbox_record_id from orcacore_outbox where outbox_record_id = @head for update", db, tx);
            hold.Parameters.AddWithValue("head", locked[0].OutboxRecordId.Value);
            Assert.Equal(locked[0].OutboxRecordId.Value, await hold.ExecuteScalarAsync(token));
            var selected = await store.ClaimAsync(initial, token);
            Assert.Equal(2, selected.Count);
            Assert.Contains(selected, row => row.OutboxRecordId == ready[0].OutboxRecordId);
            Assert.Contains(selected, row => row.OutboxRecordId == ready[3].OutboxRecordId);
            await tx.RollbackAsync(token);
        }

        var afterUnlock = await store.ClaimAsync(other, token);
        Assert.Equal(2, afterUnlock.Count);
        Assert.All(locked, expected => Assert.Contains(afterUnlock, row => row.OutboxRecordId == expected.OutboxRecordId));
        Assert.Empty(await store.ClaimAsync(initial, token));
        Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(mismatch.OutboxRecordId, token)).Value);
        Assert.Equal(OutboxRecordState.Retryable, (await store.GetStateAsync(ready[1].OutboxRecordId, token)).Value);
        Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(ready[2].OutboxRecordId, token)).Value);
        await GroupedContinuationProbe.AssertMismatchAsync(host, execution, token);
    }

    [Fact]
    [Trait("AC", "AC-684")]
    public async Task GroupedContinuations_RepairAnUntaggedWakeOnlyFromCommittedProof()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var host = new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var store = host.GetRequiredService<IWorkflowOutboxStore>();
        var events = host.GetRequiredService<IWorkflowEventStore>();
        var definition = DefinitionId.New();
        var execution = $"{definition.Value:N}/1/plan/digest";
        var request = GroupedContinuationProbe.Request(host, execution, 1, 1, 2, 2);
        var unproven = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var wake = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var start = new WorkflowStartedEvent
        {
            InstanceId = id, DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial,
            EventId = EventId.Create(Guid.CreateVersion7().ToString()), CommandId = CommandId.New(),
            CausationId = CausationId.New(), OccurredAt = DateTimeOffset.UtcNow,
            DefinitionFingerprint = "plan", ContractDigest = "digest"
        };
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.CreateVersion7().ToString())), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = [unproven]
        }, token)).IsSuccess);
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, Events = [start], OutboxRecords = [wake]
        }, token)).IsSuccess);

        var other = GroupedContinuationProbe.Request(host, "unsupported", 1, 1, 2, 2, grouped: false);
        Assert.Empty(await store.ClaimAsync(other, token));
        Assert.Equal(wake.OutboxRecordId, Assert.Single(await store.ClaimAsync(request, token)).OutboxRecordId);
        Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(unproven.OutboxRecordId, token)).Value);
    }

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
