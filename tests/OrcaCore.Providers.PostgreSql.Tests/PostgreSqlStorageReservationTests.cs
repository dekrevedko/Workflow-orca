using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlStorageReservationTests
{
    [Fact]
    [Trait("AC", "AC-697")]
    public async Task AuthorityReservation_RecoversAfterRollbackAndBlockedCancellationAndRejectsRotation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var settings = new NpgsqlConnectionStringBuilder(database.GetConnectionString())
            { ApplicationName = "reservation-peer", MaxPoolSize = 1, Timeout = 5 };
        await using var peer = new PostgreSqlWorkflowStore(settings.ConnectionString);
        await peer.InitializeAsync(token);
        await using var holder = new NpgsqlConnection(database.GetConnectionString());
        await using var observer = new NpgsqlConnection(database.GetConnectionString());
        await holder.OpenAsync(token);
        await observer.OpenAsync(token);
        var id = Guid.NewGuid();

        // Sample from outside the holding transaction so each poll sees fresh activity.
        async Task WaitForBlockAsync(Task attempt)
        {
            await using var sample = new NpgsqlCommand("""
                select exists (select 1 from pg_stat_activity
                    where application_name = 'reservation-peer' and wait_event_type = 'Lock'
                      and @holder = any(pg_blocking_pids(pid)))
                """, observer);
            sample.Parameters.AddWithValue("holder", holder.ProcessID);
            while (await sample.ExecuteScalarAsync(token) is not true)
            {
                Assert.False(attempt.IsCompleted, "The peer finished without waiting for the held authority.");
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
            }
        }

        await using (var transaction = await holder.BeginTransactionAsync(token))
        {
            await using var insert = new NpgsqlCommand(
                "insert into orcacore_instance_authority(instance_id) values (@id)", holder, transaction);
            insert.Parameters.AddWithValue("id", id);
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
            var attempt = StorageReservationProbe.TakeAsync(peer, id, token);
            await WaitForBlockAsync(attempt);
            await transaction.RollbackAsync(token);
            Assert.True(await attempt);
        }

        await using var read = new NpgsqlCommand(
            "select payload from orcacore_instance_authority where instance_id = @id", observer);
        read.Parameters.AddWithValue("id", id);
        var original = Assert.IsType<string>(await read.ExecuteScalarAsync(token));
        await using (var transaction = await holder.BeginTransactionAsync(token))
        {
            await using var hold = new NpgsqlCommand(read.CommandText + " for update", holder, transaction);
            hold.Parameters.AddWithValue("id", id);
            Assert.Equal(original, await hold.ExecuteScalarAsync(token));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var attempt = StorageReservationProbe.TakeAsync(peer, id, cancel.Token);
            await WaitForBlockAsync(attempt);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
            // The only pool slot must be usable even before the original lock is released.
            Assert.True(await StorageReservationProbe.TakeAsync(peer, Guid.NewGuid(), token));
            await transaction.CommitAsync(token);
        }
        Assert.Equal(original, await read.ExecuteScalarAsync(token));

        await using var rotate = new NpgsqlCommand(
            "update orcacore_execution_store set incarnation = gen_random_uuid()", holder);
        Assert.Equal(1, await rotate.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageReservationProbe.TakeAsync(peer, id, token));
        Assert.Equal(original, await read.ExecuteScalarAsync(token));
        var absent = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageReservationProbe.TakeAsync(peer, absent, token));
        read.Parameters["id"].Value = absent;
        Assert.Null(await read.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task EmptyExistingAuthorityNeverResetsAnEpoch()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var root = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(
            new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowEventStore>();
        await StorageReservationProbe.InitializeAsync(store, token);
        const string schema = "public";
        await using var connection = new NpgsqlConnection(database.GetConnectionString());
        var id = Guid.NewGuid();
        Assert.True(await StorageReservationProbe.TakeAsync(store, id, token));
        await connection.OpenAsync(token);
        await using var damage = connection.CreateCommand();
        damage.CommandText = $"update {schema}.orcacore_instance_authority set payload=null where instance_id=@id";
        damage.Parameters.AddWithValue("@id", id);
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => StorageReservationProbe.TakeAsync(store, id, token));
    }

    [Fact]
    public async Task WorkerClaims_SkipSwappedAndStaleAuthorityPayloadsBeforeLimiting()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var root = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(
            new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        var grouped = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1);
        var ordinary = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1, grouped: false);

        async Task<(Guid Id, OutboxRecordId Wake, OutboxRecordId Status)> SeedAsync()
        {
            var id = InstanceId.Parse(Guid.NewGuid().ToString());
            var wake = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
            var status = new OutboxWrite(OutboxRecordId.New(), "status", [2]);
            var batch = GroupedContinuationProbe.Batch(id, "plan", wake);
            Assert.True((await events.AppendAsync(batch with { OutboxRecords = [.. batch.OutboxRecords, status] }, token)).IsSuccess);
            return (id.Value, wake.OutboxRecordId, status.OutboxRecordId);
        }

        var swapped = await SeedAsync();
        var stale = await SeedAsync();
        var first = await SeedAsync();
        var second = await SeedAsync();
        await using var connection = new NpgsqlConnection(database.GetConnectionString());
        await connection.OpenAsync(token);
        // All activation indexes remain compatible. Include a retained untagged
        // continuation and retained explicitly targeted non-continuation work.
        await using var drift = new NpgsqlCommand("""
            update orcacore_instance_authority set payload =
                (select payload from orcacore_instance_authority where instance_id=@first)
                where instance_id=@swapped;
            update orcacore_instance_authority set payload =
                jsonb_set(payload::jsonb, '{Store}', to_jsonb(gen_random_uuid()))::text where instance_id=@stale;
            update orcacore_outbox set worker_instance_id=null where instance_id=@stale and kind='continue';
            update orcacore_outbox set worker_instance_id=instance_id where kind='status'
            """, connection);
        drift.Parameters.AddWithValue("first", first.Id);
        drift.Parameters.AddWithValue("swapped", swapped.Id);
        drift.Parameters.AddWithValue("stale", stale.Id);
        Assert.Equal(7, await drift.ExecuteNonQueryAsync(token));

        async Task<OutboxRecordId> ClaimAsync(OutboxClaimRequest request) =>
            Assert.Single(await work.ClaimAsync(request, token)).OutboxRecordId;
        var mixed = ordinary with { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "other") };
        var statusOnly = ordinary with { KindSelector = OutboxKindSelector.Including("status") };
        var all = ordinary with { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "status") };
        Assert.Equal(first.Wake, await ClaimAsync(grouped));
        Assert.Equal(second.Wake, await ClaimAsync(mixed));
        Assert.Equal(first.Status, await ClaimAsync(statusOnly));
        Assert.Equal(second.Status, await ClaimAsync(all));
        Assert.Empty(await work.ClaimAsync(all, token));
        foreach (var row in new[] { swapped.Wake, swapped.Status, stale.Wake, stale.Status })
            Assert.Equal(OutboxRecordState.Pending, (await work.GetStateAsync(row, token)).Value);
    }

    [Fact]
    public async Task GroupedLease_BlocksOnlySelectorsThatCanClaimItsUntaggedSibling()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        string Tagged(string name) => new NpgsqlConnectionStringBuilder(database.GetConnectionString())
            { ApplicationName = name }.ConnectionString;
        await using var root = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(
            new(Tagged("grouped-owner"), "public")).BuildServiceProvider();
        var grouped = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1);
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var head = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var sibling = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [2]);
        var status = new OutboxWrite(OutboxRecordId.New(), "status", [3]);
        var batch = GroupedContinuationProbe.Batch(id, "plan", head, sibling);
        Assert.True((await events.AppendAsync(batch with { OutboxRecords = [.. batch.OutboxRecords, status] }, token)).IsSuccess);
        await using var peer = new PostgreSqlWorkflowStore(Tagged("claim-peer"));
        await using var observer = new NpgsqlConnection(database.GetConnectionString());
        await observer.OpenAsync(token);
        await using var install = new NpgsqlCommand("""
            update orcacore_outbox set worker_instance_id=null where outbox_record_id=@id;
            create function hold_grant() returns trigger language plpgsql as
            $$ begin perform pg_advisory_xact_lock(805); return new; end $$;
            create trigger hold_grant before update on orcacore_outbox for each row
                when (current_setting('application_name')='grouped-owner') execute function hold_grant()
            """, observer);
        install.Parameters.AddWithValue("id", sibling.OutboxRecordId.Value);
        await install.ExecuteNonQueryAsync(token);

        await using var controller = new NpgsqlConnection(database.GetConnectionString());
        await controller.OpenAsync(token);
        await using var gate = await controller.BeginTransactionAsync(token);
        await using var pause = new NpgsqlCommand("select pg_advisory_xact_lock(805)", controller, gate);
        await pause.ExecuteNonQueryAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        async Task ObserveAsync(string name, params Task[] tasks)
        {
            await using var query = new NpgsqlCommand("""
                select count(*) from pg_stat_activity where application_name=@name and wait_event='advisory'
                    and cardinality(pg_blocking_pids(pid)) > 0
                """, observer);
            query.Parameters.AddWithValue("name", name);
            while ((long)(await query.ExecuteScalarAsync(deadline.Token))! != tasks.Length)
            {
                Assert.All(tasks, task => Assert.False(task.IsCompleted));
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, deadline.Token);
            }
        }

        var owner = work.ClaimAsync(grouped, deadline.Token);
        await ObserveAsync("grouped-owner", owner);
        var direct = peer.ClaimAsync(1, deadline.Token);
        var mixed = peer.ClaimAsync(new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "status") }, deadline.Token);
        await ObserveAsync("claim-peer", direct, mixed);
        var independent = new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Excluding(OutboxKinds.Continue) };
        Assert.Equal(status.OutboxRecordId, Assert.Single(await peer.ClaimAsync(independent, deadline.Token)).OutboxRecordId);
        await gate.RollbackAsync(token);
        Assert.Equal(head.OutboxRecordId, Assert.Single(await owner).OutboxRecordId);
        Assert.Empty(await direct);
        Assert.Empty(await mixed);
        Assert.Equal(OutboxRecordState.Pending, (await peer.GetStateAsync(sibling.OutboxRecordId, token)).Value);
    }

    [Fact]
    public async Task MixedWorker_RequiresThePersistedStreamAndProofBeforeRanking()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var root = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(
            new(database.GetConnectionString(), "public")).BuildServiceProvider();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        const string execution = "supported";
        var grouped = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
        var mixed = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2, grouped: false) with
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "status")
        };
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var other = InstanceId.Parse(Guid.NewGuid().ToString());
        var noProof = Wake();
        var mismatch = Wake();
        var legacy = Wake();
        var tagged = Wake();
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())),
            ExpectedVersion = StreamVersion.Empty, OutboxRecords = [noProof]
        }, token)).IsSuccess);
        Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(other, execution), token)).IsSuccess);
        Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(id, execution, mismatch, legacy, tagged), token)).IsSuccess);
        await using var connection = new NpgsqlConnection(database.GetConnectionString());
        await connection.OpenAsync(token);
        await using var retained = new NpgsqlCommand("""
            update orcacore_outbox set worker_instance_id = case when outbox_record_id=@mismatch then @other end
            where outbox_record_id in (@mismatch,@legacy)
            """, connection);
        retained.Parameters.AddWithValue("mismatch", mismatch.OutboxRecordId.Value);
        retained.Parameters.AddWithValue("other", other.Value);
        retained.Parameters.AddWithValue("legacy", legacy.OutboxRecordId.Value);
        Assert.Equal(2, await retained.ExecuteNonQueryAsync(token));
        var selected = Assert.Single(await work.ClaimAsync(mixed, token));
        Assert.Equal(legacy.OutboxRecordId, selected.OutboxRecordId);
        StorageReservationProbe.AssertClaimedStream(selected, id.Value);
        Assert.Empty(await work.ClaimAsync(grouped, token));
        Assert.True(await work.MarkAsync(selected.OutboxRecordId, selected.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.Equal(tagged.OutboxRecordId, Assert.Single(await work.ClaimAsync(grouped, token)).OutboxRecordId);
        Assert.Empty(await work.ClaimAsync(mixed, token));
        foreach (var excluded in new[] { noProof, mismatch })
            Assert.Equal(OutboxRecordState.Pending, (await work.GetStateAsync(excluded.OutboxRecordId, token)).Value);
    }

    [Fact]
    public async Task LockedHead_DirectAndMixedSelectorsSkipItsEntireStream()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var store = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await store.InitializeAsync(token);
        await using var connection = new NpgsqlConnection(database.GetConnectionString());
        await connection.OpenAsync(token);
        var request = new OutboxClaimRequest(3, default, TimeSpan.FromMinutes(1));
        OutboxWrite Row(int index) => new(new(Guid.Parse($"00000000-0000-0000-0000-{index:D12}")), OutboxKinds.Continue, [1]);
        async Task Seed(params OutboxWrite[] rows) => Assert.True((await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())),
            ExpectedVersion = StreamVersion.Empty, OutboxRecords = rows
        }, token)).IsSuccess);
        await Seed(Row(1), Row(2));
        await Seed(Row(3));

        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            await using var hold = new NpgsqlCommand(
                "select outbox_record_id from orcacore_outbox where outbox_record_id=@id for update", connection, transaction);
            hold.Parameters.AddWithValue("id", Row(1).OutboxRecordId.Value);
            Assert.Equal(Row(1).OutboxRecordId.Value, await hold.ExecuteScalarAsync(token));
            foreach (var selector in new OutboxKindSelector?[] { null, OutboxKindSelector.Including(OutboxKinds.Continue),
                         OutboxKindSelector.Including("status", OutboxKinds.Continue), OutboxKindSelector.Excluding("status") })
            {
                var rows = selector is null ? await store.ClaimAsync(3, token)
                    : await store.ClaimAsync(request with { KindSelector = selector }, token);
                var eligible = Assert.Single(rows);
                Assert.Equal(Row(3).OutboxRecordId, eligible.OutboxRecordId);
                Assert.True(await store.ReleaseAsync(eligible.OutboxRecordId, eligible.DispatchAttempt, token));
            }
        }
        var unlocked = await store.ClaimAsync(3, token);
        Assert.Equal(3, unlocked.Count);
        Assert.Equal(1, unlocked.Single(row => row.OutboxRecordId == Row(2).OutboxRecordId).DispatchAttempt);
    }

    [Fact]
    public async Task DirectAndMixedClaims_RespectSurvivingContinuationUntilReclaim()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var writer = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await using var peer = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await writer.InitializeAsync(token);
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var rows = Enumerable.Range(1, 3).Select(i =>
            new OutboxWrite(new(Guid.Parse($"00000000-0000-0000-0000-{i:D12}")), OutboxKinds.Continue, [1])).ToArray();
        var status = new OutboxWrite(OutboxRecordId.New(), "status", [2]);
        Assert.True((await writer.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = [.. rows, status]
        }, token)).IsSuccess);
        var request = new OutboxClaimRequest(2, default, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
        var group = await writer.ClaimAsync(request, token);
        Assert.Equal(2, group.Count);
        Assert.True(await writer.ReleaseAsync(group[0].OutboxRecordId, group[0].DispatchAttempt, token));

        var mixed = request with { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "status") };
        Assert.Equal(status.OutboxRecordId, Assert.Single(await peer.ClaimAsync(mixed, token)).OutboxRecordId);
        Assert.Empty(await peer.ClaimAsync(2, token));
        Assert.Empty(await peer.ClaimAsync(request with { KindSelector = OutboxKindSelector.Excluding("status") }, token));

        InstanceOwnerTests.AdvanceClaimClock(peer, request.LeaseDuration);
        var reclaimed = await peer.ClaimAsync(request with
        {
            MaxCount = 3, KindSelector = OutboxKindSelector.Excluding("status")
        }, token);
        Assert.Equal(3, reclaimed.Count);
        Assert.All(group, prior => Assert.Contains(reclaimed,
            current => current.OutboxRecordId == prior.OutboxRecordId && current.DispatchAttempt == prior.DispatchAttempt + 1));
        Assert.False(await writer.ReleaseAsync(group[1].OutboxRecordId, group[1].DispatchAttempt, token));
        Assert.False(await writer.MarkAsync(group[1].OutboxRecordId, group[1].DispatchAttempt, OutboxRecordState.Dispatched, token));
    }

    [Fact]
    public async Task WaitPreparation_ReservesOnlyTheMatchingBinding()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var observer = new NpgsqlConnection(database.GetConnectionString());
        await observer.OpenAsync(token);
        await using var peer = new PostgreSqlWorkflowStore(new NpgsqlConnectionStringBuilder(database.GetConnectionString())
            { ApplicationName = "wait-peer" }.ConnectionString);
        await peer.InitializeAsync(token);
        foreach (var installed in new[] { false, true })
        foreach (var same in new[] { false, true })
        foreach (var bind in new[] { false, true })
        {
            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var writer = new PostgreSqlWorkflowStore(database.GetConnectionString(), options: new()
            {
                BeforeCommitAsync = async (_, cancellation) =>
                {
                    staged.SetResult();
                    await resume.Task.WaitAsync(cancellation);
                }
            });
            await StorageReservationProbe.VerifyWaitAsync(writer, peer, installed, same, bind, token,
                async (startWriter, startPeer) =>
                {
                    var first = startWriter();
                    await Task.WhenAny(staged.Task, first).WaitAsync(token);
                    if (first.IsCompleted) Assert.True(await first);
                    var second = startPeer();
                    string? wait = null;
                    try
                    {
                        await using var observe = new NpgsqlCommand("""
                            select wait_event from pg_stat_activity
                            where application_name = 'wait-peer' and cardinality(pg_blocking_pids(pid)) > 0
                            """, observer);
                        while (!second.IsCompleted)
                        {
                            wait = await observe.ExecuteScalarAsync(token) as string;
                            if (wait is not null) break;
                            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
                        }
                    }
                    finally { resume.SetResult(); }
                    var results = await Task.WhenAll(first, second);
                    if (same) Assert.Equal("advisory", wait);
                    return (results[0], results[1], wait is not null);
                });
        }
    }
}
