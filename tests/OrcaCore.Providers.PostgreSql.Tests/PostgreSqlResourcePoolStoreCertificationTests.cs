using AwesomeAssertions;
using Npgsql;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourcePoolStoreCertificationTests :
    ResourcePoolStoreCertificationTests,
    IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();
    private PostgreSqlResourcePoolStore? certificationStore;

    public async ValueTask InitializeAsync()
    {
        await container.StartAsync(TestContext.Current.CancellationToken);
        certificationStore = new PostgreSqlResourcePoolStore(container.GetConnectionString());
        await certificationStore.InitializeAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (certificationStore is not null)
        {
            await certificationStore.DisposeAsync();
        }

        await container.DisposeAsync();
    }

    protected override IResourcePoolStore CreateStore()
    {
        return certificationStore ??
            throw new InvalidOperationException("PostgreSQL resource-pool certification store is not initialized.");
    }

    [Theory]
    [Trait("AC", "AC-693")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PoolInspection_DuringPromotionReturnsOneCommittedSnapshot(bool list)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var writer = CreateStore();
        var now = DateTimeOffset.UnixEpoch;
        await writer.UpsertPoolAsync(new("db", 1, TimeSpan.FromMinutes(5)), ct);
        await writer.UpsertPoolAsync(new("disk", 1, TimeSpan.FromMinutes(5)), ct);
        var owner = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.NewGuid().ToString()), "owner",
            [new("db", 1), new("disk", 1)], now, now.AddMinutes(5));
        var successor = owner with
        {
            HolderInstanceId = InstanceId.Parse(Guid.NewGuid().ToString()),
            HolderKey = "successor",
            RequestedAt = now.AddMinutes(1),
            ExpiresAt = now.AddMinutes(10)
        };
        var held = await writer.AcquireAsync(owner, ct);
        var queued = await writer.AcquireAsync(successor, ct);
        held.Tickets.Should().HaveCount(2);
        queued.Status.Should().Be(ResourcePoolAcquireStatus.Queued);
        var before = await InspectAsync(writer);

        // Only the inspecting connection sees this view. Its first ticket SELECT has a
        // snapshot before it waits, while the real writer can still lock the base tables.
        await using var control = new NpgsqlConnection(container.GetConnectionString());
        await control.OpenAsync(ct);
        await using var setup = new NpgsqlCommand(
            """
            create schema inspection;
            create view inspection.orcacore_resource_tickets as
                select t.* from public.orcacore_resource_tickets t
                cross join pg_advisory_xact_lock_shared(693);
            select pg_advisory_lock(693);
            """, control);
        await setup.ExecuteNonQueryAsync(ct);
        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            SearchPath = "inspection,public",
            ApplicationName = "pool-inspector"
        };
        await using var reader = new PostgreSqlResourcePoolStore(connectionString.ConnectionString);
        var inspection = InspectAsync(reader);
        try
        {
            await using var blocked = new NpgsqlCommand(
                """
                select exists (
                    select 1 from pg_stat_activity
                    where application_name = 'pool-inspector' and wait_event = 'advisory'
                      and pg_backend_pid() = any(pg_blocking_pids(pid)));
                """, control);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
            {
                if (inspection.IsCompleted)
                {
                    await inspection;
                    throw new InvalidOperationException("Inspection completed before reaching the ticket read barrier.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
            }

            var expired = await writer.ExpireTicketsAsync(now.AddMinutes(5), ct);
            expired.ExpiredTickets.Should().HaveCount(2);
            var release = await writer.ReleaseAsync(new(owner.HolderInstanceId, owner.HolderKey, now.AddMinutes(6)), ct);
            release.ReleasedTickets.Should().BeEquivalentTo(held.Tickets);
            release.GrantedWaiters.Should().ContainSingle().Which.WaiterId.Should().Be(queued.QueuedWaiter!.WaiterId);
            await using var audit = new NpgsqlCommand(
                """
                insert into orcacore_resource_audit (audit_id, pool_name, action, reason, occurred_at)
                    select gen_random_uuid(), pool_name, 'review', 'concurrent audit', now()
                    from orcacore_resource_pools;
                """, control);
            (await audit.ExecuteNonQueryAsync(ct)).Should().Be(2);
        }
        finally
        {
            await using var unblock = new NpgsqlCommand("select pg_advisory_unlock(693)", control);
            await unblock.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            await inspection;
        }

        var after = await InspectAsync(reader);
        after.Should().HaveCount(list ? 2 : 1);
        foreach (var pool in after)
        {
            pool.HeldTickets.Should().ContainSingle().Which.HolderInstanceId.Should().Be(successor.HolderInstanceId);
            pool.QueuedWaiters.Should().BeEmpty();
            pool.ExpiredTickets.Should().ContainSingle().Which.Ticket.HolderInstanceId.Should().Be(owner.HolderInstanceId);
            pool.AuditRecords.Should().ContainSingle().Which.Reason.Should().Be("concurrent audit");
        }

        (await inspection).Should().BeEquivalentTo(before, options => options.WithStrictOrdering());

        async Task<IReadOnlyList<ResourcePoolSnapshot>> InspectAsync(IResourcePoolStore store) =>
            list ? await store.ListPoolsAsync(ct) : [(await store.GetPoolAsync("db", ct)).Value];
    }

    [Fact]
    public async Task InitializeAsync_CreatesOwnershipColumnsFromFirstCreate()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select count(*)
            from information_schema.columns
            where table_schema = current_schema()
              and (
                (table_name = 'orcacore_resource_tickets' and column_name in ('fiber_id', 'scope_id'))
                or
                (table_name = 'orcacore_resource_waiters' and column_name in ('fiber_id', 'scope_id'))
              );
            """,
            connection);

        var ownershipColumnCount = (long)(await command.ExecuteScalarAsync(
            TestContext.Current.CancellationToken) ?? throw new InvalidOperationException());

        ownershipColumnCount.Should().Be(4);
    }
}
