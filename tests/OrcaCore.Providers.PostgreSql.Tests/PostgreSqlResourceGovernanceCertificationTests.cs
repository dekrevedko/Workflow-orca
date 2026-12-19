using System.Buffers.Binary;
using Npgsql;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.ProviderCertification;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceGovernanceCertificationTests(PostgreSqlResourceGovernanceCertificationTests.Database database) :
    ResourceGovernanceStoreCertificationTests, IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    protected override IDurableResourceGovernanceStore CreateStore() =>
        new PostgreSqlResourceGovernanceStore(database.DataSource);

    [Fact]
    [Trait("AC", "AC-650")]
    public async Task RejectedUnknownWorkflowPreservesRestorableIdentity()
    {
        await using var workflow = new PostgreSqlWorkflowStore(database.ConnectionString);
        await workflow.InitializeAsync(TestContext.Current.CancellationToken);
        await using var connection = database.DataSource.CreateConnection();
        await VerifyRejectedUnknownWorkflowAsync(connection, "");
    }

    [Fact]
    public async Task AbsentPartitionAndStoredZeroVersionBothHaveAnEmptyHead()
    {
        var token = TestContext.Current.CancellationToken;
        var partition = ResourceGovernancePartitionId.Create("stored-zero");
        var store = CreateStore();
        Assert.Null((await store.LoadLatestAsync(partition, token)).Record);
        await using var insert = database.DataSource.CreateCommand(
            "insert into orcacore_resource_governance_streams (partition_id, version) values ($1, 0)");
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(token));
        var head = await store.LoadLatestAsync(partition, token);
        Assert.Equal(partition, head.PartitionId);
        Assert.Equal(0, head.Version);
        Assert.Null(head.Record);
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(1),
            await store.AppendAsync(partition, head.Version, [Record(1, "first")], token));
    }

    [Theory]
    [InlineData("missing-record")]
    [InlineData("no-records")]
    [InlineData("version-ahead")]
    [InlineData("record-ahead")]
    [InlineData("zero-with-records")]
    [InlineData("checksum")]
    [InlineData("format")]
    public async Task InvalidLatestRecordOrHeadFailsClosed(string damage)
    {
        var token = TestContext.Current.CancellationToken;
        var partition = ResourceGovernancePartitionId.Create(damage);
        var store = CreateStore();
        await store.AppendAsync(partition, 0, [Record(1, "older"), Record(2, "current")], token);
        Assert.Equal(2, (await store.LoadLatestAsync(partition, token)).Version);
        var sql = damage switch
        {
            "missing-record" => "delete from orcacore_resource_governance_records where partition_id = $1 and sequence = 2",
            "no-records" => "delete from orcacore_resource_governance_records where partition_id = $1",
            "version-ahead" => "update orcacore_resource_governance_streams set version = 3 where partition_id = $1",
            "record-ahead" => "update orcacore_resource_governance_streams set version = 1 where partition_id = $1",
            "zero-with-records" => "update orcacore_resource_governance_streams set version = 0 where partition_id = $1",
            "checksum" => "update orcacore_resource_governance_records set checksum = 'damaged' where partition_id = $1 and sequence = 2",
            "format" => "update orcacore_resource_governance_records set format_id = 'unknown' where partition_id = $1 and sequence = 2",
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        await using var command = database.DataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        Assert.Equal(damage == "no-records" ? 2 : 1, await command.ExecuteNonQueryAsync(token));

        var reconnected = CreateStore();
        await Assert.ThrowsAnyAsync<Exception>(() => reconnected.LoadLatestAsync(partition, token).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => reconnected.LoadAsync(partition, token).AsTask());
        Assert.Null((await reconnected.LoadLatestAsync(ResourceGovernancePartitionId.Create("absent"), token)).Record);
    }

    [Fact]
    public async Task DamagedHistoricalChecksumIsDetectedByAuditAndDoesNotInvalidateCurrentState()
    {
        var token = TestContext.Current.CancellationToken;
        var partition = ResourceGovernancePartitionId.Create("historical-checksum");
        var store = CreateStore();
        await store.AppendAsync(partition, 0, [Record(1, "older"), Record(2, "current")], token);
        await using var corrupt = database.DataSource.CreateCommand(
            "update orcacore_resource_governance_records set checksum = 'damaged' where partition_id = $1 and sequence = 1");
        corrupt.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(token));

        var reconnected = CreateStore();
        var head = await reconnected.LoadLatestAsync(partition, token);
        Assert.Equal(2, head.Version);
        Assert.Equal("current"u8.ToArray(), head.Record!.Payload.ToArray());
        await Assert.ThrowsAnyAsync<ArgumentException>(() => reconnected.LoadAsync(partition, token).AsTask());
    }

    [Fact]
    public async Task RepeatedBytesAreSharedWithoutChangingHistoryOrDependingOnHistoryForTheHead()
    {
        var partition = ResourceGovernancePartitionId.Create("shared-history");
        var token = TestContext.Current.CancellationToken;
        var store = CreateStore();
        var common = new string('a', 32768);
        var records = Enumerable.Range(1, 9)
            .Select(i => Record(i, $"{i}:{new string('x', i * 10)}{common}:{i}"))
            .ToArray();
        await store.AppendAsync(partition, 0, records[..3], token);
        await store.AppendAsync(partition, 3, records[3..8], token);
        var competing = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            CreateStore().AppendAsync(partition, 8, records[8..], token).AsTask()));
        Assert.Single(competing.OfType<ResourceGovernanceAppendResult.Committed>());
        Assert.Single(competing.OfType<ResourceGovernanceAppendResult.Conflict>());

        var replay = await CreateStore().LoadAsync(partition, token);
        Assert.Equal(records.Length, replay.Records.Count);
        foreach (var (expected, actual) in records.Zip(replay.Records))
        {
            Assert.Equal(expected.Sequence, actual.Sequence);
            Assert.Equal(expected.FormatId, actual.FormatId);
            Assert.Equal(expected.Payload.ToArray(), actual.Payload.ToArray());
            Assert.Equal(expected.Checksum, actual.Checksum);
        }

        await using var size = database.DataSource.CreateCommand(
            "select sum(octet_length(payload)) from orcacore_resource_governance_records where partition_id = $1");
        size.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        Assert.True((long)(await size.ExecuteScalarAsync(token))! < 2 * common.Length);

        // Crossing a group boundary must start a fresh anchor. The current
        // record after a reconnect cannot require traversing earlier groups.
        var more = Enumerable.Range(10, 58)
            .Select(i => Record(i, $"{i}:{common}:{i}")).ToArray();
        await store.AppendAsync(partition, 9, more, token);
        var head = await CreateStore().LoadLatestAsync(partition, token);
        Assert.Equal(more[^1].Payload.ToArray(), head.Record!.Payload.ToArray());
        var audit = await CreateStore().LoadAsync(partition, token);
        Assert.Equal(records.Concat(more).Select(row => row.Checksum), audit.Records.Select(row => row.Checksum));

        await using var damage = database.DataSource.CreateCommand(
            "update orcacore_resource_governance_records set payload = substring(payload for 5) where partition_id = $1 and sequence = 4");
        damage.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        Assert.Equal(more[^1].Checksum, (await CreateStore().LoadLatestAsync(partition, token)).Record!.Checksum);
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().LoadAsync(partition, token).AsTask());
        // Damage outside the referenced range does not affect a valid head.
        damage.CommandText = "update orcacore_resource_governance_records set payload = set_byte(payload, 0, 0) where partition_id = $1 and sequence = 65";
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        Assert.Equal(more[^1].Checksum, (await CreateStore().LoadLatestAsync(partition, token)).Record!.Checksum);
        damage.CommandText = "update orcacore_resource_governance_records set payload = set_byte(payload, 10, 0) where partition_id = $1 and sequence = 65";
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<ArgumentException>(() => CreateStore().LoadLatestAsync(partition, token).AsTask());
        damage.CommandText = "update orcacore_resource_governance_records set format_id = 'broken' where partition_id = $1 and sequence = 65";
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().LoadLatestAsync(partition, token).AsTask());
        damage.CommandText = "delete from orcacore_resource_governance_records where partition_id = $1 and sequence = 65";
        Assert.Equal(1, await damage.ExecuteNonQueryAsync(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateStore().LoadLatestAsync(partition, token).AsTask());
    }

    [Fact]
    public async Task Rc1PhysicalHistoryAndNewBatchesRemainExactAfterReconnect()
    {
        var token = TestContext.Current.CancellationToken;
        var partition = ResourceGovernancePartitionId.Create("mixed-rc1-and-large-governance-history");
        var store = CreateStore();
        var legacy = await SeedRc1RowsAsync(store, partition, token);
        var small = await FillThrough256Async(store, partition, legacy.Length, token);
        var anchor = LargeRecord(257, "close");
        var middle = LargeRecord(258, "resize");
        Assert.True(anchor.Payload.Length > 64 * 1024);
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(257),
            await store.AppendAsync(partition, 256, [anchor], token));
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(258),
            await store.AppendAsync(partition, 257, [middle], token));

        var candidates = new[] { LargeRecord(259, "confirm-left"), LargeRecord(259, "confirm-right") };
        var outcomes = await Task.WhenAll(candidates.Select(record =>
            CreateStore().AppendAsync(partition, 258, [record], token).AsTask()));
        var committed = Assert.Single(outcomes.OfType<ResourceGovernanceAppendResult.Committed>());
        Assert.Equal(259, committed.Version);
        var conflict = Assert.Single(outcomes.OfType<ResourceGovernanceAppendResult.Conflict>());
        Assert.Equal(259, conflict.ActualVersion);
        var winner = candidates[Array.IndexOf(outcomes, committed)];

        await using var reconnectedDataSource = NpgsqlDataSource.Create(database.ConnectionString);
        var reconnected = new PostgreSqlResourceGovernanceStore(reconnectedDataSource);
        var head = await reconnected.LoadLatestAsync(partition, token);
        Assert.Equal(259, head.Version);
        AssertExactRecord(winner, Assert.IsType<ResourceGovernanceRecord>(head.Record));

        var expected = legacy.Concat(small).Concat([anchor, middle, winner]).ToArray();
        var replay = await reconnected.LoadAsync(partition, token);
        Assert.Equal(259, replay.Version);
        Assert.Equal(expected.Length, replay.Records.Count);
        foreach (var (before, after) in expected.Zip(replay.Records))
        {
            AssertExactRecord(before, after);
        }
    }

    [Theory]
    [InlineData("head-payload")]
    [InlineData("head-checksum")]
    [InlineData("anchor-payload")]
    [InlineData("missing-anchor")]
    public async Task WarmedStoreRejectsDamageToCurrentLargeRecordOrItsAnchor(string damage)
    {
        var token = TestContext.Current.CancellationToken;
        var partition = ResourceGovernancePartitionId.Create($"warmed-large-{damage}");
        var store = CreateStore();
        await FillThrough256Async(store, partition, 0, token);
        var anchor = LargeRecord(257, "close");
        var latest = LargeRecord(259, "confirm");
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(258),
            await store.AppendAsync(partition, 256, [anchor, LargeRecord(258, "resize")], token));
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(259),
            await store.AppendAsync(partition, 258, [latest], token));

        await using var size = database.DataSource.CreateCommand(
            "select octet_length(payload) from orcacore_resource_governance_records where partition_id = $1 and sequence = 259");
        size.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        var storedLength = Assert.IsType<int>(await size.ExecuteScalarAsync(token));
        Assert.InRange(storedLength, 1, latest.Payload.Length / 2);
        AssertExactRecord(latest, Assert.IsType<ResourceGovernanceRecord>((await store.LoadLatestAsync(partition, token)).Record));
        AssertExactRecord(latest, Assert.IsType<ResourceGovernanceRecord>((await store.LoadLatestAsync(partition, token)).Record));

        // Change bytes without advancing the stream, and preserve the stored length
        // for the two payload mutations so a size-only cache key cannot pass.
        var sql = damage switch
        {
            "head-payload" or "anchor-payload" => """
                update orcacore_resource_governance_records
                set payload = decode(repeat('00', octet_length(payload)), 'hex')
                where partition_id = $1 and sequence = $2
                """,
            "head-checksum" => """
                update orcacore_resource_governance_records set checksum = repeat('0', 64)
                where partition_id = $1 and sequence = $2
                """,
            "missing-anchor" => "delete from orcacore_resource_governance_records where partition_id = $1 and sequence = $2",
            _ => throw new ArgumentOutOfRangeException(nameof(damage))
        };
        await using var corrupt = database.DataSource.CreateCommand(sql);
        corrupt.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        corrupt.Parameters.Add(new NpgsqlParameter<long>
        {
            TypedValue = damage is "anchor-payload" or "missing-anchor" ? 257 : 259
        });
        Assert.Equal(1, await corrupt.ExecuteNonQueryAsync(token));

        var error = await Xunit.Record.ExceptionAsync(() => store.LoadLatestAsync(partition, token).AsTask());
        Assert.True(error is InvalidDataException or ArgumentException, $"{damage} should invalidate the warmed read: {error}");
    }

    private async Task<ResourceGovernanceRecord[]> SeedRc1RowsAsync(
        IDurableResourceGovernanceStore store,
        ResourceGovernancePartitionId partition,
        CancellationToken token)
    {
        Assert.Equal(0, (await store.LoadLatestAsync(partition, token)).Version);
        var shared = new string('L', 8 * 1024);
        var full = Record(1, $"anchor:{shared}:original");
        var delta = Record(2, $"next:{shared}:retained");

        // The RC1 row was stored as a three-integer range header and the two
        // literal ends. Build these bytes without calling the current writer.
        var prefix = "next:"u8;
        var suffix = ":retained"u8;
        var packed = new byte[12 + prefix.Length + suffix.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packed, prefix.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(4), "anchor:"u8.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(8), shared.Length);
        prefix.CopyTo(packed.AsSpan(12));
        suffix.CopyTo(packed.AsSpan(12 + prefix.Length));

        await using var insert = database.DataSource.CreateCommand("""
            with seeded as (
                insert into orcacore_resource_governance_streams (partition_id, version)
                values ($1, 2) returning partition_id
            )
            insert into orcacore_resource_governance_records (partition_id, sequence, format_id, payload, checksum)
            select partition_id, sequence, format_id, payload, checksum
            from seeded cross join (values (1, $2, $3, $4), (2, $5, $6, $7))
                as old_rows(sequence, format_id, payload, checksum)
            """);
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = full.FormatId });
        insert.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = full.Payload.ToArray() });
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = full.Checksum });
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = "orcacore-resource-governance-v1/pg-shared-64-v1" });
        insert.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = packed });
        insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = delta.Checksum });
        Assert.Equal(2, await insert.ExecuteNonQueryAsync(token));
        var legacyHead = await store.LoadLatestAsync(partition, token);
        Assert.Equal(2, legacyHead.Version);
        AssertExactRecord(delta, Assert.IsType<ResourceGovernanceRecord>(legacyHead.Record));
        return [full, delta];
    }

    private static async Task<ResourceGovernanceRecord[]> FillThrough256Async(
        IDurableResourceGovernanceStore store,
        ResourceGovernancePartitionId partition,
        int foundVersion,
        CancellationToken token)
    {
        var records = Enumerable.Range(foundVersion + 1, 256 - foundVersion)
            .Select(sequence => Record(sequence, $"small:{sequence}"))
            .ToArray();
        Assert.Equal(new ResourceGovernanceAppendResult.Committed(256),
            await store.AppendAsync(partition, foundVersion, records, token));
        return records;
    }

    private static readonly string RetainedReleases = string.Join(",", Enumerable.Range(1, 1_000).Select(number =>
        $$"""{"holder":"worker-{{number:D4}}","pool":"database","confirmation":"stop-{{number:D4}}","units":1}"""));

    private static ResourceGovernanceRecord LargeRecord(long sequence, string decision) =>
        Record(sequence, $$"""{"version":{{sequence}},"released":[{{RetainedReleases}}],"decision":"{{decision}}"}""");

    private static void AssertExactRecord(ResourceGovernanceRecord expected, ResourceGovernanceRecord actual)
    {
        Assert.Equal(expected.Sequence, actual.Sequence);
        Assert.Equal(expected.FormatId, actual.FormatId);
        Assert.Equal(expected.Payload.ToArray(), actual.Payload.ToArray());
        Assert.Equal(expected.Checksum, actual.Checksum);
    }

    public sealed class Database : IAsyncLifetime
    {
        private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        internal NpgsqlDataSource DataSource { get; private set; } = null!;
        internal string ConnectionString => container.GetConnectionString();

        public async ValueTask InitializeAsync()
        {
            await container.StartAsync(TestContext.Current.CancellationToken);
            DataSource = NpgsqlDataSource.Create(container.GetConnectionString());
        }

        public async ValueTask DisposeAsync()
        {
            if (DataSource is not null) await DataSource.DisposeAsync();
            await container.DisposeAsync();
        }
    }
}
