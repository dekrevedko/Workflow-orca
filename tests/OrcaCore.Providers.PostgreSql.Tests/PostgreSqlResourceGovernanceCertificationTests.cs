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
