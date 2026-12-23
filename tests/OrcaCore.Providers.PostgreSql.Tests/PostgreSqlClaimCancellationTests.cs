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
public sealed class PostgreSqlClaimCancellationTests
{
    [Fact]
    [Trait("AC", "AC-697")]
    public async Task CancelledGroupedReader_LeavesNoLateLeaseOrAttemptAfterReopen()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        ServiceProvider Build(string name) => new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(new NpgsqlConnectionStringBuilder(database.GetConnectionString())
                { ApplicationName = name }.ConnectionString, "public")).BuildServiceProvider();
        const string execution = "plan/v1";
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var head = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var sibling = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [2]);
        await using var holder = new NpgsqlConnection(database.GetConnectionString());
        await using var observer = new NpgsqlConnection(database.GetConnectionString());
        await holder.OpenAsync(token);
        await observer.OpenAsync(token);

        await using (var gate = await holder.BeginTransactionAsync(token))
        {
            await using (var root = Build("stopping-reader"))
            {
                var events = root.GetRequiredService<IWorkflowEventStore>();
                var work = root.GetRequiredService<IWorkflowOutboxStore>();
                var request = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
                Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(id, execution, head, sibling), token)).IsSuccess);
                await using var pause = new NpgsqlCommand(
                    "select pg_advisory_xact_lock('orcacore_outbox'::regclass::oid::integer, hashtext(@kind))", holder, gate);
                pause.Parameters.AddWithValue("kind", OutboxKinds.Continue);
                await pause.ExecuteNonQueryAsync(token);

                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var attempt = work.ClaimAsync(request, stop.Token);
                await using var blocked = new NpgsqlCommand(
                    """
                    select exists (select 1 from pg_stat_activity
                                   where application_name = 'stopping-reader' and wait_event = 'advisory'
                                     and @holder = any(pg_blocking_pids(pid)))
                    """, observer);
                blocked.Parameters.AddWithValue("holder", holder.ProcessID);
                while (await blocked.ExecuteScalarAsync(token) is not true)
                {
                    Assert.False(attempt.IsCompleted);
                    await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
                }

                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
            }
            await gate.RollbackAsync(token);
        }

        // With the first root disposed and no wake signal, the next poll must
        // find both first attempts immediately, without waiting for lease expiry.
        await using var successor = Build("polling-reader");
        var claims = successor.GetRequiredService<IWorkflowOutboxStore>();
        var poll = GroupedContinuationProbe.Request(successor, execution, 1, 1, 2, 2);
        var selected = await claims.ClaimAsync(poll, token);
        Assert.Equal(2, selected.Count);
        foreach (var expected in new[] { head, sibling })
        {
            var row = Assert.Single(selected, item => item.OutboxRecordId == expected.OutboxRecordId);
            Assert.Equal(1, row.DispatchAttempt);
            Assert.True(await claims.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Dispatched, token));
        }
        Assert.Empty(await claims.ClaimAsync(poll, token));
        await using var check = new NpgsqlCommand(
            """
            select count(*) from orcacore_outbox
            where instance_id = @id and state = 'Dispatched' and dispatch_attempt = 1
            """, observer);
        check.Parameters.AddWithValue("id", id.Value);
        Assert.Equal(2L, await check.ExecuteScalarAsync(token));
    }
}
